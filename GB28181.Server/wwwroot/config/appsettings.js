/**
 * 全局配置
 * 参照「研究-远程穿透 / wwwroot/config/appsettings.js」的约定，供各页面引入
 */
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
     * 注意：这里要填【流媒体服务器所在主机】的地址 —— 设备会把流发到这里。
     */
    media: {
        ipaddr: '192.168.197.31',
        port: 9000
    },

    /* 流媒体服务器（ZLMediaKit）
     * 设备把 PS/RTP 流发到 media.ipaddr:media.port，ZLM 在该端口收流，
     * 转出 WebRTC / HLS / FLV 等协议供本页播放。
     * WebRTC 走浏览器原生能力，无需引入 flv.js / hls.js。
     * ssrc：设备固定 SSRC（十进制）；ZLM 以 SSRC 的十六进制作为流名，
     *       故 streamId = ssrc.toString(16) 大写补足 8 位（如 100000001 -> 05F5E101）。
     */
    zlm: {
        base: 'http://192.168.197.31:8037',
        app: 'rtp',
        ssrc: 100000001,
        autoPlay: true
    },

    /* 默认查询的设备编码（当前指向模拟设备，便于开箱验证） */
    defaultDeviceId: '34020000001320000001',

    /* 设备目录/状态的轮询间隔（毫秒），0 表示关闭 */
    pollIntervalMs: 10000,

    /* 传输协议：0=TCP, 1=UDP */
    transProto: 1
};
