using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using VideoVision.Counting;
using VideoVision.Detection;
using VideoVision.Models;
using VideoVision.Tracking;
using OpenCvSharp;

namespace VideoVision.Pipeline
{
    /// <summary>
    /// 识别任务：OpenCvSharp.VideoCapture（FFmpeg 后端）拉取 HTTP-FLV / RTSP / 本地视频，
    /// 抽帧 → YOLO 检测 → ByteTrack 跟踪 → 虚拟线/ROI 计数 → 叠加绘制 → 生成最新快照（JPEG）与实时指标。
    /// 后台线程运行，支持取消与断流重连。
    /// </summary>
    public class VisionTask : IDisposable
    {
        private static readonly ILog logger = LogManager.GetLogger("Vision");

        /// <summary>任务标识（通常为通道编码）</summary>
        public string TaskId { get; }

        /// <summary>媒体流地址</summary>
        public string Url { get; }

        /// <summary>任务运行状态（volatile：Start/Stop 与 RunLoop 跨线程读写）</summary>
        private volatile string _status = "idle";
        public string Status => _status;

        /// <summary>任务自然结束（断流重连耗尽/异常）时触发，参数为 TaskId；由宿主负责清理点播会话。</summary>
        public event Action<string> Completed;

        /// <summary>最近错误信息（Status=running 时为 null）</summary>
        public string Error { get; private set; }

        private readonly VisionTaskConfig _config;
        private readonly YoloOnnxDetector _detector;
        private readonly ByteTrackLite _tracker;
        private readonly CountingEngine _counting;
        private readonly object _startStopLock = new object();

        private CancellationTokenSource _cts;
        private Task _runTask;
        private volatile byte[] _latestSnapshot;
        private readonly object _stateLock = new object();
        private VisionMetrics _metrics = new VisionMetrics();
        private List<DetectionBox> _latestBoxes = new List<DetectionBox>();
        private List<TrackTarget> _latestTracks = new List<TrackTarget>();
        private long _frameCount;
        private double _fps;

        public VisionTask(string taskId, VisionTaskConfig config)
        {
            TaskId = taskId;
            _config = config ?? new VisionTaskConfig();
            Url = _config.Url;
            // 参数钳制：避免手工改配置导致除零/非法参数
            if (_config.SampleEvery < 1) { _config.SampleEvery = 1; }
            if (_config.JpegQuality < 1 || _config.JpegQuality > 100) { _config.JpegQuality = 80; }
            if (_config.MaxLostFrames < 1) { _config.MaxLostFrames = 30; }
            if (_config.AntiFlickerMs < 0) { _config.AntiFlickerMs = 0; }
            _detector = new YoloOnnxDetector(_config.Detection ?? new DetectionOptions());
            _tracker = new ByteTrackLite(_config.MaxLostFrames);
            _counting = new CountingEngine(_config.Zone, _config.AntiFlickerMs);
        }

        /// <summary>最新快照 JPEG 字节（无快照时为 null）。</summary>
        public byte[] LatestSnapshot => _latestSnapshot;

        /// <summary>最新实时指标。</summary>
        public VisionMetrics Metrics
        {
            get { lock (_stateLock) { return _metrics; } }
        }

        /// <summary>最新检测目标（像素坐标）。</summary>
        public List<DetectionBox> LatestBoxes
        {
            get { lock (_stateLock) { return _latestBoxes; } }
        }

        /// <summary>最新跟踪目标。</summary>
        public List<TrackTarget> LatestTracks
        {
            get { lock (_stateLock) { return _latestTracks; } }
        }

        public void Start()
        {
            lock (_startStopLock)
            {
                if (_status == "running")
                {
                    return;
                }
                _cts = new CancellationTokenSource();
                _status = "running";
                Error = null;
                _runTask = Task.Run(() => RunLoop(_cts.Token));
            }
        }

        public void Stop()
        {
            try
            {
                lock (_startStopLock)
                {
                    _cts?.Cancel();
                    _runTask?.Wait(TimeSpan.FromSeconds(5));
                    _status = "stopped";
                }
            }
            catch (Exception ex)
            {
                logger.Warn($"VisionTask[{TaskId}].Stop: {ex.Message}");
            }
            finally
            {
                lock (_startStopLock)
                {
                    _cts?.Dispose();
                    _cts = null;
                    _runTask = null;
                }
            }
        }

