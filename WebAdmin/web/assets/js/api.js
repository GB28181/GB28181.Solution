/**
 * api.js — GB28181.Server 接口封装
 *
 * 服务端接口由 gRPC-HTTP 转码而来，路径形如：
 *   POST {apiPrefix}/{Service}/{Method}
 * 本文件把 Protos 下各 proto 的方法封装成可直接调用的 JS 函数。
 *
 * 依赖：jQuery、config/appsettings.js
 */
(function (global) {
    'use strict';

    var cfg = global.APP_CONFIG || {};

    /* 允许在控制台「接口设置」里覆盖前缀（存 localStorage），便于换环境。
     * 键名带版本号：避免沿用早期代理模式（/api/gb）的旧值导致接口 404。 */
    var override = null;
    try { override = global.localStorage ? localStorage.getItem('gb_api_prefix_v1') : null; } catch (e) { }
    var prefix = (override || cfg.apiPrefix || '/open/v1').replace(/\/+$/, '');

    /* ------------------------------------------------------------------
     * 工具函数
     * ------------------------------------------------------------------ */

    /**
     * 大小写不敏感地读取字段。
     * protobuf 的 JSON 编码可能是 camelCase（deviceId），也可能是原字段名（deviceID），
     * 这里统一做兼容，避免页面因命名差异取不到值。
     */
    function field(obj, names, def) {
        if (!obj) { return def; }
        var keys = Array.isArray(names) ? names : [names];
        // 先精确匹配
        for (var i = 0; i < keys.length; i++) {
            if (obj[keys[i]] !== undefined && obj[keys[i]] !== null) { return obj[keys[i]]; }
        }
        // 再忽略大小写匹配
        var lower = {};
        for (var k in obj) {
            if (Object.prototype.hasOwnProperty.call(obj, k)) { lower[k.toLowerCase()] = obj[k]; }
        }
        for (var j = 0; j < keys.length; j++) {
            var v = lower[String(keys[j]).toLowerCase()];
            if (v !== undefined && v !== null) { return v; }
        }
        return def;
    }

    /** 把对象数组按字段名映射为字符串数组 */
    function pickList(list, names) {
        var out = [];
        if (!list) { return out; }
        for (var i = 0; i < list.length; i++) { out.push(field(list[i], names, '')); }
        return out;
    }

    /** 统一错误文案 */
    function errText(xhr, fallback) {
        if (!xhr) { return fallback || '请求失败'; }
        if (xhr.status === 0) { return '无法连接接口服务（代理未启动或服务端未运行）'; }
        if (xhr.status === 404) { return '接口不存在：' + (xhr.statusText || '404'); }
        if (xhr.status === 500 || xhr.status === 400) {
            var body = xhr.responseText || '';
            try {
                var j = JSON.parse(body);
                var m = j.message || j.detail || j.title || (j.Status && j.Status.Msg);
                if (m) { return m; }
            } catch (e) { /* 非 JSON，忽略 */ }
            if (body) { return body.length > 200 ? body.slice(0, 200) + '...' : body; }
        }
        return (xhr.statusText || fallback || '请求失败') + ' (HTTP ' + xhr.status + ')';
    }

    /** 时间戳 → 'yyyy-MM-ddTHH:mm:ss' */
    function toGbTime(d) {
        if (!d) { return ''; }
        var t = (d instanceof Date) ? d : new Date(d);
        if (isNaN(t.getTime())) { return String(d); }
        var p = function (n) { return (n < 10 ? '0' : '') + n; };
        return t.getFullYear() + '-' + p(t.getMonth() + 1) + '-' + p(t.getDate()) +
            'T' + p(t.getHours()) + ':' + p(t.getMinutes()) + ':' + p(t.getSeconds());
    }

    /* ------------------------------------------------------------------
     * 底层请求
     * ------------------------------------------------------------------ */

    /** 原始 POST：返回 jQuery Promise，便于页面自行 done/fail */
    function post(method, body, timeoutMs) {
        return jQuery.ajax({
            url: prefix + method,
            type: 'POST',
            contentType: 'application/json; charset=utf-8',
            dataType: 'json',
            data: JSON.stringify(body || {}),
            /* 客户端兜底超时：目录/状态查询等待较短；录像检索这类要等设备异步上报的
               接口可传更长的 timeoutMs（海康 NVR 检索大时间窗实测 30 秒+才上报）。
               默认 30 秒，避免后端异常时页面无限转圈。 */
            timeout: timeoutMs || 30000
        });
    }

    /* ------------------------------------------------------------------
     * VideoSession（视频业务）—— Protos/VideoControl.proto
     * ------------------------------------------------------------------ */

    var Api = {
        prefix: prefix,
        field: field,
        pickList: pickList,
        errText: errText,
        toGbTime: toGbTime,
        post: post,

        /**
         * 实时点播
         * @param {string} gbid  设备编码
         * @param {string} ipaddr 媒体接收地址（流媒体服务器）
         * @param {number} port   媒体接收端口
         * @param {number} streamProfile 码流类型：0=主码流（默认），1=子码流
         */
        startLive: function (gbid, ipaddr, port, streamProfile) {
            return post('/VideoSession/StartLive', {
                hdr: {},
                trans_proto: cfg.transProto === undefined ? 1 : cfg.transProto,
                gbid: gbid,
                ipaddr: ipaddr,
                port: port,
                stream_profile: Number(streamProfile) || 0
            });
        },

        /**
         * 录像回放
         * @param {object} o {gbid, ipaddr, port, beginTime, endTime}
         */
        startPlayback: function (o) {
            return post('/VideoSession/StartPlayback', {
                hdr: {},
                trans_proto: cfg.transProto === undefined ? 1 : cfg.transProto,
                gbid: o.gbid,
                ipaddr: o.ipaddr,
                port: o.port,
                begin_time: toGbTime(o.beginTime),
                end_time: toGbTime(o.endTime)
            });
        },

        /**
         * 录像下载
         * @param {object} o {gbid, ipaddr, port, beginTime, endTime}
         */
        startDownload: function (o) {
            return post('/VideoSession/StartDownload', {
                hdr: {},
                trans_proto: cfg.transProto === undefined ? 1 : cfg.transProto,
                gbid: o.gbid,
                ipaddr: o.ipaddr,
                port: o.port,
                begin_time: toGbTime(o.beginTime),
                end_time: toGbTime(o.endTime)
            });
        },

        /**
         * 停止（实时/回放/下载）
         * @param {object} o {gbid, sessionid, sequence, businessType} businessType: 0=实时 1=回放 2=下载
         */
        stop: function (o) {
            return post('/VideoSession/Stop', {
                hdr: { sequence: o.sequence || 0, sessionid: o.sessionid || '' },
                gbid: o.gbid,
                business_type: o.businessType === undefined ? 0 : o.businessType
            });
        },

        /** 会话保活 */
        keepAlive: function (o) {
            return post('/VideoSession/KeepAlive', {
                hdr: { sequence: o.sequence || 0, sessionid: o.sessionid || '' },
                gbid: o.gbid
            });
        },

        /**
         * 回放控制
         * @param {object} o {gbid, sessionid, sequence, playbackType, scale, startTime}
         *        playbackType: 0=暂停 1=继续 2=跳转 3=倍速
         */
        playbackControl: function (o) {
            return post('/VideoSession/PlaybackControl', {
                hdr: { sequence: o.sequence || 0, sessionid: o.sessionid || '' },
                gbid: o.gbid,
                playback_type: o.playbackType === undefined ? 0 : o.playbackType,
                scale: o.scale || 0,
                start_time: o.startTime || 0
            });
        },

        /* --------------------------------------------------------------
         * PtzControl（云台）—— Protos/PtzControl.proto
         * -------------------------------------------------------------- */

        /**
         * 云台直控
         * @param {string} deviceid 设备编码
         * @param {number} x -4..4（x=4 左, x=-4 右）
         * @param {number} y -4..4（y=4 上, y=-4 下）
         * @param {number} z -4..4（z=4 放大, z=-4 缩小）
         * @param {number} speed 速度
         */
        ptz: function (deviceid, x, y, z, speed) {
            return post('/PtzControl/PtzDirect', {
                xyz: { X: x || 0, Y: y || 0, Z: z || 0 },
                speed: speed || 3,
                deviceid: deviceid
            });
        },

        /* --------------------------------------------------------------
         * PtzControl 扩展 —— 预置位 / 变倍聚焦光圈 / 看守位 / 拉框 / 关键帧
         * -------------------------------------------------------------- */

        /**
         * 云台命令
         * @param {string} deviceid
         * @param {string} command Up/Down/Left/Right/UpLeft/UpRight/DownLeft/DownRight/
         *                        ZoomIn/ZoomOut/FocusNear/FocusFar/IrisOpen/IrisClose/
         *                        SetPreset/GetPreset/RemovePreset/Stop（大小写不敏感）
         * @param {number} [speed] 速度，方向类默认 3
         * @param {number} [preset] 预置位编号，仅预置位类命令需要
         */
        ptzCommand: function (deviceid, command, speed, preset) {
            return post('/PtzControl/PtzCommand', {
                deviceid: deviceid,
                command: command,
                speed: speed || 3,
                preset: preset || 0
            });
        },

        /** 预置位查询（结果是设备异步上报的，服务端最多等 10 秒） */
        presetQuery: function (deviceid) {
            return post('/PtzControl/PresetQuery', { deviceid: deviceid });
        },

        /** 看守位开 / 关（enabled=true 开，false 关） */
        homePosition: function (deviceid, enabled) {
            return post('/PtzControl/HomePosition', { deviceid: deviceid, enabled: !!enabled });
        },

        /**
         * 拉框放大 / 缩小
         * @param {object} rect {length, width, midPointX, midPointY, lengthX, lengthY}
         */
        dragZoom: function (deviceid, zoomIn, rect) {
            rect = rect || {};
            return post('/PtzControl/DragZoom', {
                deviceid: deviceid,
                zoom_in: !!zoomIn,
                length: rect.length || 0,
                width: rect.width || 0,
                mid_point_x: rect.midPointX || 0,
                mid_point_y: rect.midPointY || 0,
                length_x: rect.lengthX || 0,
                length_y: rect.lengthY || 0
            });
        },

        /** 关键帧请求 */
        keyFrame: function (deviceid) {
            return post('/PtzControl/KeyFrame', { deviceid: deviceid });
        },

        /* --------------------------------------------------------------
         * DeviceFeature（设备状态）—— Protos/DeviceFeature.proto
         * -------------------------------------------------------------- */
        deviceState: function (deviceid) {
            return post('/DeviceFeature/DeviceStateQuery', { deviceid: deviceid });
        },

        /* --------------------------------------------------------------
         * DeviceFeature 扩展 —— 设备信息 / 重启 / 配置 / 布防撤防 / 报警复位
         * -------------------------------------------------------------- */

        /** 已注册设备列表（SIP 层内存注册表；服务重启后清空） */
        registeredDevices: function () {
            return post('/DeviceFeature/GetRegisteredDevices', {});
        },

        /** 某台设备的通讯日志（新的在前） */
        deviceCommLog: function (deviceid, limit) {
            return post('/DeviceFeature/DeviceCommLog', {
                deviceid: deviceid,
                limit: limit || 100
            });
        },

        /** 设备信息查询（设备异步上报，服务端最多等 10 秒） */
        deviceInfo: function (deviceid) {
            return post('/DeviceFeature/DeviceInfoQuery', { deviceid: deviceid });
        },

        /** 设备重启 */
        reboot: function (deviceid) {
            return post('/DeviceFeature/DeviceReboot', { deviceid: deviceid });
        },

        /**
         * 设备配置查询
         * @param {string} [configType] BasicParam / VideoParamOpt / SVACEncodeConfig / SVACDecodeConfig
         */
        configQuery: function (deviceid, configType) {
            return post('/DeviceFeature/DeviceConfigQuery', {
                deviceid: deviceid,
                config_type: configType || 'BasicParam'
            });
        },

        /**
         * 设备配置下发（基本参数）
         * @param {object} o {devName, expiration, heartBeatInterval, heartBeatCount}
         */
        configSet: function (deviceid, o) {
            o = o || {};
            return post('/DeviceFeature/DeviceConfigSet', {
                deviceid: deviceid,
                dev_name: o.devName || '',
                expiration: o.expiration || 0,
                heart_beat_interval: o.heartBeatInterval || 0,
                heart_beat_count: o.heartBeatCount || 0
            });
        },

        /** 布防 */
        guardSet: function (deviceid) {
            return post('/DeviceFeature/GuardSet', { deviceid: deviceid });
        },

        /** 撤防 */
        guardReset: function (deviceid) {
            return post('/DeviceFeature/GuardReset', { deviceid: deviceid });
        },

        /** 报警复位 */
        alarmReset: function (deviceid) {
            return post('/DeviceFeature/AlarmReset', { deviceid: deviceid });
        },

        /* --------------------------------------------------------------
         * DeviceEvent（事件/报警上报）—— Protos/DeviceEvent.proto
         * 说明：报警与语音广播是设备主动上报的，平台侧入队后由前端「拉取」逐条取走
         * -------------------------------------------------------------- */

        /** 报警订阅（让设备把报警上报到平台） */
        alarmSubscribe: function (deviceid) {
            return post('/DeviceEvent/AlarmSubscribe', { deviceid: deviceid });
        },

        /** 事件订阅（设备事件，如移动侦测、视频遮挡等） */
        eventSubscribe: function (deviceid) {
            return post('/DeviceEvent/EventSubscribe', { deviceid: deviceid });
        },

        /** 拉取一条报警上报；无待处理报警时 hasAlarm=false */
        alarmNotify: function () {
            return post('/DeviceEvent/AlarmNotify', {});
        },

        /** 拉取一条语音广播通知；无待处理时 hasItem=false */
        voiceBroadcastNotify: function () {
            return post('/DeviceEvent/VoiceBroadcastNotify', {});
        },

        /**
         * 移动设备位置数据订阅 / 取消
         * @param {number} [interval] 位置上报周期（秒），0 表示用设备默认值
         * @param {boolean} [isStop]  true=取消订阅
         */
        mobilePositionSubscribe: function (deviceid, interval, isStop) {
            return post('/DeviceEvent/MobilePositionSubscribe', {
                deviceid: deviceid,
                interval: interval || 0,
                is_stop: !!isStop
            });
        },

        /** 拉取一条移动位置上报（队列式）；无待处理时 hasItem=false */
        mobilePositionNotify: function () {
            return post('/DeviceEvent/MobilePositionNotify', {});
        },

        /**
         * 语音广播通知下发（通知设备做语音输出）
         * 真正的音频采集/传输在设备与流媒体侧，这里只下发信令
         */
        audioPublishNotify: function (deviceid) {
            return post('/DeviceEvent/AudioPublishNotify', { deviceid: deviceid });
        },

        /* --------------------------------------------------------------
         * MediaServer（流媒体服务器配置）—— Protos/MediaServer.proto
         * 说明：平台只做 SIP 信令，收流/转协议由流媒体服务器完成。
         *       这里维护「接入哪几台流媒体服务器」的清单（支持多种类型）。
         * -------------------------------------------------------------- */

        /** 服务器清单（不探测，只返回已保存配置） */
        listMediaServers: function () {
            return post('/MediaServer/ListMediaServers', {});
        },

        /** 当前使用的流媒体服务器 */
        getActiveMediaServer: function () {
            return post('/MediaServer/GetActiveMediaServer', {});
        },

        /** 探测单台服务器的运行状态 */
        probeMediaServer: function (id) {
            return post('/MediaServer/ProbeMediaServer', { id: id });
        },

        /** 探测全部服务器 */
        probeAllMediaServers: function () {
            return post('/MediaServer/ProbeAllMediaServers', {});
        },

        /**
         * 新增 / 修改一台服务器
         * @param {object} o {id, name, type, apiBase, secret, mediaIp, rtpPort, playBase, app, remark}
         */
        saveMediaServer: function (o) {
            o = o || {};
            return post('/MediaServer/SaveMediaServer', {
                id: o.id || '',
                name: o.name || '',
                type: o.type || 'zlm',
                api_base: o.apiBase || '',
                secret: o.secret || '',
                media_ip: o.mediaIp || '',
                rtp_port: o.rtpPort || 0,
                play_base: o.playBase || '',
                app: o.app || '',
                remark: o.remark || '',
                /* 定时探查间隔（秒）；0 = 关闭。表单里的「定时探查(秒)」必须带上，
                 * 否则服务端按 0 处理，保存一次就把已有的探查计划关掉了 */
                probe_interval_seconds: Number(o.probeIntervalSeconds) || 0
            });
        },

        /** 删除一台服务器 */
        deleteMediaServer: function (id) {
            return post('/MediaServer/DeleteMediaServer', { id: id });
        },

        /** 设为当前使用的流媒体服务器 */
        setActiveMediaServer: function (id) {
            return post('/MediaServer/SetActiveMediaServer', { id: id });
        },

        /**
         * 当前流媒体服务器上的媒体流（ZLMediaKit / 内置流媒体）
         * 设备推流后流名由设备自己决定（SSRC 十六进制），页面用它反查真实流名
         */
        listStreams: function () {
            return post('/MediaServer/ListStreams', {});
        },

        /**
         * 截图（统一能力入口）：按当前使用的流媒体服务器类型自动对接其截图接口
         * @param {string} stream 流名（内置流媒体 / ZLM 为 SSRC 十六进制大写）
         * @param {number} timeout 超时毫秒（可选）
         * @returns {object} {success, message, type, image(base64 JPEG), image_url}
         */
        getSnap: function (stream, timeout) {
            return post('/MediaServer/GetSnap', {
                stream: stream || '',
                timeout: Number(timeout) || 4000
            });
        },

        /**
         * 获取播放地址（统一能力入口）：按当前使用的流媒体服务器类型生成可播放 URL
         * @param {string} stream 流名（内置流媒体 / ZLM 为 SSRC 十六进制大写）
         * @returns {object} {success, message, type, app, flvUrl, hlsUrl}
         */
        getPlayUrl: function (stream) {
            return post('/MediaServer/GetPlayUrl', { stream: stream || '' });
        },

        /* --------------------------------------------------------------
         * PlatformConfig（平台自身接入配置）—— Protos/PlatformConfig.proto
         * 说明：读写服务端 Config/gb28181.xml，即「本平台用哪个 SIP 编码、
         *       在哪个 IP/端口上被设备注册」。保存后需重启服务端生效。
         * -------------------------------------------------------------- */

        /** 读取平台接入配置 */
        getPlatformConfig: function () {
            return post('/PlatformConfig/GetPlatformConfig', {});
        },

        /**
         * 保存平台接入配置
         * @param {object} o {localId, localIp, localPort, remotePort, authentication,
         *                    sipUsername, sipPassword, msgProtocol, streamProtocol,
         *                    msgEncode, keepaliveInterval, keepaliveNumber, mediaIp, mediaPort}
         */
        savePlatformConfig: function (o) {
            o = o || {};
            return post('/PlatformConfig/SavePlatformConfig', {
                local_id: o.localId || '',
                local_ip: o.localIp || '',
                local_port: Number(o.localPort) || 0,
                remote_port: Number(o.remotePort) || 0,
                authentication: !!o.authentication,
                sip_username: o.sipUsername || '',
                sip_password: o.sipPassword || '',
                msg_protocol: o.msgProtocol || 'UDP',
                stream_protocol: o.streamProtocol || 'UDP',
                msg_encode: o.msgEncode || 'GB2312',
                keepalive_interval: Number(o.keepaliveInterval) || 0,
                keepalive_number: Number(o.keepaliveNumber) || 0,
                media_ip: o.mediaIp || '',
                media_port: Number(o.mediaPort) || 0
            });
        },

        /* --------------------------------------------------------------
         * 监控后台专用接口（/admin/api，不经 /v1 转码）
         * 说明：这些接口由服务端 GB28181.Server/WebAdmin 提供，只服务控制台页面。
         * -------------------------------------------------------------- */

        /** GET /admin/api/{path} */
        adminGet: function (path) {
            return jQuery.ajax({
                url: '/admin/api' + path,
                type: 'GET',
                dataType: 'json',
                timeout: 30000
            });
        },

        /** POST /admin/api/{path} */
        adminPost: function (path, body) {
            return jQuery.ajax({
                url: '/admin/api' + path,
                type: 'POST',
                contentType: 'application/json; charset=utf-8',
                dataType: 'json',
                data: JSON.stringify(body || {}),
                timeout: 30000
            });
        },

        /** PUT /admin/api/{path} */
        adminPut: function (path, body) {
            return jQuery.ajax({
                url: '/admin/api' + path,
                type: 'PUT',
                contentType: 'application/json; charset=utf-8',
                dataType: 'json',
                data: JSON.stringify(body || {}),
                timeout: 30000
            });
        },

        /** DELETE /admin/api/{path} */
        adminDelete: function (path) {
            return jQuery.ajax({
                url: '/admin/api' + path,
                type: 'DELETE',
                dataType: 'json',
                timeout: 30000
            });
        },

        /* ---------------- 登录 / 账号 / 角色 / 系统日志 ---------------- */

        authMe: function () { return this.adminGet('/auth/me'); },
        authLogin: function (username, password) {
            return this.adminPost('/auth/login', { username: username, password: password });
        },
        authLogout: function () { return this.adminPost('/auth/logout', {}); },
        authPassword: function (oldPassword, newPassword) {
            return this.adminPost('/auth/password', { oldPassword: oldPassword, newPassword: newPassword });
        },

        listUsers: function (keyword) {
            return this.adminGet('/users' + (keyword ? '?keyword=' + encodeURIComponent(keyword) : ''));
        },
        createUser: function (u) { return this.adminPost('/users', u); },
        updateUser: function (id, u) { return this.adminPut('/users/' + id, u); },
        deleteUser: function (id) { return this.adminDelete('/users/' + id); },

        listRoles: function () { return this.adminGet('/roles'); },
        createRole: function (r) { return this.adminPost('/roles', r); },
        updateRole: function (code, r) { return this.adminPut('/roles/' + encodeURIComponent(code), r); },
        deleteRole: function (code) { return this.adminDelete('/roles/' + encodeURIComponent(code)); },
        listPermissions: function () { return this.adminGet('/permissions'); },

        listSysLogs: function (q) {
            q = q || {};
            var parts = [];
            ['keyword', 'action', 'result', 'startDate', 'endDate'].forEach(function (k) {
                if (q[k]) { parts.push(k + '=' + encodeURIComponent(q[k])); }
            });
            parts.push('page=' + (q.page || 1));
            parts.push('pageSize=' + (q.pageSize || 20));
            return this.adminGet('/syslogs?' + parts.join('&'));
        },
        listSysLogActions: function () { return this.adminGet('/syslogs/actions'); },

        /** 数据保留期：信令追溯 / 注册流水清理天数（0 = 不清理） */
        getSystemSettings: function () {
            return this.adminGet('/system-settings');
        },
        saveSystemSettings: function (o) {
            o = o || {};
            var body = {};
            if (o.sipTraceRetentionDays !== undefined) { body.sipTraceRetentionDays = Number(o.sipTraceRetentionDays); }
            if (o.registrationRetentionDays !== undefined) { body.registrationRetentionDays = Number(o.registrationRetentionDays); }
            if (o.logRetentionDays !== undefined) { body.logRetentionDays = Number(o.logRetentionDays); }
            if (o.logMaxFileSizeMB !== undefined) { body.logMaxFileSizeMB = Number(o.logMaxFileSizeMB); }
            return this.adminPost('/system-settings', body);
        },

        /**
         * 点播会话记录（播放记录页与设备详情页共用）
         * @param {object} q { deviceId, channelId, state: 'PLAYING'|'ENDED', keyword, limit, offset }
         */
        playSessions: function (q) {
            q = q || {};
            var parts = [];
            ['deviceId', 'channelId', 'state', 'keyword'].forEach(function (k) {
                if (q[k]) { parts.push(k + '=' + encodeURIComponent(q[k])); }
            });
            if (q.limit) { parts.push('limit=' + q.limit); }
            if (q.offset) { parts.push('offset=' + q.offset); }
            return this.adminGet('/play-sessions' + (parts.length ? '?' + parts.join('&') : ''));
        },

        /* --------------------------------------------------------------
         * DeviceCatalog（设备目录）—— Protos/DeviceCatalog.proto
         * 说明：该 proto 原始版本未声明 google.api.http，
         *       已在本项目配套改动中补上 REST 路径。
         * -------------------------------------------------------------- */

        /** 设备目录查询 */
        catalogQuery: function (deviceid) {
            return post('/DeviceCatalog/DeviceCatalogQuery', { deviceid: deviceid });
        },

        /** 读取平台已落库的通道（不向设备发 SIP 指令） */
        getChannels: function (deviceid) {
            return post('/DeviceCatalog/GetChannels', { deviceid: deviceid || '' });
        },

        /** 设备目录订阅 */
        catalogSubscribe: function (deviceid) {
            return post('/DeviceCatalog/DeviceCatalogSubscribe', { deviceid: deviceid });
        },

        /** 取一条目录变更通知（队列式，无通知时返回空 item） */
        catalogNotify: function () {
            return post('/DeviceCatalog/DeviceCatalogNotify', {});
        },

        /* --------------------------------------------------------------
         * VideoOnDemand（录像检索）—— Protos/HistoryRecord.proto
         * 说明：该 proto 原始版本未声明 google.api.http，已补上 REST 路径。
         * -------------------------------------------------------------- */

        /** 录像文件检索（设备异步上报，检索大时间窗可能 30 秒+，超时放宽到 90 秒） */
        recordQuery: function (o) {
            return post('/VideoOnDemand/RecordFileQuery', {
                deviceid: o.deviceid,
                start_time: toGbTime(o.beginTime),
                end_time: toGbTime(o.endTime),
                type: o.type || 'all'
            }, 90000);
        },

        /* --------------------------------------------------------------
         * Vision（视频内容识别）—— /open/api/vision RESTful 接口
         * 两种方式：OpenCV 检测（YOLO 人数统计） / AI 大模型识别（OpenAI 兼容）
         * 返回体统一 { respCode, respMsg, data }，data 由各方法解析。
         * -------------------------------------------------------------- */

        /** GET /open/api/vision/{path} */
        visionGet: function (path) {
            return jQuery.ajax({
                url: '/open/api/vision' + path,
                type: 'GET',
                dataType: 'json',
                timeout: 60000
            });
        },

        /** POST /open/api/vision/{path} */
        visionPost: function (path, body) {
            return jQuery.ajax({
                url: '/open/api/vision' + path,
                type: 'POST',
                contentType: 'application/json; charset=utf-8',
                dataType: 'json',
                data: JSON.stringify(body || {}),
                timeout: 60000
            });
        },

        /** 启动识别任务（OpenCV 检测） */
        visionStart: function (o) {
            return this.visionPost('/start', o || {});
        },

        /** 停止识别任务 */
        visionStop: function (deviceId) {
            return this.visionPost('/stop', { deviceId: deviceId });
        },

        /** 识别任务状态（状态 + 指标 + 目标列表） */
        visionStatus: function (deviceId) {
            return this.visionGet('/status?deviceId=' + encodeURIComponent(deviceId));
        },

        /** 识别叠加快照 URL（直接给 <img> 使用，带时间戳防缓存由页面拼接） */
        visionSnapshotUrl: function (deviceId) {
            return '/open/api/vision/snapshot?deviceId=' + encodeURIComponent(deviceId);
        },

        /** 业务事件列表（含 id 与是否有联动截图） */
        visionEvents: function (deviceId, kind, limit) {
            var q = '?deviceId=' + encodeURIComponent(deviceId || '');
            if (kind) { q += '&kind=' + encodeURIComponent(kind); }
            if (limit) { q += '&limit=' + limit; }
            return this.visionGet('/events' + q);
        },

        /** 事件联动截图 URL（直接给 <img>/新窗口使用） */
        visionEventSnapshotUrl: function (eventId) {
            return '/open/api/vision/event-snapshot?id=' + eventId;
        },

        /* ---------------- 人脸库 / 人脸识别记录 ---------------- */

        /** 人脸库人员列表（keyword 匹配姓名/编号/部门） */
        facePersons: function (keyword) {
            var q = keyword ? '?keyword=' + encodeURIComponent(keyword) : '';
            return this.adminGet('/face/persons' + q);
        },

        /** 新增 / 编辑人脸库人员（photo 为 Base64 或 dataURL；编辑不传表示不换照片） */
        facePersonSave: function (o) {
            return this.adminPost('/face/persons', o || {});
        },

        facePersonDelete: function (id) {
            return this.adminDelete('/face/persons/' + encodeURIComponent(id));
        },

        /** 人员登记照片 URL */
        facePersonPhotoUrl: function (id, stamp) {
            return '/admin/api/face/persons/' + encodeURIComponent(id) + '/photo' +
                (stamp ? '?t=' + encodeURIComponent(stamp) : '');
        },

        /** 人脸识别记录列表 */
        faceRecords: function (keyword, limit, offset) {
            var q = [];
            if (keyword) { q.push('keyword=' + encodeURIComponent(keyword)); }
            if (limit) { q.push('limit=' + limit); }
            if (offset) { q.push('offset=' + offset); }
            return this.adminGet('/face/records' + (q.length ? '?' + q.join('&') : ''));
        },

        faceRecordSnapshotUrl: function (id) {
            return '/admin/api/face/records/' + encodeURIComponent(id) + '/snapshot';
        },

        faceRecordDelete: function (id) {
            return this.adminDelete('/face/records/' + encodeURIComponent(id));
        },

        /** 读取识别配置（检测默认参数 + 大模型配置） */
        visionConfig: function () {
            return this.visionGet('/config');
        },

        /** 保存识别配置（全量） */
        visionSaveConfig: function (settings) {
            return this.visionPost('/config', settings || {});
        },

        /** 大模型配置列表 */
        visionLlmConfigs: function () {
            return this.visionGet('/llm-configs');
        },

        /** 保存大模型配置（id 为空新增） */
        visionLlmConfigSave: function (cfg) {
            return this.visionPost('/llm-config-save', cfg || {});
        },

        /** 删除大模型配置 */
        visionLlmConfigDelete: function (id) {
            return this.visionPost('/llm-config-delete', { id: id });
        },

        /** 测试模型连接（可传已保存配置 id，或完整配置，用于保存前验证） */
        visionModelTest: function (cfg) {
            return this.visionPost('/model-test', cfg || {});
        },

        /** 执行一次大模型识别 */
        visionLlmRun: function (o) {
            return this.visionPost('/llm-run', o || {});
        },

        /** 最近大模型识别结果列表 */
        visionLlmResults: function (deviceId) {
            return this.visionGet('/llm-results?deviceId=' + encodeURIComponent(deviceId));
        },

        /** 大模型识别所用帧快照 URL */
        visionLlmSnapshotUrl: function (deviceId, index) {
            return '/open/api/vision/llm-snapshot?deviceId=' + encodeURIComponent(deviceId) +
                '&index=' + (index === undefined ? -1 : index);
        },

        /** 场景识别（车牌/人脸/文字/水表）：抓帧 → OpenCV 预处理 → 大模型 → 结构化 */
        visionSceneRun: function (o) {
            return this.visionPost('/scene-run', o || {});
        },

        /** 单张图片目标检测（上传图片测试）：{ imageBase64, confidence } */
        visionDetectImage: function (o) {
            return this.visionPost('/detect-image', o || {});
        },

        /** 场景识别画面 URL（kind: preview 送模图 / original 抓帧原图） */
        visionSceneSnapshotUrl: function (deviceId, scene, kind) {
            return '/open/api/vision/scene-snapshot?deviceId=' + encodeURIComponent(deviceId) +
                '&scene=' + encodeURIComponent(scene) +
                '&kind=' + (kind || 'preview') + '&t=' + Date.now();
        }
    };

    /* ------------------------------------------------------------------
     * 统一响应解析
     * ------------------------------------------------------------------ */

    /** 从 {status:{code,msg}} 结构里取业务结果 */
    Api.statusOf = function (reply) {
        var st = field(reply, ['status', 'Status']);
        if (!st) { return { code: 200, msg: 'OK' }; }
        return {
            code: Number(field(st, ['code', 'Code'], 0)),
            msg: String(field(st, ['msg', 'Msg'], ''))
        };
    };

    /** 把目录响应规整成数组 */
    Api.catalogItems = function (reply) {
        var cat = field(reply, ['catalog', 'Catalog']);
        var list = field(cat, ['deviceList', 'DeviceList']);
        var items = field(list, ['items', 'Items'], []);
        return items || [];
    };

    /** 把录像检索响应规整成数组 */
    Api.recordItems = function (reply) {
        var inst = field(reply, ['recordInfo', 'RecordInfo']);
        var items = field(inst, ['recordItems', 'RecordItems'], []);
        return { info: inst, items: items || [] };
    };

    global.GB = global.GB || {};
    global.GB.Api = Api;

})(window);
