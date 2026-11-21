/* 场景识别页公共脚本：车牌 / 人脸 / 文字 / 水表读数。
 * 页面只需在引入本脚本前设置 window.VISION_SCENE（plate|face|ocr|meter）。
 * 参数：?deviceid=<设备编码>&channel=<通道编码>，缺少 channel 时按 deviceid 当通道识别。 */
$(function () {
    var SCENE_META = {
        plate: { name: '车牌识别', tip: '本地 OCR 优先 · 识别不到再回退大模型' },
        face: { name: '人脸识别', tip: 'OpenCV 本地检测 · 自动与人脸库比对人员信息' },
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
    var isFace = sceneKey === 'face';
    /* 车牌页同样使用 tab 版式（参考人脸页）：识别调试 / 配置 / 停车场管理各页面 */
    var hasTabs = isFace || sceneKey === 'plate';

    /* tab 定义：debug 为识别工作台；config 为识别参数；其余为嵌入的独立页面 */
    var TAB_DEFS = {
        face: [
            { key: 'debug', label: '识别调试' },
            { key: 'config', label: '配置' },
            { key: 'library', label: '人脸库' },
            { key: 'record', label: '识别记录' }
        ],
        plate: [
            { key: 'debug', label: '识别调试' },
            { key: 'config', label: '配置' },
            { key: 'record', label: '识别记录' },
            { key: 'monthly', label: '月保车辆' },
            { key: 'temp', label: '临保车辆' },
            { key: 'access', label: '进出记录' }
        ]
    };
    var tabs = TAB_DEFS[sceneKey] || [];
    var tabNames = tabs.map(function (t) { return t.key; });
    var framePages = {
        face: {
            library: ['face-library.html', '人脸库'],
            record: ['face-record.html', '人脸识别记录']
        },
        plate: {
            record: ['plate-record.html', '车牌识别记录'],
            monthly: ['parking-monthly.html', '月保车辆'],
            temp: ['parking-temp.html', '临保车辆'],
            access: ['parking-access.html', '进出记录']
        }
    }[sceneKey] || {};

    /* 识别参数面板：无 tab 的场景嵌在右列；有 tab 的场景放进「配置」tab */
    var paramsHtml =
        '<div class="scene-side">' +
            '<div class="scene-side-title">识别参数</div>' +
            '<div class="form-item">' +
                '<label>识别引擎</label>' +
                '<select id="sceneEngine">' +
                    '<option value="auto">本地优先（OpenCV/OCR，未命中回退大模型）</option>' +
                    '<option value="opencv">仅本地（不调用大模型，零费用）</option>' +
                    '<option value="llm">仅大模型</option>' +
                '</select>' +
            '</div>' +
            '<div class="form-item" style="margin-top:10px;">' +
                '<label>识别模型</label>' +
                '<select id="sceneModelSel"><option value="">加载中…</option></select>' +
            '</div>' +
            '<div class="form-item" style="margin-top:10px;">' +
                '<label>送模宽度</label>' +
                '<select id="sceneWidth">' +
                    '<option value="0">场景默认</option>' +
                    '<option value="1280">1280</option>' +
                    '<option value="1600">1600</option>' +
                    '<option value="1920">1920</option>' +
                '</select>' +
            '</div>' +
            '<div class="form-item" style="margin-top:10px;">' +
                '<label>定时识别</label>' +
                '<select id="sceneInterval">' +
                    '<option value="0">关闭</option><option value="5">5秒</option>' +
                    '<option value="10">10秒</option><option value="30">30秒</option>' +
                '</select>' +
            '</div>' +
        '</div>';

    var tabsHtml = tabs.length ? (
        '<div class="page-tabs" id="sceneTabs">' +
            tabs.map(function (t, i) {
                return '<button class="page-tab' + (i === 0 ? ' active' : '') + '" data-tab="' + t.key + '">' +
                    t.label + '</button>';
            }).join('') +
        '</div>') : '';

    var debugPane =
        '<div class="tab-pane" data-pane="debug">' +
        '<div class="card">' +
            '<div class="card-head">' +
                '<div class="card-title">' + meta.name + ' <span class="sub">' + meta.tip + '</span></div>' +
                '<span class="pill off" id="scenePill">未识别</span>' +
            '</div>' +
            '<div class="card-body">' +
                '<div class="scene-work">' +
                    '<div class="scene-left">' +
                        '<div class="scene-side">' +
                            '<div class="scene-side-title">实时画面</div>' +
                            '<div class="ai-player">' +
                                '<video id="pvVideo" controls playsinline muted style="display:none;"></video>' +
                                '<div class="ai-player-empty" id="pvEmpty">' +
                                    '<span class="ic">📺</span><span>正在准备摄像头画面…</span>' +
                                '</div>' +
                            '</div>' +
                            '<div class="controls" style="margin-top:10px;">' +
                                '<button class="btn btn-primary" id="btnPvStart">播放</button>' +
                                '<button class="btn btn-plain" id="btnPvStop" disabled>停止</button>' +
                                '<div class="grow"></div>' +
                                '<span class="pill off" id="pvPill">未播放</span>' +
                            '</div>' +
                            '<div class="scene-meta" id="pvMeta"></div>' +
                        '</div>' +
                    '</div>' +
                    '<div class="scene-right">' +
                    '<div class="scene-side">' +
                        '<div class="scene-side-title">待识别画面</div>' +
                        '<div class="scene-view compact" id="sceneView">' +
                            '<div class="scene-frame" id="sceneFrame">' +
                                '<img id="sceneImg" alt="识别画面" style="display:none;" />' +
                                '<div class="scene-overlay" id="sceneOverlay"></div>' +
                            '</div>' +
                            '<div class="scene-view-empty" id="sceneImgEmpty">点「截图」截取左侧画面，或「上传图片」离线测试</div>' +
                        '</div>' +
                        '<div class="controls scene-actions">' +
                            '<button class="btn btn-primary" id="btnSceneRun">开始识别</button>' +
                            '<button class="btn btn-plain" id="btnSceneSnap">截图</button>' +
                            '<button class="btn btn-plain" id="btnSceneUpload">上传图片</button>' +
                            '<input type="file" id="sceneFile" accept="image/*" style="display:none;" />' +
                            '<button class="btn btn-plain" id="btnSceneClear">清除</button>' +
                            '<div class="grow"></div>' +
                            '<button class="btn btn-plain" id="btnSceneRaw">原始输出</button>' +
                        '</div>' +
                        '<div class="scene-meta" id="sceneMeta"></div>' +
                    '</div>' +
                    (hasTabs ? '' : paramsHtml) +
                    '<div class="scene-result-wrap">' +
                        '<div class="scene-result-title">识别结果</div>' +
                        '<div class="scene-result" id="sceneResult"><div class="empty">尚无识别结果</div></div>' +
                        '<pre class="scene-raw" id="sceneRaw" style="display:none;"></pre>' +
                    '</div>' +
                    '</div>' +
                '</div>' +
            '</div>' +
        '</div>' +
        (isFace ? (
            '<div class="card" style="margin-top:12px;">' +
                '<div class="card-head">' +
                    '<div class="card-title">最近识别记录 <span class="sub">最近 8 条，完整记录见「识别记录」tab</span></div>' +
                    '<span class="pill" id="faceRecPill">0 条</span>' +
                '</div>' +
                '<div class="card-body" style="max-height:30vh; overflow:auto;">' +
                    '<table class="table">' +
                        '<thead><tr><th>时间</th><th>匹配人员</th><th>人脸数</th><th>画面</th></tr></thead>' +
                        '<tbody id="faceRecBody"><tr><td colspan="4" class="empty">暂无识别记录</td></tr></tbody>' +
                    '</table>' +
                '</div>' +
            '</div>') : '') +
        '</div>';

    var extraPanes = tabs.map(function (t) {
        if (t.key === 'debug') { return ''; }
        if (t.key === 'config') {
            return '<div class="tab-pane" data-pane="config" style="display:none;">' +
                '<div class="card">' +
                    '<div class="card-head">' +
                        '<div class="card-title">识别配置 <span class="sub">作用于「识别调试」中的识别请求</span></div>' +
                    '</div>' +
                    '<div class="card-body">' +
                        '<div class="config-pane">' + paramsHtml + '</div>' +
                    '</div>' +
                '</div>' +
            '</div>';
        }
        var fp = framePages[t.key];
        if (!fp) { return ''; }
        return '<div class="tab-pane" data-pane="' + t.key + '" style="display:none;">' +
            '<iframe class="tab-frame" data-src="' + fp[0] + '" title="' + fp[1] + '"></iframe>' +
        '</div>';
    }).join('');

    $('#sceneRoot').html(tabsHtml + debugPane + extraPanes);

    /* ---------------- 预览框自适应 ----------------
     * 预览框高度固定，宽度按图片实际比例收缩，保证图片不被横向压扁、
     * 人脸等叠加框（百分比定位）与图片严格对齐。 */
    function fitSceneFrame() {
        var view = document.getElementById('sceneView');
        var frame = document.getElementById('sceneFrame');
        var img = document.getElementById('sceneImg');
        if (!view || !frame || !img) { return; }
        if (window.innerWidth <= 620) { frame.style.width = ''; frame.style.height = ''; return; }
        if (!img.naturalWidth || img.style.display === 'none') { frame.style.width = ''; frame.style.height = ''; return; }
        var maxH = view.clientHeight, maxW = view.clientWidth;
        if (!maxH || !maxW) { return; }
        var w = maxH * img.naturalWidth / img.naturalHeight, h = maxH;
        if (w > maxW) { w = maxW; h = w * img.naturalHeight / img.naturalWidth; }
        frame.style.width = Math.round(w) + 'px';
        frame.style.height = Math.round(h) + 'px';
    }
    $('#sceneImg').on('load', fitSceneFrame);
    $(window).on('resize', fitSceneFrame);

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

    /* ---------------- 实时画面：进入页面自动播放 ---------------- */
    var preview = GB.LivePreview({
        video: '#pvVideo',
        empty: '#pvEmpty',
        pill: '#pvPill',
        meta: '#pvMeta',
        startBtn: '#btnPvStart',
        stopBtn: '#btnPvStop',
        channel: function () { return channelId; },
        // 有 tab 的场景由 tab 逻辑负责启停（离开「识别调试」暂停，回来再播放）；其它场景进页即播
        autoStart: hasTabs ? false : !!channelId
    });

    /* ---------------- 顶部 tab（人脸 / 车牌） ---------------- */
    /* 人脸：识别调试 / 配置 / 人脸库 / 识别记录；车牌：识别调试 / 配置 / 识别记录 / 月保 / 临保 / 进出 */
    /* 切换时同步到地址栏，便于直达与复制链接 */
    function tabPageUrl(tab) {
        var arr = ['deviceid=' + encodeURIComponent(deviceId)];
        if (channelId && channelId !== deviceId) { arr.push('channel=' + encodeURIComponent(channelId)); }
        arr.push('tab=' + tab);
        return '/pages/vision-' + sceneKey + '.html?' + arr.join('&');
    }

    function syncTabUrl(tab) {
        try {
            var url = tabPageUrl(tab);
            if (window.parent && window.parent !== window && window.parent.history &&
                window.parent.history.replaceState) {
                // 主壳内：直接改父页 hash，不触发壳页重新加载 iframe
                window.parent.history.replaceState(null, '', '#' + url);
            } else if (window.history && window.history.replaceState) {
                window.history.replaceState(null, '', 'vision-' + sceneKey + '.html?' + url.split('?')[1]);
            }
        } catch (e) { /* 跨域时忽略 */ }
    }

    function activateTab(tab) {
        if (tabNames.indexOf(tab) < 0) { tab = 'debug'; }
        $('#sceneTabs .page-tab').removeClass('active').filter('[data-tab="' + tab + '"]').addClass('active');
        $('#sceneRoot .tab-pane').hide().filter('[data-pane="' + tab + '"]').show();
        // 嵌入页首次打开时才加载，避免进页面就多拉几份数据
        var $f = $('#sceneRoot .tab-pane[data-pane="' + tab + '"] iframe');
        if ($f.length && !$f.attr('src')) { $f.attr('src', $f.attr('data-src')); }
        // 只有「识别调试」需要实时画面，切到其它 tab 暂停拉流，回来再播
        if (tab === 'debug') {
            if (!preview.currentStream()) { preview.start(); }
        } else {
            preview.stop();
        }
        syncTabUrl(tab);
    }

    if (hasTabs) {
        $('#sceneTabs').on('click', '.page-tab', function () {
            activateTab($(this).attr('data-tab'));
        });
        activateTab(GB.qs('tab') || 'debug');
    }

    /* ---------------- 识别 ---------------- */
    /* 人脸场景：进页面先加载本通道的历史识别记录 */
    if (sceneKey === 'face' && channelId) { loadFaceRecords(); }

    $('#btnSceneRun').on('click', sceneRunOnce);
    $('#btnSceneRaw').on('click', function () { $('#sceneRaw').toggle(); });

    /* ---------------- 上传图片测试 ---------------- */
    /* 有上传图片时，识别直接送这张图，不再抓设备画面（便于离线验证效果） */
    var uploadImage = '';      // dataURL
    var uploadName = '';
    var uploadFrom = '';       // 图片来源文案：截图 / 本地图片

    function showUploadImage(dataUrl, from) {
        uploadImage = dataUrl || '';
        uploadFrom = from || '';
        $('#sceneOverlay').empty();
        if (!uploadImage) {
            $('#sceneImg').hide().attr('src', '');
            $('#sceneImgEmpty').show();
            $('#sceneMeta').empty();
            fitSceneFrame();
            return;
        }
        $('#sceneImg').attr('src', uploadImage).show();
        $('#sceneImgEmpty').hide();
        var src = uploadFrom || '已选择本地图片';
        if (uploadFrom === '截图') {
            $('#sceneMeta').html('已截取当前画面，点「开始识别」按这张图识别');
        } else {
            $('#sceneMeta').html(src + (uploadName ? '：' + GB.esc(uploadName) : '') +
                '，点「开始识别」按这张图识别');
        }
    }

    /* 截图：只截取左侧播放器画面放到「待识别画面」，不触发识别 */
    $('#btnSceneSnap').on('click', function () {
        if (!channelId) { GB.toast('缺少通道编码，无法截图'); return; }
        var $btn = $(this).prop('disabled', true);
        preview.snapshot(function (dataUrl) {
            $btn.prop('disabled', false);
            if (!dataUrl) { GB.toast('截图失败，请确认左侧画面已播放'); return; }
            uploadName = '';
            showUploadImage(dataUrl, '截图');
        });
    });

    $('#btnSceneUpload').on('click', function () { $('#sceneFile').val('').trigger('click'); });
    $('#sceneFile').on('change', function () {
        var f = this.files && this.files[0];
        if (!f) { return; }
        if (f.type && f.type.indexOf('image/') !== 0) { GB.toast('请选择图片文件'); return; }
        if (f.size > 12 * 1024 * 1024) { GB.toast('图片过大（超过 12MB），请压缩后再试'); return; }
        var reader = new FileReader();
        reader.onload = function () {
            uploadName = f.name || '';
            showUploadImage(reader.result, '已选择本地图片');
        };
        reader.onerror = function () { GB.toast('图片读取失败'); };
        reader.readAsDataURL(f);
    });
    $('#btnSceneClear').on('click', function () {
        uploadName = '';
        $('#sceneFile').val('');
        showUploadImage('');
    });

    function sceneRunOnce() {
        var usingUpload = !!uploadImage;
        if (!usingUpload && !channelId) { GB.toast('缺少通道编码，请从通道详情页进入，或先上传图片'); return; }
        var engine = $('#sceneEngine').val() || 'auto';
        var configId = $('#sceneModelSel').val();
        if (engine === 'llm' && !configId) {
            GB.toast('「仅大模型」需要选择模型，请先在「系统管理 → 模型管理」中添加并启用模型');
            return;
        }
        var payload = {
            deviceId: channelId,
            scene: sceneKey,
            engine: engine,
            configId: configId,
            targetWidth: parseInt($('#sceneWidth').val(), 10) || 0
        };
        if (usingUpload) { payload.imageBase64 = uploadImage; }
        var $btn = $('#btnSceneRun').prop('disabled', true).text('识别中…');
        GB.Api.visionSceneRun(payload).done(function (rep) {
            var d = data(rep);
            if (!d) {
                fail(rep, '识别失败');
                $('#scenePill').removeClass('on').addClass('off').text('失败');
                return;
            }
            renderSceneResult(d);
            // 走设备抓帧时显示服务端送模图（与叠加框一致）；截图/上传图片则保留用户提供的图片
            if (!usingUpload) {
                $('#sceneImg').attr('src', GB.Api.visionSceneSnapshotUrl(channelId, sceneKey, 'preview')).show();
                $('#sceneImgEmpty').hide();
            } else {
                fitSceneFrame();
            }
        }).fail(function (xhr) {
            GB.fail(xhr, '识别失败');
        }).always(function () {
            $btn.prop('disabled', false).text('开始识别');
        });
    }

    $('#sceneInterval').on('change', function () {
        stopSceneTimer();
        var sec = parseInt($(this).val(), 10) || 0;
        if (sec > 0 && (channelId || uploadImage)) {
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
        if (sceneKey === 'face') {
            // 记录入库是异步的，识别完先刷一次，稍后再刷一次确保看到最新记录
            loadFaceRecords();
            setTimeout(loadFaceRecords, 1500);
        }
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
        var matches = d.matches || [];
        var matchedCount = matches.filter(function (m) { return m && m.matched; }).length;
        var html = '<div class="result-grid">' +
            '<div class="result-item"><div class="k">人脸数量（' + GB.esc(detector) + '）</div><div class="v">' +
            (obj.count || 0) + ' 人</div></div>' +
            '<div class="result-item"><div class="k">人脸库匹配</div><div class="v">' +
            (matches.length ? (matchedCount + ' / ' + matches.length + ' 张已匹配') : '未登记人脸库') + '</div></div>' +
            '</div>';
        if (matches.length) {
            html += '<table class="scene-table" style="margin-top:10px;">' +
                '<thead><tr><th>#</th><th>匹配人员</th><th>编号</th><th>部门</th><th>相似度</th></tr></thead><tbody>';
            matches.forEach(function (m, i) {
                var sim = (m.similarity === undefined || m.similarity === null || isNaN(m.similarity))
                    ? '-' : Math.round(Number(m.similarity)) + '%';
                html += '<tr><td>' + (i + 1) + '</td>' +
                    '<td>' + (m.matched ? '<b>' + GB.esc(m.name || '已登记人员') + '</b>' :
                        '<span class="text-secondary">未匹配</span>') + '</td>' +
                    '<td>' + GB.esc(m.code || '') + '</td>' +
                    '<td>' + GB.esc(m.department || '') + '</td>' +
                    '<td>' + sim + '</td></tr>';
            });
            html += '</tbody></table>';
        }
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

    /* 人脸识别记录（按当前通道过滤） */
    function loadFaceRecords() {
        if (!channelId) { return; }
        GB.Api.faceRecords(channelId, 8, 0).done(function (rep) {
            var rows = (rep && rep.records) || [];
            var total = (rep && rep.total) || rows.length;
            $('#faceRecPill').text('共 ' + total + ' 条');
            if (!rows.length) {
                $('#faceRecBody').html('<tr><td colspan="4" class="empty">暂无识别记录</td></tr>');
                return;
            }
            var html = '';
            rows.forEach(function (r) {
                var names = [];
                try {
                    (JSON.parse(r.matches || '[]') || []).forEach(function (m) {
                        if (m && m.matched) {
                            names.push(m.name + (m.similarity != null ? ' ' + Math.round(Number(m.similarity)) + '%' : ''));
                        }
                    });
                } catch (e) { }
                var shot = r.hasSnapshot
                    ? '<a href="' + GB.Api.faceRecordSnapshotUrl(r.id) + '" target="_blank" class="btn btn-plain" style="padding:0 6px;line-height:20px;">图</a>'
                    : '';
                html += '<tr><td>' + GB.esc(r.recognizedAt || '') + '</td>' +
                    '<td>' + (names.length ? GB.esc(names.join('、')) : '<span class="text-secondary">未匹配</span>') + '</td>' +
                    '<td>' + (r.faceCount || 0) + '</td><td>' + shot + '</td></tr>';
            });
            $('#faceRecBody').html(html);
        });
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
