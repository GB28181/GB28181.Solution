using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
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
    /// </summary>
    public class YoloOnnxDetector : IDisposable
    {
        private readonly DetectionOptions _options;
        private readonly InferenceSession _session;
        private readonly int _inputSize;
        private readonly string[] _classNames;
        private readonly HashSet<int> _classFilter;
        private readonly float _padValue = 114f;

        /// <summary>模型是否已加载</summary>
        public bool IsLoaded { get; private set; }

        public YoloOnnxDetector(DetectionOptions options = null)
        {
            _options = options ?? new DetectionOptions();
            _inputSize = _options.InputSize > 0 ? _options.InputSize : 640;
            _classNames = _options.ClassNames != null && _options.ClassNames.Count > 0
                ? _options.ClassNames.ToArray()
                : CocoNames.Classes;
            _classFilter = _options.ClassFilter != null && _options.ClassFilter.Count > 0
                ? new HashSet<int>(_options.ClassFilter)
                : null;

            string modelPath = ResolveModelPath(_options.ModelPath);
            var sessionOptions = new SessionOptions();
            if (_options.UseGpu)
            {
                sessionOptions.AppendExecutionProvider_CUDA(0);
            }
            sessionOptions.AppendExecutionProvider_CPU();
            if (_options.ThreadCount > 0)
            {
                sessionOptions.IntraOpNumThreads = _options.ThreadCount;
            }
            _session = new InferenceSession(modelPath, sessionOptions);
            IsLoaded = true;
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

        /// <summary>
        /// 单帧检测。
        /// </summary>
        /// <param name="bgr">BGR 图像（OpenCvSharp Mat）</param>
        /// <returns>检测目标列表（原始图像像素坐标，按置信度降序）</returns>
        public List<DetectionBox> Detect(Mat bgr)
        {
            if (bgr == null || bgr.Empty())
            {
                return new List<DetectionBox>();
            }

            // 1) letterbox 预处理 + 转 RGB
            float scale;
            int padX, padY;
            using (Mat letter = LetterBox(bgr, out scale, out padX, out padY))
            {
                float[] input = MatToRgbChw(letter);

                // 2) 推理
                var tensor = new DenseTensor<float>(input, new[] { 1, 3, _inputSize, _inputSize });
                var inputs = new List<NamedOnnxValue>
                {
                    NamedOnnxValue.CreateFromTensor(_session.InputNames[0], tensor)
                };

                List<DetectionBox> boxes = null;
                using (var results = _session.Run(inputs))
                {
                    boxes = ParseOutput(results, scale, padX, padY);
                }
                return boxes;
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
                    new Scalar(_padValue, _padValue, _padValue));
                resized.CopyTo(canvas[new Rect(padX, padY, nw, nh)]);
                return canvas;
            }
        }

        /// <summary>连续 BGR 内存 → 归一化 RGB CHW float 数组（供 ONNX 输入）。</summary>
        private float[] MatToRgbChw(Mat bgr)
        {
            int area = _inputSize * _inputSize;
            byte[] data = new byte[area * 3];
            Marshal.Copy(bgr.Data, data, 0, data.Length);

            float[] outArr = new float[3 * area];
            for (int i = 0; i < area; i++)
            {
                int off = i * 3;
                outArr[0 * area + i] = data[off + 2] / 255f;  // R
                outArr[1 * area + i] = data[off + 1] / 255f;  // G
                outArr[2 * area + i] = data[off + 0] / 255f;  // B
            }
            return outArr;
        }

        /// <summary>解析模型输出（兼容原始输出与端到端 NMS 两种格式）。</summary>
        private List<DetectionBox> ParseOutput(IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results,
            float scale, int padX, int padY)
        {
            var raw = new List<DetectionBox>();

            var output = results.First();
            var tensor = output.AsTensor<float>();
            if (tensor == null)
            {
                return raw;
            }

            var dims = tensor.Dimensions; // 如 (1,84,8400) / (1,8400,84) / (1,300,6)
            if (dims.Length < 2)
            {
                return raw;
            }

            int d1 = dims[1];
            int d2 = dims.Length > 2 ? dims[2] : -1;

            // 端到端 NMS 输出：(1, M, 6)，M ≤ 512
            if (dims.Length == 3 && d1 <= 512 && d2 == 6)
            {
                ParseEndToEnd(tensor, d1, scale, padX, padY, raw);
                return raw;
            }

            // 原始输出：(1, C, N)（属性在前，transposed）或 (1, N, C)（候选在前）
            bool transposed;
            if (d1 >= 4 && d2 >= 4)
            {
                // (1, 84, 8400)：第二维=属性数（84）较小 → transposed；(1, 8400, 84) → 非 transposed
                transposed = d1 <= d2;
            }
            else if (d2 >= 4)
            {
                transposed = false; // (1, N, C)
            }
            else
            {
                transposed = true;  // (1, C, N)
            }

            int numCandidates = transposed ? d2 : d1;
            int stride = transposed ? d1 : d2;
            int numClasses = stride - 4;
            if (numClasses <= 0 || numClasses > 1000)
            {
                return raw;
            }

            ParseRawOutput(tensor, transposed, numCandidates, stride, numClasses, scale, padX, padY, raw);
            return raw;
        }

        private void ParseEndToEnd(Tensor<float> tensor, int count, float scale, int padX, int padY,
            List<DetectionBox> raw)
        {
            var buf = tensor.ToArray();
            for (int i = 0; i < count; i++)
            {
                int off = i * 6;
                float x1 = buf[off + 0], y1 = buf[off + 1], x2 = buf[off + 2], y2 = buf[off + 3];
                float score = buf[off + 4];
                int cls = (int)buf[off + 5];
                if (score < _options.ConfidenceThreshold)
                {
                    continue;
                }
                if (_classFilter != null && !_classFilter.Contains(cls))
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

        private void ParseRawOutput(Tensor<float> tensor, bool transposed, int numCandidates, int stride,
            int numClasses, float scale, int padX, int padY, List<DetectionBox> raw)
        {
            var buf = tensor.ToArray();
            float confThreshold = _options.ConfidenceThreshold;

            for (int i = 0; i < numCandidates; i++)
            {
                float cx, cy, w, h;
                if (transposed)
                {
                    // (1, C, N)：连续内存按 [C][N] 排列，第 i 个候选的属性 c 位于 c*N + i
                    cx = buf[0 * numCandidates + i];
                    cy = buf[1 * numCandidates + i];
                    w = buf[2 * numCandidates + i];
                    h = buf[3 * numCandidates + i];
                }
                else
                {
                    // (1, N, C)：第 i 个候选的属性位于 i*C + c
                    int off = i * stride;
                    cx = buf[off + 0];
                    cy = buf[off + 1];
                    w = buf[off + 2];
                    h = buf[off + 3];
                }

                // 找最高分类别（从第 4 个属性开始）
                int bestClass = -1;
                float bestScore = 0;
                for (int c = 0; c < numClasses; c++)
                {
                    float s = transposed
                        ? buf[(4 + c) * numCandidates + i]
                        : buf[i * stride + 4 + c];
                    if (s > bestScore)
                    {
                        bestScore = s;
                        bestClass = c;
                    }
                }
                if (bestClass < 0 || bestScore < confThreshold)
                {
                    continue;
                }
                if (_classFilter != null && !_classFilter.Contains(bestClass))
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

        /// <summary>非极大值抑制（按置信度降序，IoU 高于阈值则抑制），返回过滤后的列表。</summary>
        public List<DetectionBox> Nms(List<DetectionBox> boxes)
        {
            if (boxes == null || boxes.Count <= 1)
            {
                return boxes ?? new List<DetectionBox>();
            }
            var sorted = boxes.OrderByDescending(b => b.Confidence).ToList();
            var kept = new List<DetectionBox>();
            foreach (var b in sorted)
            {
                bool suppressed = false;
                foreach (var k in kept)
                {
                    if (b.IoU(k) > _options.NmsIoUThreshold)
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
            _session?.Dispose();
        }
    }
}
