using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VideoVision.Models;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace VideoVision.Detection
{
    /// <summary>
    /// YOLOv8 / YOLOv11 ONNX 检测器（COCO 80 类，默认只保留 person）。
    /// 兼容两种导出输出格式：
    ///   1. 标准 Ultralytics 导出（无 NMS）：输出 (1, 4+classes, N) 或 (1, N, 4+classes)，内部做 letterbox + NMS；
    ///   2. 端到端 NMS 导出：输出 (1, M, 6)，每行 [x1,y1,x2,y2,score,class]（letterbox 坐标系）。
    /// 坐标为原始图像像素坐标。
    ///
    /// 构造时会校验模型输入输出契约，不匹配立即抛异常（不能静默返回空结果冒充“没检测到”）；
    /// 输入张量按实例复用缓冲，避免每帧分配 5MB 级数组。
    /// </summary>
    public class YoloOnnxDetector : IDisposable
    {
        /// <summary>默认模型输入边长</summary>
        public const int DefaultInputSize = 640;

        private const float PadValue = 114f;
        private const float Inverse255 = 1f / 255f;

        private readonly DetectionOptions _modelOptions;
        private readonly InferenceSession _session;
        private readonly int _inputSize;
        private readonly string _inputName;
        private readonly string[] _classNames;
        private readonly ConcurrentBag<float[]> _inputBuffers = new ConcurrentBag<float[]>();
        private OutputContract _output;
        private bool _disposed;

        /// <summary>模型是否已加载</summary>
        public bool IsLoaded { get; private set; }

        /// <summary>模型文件绝对路径（池按此复用同一个检测器）</summary>
        public string ModelPath { get; }

        /// <summary>模型输入边长</summary>
        public int InputSize => _inputSize;

        /// <summary>输出契约描述（日志/诊断用；动态维度在首次推理后补齐）</summary>
        public string OutputContractText => _output == null ? "dynamic" : _output.ToString();

        public YoloOnnxDetector(DetectionOptions options = null)
        {
            _modelOptions = options ?? new DetectionOptions();
            _inputSize = _modelOptions.InputSize > 0 ? _modelOptions.InputSize : DefaultInputSize;
            _classNames = _modelOptions.ClassNames != null && _modelOptions.ClassNames.Count > 0
                ? _modelOptions.ClassNames.ToArray()
                : CocoNames.Classes;

            ModelPath = Path.GetFullPath(ResolveModelPath(_modelOptions.ModelPath));
            var sessionOptions = new SessionOptions();
            if (_modelOptions.ThreadCount > 0)
            {
                sessionOptions.IntraOpNumThreads = _modelOptions.ThreadCount;
                sessionOptions.InterOpNumThreads = 1;
            }
            if (_modelOptions.UseGpu)
            {
                AppendCudaOrThrow(sessionOptions);
            }
            sessionOptions.AppendExecutionProvider_CPU();

            _session = new InferenceSession(ModelPath, sessionOptions);
            try
            {
                _inputName = _session.InputNames.First();
                ValidateInputContract(_session.InputMetadata, _inputName);
                _output = ResolveOutputContract(_session.OutputMetadata.First().Value.Dimensions,
                    _session.OutputNames.First());
            }
            catch
            {
                _session.Dispose();
                throw;
            }
            IsLoaded = true;
        }

        private static void AppendCudaOrThrow(SessionOptions sessionOptions)
        {
            // 部署包默认只带 CPU 版 ORT：明确报错，避免构造出“看似成功但实际走 CPU”的假 GPU 配置
            try
            {
                sessionOptions.AppendExecutionProvider_CUDA(0);
            }
            catch (Exception ex)
            {
                throw new NotSupportedException(
                    "当前 ONNX Runtime 未包含 CUDA 执行提供程序，无法启用 GPU 推理；请改用 CPU 或部署 OnnxRuntime.Gpu 版本。", ex);
            }
        }

        private static string ResolveModelPath(string configured)
        {
            if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            {
                return configured;
            }
            // 运行目录下的默认位置（Server 部署时把 Models/yolov8n.onnx 拷到输出目录）
            string probe = Path.Combine(AppContext.BaseDirectory, "Models", "yolov8n.onnx");
            if (File.Exists(probe))
            {
                return probe;
            }
            throw new FileNotFoundException(
                "未找到 YOLO ONNX 模型文件（配置路径不存在，且运行目录 Models/yolov8n.onnx 也不存在）：" + configured);
        }

        private void ValidateInputContract(IReadOnlyDictionary<string, NodeMetadata> metadata, string name)
        {
            NodeMetadata meta;
            if (!metadata.TryGetValue(name, out meta) || meta == null)
            {
                throw new InvalidDataException("模型缺少输入节点：" + name);
            }
            int[] dims = meta.Dimensions;
            if (dims == null || dims.Length != 4)
            {
                throw new InvalidDataException("模型输入必须是 4 维 NCHW，实际为 [" + Describe(dims) + "]：" + ModelPath);
            }
            if (dims[1] != 3)
            {
                throw new InvalidDataException("模型输入通道必须为 3，实际为 " + dims[1] + "：" + ModelPath);
            }
            if (dims[0] != 1 && dims[0] != -1)
            {
                throw new InvalidDataException("模型输入 Batch 必须为 1 或动态，实际为 " + dims[0] + "：" + ModelPath);
            }
            if (dims[2] > 0 && dims[2] != _inputSize || dims[3] > 0 && dims[3] != _inputSize)
            {
                throw new InvalidDataException("模型输入尺寸为 [" + dims[2] + "," + dims[3] +
                    "]，与配置 InputSize=" + _inputSize + " 不一致：" + ModelPath);
            }
            if (meta.ElementDataType != TensorElementType.Float)
            {
                throw new InvalidDataException("模型输入必须是 float32，实际为 " + meta.ElementDataType + "：" + ModelPath);
            }
        }

        private OutputContract ResolveOutputContract(int[] dims, string outputName)
        {
            if (dims == null || dims.Length != 3)
            {
                throw new InvalidDataException("模型输出必须是 3 维，实际为 [" + Describe(dims) + "]：" + ModelPath);
            }
            if (dims[0] != 1 && dims[0] != -1)
            {
                throw new InvalidDataException("模型输出 Batch 必须为 1（固定或动态），实际为 " + dims[0] + "：" + ModelPath);
            }

            int d1 = dims[1], d2 = dims[2];
            // 动态维度（-1,-1,-1）留到首次推理时按实际张量再确定，其余情况启动即校验
            if (d1 <= 0 || d2 <= 0)
            {
                return null;
            }

            // 端到端 NMS 输出：(1, M, 6)，每行 [x1,y1,x2,y2,score,class]
            if (d2 == 6 && d1 <= 512)
            {
                return OutputContract.EndToEnd(outputName, d1);
            }

            // 原始输出：(1, C, N) 属性在前，或 (1, N, C) 候选在前
            int numClasses = Math.Min(d1, d2) - 4;
            if (numClasses <= 0 || numClasses > 1000)
            {
                throw new InvalidDataException("无法识别的 YOLO 输出结构 [" + Describe(dims) +
                    "]（既不是 (1,M,6) 端到端，也不是 (1,4+C,N) / (1,N,4+C) 原始输出）：" + ModelPath);
            }
            bool transposed = d1 <= d2;
            return OutputContract.Raw(outputName, transposed, transposed ? d2 : d1, transposed ? d1 : d2, numClasses);
        }

        private static string Describe(int[] dims)
        {
            return dims == null ? "null" : string.Join(",", dims);
        }

        /// <summary>
        /// 单帧检测（使用模型默认阈值）。
        /// </summary>
        /// <param name="bgr">BGR 图像（OpenCvSharp Mat）</param>
        public List<DetectionBox> Detect(Mat bgr)
        {
            return Detect(bgr, null);
        }

        /// <summary>
        /// 单帧检测：letterbox + 归一化 + 推理 + 解码，返回原图像素坐标（按置信度降序）。
        /// </summary>
        /// <param name="bgr">BGR 图像（OpenCvSharp Mat）</param>
        /// <param name="callOptions">本次调用的阈值/类别过滤（为空时用模型默认）</param>
        public List<DetectionBox> Detect(Mat bgr, DetectionOptions callOptions)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(YoloOnnxDetector));
            }
            if (bgr == null || bgr.Empty())
            {
                return new List<DetectionBox>();
            }

            DetectionOptions runtime = callOptions ?? _modelOptions;
            float confidence = runtime.ConfidenceThreshold;
            float nmsIoU = runtime.NmsIoUThreshold;
            HashSet<int> classFilter = runtime.ClassFilter != null && runtime.ClassFilter.Count > 0
                ? new HashSet<int>(runtime.ClassFilter)
                : null;

            float scale;
            int padX, padY;
            using (Mat letter = LetterBox(bgr, out scale, out padX, out padY))
            {
                float[] buffer = _inputBuffers.TryTake(out float[] cached) && cached.Length == 3 * _inputSize * _inputSize
                    ? cached
                    : new float[3 * _inputSize * _inputSize];
                List<DetectionBox> boxes;
                try
                {
                    FillRgbChw(letter, buffer, _inputSize);
                    var tensor = new DenseTensor<float>(buffer, new[] { 1, 3, _inputSize, _inputSize });
                    var inputs = new List<NamedOnnxValue>
                    {
                        NamedOnnxValue.CreateFromTensor(_inputName, tensor)
                    };
                    using (var results = _session.Run(inputs))
                    {
                        boxes = ParseOutput(results, scale, padX, padY, confidence, classFilter);
                    }
                }
                finally
                {
                    _inputBuffers.Add(buffer);
                }
                return Nms(boxes, nmsIoU);
            }
        }

        /// <summary>letterbox：等比缩放 + 灰边填充到正方形输入尺寸。</summary>
        private Mat LetterBox(Mat src, out float scale, out int padX, out int padY)
        {
            int w = src.Width, h = src.Height;
            scale = Math.Min((float)_inputSize / w, (float)_inputSize / h);
            int nw = Math.Max(1, (int)Math.Round(w * scale));
            int nh = Math.Max(1, (int)Math.Round(h * scale));
            padX = (_inputSize - nw) / 2;
            padY = (_inputSize - nh) / 2;

            using (var resized = new Mat())
            {
                Cv2.Resize(src, resized, new Size(nw, nh));
                var canvas = new Mat(_inputSize, _inputSize, MatType.CV_8UC3,
                    new Scalar(PadValue, PadValue, PadValue));
                resized.CopyTo(canvas[new Rect(padX, padY, nw, nh)]);
                return canvas;
            }
        }

        /// <summary>BGR 连续内存 → 归一化 RGB CHW（直接写入复用缓冲，不再产生中间 byte[]）。</summary>
        private static unsafe void FillRgbChw(Mat bgr, float[] target, int size)
        {
            int plane = size * size;
            long step = bgr.Step();
            byte* data = (byte*)bgr.Data;
            for (int y = 0; y < size; y++)
            {
                byte* row = data + y * step;
                int offset = y * size;
                for (int x = 0; x < size; x++)
                {
                    int p = offset + x;
                    int bgrIndex = x * 3;
                    target[p] = row[bgrIndex + 2] * Inverse255;          // R
                    target[plane + p] = row[bgrIndex + 1] * Inverse255;  // G
                    target[2 * plane + p] = row[bgrIndex] * Inverse255;  // B
                }
            }
        }

        /// <summary>解析模型输出（布局已在构造时校验，运行期结构变化直接报错）。</summary>
        private List<DetectionBox> ParseOutput(IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results,
            float scale, int padX, int padY, float confidence, HashSet<int> classFilter)
        {
            var raw = new List<DetectionBox>();
            var output = results.First();
            var tensor = output.AsTensor<float>();
            if (tensor == null)
            {
                throw new InvalidDataException("模型输出不是 float32 张量：" + ModelPath);
            }

            var dims = tensor.Dimensions.ToArray();
            if (_output == null)
            {
                _output = ResolveOutputContract(dims, output.Name);
            }
            _output.EnsureMatches(dims, ModelPath);

            var buffer = tensor.ToArray();
            if (_output.Kind == OutputKind.EndToEnd)
            {
                ParseEndToEnd(buffer, _output.NumCandidates, scale, padX, padY, confidence, classFilter, raw);
            }
            else
            {
                ParseRawOutput(buffer, _output.Transposed, _output.NumCandidates, _output.Stride,
                    _output.NumClasses, scale, padX, padY, confidence, classFilter, raw);
            }
            return raw;
        }

        private void ParseEndToEnd(float[] buffer, int count, float scale, int padX, int padY,
            float confidence, HashSet<int> classFilter, List<DetectionBox> raw)
        {
            for (int i = 0; i < count; i++)
            {
                int off = i * 6;
                float x1 = buffer[off + 0], y1 = buffer[off + 1], x2 = buffer[off + 2], y2 = buffer[off + 3];
                float score = buffer[off + 4];
                int cls = (int)buffer[off + 5];
                if (score < confidence)
                {
                    continue;
                }
                if (classFilter != null && !classFilter.Contains(cls))
                {
                    continue;
                }
                raw.Add(new DetectionBox
                {
                    X = (x1 - padX) / scale,
                    Y = (y1 - padY) / scale,
                    Width = (x2 - x1) / scale,
                    Height = (y2 - y1) / scale,
                    Confidence = score,
                    ClassId = cls,
                    ClassName = ClassNameOf(cls)
                });
            }
        }

        private void ParseRawOutput(float[] buffer, bool transposed, int numCandidates, int stride,
            int numClasses, float scale, int padX, int padY, float confidence, HashSet<int> classFilter,
            List<DetectionBox> raw)
        {
            for (int i = 0; i < numCandidates; i++)
            {
                float cx, cy, w, h;
                if (transposed)
                {
                    // (1, C, N)：连续内存按 [C][N] 排列，第 i 个候选的属性 c 位于 c*N + i
                    cx = buffer[0 * numCandidates + i];
                    cy = buffer[1 * numCandidates + i];
                    w = buffer[2 * numCandidates + i];
                    h = buffer[3 * numCandidates + i];
                }
                else
                {
                    // (1, N, C)：第 i 个候选的属性位于 i*C + c
                    int off = i * stride;
                    cx = buffer[off + 0];
                    cy = buffer[off + 1];
                    w = buffer[off + 2];
                    h = buffer[off + 3];
                }

                // 找最高分类别（从第 4 个属性开始）
                int bestClass = -1;
                float bestScore = 0;
                for (int c = 0; c < numClasses; c++)
                {
                    float s = transposed
                        ? buffer[(4 + c) * numCandidates + i]
                        : buffer[i * stride + 4 + c];
                    if (s > bestScore)
                    {
                        bestScore = s;
                        bestClass = c;
                    }
                }
                if (bestClass < 0 || bestScore < confidence)
                {
                    continue;
                }
                if (classFilter != null && !classFilter.Contains(bestClass))
                {
                    continue;
                }
                if (w <= 0 || h <= 0)
                {
                    continue;
                }

                // letterbox 逆映射 → 原图像素坐标
                float x = (cx - padX) / scale - w / (2f * scale);
                float y = (cy - padY) / scale - h / (2f * scale);
                float bw = w / scale;
                float bh = h / scale;

                raw.Add(new DetectionBox
                {
                    X = x,
                    Y = y,
                    Width = bw,
                    Height = bh,
                    Confidence = bestScore,
                    ClassId = bestClass,
                    ClassName = ClassNameOf(bestClass)
                });
            }
        }

        private string ClassNameOf(int classId)
        {
            return classId >= 0 && classId < _classNames.Length ? _classNames[classId] : ("class_" + classId);
        }

        /// <summary>非极大值抑制（使用模型默认 IoU 阈值）。</summary>
        public List<DetectionBox> Nms(List<DetectionBox> boxes)
        {
            return Nms(boxes, _modelOptions.NmsIoUThreshold);
        }

        /// <summary>非极大值抑制（按置信度降序，IoU 高于阈值则抑制）。</summary>
        public List<DetectionBox> Nms(List<DetectionBox> boxes, float iouThreshold)
        {
            if (boxes == null || boxes.Count <= 1)
            {
                return boxes ?? new List<DetectionBox>();
            }
            var sorted = boxes.OrderByDescending(b => b.Confidence).ToList();
            var kept = new List<DetectionBox>(sorted.Count);
            foreach (var b in sorted)
            {
                bool suppressed = false;
                foreach (var k in kept)
                {
                    if (b.IoU(k) > iouThreshold)
                    {
                        suppressed = true;
                        break;
                    }
                }
                if (!suppressed)
                {
                    kept.Add(b);
                }
            }
            return kept;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _session?.Dispose();
        }

        private enum OutputKind
        {
            /// <summary>(1, M, 6) 端到端</summary>
            EndToEnd,

            /// <summary>(1, 4+C, N) / (1, N, 4+C) 原始输出</summary>
            Raw
        }

        /// <summary>模型输出契约：构造时校验一次，后续每帧只按既定布局解码。</summary>
        private sealed class OutputContract
        {
            public OutputKind Kind { get; private set; }
            public string Name { get; private set; }
            public bool Transposed { get; private set; }
            public int NumCandidates { get; private set; }
            public int NumClasses { get; private set; }
            public int Stride { get; private set; }

            public static OutputContract EndToEnd(string name, int count)
            {
                return new OutputContract { Kind = OutputKind.EndToEnd, Name = name, NumCandidates = count };
            }

            public static OutputContract Raw(string name, bool transposed, int candidates, int stride, int classes)
            {
                return new OutputContract
                {
                    Kind = OutputKind.Raw,
                    Name = name,
                    Transposed = transposed,
                    NumCandidates = candidates,
                    NumClasses = classes,
                    Stride = stride
                };
            }

            public void EnsureMatches(int[] dims, string modelPath)
            {
                if (dims == null || dims.Length != 3 || dims[0] != 1)
                {
                    throw new InvalidDataException("模型输出结构已变化，期望 [1," + NumCandidates + "," +
                        (Kind == OutputKind.EndToEnd ? 6 : Stride) + "]，实际为 [" + Describe(dims) + "]：" + modelPath);
                }
                if (Kind == OutputKind.EndToEnd)
                {
                    if (dims[1] != NumCandidates || dims[2] != 6)
                    {
                        throw new InvalidDataException("端到端输出结构已变化，期望 [1," + NumCandidates + ",6]，实际为 [" +
                            Describe(dims) + "]：" + modelPath);
                    }
                }
                else if (Transposed ? (dims[1] != Stride || dims[2] != NumCandidates)
                                    : (dims[1] != NumCandidates || dims[2] != Stride))
                {
                    throw new InvalidDataException("原始输出结构已变化，期望 [1," +
                        (Transposed ? Stride + "," + NumCandidates : NumCandidates + "," + Stride) +
                        "]，实际为 [" + Describe(dims) + "]：" + modelPath);
                }
            }

            public override string ToString()
            {
                return Kind == OutputKind.EndToEnd
                    ? "end-to-end [1," + NumCandidates + ",6]"
                    : "raw [1," + (Transposed ? Stride + "," + NumCandidates : NumCandidates + "," + Stride) + "]";
            }
        }
    }
}
