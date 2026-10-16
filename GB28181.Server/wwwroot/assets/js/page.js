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
