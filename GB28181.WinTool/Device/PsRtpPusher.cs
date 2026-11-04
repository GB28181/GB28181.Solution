using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace GB28181.WinTool.Device
{
    /// <summary>
    /// GB28181 媒体面推流器：把每帧 H.264 ES 经 PsPackager 打成 PS 后，
    /// 按 RTP（载荷类型 96，90000Hz）分片发送到平台 INVITE 指定的收流地址。
    /// </summary>
    public sealed class PsRtpPusher : IDisposable
    {
        private const int RtpHeaderLen = 12;
        private const int RtpMaxPayload = 1400;
        private const byte RtpPayloadType = 96;
        private const int ClockRate = 90000;

        private readonly Socket _socket;
        private readonly IPEndPoint _destination;
        private readonly uint _ssrc;
        private readonly object _sendLock = new object();
        private readonly StopwatchClock _clock = new StopwatchClock();

        private ushort _sequence;
        private long _sentPackets;
        private long _sentBytes;
        private long _startedTick;

        public long SentPackets => Interlocked.Read(ref _sentPackets);
        public long SentBytes => Interlocked.Read(ref _sentBytes);

        /// <summary>本会话已发送时长（秒），用于界面码率统计</summary>
        public double ElapsedSeconds => _clock.ElapsedSeconds;

        public PsRtpPusher(IPEndPoint destination, uint ssrc, int bindPort = 0)
        {
            _destination = destination;
            _ssrc = ssrc;
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            if (bindPort > 0)
            {
                try
                {
                    // 绑定通告的发送端口（SDP m=video 端口），使源端口与 SDP 一致；
                    // 绑定失败（端口被占用）则回退到系统自动分配，平台按 SSRC 收流不受影响
                    _socket.Bind(new IPEndPoint(IPAddress.Any, bindPort));
                }
                catch
                {
                    // 忽略
                }
            }
            _sequence = (ushort)new Random().Next(1, 60000);
        }

        public void Start()
        {
            _clock.Restart();
            _startedTick = DateTime.UtcNow.Ticks;
        }

        /// <summary>
        /// 发送一帧 H.264（Annex-B）。
        /// </summary>
        /// <param name="es">H.264 裸流（含起始码）</param>
        /// <param name="pts90k">显示时间戳（90kHz）</param>
        public void SendFrame(byte[] es, long pts90k)
        {
            if (es == null || es.Length == 0 || _destination == null)
            {
                return;
            }

            var ps = PsPackager.PackVideoFrame(es, pts90k);
            SendPs(ps, pts90k, ps.Length == 0);
        }

        /// <summary>
        /// 发送一段 G.711 A-law 音频。
        /// </summary>
        public void SendAudioFrame(byte[] alaw, long pts90k)
        {
            if (alaw == null || alaw.Length == 0 || _destination == null)
            {
                return;
            }
            var ps = PsPackager.PackAudioFrame(alaw, pts90k);
            SendPs(ps, pts90k, ps.Length == 0);
        }

        /// <summary>把 PS 片段切 RTP 分片发送；mark 标志打在最后一片</summary>
        private void SendPs(byte[] ps, long pts90k, bool forceMark)
        {
            lock (_sendLock)
            {
                int offset = 0;
                while (offset < ps.Length)
                {
                    int chunk = Math.Min(RtpMaxPayload, ps.Length - offset);
                    bool last = offset + chunk >= ps.Length || forceMark;
                    SendRtpChunk(ps, offset, chunk, pts90k, last);
                    offset += chunk;
                }
            }
        }

        private void SendRtpChunk(byte[] data, int offset, int length, long ts, bool mark)
        {
            var packet = new byte[RtpHeaderLen + length];
            packet[0] = 0x80;                                   // V=2
            packet[1] = (byte)((mark ? 0x80 : 0x00) | RtpPayloadType);
            packet[2] = (byte)(_sequence >> 8);
            packet[3] = (byte)_sequence;
            uint timestamp = (uint)(ts & 0xFFFFFFFF);
            packet[4] = (byte)(timestamp >> 24);
            packet[5] = (byte)(timestamp >> 16);
            packet[6] = (byte)(timestamp >> 8);
            packet[7] = (byte)timestamp;
            packet[8] = (byte)(_ssrc >> 24);
            packet[9] = (byte)(_ssrc >> 16);
            packet[10] = (byte)(_ssrc >> 8);
            packet[11] = (byte)_ssrc;
            Array.Copy(data, offset, packet, RtpHeaderLen, length);
            _sequence++;

            try
            {
                _socket.SendTo(packet, _destination);
                Interlocked.Increment(ref _sentPackets);
                Interlocked.Add(ref _sentBytes, length);
            }
            catch (SocketException)
            {
                // 目标不可达时忽略，等下一次发送
            }
            catch (ObjectDisposedException)
            {
                // 已停止
            }
        }

        /// <summary>帧间隔至少 20ms 映射（90000Hz 下约 1800），保证 PTS 单调</summary>
        public static long MillisTo90k(long millis)
        {
            return millis * ClockRate / 1000;
        }

        public void Stop()
        {
            try
            {
                _socket.Close();
            }
            catch
            {
                // 忽略
            }
        }

        public void Dispose()
        {
            Stop();
        }
    }

    /// <summary>简易墙钟计时（用于会话时长/时间戳基准）</summary>
    internal sealed class StopwatchClock
    {
        private long _start = Environment.TickCount64;

        public void Restart()
        {
            _start = Environment.TickCount64;
        }

        public double ElapsedSeconds => (Environment.TickCount64 - _start) / 1000.0;

        /// <summary>相对起始点的毫秒数</summary>
        public long ElapsedMillis => Environment.TickCount64 - _start;
    }
}
