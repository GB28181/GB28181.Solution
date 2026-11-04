using System;
using StreamingKit.Wave.Wave;

namespace GB28181.WinTool.Device
{
    /// <summary>
    /// 麦克风采集：WaveIn（P/Invoke）采集 16-bit PCM，编码为 G.711 A-law 后回调。
    /// 无第三方依赖（复用项目内 WaveIn 类）。
    /// </summary>
    public sealed class MicSource : IDisposable
    {
        private readonly Action<byte[]> _onAlaw;
        private readonly int _sampleRate;
        private WaveIn _waveIn;
        private bool _running;

        public MicSource(int deviceIndex, int sampleRate, Action<byte[]> onAlaw)
        {
            _sampleRate = sampleRate;
            _onAlaw = onAlaw;
            var devices = WaveIn.Devices;
            if (deviceIndex < 0 || deviceIndex >= devices.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(deviceIndex),
                    "麦克风序号无效：" + deviceIndex + "（共 " + devices.Length + " 个）");
            }
            _waveIn = new WaveIn(devices[deviceIndex], sampleRate, 16, 1, sampleRate / 20); // 50ms 每块
            _waveIn.BufferFull += OnBufferFull;
        }

        /// <summary>枚举本机录音设备名称；失败返回空数组</summary>
        public static string[] EnumerateMics()
        {
            try
            {
                var devices = WaveIn.Devices;
                var names = new string[devices.Length];
                for (int i = 0; i < devices.Length; i++)
                {
                    names[i] = devices[i].Name;
                }
                return names;
            }
            catch
            {
                return Array.Empty<string>();
            }
        }

        public bool IsRunning => _running;

        public void Start()
        {
            if (_running)
            {
                return;
            }
            _running = true;
            _waveIn.Start();
        }

        public void Stop()
        {
            if (!_running)
            {
                return;
            }
            _running = false;
            try
            {
                _waveIn.Stop();
            }
            catch
            {
                // 忽略
            }
        }

        private void OnBufferFull(byte[] pcm)
        {
            if (!_running)
            {
                return;
            }
            var alaw = G711Alaw.Encode(pcm);
            _onAlaw?.Invoke(alaw);
        }

        public void Dispose()
        {
            Stop();
            try
            {
                _waveIn.Dispose();
            }
            catch
            {
                // 忽略
            }
            _waveIn = null;
        }
    }
}
