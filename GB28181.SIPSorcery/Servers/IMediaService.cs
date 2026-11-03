﻿using System;
using GB28181.Net;
using SIPSorcery.SIP;

namespace GB28181.Servers
{
    public interface IMediaAction
    {

        /// <summary>
        /// 实时视频请求
        /// </summary>
        void RealVideoReq();

        /// <summary>
        /// 实时视频请求；返回 (CSeq, CallId)，CallId 供 <see cref="WaitRequestResult(string)"/> 精确等待本会话的响应
        /// </summary>
        Tuple<int, string> RealVideoReq(int[] mediaPort, string receiveIP, bool needResult);

        /// <summary>
        /// 实时视频请求（指定 Subject 目标编码：多通道设备传通道 ID，缺省用 DeviceId）
        /// </summary>
        Tuple<int, string> RealVideoReq(int[] mediaPort, string receiveIP, bool needResult, string subjectId);

        //if an operation need Result you can wait the Result by WaitRequestResult
        Tuple<SIPRequest, SIPResponse> WaitRequestResult(string callId);

        /// <summary>
        /// 取消实时视频请求
        /// </summary>
        void ByeVideoReq();
        /// <summary>按 CallId 结束会话；会话不存在返回 false（调用方据此判断停止是否真的发生）</summary>
        bool ByeVideoReq(string sessionid);

        /// <summary>
        /// 确认接收实时视频请求
        /// </summary>
        /// <param name="toTag">ToTag</param>
        /// <returns>sip请求</returns>
        void AckRequest(SIPResponse response);


        /// <summary>
        /// 视频流回调完成
        /// </summary>
        event Action<RTPFrame> OnStreamReady;


        #region 录像点播
        /// <summary>
        /// 录像文件查询结果
        /// </summary>
        /// <param name="recordTotal">录像条数</param>
        void RecordQueryTotal(int recordTotal);

        /// <summary>
        /// 录像文件检索
        /// <param name="beginTime">开始时间</param>
        /// <param name="endTime">结束时间</param>
        /// </summary>
        int RecordFileQuery(DateTime beginTime, DateTime endTime, string type);

        /// <summary>
        /// 录像点播视频请求
        /// </summary>
        /// <param name="beginTime">开始时间</param>
        /// <param name="endTime">结束时间</param>
        void BackVideoReq(DateTime beginTime, DateTime endTime);
        Tuple<int, string> BackVideoReq(ulong beginTime, ulong endTime, int[] mediaPort, string receiveIP, bool needResult = false);

        /// <summary>
        /// 录像文件下载请求
        /// </summary>
        /// <param name="beginTime">开始时间</param>
        /// <param name="endTime">结束时间</param>
        void VideoDownloadReq(DateTime beginTime, DateTime endTime);
        Tuple<int, string> VideoDownloadReq(DateTime beginTime, DateTime endTime, int[] mediaPort, string receiveIP, bool needResult = false);

        /// <summary>
        /// 录像点播视频播放速度控制请求
        /// </summary>
        /// <param name="scale">播放快进比例</param>
        /// <param name="range">视频播放时间段</param>
        bool BackVideoPlaySpeedControlReq(string range);
        bool BackVideoPlaySpeedControlReq(string sessionid, float scale);

        /// <summary>
        /// 控制录像随机拖拽
        /// </summary>
        /// <param name="range">时间范围</param>
        bool BackVideoPlayPositionControlReq(int range);
        bool BackVideoPlayPositionControlReq(string sessionid, long time);
        /// <summary>
        /// 录像点播视频继续播放控制请求
        /// </summary>
        void BackVideoContinuePlayingControlReq();
        bool BackVideoContinuePlayingControlReq(string sessionid);
        /// <summary>
        /// 录像点播视频暂停控制请求
        /// </summary>
        void BackVideoPauseControlReq();
        bool BackVideoPauseControlReq(string sessionid);
        /// <summary>
        /// 录像点播视频停止播放控制请求
        /// </summary>
        void BackVideoStopPlayingControlReq();
        bool BackVideoStopPlayingControlReq(string sessionid);
        #endregion



    }
}
