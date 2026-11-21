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
    /// 抽帧 → 共享推理池 YOLO 检测 → ByteTrack 跟踪 → 事件引擎（区域进入/离开/滞留 + 越线）
    /// → 生成最新快照（JPEG）与实时指标。
    ///
    /// 检测、跟踪、事件在检测线程上串行执行；绘图与 JPEG 编码由独立的限频渲染线程负责，
    /// 不再阻塞检测（旧实现每帧都叠框编码）。
    /// 后台线程运行，支持取消与断流重连。
    /// </summary>
    public class VisionTask : IDisposable
    {
        private static readonly ILog logger = LogManager.GetLogger("Vision");
        private const int RecentEventCapacity = 64;

        /// <summary>任务标识（通常为通道编码）</summary>
        public string TaskId { get; }

        /// <summary>媒体流地址</summary>
        public string Url { get; }

        /// <summary>任务运行状态（volatile：Start/Stop 与 RunLoop 跨线程读写）</summary>
        private volatile string _status = "idle";
        public string Status => _status;

        /// <summary>任务自然结束（断流重连耗尽/异常）时触发，参数为 TaskId；由宿主负责清理点播会话。</summary>
        public event Action<string> Completed;

        /// <summary>产生业务事件时触发（检测线程调用，回调不得阻塞）。</summary>
        public event Action<string, IReadOnlyList<VisionEvent>> Events;

        /// <summary>业务事件 + 当帧联动截图（JPEG，事件低频，编码开销可接受）。</summary>
        public event Action<string, IReadOnlyList<VisionEvent>, byte[]> EventsWithSnapshot;

        /// <summary>最近错误信息（Status=running 时为 null）</summary>
        public string Error { get; private set; }

        private readonly VisionTaskConfig _config;
        private readonly VisionInferencePool _pool;
        private readonly ByteTrackLite _tracker;
        private readonly VisionEventEngine _events;
        private readonly object _startStopLock = new object();

        private CancellationTokenSource _cts;
        private Task _runTask;
        private Task _renderTask;
        private volatile byte[] _latestSnapshot;
        private readonly object _stateLock = new object();
        private VisionMetrics _metrics = new VisionMetrics();
        private List<DetectionBox> _latestBoxes = new List<DetectionBox>();
        private List<TrackTarget> _latestTracks = new List<TrackTarget>();
        private readonly List<VisionEvent> _recentEvents = new List<VisionEvent>();
        private readonly object _eventLock = new object();
        private long _frameCount;
        private double _fps;

        // 渲染线程与检测线程共享的最新源帧（检测线程每抽样帧克隆一份，渲染线程低频取用）
        private Mat _renderFrame;
        private readonly object _renderGate = new object();

        public VisionTask(string taskId, VisionTaskConfig config, VisionInferencePool pool)
        {
            TaskId = taskId;
            _config = config ?? new VisionTaskConfig();
            Url = _config.Url;
            _pool = pool ?? throw new ArgumentNullException(nameof(pool));
            // 参数钳制：避免手工改配置导致除零/非法参数
            if (_config.SampleEvery < 1) { _config.SampleEvery = 1; }
            if (_config.JpegQuality < 1 || _config.JpegQuality > 100) { _config.JpegQuality = 80; }
            if (_config.MaxLostFrames < 0) { _config.MaxLostFrames = 30; }
            if (_config.AntiFlickerMs < 0) { _config.AntiFlickerMs = 0; }
            if (_config.DebounceMs < 0) { _config.DebounceMs = 500; }
            if (_config.DwellMs < 0) { _config.DwellMs = 0; }
            if (_config.EventCooldownMs < 0) { _config.EventCooldownMs = 0; }
            if (_config.HysteresisPixels < 0) { _config.HysteresisPixels = 0; }
            if (_config.OverlayIntervalMs < 50) { _config.OverlayIntervalMs = 200; }

            _tracker = new ByteTrackLite(_config.MaxLostFrames, matchIoUThreshold: 0.3f,
                missingTimeoutMs: _config.MissingTrackTimeoutMs);
            _events = new VisionEventEngine(taskId, _config.Zone, _config);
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

        /// <summary>最近产生的业务事件（最新在前，上限 64 条）。</summary>
        public List<VisionEvent> RecentEvents
        {
            get { lock (_eventLock) { return new List<VisionEvent>(_recentEvents); } }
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
                if (_config.DrawOverlay)
                {
                    _renderTask = Task.Run(() => RenderLoop(_cts.Token));
                }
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
                    _renderTask?.Wait(TimeSpan.FromSeconds(3));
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
                    _renderTask = null;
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
                        _events.Reset();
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

        /// <summary>单帧：检测 → 跟踪 → 事件引擎 → 渲染帧缓存。</summary>
        private void ProcessFrame(Mat frame, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long frameIndex = Interlocked.Increment(ref _frameCount);

            var det = _config.Detection ?? new DetectionOptions();
            List<DetectionBox> boxes;
            using (_pool.Lease(det, out var detector))
            {
                boxes = detector.Detect(frame, det); // 已含 NMS
            }

            var tracks = _tracker.Update(boxes, nowMs);
            var result = _events.Update(tracks, frame.Width, frame.Height, nowMs, frameIndex);
            lock (_stateLock)
            {
                result.Metrics.FrameCount = frameIndex;
                result.Metrics.Fps = _fps;
                _metrics = result.Metrics;
                _latestBoxes = boxes;
                _latestTracks = tracks;
            }

            if (_config.DrawOverlay)
            {
                UpdateRenderFrame(frame);
            }

            if (result.Events.Count > 0)
            {
                byte[] snapshotJpeg = null;
                if (_config.DrawOverlay)
                {
                    snapshotJpeg = EncodeFrame(frame);
                }
                PublishEvents(result.Events, snapshotJpeg);
            }
        }

        /// <summary>把当前 BGR 帧编码为 JPEG（事件联动截图，不带叠加层）。</summary>
        private byte[] EncodeFrame(Mat frame)
        {
            try
            {
                byte[] jpeg;
                Cv2.ImEncode(".jpg", frame, out jpeg,
                    new[] { (int)ImwriteFlags.JpegQuality, _config.JpegQuality });
                return jpeg;
            }
            catch (Exception ex)
            {
                logger.Warn($"VisionTask[{TaskId}] 事件截图编码异常: {ex.Message}");
                return null;
            }
        }

        /// <summary>缓存一帧源图（克隆）供渲染线程低频取用；旧帧立即释放。</summary>
        private void UpdateRenderFrame(Mat frame)
        {
            Mat clone = frame.Clone();
            lock (_renderGate)
            {
                Mat old = _renderFrame;
                _renderFrame = clone;
                old?.Dispose();
            }
        }

        /// <summary>限频渲染线程：取最新源帧 → 叠框 → JPEG 编码，期间检测线程不等待。</summary>
        private void RenderLoop(CancellationToken ct)
        {
            int interval = _config.OverlayIntervalMs;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    Mat source = null;
                    List<TrackTarget> tracks;
                    VisionMetrics metrics;
                    lock (_renderGate)
                    {
                        if (_renderFrame != null)
                        {
                            source = _renderFrame.Clone();
                        }
                    }
                    if (source != null)
                    {
                        using (source)
                        {
                            lock (_stateLock)
                            {
                                tracks = _latestTracks;
                                metrics = _metrics;
                            }
                            using (Mat canvas = DrawOverlay(source, tracks ?? new List<TrackTarget>(),
                                metrics ?? new VisionMetrics()))
                            {
                                byte[] snapshot;
                                Cv2.ImEncode(".jpg", canvas, out snapshot,
                                    new[] { (int)ImwriteFlags.JpegQuality, _config.JpegQuality });
                                if (snapshot != null)
                                {
                                    Interlocked.Exchange(ref _latestSnapshot, snapshot);
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger.Warn($"VisionTask[{TaskId}] 渲染帧异常: {ex.Message}");
                }
                if (ct.WaitHandle.WaitOne(interval))
                {
                    break; // 取消
                }
            }
        }

        /// <summary>绘制叠加层：检测框 + TrackId + 轨迹 + 虚拟线 + ROI + 指标信息条（直接在传入画布上绘制）。</summary>
        private Mat DrawOverlay(Mat canvas, List<TrackTarget> tracks, VisionMetrics metrics)
        {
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

        /// <summary>事件入环 + 广播（回调异常只记日志，不影响检测循环）。</summary>
        private void PublishEvents(List<VisionEvent> events, byte[] snapshotJpeg)
        {
            lock (_eventLock)
            {
                for (int i = events.Count - 1; i >= 0; i--)
                {
                    _recentEvents.Insert(0, events[i]);
                }
                while (_recentEvents.Count > RecentEventCapacity)
                {
                    _recentEvents.RemoveAt(_recentEvents.Count - 1);
                }
            }
            try
            {
                Events?.Invoke(TaskId, events);
                EventsWithSnapshot?.Invoke(TaskId, events, snapshotJpeg);
            }
            catch (Exception ex)
            {
                logger.Warn($"VisionTask[{TaskId}] 事件回调异常: {ex.Message}");
            }
        }

        public void Dispose()
        {
            Stop();
            lock (_renderGate)
            {
                _renderFrame?.Dispose();
                _renderFrame = null;
            }
        }
    }
}
