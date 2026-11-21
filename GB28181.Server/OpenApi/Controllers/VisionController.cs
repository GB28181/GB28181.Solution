using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using GB28181.Server.Data;
using GB28181.Server.OpenApi.Core;
using GB28181.Server.OpenApi.Models;
using GB28181.Servers;
using VideoVision.AI;
using VideoVision.Detection;
using VideoVision.Imaging;
using VideoVision.Models;
using VideoVision.Pipeline;
using VideoVision.Scenes;
using Microsoft.AspNetCore.Mvc;

namespace GB28181.Server.OpenApi.Controllers
{
    /// <summary>
    /// 图像识别 RESTful 接口（/open/api/vision/*）。
    /// 两种识别方式：
    ///   1. OpenCV 检测：自动点播拿 SSRC → 拉 HTTP-FLV → YOLO 检测 + 跟踪 + 虚拟线/ROI 计数 → 快照/指标输出；
    ///   2. AI 大模型识别：OpenAI 兼容视觉模型，抓当前帧 → 上传识别 → 结果列表。
    /// 识别参数持久化在 gb_system_config.vision_config（VisionConfigStore）；
    /// 大模型配置持久化在 gb_vision_model 表（VisionModelRepository）。
    /// </summary>
    [ApiController]
    [Route("open/api/vision")]
    public class VisionController : ControllerBase
    {
        private static readonly ILog logger = LogManager.GetLogger("RpcServer");

        private readonly ISIPServiceDirector _sip;
        private readonly VisionTaskManager _manager;
        private readonly VideoVision.Detection.VisionInferencePool _pool;

        // 每个通道已建立的识别点播会话（供保活 / LLM 抓帧 / 停止清理）
        private static readonly Dictionary<string, LiveCtx> _live = new Dictionary<string, LiveCtx>();
        private static readonly object _liveLock = new object();

        // 人脸匹配明细落库用：中文不转 \uXXXX，便于识别记录按人员姓名检索
        private static readonly JsonSerializerOptions FaceMatchJsonOptions = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        // 每个通道最近的 LLM 识别结果（上限 30 条）
        private static readonly Dictionary<string, List<VisionLlmResult>> _llmResults = new Dictionary<string, List<VisionLlmResult>>();
        private static readonly object _llmLock = new object();

        // 每个「通道+场景」最近一次的识别帧（预览图 = 送模图，原图 = 抓帧原图）
        private static readonly Dictionary<string, SceneShot> _sceneShots = new Dictionary<string, SceneShot>();
        private static readonly object _sceneLock = new object();
        private const int SceneShotMax = 40;

        public VisionController(ISIPServiceDirector sip, VisionTaskManager manager,
            VideoVision.Detection.VisionInferencePool pool)
        {
            _sip = sip;
            _manager = manager;
            _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        }

        private class LiveCtx
        {
            public string Gbid;
            public string SsrcHex;
            public string SessionId;
            public int Sequence;
            public Timer KeepTimer;
            /// <summary>为「临时截图」建立的会话：用完不立刻停，保留一小段时间给后续截图复用。</summary>
            public bool TempSession;
            /// <summary>临时会话的延迟释放定时器。</summary>
            public Timer ReleaseTimer;
        }

        /// <summary>临时截图会话的空闲保留时长：期间再次截图/识别直接复用，不再等设备出 I 帧。</summary>
        private static readonly TimeSpan TempLiveGrace = TimeSpan.FromSeconds(120);

        private class SceneShot
        {
            public string Scene;
            public byte[] PreviewJpeg;
            public byte[] OriginalJpeg;
            public long TimestampMs;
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
                    task.EventsWithSnapshot += OnVisionEvents;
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
                    recentEvents = task.RecentEvents,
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

