using System;
using System.Runtime.InteropServices;

namespace StreamingKit.Wave.Wave.Native
{
    /// <summary>
    /// WAVEINCAPS：波形输入（麦克风）设备能力结构（winmm.h）。
    /// waveInGetDevCaps 填充此结构；历史代码误用 WAVEOUTCAPS（更大）导致越界写崩溃。
    /// </summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public class WAVEINCAPS
    {
        /// <summary>设备支持的声道数（mono=1，stereo=2）</summary>
        public ushort wChannels;
        /// <summary>支持的采样格式位掩码</summary>
        public uint dwFormats;
        /// <summary>设备名（32 个 WCHAR）</summary>
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szPname;
        /// <summary>驱动版本</summary>
        public uint wDriverVersion;
    }
}
