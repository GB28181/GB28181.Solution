using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using GB28181.Server.Data;
using GB28181.Server.OpenApi.Core;
using GB28181.Server.OpenApi.Models;
using GB28181.Servers;
using VideoVision.AI;
using VideoVision.Models;
using VideoVision.Pipeline;
using Microsoft.AspNetCore.Mvc;

namespace GB28181.Server.OpenApi.Controllers
{
    /// <summary>
    /// 图像识别 RESTful 接口（/open/api/vision/*）。
    /// 两种识别方式：
    ///   1. OpenCV 检测：自动点播拿 SSRC → 拉 HTTP-FLV → YOLO 检测 + 跟踪 + 虚拟线/ROI 计数 → 快照/指标输出；
    ///   2. AI 大模型识别：OpenAI 兼容视觉模型，抓当前帧 → 上传识别 → 结果列表。
    /// 识别参数与大模型配置持久化在 Config/vision.json（VisionConfigStore）。
    /// </summary>
    [ApiController]
    [Route("open/api/vision")]
    public class VisionController : ControllerBase
    {
        private static readonly ILog logger = LogManager.GetLogger("RpcServer");

        private readonly ISIPServiceDirector _sip;
        private readonly VisionTaskManager _manager;

        // 每个通道已建立的识别点播会话（供保活 / LLM 抓帧 / 停止清理）
        private static readonly Dictionary<string, LiveCtx> _live = new Dictionary<string, LiveCtx>();
        private static readonly object _liveLock = new object();

        // 每个通道最近的 LLM 识别结果（上限 30 条）
        private static readonly Dictionary<string, List<VisionLlmResult>> _llmResults = new Dictionary<string, List<VisionLlmResult>>();
        private static readonly object _llmLock = new object();

        public VisionController(ISIPServiceDirector sip, VisionTaskManager manager)
        {
            _sip = sip;
            _manager = manager;
        }

        private class LiveCtx
        {
            public string Gbid;
            public string SsrcHex;
            public string SessionId;
            public int Sequence;
            public Timer KeepTimer;
        }

        /* ============================================================
         * OpenCV 检测
         * ============================================================ */

