namespace GB28181.BuiltInMedia
{
    /// <summary>
    /// 会话通道里的统一媒体帧：视频（Annex-B H.264）或音频（G.711 PCM 原始）。
    /// 视频帧的 Codec 无意义；音频帧的 Codec 为 FLV SoundFormat（7=G711A，8=G711U）。
    /// </summary>
    internal readonly struct MediaFrame
    {
        /// <summary>0=视频，1=音频。</summary>
        public readonly byte Kind;
        public readonly byte[] Data;
        public readonly byte Codec;
        /// <summary>源 PS PES 的 PTS（90kHz），-1 表示未知；用于按源时间轴生成 RTP/FLV 时间戳。</summary>
        public readonly long Pts90k;

        public bool IsVideo => Kind == 0;

        private MediaFrame(byte kind, byte[] data, byte codec, long pts90k)
        {
            Kind = kind;
            Data = data;
            Codec = codec;
            Pts90k = pts90k;
        }

        public static MediaFrame Video(byte[] data, long pts90k = -1)
        {
            return new MediaFrame(0, data, 0, pts90k);
        }

        public static MediaFrame Audio(byte[] data, byte codec, long pts90k = -1)
        {
            return new MediaFrame(1, data, codec, pts90k);
        }
    }

    /// <summary>最近一帧音频缓存（供新观看者开播即有声）。</summary>
    internal sealed class AudioChunk
    {
        public byte[] Data { get; }
        public byte Codec { get; }

        public AudioChunk(byte[] data, byte codec)
        {
            Data = data;
            Codec = codec;
        }
    }
}
