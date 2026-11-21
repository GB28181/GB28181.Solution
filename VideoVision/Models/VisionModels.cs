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

    /// <summary>业务事件类型（区域/越线规则触发）。</summary>
    public enum VisionEventKind
    {
        /// <summary>目标稳定进入区域</summary>
        Entered = 0,

        /// <summary>目标离开区域（含丢失超时补发）</summary>
        Exited = 1,

        /// <summary>目标在区域内停留达到阈值</summary>
        Dwell = 2,

        /// <summary>目标穿越虚拟线</summary>
        LineCrossed = 3
    }

    /// <summary>
    /// 一条业务事件：由事件引擎按跟踪 ID 产生，可直接对接告警、推送与落库。
    /// 坐标为源图像素，时间为毫秒时间戳。
    /// </summary>
    public class VisionEvent
    {
        /// <summary>数据库自增 id（0=尚未落库，内存环事件无该值）</summary>
        public long Id { get; set; }

        /// <summary>是否有联动截图（落库查询结果带出）</summary>
        public bool HasSnapshot { get; set; }

        /// <summary>通道编码（任务标识）</summary>
        public string DeviceId { get; set; }

        /// <summary>事件类型</summary>
        public VisionEventKind Kind { get; set; }

        /// <summary>规则标识（区域 / 虚拟线）</summary>
        public string RuleId { get; set; }

        /// <summary>规则类型：region / line</summary>
        public string RuleType { get; set; }

        /// <summary>跟踪 ID（由 ByteTrackLite 分配，跨帧稳定）</summary>
        public int TrackId { get; set; }

        /// <summary>目标类别 ID 与名称</summary>
        public int ClassId { get; set; }
        public string ClassName { get; set; }

        /// <summary>事件时间（毫秒时间戳）</summary>
        public long TimestampMs { get; set; }

        /// <summary>产生事件时的处理帧序号</summary>
        public long FrameIndex { get; set; }

        /// <summary>事件位置（源图像素，通常为目标中心点）</summary>
        public double X { get; set; }
        public double Y { get; set; }

        /// <summary>已停留时长（毫秒，Exited/Dwell 有意义）</summary>
        public long InsideMs { get; set; }

        /// <summary>该规则该类型事件的累计次数</summary>
        public int Count { get; set; }

        /// <summary>越线方向：In / Out（仅 LineCrossed）</summary>
        public string Direction { get; set; }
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

        /// <summary>虚拟线标识（写进事件，缺省 line）</summary>
        public string LineId { get; set; }

        /// <summary>虚拟线名称（展示用，缺省 警戒线）</summary>
        public string LineName { get; set; }

        /// <summary>虚拟线起点 A（画线方向 A→B 的左侧为正向侧）</summary>
        public NormPoint LineStart { get; set; }

        /// <summary>虚拟线终点 B</summary>
        public NormPoint LineEnd { get; set; }

        /// <summary>是否启用 ROI 区域计数</summary>
        public bool EnableRegion { get; set; }

        /// <summary>区域标识（写进事件，缺省 region）</summary>
        public string RegionId { get; set; }

        /// <summary>区域名称（展示用，缺省 检测区域）</summary>
        public string RegionName { get; set; }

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

        /// <summary>跟踪目标丢失多少帧后回收（默认 30；0 表示不按帧回收）</summary>
        public int MaxLostFrames { get; set; } = 30;

        /// <summary>跟踪目标丢失多长时间后回收并补发 Exited（毫秒，默认 2000）</summary>
        public long MissingTrackTimeoutMs { get; set; } = 2000;

        /// <summary>断流自动重连尝试次数（默认 5，0=不重连）</summary>
        public int ReconnectAttempts { get; set; } = 5;

        /// <summary>穿越防抖窗口（毫秒）：同一目标在此窗口内不重复计数（默认 1500）</summary>
        public long AntiFlickerMs { get; set; } = 1500;

        /// <summary>区域进入/离开的稳定时长（毫秒，默认 500）</summary>
        public long DebounceMs { get; set; } = 500;

        /// <summary>区域进入/离开所需的最少连续观测次数（默认 2）</summary>
        public int MinStableObservations { get; set; } = 2;

        /// <summary>区域内停留多久触发 Dwell 事件（毫秒，默认 5000；0 表示不产生）</summary>
        public long DwellMs { get; set; } = 5000;

        /// <summary>同一目标、同一规则、同一事件的冷却时间（毫秒，默认 3000）</summary>
        public long EventCooldownMs { get; set; } = 3000;

        /// <summary>离开判定使用的边界滞回距离（源图像素，默认 8；0 表示关闭）</summary>
        public float HysteresisPixels { get; set; } = 8f;

        /// <summary>叠加快照的渲染间隔（毫秒，默认 200；检测线程不再等待绘图与 JPEG 编码）</summary>
        public int OverlayIntervalMs { get; set; } = 200;

        /// <summary>计数区域配置（虚拟线 / ROI，可为 null）</summary>
        public CountingZone Zone { get; set; }

        /// <summary>检测选项</summary>
        public DetectionOptions Detection { get; set; }
    }
}
