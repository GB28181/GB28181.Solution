using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace GB28181.Server.WebAdmin
{
    /// <summary>
    /// 操作日志中间件：把控制台对 /open/v1/* 的每次调用记一条流水
    /// （时间、设备/通道、操作、结果、耗时、来源、请求要点）。
    /// 纯旁路记录：请求体会回填、响应体会原样透传，不改变业务行为。
    /// </summary>
    public sealed class OperationLogMiddleware
    {
        /// <summary>超过这个大小的请求/响应不缓存正文，只记状态。</summary>
        private const int MaxBodyBytes = 256 * 1024;

        /// <summary>
        /// 页面轮询类的后台调用：只表示"页面在刷"，不是用户操作，记进来会把操作日志刷满。
        /// </summary>
        private static readonly System.Collections.Generic.HashSet<string> SkipActions =
            new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "VideoSession/KeepAlive",
                "DeviceFeature/DeviceCommLog",
                "MediaServer/ListStreams",
                "MediaServer/GetActiveMediaServer",
                "MediaServer/ProbeMediaServer"
            };

        private static readonly JsonDocumentOptions JsonOptions = new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        };

        private readonly RequestDelegate _next;

        public OperationLogMiddleware(RequestDelegate next)
        {
            _next = next;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            string path = context.Request.Path.Value ?? "";
            if (!path.StartsWith("/open/v1/", StringComparison.OrdinalIgnoreCase))
            {
                await _next(context);
                return;
            }

            string action = ActionOf(path);
            if (SkipActions.Contains(action))
            {
                await _next(context);
                return;
            }

            var sw = Stopwatch.StartNew();
            string requestText = await ReadRequestBodyAsync(context.Request);

            Stream originalBody = context.Response.Body;
            using (var tee = new TeeBuffer(originalBody, MaxBodyBytes))
            {
                context.Response.Body = tee;
                bool failed = false;
                try
                {
                    await _next(context);
                }
                catch
                {
                    failed = true;
                    throw;
                }
                finally
                {
                    sw.Stop();
                    string responseText = tee.Overflow
                        ? ""
                        : Encoding.UTF8.GetString(tee.ToArray());
                    context.Response.Body = originalBody;

                    try
                    {
                        Record(context, action, requestText, responseText, (int)sw.ElapsedMilliseconds, failed);
                    }
                    catch
                    {
                        // 记录失败不能影响业务响应
                    }
                }
            }
        }

        private static async Task<string> ReadRequestBodyAsync(HttpRequest request)
        {
            try
            {
                if (request.ContentLength.HasValue && request.ContentLength.Value > MaxBodyBytes)
                {
                    return "";
                }
                request.EnableBuffering();
                using (var reader = new StreamReader(request.Body, Encoding.UTF8, false, 1024, leaveOpen: true))
                {
                    string text = await reader.ReadToEndAsync();
                    request.Body.Position = 0;
                    return text ?? "";
                }
            }
            catch
            {
                return "";
            }
        }

        private static void Record(HttpContext context, string action, string requestText, string responseText,
            int latencyMs, bool thrown)
        {
            string deviceId = "";
            string channelId = "";
            ExtractIds(requestText, ref deviceId, ref channelId);
            if (deviceId.Length == 0 && channelId.Length > 0)
            {
                deviceId = ChannelDeviceIndex.Resolve(channelId);
            }

            bool success = !thrown && IsSuccess(context.Response.StatusCode, responseText);
            string detail = Summarize(requestText);
            if (!success)
            {
                string msg = ExtractMessage(responseText);
                if (msg.Length > 0)
                {
                    detail = (detail.Length > 0 ? detail + "；" : "") + "失败：" + msg;
                }
            }

            OperationLogStore.Add(new OperationLogEntry
            {
                Time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                DeviceId = deviceId,
                ChannelId = channelId,
                Action = action,
                HttpMethod = context.Request.Method,
                StatusCode = context.Response.StatusCode,
                Success = success,
                LatencyMs = latencyMs,
                Source = context.Connection.RemoteIpAddress == null
                    ? ""
                    : context.Connection.RemoteIpAddress.ToString(),
                Detail = detail
            });
        }

        /// <summary>/open/v1/VideoSession/StartLive → VideoSession/StartLive</summary>
        private static string ActionOf(string path)
        {
            string rest = path.Substring("/open/v1/".Length).Trim('/');
            if (rest.Length == 0) { return path; }
            string[] parts = rest.Split('/');
            return parts.Length >= 2 ? parts[0] + "/" + parts[1] : parts[0];
        }

        /// <summary>从请求体里认设备/通道（GB28181 编码第 11-13 位：131=通道，其余按设备处理）。</summary>
        private static void ExtractIds(string json, ref string deviceId, ref string channelId)
        {
            if (string.IsNullOrWhiteSpace(json)) { return; }
            try
            {
                using (JsonDocument doc = JsonDocument.Parse(json, JsonOptions))
                {
                    if (doc.RootElement.ValueKind != JsonValueKind.Object) { return; }
                    foreach (JsonProperty p in doc.RootElement.EnumerateObject())
                    {
                        string name = p.Name.ToLowerInvariant();
                        if (name != "gbid" && name != "deviceid" && name != "channelid") { continue; }
                        if (p.Value.ValueKind != JsonValueKind.String) { continue; }
                        ClassifyId((p.Value.GetString() ?? "").Trim(), ref deviceId, ref channelId);
                    }
                }
            }
            catch
            {
                // 非 JSON / 超大请求体：不记录编码
            }
        }

        private static void ClassifyId(string id, ref string deviceId, ref string channelId)
        {
            if (id.Length < 20) { return; }
            string type = id.Substring(10, 3);
            if (type == "131")
            {
                if (channelId.Length == 0) { channelId = id; }
            }
            else if (deviceId.Length == 0)
            {
                deviceId = id;
            }
        }

        /// <summary>成功判定：HTTP &lt; 400，且响应体里没有 success=false / 非 0 的 code。</summary>
        private static bool IsSuccess(int statusCode, string responseText)
        {
            if (statusCode >= 400) { return false; }
            if (string.IsNullOrWhiteSpace(responseText)) { return true; }
            try
            {
                using (JsonDocument doc = JsonDocument.Parse(responseText, JsonOptions))
                {
                    JsonElement root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) { return true; }

                    JsonElement ok;
                    if (root.TryGetProperty("success", out ok) && ok.ValueKind == JsonValueKind.False)
                    {
                        return false;
                    }

                    JsonElement code;
                    if (root.TryGetProperty("code", out code) && code.ValueKind == JsonValueKind.Number
                        && code.TryGetInt32(out int c1) && c1 != 0)
                    {
                        return false;
                    }

                    JsonElement st;
                    if (root.TryGetProperty("status", out st) && st.ValueKind == JsonValueKind.Object)
                    {
                        JsonElement sc;
                        if (st.TryGetProperty("code", out sc) && sc.ValueKind == JsonValueKind.Number
                            && sc.TryGetInt32(out int c2) && c2 != 0 && c2 != 200)
                        {
                            return false;
                        }
                    }
                    return true;
                }
            }
            catch
            {
                return true;
            }
        }

        private static string ExtractMessage(string responseText)
        {
            if (string.IsNullOrWhiteSpace(responseText)) { return ""; }
            try
            {
                using (JsonDocument doc = JsonDocument.Parse(responseText, JsonOptions))
                {
                    JsonElement root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) { return ""; }
                    JsonElement v;
                    if (root.TryGetProperty("message", out v) && v.ValueKind == JsonValueKind.String)
                    {
                        return v.GetString() ?? "";
                    }
                    if (root.TryGetProperty("msg", out v) && v.ValueKind == JsonValueKind.String)
                    {
                        return v.GetString() ?? "";
                    }
                    JsonElement st;
                    if (root.TryGetProperty("status", out st) && st.ValueKind == JsonValueKind.Object
                        && st.TryGetProperty("msg", out v) && v.ValueKind == JsonValueKind.String)
                    {
                        return v.GetString() ?? "";
                    }
                }
            }
            catch
            {
            }
            return "";
        }

        /// <summary>请求要点：压掉换行与多余空白，最长 200 字。</summary>
        private static string Summarize(string requestText)
        {
            if (string.IsNullOrWhiteSpace(requestText)) { return ""; }
            var sb = new StringBuilder(requestText.Length);
            bool space = false;
            foreach (char c in requestText)
            {
                if (char.IsWhiteSpace(c))
                {
                    space = true;
                    continue;
                }
                if (space && sb.Length > 0) { sb.Append(' '); }
                space = false;
                sb.Append(c);
                if (sb.Length >= 200) { break; }
            }
            return sb.ToString();
        }

        /// <summary>
        /// 边写边缓冲的响应流：数据实时透传给客户端，同时最多缓存 cap 字节供日志判定；
        /// 超过 cap 后置 Overflow（不再继续占用内存），只记状态不记响应体。
        /// </summary>
        private sealed class TeeBuffer : Stream
        {
            private readonly Stream _target;
            private readonly int _cap;
            private readonly MemoryStream _buf = new MemoryStream();
            private bool _overflow;

            public bool Overflow => _overflow;

            public TeeBuffer(Stream target, int cap)
            {
                _target = target;
                _cap = cap;
            }

            public byte[] ToArray() => _buf.ToArray();

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => _buf.Length;
            public override long Position { get => _buf.Position; set => _buf.Position = value; }

            // 同步 Flush 在 Kestrel 默认配置（AllowSynchronousIO=false）下同样不允许，置空避免抛错
            public override void Flush() { }

            public override Task FlushAsync(CancellationToken cancellationToken)
                => _target.FlushAsync(cancellationToken);

            public override void Write(byte[] buffer, int offset, int count)
            {
                // Kestrel 默认 AllowSynchronousIO=false，同步写会抛异常；调用方必须走 WriteAsync
                throw new NotSupportedException("Synchronous writes are disallowed; use WriteAsync");
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
                => WriteAsyncInternal(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
                => WriteAsyncInternal(buffer, cancellationToken);

            private async ValueTask WriteAsyncInternal(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
            {
                await _target.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (_overflow) { return; }

                int remain = _cap - (int)_buf.Length;
                if (remain <= 0)
                {
                    _overflow = true;
                    return;
                }
                ReadOnlySpan<byte> span = buffer.Span;
                int n = Math.Min(remain, span.Length);
                _buf.Write(span.Slice(0, n));
                if (n < span.Length) { _overflow = true; }
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }
}
