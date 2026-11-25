using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using Newtonsoft.Json.Linq;

namespace GB28181.Server.OpenApi.Core
{
    /// <summary>
    /// 流媒体能力类工具：把不同流媒体服务器（内置流媒体 / ZLMediaKit / SRS / M7S …）的
    /// 「相同能力」统一成同一个方法，内部按当前系统激活的流媒体服务类型自动对接对应接口，
    /// 调用方（设备详情页截图按钮等）只传统一入参、拿统一返回，无需关心底下是哪个流媒体。
    ///
    /// ──────────────────────────────────────────────────────────────
    /// 【加 / 调整流媒体服务时，需要同步调整的位置】
    /// ──────────────────────────────────────────────────────────────
    /// 支持的类型由「当前使用的流媒体服务器」决定（type 字段：builtin / zlm / srs / m7s / custom），
    /// 配置在 Config/mediaServers.json（控制台「流媒体服务器」页可增删改并指定当前使用）。
    /// 新增一种流媒体类型（或调整现有类型的对接方式）时，需要同步改到以下地方：
    ///
    /// 1) 本类各能力的类型分发（核心）：
    ///    - GetPlayUrlAsync：switch 中增加/调整该类型的播放地址拼接规则
    ///      （HTTP-FLV / HLS 的路径形态，如 m7s 的 /flv/{app}/{stream}.flv）；
    ///    - CaptureSnapshotAsync：switch 中增加/调整该类型的截图对接实现
    ///      （调用其截图接口并统一转成 JPEG 字节；暂不支持的类型保持返回明确失败信息）。
    ///
    /// 2) 同源的能力与状态接口（在 MediaServerStore.cs，非本类）：
    ///    - ProbeCoreAsync：该类型的在线/版本/流数探测接口；
    ///    - ListStreamsAsync：该类型的媒体流列表查询（如需页面展示流名）。
    ///
    /// 3) 新增一种「能力」时（如录制控制、流信息查询）：
    ///    在本类加一个「统一入口方法 → switch 类型分发 → 各流媒体实现」的方法，
    ///    并在对外接口处对齐：
    ///    - gRPC：MediaServer.proto 加 rpc + 消息，MediaServerImpl.cs 加实现；
    ///    - RESTful：MediaServerController.cs 加对应路由（包装同一能力方法）；
    ///    - 前端：api.js 加方法、页面调用（参考 getSnap / getPlayUrl）。
    ///
    /// 当前已提供的能力：
    ///   - 获取播放地址 GetPlayUrlAsync：builtin/zlm → HTTP-FLV + HLS；
    ///     m7s → /flv/ 前缀 HTTP-FLV；srs/custom → 常规 HTTP-FLV。
    ///   - 获取播放地址 + 支持的播放格式清单 GetPlayUrlsAsync：在 GetPlayUrlAsync 基础上补齐 WS-FLV，
    ///     并返回 formats（http-flv / ws-flv / hls 及各自地址），调用方无需自行判断流媒体类型。
    ///   - 截图 CaptureSnapshotAsync：builtin → GET /index/api/getSnap（直接返回 JPEG）；
    ///     zlm → POST /index/api/getSnap（生成截图文件后按返回路径下载 JPEG）；
    ///     其它类型暂不支持，返回明确的失败信息。
    /// ──────────────────────────────────────────────────────────────
    /// </summary>
    public static class MediaCapability
    {
        private static readonly ILog logger = LogManager.GetLogger("RpcServer");

        /// <summary>能力调用用的 HttpClient（截图要等关键帧，H.265 通道转码首帧可达 10s 级，留 20 秒余量）</summary>
        private static readonly HttpClient _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(20)
        };

        /// <summary>统一截图返回：成功时 Image 为图片字节（builtin 为 JPEG / zlm 为 PNG 或 JPEG），ImageUrl 可能同时给出。</summary>
        public class SnapResult
        {
            public bool Success { get; set; }
            public string Message { get; set; }
            public string Type { get; set; }
            public byte[] Image { get; set; }
            /// <summary>图片格式：jpg / png（内置流媒体为 jpg；ZLMediaKit 为 png）。</summary>
            public string ImageFormat { get; set; }
            public string ImageUrl { get; set; }
        }

