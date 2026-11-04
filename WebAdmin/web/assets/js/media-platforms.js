/* 流媒体服务器平台资料 + 公共渲染：media.html（列表）与 media-edit.html（新增/编辑）共用 */
(function (window) {
    'use strict';

    /* ---------------- 平台资料库 ----------------
     * 每种流媒体服务器一套「接入说明」：
     *   repo/docs/api/hook —— 官方地址（开源仓库 / 文档 / 接口 / 扩展）
     *   deploy   —— 部署方法
     *   cfg      —— 配置说明（关键配置项）
     *   play     —— 播放地址说明
     *   defaults —— 默认示例参数（{host} 会替换为当前访问的主机名）
     *   role/note/probe —— 在本平台中的角色 / 注意事项 / 探测接口
     */
    var PLATFORMS = {
        builtin: {
            label: '内置流媒体（本机）',
            desc: '平台自带的轻量流媒体：在本服务进程内接收设备的 RTP/PS 流（H.264 直通，H.265 自动转码为 H.264），' +
                  '可出 WebRTC / HTTP-FLV / HLS，并支持 JPEG 截图与录像落盘，不需要额外部署第三方组件。',
            repo: '',
            docs: '',
            api: '',
            hook: '',
            deploy: '无需部署。服务端常驻监听：UDP 9010（设备 PS/RTP 收流）、TCP 8038（HTTP 与 WebRTC 信令）、' +
                    'UDP 23046（WebRTC 媒体，rtcp-mux 单端口，落在公网 23000-23050）；录像默认写入 /app/recordings。',
            cfg: '服务端监听 8038/tcp、9010/udp、23046/udp；' +
                 '「收流 IP」仅用于补充 WebRTC 候选地址，外网访问时服务端会自动使用浏览器访问的主机名/IP；' +
                 'H.265 转码与截图依赖容器内 ffmpeg（可用环境变量 GB28181_FFMPEG_PATH 指定路径）。',
            play: 'WebRTC 走 /index/api/webrtc?app=rtp&stream=<流名>&type=play（页面已内置，无需第三方库）；' +
                  'HTTP-FLV /rtp/<流名>.live.flv；HLS /rtp/<流名>/hls.m3u8；截图 /index/api/getSnap?stream=<流名>&timeout=<毫秒>；' +
                  'GB28181 场景 <流名> = 本次点播返回 SSRC 的 8 位大写十六进制。',
            defaults: { apiBase: 'http://{host}:8038', secret: '', rtpPort: 9010,
                        playBase: 'http://{host}:8038', app: 'rtp' },
            role: '本平台内置的收流与播放能力：RTP 9010 收流 → PS 解复用 →（H.265 转码）→ H.264 → WebRTC / FLV / HLS；' +
                  '支持录像落盘与 JPEG 截图。',
            note: '视频支持 H.264 直通、H.265 转码；音频按 PES 透传（G.711 / MP2），FLV 音轨兼容性以播放器为准。',
            probe: '探测接口：/index/api/getMediaList、/index/api/getServerConfig；截图 /index/api/getSnap'
        },
        zlm: {
            label: 'ZLMediaKit',
            desc: 'C++ 开源流媒体服务器，支持 GB28181（RTP/PS）收流，并转出 RTSP / RTMP / HTTP-FLV / HLS / WebRTC；' +
                  '提供完整的 RESTful API 与 Web Hook。',
            repo: 'https://github.com/ZLMediaKit/ZLMediaKit',
            docs: 'https://docs.zlmediakit.com/zh/',
            api: 'https://docs.zlmediakit.com/guide/media_server/restful_api.html',
            hook: 'https://docs.zlmediakit.com/guide/media_server/web_hook_api.html',
            deploy: '① Docker（推荐）：docker run -d --name zlm --network host zlmediakit/zlmediakit:master；' +
                    '② 源码：git clone 后 cmake 编译，产物为 MediaServer 可执行文件；' +
                    '③ 配置为镜像默认的 conf/config.ini（挂载到 /opt/media/conf）。',
            cfg: '关键配置项（conf/config.ini）：[rtp_proxy] port=<收流端口，本环境 9000>；' +
                 '[api] secret=<API 密钥，必填且不能是内置默认值，否则 ZLM 会判定 invalid 并自动改写为随机值>；' +
                 '[http] port=<播放与 API 共用的 HTTP 端口>；[rtc] externIP=<对外 IP，WebRTC 用>。',
            play: '播放地址（app 取决于收流方式，GB 收流默认 app=rtp）：' +
                  'HTTP-FLV http://{host}:<http端口>/<app>/<流名>.live.flv；' +
                  'HLS http://{host}:<http端口>/<app>/<流名>/hls.m3u8；' +
                  'RTSP rtsp://{host}:554/<app>/<流名>；' +
                  'WebRTC 走信令接口 /index/api/webrtc?app=<app>&stream=<流名>&type=play（页面已内置，无需第三方库）。' +
                  'GB28181 场景下 <流名> = 设备 SSRC 的十六进制大写 8 位，例如 SSRC=100000001 → 05F5E101。',
            defaults: { apiBase: 'http://{host}:8037', secret: '2f8b1c4e9a6d47f0b3e5c8a1d7f24609',
                        rtpPort: 9000, playBase: 'http://{host}:8037', app: 'rtp' },
            role: '本平台中承担 GB28181 收流（UDP PS/RTP）+ 播放：收流端口 = rtp_proxy.port（默认 9000），播放基址 = [http] port。',
            note: '若把本机 ZLM 之外的另一台 ZLM 接入，注意它的 [api] secret 要单独取；' +
                  '平台探测用的是 /index/api/getMediaList?secret=…。',
            probe: '探测接口：/index/api/getMediaList?secret=…（密钥需与 config.ini 的 [api] secret 一致；ZLM 会拒绝默认密钥并自动改随机值）'
        },
        srs: {
            label: 'SRS',
            desc: 'Simple Realtime Server，国产开源流媒体服务器，支持 RTMP / HLS / HTTP-FLV / WebRTC / SRT，' +
                  '并提供 Stream Caster（转封装收流）与 vhost forward（流转发）能力。',
            repo: 'https://github.com/ossrs/srs',
            docs: 'https://ossrs.net/lts/zh-cn/docs/v6/doc/',
            api: 'https://ossrs.net/lts/zh-cn/docs/v6/doc/http-api',
            hook: 'https://ossrs.net/lts/zh-cn/docs/v6/doc/streamer',
            deploy: '① Docker（推荐）：docker run -d --name srs --network host ossrs/srs:6（官方镜像默认启动命令是 ' +
                    './objs/srs -c conf/docker.conf，因此自定义配置的文件名必须是 docker.conf，挂到 /usr/local/srs/conf）；' +
                    '② 源码：./configure --gb28181=on && make（需要 GB 能力时必须带 --gb28181=on）。',
            cfg: '关键配置项：stream_caster { caster mpegts_over_udp; listen <TS 收流端口>; ' +
                 'output rtmp://127.0.0.1:<自身RTMP端口>/live/<流名>; }；' +
                 'vhost __defaultVhost__ { forward { enabled on; destination <下游 ip:端口>; } }；' +
                 'http_api { listen <API 端口>; }；http_server { listen <HTTP 端口>; }；rtc_server { candidate <对外 IP>; }。',
            play: '播放地址（默认 app=live）：HTTP-FLV http://{host}:<HTTP端口>/live/<流名>.flv；' +
                  'HLS http://{host}:<HTTP端口>/live/<流名>.m3u8；RTMP rtmp://{host}:<RTMP端口>/live/<流名>；' +
                  'WebRTC 走 /rtc/v1/whep/?app=live&stream=<流名>。' +
                  '注意 SRS 的播放路径不带 /flv/ 之类前缀（与 M7S 不同）。',
            defaults: { apiBase: 'http://{host}:11985', secret: '', rtpPort: 18935,
                        playBase: 'http://{host}:18080', app: 'live' },
            role: '本平台中承担「收流转发」：' +
                  '① 收流 —— stream_caster(caster mpegts_over_udp) 在 UDP 18935 接收 MPEG-TS，' +
                  '在 SRS 内形成 rtmp://127.0.0.1:11935/live/gb28181；' +
                  '② 转发 —— vhost 的 forward 把收到的流转发给下游 RTMP 服务器（可配多条 destination）；' +
                  '③ 分发 —— 同时出 FLV / HLS / WebRTC（HTTP 18080、WebRTC 18000/udp）。',
            note: '① GB28181 PS 直收 —— SRS 的 caster gb28181 可用，但要求 GB/T 28181-2016、媒体走 TCP 单端口、音频必须 AAC；' +
                  '且「由外部 SIP 服务器申请收流端口」的 HTTP API（/gb/v1/publish/）仅 SRS 8.0 提供，而 8.0 官方标注为开发中（Unstable），' +
                  '本环境未采用（本平台现有链路为 UDP PS/RTP 且无音轨）。' +
                  '② 端口务必避开 ZLM（1935/1985/8080/8000/9000），本环境用 11935/11985/18080/18000/18935。' +
                  '③ 用 TS/UDP 收流时，单个 UDP 报文建议装 7 个 188 字节 TS 包（1316 字节）并对齐，否则解析会丢包。',
            probe: '探测接口：/api/v1/versions、/api/v1/summaries、/api/v1/streams（无需鉴权）'
        },
        m7s: {
            label: 'M7S / Monibuca',
            desc: 'Go 语言编写、插件化的开源流媒体服务器（Monibuca），自带 Web 管理面板；' +
                  '支持 RTMP / RTSP / SRT / WebRTC(WHIP/WHEP) / HLS / HTTP-FLV，并提供 GB28181 等业务插件。',
            repo: 'https://github.com/langhuihui/monibuca',
            docs: 'https://monibuca.com',
            api: 'https://monibuca.com/api/http-api/',
            hook: 'https://monibuca.com/guides/installation/',
            deploy: '① Docker（推荐）：docker run -d --name m7s --network host ' +
                    '-e M7S_ADMIN_DEV_MODE=1 -v ./config.yaml:/etc/monibuca/config.yaml langhuihui/monibuca:v6；' +
                    '② 单文件：下载 m7s 可执行文件，同目录放 config.yaml 直接运行；' +
                    '③ 管理面板与 API 共用 HTTP 端口，浏览器可直接打开。',
            cfg: '关键配置项（config.yaml）：global.http.listenaddr=<HTTP/API 端口>；global.publicip=<对外 IP>；' +
                 'rtmp.tcp.listenaddr=<RTMP 收流端口>；rtsp.tcp.listenaddr=<RTSP 收流端口> + rtsp.udpportstart/end；' +
                 'srt.listenaddr=<SRT 收流端口>；webrtc.portrange=udp:<起>-<止>（务必避开其它服务的 UDP 段）；' +
                 'hls.outputdir。环境变量 M7S_ADMIN_DEV_MODE=1 可免登录访问管理类 API（否则 /api/stream/list 返回 403）。',
            play: '播放地址（播放路径统一带插件前缀，默认 app=live）：' +
                  'HTTP-FLV http://{host}:<HTTP端口>/flv/live/<流名>.flv（注意有 /flv/ 前缀）；' +
                  'HLS http://{host}:<HTTP端口>/hls/live/<流名>.m3u8；' +
                  'WebRTC 走 /webrtc/（WHIP 推流 / WHEP 拉流）；RTSP rtsp://{host}:<RTSP端口>/live/<流名>。',
            defaults: { apiBase: 'http://{host}:18180', secret: '', rtpPort: 12935,
                        playBase: 'http://{host}:18180', app: 'live' },
            role: '本平台中的第三台流媒体服务器：' +
                  '收流入口 —— RTMP 12935 / RTSP 18554 / SRT 16000(udp)；' +
                  '出流 —— HTTP-FLV / HLS / WebRTC，统一走 HTTP 18180（该端口同时是管理面板与 API 入口，浏览器可直接打开）。',
            note: '① 端口务必避开 ZLM 与 SRS（尤其 RTMP 不要用 1935，WebRTC 的 UDP 段不要和 ZLM 的 9000 重叠）；' +
                  '② 管理类 API 需要 M7S_ADMIN_DEV_MODE=1（或启用登录），否则 403；' +
                  '③ 用 ffmpeg 从别处转推时，若来源时间戳不完整（如 ZLM 转出的 RTSP），-c copy 会报 Packet is missing PTS，' +
                  '需要重编码或加时间戳生成。',
            probe: '探测接口：/api/summary、/v6/api/system/info、/api/stream/list（无需鉴权）'
        },
        custom: {
            label: '其它 / 自定义',
            desc: '任何提供 HTTP 管理接口的流媒体服务器（例如 MediaMTX、go2rtc 等）。',
            repo: '',
            docs: '',
            api: '',
            hook: '',
            deploy: '按对方官方文档部署（Docker 或二进制）。平台不关心其进程形态，只要求能从本平台访问到它的 API 基址。',
            cfg: '填写 API 基址即可；若该服务器需要鉴权，把密钥填到「API 密钥」，平台探测时会以 ?secret= 携带（如需其他鉴权方式需扩展服务端探测逻辑）。',
            play: '播放地址按对方文档拼装；本平台仅展示由「播放基址 + 应用名 + 流名」拼出的示例，不保证可播。',
            defaults: { apiBase: 'http://{host}:8037', secret: '', rtpPort: 0,
                        playBase: 'http://{host}:8037', app: 'live' },
            role: '按需使用。填写 API 基址后可做连通性探测；若需按类型解析版本/流数，可扩展服务端探测逻辑。',
            note: '自定义类型只做「HTTP 能连通即在线」的判断，不解析版本与流数。',
            probe: '探测方式：GET API 基址，返回任意 HTTP 状态即视为在线。'
        }
    };

    /* 参考清单（含本平台尚未内置探测、但可扩展接入的常见服务器） */
    var REFS = [
        {
            name: 'ZLMediaKit', role: 'GB28181 收流 + 播放（本平台内置探测）',
            repo: 'https://github.com/ZLMediaKit/ZLMediaKit',
            docs: 'https://docs.zlmediakit.com/zh/',
            api: 'https://docs.zlmediakit.com/guide/media_server/restful_api.html'
        },
        {
            name: 'SRS', role: 'GB28181 收流（SRS 作 SIP 服务器或外置 srs-sip） + 播放 / 分发（本平台内置探测）',
            repo: 'https://github.com/ossrs/srs',
            docs: 'https://ossrs.net/lts/zh-cn/docs/v6/doc/',
            api: 'https://ossrs.net/lts/zh-cn/docs/v6/doc/http-api'
        },
        {
            name: 'M7S / Monibuca', role: '插件化流媒体服务器：RTMP/RTSP/SRT 收流 + FLV/HLS/WebRTC 出流（本平台内置探测）',
            repo: 'https://github.com/langhuihui/monibuca',
            docs: 'https://monibuca.com',
            api: 'https://monibuca.com/api/http-api/'
        },
        {
            name: 'MediaMTX', role: '轻量 RTSP/WebRTC/HLS 服务器（可作「其它 / 自定义」接入，文档见仓库）',
            repo: 'https://github.com/bluenviron/mediamtx'
        },
        {
            name: 'go2rtc', role: '多协议网关，聚合 RTSP/WebRTC（可作「其它 / 自定义」接入，文档见仓库）',
            repo: 'https://github.com/AlexxIT/go2rtc'
        }
    ];

    function esc(v) { return (window.GB && GB.esc) ? GB.esc(v) : String(v == null ? '' : v); }

    function link(url, text) {
        if (!url) { return '<span class="text-secondary">—</span>'; }
        return '<a href="' + esc(url) + '" target="_blank" rel="noopener" title="' + esc(url) + '">' +
            esc(text || url) + '</a>';
    }

    function platformOf(type) {
        return PLATFORMS[String(type || '').toLowerCase()] || PLATFORMS.custom;
    }

    function typeName(t) {
        switch (String(t || '').toLowerCase()) {
            case 'builtin': return '内置流媒体';
            case 'zlm': return 'ZLMediaKit';
            case 'srs': return 'SRS';
            case 'm7s': return 'M7S / Monibuca';
            default: return t || '其它';
        }
    }

    /** 类型单元格：给出平台名，并链接到其开源仓库 */
    function typeCell(t) {
        var p = platformOf(t);
        var name = esc(typeName(t));
        return p.repo ? '<a href="' + esc(p.repo) + '" target="_blank" rel="noopener">' + name + '</a>' : name;
    }

    /** 播放地址示例（按类型拼） */
    function playHint(o) {
        var base = String(o && o.playBase || '').replace(/\/+$/, '');
        var api = String(o && o.apiBase || '').replace(/\/+$/, '');
        var app = (o && o.app) || 'live';
        var type = String(o && o.type || '').toLowerCase();
        if (!base) { return ''; }
        if (type === 'zlm' || type === 'builtin') {
            return '示例：' + base + '/' + app + '/{流名}.live.flv　HLS：' + base + '/' + app + '/{流名}/hls.m3u8　WebRTC：' +
                api + '/index/api/webrtc?app=' + app + '&stream={流名}';
        }
        return '示例：' + base + '/' + app + '/{流名}.flv　HLS：' + base + '/' + app + '/{流名}.m3u8';
    }

    /** 平台说明面板：渲染到指定容器（官方地址 / 部署方法 / 配置说明 / 播放地址 / 注意事项 / 默认示例） */
    function renderPlatformInfo(container, type) {
        var p = platformOf(type);
        var host = location.hostname || '127.0.0.1';
        function rx(t) { return esc(String(t == null ? '' : t).replace(/\{host\}/g, host)); }
        function section(title, text) {
            if (!text) { return ''; }
            return '<div style="margin-top:6px;word-break:break-all;overflow-wrap:anywhere;">' +
                '<strong>' + title + '</strong>　' + rx(text) + '</div>';
        }
        var d = p.defaults || {};
        var links = '<div style="margin-top:6px;word-break:break-all;overflow-wrap:anywhere;">' +
            (p.repo ? '官方仓库：' + link(p.repo) : '') +
            (p.docs ? '　·　官方文档：' + link(p.docs) : '') +
            (p.api ? '　·　接口说明：' + link(p.api) : '') +
            (p.hook ? '　·　扩展说明：' + link(p.hook) : '') +
            (!p.repo && !p.docs
                ? '<span class="text-secondary">' + (String(type || '').toLowerCase() === 'builtin'
                    ? '由本平台内置，无外部仓库/文档'
                    : '无（自定义类型：仅做连通性探测）') + '</span>'
                : '') +
            '</div>';
        var def = '<div style="margin-top:6px;word-break:break-all;"><strong>默认示例参数</strong>　' +
            'API 地址 ' + rx(d.apiBase) +
            '　·　密钥 ' + (d.secret ? rx(d.secret) : '无') +
            '　·　收流端口 ' + rx(d.rtpPort) +
            '　·　播放基址 ' + rx(d.playBase) +
            '　·　应用名 ' + rx(d.app) +
            '</div>';
        var html =
            '<div><strong>接入说明 · ' + esc(p.label) + '</strong>　' + esc(p.desc) + '</div>' +
            links +
            section('部署方法', p.deploy) +
            section('配置说明', p.cfg) +
            section('播放地址说明', p.play) +
            section('在本平台中的角色', p.role) +
            (p.note
                ? '<div style="margin-top:6px;color:#b45309;word-break:break-all;overflow-wrap:anywhere;">' +
                  '<strong>注意事项</strong>　' + rx(p.note) + '</div>'
                : '') +
            section('状态探测', p.probe) +
            def;
        $(container).html(html);
    }

    /** 参考清单表格（去重后拼接仓库/文档/接口链接） */
    function renderRefs(tbody) {
        var html = '';
        REFS.forEach(function (r) {
            var parts = [];
            if (r.repo) { parts.push(link(r.repo, '开源仓库')); }
            if (r.docs && r.docs !== r.repo) { parts.push(link(r.docs, '文档')); }
            if (r.api && r.api !== r.docs && r.api !== r.repo) { parts.push(link(r.api, '接口说明')); }
            html += '<tr>' +
                '<td class="nowrap">' + esc(r.name) + '</td>' +
                '<td>' + esc(r.role) + '</td>' +
                '<td style="word-break:break-all;">' + parts.join('　') + '</td>' +
                '</tr>';
        });
        $(tbody).html(html);
    }

    window.GBMedia = {
        PLATFORMS: PLATFORMS,
        REFS: REFS,
        link: link,
        platformOf: platformOf,
        typeName: typeName,
        typeCell: typeCell,
        playHint: playHint,
        renderPlatformInfo: renderPlatformInfo,
        renderRefs: renderRefs
    };
})(window);
