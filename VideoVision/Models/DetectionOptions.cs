using System.Collections.Generic;

namespace VideoVision.Models
{
    /// <summary>
    /// YOLO 检测配置。
    /// </summary>
    public class DetectionOptions
    {
        /// <summary>ONNX 模型文件路径；为空时自动查找运行目录 Models/yolov8n.onnx</summary>
        public string ModelPath { get; set; }

        /// <summary>输入边长（正方形 letterbox，默认 640）</summary>
        public int InputSize { get; set; } = 640;

        /// <summary>置信度阈值（默认 0.5）</summary>
        public float ConfidenceThreshold { get; set; } = 0.5f;

        /// <summary>NMS IoU 阈值（默认 0.45）</summary>
        public float NmsIoUThreshold { get; set; } = 0.45f;

        /// <summary>只保留的类别 ID 列表（COCO 0=person；为空则保留全部类别）</summary>
        public List<int> ClassFilter { get; set; }

        /// <summary>类别名列表（可选；为空时用内置 COCO 80 类名）</summary>
        public List<string> ClassNames { get; set; }

        /// <summary>CPU 推理线程数（0=ONNX Runtime 默认；多通道共享池时建议 2）</summary>
        public int ThreadCount { get; set; } = 2;

        /// <summary>共享推理池中该模型同时保留的独立 Session 数（默认 2；CPU 场景超过 2 通常无收益）</summary>
        public int SessionCount { get; set; } = 2;

        /// <summary>是否启用 CUDA GPU 推理（需安装 Microsoft.ML.OnnxRuntime.Gpu 包）</summary>
        public bool UseGpu { get; set; } = false;
    }
}
