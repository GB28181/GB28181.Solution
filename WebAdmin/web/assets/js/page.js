/**
 * page.js — 内容页公用小工具（轻提示 / 日志 / HTML 转义 / 跨页跳转）
 * 依赖 jQuery、config/appsettings.js、assets/js/api.js
 */
(function (global) {
    'use strict';

    var GB = global.GB = global.GB || {};

    var toastTimer = null;

    /** 轻提示 */
    GB.toast = function (msg) {
        var $t = jQuery('#gbToast');
        if (!$t.length) {
            $t = jQuery('<div class="toast" id="gbToast"></div>').appendTo(document.body);
        }
        $t.text(msg).addClass('show');
        if (toastTimer) { clearTimeout(toastTimer); }
        toastTimer = setTimeout(function () { $t.removeClass('show'); }, 2200);
    };

    /** HTML 转义，避免拼接表格时注入 */
    GB.esc = function (s) {
        if (s === null || s === undefined) { return ''; }
        return String(s)
            .replace(/&/g, '&amp;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;');
    };

    /** 取地址栏参数 */
    GB.qs = function (name) {
        var m = new RegExp('[?&]' + name + '=([^&#]*)').exec(global.location.search || '');
        return m ? decodeURIComponent(m[1]) : '';
    };

    /** 当前访问控制台的主机名 / IP / 域名 */
    GB.host = function () {
        return global.location.hostname || '127.0.0.1';
    };

    /**
     * 让播放地址跟随当前访问地址：只替换主机名，保留协议、端口、路径与查询串。
     * 例：用 http://192.168.1.50:60501 打开控制台时，
     *     http://192.168.197.31:8037/rtp/x.live.flv → http://192.168.1.50:8037/rtp/x.live.flv
     * 非 http(s) 地址（如 rtsp://）原样返回。
     */
    GB.followHost = function (url) {
        if (!url) { return ''; }
        return String(url).replace(/^(https?:\/\/)([^\/?#]+)/i, function (m, scheme, hostPort) {
            var port = '';
            var pm = /:(\d+)$/.exec(hostPort);
            if (pm) { port = ':' + pm[1]; }
            return scheme + GB.host() + port;
        });
    };

    /** 是否通过公网 IP / 域名访问（内网地址仍走内网端口） */
    GB.isExternalHost = function () {
        var h = GB.host().toLowerCase();
        if (!h || h === 'localhost') { return false; }
        if (/^\d+\.\d+\.\d+\.\d+$/.test(h)) {
            return !(/^10\./.test(h) || /^192\.168\./.test(h)
                || /^172\.(1[6-9]|2\d|3[01])\./.test(h) || /^127\./.test(h));
        }
        return true;
    };

    /** 外网访问时把内网端口换成穿透映射端口 */
    GB.mapPort = function (internalPort, externalPort) {
        return (GB.isExternalHost() && externalPort) ? externalPort : internalPort;
    };

    /**
     * 按流媒体服务器 Id 取外网端口映射。
     * 内置流媒体与 ZLM 已使用不同端口，必须按当前服务器的 Id 取对应映射；
     * 未配置时回退到全局 wanPorts。
     */
    GB.wanPortsFor = function (serverId) {
        var appCfg = global.APP_CONFIG || {};
        var byId = appCfg.wanPortsByServer || {};
        if (serverId && byId[serverId]) { return byId[serverId]; }
        return appCfg.wanPorts || {};
    };

    /** 播放地址：主机名跟随当前访问地址，外网访问时端口换成映射端口 */
    GB.followHostPort = function (url, externalPort) {
        var out = GB.followHost(url);
        if (GB.isExternalHost() && externalPort) {
            out = out.replace(/^(https?:\/\/[^\/:?#]+):\d+/i, '$1:' + externalPort);
        }
        return out;
    };

    /** 操作日志：box 为选择器或元素 */
    GB.log = function (box, msg, cls) {
        var $box = jQuery(box);
        if (!$box.length) { return; }
        var t = new Date();
        var p = function (n) { return (n < 10 ? '0' : '') + n; };
        var ts = p(t.getHours()) + ':' + p(t.getMinutes()) + ':' + p(t.getSeconds());
        $box.prepend(
            '<div><span class="t">[' + ts + ']</span> <span class="' + (cls || '') + '">' +
            GB.esc(msg) + '</span></div>'
        );
        $box.scrollTop(0);
    };

    /** 在父壳中切换页面（iframe 内调用） */
    GB.nav = function (url) {
        try {
            if (global.parent && global.parent !== global && global.parent.location) {
                global.parent.location.hash = '#' + url;
                return;
            }
        } catch (e) { /* 跨域时忽略 */ }
        global.location.href = url;
    };

    /** 统一错误日志 + 提示 */
    GB.fail = function (xhr, tag) {
        var msg = GB.Api.errText(xhr, '调用失败');
        if (tag) { msg = tag + '：' + msg; }
        GB.toast(msg);
        return msg;
    };

})(window);