        /// <summary>查询业务事件（区域进入/离开/滞留、越线），按时间倒序；记录带 id 与是否有联动截图。</summary>
        [HttpGet("events")]
        public RespResultData Events(string deviceId, string kind = "", int limit = 50, int offset = 0)
        {
            try
            {
                var result = GB28181.Server.Data.VisionEventRepository.Query(deviceId, kind, limit, offset);
                return RespResult.Sucess(new
                {
                    total = result.Total,
                    events = result.Records
                });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>获取事件联动截图（事件发生当帧画面）。</summary>
        [HttpGet("event-snapshot")]
        public IActionResult EventSnapshot(long id)
        {
            try
            {
                if (id <= 0)
                {
                    return BadRequest("缺少 eventId");
                }
                byte[] jpeg = GB28181.Server.Data.VisionEventRepository.GetSnapshot(id);
                if (jpeg == null)
                {
                    return NotFound("该事件无联动截图");
                }
                return File(jpeg, "image/jpeg");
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

        /// <summary>大模型配置列表（gb_vision_model）。</summary>
        [HttpGet("llm-configs")]
        public RespResultData LlmConfigs()
        {
            try
            {
                return RespResult.Sucess(VisionModelRepository.LoadAll());
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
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
                string id = VisionModelRepository.Save(cfg);
                return RespResult.Sucess(new { id = id });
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
                VisionModelRepository.Delete(id);
                return RespResult.Sucess(new { success = true });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>
        /// 测试模型连接：按传入配置（或已保存配置 Id）向 OpenAI 兼容端点发一条极简对话请求，
        /// 返回是否连通、耗时与模型回复（不落库，便于保存前先验证）。
        /// </summary>
        [HttpPost("model-test")]
        public async Task<RespResultData> ModelTest([FromBody] VisionLlmConfig cfg)
        {
            try
            {
                VisionLlmConfig target = cfg;
                if (target != null && !string.IsNullOrWhiteSpace(target.Id)
                    && (string.IsNullOrWhiteSpace(target.BaseUrl) || string.IsNullOrWhiteSpace(target.Model)))
                {
                    target = VisionModelRepository.Get(target.Id);
                }
                if (target == null)
                {
                    return RespResult.Faild("请求参数为空", ResponseCode.DATA_ERROR);
                }
                if (string.IsNullOrWhiteSpace(target.BaseUrl) || string.IsNullOrWhiteSpace(target.Model))
                {
                    return RespResult.Faild("API 地址与模型名必填", ResponseCode.DATA_ERROR);
                }

                var client = new VisionLlmClient(target);
                var result = await client.PingAsync(CancellationToken.None);
                return RespResult.Sucess(new
                {
                    success = result.Success,
                    content = result.Content,
                    error = result.Error,
                    costMs = result.CostMs,
                    model = target.Model,
                    baseUrl = target.BaseUrl
                });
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

                // 直接读表取配置，避免进程内缓存导致「模型管理」里刚改的地址/超时不生效
                VisionLlmConfig cfg = VisionModelRepository.Get(configId);
                if (cfg == null)
                {
                    return RespResult.Faild("大模型配置不存在: " + configId, ResponseCode.NOT_FOUND);
                }

                // 抓当前帧：优先复用识别任务的点播流；否则临时点播
                var capture = await CaptureFrameAsync(gbid);
                if (!capture.ok)
                {
                    return RespResult.Faild(capture.error);
                }
                byte[] jpeg = capture.jpeg;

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
         * 场景识别（车牌 / 人脸 / 文字 / 水表）
         * ============================================================ */

        /// <summary>
        /// 执行一次场景识别：抓帧 → OpenCV 预处理（裁剪/放大/锐化）→ 可选本地人脸检测 → 视觉大模型 → 结构化结果。
        /// </summary>
        [HttpPost("scene-run")]
        public async Task<RespResultData> SceneRun([FromBody] VisionSceneRunRequest req)
        {
            try
            {
                string gbid = req?.DeviceId ?? string.Empty;
                var def = VisionSceneCatalog.Get(req?.Scene);
                if (def == null)
                {
                    return RespResult.Faild("不支持的识别场景: " + (req?.Scene ?? ""), ResponseCode.DATA_ERROR);
                }

                // 支持直接用上传的图片识别（不抓设备画面），便于用样图验证效果
                byte[] uploadImage = null;
                if (!string.IsNullOrWhiteSpace(req?.ImageBase64))
                {
                    uploadImage = DecodeBase64Image(req.ImageBase64);
                    if (uploadImage == null)
                    {
                        return RespResult.Faild("图片 Base64 解码失败", ResponseCode.DATA_ERROR);
                    }
                    if (string.IsNullOrWhiteSpace(gbid)) { gbid = "upload"; }
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(gbid))
                    {
                        return RespResult.Faild("缺少 deviceId", ResponseCode.DATA_ERROR);
                    }
                    if (_sip.GetTargetMonitorService(gbid) == null)
                    {
                        return RespResult.Faild("设备未注册或不可寻址: " + gbid, ResponseCode.NOT_FOUND);
                    }
                }

                // 识别引擎：auto（默认，本地优先，识别不到再回退大模型）/ opencv（仅本地）/ llm（仅大模型）
                string engine = string.IsNullOrWhiteSpace(req.Engine) ? "auto" : req.Engine.Trim().ToLowerInvariant();
                if (engine != "auto" && engine != "opencv" && engine != "llm")
                {
                    return RespResult.Faild("不支持的识别引擎: " + req.Engine, ResponseCode.DATA_ERROR);
                }
                bool localFirst = engine != "llm";
                long startTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                VisionLlmConfig cfg = null;
                if (!string.IsNullOrWhiteSpace(req.ConfigId))
                {
                    // 直接读表取配置，避免进程内缓存导致「模型管理」里刚改的地址/超时不生效
                    cfg = VisionModelRepository.Get(req.ConfigId);
                    if (cfg == null)
                    {
                        return RespResult.Faild("大模型配置不存在: " + req.ConfigId, ResponseCode.NOT_FOUND);
                    }
                }
                else if (engine == "llm")
                {
                    return RespResult.Faild("「" + def.Name + "」需要选择大模型配置", ResponseCode.DATA_ERROR);
                }

                (bool ok, byte[] jpeg, string error) capture = uploadImage != null
                    ? (true, uploadImage, null)
                    : await CaptureFrameAsync(gbid);
                if (!capture.ok)
                {
                    return RespResult.Faild(capture.error);
                }

                // OpenCV 预处理：裁剪 → 小图上采样 → 轻量锐化
                PreprocessResult prep;
                try
                {
                    int targetWidth = req.TargetWidth > 0 ? req.TargetWidth : def.TargetWidth;
                    prep = SceneImagePreprocessor.Prepare(capture.jpeg, req.Region, targetWidth);
                }
                catch (Exception ex)
                {
                    return RespResult.Faild("图像预处理失败：" + ex.Message);
                }

                // 本地优先：OpenCV / ONNX 本地识别（车牌、文字、水表走 PP-OCR；人脸走 Haar），不产生调用费用
                LocalSceneOutcome local = null;
                if (localFirst)
                {
                    try
                    {
                        using (var mat = OpenCvSharp.Cv2.ImDecode(prep.Jpeg, OpenCvSharp.ImreadModes.Color))
                        {
                            local = LocalSceneRecognizer.Recognize(def.Key, mat);
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.Warn("本地场景识别失败: " + ex.Message);
                    }
                }

                bool localFound = local != null && local.Found;
                // 仅大模型：直接调用；本地优先（auto）：本地未命中才回退；仅本地（opencv）：绝不调用
                bool useLlm = cfg != null && (engine == "llm" || (engine == "auto" && !localFound));
                if (!useLlm && !localFound && local != null && local.Error != null)
                {
                    return RespResult.Faild("本地识别不可用：" + local.Error + "；可在「模型管理」配置大模型后改用大模型识别");
                }

                // 调大模型（本地未命中或显式选择大模型时）
                string content = null;
                string error = null;
                long costMs = 0;
                bool llmUsed = false;
                if (useLlm)
                {
                    string prompt = string.IsNullOrWhiteSpace(req.Prompt) ? def.Prompt : req.Prompt;
                    var client = new VisionLlmClient(cfg);
                    var result = await client.RecognizeAsync(prep.Jpeg, prompt, CancellationToken.None);
                    llmUsed = true;
                    content = result.Content;
                    error = result.Error;
                    costMs = result.CostMs;
                    if (!result.Success && def.Key == "face")
                    {
                        // 人脸场景允许大模型失败，本地检测结果仍可用
                        error = "大模型识别失败：" + result.Error;
                    }
                    else if (!result.Success)
                    {
                        return RespResult.Faild("大模型识别失败：" + result.Error);
                    }
                }

                // 结构化解析（本地结果直接使用；调用大模型时解析 JSON，失败保留原文）
                List<FaceBox> faces = local?.Faces;
                System.Text.Json.Nodes.JsonNode data = null;
                string note = null;
                if (localFound)
                {
                    data = local.Data;
                    note = "本地识别（无模型调用费用）";
                }
                else
                {
                    string jsonText = SceneResultParser.ExtractJsonText(content);
                    if (!string.IsNullOrWhiteSpace(jsonText))
                    {
                        try
                        {
                            data = System.Text.Json.Nodes.JsonNode.Parse(jsonText);
                        }
                        catch (Exception ex)
                        {
                            logger.Warn("场景识别结果 JSON 解析失败: " + ex.Message);
                        }
                    }
                    if (def.Key == "face")
                    {
                        var faceData = data as System.Text.Json.Nodes.JsonObject ?? new System.Text.Json.Nodes.JsonObject();
                        int llmCount = 0;
                        if (faceData["count"] is System.Text.Json.Nodes.JsonValue cv && cv.TryGetValue(out int n))
                        {
                            llmCount = n;
                        }
                        if (!llmUsed)
                        {
                            // 仅本地检测：数量以 Haar 结果为准
                            faceData["count"] = faces != null ? faces.Count : 0;
                            faceData["detector"] = "opencv-haar";
                        }
                        else
                        {
                            // Haar 有框则以本地框为准，否则用大模型给出的数量
                            int haarCount = faces != null ? faces.Count : 0;
                            faceData["count"] = haarCount > 0 ? haarCount : llmCount;
                            faceData["detector"] = haarCount > 0 ? "opencv-haar" : "llm";
                        }
                        data = faceData;
                    }
                    if (!llmUsed)
                    {
                        data = local?.Data ?? new System.Text.Json.Nodes.JsonObject();
                        note = local?.Note ?? "未识别到目标（未调用大模型）";
                    }
                }

                var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                StoreSceneShot(gbid, def.Key, prep.Jpeg, capture.jpeg, ts);

                // 人脸场景：Haar 检出的人脸与「人脸库」做 1:N 比对，结果随接口返回并写入识别记录
                List<FaceMatchResult> faceMatches = null;
                if (def.Key == "face" && faces != null && faces.Count > 0)
                {
                    try
                    {
                        using (var matchMat = OpenCvSharp.Cv2.ImDecode(prep.Jpeg, OpenCvSharp.ImreadModes.Color))
                        {
                            if (matchMat != null && !matchMat.Empty())
                            {
                                faceMatches = FaceLibraryMatcher.Match(matchMat, faces);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.Warn("人脸库比对失败: " + ex.Message);
                    }

                    try
                    {
                        string engineText = llmUsed ? (localFirst ? "opencv+llm" : "llm") : "opencv";
                        string matchesJson = faceMatches == null
                            ? "[]"
                            : System.Text.Json.JsonSerializer.Serialize(faceMatches.Select(m => new
                            {
                                name = m.Name,
                                code = m.Code,
                                department = m.Department,
                                similarity = m.Similarity,
                                matched = m.Matched
                            }), FaceMatchJsonOptions);
                        int matchedCount = faceMatches == null ? 0 : faceMatches.Count(m => m.Matched);
                        FaceRepository.SaveFaceRecord(gbid, faces.Count, matchedCount, matchesJson, prep.Jpeg, engineText);
                    }
                    catch (Exception ex)
                    {
                        logger.Warn("人脸识别记录保存失败: " + ex.Message);
                    }
                }

                // 车牌场景识别成功后写入「车牌识别记录」，供停车场模块查询与进出登记
                if (def.Key == "plate" && data is System.Text.Json.Nodes.JsonObject plateObj)
                {
                    try
                    {
                        var plates = plateObj["plates"] as System.Text.Json.Nodes.JsonArray;
                        if (plates != null && plates.Count > 0)
                        {
                            GB28181.Server.Data.ParkingRepository.SavePlateRecords(gbid, plates, prep.Jpeg,
                                llmUsed ? (localFirst ? "opencv+llm" : "llm") : "opencv");
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.Warn("车牌识别记录保存失败: " + ex.Message);
                    }
                }

                long localMs = local?.CostMs ?? 0;
                return RespResult.Sucess(new
                {
                    scene = def.Key,
                    sceneName = def.Name,
                    engine = llmUsed ? (localFirst ? "opencv+llm" : "llm") : "opencv",
                    localFirst,
                    llmUsed,
                    // success 表示请求执行成功（未识别到目标时 data 为空、note 说明原因）
                    success = error == null,
                    content,
                    data,
                    error,
                    note,
                    faces,
                    matches = faceMatches,
                    faceCount = faces == null ? (int?)null : faces.Count,
                    costMs = llmUsed ? costMs : localMs,
                    localMs,
                    elapsedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - startTs,
                    timestampMs = ts,
                    imageWidth = prep.Width,
                    imageHeight = prep.Height,
                    scale = Math.Round(prep.Scale, 2),
                    cropped = prep.Cropped
                });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>
        /// 对上传图片做一次目标检测（人数识别页面「上传图片测试」用）：不依赖设备在线，返回目标框与计数。
        /// </summary>
        [HttpPost("detect-image")]
        public RespResultData DetectImage([FromBody] VisionDetectImageRequest req)
        {
            try
            {
                byte[] jpeg = DecodeBase64Image(req?.ImageBase64);
                if (jpeg == null)
                {
                    return RespResult.Faild("图片 Base64 解码失败", ResponseCode.DATA_ERROR);
                }

                using (var mat = OpenCvSharp.Cv2.ImDecode(jpeg, OpenCvSharp.ImreadModes.Color))
                {
                    if (mat.Empty())
                    {
                        return RespResult.Faild("图片解码失败（仅支持 jpg/png）", ResponseCode.DATA_ERROR);
                    }

                    var settings = VisionConfigStore.Load();
                    var det = settings.Detection ?? new VisionDetectionSettings();
                    var options = new DetectionOptions
                    {
                        ModelPath = det.ModelPath,
                        ConfidenceThreshold = req.Confidence > 0 ? (float)req.Confidence : det.Confidence,
                        NmsIoUThreshold = det.NmsIoU,
                        InputSize = det.InputSize > 0 ? det.InputSize : 640,
                        ClassFilter = det.ClassFilter
                    };

                    long startTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    var boxes = _pool.Run(options, detector => detector.Detect(mat, options));
                    return RespResult.Sucess(new
                    {
                        width = mat.Width,
                        height = mat.Height,
                        count = boxes.Count,
                        costMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - startTs,
                        targets = boxes.Select(b => new
                        {
                            className = b.ClassName,
                            confidence = b.Confidence,
                            x = b.X,
                            y = b.Y,
                            width = b.Width,
                            height = b.Height
                        })
                    });
                }
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>场景识别最近一次使用的画面（kind=preview 送模图 / original 抓帧原图）。</summary>
        [HttpGet("scene-snapshot")]
        public IActionResult SceneSnapshot(string deviceId, string scene, string kind = "preview")
        {
            try
            {
                if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(scene))
                {
                    return BadRequest("缺少 deviceId 或 scene");
                }
                lock (_sceneLock)
                {
                    if (!_sceneShots.TryGetValue(SceneKey(deviceId, scene), out var shot))
                    {
                        return NotFound("暂无该场景的识别画面");
                    }
                    var bytes = string.Equals(kind, "original", StringComparison.OrdinalIgnoreCase)
                        ? shot.OriginalJpeg
                        : shot.PreviewJpeg;
                    if (bytes == null)
                    {
                        return NotFound("暂无画面");
                    }
                    return File(bytes, "image/jpeg");
                }
            }
            catch (Exception ex)
            {
                return BadRequest(ex.Message);
            }
        }

        /* ============================================================
         * 内部：抓帧 / 场景快照缓存
         * ============================================================ */

        /// <summary>
        /// 抓取该通道当前帧。
        /// 先查有没有可复用的推流（识别任务 / 预览页 / 其它客户端正在播放），有就直接借用现有点播会话，
        /// 不重复向设备发 INVITE，也不会打断正在播放的客户端；确实没有才临时点播（保留一小段时间复用）。
        /// </summary>
        private async Task<(bool ok, byte[] jpeg, string error)> CaptureFrameAsync(string gbid)
        {
            string ssrcHex = null;
            bool tempLive = false;

            // 1) Vision 自己登记的会话（识别任务，或上一次截图留下的临时会话）
            LiveCtx known = GetLiveCtx(gbid);
            if (known != null && !string.IsNullOrEmpty(known.SsrcHex))
            {
                CancelLiveRelease(gbid); // 复用期间取消待释放，避免抓到一半被停流
                // 临时会话可能是设备已停推流 / 媒体服务重启后的死流，先确认媒体服务器上还有这路流
                bool? alive = known.TempSession ? await StreamExistsAsync(known.SsrcHex) : true;
                if (alive == false)
                {
                    logger.Info($"Vision 抓帧：临时截图会话已无推流，重新点播 gbid={gbid} ssrc={known.SsrcHex}");
                    StopLive(gbid);
                }
                else
                {
                    ssrcHex = known.SsrcHex;
                }
            }

            // 2) 借用平台其它会话（预览页 / 客户端正在播放），或重新点播
            if (string.IsNullOrEmpty(ssrcHex))
            {
                var ms = await MediaServerStore.GetActiveAsync();
                if (ms == null || string.IsNullOrWhiteSpace(ms.MediaIp) || ms.RtpPort <= 0)
                {
                    return (false, null, "流媒体服务器未配置收流地址");
                }
                string recvIp = RtpReceiveIp.Choose(ms, ms.MediaIp,
                    _sip.GetTargetMonitorService(gbid)?.RemoteEndPoint?.ToHost());

                for (int attempt = 1; attempt <= 2 && string.IsNullOrEmpty(ssrcHex); attempt++)
                {
                    var (ok, msg, ssrc, sessionId, _) = StartLiveInternal(gbid, recvIp, ms.RtpPort);
                    if (!ok)
                    {
                        return (false, null, "抓帧点播失败：" + msg);
                    }
                    string hex = ssrc.ToString("X8");
                    // 「复用已有会话」= 预览页/识别任务/客户端正在播的流，只借用，不登记也不负责释放
                    bool reused = msg != null && msg.IndexOf("复用", StringComparison.Ordinal) >= 0;
                    if (!reused)
                    {
                        ssrcHex = hex;
                        tempLive = true;
                        RegisterLive(gbid, hex, sessionId, 0, tempSession: true);
                        break;
                    }
                    // 借用的会话可能已经推不出流（客户端直接关页面没点停止）：结束它，下一轮重新协商
                    if (await StreamExistsAsync(hex) == false)
                    {
                        logger.Info($"Vision 抓帧：复用的会话已无推流，结束并重新点播 gbid={gbid} ssrc={hex}");
                        ReleaseSession(gbid, sessionId);
                        continue;
                    }
                    ssrcHex = hex;
                }
                if (string.IsNullOrEmpty(ssrcHex))
                {
                    return (false, null, "抓帧点播失败：同通道没有可用的流");
                }
            }
            try
            {
                // 内置流媒体在单次请求内会等到首个关键帧（H.265 通道要等设备 I 帧 + ffmpeg 转出 H.264，
                // 实测 10s 级）。刚点播时流还没注册进媒体服务，会立刻回 404，新会话给足等待预算；
                // 其它失败（确实没有关键帧 / ffmpeg 不可用）重试也无益，直接报错
                int streamWaitMs = tempLive ? 10000 : 2000;
                long deadline = Environment.TickCount64 + streamWaitMs;
                MediaCapability.SnapResult snap = null;
                while (true)
                {
                    snap = await MediaCapability.CaptureSnapshotAsync(ssrcHex, 15000);
                    if (snap.Success && snap.Image != null)
                    {
                        return (true, snap.Image, null);
                    }
                    if (snap.Message == null || snap.Message.IndexOf("流不存在", StringComparison.Ordinal) < 0
                        || Environment.TickCount64 >= deadline)
                    {
                        break;
                    }
                    await Task.Delay(500);
                }
                // 登记的临时会话已被预览页/设备停掉时会一直复用死流：清掉登记，下次重新点播
                if (snap != null && snap.Message != null && snap.Message.IndexOf("流不存在", StringComparison.Ordinal) >= 0)
                {
                    ClearStaleTempSession(gbid);
                }
                return (false, null, "抓帧失败：" + (snap == null ? "未知原因" : snap.Message));
            }
            catch (Exception ex)
            {
                return (false, null, "抓帧异常：" + ex.Message);
            }
            finally
            {
                // 临时截图会话不立刻停流：空闲 TempLiveGrace 后再释放，
                // 期间再次截图/识别直接复用（毫秒级），不用重新等设备出 I 帧
                ScheduleLiveRelease(gbid);
            }
        }

        private static string SceneKey(string gbid, string scene)
        {
            return gbid + "|" + (scene ?? string.Empty).Trim().ToLowerInvariant();
        }

        /// <summary>解析 Base64 图片（支持 data:image/...;base64, 前缀），失败返回 null。</summary>
        private static byte[] DecodeBase64Image(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) { return null; }
            string body = text.Trim();
            if (body.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                int comma = body.IndexOf(',');
                if (comma > 0) { body = body.Substring(comma + 1); }
            }
            try
            {
                byte[] bytes = Convert.FromBase64String(body);
                return bytes.Length > 0 ? bytes : null;
            }
            catch
            {
                return null;
            }
        }

        private static void StoreSceneShot(string gbid, string scene, byte[] previewJpeg, byte[] originalJpeg, long ts)
        {
            lock (_sceneLock)
            {
                string key = SceneKey(gbid, scene);
                if (!_sceneShots.ContainsKey(key) && _sceneShots.Count >= SceneShotMax)
                {
                    // 简单上限控制：移除最早写入的一条，避免无限增长
                    _sceneShots.Remove(_sceneShots.Keys.First());
                }
                _sceneShots[key] = new SceneShot
                {
                    Scene = scene,
                    PreviewJpeg = previewJpeg,
                    OriginalJpeg = originalJpeg,
                    TimestampMs = ts
                };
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

        /// <summary>登记点播会话并启动保活（15 秒间隔刷新）。tempSession=true 表示只为截图临时点播，可延迟释放。</summary>
        private void RegisterLive(string gbid, string ssrcHex, string sessionId, int sequence, bool tempSession = false)
        {
            lock (_liveLock)
            {
                StopLiveNoLock(gbid); // 清理旧会话
                string key = gbid + "," + sessionId;
                _sip.SetKeepAlive(key, 0);
                var ctx = new LiveCtx
                {
                    Gbid = gbid,
                    SsrcHex = ssrcHex,
                    SessionId = sessionId,
                    Sequence = sequence,
                    TempSession = tempSession
                };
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

        /// <summary>
        /// 业务事件回调（检测线程触发）：事件异步落库 + 联动截图（取事件批次第一条关联）。
        /// 异常只记日志，绝不阻塞检测。
        /// </summary>
        private static void OnVisionEvents(string key, IReadOnlyList<VideoVision.Models.VisionEvent> events,
            byte[] snapshotJpeg)
        {
            try
            {
                var ids = GB28181.Server.Data.VisionEventRepository.Save(key, events);
                if (snapshotJpeg != null && ids.Count > 0)
                {
                    GB28181.Server.Data.VisionEventRepository.SaveSnapshot(ids[0], snapshotJpeg);
                }
            }
            catch (Exception ex)
            {
                logger.Warn("Vision 事件入库异常: " + ex.Message);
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
            ctx.ReleaseTimer?.Dispose();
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

        private static LiveCtx GetLiveCtx(string gbid)
        {
            lock (_liveLock)
            {
                return _live.TryGetValue(gbid, out var ctx) ? ctx : null;
            }
        }

        /// <summary>
        /// 查这路流是否还在流媒体服务器上（= 设备还在推流，或还有客户端在播）。
        /// 返回 null 表示当前流媒体类型不支持查询（按「未知」处理，不据此停流）。
        /// </summary>
        private static async Task<bool?> StreamExistsAsync(string ssrcHex)
        {
            try
            {
                var streams = await MediaServerStore.ListStreamsAsync();
                if (streams == null || !streams.Success || streams.Streams == null)
                {
                    return null;
                }
                return streams.Streams.Any(x =>
                    string.Equals(x.Stream, ssrcHex, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex)
            {
                logger.Warn("Vision 查询媒体流列表异常: " + ex.Message);
                return null;
            }
        }

        /// <summary>结束一条未登记到 _live 的点播会话（借用前校验发现已无流时清理）。</summary>
        private void ReleaseSession(string gbid, string sessionId)
        {
            try
            {
                if (_sip.Stop(gbid, sessionId))
                {
                    PlaySessionRecorder.RecordStop(sessionId, "BYE");
                }
            }
            catch (Exception ex)
            {
                logger.Warn("Vision 结束点播会话异常: " + ex.Message);
            }
            try
            {
                _sip.RemoveLiveSession(gbid, sessionId);
                _sip.RemoveKeepAlive(gbid + "," + sessionId);
            }
            catch (Exception ex)
            {
                logger.Warn("Vision 清理点播会话异常: " + ex.Message);
            }
        }

        /// <summary>
        /// 临时截图会话不立刻停流：空闲 TempLiveGrace 后再释放，期间再次截图直接复用（毫秒级）。
        /// 只对「为截图临时建立的会话」生效，预览页 / 识别任务持有的会话不受影响。
        /// </summary>
        private void ScheduleLiveRelease(string gbid)
        {
            lock (_liveLock)
            {
                if (!_live.TryGetValue(gbid, out var ctx) || !ctx.TempSession)
                {
                    return;
                }
                ctx.ReleaseTimer?.Dispose();
                ctx.ReleaseTimer = new Timer(_ =>
                {
                    try
                    {
                        logger.Info($"Vision 截图会话空闲超时，释放点播: gbid={gbid}");
                        StopLive(gbid);
                    }
                    catch (Exception ex)
                    {
                        logger.Warn("Vision 延迟释放点播异常: " + ex.Message);
                    }
                }, null, TempLiveGrace, Timeout.InfiniteTimeSpan);
            }
        }

        /// <summary>取消待执行的延迟释放（复用一个即将被释放的会话前调用）。</summary>
        private void CancelLiveRelease(string gbid)
        {
            lock (_liveLock)
            {
                if (_live.TryGetValue(gbid, out var ctx) && ctx.ReleaseTimer != null)
                {
                    ctx.ReleaseTimer.Dispose();
                    ctx.ReleaseTimer = null;
                }
            }
        }

        /// <summary>清掉已失效的截图会话登记（流已不存在），避免后续一直复用死流。</summary>
        private void ClearStaleTempSession(string gbid)
        {
            lock (_liveLock)
            {
                if (_live.TryGetValue(gbid, out var ctx) && ctx.TempSession)
                {
                    StopLiveNoLock(gbid);
                }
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

    /// <summary>单张图片目标检测请求（上传图片测试）。</summary>
    public class VisionDetectImageRequest
    {
        /// <summary>图片（Base64 或 data URL）</summary>
        public string ImageBase64 { get; set; }

        /// <summary>置信度阈值（0 表示用系统配置默认值）</summary>
        public double Confidence { get; set; }
    }

    /// <summary>场景识别执行请求。</summary>
    public class VisionSceneRunRequest
    {
        /// <summary>设备/通道编码</summary>
        public string DeviceId { get; set; }

        /// <summary>场景标识：plate / face / ocr / meter</summary>
        public string Scene { get; set; }

        /// <summary>识别引擎：auto（默认，本地 OpenCV/OCR 优先，识别不到再回退大模型）/ opencv（仅本地）/ llm（仅大模型）</summary>
        public string Engine { get; set; }

        /// <summary>大模型配置 ID（人脸场景可留空，仅做本地检测）</summary>
        public string ConfigId { get; set; }

        /// <summary>覆盖内置识别指令（可为空，默认用场景内置指令）</summary>
        public string Prompt { get; set; }

        /// <summary>归一化裁剪区域（可选，先裁剪再送模型）</summary>
        public VideoVision.Imaging.SceneCrop Region { get; set; }

        /// <summary>送模图像宽度（0 表示用场景默认值）</summary>
        public int TargetWidth { get; set; }

        /// <summary>直接送识别的图片（Base64 或 data URL）；传了就不再抓设备画面，便于用图片离线验证效果</summary>
        public string ImageBase64 { get; set; }
    }
}
