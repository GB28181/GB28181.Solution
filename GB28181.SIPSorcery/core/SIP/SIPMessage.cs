//-----------------------------------------------------------------------------
// Filename: SIPMessage.cs
//
// Desciption: Functionality to determine whether a SIP message is a request or
// a response and break a message up into its constituent parts.
//
// History:
// 04 May 2006	Aaron Clauson	Created.
// 30 May 2020	Edward Chen     Updated.
// 06 Sep 2020  Edward Chen     Refactoring
// 28 Jul 2022  Edward Chen     Simple it.
// License: 
// BSD 3-Clause "New" or "Revised" License, see included LICENSE.md file.
//

using System.Text;
using SIPSorcery.SIP;


namespace GB28181
{
    /// <bnf>
    /// generic-message  =  start-line
    ///                     *message-header
    ///                     CRLF
    ///                     [ message-body ]
    /// start-line       =  Request-Line / Status-Line
    /// </bnf>
    public class SIPMessage : SIPMessageBuffer
    {

        public SIPMessage(Encoding sipEncoding, Encoding sipBodyEncoding) : base(sipEncoding, sipBodyEncoding) { }


        /// <summary>
        /// 解析 SIP 报文。
        /// 关键点：基类 SIPMessageBuffer.ParseSIPMessage 固定返回 SIPMessageBuffer 实例，
        /// 而调用方（SIPTransport）会把结果强转为 GB28181.SIPMessage，
        /// 原实现直接 return 基类实例，导致每次收包都抛 InvalidCastException，
        /// 进而所有入站报文（REGISTER/MESSAGE/INVITE）都处理不了。
        /// 这里把解析结果搬到 GB28181.SIPMessage 上再返回。
        /// </summary>
        public static new SIPMessage ParseSIPMessage(
            string message,
            SIPEndPoint localSIPEndPoint,
            SIPEndPoint remoteSIPEndPoint)
        {
            SIPMessageBuffer buffer = ParseSIPMessage(
                SIPSorcery.SIP.SIPConstants.DEFAULT_ENCODING.GetBytes(message),
                localSIPEndPoint,
                remoteSIPEndPoint);

            if (buffer == null)
            {
                return null;
            }

            return new SIPMessage(buffer.SIPEncoding, buffer.SIPBodyEncoding)
            {
                RawBuffer = buffer.RawBuffer,
                FirstLine = buffer.FirstLine,
                SIPHeaders = buffer.SIPHeaders,
                Body = buffer.Body,
                SIPMessageType = buffer.SIPMessageType,
                Created = buffer.Created,
                LocalSIPEndPoint = buffer.LocalSIPEndPoint,
                RemoteSIPEndPoint = buffer.RemoteSIPEndPoint
            };
        }
    }
}
