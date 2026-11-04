using System.Collections.Generic;

namespace VideoVision.Models
{
    /// <summary>
    /// 第三方视觉大模型配置（OpenAI 兼容协议）。
    /// 一套配置可对接任意 OpenAI 兼容端点：阿里百炼（qwen-vl）、智谱 GLM-4V、百度千帆、本地 Ollama 等。
    /// </summary>
    public class VisionLlmConfig
    {
        /// <summary>配置 ID（保存时生成）</summary>
        public string Id { get; set; }

        /// <summary>配置名称（如「通义千问 VL」）</summary>
        public string Name { get; set; }

        /// <summary>API 基址（如 https://dashscope.aliyuncs.com/compatible-mode/v1）</summary>
        public string BaseUrl { get; set; }

        /// <summary>API Key（可为空，本地 Ollama 等不需要）</summary>
        public string ApiKey { get; set; }

        /// <summary>模型名（如 qwen-vl-max / glm-4v / llava）</summary>
        public string Model { get; set; }

        /// <summary>系统提示词（引导模型输出结构，默认给一段中文指令）</summary>
        public string SystemPrompt { get; set; }

        /// <summary>请求超时秒数（默认 60）</summary>
        public int TimeoutSec { get; set; } = 60;

        /// <summary>是否启用</summary>
        public bool Enabled { get; set; } = true;
    }

    /// <summary>一次大模型识别的结果。</summary>
    public class VisionLlmResult
    {
        /// <summary>所用配置 ID</summary>
        public string ConfigId { get; set; }

        /// <summary>配置名称</summary>
        public string ConfigName { get; set; }

        /// <summary>模型名</summary>
        public string Model { get; set; }

        /// <summary>模型返回内容（文本/JSON）</summary>
        public string Content { get; set; }

        /// <summary>是否成功</summary>
        public bool Success { get; set; }

        /// <summary>失败原因（Success=false 时）</summary>
        public string Error { get; set; }

        /// <summary>耗时（毫秒）</summary>
        public long CostMs { get; set; }

        /// <summary>时间戳（毫秒）</summary>
        public long TimestampMs { get; set; }

        /// <summary>识别所用帧快照（JPEG，可为 null）</summary>
        public byte[] SnapshotJpeg { get; set; }
    }

    /// <summary>
    /// 图像识别整体配置（持久化到 Server/Config/vision.json）。
    /// </summary>
    public class VisionSettings
    {
        /// <summary>OpenCV 检测默认参数</summary>
        public VisionDetectionSettings Detection { get; set; } = new VisionDetectionSettings();

        /// <summary>第三方大模型配置列表</summary>
        public List<VisionLlmConfig> LlmConfigs { get; set; } = new List<VisionLlmConfig>();
    }

    /// <summary>OpenCV 检测默认参数（页面可覆盖）。</summary>
    public class VisionDetectionSettings
    {
        /// <summary>置信度阈值（默认 0.5）</summary>
        public float Confidence { get; set; } = 0.5f;

        /// <summary>NMS IoU 阈值（默认 0.45）</summary>
        public float NmsIoU { get; set; } = 0.45f;

        /// <summary>输入边长（默认 640）</summary>
        public int InputSize { get; set; } = 640;

        /// <summary>抽样间隔：每 N 帧检测一次（默认 2）</summary>
        public int SampleEvery { get; set; } = 2;

        /// <summary>只保留的类别（默认 [0] person）</summary>
        public List<int> ClassFilter { get; set; } = new List<int> { 0 };

        /// <summary>ONNX 模型路径（空=使用运行目录 Models/yolov8n.onnx）</summary>
        public string ModelPath { get; set; }
    }
}