        private void RunLoop(CancellationToken ct)
        {
            int attemptsLeft = _config.ReconnectAttempts > 0 ? _config.ReconnectAttempts : 1;
            var sw = Stopwatch.StartNew();
            long lastFpsTick = 0;
            int framesSinceFps = 0;

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (!RunOnce(ct, sw, ref lastFpsTick, ref framesSinceFps))
                    {
                        // 流结束/断开：尝试重连
                        if (attemptsLeft-- <= 0 || ct.IsCancellationRequested)
                        {
                            break;
                        }
                        logger.Warn($"VisionTask[{TaskId}] 流中断，{1}s 后重连（剩余 {attemptsLeft} 次）");
                        if (!ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(1)))
                        {
                            break;
                        }
                        _tracker.Clear();
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.Warn($"VisionTask[{TaskId}] 异常: {ex.Message}");
                    if (attemptsLeft-- <= 0)
                    {
                        Error = ex.Message;
                        break;
                    }
                    if (!ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(1)))
                    {
                        break;
                    }
                }
            }

            if (!ct.IsCancellationRequested && string.IsNullOrEmpty(Error))
            {
                Error = "媒体流已断开，任务结束";
            }
            _status = Error != null ? "error" : "stopped";
            logger.Info($"VisionTask[{TaskId}] 结束：{_status} {Error}");
            try
            {
                Completed?.Invoke(TaskId); // 通知宿主（清理点播会话等）
            }
            catch (Exception ex)
            {
                logger.Warn($"VisionTask[{TaskId}] Completed 回调异常: {ex.Message}");
            }
        }

        /// <summary>单次拉流处理：成功返回 true（持续处理直到流断开）。</summary>
        private bool RunOnce(CancellationToken ct, Stopwatch sw, ref long lastFpsTick, ref int framesSinceFps)
        {
            using (var cap = new VideoCapture(Url))
            {
                if (!cap.IsOpened())
                {
                    Error = "无法打开媒体源: " + Url;
                    _status = "error";
                    return false;
                }
                // 打开成功（含重连成功）：复位错误与状态
                Error = null;
                _status = "running";

                using (var frame = new Mat())
                {
                    long frameIdx = 0;
                    while (!ct.IsCancellationRequested)
                    {
                        if (!cap.Read(frame) || frame.Empty())
                        {
                            // 断流/读到结尾且未取消 → 返回 false，让外层走「延迟重连 + 次数限制」；
                            // 取消时返回 true，外层直接退出。
                            return ct.IsCancellationRequested;
                        }

                        frameIdx++;
                        if (frameIdx % _config.SampleEvery != 0)
                        {
                            continue; // 抽样：不是每帧都检测
                        }

                        try
                        {
                            ProcessFrame(frame, ct);
                        }
                        catch (Exception ex)
                        {
                            logger.Warn($"VisionTask[{TaskId}] 处理帧异常: {ex.Message}");
                        }

                        // FPS 统计（滑动窗口 1 秒）
                        framesSinceFps++;
                        long tick = sw.ElapsedMilliseconds;
                        if (tick - lastFpsTick >= 1000)
                        {
                            lock (_stateLock)
                            {
                                _fps = framesSinceFps * 1000.0 / Math.Max(1, tick - lastFpsTick);
                            }
                            framesSinceFps = 0;
                            lastFpsTick = tick;
                        }
                    }
                    return true;
                }
            }
        }

        /// <summary>单帧：检测 → 跟踪 → 计数 → 叠加 → 快照。</summary>
        private void ProcessFrame(Mat frame, CancellationToken ct)
        {
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            var boxes = _detector.Detect(frame);
            boxes = _detector.Nms(boxes);

            var tracks = _tracker.Update(boxes, nowMs);
            var metrics = _counting.Update(tracks, frame.Width, frame.Height, nowMs);
            lock (_stateLock)
            {
                _frameCount++;
                metrics.FrameCount = _frameCount;
                metrics.Fps = _fps;
            }

            byte[] snapshot = null;
            if (_config.DrawOverlay)
            {
                using (var vis = DrawOverlay(frame, tracks, metrics))
                {
                    Cv2.ImEncode(".jpg", vis, out snapshot,
                        new[] { (int)ImwriteFlags.JpegQuality, _config.JpegQuality });
                }
            }

            lock (_stateLock)
            {
                _metrics = metrics;
                _latestBoxes = boxes;
                _latestTracks = tracks;
            }
            if (snapshot != null)
            {
                Interlocked.Exchange(ref _latestSnapshot, snapshot);
            }
        }

        /// <summary>绘制叠加层：检测框 + TrackId + 轨迹 + 虚拟线 + ROI + 指标信息条。</summary>
        /// <returns>新 Mat（调用方负责 Dispose）</returns>
        private Mat DrawOverlay(Mat frame, List<TrackTarget> tracks, VisionMetrics metrics)
        {
            var canvas = frame.Clone();

            // ROI 多边形（半透明填充 + 边框）
            var zone = _config.Zone;
            if (zone?.EnableRegion == true && zone.Region != null && zone.Region.Count >= 3)
            {
                var pts = new Point[zone.Region.Count];
                for (int i = 0; i < zone.Region.Count; i++)
                {
                    pts[i] = new Point((int)(zone.Region[i].X * canvas.Width),
                                       (int)(zone.Region[i].Y * canvas.Height));
                }
                using (var overlay = canvas.Clone())
                {
                    Cv2.FillPoly(overlay, new[] { pts }, new Scalar(120, 60, 20));
                    Cv2.AddWeighted(overlay, 0.25, canvas, 0.75, 0, canvas);
                }
                Cv2.Polylines(canvas, new[] { pts }, true, new Scalar(60, 140, 240), 2);
            }

            // 虚拟线
            if (zone?.EnableLine == true && zone.LineStart != null && zone.LineEnd != null)
            {
                var a = new Point((int)(zone.LineStart.X * canvas.Width), (int)(zone.LineStart.Y * canvas.Height));
                var b = new Point((int)(zone.LineEnd.X * canvas.Width), (int)(zone.LineEnd.Y * canvas.Height));
                Cv2.Line(canvas, a, b, new Scalar(0, 200, 255), 3);
                Cv2.PutText(canvas, "A", a, HersheyFonts.HersheySimplex, 0.7, new Scalar(0, 200, 255), 2);
                Cv2.PutText(canvas, "B", b, HersheyFonts.HersheySimplex, 0.7, new Scalar(0, 200, 255), 2);
            }

            // 轨迹 + 检测框 + TrackId
            foreach (var t in tracks)
            {
                if (t.Trail.Count >= 2)
                {
                    var trailPts = new Point[t.Trail.Count];
                    for (int i = 0; i < t.Trail.Count; i++)
                    {
                        trailPts[i] = new Point((int)t.Trail[i].X, (int)t.Trail[i].Y);
                    }
                    Cv2.Polylines(canvas, new[] { trailPts }, false, new Scalar(255, 200, 0), 1);
                }

                var box = t.Box;
                var tl = new Point((int)box.X, (int)box.Y);
                var br = new Point((int)(box.X + box.Width), (int)(box.Y + box.Height));
                var color = t.LostFrames > 0 ? new Scalar(0, 165, 255) : new Scalar(0, 255, 0);
                Cv2.Rectangle(canvas, tl, br, color, 2);
                Cv2.PutText(canvas, "#" + t.TrackId + " " + box.Confidence.ToString("F2"),
                    new Point(tl.X, Math.Max(12, tl.Y - 6)),
                    HersheyFonts.HersheySimplex, 0.5, color, 1);
            }

            // 顶部信息条
            string info = string.Format("人数 {0} | 进 {1} | 出 {2} | 滞留 {3} | 拥挤 {4:F2} | {5:F0} FPS",
                metrics.CurrentCount, metrics.EnterCount, metrics.LeaveCount,
                metrics.RegionCount, metrics.CrowdLevel, metrics.Fps);
            Cv2.Rectangle(canvas, new Rect(0, 0, canvas.Width, 26), new Scalar(0, 0, 0), -1);
            Cv2.PutText(canvas, info, new Point(6, 19), HersheyFonts.HersheySimplex, 0.6,
                new Scalar(255, 255, 255), 1);

            return canvas;
        }

        public void Dispose()
        {
            Stop();
            _detector?.Dispose();
        }
    }
}
