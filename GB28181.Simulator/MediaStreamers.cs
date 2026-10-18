using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace GB28181.Simulator
{
    /// <summary>
    /// 把 MPEG-PS 码流文件按 RTP 打包，发到平台在 INVITE SDP 里声明的收流地址。
    ///
    /// GB28181 媒体面约定：
    ///   - 载荷为 PS 封装，RTP 载荷类型 96，时钟频率 90000；
    ///   - 设备主动往 INVITE 的 c= / m= 指定地址发流。
    ///
    /// 发送节奏按「时间轴驱动」：按码流文件时长推算码率，发多少就等多久，
    /// RTP 时间戳直接取已发送时长 × 90000，因此循环播放时时间戳也单调递增、不会回退。
    /// </summary>
    internal sealed class RtpPsStreamer
    {
        private const int ChunkSize = 1400;
        private const int ClockRate = 90000;

        private readonly byte[] _data;
        private readonly IPEndPoint _destination;
        private readonly uint _ssrc;
        private readonly byte _payloadType;
        private readonly double _bytesPerSecond;
        private readonly Socket _socket;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();

        private ushort _sequence;
        private long _sentPackets;
        private long _sentBytes;

        public RtpPsStreamer(string filePath, IPEndPoint destination, uint ssrc, byte payloadType, double durationSeconds)
        {
            _data = File.ReadAllBytes(filePath);
            if (_data.Length == 0)
            {
                throw new InvalidOperationException("码流文件为空: " + filePath);
            }

            _destination = destination;
            _ssrc = ssrc;
            _payloadType = (byte)(payloadType & 0x7F);
            _bytesPerSecond = Math.Max(1.0, _data.Length / Math.Max(0.1, durationSeconds));
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _sequence = (ushort)Random.Shared.Next(1, 60000);
        }

        public int FileBytes => _data.Length;

        public long SentPackets => Interlocked.Read(ref _sentPackets);

        public long SentBytes => Interlocked.Read(ref _sentBytes);

        public void Start()
        {
            Task.Run(() => RunAsync(_cts.Token));
        }

        public void Stop()
        {
            try
            {
                _cts.Cancel();
            }
            catch
            {
                // 忽略
            }

            try
            {
                _socket.Close();
            }
            catch
            {
                // 忽略
            }
        }

        private async Task RunAsync(CancellationToken token)
        {
            var buffer = new byte[12 + ChunkSize];
            var clock = Stopwatch.StartNew();
            int position = 0;

            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (position >= _data.Length)
                    {
                        position = 0;
                    }

                    int length = Math.Min(ChunkSize, _data.Length - position);

                    buffer[0] = 0x80;                                   // V=2, P=0, X=0, CC=0
                    buffer[1] = _payloadType;                           // M=0, PT
                    BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(2, 2), _sequence);
                    var timestamp = (uint)((long)(clock.Elapsed.TotalSeconds * ClockRate) & 0xFFFFFFFF);
                    BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(4, 4), timestamp);
                    BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(8, 4), _ssrc);
                    Array.Copy(_data, position, buffer, 12, length);
                    position += length;

                    try
                    {
                        _socket.SendTo(buffer, 0, 12 + length, SocketFlags.None, _destination);
                        Interlocked.Increment(ref _sentPackets);
                        Interlocked.Add(ref _sentBytes, length);
                    }
                    catch (SocketException)
                    {
                        // 目标不可达时不要打断循环，等下一次发送
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }

                    _sequence++;

                    double targetSeconds = Interlocked.Read(ref _sentBytes) / _bytesPerSecond;
                    double delay = targetSeconds - clock.Elapsed.TotalSeconds;
                    if (delay > 0.001)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(delay * 1000, 200)), token);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 正常停止
            }
            catch (Exception ex)
            {
                Log.Error("media", "PS/RTP 发流异常: " + ex.Message);
            }
        }
    }

    /// <summary>
    /// 把 MPEG-TS 裸流以 UDP 推给流媒体服务器的收流口（SRS 的 stream_caster mpegts_over_udp）。
    ///
    /// 与 RtpPsStreamer 的区别：不做 RTP 封装，每个 UDP 包装 7 个 188 字节 TS 包（1316 字节，按 TS 包对齐）。
    /// 用途：演示「SRS 作为收流转发节点」，与平台的点播信令无关。
    /// </summary>
    internal sealed class TsUdpStreamer
    {
        private const int TsPacketSize = 188;
        private const int PacketsPerDatagram = 7;
        private const int ChunkSize = TsPacketSize * PacketsPerDatagram;

        private readonly byte[] _data;
        private readonly IPEndPoint _destination;
        private readonly double _bytesPerSecond;
        private readonly Socket _socket;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();

        private long _sentPackets;
        private long _sentBytes;

        public TsUdpStreamer(string filePath, IPEndPoint destination, double durationSeconds)
        {
            _data = File.ReadAllBytes(filePath);
            if (_data.Length == 0)
            {
                throw new InvalidOperationException("TS 码流文件为空: " + filePath);
            }

            _destination = destination;
            _bytesPerSecond = Math.Max(1.0, _data.Length / Math.Max(0.1, durationSeconds));
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        }

        public int FileBytes => _data.Length;

        public long SentPackets => Interlocked.Read(ref _sentPackets);

        public long SentBytes => Interlocked.Read(ref _sentBytes);

        public void Start()
        {
            Task.Run(() => RunAsync(_cts.Token));
        }

        public void Stop()
        {
            try
            {
                _cts.Cancel();
            }
            catch
            {
                // 忽略
            }

            try
            {
                _socket.Close();
            }
            catch
            {
                // 忽略
            }
        }

        private async Task RunAsync(CancellationToken token)
        {
            var clock = Stopwatch.StartNew();
            int position = 0;

            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (position >= _data.Length)
                    {
                        position = 0;
                    }

                    int length = Math.Min(ChunkSize, _data.Length - position);
                    try
                    {
                        _socket.SendTo(_data, position, length, SocketFlags.None, _destination);
                        Interlocked.Increment(ref _sentPackets);
                        Interlocked.Add(ref _sentBytes, length);
                    }
                    catch (SocketException)
                    {
                        // 忽略
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }

                    position += length;

                    double targetSeconds = Interlocked.Read(ref _sentBytes) / _bytesPerSecond;
                    double delay = targetSeconds - clock.Elapsed.TotalSeconds;
                    if (delay > 0.001)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(delay * 1000, 200)), token);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 正常停止
            }
            catch (Exception ex)
            {
                Log.Error("ts", "TS/UDP 推流异常: " + ex.Message);
            }
        }
    }
}
