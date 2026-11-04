using System;
using System.Collections.Generic;

namespace VideoVision.Models
{
    /// <summary>二维浮点坐标（像素或归一化坐标）。</summary>
    public struct PtF
    {
        public float X;
        public float Y;

        public PtF(float x, float y)
        {
            X = x;
            Y = y;
        }
    }

    /// <summary>跟踪目标（由 ByteTrack 分配稳定 TrackId）。</summary>
    public class TrackTarget
    {
        /// <summary>唯一跟踪 ID（跨帧稳定）</summary>
        public int TrackId { get; set; }

        /// <summary>当前检测框（像素坐标）</summary>
        public DetectionBox Box { get; set; }

        /// <summary>中心点轨迹（最近若干帧，用于画轨迹与穿越判定）</summary>
        public List<PtF> Trail { get; set; } = new List<PtF>();

        /// <summary>预测中心（恒速模型，用于下一帧匹配）</summary>
        public PtF PredictedCenter { get; set; }

        /// <summary>连续丢失帧数（超过阈值回收）</summary>
        public int LostFrames { get; set; }

        /// <summary>上次看到该目标的帧时间戳（毫秒）</summary>
        public long LastSeenMs { get; set; }

        /// <summary>上次穿越虚拟线的时间戳（毫秒，用于防折返重复计数）</summary>
        public long LastLineCrossMs { get; set; }

        /// <summary>中心点速度（像素/帧，用于预测）</summary>
        public float VelocityX { get; set; }

        /// <summary>中心点速度（像素/帧，用于预测）</summary>
        public float VelocityY { get; set; }

        /// <summary>是否已计入区域人数（避免区域人数被重复累加）</summary>
        public bool CountedInRegion { get; set; }
    }

    /// <summary>识别任务实时指标。</summary>
    public class VisionMetrics
    {
        /// <summary>当前人数（未画区域=全画面人数；画了区域=区域内人数）</summary>
        public int CurrentCount { get; set; }

        /// <summary>进入总数（虚拟线正向穿越累计）</summary>
        public int EnterCount { get; set; }

        /// <summary>离开总数（虚拟线反向穿越累计）</summary>
        public int LeaveCount { get; set; }

        /// <summary>区域内当前人数（未画区域时等于当前人数）</summary>
        public int RegionCount { get; set; }

        /// <summary>拥挤度（区域内人数 / 区域归一化面积，未画区域为 0）</summary>
        public double CrowdLevel { get; set; }

        /// <summary>累计处理帧数</summary>
        public long FrameCount { get; set; }

        /// <summary>最近每秒处理帧数（抽样后的检测 FPS）</summary>
        public double Fps { get; set; }

        /// <summary>指标生成时间戳（毫秒）</summary>
        public long Timestamp { get; set; }
    }

    /// <summary>坐标点（归一化 0~1，供虚拟线 / ROI 配置使用）</summary>
    public class NormPoint
    {
        public double X { get; set; }
        public double Y { get; set; }

        public NormPoint() { }

        public NormPoint(double x, double y)
        {
            X = x;
            Y = y;
        }
    }

    /// <summary>计数区域配置：虚拟线 + ROI 多边形（归一化坐标，可画可不画）。</summary>
    public class CountingZone
    {
        /// <summary>是否启用虚拟线计数</summary>
        public bool EnableLine { get; set; }

        /// <summary>虚拟线起点 A（画线方向 A→B 的左侧为正向侧）</summary>
        public NormPoint LineStart { get; set; }

        /// <summary>虚拟线终点 B</summary>
        public NormPoint LineEnd { get; set; }

        /// <summary>是否启用 ROI 区域计数</summary>
        public bool EnableRegion { get; set; }

        /// <summary>ROI 多边形顶点（归一化 0~1）</summary>
        public List<NormPoint> Region { get; set; }
    }

    /// <summary>识别任务配置。</summary>
    public class VisionTaskConfig
    {
        /// <summary>媒体流地址（HTTP-FLV / RTSP / 本地文件，供 OpenCvSharp.VideoCapture 读取）</summary>
        public string Url { get; set; }

        /// <summary>抽样间隔：每 N 帧做一次检测（默认 2）</summary>
        public int SampleEvery { get; set; } = 2;

        /// <summary>是否绘制叠加（检测框 / 轨迹 / 线 / 区域）到快照</summary>
        public bool DrawOverlay { get; set; } = true;

        /// <summary>快照 JPEG 质量（1~100，默认 80）</summary>
        public int JpegQuality { get; set; } = 80;

        /// <summary>跟踪目标丢失多少帧后回收（默认 30）</summary>
        public int MaxLostFrames { get; set; } = 30;

        /// <summary>断流自动重连尝试次数（默认 5，0=不重连）</summary>
        public int ReconnectAttempts { get; set; } = 5;

        /// <summary>穿越防抖窗口（毫秒）：同一目标在此窗口内不重复计数（默认 1500）</summary>
        public long AntiFlickerMs { get; set; } = 1500;

        /// <summary>计数区域配置（虚拟线 / ROI，可为 null）</summary>
        public CountingZone Zone { get; set; }

        /// <summary>检测选项</summary>
        public DetectionOptions Detection { get; set; }
    }
}