        /// <summary>统一播放地址返回：按当前流媒体类型生成可直接播放的 URL。</summary>
        public class PlayUrlResult
        {
            public bool Success { get; set; }
            public string Message { get; set; }
            public string Type { get; set; }
            public string App { get; set; }
            public string FlvUrl { get; set; }
            public string HlsUrl { get; set; }
            /// <summary>WS-FLV 地址（由 FlvUrl 换协议头得到；仅 builtin / zlm 提供）。</summary>
            public string WsFlvUrl { get; set; }
            /// <summary>当前流媒体服务支持的播放格式清单（格式 + 地址）。</summary>
            public List<PlayFormat> Formats { get; set; } = new List<PlayFormat>();
        }

        /// <summary>一种可用播放格式：type 取值 http-flv / ws-flv / hls。</summary>
        public class PlayFormat
        {
            public string Type { get; set; }
            public string Url { get; set; }
        }

        /// <summary>
        /// 获取播放地址能力（统一入口）。
        /// 按当前激活的流媒体服务器类型生成可播放 URL：
        ///   builtin/zlm：HTTP-FLV（/{app}/{stream}.live.flv）+ HLS（/{app}/{stream}/hls.m3u8）；
        ///   m7s：HTTP-FLV（/flv/{app}/{stream}.flv）；
        ///   其它（srs/custom）：HTTP-FLV（/{app}/{stream}.flv）。
        /// 调用方（前端播放器/下载地址）只拿统一返回的 FlvUrl/HlsUrl，不感知底层是哪个流媒体；
        /// 外网访问时的 host/端口映射由前端按当前访问地址自行处理。
        /// </summary>
        public static async Task<PlayUrlResult> GetPlayUrlAsync(string streamName)
        {
            var result = new PlayUrlResult();
            try
            {
                var cfg = await MediaServerStore.GetActiveAsync();
                if (cfg == null)
                {
                    result.Message = "未配置流媒体服务器";
                    return result;
                }
                if (string.IsNullOrWhiteSpace(streamName))
                {
                    result.Message = "缺少流名（stream）";
                    return result;
                }

                result.Type = (cfg.Type ?? "custom").ToLowerInvariant();
                result.App = string.IsNullOrWhiteSpace(cfg.App) ? "rtp" : cfg.App.Trim();
                string baseUrl = (string.IsNullOrWhiteSpace(cfg.PlayBase) ? cfg.ApiBase : cfg.PlayBase).TrimEnd('/');
                if (string.IsNullOrWhiteSpace(baseUrl))
                {
                    result.Message = "未配置播放基址（playBase）";
                    return result;
                }

                string app = Uri.EscapeDataString(result.App);
                string stream = Uri.EscapeDataString(streamName);
                switch (result.Type)
                {
                    case "zlm":
                    case "builtin":
                        result.FlvUrl = baseUrl + "/" + app + "/" + stream + ".live.flv";
                        result.HlsUrl = baseUrl + "/" + app + "/" + stream + "/hls.m3u8";
                        break;
                    case "m7s":
                        result.FlvUrl = baseUrl + "/flv/" + app + "/" + stream + ".flv";
                        break;
                    default:
                        // SRS / custom 等：HTTP-FLV 常规路径
                        result.FlvUrl = baseUrl + "/" + app + "/" + stream + ".flv";
                        break;
                }

                result.Success = true;
                result.Message = "OK（" + result.Type + "）";
            }
            catch (Exception ex)
            {
                logger.Warn("MediaCapability.GetPlayUrl: " + ex.Message);
                result.Success = false;
                result.Message = "获取播放地址失败：" + ex.Message;
            }
            return result;
        }

        /// <summary>
        /// 获取播放地址 + 当前流媒体服务支持的播放格式清单（统一入口）。
        /// 在 GetPlayUrlAsync 的基础上补齐 WS-FLV 地址，并按类型列出可用格式，
        /// 调用方（控制台播放器 / 对接方）无需自己判断当前是哪种流媒体、支持哪些协议。
        ///   builtin/zlm：http-flv / ws-flv / hls；
        ///   m7s 及 srs/custom：http-flv。
        /// </summary>
        public static async Task<PlayUrlResult> GetPlayUrlsAsync(string streamName)
        {
            PlayUrlResult result = await GetPlayUrlAsync(streamName);
            if (!result.Success)
            {
                return result;
            }

            result.Formats = new List<PlayFormat>();
            switch (result.Type)
            {
                case "zlm":
                case "builtin":
                    result.WsFlvUrl = ToWsUrl(result.FlvUrl);
                    result.Formats.Add(new PlayFormat { Type = "http-flv", Url = result.FlvUrl });
                    result.Formats.Add(new PlayFormat { Type = "ws-flv", Url = result.WsFlvUrl });
                    result.Formats.Add(new PlayFormat { Type = "hls", Url = result.HlsUrl });
                    break;
                default:
                    result.Formats.Add(new PlayFormat { Type = "http-flv", Url = result.FlvUrl });
                    break;
            }
            return result;
        }

