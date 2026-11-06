/* 场景识别页公共脚本：车牌 / 人脸 / 文字 / 水表读数。
 * 页面只需在引入本脚本前设置 window.VISION_SCENE（plate|face|ocr|meter）。
 * 参数：?deviceid=<设备编码>&channel=<通道编码>，缺少 channel 时按 deviceid 当通道识别。 */
$(function () {
    var SCENE_META = {
        plate: { name: '车牌识别', tip: '本地 OCR 优先 · 识别不到再回退大模型' },
        face: { name: '人脸识别', tip: 'OpenCV 本地检测人脸框 · 需要属性时选大模型' },
        ocr: { name: '文字识别', tip: '本地 OCR 优先 · 识别不到再回退大模型' },
        meter: { name: '水表读数识别', tip: '本地 OCR 优先 · 低置信结果需人工复核' }
    };
    var sceneKey = window.VISION_SCENE || '';
    var meta = SCENE_META[sceneKey];
    if (!meta) { return; }

    var deviceId = GB.qs('deviceid') || '';
    var channelId = GB.qs('channel') || deviceId;   // 通道编码：截图/识别都按通道进行
    var llmConfigs = [];
    var sceneTimer = null;

    document.title = meta.name + ' - 视频内容识别';

    $('#deviceId').val(deviceId || '—');
    $('#channelId').val(channelId || '—');
    $('#btnBack').on('click', function () {
        GB.nav('/pages/videovision.html' + pageArgs());
    });

    /** 返回入口页时带上设备与通道，入口页可重新选中同一通道 */
    function pageArgs() {
        var arr = ['deviceid=' + encodeURIComponent(deviceId)];
        if (channelId && channelId !== deviceId) { arr.push('channel=' + encodeURIComponent(channelId)); }
        return '?' + arr.join('&');
    }

    /* ---------------- 工作台骨架 ---------------- */
    $('#sceneRoot').html(
        '<div class="card">' +
            '<div class="card-head">' +
                '<div class="card-title">' + meta.name + ' <span class="sub">' + meta.tip + '</span></div>' +
                '<span class="pill off" id="scenePill">未识别</span>' +
            '</div>' +
            '<div class="card-body">' +
                '<div class="scene-work">' +
                    '<div class="scene-view" id="sceneView">' +
                        '<img id="sceneImg" alt="识别画面" style="display:none;" />' +
                        '<div class="scene-overlay" id="sceneOverlay"></div>' +
                        '<div class="scene-view-empty" id="sceneImgEmpty">点「开始识别」抓取当前画面</div>' +
                    '</div>' +
                    '<div>' +
                        '<div class="form-item">' +
                            '<label>识别引擎</label>' +
                            '<select id="sceneEngine" class="w-260">' +
                                '<option value="auto">本地优先（OpenCV/OCR，未命中回退大模型）</option>' +
                                '<option value="opencv">仅本地（不调用大模型，零费用）</option>' +
                                '<option value="llm">仅大模型</option>' +
                            '</select>' +
                        '</div>' +
                        '<div class="form-item" style="margin-top:8px;">' +
                            '<label>识别模型</label>' +
                            '<select id="sceneModelSel" class="w-260"><option value="">加载中…</option></select>' +
                        '</div>' +
                        '<div class="form-item" style="margin-top:8px;">' +
                            '<label>送模宽度</label>' +
                            '<select id="sceneWidth" class="w-120">' +
                                '<option value="0">场景默认</option>' +
                                '<option value="1280">1280</option>' +
                                '<option value="1600">1600</option>' +
                                '<option value="1920">1920</option>' +
                            '</select>' +
                        '</div>' +
                        '<div class="form-item" style="margin-top:8px;">' +
                            '<label>定时识别</label>' +
                            '<select id="sceneInterval" class="w-120">' +
                                '<option value="0">关闭</option><option value="5">5秒</option>' +
                                '<option value="10">10秒</option><option value="30">30秒</option>' +
                            '</select>' +
                        '</div>' +
                        '<div class="controls" style="margin-top:10px; margin-bottom:0;">' +
                            '<button class="btn btn-primary" id="btnSceneRun">开始识别</button>' +
                            '<button class="btn btn-plain" id="btnSceneRaw">原始输出</button>' +
                        '</div>' +
                        '<div class="scene-meta" id="sceneMeta"></div>' +
                    '</div>' +
                '</div>' +
                '<div class="scene-result" id="sceneResult"><div class="empty">尚无识别结果</div></div>' +
                '<pre class="scene-raw" id="sceneRaw" style="display:none;"></pre>' +
            '</div>' +
        '</div>');

    /* ---------------- 响应解析 ---------------- */
    function data(rep) { return rep && rep.respCode === '200' ? rep.data : null; }
    function fail(rep, tag) {
        var msg = (rep && rep.respMsg) || '请求失败';
        GB.toast(tag ? tag + '：' + msg : msg);
    }

    /* ---------------- 模型列表 ---------------- */
    /* 每次进页面都重新拉取，保证用的是「模型管理」里最新已启用的模型 */
    GB.Api.visionLlmConfigs().done(function (rep) {
        llmConfigs = data(rep) || [];
        renderModelSel();
    }).fail(function () {
        $('#sceneModelSel').html('<option value="">模型配置加载失败</option>');
    });

    function renderModelSel() {
        var enabled = llmConfigs.filter(function (c) { return c.enabled !== false; });
        var $sel = $('#sceneModelSel');
        if (!enabled.length) {
            $sel.html('<option value="">请先在「系统管理 → 模型管理」添加并启用模型（人脸可仅本地检测）</option>');
            return;
        }
        var html = '<option value="">不调用大模型（仅本地检测）</option>';
        enabled.forEach(function (c) {
            html += '<option value="' + GB.esc(c.id) + '">' + GB.esc(c.name || c.model) +
                '（' + GB.esc(c.model) + '）</option>';
        });
        $sel.html(html);
        // 除人脸外的场景必须调用大模型，默认选第一个启用的配置
        if (sceneKey !== 'face') { $sel.val(enabled[0].id); }
    }

    /* ---------------- 识别 ---------------- */
    /* 该场景此前识别过则直接显示上次画面 */
    if (channelId) {
        var img = new Image();
        img.onload = function () {
            $('#sceneImg').attr('src', img.src).show();
            $('#sceneImgEmpty').hide();
        };
        img.src = GB.Api.visionSceneSnapshotUrl(channelId, sceneKey, 'preview');
    }

    $('#btnSceneRun').on('click', sceneRunOnce);
    $('#btnSceneRaw').on('click', function () { $('#sceneRaw').toggle(); });

    function sceneRunOnce() {
        if (!channelId) { GB.toast('缺少通道编码，请从通道详情页进入'); return; }
        var engine = $('#sceneEngine').val() || 'auto';
        var configId = $('#sceneModelSel').val();
        if (engine === 'llm' && !configId) {
            GB.toast('「仅大模型」需要选择模型，请先在「系统管理 → 模型管理」中添加并启用模型');
            return;
        }
        var $btn = $('#btnSceneRun').prop('disabled', true).text('识别中…');
        GB.Api.visionSceneRun({
            deviceId: channelId,
            scene: sceneKey,
            engine: engine,
            configId: configId,
            targetWidth: parseInt($('#sceneWidth').val(), 10) || 0
        }).done(function (rep) {
            var d = data(rep);
            if (!d) {
                fail(rep, '识别失败');
                $('#scenePill').removeClass('on').addClass('off').text('失败');
                return;
            }
            renderSceneResult(d);
            $('#sceneImg').attr('src', GB.Api.visionSceneSnapshotUrl(channelId, sceneKey, 'preview')).show();
            $('#sceneImgEmpty').hide();
        }).fail(function (xhr) {
            GB.fail(xhr, '识别失败');
        }).always(function () {
            $btn.prop('disabled', false).text('开始识别');
        });
    }

    $('#sceneInterval').on('change', function () {
        stopSceneTimer();
        var sec = parseInt($(this).val(), 10) || 0;
        if (sec > 0 && channelId) {
            sceneTimer = setInterval(sceneRunOnce, sec * 1000);
            GB.toast('已开启定时识别：每 ' + sec + ' 秒一次');
        }
    });
    function stopSceneTimer() {
        if (sceneTimer) { clearInterval(sceneTimer); sceneTimer = null; }
        $('#sceneInterval').val('0');
    }

    /* ---------------- 结果渲染 ---------------- */
    function fmtTime(ms) {
        if (!ms) { return ''; }
        var d = new Date(ms);
        return d.getFullYear() + '-' + ('0' + (d.getMonth() + 1)).slice(-2) + '-' +
            ('0' + d.getDate()).slice(-2) + ' ' + ('0' + d.getHours()).slice(-2) + ':' +
            ('0' + d.getMinutes()).slice(-2) + ':' + ('0' + d.getSeconds()).slice(-2);
    }

    function renderSceneResult(d) {
        var ok = d.success !== false;
        $('#scenePill').removeClass('on off').addClass(ok ? 'on' : 'off')
            .text(ok ? (d.llmUsed ? '识别完成' : '本地识别完成') : '部分失败');
        $('#sceneMeta').html(
            '引擎 ' + engineText(d) +
            ' · 耗时 ' + (d.costMs || 0) + 'ms' +
            (d.localMs ? '（本地 ' + d.localMs + 'ms）' : '') +
            ' · 送模 ' + (d.imageWidth || 0) + '×' + (d.imageHeight || 0) +
            (d.scale > 1 ? '（放大 ' + d.scale + 'x）' : '') +
            (d.timestampMs ? ' · ' + fmtTime(d.timestampMs) : '') +
            (d.note ? '<br/>' + GB.esc(d.note) : '') +
            (d.error ? '<br/>提示：' + GB.esc(d.error) : '')
        );
        $('#sceneRaw').text(d.content || (d.data ? JSON.stringify(d.data, null, 2) : '（本地未识别到目标）'));
        $('#sceneOverlay').empty();

        var obj = d.data || {};
        var html = '';
        if (sceneKey === 'plate') { html = renderPlate(obj); }
        else if (sceneKey === 'face') { html = renderFace(obj, d); }
        else if (sceneKey === 'ocr') { html = renderOcr(obj); }
        else if (sceneKey === 'meter') { html = renderMeter(obj); }
        $('#sceneResult').html(html || '<div class="empty">未解析出结构化结果，可点「原始输出」查看模型原文</div>');
    }

    function engineText(d) {
        if (d.engine === 'opencv') { return '本地 OpenCV/OCR（无调用费用）'; }
        if (d.engine === 'opencv+llm') { return '本地未命中 → 大模型'; }
        return '大模型';
    }

    function renderPlate(obj) {
        var list = obj.plates || [];
        if (!list.length) { return '<div class="empty">画面中未识别到车牌</div>'; }
        var html = '<table class="scene-table"><thead><tr><th>#</th><th>车牌号</th><th>颜色</th><th>类型</th><th>位置</th></tr></thead><tbody>';
        list.forEach(function (p, i) {
            html += '<tr><td>' + (i + 1) + '</td><td><b>' + GB.esc(p.plate || p.number || '') +
                '</b></td><td>' + GB.esc(p.color || '') + '</td><td>' + GB.esc(p.type || '') +
                '</td><td>' + GB.esc(p.position || '') + '</td></tr>';
        });
        return html + '</tbody></table>';
    }

    function renderFace(obj, d) {
        var faces = obj.faces || [];
        var boxes = d.faces || [];
        boxes.forEach(function (b) {
            var el = document.createElement('div');
            el.className = 'face-box';
            el.style.left = (b.x * 100) + '%';
            el.style.top = (b.y * 100) + '%';
            el.style.width = (b.width * 100) + '%';
            el.style.height = (b.height * 100) + '%';
            $('#sceneOverlay').append(el);
        });
        var detector = obj.detector === 'opencv-haar' ? '本地 OpenCV' : '大模型';
        var html = '<div class="result-grid">' +
            '<div class="result-item"><div class="k">人脸数量（' + GB.esc(detector) + '）</div><div class="v">' +
            (obj.count || 0) + ' 人</div></div>' +
            '<div class="result-item"><div class="k">检测方式</div><div class="v">' +
            (boxes.length ? 'OpenCV 框选 ' + boxes.length + ' 个' : '仅大模型') + '</div></div>' +
            '</div>';
        if (faces.length) {
            html += '<table class="scene-table" style="margin-top:10px;"><thead><tr><th>#</th><th>性别</th><th>年龄段</th><th>口罩</th><th>朝向</th><th>位置</th></tr></thead><tbody>';
            faces.forEach(function (f, i) {
                html += '<tr><td>' + (i + 1) + '</td><td>' + GB.esc(f.gender || '') +
                    '</td><td>' + GB.esc(f.ageRange || '') + '</td><td>' + GB.esc(f.mask || '') +
                    '</td><td>' + GB.esc(f.facing || '') + '</td><td>' + GB.esc(f.position || '') + '</td></tr>';
            });
            html += '</tbody></table>';
        } else if (!boxes.length) {
            html += '<div class="empty" style="margin-top:8px;">画面中未检测到人脸</div>';
        }
        return html;
    }

    function renderOcr(obj) {
        var text = obj.fullText || (obj.lines || []).map(function (l) { return l.text; }).join('\n');
        if (!text) { return '<div class="empty">画面中未识别到文字</div>'; }
        return '<div class="scene-text">' + GB.esc(text) + '</div>';
    }

    function renderMeter(obj) {
        var reading = obj.reading || '';
        if (!reading) {
            return '<div class="empty">未能读出表盘数字' + (obj.note ? '：' + GB.esc(obj.note) : '') + '</div>';
        }
        var conf = obj.confidence;
        var confText = (conf === undefined || conf === null || conf === '')
            ? '-'
            : (Number(conf) <= 1 ? Math.round(Number(conf) * 100) + '%' : conf + '%');
        var html = '<div class="result-grid">' +
            '<div class="result-item"><div class="k">水表读数</div><div class="big-reading">' + GB.esc(reading) +
            ' <span style="font-size:16px;color:var(--text-secondary);">' + GB.esc(obj.unit || '') + '</span></div></div>' +
            '<div class="result-item"><div class="k">置信度</div><div class="v">' + confText + '</div></div>' +
            '</div>';
        if (obj.note) {
            html += '<p class="text-secondary" style="font-size:12px;margin-top:8px;">' + GB.esc(obj.note) + '</p>';
        }
        return html;
    }

    $(window).on('beforeunload', stopSceneTimer);
});
