/**
 * 全局配置
 * 参照「研究-远程穿透 / wwwroot/config/appsettings.js」的约定，供各页面引入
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
        /* 站点名称 */
        siteName: 'GB28181 视频监控平台',
        subTitle: 'WEB ADMIN CONSOLE',
        copyright: 'GB28181.Solution',

        /* 平台版本号，与解决方案根目录 Directory.Build.props 的 <Version> 保持一致 */
        version: '2.0.0',

        /* 接口前缀
         * 控制台与 GB28181.Server 同源（静态页面就放在 Server 的 wwwroot 下），
         * 服务端通过 gRPC-HTTP 转码把接口暴露为 /v1/{Service}/{Method}，因此直接用 '/v1'。
         * 如果改由 nginx 等反向代理托管，再按代理前缀调整（例如 '/api/gb'）。
         */
        apiPrefix: '/v1',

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
         * 用公网 IP / 域名访问控制台时，媒体收流和播放端口要换成外网映射端口；
         * 用内网 IP（10./172.16-31./192.168./localhost）访问时仍用内网端口。
         *   22801/udp -> 5061  SIP 信令（设备注册用）
         *   22804/udp -> 9000  设备 PS/RTP 收流
         *   22803/tcp -> 8037  ZLM HTTP-FLV / HLS / WebRTC 信令
         *   22805/udp -> 8000  WebRTC 媒体
         */
        wanPorts: {
            sip: 22801,
            media: 22804,
            zlm: 22803,
            webrtc: 22805
        },

        /* 默认查询的设备编码（当前指向模拟设备，便于开箱验证） */
        defaultDeviceId: '34020000001320000001',

        /* 设备目录/状态的轮询间隔（毫秒），0 表示关闭 */
        pollIntervalMs: 10000,

        /* 传输协议：0=TCP, 1=UDP */
        transProto: 1
    };
})();
