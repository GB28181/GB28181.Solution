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
        private readonly double _durationSeconds;
        private readonly Socket _socket;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly ManualResetEventSlim _pauseGate = new ManualResetEventSlim(true);

        private ushort _sequence;
        private long _sentPackets;
        private long _sentBytes;
        // 64 位对齐的 double 读写是原子的；这些字段由发流线程写、控制线程写，
        // 无需 volatile（C# 也不允许 volatile double）
        private double _scale = 1.0;
        private double _seekSeconds = -1.0;
        private double _clockOffsetSeconds;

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
            _durationSeconds = Math.Max(0.1, durationSeconds);
            _bytesPerSecond = Math.Max(1.0, _data.Length / _durationSeconds);
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _sequence = (ushort)Random.Shared.Next(1, 60000);
        }

        public int FileBytes => _data.Length;

        public long SentPackets => Interlocked.Read(ref _sentPackets);

        public long SentBytes => Interlocked.Read(ref _sentBytes);

        /// <summary>当前播放速率（1=正常，0.5=慢放，2=2 倍速…）</summary>
        public double Scale => _scale;

        public bool IsPaused => !_pauseGate.IsSet;

        /// <summary>暂停发送（媒体时间停在原地，恢复后从暂停点继续）。</summary>
        public void Pause()
        {
            _pauseGate.Reset();
        }

        /// <summary>继续发送（从暂停点恢复原节奏）。</summary>
        public void Resume()
        {
            _pauseGate.Set();
        }

        /// <summary>设置播放速率（0.25 / 0.5 / 1 / 2 / 4 …）。</summary>
        public void SetScale(double scale)
        {
            _scale = Math.Max(0.1, Math.Min(scale, 16.0));
        }

        /// <summary>定位到相对文件起点的媒体时间（秒），定位后自动继续播放。</summary>
        public void Seek(double seconds)
        {
            _seekSeconds = seconds;
            _pauseGate.Set();
        }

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
            // 释放暂停门，让等待中的发送循环尽快退出
            _pauseGate.Set();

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
            double mediaSeconds = 0.0;
            int position = 0;

            try
            {
                while (!token.IsCancellationRequested)
                {
                    // 暂停门：暂停时不推进媒体时间；恢复时把暂停时长计入墙钟偏移，
                    // 让 delay 保持暂停前的基准，不会「快速补发暂停期间的内容」
                    if (!_pauseGate.IsSet)
                    {
                        double pauseStart = clock.Elapsed.TotalSeconds + _clockOffsetSeconds;
                        _pauseGate.Wait(token);
                        _clockOffsetSeconds -= clock.Elapsed.TotalSeconds + _clockOffsetSeconds - pauseStart;
                    }

                    // 定位请求：把发送指针与媒体时间轴一起搬到目标点
                    double seek = _seekSeconds;
                    if (seek >= 0)
                    {
                        _seekSeconds = -1.0;
                        seek = seek % _durationSeconds;
                        if (seek < 0)
                        {
                            seek += _durationSeconds;
                        }
                        position = (int)(seek / _durationSeconds * _data.Length);
                        position -= position % ChunkSize;
                        mediaSeconds = seek;
                        _clockOffsetSeconds = seek / _scale;
                        clock.Restart();
                        Interlocked.Exchange(ref _sentBytes, 0);
                        Log.Info("media", ">>> 发流定位到 " + seek.ToString("F1") + "s（文件偏移 " + position + " 字节）");
                    }

                    if (position >= _data.Length)
                    {
                        position = 0;
                    }

                    int length = Math.Min(ChunkSize, _data.Length - position);

                    buffer[0] = 0x80;                                   // V=2, P=0, X=0, CC=0
                    buffer[1] = _payloadType;                           // M=0, PT
                    BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(2, 2), _sequence);
                    // RTP 时间戳按「媒体时间轴」取：暂停/定位/倍速变化时单调正确，不会回退
                    var timestamp = (uint)((long)(mediaSeconds * ClockRate) & 0xFFFFFFFF);
                    BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(4, 4), timestamp);
                    BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(8, 4), _ssrc);
                    Array.Copy(_data, position, buffer, 12, length);
                    position += length;
                    mediaSeconds += length / _bytesPerSecond;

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

                    double targetSeconds = mediaSeconds / _scale;
                    double elapsed = clock.Elapsed.TotalSeconds + _clockOffsetSeconds;
                    double delay = targetSeconds - elapsed;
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
