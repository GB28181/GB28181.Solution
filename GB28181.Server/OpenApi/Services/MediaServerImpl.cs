using System.Threading.Tasks;
using GB28181.Server.OpenApi.Core;
using GB28181.Servers;
using Grpc.Core;

namespace GB28181.Service.Protos.MediaServer
{
    /// <summary>
    /// 流媒体服务器配置服务（gRPC 入口）。
    ///
    /// 背景：本平台只负责 SIP 信令，设备把 PS/RTP 流发到「流媒体服务器」，
    /// 再由它转出 WebRTC / FLV / HLS 供浏览器播放。不同项目的流媒体服务器
    /// 可能不同（ZLMediaKit、SRS、M7S、内置流媒体……），因此这里把接入信息做成可维护的清单：
    ///   - 支持多台、多种类型（zlm / srs / m7s / builtin / custom）
    ///   - 可指定「当前使用」的一台
    ///   - 可探测运行状态（在线、版本、流数、客户端数、耗时）
    ///
    /// 业务逻辑与持久化统一放在 <see cref="MediaServerStore"/>（RESTful 入口 MediaServerController 同样调用它），
    /// 本类只负责 proto 类型与共享 DTO 之间的转换。配置持久化在 Config/mediaServers.json。
    /// </summary>
    public class MediaServerImpl : MediaServer.MediaServerBase
    {
        public MediaServerImpl(ISIPServiceDirector sipServiceDirector)
        {
            // 首次构造时注入单例点播会话管理器（后台探查是静态入口，拿不到 DI）；
            // 顺带触发默认清单的初始化（由 MediaServerStore 幂等完成）。
            MediaServerStore.SetSipServiceDirector(sipServiceDirector);
            MediaServerStore.GetServerIds();
        }

        /// <summary>启动时注入单例点播会话管理器（后台探查是静态入口，拿不到 DI）。</summary>
        internal static void SetSipServiceDirector(ISIPServiceDirector director)
        {
            MediaServerStore.SetSipServiceDirector(director);
        }

        // ============================================================ 接口实现

        /// <summary>
        /// <para>接口：<c>MediaServer/ListMediaServers</c> —— 列出全部流媒体服务器（REST: POST /v1/MediaServer/ListMediaServers）</para>
        /// <para>作用：读取已保存的服务器清单（不发起网络探测），并标出「当前使用」的一台。</para>
        /// <para>入参：无（空请求体）。</para>
        /// <para>返回：MediaServerListReply —— servers 清单 + active（当前使用项，无则为空）。</para>
        /// </summary>
        public override async Task<MediaServerListReply> ListMediaServers(MediaServerEmpty request, ServerCallContext context)
        {
            var result = await MediaServerStore.ListAsync();
            var reply = new MediaServerListReply();
            foreach (var s in result.Servers)
            {
                reply.Servers.Add(ToProto(s));
            }
            reply.Active = result.Active == null ? null : ToProto(result.Active);
            return reply;
        }

        /// <summary>
        /// <para>接口：<c>MediaServer/GetActiveMediaServer</c> —— 取当前使用的流媒体服务器（REST: POST /v1/MediaServer/GetActiveMediaServer）</para>
        /// <para>作用：返回「当前使用」那一台的配置（新建点播时把流发给它）。</para>
        /// <para>入参：无。</para>
        /// <para>返回：MediaServerItem；ActiveId 指向的项不存在时退化为清单第一台，清单为空时返回空对象。</para>
        /// </summary>
        public override async Task<MediaServerItem> GetActiveMediaServer(MediaServerEmpty request, ServerCallContext context)
        {
            var dto = await MediaServerStore.GetActiveAsync();
            return dto == null ? new MediaServerItem() : ToProto(dto);
        }

        /// <summary>
        /// <para>接口：<c>MediaServer/ListStreams</c> —— 列出当前服务器上的媒体流（REST: POST /v1/MediaServer/ListStreams）</para>
        /// <para>作用：设备的流名由设备自己决定（ZLM 是 SSRC 十六进制），控制台无法预知；
        /// 这里向当前 ZLMediaKit 查一次 getMediaList，页面据此生成可播放地址。</para>
        /// <para>入参：无。</para>
        /// <para>返回：MediaStreamListReply；非 ZLM 类型时 success=false 并说明原因。</para>
        /// </summary>
        public override async Task<MediaStreamListReply> ListStreams(MediaServerEmpty request, ServerCallContext context)
        {
            var result = await MediaServerStore.ListStreamsAsync();
            var reply = new MediaStreamListReply
            {
                Success = result.Success,
                Message = result.Message ?? string.Empty,
                Type = result.Type ?? string.Empty
            };
            foreach (var s in result.Streams)
            {
                reply.Streams.Add(new MediaStreamItem
                {
                    App = s.App ?? string.Empty,
                    Stream = s.Stream ?? string.Empty,
                    Codec = s.Codec ?? string.Empty,
                    Width = s.Width,
                    Height = s.Height,
                    AliveSeconds = s.AliveSeconds,
                    CreateStamp = s.CreateStamp
                });
            }
            return reply;
        }

