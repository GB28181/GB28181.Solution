﻿﻿﻿﻿﻿using GB28181.Servers.SIPMonitor;
using GB28181.Sys.XML;
using SIPSorcery.SIP;

namespace GB28181.Servers
{

    /// <summary>
    /// 监控服务统一接口
    /// </summary>
    public interface ISIPMonitorCore : IMediaAction
    {

        string DeviceId { get; set; }
        SIPEndPoint RemoteEndPoint { get; set; }

        /// <summary>
        /// 通道节点所属的父设备编码（设备节点为 null）。
        /// 通道节点没有自己的 REGISTER，终点必须跟随父设备刷新；否则设备重注册/隧道端口变化后
        /// 通道上缓存的是过期地址，点播 INVITE 会发到已失效的端口。
        /// </summary>
        string ParentDeviceId { get; set; }

        /// <summary>
        /// 设备重新注册后调用：对上次进程遗留、仍挂在设备侧的实时会话补发 BYE。
        /// </summary>
        void RestorePendingSessions();

        void Subscribe(SIPResponse ponse);

        /// <summary>
        /// 设备对请求回终态失败响应（400/486/488 等）时调用：按 CallId 立即完成等待器（失败），
        /// 避免 WaitRequestResult 空等 15 秒超时，也让「设备拒绝」与「超时」能正确区分。
        /// </summary>
        void FailRequest(SIPResponse response);

        /// <summary>
        /// 该设备节点是否持有指定 CallId 的点播会话（用于多通道 NVR：To 用通道编码时按 CallId 反查节点）。
        /// </summary>
        bool HasSession(string callId);

        /// <summary>
        /// 停止监控服务
        /// </summary>
        void Stop();


        /// <summary>
        /// PTZ云台控制
        /// </summary>
        /// <param name="ucommand">控制命令</param>
        /// <param name="dwSpeed">速度</param>
        /// <param name="targetDeviceId">
        /// 报文中要下发的目标编码（通道编码）。通道节点尚未建立时用父设备节点发送，
        /// 但仍要以通道编码作为 DeviceID，否则多通道设备的云台指令会落到设备本身。
        /// 为空时使用节点自身的 DeviceId。
        /// </param>
        void PtzContrl(PTZCommand ucommand, int dwSpeed, string targetDeviceId = null);

        /// <summary>
        /// 设备状态查询
        /// </summary>
        void DeviceStateQuery();

        /// <summary>
        /// 设备信息查询
        /// </summary>
        void DeviceInfoQuery();

        /// <summary>
        /// 设备重新启动
        /// </summary>
        void DeviceReboot();

        /// <summary>
        /// 事件订阅
        /// </summary>
        void DeviceEventSubscribe();
        /// <summary>
        /// 报警订阅
        /// </summary>
        /// <param name="remoteEndPoint"></param>
        /// <param name="deviceid"></param>
        void DeviceAlarmSubscribe(SIPEndPoint remoteEndPoint, string deviceid);

        /// <summary>
        /// 目录订阅
        /// </summary>
        void DeviceCatalogSubscribe(bool isStop);

        /// <summary>
        /// 布防
        /// </summary>
        void DeviceControlSetGuard();

        /// <summary>
        /// 撤防
        /// </summary>
        void DeviceControlResetGuard();

        /// <summary>
        /// 报警复位
        /// </summary>
        void DeviceControlResetAlarm();
        void DeviceControlResetAlarm(SIPEndPoint remoteEndPoint, string deviceid);

        /// <summary>
        /// 报警应答
        /// </summary>
        /// <param name="alarm"></param>
        void AlarmResponse(Alarm alarm);

        /// <summary>
        /// 拉框放大/缩小
        /// </summary>
        /// <param name="zoom"></param>
        /// <param name="isIn"></param>
        /// <param name="targetDeviceId">报文目标编码（通道编码）；为空时用节点自身 DeviceId</param>
        void DragZoomContrl(DragZoomSet zoom, bool isIn, string targetDeviceId = null);

        /// <summary>
        /// 看守位设置 ture：开启 false：关闭
        /// </summary>
        /// <param name="isEnabled"></param>
        /// <param name="targetDeviceId">报文目标编码（通道编码）；为空时用节点自身 DeviceId</param>
        void HomePositionControl(bool isEnabled, string targetDeviceId = null);

        /// <summary>
        /// 停止/开始录像
        /// <param name="isRecord">true开始录像/false停止录像</param>
        /// </summary>
        void DeviceControlRecord(bool isRecord);

        /// <summary>
        /// 系统设备配置查询
        /// 查询配置参数类型，可查询的配置类型包括：
        /// 1，基本参数配置：BasicParam,
        /// 2，视频参数范围：VideoParamOpt
        /// 3，SVAC编码配置：SVACEncodeConfig
        /// 4，SVAC解码配置：SVACDecodeConfig
        /// 可同时查询多个配置类型，各类型以“/”分割
        /// 可返回与查询SN值相同的多个响应，每个响应对应一个配置类型
        /// <param name="configType">配置类型参数</param>
        /// </summary>
        void DeviceConfigQuery(string configType);

        /// <summary>
        /// 设备配置
        /// </summary>
        /// <param name="devName">设备名称</param>
        /// <param name="expiration">注册过期时间</param>
        /// <param name="hearBeatInterval">心跳间隔时间</param>
        /// <param name="heartBeatCount">心跳超时次数</param>
        void DeviceConfig(string devName, int expiration, int hearBeatInterval, int heartBeatCount);

        /// <summary>
        /// 设备预置位查询
        /// </summary>
        /// <param name="targetDeviceId">报文目标编码（通道编码）；为空时用节点自身 DeviceId</param>
        void DevicePresetQuery(string targetDeviceId = null);


        void AudioPublishNotify();
        /// <summary>
        /// 移动设备位置订阅
        /// </summary>
        /// <param name="interval">移动设备位置信息上报时间间隔</param>
        /// <param name="isStop">true订阅/false取消订阅</param>
        void MobilePositionQueryRequest(int interval, bool isStop);

        //强制关键帧命令请求
        /// <param name="targetDeviceId">报文目标编码（通道编码）；为空时用节点自身 DeviceId</param>
        void MakeKeyFrameRequest(string targetDeviceId = null);
    }

    /// <summary>
    /// SIP服务状态
    /// </summary>
    public enum ServiceStatus
    {
        /// <summary>
        /// 等待
        /// </summary>
        Wait = 0,
        /// <summary>
        /// 初始化完成
        /// </summary>
        Complete = 1
    }
}
