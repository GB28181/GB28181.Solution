using System;
using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using VideoVision.Models;
using Newtonsoft.Json.Linq;

namespace VideoVision.AI
{
    /// <summary>
    /// 第三方视觉大模型客户端（OpenAI 兼容 Chat Completions 协议）。
    /// 上传 base64 图片 + 文本提示词，解析 choices[0].message.content 返回。
    /// 兼容：阿里百炼（/compatible-mode/v1）、智谱 GLM、百度千帆（OpenAI 兼容端点）、本地 Ollama（/v1）等。
    /// </summary>
    public class VisionLlmClient
    {
        private static readonly ILog logger = LogManager.GetLogger("Vision");
        // 超时统一由配置 TimeoutSec 经 CancellationToken 控制；
        // HttpClient 默认 100s 会先于配置生效（大模型读表/推理常超过 100s），这里关掉内置超时
        private static readonly HttpClient _http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };

        public VisionLlmConfig Config { get; }

        public VisionLlmClient(VisionLlmConfig config)
        {
            Config = config ?? throw new ArgumentNullException(nameof(config));
        }

        /// <summary>
        /// 识别一张图片。
        /// </summary>
        /// <param name="jpegBytes">JPEG 图片字节</param>
        /// <param name="userText">附加的识别指令（可为空，使用默认指令）</param>
        /// <param name="ct">取消令牌</param>
        public async Task<VisionLlmResult> RecognizeAsync(byte[] jpegBytes, string userText, CancellationToken ct)
        {
            var result = new VisionLlmResult
            {
                ConfigId = Config.Id,
                ConfigName = Config.Name,
                Model = Config.Model,
                TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            var sw = Stopwatch.StartNew();
            try
            {
                string baseUrl = (Config.BaseUrl ?? string.Empty).TrimEnd('/');
                if (string.IsNullOrWhiteSpace(baseUrl))
                {
                    throw new Exception("未配置 API 地址（baseUrl）");
                }
                if (string.IsNullOrWhiteSpace(Config.Model))
                {
                    throw new Exception("未配置模型名（model）");
                }

                string imageData = "data:image/jpeg;base64," + Convert.ToBase64String(jpegBytes);
                string prompt = string.IsNullOrWhiteSpace(userText)
                    ? "请识别这张图片中的内容，重点描述人物数量、行为、异常情况；如有目标检测需求请给出检测框坐标。用中文回答。"
                    : userText;

                var payload = new JObject
                {
                    ["model"] = Config.Model,
                    ["temperature"] = 0.1,
                    ["messages"] = new JArray(
                        new JObject
                        {
                            ["role"] = "system",
                            ["content"] = string.IsNullOrWhiteSpace(Config.SystemPrompt)
                                ? "你是安防图像识别助手，请客观、简洁地描述图片内容。"
                                : Config.SystemPrompt
                        },
                        new JObject
                        {
                            ["role"] = "user",
                            ["content"] = new JArray(
                                new JObject { ["type"] = "text", ["text"] = prompt },
                                new JObject
                                {
                                    ["type"] = "image_url",
                                    ["image_url"] = new JObject { ["url"] = imageData }
                                })
                        })
                };

                int timeoutSec = Config.TimeoutSec > 0 ? Config.TimeoutSec : 60;
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
                    using (var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/chat/completions"))
                    {
                        req.Content = new StringContent(payload.ToString(), Encoding.UTF8, "application/json");
                        if (!string.IsNullOrWhiteSpace(Config.ApiKey))
                        {
                            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Config.ApiKey);
                        }

                        using (var resp = await _http.SendAsync(req, cts.Token))
                        {
                            string body = await resp.Content.ReadAsStringAsync();
                            if (!resp.IsSuccessStatusCode)
                            {
                                throw new Exception("HTTP " + (int)resp.StatusCode + "：" + Truncate(body, 300));
                            }

                            var json = JObject.Parse(body);
                            var content = json["choices"]?[0]?["message"]?["content"]?.ToString();
                            if (string.IsNullOrWhiteSpace(content))
                            {
                                content = Truncate(body, 500);
                            }
                            result.Success = true;
                            result.Content = content;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                result.Success = false;
                result.Error = "请求超时（" + Config.TimeoutSec + "s）";
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.Error = ex.Message;
            }
            sw.Stop();
            result.CostMs = sw.ElapsedMilliseconds;
            result.SnapshotJpeg = jpegBytes;
            return result;
        }

        /// <summary>
        /// 连接测试：发一条纯文本极简请求（不带图片），验证 baseUrl / apiKey / model 是否可用。
        /// 比传图识别快，且不依赖本地图像处理能力。
        /// </summary>
        public async Task<VisionLlmResult> PingAsync(CancellationToken ct)
        {
            var result = new VisionLlmResult
            {
                ConfigId = Config.Id,
                ConfigName = Config.Name,
                Model = Config.Model,
                TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            var sw = Stopwatch.StartNew();
            try
            {
                string baseUrl = (Config.BaseUrl ?? string.Empty).TrimEnd('/');
                if (string.IsNullOrWhiteSpace(baseUrl))
                {
                    throw new Exception("未配置 API 地址（baseUrl）");
                }
                if (string.IsNullOrWhiteSpace(Config.Model))
                {
                    throw new Exception("未配置模型名（model）");
                }

                var payload = new JObject
                {
                    ["model"] = Config.Model,
                    ["temperature"] = 0,
                    ["max_tokens"] = 16,
                    ["messages"] = new JArray(
                        new JObject
                        {
                            ["role"] = "user",
                            ["content"] = "连接测试，请只回复 OK。"
                        })
                };

                int timeoutSec = Config.TimeoutSec > 0 ? Config.TimeoutSec : 60;
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
                    using (var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/chat/completions"))
                    {
                        req.Content = new StringContent(payload.ToString(), Encoding.UTF8, "application/json");
                        if (!string.IsNullOrWhiteSpace(Config.ApiKey))
                        {
                            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Config.ApiKey);
                        }

                        using (var resp = await _http.SendAsync(req, cts.Token))
                        {
                            string body = await resp.Content.ReadAsStringAsync();
                            if (!resp.IsSuccessStatusCode)
                            {
                                throw new Exception("HTTP " + (int)resp.StatusCode + "：" + Truncate(body, 300));
                            }

                            var json = JObject.Parse(body);
                            var content = json["choices"]?[0]?["message"]?["content"]?.ToString();
                            result.Success = true;
                            result.Content = string.IsNullOrWhiteSpace(content) ? Truncate(body, 300) : content;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                result.Success = false;
                result.Error = "请求超时（" + (Config.TimeoutSec > 0 ? Config.TimeoutSec : 60) + "s）";
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.Error = ex.Message;
            }
            sw.Stop();
            result.CostMs = sw.ElapsedMilliseconds;
            return result;
        }

        private static string Truncate(string s, int max)
        {
            if (string.IsNullOrEmpty(s))
            {
                return s;
            }
            return s.Length <= max ? s : s.Substring(0, max) + "...";
        }
    }
}
