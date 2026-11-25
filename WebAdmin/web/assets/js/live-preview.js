/* ============================================================
 * 实时画面预览组件（WebRTC 优先，失败回退 FLV）
 * 用法：
 *   var pv = GB.LivePreview({
 *       video: '#pvVideo', empty: '#pvEmpty', pill: '#pvPill', meta: '#pvMeta',
 *       startBtn: '#btnPvStart', stopBtn: '#btnPvStop',
 *       channel: function () { return channelId; },
 *       autoStart: true
 *   });
 *   pv.start(); pv.stop(); pv.currentStream();
 *   pv.snapshot(function (dataUrl) { ... });   // 优先取播放器当前帧，失败回退流媒体截图
 * 依赖：jQuery、flv.min.js、api.js、page.js、config/appsettings.js
 * ============================================================ */
(function (global) {
    'use strict';

    var ACTIVE_MS = null;
    var activeMsReady = null;

    // 停流看门狗：定时检查画面是否还在更新，卡住时自动重建播放器（ZLM/SRS 播放器同款做法）
    var WATCHDOG_INTERVAL_MS = 2000;
    var STALL_MS = 4000;
    var MAX_RECOVER = 3;

    function ensureActiveMs() {
        if (!activeMsReady) {
            activeMsReady = GB.Api.getActiveMediaServer()
                .done(function (ms) { ACTIVE_MS = ms || null; })
                .fail(function () { ACTIVE_MS = null; });
        }
        return activeMsReady;
    }

    /** 收流地址：优先用当前流媒体服务器清单配置，同机部署时跟随访问地址 */
    function mediaEndpoint() {
        var ms = ACTIVE_MS || {};
        var cfg = global.cfg || {};
        var type = String(GB.Api.field(ms, ['type'], '')).toLowerCase();
        var ip = GB.Api.field(ms, ['mediaIp'], '') || (cfg.media && cfg.media.ipaddr) || '';
        var port = parseInt(GB.Api.field(ms, ['rtpPort'], 0), 10)
            || parseInt((cfg.media && cfg.media.port) || 0, 10) || 0;
        if (type === 'zlm' || type === 'builtin') {
            if (!(cfg.media && cfg.media.followConsoleHost === false)) { ip = GB.host(); }
        }
        return { ip: ip, port: port, type: type };
    }

    /** WebRTC 信令地址：按当前流媒体服务器类型拼（与通道详情页保持一致） */
    function msParts() {
        var ms = ACTIVE_MS || {};
        var cfg = global.cfg || {};
        var type = String(GB.Api.field(ms, ['type'], 'zlm')).toLowerCase();
        var app = GB.Api.field(ms, ['app'], '') || (type === 'zlm' ? 'rtp' : 'live');
        var follow = !(cfg.zlm && cfg.zlm.followConsoleHost === false);
        var rawApi = String(GB.Api.field(ms, ['apiBase'], (cfg.zlm && cfg.zlm.base) || '')).replace(/\/+$/, '');
        var apiBase = follow ? GB.followHostPort(rawApi, GB.wanPortsFor(GB.Api.field(ms, ['id'], '')).zlm) : rawApi;
        return { type: type, app: app, apiBase: apiBase };
    }

    /** 各流媒体服务器的 WebRTC 播放接口 */
    function rtcTarget(p, name) {
        var base = p.apiBase;
        if (!base) { return null; }
        var app = encodeURIComponent(p.app || 'rtp');
        var nameQ = encodeURIComponent(name);
        if (p.type === 'srs') {
            return { url: base + '/rtc/open/v1/whep/?app=' + app + '&stream=' + nameQ, retry: false };
        }
        if (p.type === 'm7s') {
            return { url: base + '/webrtc/play?app=' + app + '&stream=' + nameQ, retry: false };
        }
        if (p.type === 'zlm' || p.type === 'builtin') {
            return {
                url: base + '/index/api/webrtc?app=' + app + '&stream=' + nameQ + '&type=play',
                retry: true
            };
        }
        return null;
    }

    /** 解析服务端应答：ZLM 返回 {code,sdp}，m7s 返回 {code,sdp} 或纯 SDP 文本 */
    function readRtcAnswer(res) {
        return res.text().then(function (text) {
            if (!text) { return {}; }
            var s = text.replace(/^\s+/, '');
            if (s.charAt(0) === '{') {
                try { return JSON.parse(s); } catch (e) { }
            }
            if (!res.ok) { return { code: -500, msg: s.slice(0, 200) }; }
            return { sdp: s };
        });
    }

    function LivePreview(opts) {
        opts = opts || {};
        var $video = $(opts.video);
        var $empty = opts.empty ? $(opts.empty) : $();
        var $pill = opts.pill ? $(opts.pill) : $();
        var $meta = opts.meta ? $(opts.meta) : $();
        var $startBtn = opts.startBtn ? $(opts.startBtn) : $();
        var $stopBtn = opts.stopBtn ? $(opts.stopBtn) : $();

        var token = 0;
        var session = null;
        var keepTimer = null;
        var flvPlayer = null;
        var rtcPc = null;
        var stream = '';
        var startedAt = 0;
        var streamsBefore = {};

        // 看门狗状态：lastTime 记录上一次观测到的 currentTime，用于判断画面是否停更
        var watchdogTimer = null;
        var lastProgressAt = 0;
        var lastTime = 0;
        var recoverCount = 0;
        var recovering = false;

        function pill(text, on) {
            if (!$pill.length) { return; }
            $pill.removeClass('on off').addClass(on ? 'on' : 'off').text(text);
        }
        function meta(html) {
            if ($meta.length) { $meta.html(html); }
        }
        function showVideo(show) {
            $video.toggle(!!show);
            if ($empty.length) { $empty.toggle(!show); }
        }

        function stopRtc() {
            if (rtcPc) {
                try { rtcPc.close(); } catch (e) { }
                rtcPc = null;
            }
            var v = $video[0];
            if (v) {
                try { v.srcObject = null; } catch (e) { }
            }
        }

        function stop(cb) {
            token++;
            stopWatchdog();
            recovering = false;
            if (keepTimer) { clearInterval(keepTimer); keepTimer = null; }
            stopRtc();
            if (flvPlayer) {
                try { flvPlayer.destroy(); } catch (e) { }
                flvPlayer = null;
            }
            var v = $video[0];
            if (v) {
                try { v.pause(); v.removeAttribute('src'); v.load(); } catch (e) { }
            }
            showVideo(false);
            stream = '';
            $stopBtn.prop('disabled', true);
            var s = session;
            session = null;
            if (s) {
                GB.Api.stop({ gbid: s.gbid, sessionid: s.sessionid, sequence: s.sequence, businessType: 0 })
                    .always(function () { if (cb) { cb(); } });
            } else if (cb) { cb(); }
        }

        function start() {
            var gbid = opts.channel ? opts.channel() : '';
            if (!gbid) { GB.toast('缺少通道编码，请从通道详情页进入'); return; }
            $startBtn.prop('disabled', true);
            pill('准备中', false);
            meta('正在请求设备推流…');
            ensureActiveMs().always(function () {
                var ep = mediaEndpoint();
                if (!ep.ip || !ep.port) {
                    pill('未配置', false);
                    $startBtn.prop('disabled', false);
                    meta('流媒体服务器未配置收流地址');
                    return;
                }
                stop(function () {
                    var my = ++token;
                    recoverCount = 0;
                    startWatchdog();
                    startedAt = Math.floor(Date.now() / 1000);
                    // 记下点播前的流名：固定 SSRC 重复点播时流名不变，只靠创建时间会认错
                    GB.Api.listStreams().done(function (reply) {
                        var list = GB.Api.field(reply, ['streams'], []) || [];
                        streamsBefore = {};
                        list.forEach(function (s) {
                            var n = GB.Api.field(s, ['stream'], '');
                            if (n) { streamsBefore[n] = true; }
                        });
                    }).always(function () {
                        if (my === token) { invite(gbid, ep, my); }
                    });
                });
            });
        }

        function invite(gbid, ep, my) {
            GB.Api.startLive(gbid, ep.ip, ep.port).done(function (reply) {
                if (my !== token) { return; }
                var st = GB.Api.statusOf(reply);
                var hdr = GB.Api.field(reply, ['hdr', 'Hdr'], {}) || {};
                var sid = GB.Api.field(hdr, ['sessionid', 'Sessionid'], '');
                var seq = GB.Api.field(hdr, ['sequence', 'Sequence'], '');
                if (st.code !== 200) {
                    pill('点播失败', false);
                    $startBtn.prop('disabled', false);
                    meta('点播失败：' + (st.msg || ('code=' + st.code)));
                    return;
                }
                session = { gbid: gbid, sessionid: sid, sequence: seq };
                pill('已点播', true);
                keepTimer = setInterval(function () {
                    if (!session) { return; }
                    GB.Api.keepAlive({
                        gbid: session.gbid, sessionid: session.sessionid, sequence: session.sequence
                    });
                }, 30000);

                // 优先用设备 200 OK 回传的 SSRC 直接算流名，没有时再查媒体服务器
                var ssrc = Number(GB.Api.field(reply, ['ssrc'], 0));
                if (ssrc > 0) {
                    var hex = (ssrc >>> 0).toString(16).toUpperCase();
                    while (hex.length < 8) { hex = '0' + hex; }
                    waitStream(hex, 1, my);
                } else {
                    findStream(1, my);
                }
            }).fail(function (xhr) {
                if (my !== token) { return; }
                pill('点播失败', false);
                $startBtn.prop('disabled', false);
                meta(GB.Api.errText(xhr, '点播请求失败'));
            });
        }

        /** 已知流名：等媒体服务器收到推流后播放 */
        function waitStream(name, attempt, my) {
            GB.Api.listStreams().done(function (reply) {
                if (my !== token) { return; }
                var streams = GB.Api.field(reply, ['streams'], []) || [];
                for (var i = 0; i < streams.length; i++) {
                    if (GB.Api.field(streams[i], ['stream'], '') === name) { play(name, my); return; }
                }
                if (attempt < 20) {
                    meta('等待媒体服务器收流…');
                    setTimeout(function () { waitStream(name, attempt + 1, my); }, 1500);
                } else {
                    pill('等待媒体流', false);
                    $startBtn.prop('disabled', false);
                    meta('媒体服务器未收到流 ' + name + '，可点「播放」重试');
                }
            }).fail(function () {
                if (attempt < 20 && my === token) {
                    setTimeout(function () { waitStream(name, attempt + 1, my); }, 1500);
                }
            });
        }

        /** 未知流名：按「点播前不存在的流 / 创建时间接近」反查流名 */
        function findStream(attempt, my) {
            GB.Api.listStreams().done(function (reply) {
                if (my !== token) { return; }
                var streams = GB.Api.field(reply, ['streams'], []) || [];
                var hit = '';
                for (var i = 0; i < streams.length; i++) {
                    var n = GB.Api.field(streams[i], ['stream'], '');
                    if (n && !streamsBefore[n]) { hit = n; break; }
                }
                if (!hit) {
                    for (var k = 0; k < streams.length; k++) {
                        var ts = Number(GB.Api.field(streams[k], ['createStamp'], 0));
                        if (ts >= startedAt - 5) {
                            hit = GB.Api.field(streams[k], ['stream'], '');
                            if (hit) { break; }
                        }
                    }
                }
                if (hit) { play(hit, my); return; }
                if (attempt < 20) {
                    meta('等待设备推流…');
                    setTimeout(function () { findStream(attempt + 1, my); }, 1500);
                } else {
                    pill('等待媒体流', false);
                    $startBtn.prop('disabled', false);
                    meta('设备未在预期时间内推流，可点「播放」重试');
                }
            }).fail(function () {
                if (attempt < 20 && my === token) {
                    setTimeout(function () { findStream(attempt + 1, my); }, 1500);
                }
            });
        }

        /** 播放：WebRTC 优先（延迟最低），不支持或失败时回退 FLV */
        function play(name, my) {
            stream = name;
            if (global.RTCPeerConnection) {
                playRtc(name, my, 1);
            } else {
                playFlv(name, my);
            }
        }

        function playRtc(name, my, attempt) {
            var target = rtcTarget(msParts(), name);
            if (!target) { playFlv(name, my); return; }
            stopRtc();
            var pc;
            try {
                pc = new global.RTCPeerConnection({ iceServers: [] });
            } catch (e) { playFlv(name, my); return; }
            rtcPc = pc;
            try {
                pc.addTransceiver('video', { direction: 'recvonly' });
                pc.addTransceiver('audio', { direction: 'recvonly' });
            } catch (e) { }
            var shown = false;
            var fellBack = false;
            // 信令成功但 ICE 迟迟不通（端口未映射等）时也要回退，否则页面会一直转圈
            var fallbackTimer = setTimeout(function () { rtcFallback('连接超时'); }, 8000);

            function rtcFallback(reason) {
                if (fellBack || my !== token) { return; }
                fellBack = true;
                clearTimeout(fallbackTimer);
                if (rtcPc === pc) {
                    try { pc.close(); } catch (e) { }
                    rtcPc = null;
                }
                meta('WebRTC 不可用（' + (reason || '连接失败') + '），回退 FLV…');
                playFlv(name, my);
            }

            pc.oniceconnectionstatechange = function () {
                if (pc.iceConnectionState === 'failed') { rtcFallback('ICE 连接失败'); }
            };
            pc.ontrack = function (ev) {
                if (my !== token || rtcPc !== pc) { return; }
                clearTimeout(fallbackTimer);
                var v = $video[0];
                if (!v) { return; }
                if (ev.streams && ev.streams.length) { v.srcObject = ev.streams[0]; }
                else if (ev.track) {
                    // 部分服务端每个 track 单独成流，这里合并到一个流里播放
                    if (!v.srcObject || !v.srcObject.getTracks) {
                        try { v.srcObject = new MediaStream([ev.track]); } catch (e) { }
                    } else {
                        try { v.srcObject.addTrack(ev.track); } catch (e) { }
                    }
                }
                if (shown) { return; }
                shown = true;
                showVideo(true);
                var pr = v.play();
                if (pr && pr.catch) { pr.catch(function () { }); }
                $startBtn.prop('disabled', false);
                $stopBtn.prop('disabled', false);
                pill('播放中', true);
                meta('WebRTC · 流 ' + name);
            };
            meta('正在建立 WebRTC 连接…');
            pc.createOffer().then(function (offer) {
                return pc.setLocalDescription(offer);
            }).then(function () {
                return fetch(target.url, {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/sdp' },
                    body: pc.localDescription.sdp
                });
            }).then(readRtcAnswer).then(function (j) {
                var sdp = (j && (j.sdp || j.answer)) ? String(j.sdp || j.answer) : '';
                if (!sdp) {
                    var msg = (j && (j.msg || j.message || j.error))
                        ? String(j.msg || j.message || j.error) : '媒体服务器未返回可用 SDP';
                    // 流刚注册时接口可能短暂返回 not found，重试几次
                    if (target.retry && attempt < 6 &&
                        /not ?found|不存在|not ?ready|-400|404/i.test(msg + ' ' + ((j && j.code) || ''))) {
                        clearTimeout(fallbackTimer);
                        try { pc.close(); } catch (e) { }
                        if (rtcPc === pc) { rtcPc = null; }
                        setTimeout(function () {
                            if (my !== token) { return; }
                            playRtc(name, my, attempt + 1);
                        }, 1500);
                        return;
                    }
                    throw new Error(msg);
                }
                return pc.setRemoteDescription({ type: 'answer', sdp: sdp });
            }).catch(function (err) {
                if (my !== token || rtcPc !== pc) { return; }
                rtcFallback((err && err.message) || '连接失败');
            });
        }

        /** FLV（HTTP-FLV + flv.js）：WebRTC 不可用时的回退方案 */
        function playFlv(name, my) {
            stopRtc();
            GB.Api.getPlayUrl(name).done(function (res) {
                if (my !== token) { return; }
                if (!res || res.success !== true) {
                    pill('播放失败', false);
                    $startBtn.prop('disabled', false);
                    meta('获取播放地址失败：' + ((res && res.message) || '未知原因'));
                    return;
                }
                var url = res.flvUrl || res.flv_url || '';
                if (!url) {
                    pill('播放失败', false);
                    $startBtn.prop('disabled', false);
                    meta('当前流媒体服务器未提供 FLV 播放地址');
                    return;
                }
                var cfg = global.cfg || {};
                if (!(cfg.zlm && cfg.zlm.followConsoleHost === false)) {
                    url = GB.followHostPort(url, GB.wanPortsFor(GB.Api.field(ACTIVE_MS, ['id'], '')).zlm);
                }
                if (!global.flvjs) {
                    pill('播放失败', false);
                    $startBtn.prop('disabled', false);
                    meta('flv.js 未加载，无法播放');
                    return;
                }
                var v = $video[0];
                var player = global.flvjs.createPlayer(
                    // 不写 hasAudio：无音轨通道强制 hasAudio:true 会导致 MSE 不初始化
                    { type: 'flv', isLive: true, url: url },
                    {
                        enableStashBuffer: false,
                        stashInitialSize: 128,
                        autoCleanupSourceBuffer: true,
                        // 追延迟：直播缓冲落后过多时自动快进，避免累计延迟越滚越大（flv.js 支持时生效）
                        liveBufferLatencyChasing: true,
                        liveBufferLatencyMaxLatency: 1.5,
                        liveBufferLatencyMinRemain: 0.3
                    }
                );
                flvPlayer = player;
                player.on(global.flvjs.Events.ERROR, function (type, detail) {
                    if (flvPlayer !== player) { return; }
                    flvPlayer = null;
                    try { player.destroy(); } catch (e) { }
                    showVideo(false);
                    pill('播放失败', false);
                    $startBtn.prop('disabled', false);
                    meta('FLV 拉流失败：' + (detail || type || '未知原因'));
                });
                player.attachMediaElement(v);
                player.load();
                showVideo(true);
                var pr = player.play();
                if (pr && pr.catch) { pr.catch(function () { }); }
                $startBtn.prop('disabled', false);
                $stopBtn.prop('disabled', false);
                pill('播放中', true);
                meta('流 ' + name + ' · ' + url);
            }).fail(function (xhr) {
                if (my !== token) { return; }
                pill('播放失败', false);
                $startBtn.prop('disabled', false);
                meta(GB.Api.errText(xhr, '获取播放地址失败'));
            });
        }

        function startWatchdog() {
            stopWatchdog();
            lastProgressAt = Date.now();
            lastTime = -1;
            watchdogTimer = setInterval(tickWatchdog, WATCHDOG_INTERVAL_MS);
        }

        function stopWatchdog() {
            if (watchdogTimer) { clearInterval(watchdogTimer); watchdogTimer = null; }
        }

        /** 定时检查 currentTime 是否还在前进；停更超过阈值即触发自动恢复 */
        function tickWatchdog() {
            // 后台标签页会被浏览器降频，currentTime 不前进属正常，跳过检测
            if (global.document && global.document.hidden) { lastProgressAt = Date.now(); return; }
            var v = $video[0];
            if (!v || !stream || recovering) { return; }
            var t = v.currentTime || 0;
            if (t !== lastTime) {
                lastTime = t;
                lastProgressAt = Date.now();
                return;
            }
            if (Date.now() - lastProgressAt <= STALL_MS) { return; }
            recover();
        }

        /** 画面停更：销毁当前播放器并按同一流名重新起播，最多自动恢复 MAX_RECOVER 次 */
        function recover() {
            if (recovering) { return; }
            if (recoverCount >= MAX_RECOVER) {
                stopWatchdog();
                pill('播放中断', false);
                $startBtn.prop('disabled', false);
                meta('画面长时间无更新，已停止自动恢复，可点「播放」重试');
                return;
            }
            recoverCount++;
            recovering = true;
            var name = stream;
            var my = token;
            pill('重连中', false);
            meta('画面无更新，正在自动恢复（' + recoverCount + '/' + MAX_RECOVER + '）…');
            if (flvPlayer) { try { flvPlayer.destroy(); } catch (e) { } flvPlayer = null; }
            stopRtc();
            showVideo(false);
            lastProgressAt = Date.now();
            lastTime = -1;
            setTimeout(function () {
                recovering = false;
                if (my !== token) { return; }
                play(name, my);
            }, 1000);
        }

        if ($startBtn.length) { $startBtn.on('click', start); }
        if ($stopBtn.length) {
            $stopBtn.on('click', function () {
                stop(function () {
                    pill('未播放', false);
                    $startBtn.prop('disabled', false);
                    meta('');
                });
            });
        }
        $(global).on('pagehide', function () { stop(); });

        if (opts.autoStart) {
            setTimeout(function () {
                if (opts.channel && opts.channel()) { start(); }
            }, 500);
        }

        return {
            start: start,
            stop: stop,
            currentStream: function () { return stream; },
            /** 截取当前画面：优先播放器帧，失败回退流媒体服务器截图 */
            snapshot: function (cb) {
                var v = $video[0];
                if (v && v.videoWidth && v.readyState >= 2) {
                    var cv = document.createElement('canvas');
                    cv.width = v.videoWidth;
                    cv.height = v.videoHeight;
                    cv.getContext('2d').drawImage(v, 0, 0, cv.width, cv.height);
                    try { cb(cv.toDataURL('image/jpeg', 0.92)); return; } catch (e) { }
                }
                if (!stream) { cb(''); return; }
                GB.Api.getSnap(stream, 5000).done(function (res) {
                    var b64 = (res && res.success === true) ? (res.image || '') : '';
                    if (!b64) { cb(''); return; }
                    var fmt = String(res.image_format || 'jpg').toLowerCase();
                    cb('data:image/' + (fmt === 'png' ? 'png' : 'jpeg') + ';base64,' + b64);
                }).fail(function () { cb(''); });
            }
        };
    }

    GB.LivePreview = LivePreview;
})(window);