        /// <summary>
        /// <para>接口：<c>MediaServer/GetSnap</c> —— 对指定流截图（REST: POST /v1/MediaServer/GetSnap）</para>
        /// <para>作用：按「当前使用的流媒体服务器」类型自动对接截图接口（内置流媒体 / ZLMediaKit），
        /// 统一返回 JPEG 图片字节。调用方（如设备详情页截图按钮）不感知底层是哪个流媒体。</para>
        /// <para>入参：stream 流名（SSRC 十六进制大写）；timeout 超时毫秒（可选）。</para>
        /// <para>返回：MediaSnapReply —— success/message/type + image（JPEG 字节）+ image_url（可选）。</para>
        /// </summary>
        public override async Task<MediaSnapReply> GetSnap(MediaSnapRequest request, ServerCallContext context)
        {
            var result = await MediaCapability.CaptureSnapshotAsync(
                request.Stream ?? string.Empty,
                request.Timeout > 0 ? request.Timeout : 4000);

            var reply = new MediaSnapReply
            {
                Success = result.Success,
                Message = result.Message ?? string.Empty,
                Type = result.Type ?? string.Empty,
                ImageUrl = result.ImageUrl ?? string.Empty,
                ImageFormat = result.ImageFormat ?? string.Empty
            };
            if (result.Image != null)
            {
                reply.Image = Google.Protobuf.ByteString.CopyFrom(result.Image);
            }
            return reply;
        }

        /// <summary>
        /// <para>接口：<c>MediaServer/GetPlayUrl</c> —— 获取指定流的可播放地址（REST: POST /v1/MediaServer/GetPlayUrl）</para>
        /// <para>作用：按「当前使用的流媒体服务器」类型生成统一可播放 URL（内置流媒体/ZLM 的 HTTP-FLV+HLS、M7S 的 /flv/ HTTP-FLV、SRS/custom 的常规 HTTP-FLV）。</para>
        /// <para>入参：stream 流名（SSRC 十六进制大写）。</para>
        /// <para>返回：MediaPlayUrlReply —— success/message/type/app + flv_url/hls_url。</para>
        /// </summary>
        public override async Task<MediaPlayUrlReply> GetPlayUrl(MediaPlayUrlRequest request, ServerCallContext context)
        {
            var result = await MediaCapability.GetPlayUrlAsync(request.Stream ?? string.Empty);
            return new MediaPlayUrlReply
            {
                Success = result.Success,
                Message = result.Message ?? string.Empty,
                Type = result.Type ?? string.Empty,
                App = result.App ?? string.Empty,
                FlvUrl = result.FlvUrl ?? string.Empty,
                HlsUrl = result.HlsUrl ?? string.Empty
            };
        }

        /// <summary>
        /// <para>接口：<c>MediaServer/ProbeMediaServer</c> —— 探测单台服务器状态（REST: POST /v1/MediaServer/ProbeMediaServer）</para>
        /// <para>作用：按类型调用该服务器的 HTTP API 取运行信息（zlm: /index/api/getMediaList?secret=…；srs: /api/v1/versions；
        /// 其它类型走通用连通性探测），返回在线状态、版本、流数、客户端数与耗时。</para>
        /// <para>入参：id —— 清单里的服务器标识。</para>
        /// <para>返回：MediaServerItem；id 不存在时 online=false、message="服务器不存在"；探测异常时 online=false 且 message 给出原因。</para>
        /// </summary>
        public override async Task<MediaServerItem> ProbeMediaServer(MediaServerIdRequest request, ServerCallContext context)
        {
            var dto = await MediaServerStore.ProbeAsync(request.Id);
            return ToProto(dto);
        }

        /// <summary>
        /// <para>接口：<c>MediaServer/ProbeAllMediaServers</c> —— 探测全部服务器（REST: POST /v1/MediaServer/ProbeAllMediaServers）</para>
        /// <para>作用：并发探测清单里的每一台（探测走网络，刻意放在锁之外），单台最多等 12 秒。</para>
        /// <para>入参：无。</para>
        /// <para>返回：MediaServerListReply；未在 12 秒内完成的项 online=false、message="探测超时"。</para>
        /// </summary>
        public override async Task<MediaServerListReply> ProbeAllMediaServers(MediaServerEmpty request, ServerCallContext context)
        {
            var result = await MediaServerStore.ProbeAllAsync();
            var reply = new MediaServerListReply();
            foreach (var s in result.Servers)
            {
                reply.Servers.Add(ToProto(s));
            }
            reply.Active = result.Active == null ? null : ToProto(result.Active);
            return reply;
        }

