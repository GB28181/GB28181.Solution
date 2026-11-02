/* 接口限流（HTTP 429）统一提示条
 *
 * 背景：已登录用户 1 分钟内 /api 请求超过上限时，后端会对该用户随后的所有 /api 请求
 * 返回 429 与 {"respCode":"429","respMsg":"请求过于频繁，请 X 分钟后再试"}。
 * 各页面自己的 ajax error 分支只会显示"加载失败"，用户看不出是被限流，容易误以为是系统/数据库故障。
 * 这里统一监听全站 ajax 失败，遇到 429 就在顶部弹一条常驻提示（含后端给出的等待时长）。
 *
 * 依赖：jQuery（PageTemplate 与 MagerMain/Index 均已加载）。
 */
(function () {
    var BAR_ID = 'apiLimitTipBar';
    var hideTimer = null;

    function ensureBar() {
        var $bar = $('#' + BAR_ID);
        if ($bar.length) { return $bar; }
        $bar = $('<div></div>').attr('id', BAR_ID).css({
            position: 'fixed',
            top: '0',
            left: '0',
            right: '0',
            zIndex: 2147483000,
            padding: '9px 16px',
            textAlign: 'center',
            fontSize: '14px',
            lineHeight: '1.5',
            background: '#fef3c7',
            color: '#92400e',
            borderBottom: '1px solid #fcd34d',
            boxShadow: '0 1px 4px rgba(0, 0, 0, .15)',
            display: 'none'
        });
        $('body').append($bar);
        return $bar;
    }

    function showTip(msg) {
        var $bar = ensureBar();
        $bar.empty();
        $('<span></span>')
            .text('⏳ ' + (msg || '请求过于频繁，请稍后再试') + '（接口已被限流，页面数据暂时无法刷新）')
            .appendTo($bar);
        $('<a href="javascript:;"></a>')
            .text('知道了')
            .css({ marginLeft: '12px', color: 'inherit', textDecoration: 'underline' })
            .on('click', function () { $bar.hide(); })
            .appendTo($bar);
        $bar.show();

        if (hideTimer) { clearTimeout(hideTimer); }
        // 兜底自动隐藏（实际时长以后端提示文字为准）
        hideTimer = setTimeout(function () { $bar.hide(); }, 5 * 60 * 1000);
    }

    // 供页面在非 ajax 场景下手动调用
    window.showApiLimitTip = showTip;

    /**
     * 从失败的 ajax 响应里取后端给出的原因（respMsg / message），取不到时用 fallback。
     * 用法：error: function (jqXHR) { showToast(apiErrText(jqXHR, '加载失败')); }
     */
    window.apiErrText = function (jqXHR, fallback) {
        try {
            var body = JSON.parse(jqXHR.responseText);
            if (body && (body.respMsg || body.message)) {
                return body.respMsg || body.message;
            }
        } catch (e) { }
        return fallback;
    };

    $(document).ajaxError(function (event, jqXHR) {
        if (!jqXHR || jqXHR.status !== 429) { return; }
        var msg = '';
        try {
            var body = JSON.parse(jqXHR.responseText);
            msg = body.respMsg || body.message || '';
        } catch (e) { }
        showTip(msg);
    });
})();