        /// <summary>启动识别任务：校验设备 → 点播拿 SSRC → 拼 FLV 地址 → 后台检测。</summary>
        [HttpPost("start")]
        public async Task<RespResultData> Start([FromBody] VisionStartRequest req)
        {
            try
            {
                string gbid = req?.DeviceId ?? string.Empty;
                if (string.IsNullOrWhiteSpace(gbid))
                {
                    return RespResult.Faild("缺少 deviceId（通道编码）", ResponseCode.DATA_ERROR);
                }
                if (_manager.Get(gbid) != null && _manager.Get(gbid).Status == "running")
                {
                    return RespResult.Faild("该通道已有识别任务在运行", ResponseCode.REPEAT);
                }

                // 设备必须先注册
                var monitor = _sip.GetTargetMonitorService(gbid);
                if (monitor == null)
                {
                    return RespResult.Faild("设备未注册或不可寻址: " + gbid, ResponseCode.NOT_FOUND);
                }

                // 当前流媒体服务器（决定点播收流地址与播放基址）
                var ms = await MediaServerStore.GetActiveAsync();
                if (ms == null)
                {
                    return RespResult.Faild("未配置流媒体服务器", ResponseCode.NOT_FOUND);
                }
                if (string.IsNullOrWhiteSpace(ms.MediaIp) || ms.RtpPort <= 0)
                {
                    return RespResult.Faild("流媒体服务器未配置收流地址（mediaIp/rtpPort）", ResponseCode.DATA_ERROR);
                }

                // 发起点播拿 SSRC（远端设备用对外收流地址）
                string recvIp = RtpReceiveIp.Choose(ms, ms.MediaIp,
                    monitor.RemoteEndPoint == null ? null : monitor.RemoteEndPoint.ToHost());
                var (ok, msg, ssrc, sessionId, sequence) = StartLiveInternal(gbid, recvIp, ms.RtpPort);
                if (!ok)
                {
                    return RespResult.Faild(msg);
                }
                string ssrcHex = ssrc.ToString("X8");

                // 拼 HTTP-FLV 播放地址（内置流媒体 / ZLM 路径兼容）
                var play = await MediaCapability.GetPlayUrlAsync(ssrcHex);
                if (!play.Success || string.IsNullOrWhiteSpace(play.FlvUrl))
                {
                    return RespResult.Faild("获取播放地址失败：" + play.Message);
                }

                // 组装识别任务配置：默认参数（vision.json）+ 请求覆盖
                var settings = VisionConfigStore.Load();
                var det = settings.Detection ?? new VisionDetectionSettings();
                var detectionOptions = new DetectionOptions
                {
                    ModelPath = det.ModelPath,
                    ConfidenceThreshold = req.Confidence > 0 ? req.Confidence : det.Confidence,
                    NmsIoUThreshold = req.NmsIoU > 0 ? req.NmsIoU : det.NmsIoU,
                    InputSize = det.InputSize > 0 ? det.InputSize : 640,
                    ClassFilter = (req.ClassFilter != null && req.ClassFilter.Count > 0) ? req.ClassFilter : det.ClassFilter
                };
                var taskConfig = new VisionTaskConfig
                {
                    Url = play.FlvUrl,
                    SampleEvery = req.SampleEvery > 0 ? req.SampleEvery : det.SampleEvery,
                    JpegQuality = req.JpegQuality > 0 ? req.JpegQuality : 80,
                    MaxLostFrames = req.MaxLostFrames > 0 ? req.MaxLostFrames : 30,
                    Zone = req.Zone,
                    Detection = detectionOptions
                };

                if (!_manager.Start(gbid, taskConfig))
                {
                    // 任务创建失败（如模型缺失/加载异常）：释放刚建立的点播会话，避免泄漏
                    if (!string.IsNullOrEmpty(sessionId))
                    {
                        try
                        {
                            _sip.Stop(gbid, sessionId);
                            _sip.RemoveLiveSession(gbid, sessionId);
                            _sip.RemoveKeepAlive(gbid + "," + sessionId);
                        }
                        catch (Exception ex)
                        {
                            logger.Warn("Vision.Start 回滚点播异常: " + ex.Message);
                        }
                    }
                    return RespResult.Faild("启动识别任务失败（内部错误）");
                }

                // 登记点播会话（保活 + LLM 抓帧复用）
                RegisterLive(gbid, ssrcHex, sessionId, sequence);
                // 任务自然结束（断流重连耗尽/异常）时自动释放点播会话与保活
                var task = _manager.Get(gbid);
                if (task != null)
                {
                    task.Completed += OnVisionTaskCompleted;
                }
                logger.Info($"Vision.Start: gbid={gbid} ssrc={ssrcHex} url={play.FlvUrl}");

                return RespResult.Sucess(new
                {
                    taskId = gbid,
                    ssrc = ssrcHex,
                    url = play.FlvUrl,
                    sampleEvery = taskConfig.SampleEvery,
                    status = "running"
                });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>停止识别任务（同时结束点播会话）。</summary>
        [HttpPost("stop")]
        public RespResultData Stop([FromBody] VisionIdRequest req)
        {
            try
            {
                string gbid = req?.DeviceId ?? string.Empty;
                if (string.IsNullOrWhiteSpace(gbid))
                {
                    return RespResult.Faild("缺少 deviceId", ResponseCode.DATA_ERROR);
                }
                bool stopped = _manager.Stop(gbid);
                StopLive(gbid);
                return RespResult.Sucess(new { success = true, stopped });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>查询任务状态：运行状态 + 实时指标 + 最近目标列表。</summary>
        [HttpGet("status")]
        public RespResultData Status(string deviceId)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(deviceId))
                {
                    return RespResult.Faild("缺少 deviceId", ResponseCode.DATA_ERROR);
                }
                var task = _manager.Get(deviceId);
                if (task == null)
                {
                    return RespResult.Faild("该通道没有识别任务", ResponseCode.NOT_FOUND);
                }
                var boxes = task.LatestBoxes.Select(b => new
                {
                    b.X, b.Y, b.Width, b.Height, b.Confidence, b.ClassId, b.ClassName
                }).ToList();
                return RespResult.Sucess(new
                {
                    status = task.Status,
                    error = task.Error,
                    metrics = task.Metrics,
                    targets = boxes,
                    snapshotAvailable = task.LatestSnapshot != null
                });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>获取最新叠加快照（JPEG）。</summary>
        [HttpGet("snapshot")]
        public IActionResult Snapshot(string deviceId)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(deviceId))
                {
                    return BadRequest("缺少 deviceId");
                }
                var task = _manager.Get(deviceId);
                var snap = task?.LatestSnapshot;
                if (snap == null)
                {
                    return NotFound("暂无快照（任务未运行或尚未产生画面）");
                }
                return File(snap, "image/jpeg");
            }
            catch (Exception ex)
            {
                return BadRequest(ex.Message);
            }
        }

