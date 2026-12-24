using System;
using System.Linq;
using System.Threading.Tasks;
using GB28181.Server.OpenApi.Core;
using GB28181.Server.OpenApi.Models;
using Microsoft.AspNetCore.Mvc;

namespace GB28181.Server.OpenApi.Controllers
{
    /// <summary>
    /// 流媒体服务器配置 RESTful 接口（/open/api/media-server/* + GET /open/api/streams）。
    /// 对应 gRPC 服务 MediaServer（MediaServerImpl）：服务器清单、当前使用项、单台/全部探测、新增/修改/删除、切换当前项、流列表。
    /// 业务逻辑与持久化统一放在 MediaServerStore（与 gRPC 入口共用同一份实现），本类只做 RespResult 包装。
    /// </summary>
    [ApiController]
    [Route("open/api/media-server")]
    public class MediaServerController : ControllerBase
    {
        /// <summary>列出全部流媒体服务器（不发起网络探测），并标出「当前使用」的一台。</summary>
        [HttpGet("servers")]
        public async Task<RespResultData> Servers()
        {
            try
            {
                var result = await MediaServerStore.ListAsync();
                return RespResult.Sucess(new
                {
                    servers = result.Servers.Select(MediaServerStore.PublicView).ToList(),
                    active = MediaServerStore.PublicView(result.Active)
                });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>取当前使用的流媒体服务器（ActiveId 指向的项不存在时退化为清单第一台）。</summary>
        [HttpGet("active")]
        public async Task<RespResultData> Active()
        {
            try
            {
                var dto = await MediaServerStore.GetActiveAsync();
                return RespResult.Sucess(MediaServerStore.PublicView(dto ?? new MediaServerDto()));
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>探测单台服务器状态（在线、版本、流数、客户端数、耗时）。</summary>
        [HttpPost("probe")]
        public async Task<RespResultData> Probe([FromBody] MediaServerIdRequestDto req)
        {
            try
            {
                string id = req?.Id ?? "";
                if (string.IsNullOrWhiteSpace(id))
                {
                    return RespResult.Faild("缺少 id", ResponseCode.DATA_ERROR);
                }
                return RespResult.Sucess(MediaServerStore.PublicView(await MediaServerStore.ProbeAsync(id)));
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>探测全部服务器（并发探测，单台最多等 12 秒，未完成项标记为「探测超时」）。</summary>
        [HttpPost("probe-all")]
        public async Task<RespResultData> ProbeAll()
        {
            try
            {
                var result = await MediaServerStore.ProbeAllAsync();
                return RespResult.Sucess(new
                {
                    servers = result.Servers.Select(MediaServerStore.PublicView).ToList(),
                    active = MediaServerStore.PublicView(result.Active)
                });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>新增或修改一台服务器（id 为空视为新增，自动生成 ms-xxxxxxxx）。</summary>
        [HttpPost("save")]
        public async Task<RespResultData> Save([FromBody] MediaServerDto request)
        {
            try
            {
                if (request == null)
                {
                    return RespResult.Faild("请求参数为空", ResponseCode.DATA_ERROR);
                }
                if (string.IsNullOrWhiteSpace(request.Name))
                {
                    return RespResult.Faild("请填写名称", ResponseCode.DATA_ERROR);
                }
                if (string.IsNullOrWhiteSpace(request.ApiBase))
                {
                    return RespResult.Faild("请填写 API 地址", ResponseCode.DATA_ERROR);
                }

                var (ok, message) = await MediaServerStore.SaveAsync(request);
                if (!ok)
                {
                    return RespResult.Faild(message);
                }
                return RespResult.Sucess(new { success = true, message });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>删除一台服务器；若删除的正是「当前使用」，自动改指向清单第一台。</summary>
        [HttpPost("delete")]
        public async Task<RespResultData> Delete([FromBody] MediaServerIdRequestDto req)
        {
            try
            {
                string id = req?.Id ?? "";
                if (string.IsNullOrWhiteSpace(id))
                {
                    return RespResult.Faild("缺少 id", ResponseCode.DATA_ERROR);
                }
                var (ok, message) = await MediaServerStore.DeleteAsync(id);
                if (!ok)
                {
                    return RespResult.Faild(message, message == "服务器不存在"
                        ? ResponseCode.NOT_FOUND
                        : ResponseCode.System_ERROR);
                }
                return RespResult.Sucess(new { success = true, message });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>指定当前使用的服务器（影响后续新建点播所使用的媒体服务器）。</summary>
        [HttpPost("set-active")]
        public async Task<RespResultData> SetActive([FromBody] MediaServerIdRequestDto req)
        {
            try
            {
                string id = req?.Id ?? "";
                if (string.IsNullOrWhiteSpace(id))
                {
                    return RespResult.Faild("缺少 id", ResponseCode.DATA_ERROR);
                }
                var (ok, message) = await MediaServerStore.SetActiveAsync(id);
                if (!ok)
                {
                    return RespResult.Faild(message, message == "服务器不存在"
                        ? ResponseCode.NOT_FOUND
                        : ResponseCode.System_ERROR);
                }
                return RespResult.Sucess(new { success = true, message });
            }
            catch (Exception ex)
            {
                return RespResult.Faild(ex.Message);
            }
        }

        /// <summary>列出当前流媒体服务器上的媒体流（仅 ZLMediaKit / 内置流媒体支持）。</summary>
        [HttpGet("/open/api/streams")]
        public async Task<RespResultData> Streams()
        {
            try
            {
                // 先做无需联网的前置判断，保证失败时的业务码与原实现一致（404 / 400）
                var current = await MediaServerStore.GetActiveAsync();
                if (current == null)
                {
                    return RespResult.Faild("未配置流媒体服务器", ResponseCode.NOT_FOUND);
                }
                string type = (current.Type ?? "custom").ToLowerInvariant();
                if (type != "zlm" && type != "builtin")
                {
                    return RespResult.Faild("当前流媒体服务器类型为 " + type + "，暂不支持列出媒体流（仅 ZLMediaKit / 内置流媒体）", ResponseCode.DATA_ERROR);
                }

                var result = await MediaServerStore.ListStreamsAsync();
                if (!result.Success)
                {
                    return RespResult.Faild(result.Message, ResponseCode.System_ERROR);
                }

                var streams = result.Streams
                    .Select(x => new
                    {
                        app = x.App,
                        stream = x.Stream,
                        codec = x.Codec,
                        width = x.Width,
                        height = x.Height,
                        aliveSeconds = x.AliveSeconds,
                        createStamp = x.CreateStamp
                    }).ToList();
                return RespResult.Sucess(new { type = result.Type, success = true, message = result.Message, streams });
            }
            catch (Exception ex)
            {
                return RespResult.Faild("查询失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 截图（统一能力入口）：按当前使用的流媒体服务器类型自动对接其截图接口，
        /// 统一返回 JPEG 字节（base64）与可访问地址。设备详情页「截图」按钮调用。
        /// </summary>
        [HttpPost("snap")]
        public async Task<RespResultData> Snap([FromBody] MediaSnapRequestDto req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.Stream))
                {
                    return RespResult.Faild("缺少流名（stream）", ResponseCode.DATA_ERROR);
                }
                var result = await MediaCapability.CaptureSnapshotAsync(
                    req.Stream, req.Timeout > 0 ? req.Timeout : 4000);
                if (!result.Success)
                {
                    return RespResult.Faild(result.Message, ResponseCode.System_ERROR);
                }
                return RespResult.Sucess(new
                {
                    success = true,
                    message = result.Message,
                    type = result.Type,
                    image = result.Image == null ? "" : Convert.ToBase64String(result.Image),
                    image_format = result.ImageFormat ?? "jpg",
                    image_url = result.ImageUrl ?? ""
                });
            }
            catch (Exception ex)
            {
                return RespResult.Faild("截图失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 获取播放地址（统一能力入口）：按当前使用的流媒体服务器类型生成可播放 URL。
        /// </summary>
        [HttpPost("play-url")]
        public async Task<RespResultData> PlayUrl([FromBody] MediaPlayUrlRequestDto req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.Stream))
                {
                    return RespResult.Faild("缺少流名（stream）", ResponseCode.DATA_ERROR);
                }
                // 统一能力入口：播放地址 + 当前流媒体支持的播放格式清单
                var result = await MediaCapability.GetPlayUrlsAsync(req.Stream);
                if (!result.Success)
                {
                    return RespResult.Faild(result.Message, ResponseCode.System_ERROR);
                }
                return RespResult.Sucess(new
                {
                    success = true,
                    message = result.Message,
                    type = result.Type,
                    app = result.App,
                    flv_url = result.FlvUrl ?? "",
                    ws_flv_url = result.WsFlvUrl ?? "",
                    hls_url = result.HlsUrl ?? "",
                    formats = result.Formats.Select(f => new { type = f.Type, url = f.Url }).ToList()
                });
            }
            catch (Exception ex)
            {
                return RespResult.Faild("获取播放地址失败：" + ex.Message);
            }
        }
    }

    /// <summary>按 id 定位服务器的请求（探测/删除/切换当前项）。</summary>
    public class MediaServerIdRequestDto
    {
        public string Id { get; set; }
    }

    /// <summary>截图请求（统一能力入口）。</summary>
    public class MediaSnapRequestDto
    {
        public string Stream { get; set; }
        public int Timeout { get; set; }
    }

    /// <summary>播放地址请求（统一能力入口）。</summary>
    public class MediaPlayUrlRequestDto
    {
        public string Stream { get; set; }
    }
}