        /// <summary>
        /// <para>接口：<c>MediaServer/SaveMediaServer</c> —— 新增或修改一台服务器（REST: POST /v1/MediaServer/SaveMediaServer）</para>
        /// <para>作用：把表单写入清单并持久化到 Config/mediaServers.json；id 为空视为新增（自动生成 ms-xxxxxxxx）。</para>
        /// <para>入参：name / api_base 必填；type（zlm / srs / 其它，缺省 custom）、secret、media_ip、rtp_port、play_base、app、remark 选填。</para>
        /// <para>返回：MediaServerOpReply；校验失败或写盘异常时 success=false 且 message 说明原因；清单为空或没有当前项时，
        /// 新加的第一台自动成为当前使用（已有清单时不会因此误切换）。</para>
        /// </summary>
        public override async Task<MediaServerOpReply> SaveMediaServer(MediaServerItem request, ServerCallContext context)
        {
            var (ok, message) = await MediaServerStore.SaveAsync(ToDto(request));
            return new MediaServerOpReply { Success = ok, Message = message ?? string.Empty };
        }

        /// <summary>
        /// <para>接口：<c>MediaServer/DeleteMediaServer</c> —— 删除一台服务器（REST: POST /v1/MediaServer/DeleteMediaServer）</para>
        /// <para>作用：从清单中移除并持久化；若删的正是「当前使用」，自动改指向清单第一台（没有则清空 ActiveId）。</para>
        /// <para>入参：id 服务器标识。</para>
        /// <para>返回：MediaServerOpReply；id 不存在时 success=false、message="服务器不存在"。</para>
        /// </summary>
        public override async Task<MediaServerOpReply> DeleteMediaServer(MediaServerIdRequest request, ServerCallContext context)
        {
            var (ok, message) = await MediaServerStore.DeleteAsync(request.Id);
            return new MediaServerOpReply { Success = ok, Message = message ?? string.Empty };
        }

        /// <summary>
        /// <para>接口：<c>MediaServer/SetActiveMediaServer</c> —— 指定当前使用的服务器（REST: POST /v1/MediaServer/SetActiveMediaServer）</para>
        /// <para>作用：把 ActiveId 切到指定项并持久化，影响后续新建点播所使用的媒体服务器。</para>
        /// <para>入参：id 服务器标识。</para>
        /// <para>返回：MediaServerOpReply；id 不在清单中时 success=false、message="服务器不存在"。</para>
        /// </summary>
        public override async Task<MediaServerOpReply> SetActiveMediaServer(MediaServerIdRequest request, ServerCallContext context)
        {
            var (ok, message) = await MediaServerStore.SetActiveAsync(request.Id);
            return new MediaServerOpReply { Success = ok, Message = message ?? string.Empty };
        }

        // ============================================================ 类型转换

        private static MediaServerItem ToProto(MediaServerDto s)
        {
            return new MediaServerItem
            {
                Id = s.Id ?? string.Empty,
                Name = s.Name ?? string.Empty,
                Type = s.Type ?? string.Empty,
                ApiBase = s.ApiBase ?? string.Empty,
                SecretConfigured = !string.IsNullOrEmpty(s.Secret),
                MediaIp = s.MediaIp ?? string.Empty,
                RtpPort = s.RtpPort,
                PlayBase = s.PlayBase ?? string.Empty,
                App = s.App ?? string.Empty,
                Active = s.Active,
                Remark = s.Remark ?? string.Empty,
                Online = s.Online,
                Version = s.Version ?? string.Empty,
                Streams = s.Streams,
                Clients = s.Clients,
                LatencyMs = s.LatencyMs,
                Message = s.Message ?? string.Empty,
                ProbeIntervalSeconds = s.ProbeIntervalSeconds,
                ProbeScheduleEnabled = s.ProbeScheduleEnabled,
                WebRtcPort = s.WebRtcPort
            };
        }

        private static MediaServerDto ToDto(MediaServerItem s)
        {
            if (s == null) return null;
            return new MediaServerDto
            {
                Id = s.Id,
                Name = s.Name,
                Type = s.Type,
                ApiBase = s.ApiBase,
                Secret = s.Secret,
                MediaIp = s.MediaIp,
                RtpPort = s.RtpPort,
                PlayBase = s.PlayBase,
                App = s.App,
                Active = s.Active,
                Remark = s.Remark,
                Online = s.Online,
                Version = s.Version,
                Streams = s.Streams,
                Clients = s.Clients,
                LatencyMs = s.LatencyMs,
                Message = s.Message,
                ProbeIntervalSeconds = s.ProbeIntervalSeconds,
                ProbeScheduleEnabled = s.ProbeScheduleEnabled,
                WebRtcPort = s.WebRtcPort
            };
        }
    }
}