        /* ============================================================
         * 配置（识别默认参数 + 大模型配置）
         * ============================================================ */

        /// <summary>读取识别配置（检测默认参数 + 大模型配置列表）。</summary>
        [HttpGet("config")]
        public RespResultData Config()
        {
            return RespResult.Sucess(VisionConfigStore.Load());
        }

        /// <summary>保存识别配置（全量覆盖，由前端整体提交）。</summary>
        [HttpPost("config")]
        public RespResultData SaveConfig([FromBody] VisionSettings settings)
        {
            try
            {
                if (settings == null)
                {
                    return RespResult.Faild("请求参数为空", ResponseCode.DATA_ERROR);
                }
                VisionConfigStore.Save(settings);
                return RespResult.Sucess(new { success = true });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>大模型配置列表（仅启用的也可通过 config 获取）。</summary>
        [HttpGet("llm-configs")]
        public RespResultData LlmConfigs()
        {
            return RespResult.Sucess(VisionConfigStore.Load().LlmConfigs ?? new List<VisionLlmConfig>());
        }

        /// <summary>保存/更新一条大模型配置（Id 为空视为新增）。</summary>
        [HttpPost("llm-config-save")]
        public RespResultData LlmConfigSave([FromBody] VisionLlmConfig cfg)
        {
            try
            {
                if (cfg == null)
                {
                    return RespResult.Faild("请求参数为空", ResponseCode.DATA_ERROR);
                }
                if (string.IsNullOrWhiteSpace(cfg.Name) || string.IsNullOrWhiteSpace(cfg.BaseUrl) || string.IsNullOrWhiteSpace(cfg.Model))
                {
                    return RespResult.Faild("名称、API 地址、模型名必填", ResponseCode.DATA_ERROR);
                }
                var settings = VisionConfigStore.Load();
                var list = settings.LlmConfigs ?? new List<VisionLlmConfig>();
                if (string.IsNullOrWhiteSpace(cfg.Id))
                {
                    cfg.Id = "llm-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                    list.Add(cfg);
                }
                else
                {
                    var idx = list.FindIndex(x => x.Id == cfg.Id);
                    if (idx < 0)
                    {
                        list.Add(cfg);
                    }
                    else
                    {
                        list[idx] = cfg;
                    }
                }
                settings.LlmConfigs = list;
                VisionConfigStore.Save(settings);
                return RespResult.Sucess(new { id = cfg.Id });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>删除一条大模型配置。</summary>
        [HttpPost("llm-config-delete")]
        public RespResultData LlmConfigDelete([FromBody] VisionIdRequest req)
        {
            try
            {
                string id = req?.Id ?? string.Empty;
                if (string.IsNullOrWhiteSpace(id))
                {
                    return RespResult.Faild("缺少 id", ResponseCode.DATA_ERROR);
                }
                var settings = VisionConfigStore.Load();
                var list = settings.LlmConfigs ?? new List<VisionLlmConfig>();
                list.RemoveAll(x => x.Id == id);
                settings.LlmConfigs = list;
                VisionConfigStore.Save(settings);
                return RespResult.Sucess(new { success = true });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /* ============================================================
         * AI 大模型识别
         * ============================================================ */

        /// <summary>执行一次大模型识别：抓当前帧（识别任务在跑则用其流，否则临时点播）→ 调模型 → 存结果。</summary>
        [HttpPost("llm-run")]
        public async Task<RespResultData> LlmRun([FromBody] VisionLlmRunRequest req)
        {
            try
            {
                string gbid = req?.DeviceId ?? string.Empty;
                string configId = req?.ConfigId ?? string.Empty;
                if (string.IsNullOrWhiteSpace(gbid))
                {
                    return RespResult.Faild("缺少 deviceId", ResponseCode.DATA_ERROR);
                }
                if (string.IsNullOrWhiteSpace(configId))
                {
                    return RespResult.Faild("缺少 configId（大模型配置）", ResponseCode.DATA_ERROR);
                }
                if (_sip.GetTargetMonitorService(gbid) == null)
                {
                    return RespResult.Faild("设备未注册或不可寻址: " + gbid, ResponseCode.NOT_FOUND);
                }

                var cfg = (VisionConfigStore.Load().LlmConfigs ?? new List<VisionLlmConfig>())
                    .FirstOrDefault(x => x.Id == configId);
                if (cfg == null)
                {
                    return RespResult.Faild("大模型配置不存在: " + configId, ResponseCode.NOT_FOUND);
                }

                // 抓当前帧：优先复用识别任务的点播流；否则临时点播
                byte[] jpeg;
                string ssrcHex = GetLiveSsrc(gbid);
                bool tempLive = false;
                if (string.IsNullOrEmpty(ssrcHex))
                {
                    var ms = await MediaServerStore.GetActiveAsync();
                    if (ms == null || string.IsNullOrWhiteSpace(ms.MediaIp) || ms.RtpPort <= 0)
                    {
                        return RespResult.Faild("流媒体服务器未配置收流地址", ResponseCode.DATA_ERROR);
                    }
                    var (ok, msg, ssrc, sessionId, _) = StartLiveInternal(gbid,
                        RtpReceiveIp.Choose(ms, ms.MediaIp,
                            _sip.GetTargetMonitorService(gbid)?.RemoteEndPoint?.ToHost()), ms.RtpPort);
                    if (!ok)
                    {
                        return RespResult.Faild("抓帧点播失败：" + msg);
                    }
                    ssrcHex = ssrc.ToString("X8");
                    RegisterLive(gbid, ssrcHex, sessionId, 0);
                    tempLive = true;
                }

                MediaCapability.SnapResult snap;
                try
                {
                    snap = await MediaCapability.CaptureSnapshotAsync(ssrcHex, 5000);
                }
                catch (Exception ex)
                {
                    return RespResult.Faild("抓帧异常：" + ex.Message);
                }
                finally
                {
                    if (tempLive)
                    {
                        StopLive(gbid); // 临时点播无论成功失败都释放
                    }
                }
                if (!snap.Success || snap.Image == null)
                {
                    return RespResult.Faild("抓帧失败：" + snap.Message);
                }
                jpeg = snap.Image;

                // 调模型
                var client = new VisionLlmClient(cfg);
                var result = await client.RecognizeAsync(jpeg, req.Prompt, CancellationToken.None);

                // 存结果（每通道最多 30 条；仅保留最近 10 条的快照，避免内存膨胀）
                lock (_llmLock)
                {
                    if (!_llmResults.TryGetValue(gbid, out var list))
                    {
                        list = new List<VisionLlmResult>();
                        _llmResults[gbid] = list;
                    }
                    list.Add(result);
                    if (list.Count > 30)
                    {
                        list.RemoveRange(0, list.Count - 30);
                    }
                    for (int i = 0; i < list.Count - 10; i++)
                    {
                        list[i].SnapshotJpeg = null;
                    }
                }

                return RespResult.Sucess(new
                {
                    success = result.Success,
                    content = result.Content,
                    error = result.Error,
                    costMs = result.CostMs,
                    timestampMs = result.TimestampMs
                });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>最近的大模型识别结果列表（每通道最多 30 条）。</summary>
        [HttpGet("llm-results")]
        public RespResultData LlmResults(string deviceId)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(deviceId))
                {
                    return RespResult.Faild("缺少 deviceId", ResponseCode.DATA_ERROR);
                }
                lock (_llmLock)
                {
                    if (!_llmResults.TryGetValue(deviceId, out var list))
                    {
                        return RespResult.Sucess(new List<VisionLlmResult>());
                    }
                    // 返回脱敏结果（不含快照字节，前端另取 snapshot）
                    var slim = list.Select(r => new
                    {
                        r.ConfigId,
                        r.ConfigName,
                        r.Model,
                        r.Content,
                        r.Success,
                        r.Error,
                        r.CostMs,
                        r.TimestampMs
                    }).ToList();
                    return RespResult.Sucess(slim);
                }
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>获取某次 LLM 识别所用帧快照（index 为结果列表下标，缺省取最新）。</summary>
        [HttpGet("llm-snapshot")]
        public IActionResult LlmSnapshot(string deviceId, int index = -1)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(deviceId))
                {
                    return BadRequest("缺少 deviceId");
                }
                lock (_llmLock)
                {
                    if (!_llmResults.TryGetValue(deviceId, out var list) || list.Count == 0)
                    {
                        return NotFound("暂无识别结果");
                    }
                    int idx = index >= 0 && index < list.Count ? index : list.Count - 1;
                    var r = list[idx];
                    if (r.SnapshotJpeg == null)
                    {
                        return NotFound("该条结果无快照");
                    }
                    return File(r.SnapshotJpeg, "image/jpeg");
                }
            }
            catch (Exception ex)
            {
                return BadRequest(ex.Message);
            }
        }

        /* ============================================================
         * 内部：点播 / 保活 / 会话登记
         * ============================================================ */

        /// <summary>点播内部实现（与 VideoController.Live 逻辑一致）。</summary>
        private (bool ok, string msg, uint ssrc, string sessionId, int sequence) StartLiveInternal(
            string gbid, string recvIp, int recvPort)
        {
            LiveSessionInfo live = _sip.ReserveLiveSession(gbid, out bool canNegotiate);
            if (live != null)
            {
                bool sameTarget = string.Equals(live.RecvIp ?? string.Empty, recvIp ?? string.Empty,
                                                StringComparison.OrdinalIgnoreCase)
                                  && live.RecvPort == recvPort;
                if (!sameTarget)
                {
                    if (_sip.Stop(gbid, live.SessionId))
                    {
                        PlaySessionRecorder.RecordStop(live.SessionId, "BYE");
                    }
                    _sip.RemoveLiveSession(gbid, live.SessionId);
                    live = _sip.ReserveLiveSession(gbid, out canNegotiate);
                }
                if (live != null)
                {
                    return (true, "复用已有会话", live.Ssrc, live.SessionId, live.Sequence);
                }
            }
            if (!canNegotiate)
            {
                return (false, "同通道会话正在建立中，请稍后重试: " + gbid, 0, "", 0);
            }

            var task = _sip.RealVideoReq(gbid, new[] { recvPort }, recvIp);
            if (task == null)
            {
                _sip.AbortLiveSession(gbid);
                return (false, "设备未应答或拒绝了点播请求（超时或回非 2xx）: " + gbid, 0, "", 0);
            }
            task.Wait(TimeSpan.FromSeconds(25));
            if (task.IsFaulted || !task.IsCompleted)
            {
                _sip.AbortLiveSession(gbid);
                return (false, "等待设备响应失败或超时: " + gbid, 0, "", 0);
            }
            if (task.Result == null)
            {
                _sip.AbortLiveSession(gbid);
                return (false, "设备未应答点播请求（超时或回非 2xx）: " + gbid, 0, "", 0);
            }

            string mediaIp = task.Result.Item1;
            int mediaPort = task.Result.Item2;
            GB28181.SIPHeader sipHeader = task.Result.Item3;
            string sessionId = sipHeader?.CallId ?? "";
            int sequence = sipHeader?.CSeq ?? 0;
            uint ssrc = _sip.GetSessionSsrc(gbid);

            _sip.CompleteLiveSession(gbid, new LiveSessionInfo
            {
                SessionId = sessionId,
                Ipaddr = mediaIp,
                Port = mediaPort,
                Ssrc = ssrc,
                Sequence = sequence,
                LastUsed = DateTime.Now,
                RecvIp = recvIp,
                RecvPort = recvPort
            });
            return (true, "OK", ssrc, sessionId, sequence);
        }

        /// <summary>登记点播会话并启动保活（15 秒间隔刷新）。</summary>
        private void RegisterLive(string gbid, string ssrcHex, string sessionId, int sequence)
        {
            lock (_liveLock)
            {
                StopLiveNoLock(gbid); // 清理旧会话
                string key = gbid + "," + sessionId;
                _sip.SetKeepAlive(key, 0);
                var ctx = new LiveCtx { Gbid = gbid, SsrcHex = ssrcHex, SessionId = sessionId, Sequence = sequence };
                ctx.KeepTimer = new Timer(_ =>
                {
                    try
                    {
                        if (_sip.ContainsKeepAlive(key))
                        {
                            _sip.SetKeepAlive(key);
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.Warn("Vision 保活异常: " + ex.Message);
                    }
                }, null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
                _live[gbid] = ctx;
            }
        }

        /// <summary>识别任务自然结束时回调：释放该通道的点播会话与保活定时器。</summary>
        private void OnVisionTaskCompleted(string gbid)
        {
            try
            {
                logger.Info($"Vision 任务自然结束，释放点播会话: gbid={gbid}");
                StopLive(gbid);
            }
            catch (Exception ex)
            {
                logger.Warn("Vision 任务结束清理点播异常: " + ex.Message);
            }
        }

        /// <summary>结束点播会话并停止保活。</summary>
        private void StopLive(string gbid)
        {
            lock (_liveLock)
            {
                StopLiveNoLock(gbid);
            }
        }

        private void StopLiveNoLock(string gbid)
        {
            if (!_live.TryGetValue(gbid, out var ctx))
            {
                return;
            }
            ctx.KeepTimer?.Dispose();
            _live.Remove(gbid);
            try
            {
                _sip.Stop(ctx.Gbid, ctx.SessionId);
                _sip.RemoveLiveSession(ctx.Gbid, ctx.SessionId);
                _sip.RemoveKeepAlive(ctx.Gbid + "," + ctx.SessionId);
                PlaySessionRecorder.RecordStop(ctx.SessionId, "BYE");
            }
            catch (Exception ex)
            {
                logger.Warn("Vision 停止点播异常: " + ex.Message);
            }
        }

        private static string GetLiveSsrc(string gbid)
        {
            lock (_liveLock)
            {
                return _live.TryGetValue(gbid, out var ctx) ? ctx.SsrcHex : null;
            }
        }
    }

    // ============================================================ 请求 DTO

    /// <summary>识别任务启动请求。</summary>
    public class VisionStartRequest
    {
        /// <summary>设备/通道编码</summary>
        public string DeviceId { get; set; }

        /// <summary>置信度阈值（0~1，缺省用 vision.json）</summary>
        public float Confidence { get; set; }

        /// <summary>NMS IoU（0~1，缺省用 vision.json）</summary>
        public float NmsIoU { get; set; }

        /// <summary>抽样间隔（每 N 帧检测一次）</summary>
        public int SampleEvery { get; set; }

        /// <summary>快照 JPEG 质量（1~100）</summary>
        public int JpegQuality { get; set; }

        /// <summary>跟踪丢失回收帧数</summary>
        public int MaxLostFrames { get; set; }

        /// <summary>类别过滤（缺省 [0] person）</summary>
        public List<int> ClassFilter { get; set; }

        /// <summary>计数区域配置（虚拟线 / ROI，可画可不画）</summary>
        public CountingZone Zone { get; set; }
    }

    /// <summary>通用 ID 请求（deviceId 或 id）。</summary>
    public class VisionIdRequest
    {
        public string DeviceId { get; set; }
        public string Id { get; set; }
    }

    /// <summary>大模型识别执行请求。</summary>
    public class VisionLlmRunRequest
    {
        /// <summary>设备/通道编码</summary>
        public string DeviceId { get; set; }

        /// <summary>大模型配置 ID</summary>
        public string ConfigId { get; set; }

        /// <summary>附加识别指令（可为空）</summary>
        public string Prompt { get; set; }
    }
}