        /// <summary>把 http(s) 播放地址换成 ws(s) 协议头（WS-FLV 与 HTTP-FLV 同路径）。</summary>
        private static string ToWsUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) { return url; }
            if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return "wss://" + url.Substring("https://".Length);
            }
            if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                return "ws://" + url.Substring("http://".Length);
            }
            return url;
        }

        /// <summary>
        /// 截图能力（统一入口）。
        /// </summary>
        /// <param name="streamName">流名（内置流媒体 / ZLM 均为 SSRC 的十六进制大写）。</param>
        /// <param name="timeoutMs">超时毫秒（默认 4000，上限 15000；内置流媒体用它等待首个关键帧）。</param>
        /// <returns>统一返回：Success=false 时 Message 说明原因（未配置服务器 / 类型不支持 / 流不存在 / 超时等）。</returns>
        public static async Task<SnapResult> CaptureSnapshotAsync(string streamName, int timeoutMs = 4000)
        {
            var sw = Stopwatch.StartNew();
            var result = new SnapResult();
            try
            {
                var cfg = await MediaServerStore.GetActiveAsync();
                if (cfg == null)
                {
                    result.Message = "未配置流媒体服务器";
                    return result;
                }

                result.Type = (cfg.Type ?? "custom").ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(streamName))
                {
                    result.Message = "缺少流名（stream）";
                    return result;
                }

                switch (result.Type)
                {
                    case "builtin":
                        await CaptureFromBuiltinAsync(cfg, streamName, timeoutMs, result);
                        break;
                    case "zlm":
                        await CaptureFromZlmAsync(cfg, streamName, timeoutMs, result);
                        break;
                    default:
                        result.Message = "当前流媒体服务器类型为 " + result.Type
                                         + "，暂不支持截图（仅内置流媒体 / ZLMediaKit）";
                        break;
                }
            }
            catch (Exception ex)
            {
                logger.Warn("MediaCapability.CaptureSnapshot: " + ex.Message);
                result.Success = false;
                result.Message = "截图失败：" + ex.Message;
            }

            sw.Stop();
            if (!result.Success && string.IsNullOrEmpty(result.Message))
            {
                result.Message = "截图失败（未知原因）";
            }
            logger.Info("MediaCapability 截图完成：type=" + result.Type + " stream=" + streamName
                        + " success=" + result.Success + " (" + sw.ElapsedMilliseconds + "ms) "
                        + (result.Success ? "JPEG " + (result.Image?.Length ?? 0) + "B" : result.Message));
            return result;
        }

        /// <summary>内置流媒体：GET /index/api/getSnap 直接把最近关键帧解码成 JPEG 返回。</summary>
        private static async Task CaptureFromBuiltinAsync(MediaServerDto cfg, string streamName, int timeoutMs, SnapResult result)
        {
            string url = cfg.ApiBase.TrimEnd('/') + "/index/api/getSnap?stream=" + Uri.EscapeDataString(streamName)
                         + "&timeout=" + NormalizeTimeout(timeoutMs);
            using var resp = await _http.GetAsync(url);
            if (!resp.IsSuccessStatusCode)
            {
                result.Message = "内置流媒体返回 HTTP " + (int)resp.StatusCode
                                 + (resp.StatusCode == System.Net.HttpStatusCode.NotFound ? "（流不存在）" : "");
                return;
            }

            var body = await resp.Content.ReadAsByteArrayAsync();
            if (body == null || body.Length == 0)
            {
                result.Message = "内置流媒体未返回截图数据";
                return;
            }

            // 接口约定：成功直接回 JPEG；失败回 JSON {code,msg}
            var contentType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
            if (contentType.IndexOf("image", StringComparison.OrdinalIgnoreCase) < 0)
            {
                result.Message = ParseErrorJson(body, "内置流媒体截图失败");
                return;
            }

            result.Success = true;
            result.Image = body;
            result.ImageFormat = "jpg";
            result.Message = "OK（内置流媒体）";
        }

        /// <summary>
        /// ZLMediaKit：POST /index/api/getSnap（application/x-www-form-urlencoded）。
        /// 实测（ZLM 6.0）成功时直接返回 PNG 图片字节；部分版本返回 JSON {code,data:{path}} 需再下载文件，
        /// 这里两种都兼容：响应为 JSON 时按 path 下载，否则把图片字节直接作为结果。
        /// </summary>
        private static async Task CaptureFromZlmAsync(MediaServerDto cfg, string streamName, int timeoutMs, SnapResult result)
        {
            string api = cfg.ApiBase.TrimEnd('/');
            // url 用 http-flv 播放地址让 ZLM 定位流（app=rtp，stream=SSRC 十六进制）
            string app = string.IsNullOrWhiteSpace(cfg.App) ? "rtp" : cfg.App.Trim();
            string playUrl = api + "/" + app + "/" + streamName + ".live.flv";

            var form = new Dictionary<string, string>
            {
                ["url"] = playUrl,
                // ZLM getSnap 参数名是 timeout_sec / expire_sec（单位秒），且只认表单编码
                ["timeout_sec"] = Math.Max(1, NormalizeTimeout(timeoutMs) / 1000).ToString(),
                ["expire_sec"] = "60"
            };

            string query = "?secret=" + Uri.EscapeDataString(cfg.Secret ?? string.Empty);
            using var resp = await _http.PostAsync(api + "/index/api/getSnap" + query,
                new FormUrlEncodedContent(form));

            var body = await resp.Content.ReadAsByteArrayAsync();
            if (body == null || body.Length == 0)
            {
                result.Message = "ZLMediaKit 截图返回为空";
                return;
            }

            // JSON 响应（错误信息或旧版返回文件路径）：解析；否则视为图片字节直接使用
            var contentType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
            if (contentType.IndexOf("json", StringComparison.OrdinalIgnoreCase) >= 0
                || body[0] == (byte)'{')
            {
                try
                {
                    var jo = JObject.Parse(Encoding.UTF8.GetString(body));
                    if (((int?)jo["code"] ?? -1) != 0)
                    {
                        result.Message = "ZLMediaKit 截图失败：" + ((string)jo["msg"] ?? ("code=" + jo["code"]));
                        return;
                    }
                    var data = jo["data"] as JObject;
                    string path = (string)data?["path"];
                    if (string.IsNullOrWhiteSpace(path))
                    {
                        result.Message = "ZLMediaKit 未返回截图文件路径";
                        return;
                    }
                    // path 形如 /snap/2026-11/xxx.jpg，拼接成可访问地址后下载图片
                    string imageUrl = api + (path.StartsWith("/", StringComparison.Ordinal) ? path : "/" + path);
                    var imgResp = await _http.GetAsync(imageUrl);
                    if (!imgResp.IsSuccessStatusCode)
                    {
                        result.Message = "下载 ZLMediaKit 截图失败：HTTP " + (int)imgResp.StatusCode;
                        return;
                    }
                    body = await imgResp.Content.ReadAsByteArrayAsync();
                    result.ImageUrl = imageUrl;
                }
                catch (Exception ex)
                {
                    result.Message = "ZLMediaKit 截图响应解析失败：" + ex.Message;
                    return;
                }
            }

            if (body.Length == 0)
            {
                result.Message = "ZLMediaKit 截图图片为空";
                return;
            }

            result.Success = true;
            result.Image = body;
            // 图片格式按魔数识别（ZLM 直接返回 PNG；旧版下载路径多为 JPEG）
            result.ImageFormat = DetectImageFormat(body);
            result.Message = "OK（ZLMediaKit）";
        }

        /// <summary>按文件头魔数识别图片格式：PNG / JPEG / 其它。</summary>
        private static string DetectImageFormat(byte[] data)
        {
            if (data == null || data.Length < 4)
            {
                return "jpg";
            }
            if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
            {
                return "png";
            }
            if (data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            {
                return "jpg";
            }
            return "jpg";
        }

        private static int NormalizeTimeout(int timeoutMs)
        {
            return Math.Max(1000, Math.Min(timeoutMs, 15000));
        }

        /// <summary>解析内置流媒体的 JSON 错误体（{code,msg}），取 msg。</summary>
        private static string ParseErrorJson(byte[] body, string fallback)
        {
            try
            {
                var jo = JObject.Parse(Encoding.UTF8.GetString(body));
                return (string)jo["msg"] ?? fallback;
            }
            catch
            {
                return fallback;
            }
        }
    }
}
