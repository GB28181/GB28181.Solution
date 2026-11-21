/**
 * 全局配置
 * 供控制台各页面统一读取的全局配置
 *
 * 地址里可以写 {host}，页面加载时会替换成「当前访问控制台的主机名 / IP / 域名」，
 * 这样用 IP、域名或反向代理访问时，媒体与播放地址会自动跟随，不必逐台改配置。
 */

(function () {
    var host = (window.location && location.hostname) || '127.0.0.1';

    /** 把配置里的 {host} 替换为当前访问地址的主机名 */
    function rx(v) {
        return typeof v === 'string' ? v.replace(/\{host\}/g, host) : v;
    }

    window.APP_CONFIG = {
        /* 站点名称（本系统：视频监控平台） */
        siteName: '视频监控平台',
        subTitle: 'GB28181 视频监控平台',
        copyright: 'GB28181.Solution',

        /* 平台版本号，与解决方案根目录 Directory.Build.props 的 <Version> 保持一致 */
        version: '2.0',

        /* 接口前缀
         * 控制台由 WebAdmin 托管，同源的 /open/v1、/swagger 会被反代到 GB28181.Server，
         * 服务端通过 gRPC-HTTP 转码把对外接口暴露为 /open/v1/{Service}/{Method}。
         */
        apiPrefix: '/open/v1',

        /* 点播时用于接收媒体的地址与端口（由流媒体服务器监听）
         * 服务端只负责 SIP 协商并返回 ip/port，实际收流由流媒体服务器完成。
         * 默认跟随当前访问地址（{host}）；若流媒体服务器与控制台不在同一主机，
         * 在这里写死该服务器的 IP 即可。
         */
        media: {
            ipaddr: rx('{host}'),
            port: 9000,
            /* true=媒体地址跟随控制台访问地址（平台与流媒体同机，推荐）
             * false=使用 media.ipaddr 里写死的地址（流媒体单独部署在其它主机时） */
            followConsoleHost: true
        },

        /* 流媒体服务器（ZLMediaKit）
         * 设备把 PS/RTP 流发到 media.ipaddr:media.port，ZLM 在该端口收流，
         * 转出 WebRTC / HLS / FLV 等协议供本页播放。
         * WebRTC 走浏览器原生能力，无需引入 flv.js / hls.js。
         * ssrc：设备固定 SSRC（十进制）；ZLM 以 SSRC 的十六进制作为流名，
         *       故 streamId = ssrc.toString(16) 大写补足 8 位（如 100000001 -> 05F5E101）。
         * 播放基址同样默认跟随当前访问地址，避免用域名 / 其它 IP 打开控制台时
         * 播放地址仍指向原来的 192.168.x.x。
         */
        zlm: {
            base: rx('http://{host}:8037'),
            app: 'rtp',
            ssrc: 100000001,
            autoPlay: true,
            /* true=播放地址跟随控制台访问地址（同机部署，推荐）
             * false=保留流媒体服务器配置里的地址（单独部署在其它主机时） */
            followConsoleHost: true
        },

        /* 外网穿透端口映射（frp + FastTunnel）
         * 用公网 IP / 域名访问控制台时，播放端口要换成外网映射端口；
         * 用内网 IP（10./172.16-31./192.168./localhost）访问时仍用内网端口。
         * 注意：收流端口不再做映射，始终使用「流媒体服务器」里配置的收流端口
         *      （ZLM 9000 / 内置 9010，公网与内网同端口）。
         * 这里是「按服务器 Id 未命中时」的兜底值（SRS/M7S/自定义服务器）：
         *   22801/udp -> 5061  SIP 信令（设备注册用）
         *   8037/tcp  -> 8037  HTTP-FLV / HLS / WebRTC 信令
         *   22805/udp -> 22805 WebRTC 媒体
         */
        wanPorts: {
            sip: 22801,
            zlm: 8037,
            webrtc: 22805
        },

        /* 按流媒体服务器区分的公网端口映射（优先于上面的全局 wanPorts）。
         * 内置流媒体已改为独立端口，和 ZLM 同时运行也不冲突：
         *   内置：HTTP 8038 → 8038，收流 9010（不映射）
         *   ZLM ：HTTP 8037 → 8037，收流 9000（不映射），WebRTC 22805 → 22805
         * key 必须与「流媒体服务器」里配置的 Id 一致。 */
        wanPortsByServer: {
            'builtin-local': { zlm: 8038, webrtc: 23046 },
            'zlm-local': { zlm: 8037, webrtc: 22805 }
        },

        /* 默认查询的设备编码（当前指向模拟设备，便于开箱验证） */
        defaultDeviceId: '34020000001320000001',

        /* 设备目录/状态的轮询间隔（毫秒），0 表示关闭 */
        pollIntervalMs: 10000,

        /* 传输协议：0=TCP, 1=UDP */
        transProto: 1,

        /* 百度地图（WebGL）浏览器端 AK，「设备位置」页面用于加载地图。
         * 与 Project_gps_map/GpsMap 使用同一个 Key，如遇域名白名单限制请到百度地图开放平台补充。 */
        baiduMapAk: 'E4805d16520de693a3fe707cdc962045'
    };
})();
