using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace VideoVision.Ocr
{
    /// <summary>一行 OCR 结果（原图像素坐标）。</summary>
    public sealed class OcrLine
    {
        public string Text { get; set; }
        public float Score { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
    }

    /// <summary>
    /// 本地文字识别引擎（PaddleOCR PP-OCRv4 mobile 的 ONNX 版本）。
    /// DB 文本检测 + CTC 序列识别，全部在进程内用 OpenCV + ONNXRuntime 完成，
    /// 不调用任何云端接口，因此没有调用成本，适合作为「本地优先」的识别引擎。
    ///
    /// 模型文件（随发布产物放在 Models/ocr/）：
    ///   ch_PP-OCRv4_det_mobile.onnx / ch_PP-OCRv4_rec_mobile.onnx / ppocr_keys_v1.txt
    /// 缺少模型时 IsAvailable=false，由调用方回退到大模型。
    /// </summary>
    public static class PaddleOcrEngine
    {
        private const int DetLimitSide = 960;
        private const int RecHeight = 48;
        private const int RecMaxWidth = 960;
        private const float DetBinaryThreshold = 0.3f;
        private const float DetBoxThreshold = 0.5f;
        private const float DetUnclipRatio = 1.6f;

        private static readonly object _lock = new object();
        private static InferenceSession _det;
        private static InferenceSession _rec;
        private static string[] _chars;
        private static bool _initTried;
        private static string _initError;

        /// <summary>模型目录：运行目录/Models/ocr。</summary>
        public static string ModelDir
        {
            get { return Path.Combine(AppContext.BaseDirectory, "Models", "ocr"); }
        }

        /// <summary>本地 OCR 是否可用（模型文件齐全且加载成功）。</summary>
        public static bool IsAvailable
        {
            get
            {
                EnsureInit();
                return _det != null && _rec != null && _chars != null;
            }
        }

        /// <summary>加载失败原因（可用时为空）。</summary>
        public static string UnavailableReason
        {
            get
            {
                EnsureInit();
                return IsAvailable ? null : (_initError ?? "本地 OCR 模型未安装");
            }
        }

        private static void EnsureInit()
        {
            if (_initTried)
            {
                return;
            }
            lock (_lock)
            {
                if (_initTried)
                {
                    return;
                }
                _initTried = true;
                try
                {
                    string det = Path.Combine(ModelDir, "ch_PP-OCRv4_det_mobile.onnx");
                    string rec = Path.Combine(ModelDir, "ch_PP-OCRv4_rec_mobile.onnx");
                    string dict = Path.Combine(ModelDir, "ppocr_keys_v1.txt");
                    if (!File.Exists(det) || !File.Exists(rec) || !File.Exists(dict))
                    {
                        _initError = "缺少本地 OCR 模型文件（Models/ocr）";
                        return;
                    }
                    var opt = new SessionOptions();
                    opt.AppendExecutionProvider_CPU();
                    opt.IntraOpNumThreads = Math.Max(1, Math.Min(4, Environment.ProcessorCount));
                    _det = new InferenceSession(det, opt);
                    _rec = new InferenceSession(rec, opt);
                    // 字典：第 0 位为 CTC blank，字典后追加空格（与 PaddleOCR 字符表一致）
                    var list = File.ReadAllLines(dict).ToList();
                    list.Insert(0, "");
                    list.Add(" ");
                    _chars = list.ToArray();
                }
                catch (Exception ex)
                {
                    _initError = ex.Message;
                    _det = null;
                    _rec = null;
                    _chars = null;
                }
            }
        }

        /// <summary>识别整幅图像中的文字行，按从上到下、从左到右排序。</summary>
        /// <param name="limitSide">检测阶段最长边（越大越能检出小字，但耗时增加）</param>
        public static List<OcrLine> Recognize(Mat bgr, int limitSide = DetLimitSide)
        {
            var lines = new List<OcrLine>();
            if (bgr == null || bgr.Empty() || !IsAvailable)
            {
                return lines;
            }

            // 1) 文本检测
            var boxes = Detect(bgr, Math.Max(320, limitSide));
            if (boxes.Count == 0)
            {
                return lines;
            }

            // 2) 逐框识别
            foreach (var rect in boxes)
            {
                OcrLine line = RecognizeBox(bgr, rect);
                if (line != null && !string.IsNullOrWhiteSpace(line.Text))
                {
                    lines.Add(line);
                }
            }

            // 3) 阅读顺序：同一行内按 x 排，不同行按 y 排（按行高聚类，容忍轻微倾斜）
            lines.Sort((a, b) =>
            {
                int ay = a.Y + a.Height / 2, by = b.Y + b.Height / 2;
                int tol = Math.Max(8, Math.Min(a.Height, b.Height) / 2);
                if (Math.Abs(ay - by) > tol)
                {
                    return ay.CompareTo(by);
                }
                return a.X.CompareTo(b.X);
            });
            return lines;
        }

        /* ============================================================
         * DB 文本检测
         * ============================================================ */

        private static List<Rect> Detect(Mat src, int limitSide)
        {
            var boxes = new List<Rect>();
            int h = src.Height, w = src.Width;

            // 等比缩放到最长边 limitSide，并保证宽高是 32 的倍数（DB 下采样要求）
            float ratio = Math.Min(1f, (float)limitSide / Math.Max(h, w));
            int rh = Math.Max(32, (int)Math.Round(h * ratio / 32f) * 32);
            int rw = Math.Max(32, (int)Math.Round(w * ratio / 32f) * 32);

            float[] input;
            using (var resized = new Mat())
            {
                Cv2.Resize(src, resized, new Size(rw, rh));
                input = ToChwNormalized(resized, rh, rw,
                    new[] { 0.485f, 0.456f, 0.406f }, new[] { 0.229f, 0.224f, 0.225f });
            }

            float[] map;
            int mh, mw;
            string detInput = _det.InputNames[0];
            var tensor = new DenseTensor<float>(input, new[] { 1, 3, rh, rw });
            using (var results = _det.Run(new[] { NamedOnnxValue.CreateFromTensor(detInput, tensor) }))
            {
                var outTensor = results.First().AsTensor<float>();
                var dims = outTensor.Dimensions;
                if (dims.Length != 4)
                {
                    return boxes;
                }
                mh = dims[2];
                mw = dims[3];
                map = outTensor.ToArray();
            }
            if (mh <= 0 || mw <= 0 || map.Length < mh * mw)
            {
                return boxes;
            }

            // 部分导出版本输出 logits，先转成概率
            float min = float.MaxValue, max = float.MinValue;
            for (int i = 0; i < mh * mw; i++)
            {
                if (map[i] < min) { min = map[i]; }
                if (map[i] > max) { max = map[i]; }
            }
            bool needSigmoid = min < -0.01f || max > 1.01f;

            byte[] maskBytes = new byte[mh * mw];
            for (int i = 0; i < mh * mw; i++)
            {
                float v = map[i];
                if (needSigmoid)
                {
                    v = 1f / (1f + (float)Math.Exp(-v));
                }
                maskBytes[i] = v >= DetBinaryThreshold ? (byte)255 : (byte)0;
            }

            // 概率图坐标 → 原图坐标的缩放系数
            float sx = (float)w / mw;
            float sy = (float)h / mh;

            using (var mask = new Mat(mh, mw, MatType.CV_8UC1, Scalar.Black))
            {
                mask.SetArray(maskBytes);
                Cv2.FindContours(mask, out Point[][] contours, out _,
                    RetrievalModes.List, ContourApproximationModes.ApproxSimple);

                foreach (var contour in contours)
                {
                    Rect rect = Cv2.BoundingRect(contour);
                    if (rect.Width < 8 || rect.Height < 8)
                    {
                        continue;
                    }
                    // 框内平均概率作为置信度
                    double sum = 0;
                    int count = 0;
                    for (int y = rect.Y; y < rect.Bottom && y < mh; y++)
                    {
                        for (int x = rect.X; x < rect.Right && x < mw; x++)
                        {
                            sum += maskBytes[y * mw + x] > 0 ? 1 : 0;
                            count++;
                        }
                    }
                    if (count == 0 || sum / count < DetBoxThreshold)
                    {
                        continue;
                    }

                    // unclip：按面积/周长外扩，把字符外沿包进来
                    int perimeter = 2 * (rect.Width + rect.Height);
                    float distance = DetUnclipRatio * (rect.Width * rect.Height) / Math.Max(1, perimeter);
                    Rect expanded = Expand(rect, distance);

                    // 映射回原图
                    var origin = new Rect(
                        Clamp((int)Math.Floor(expanded.X * sx), 0, w - 1),
                        Clamp((int)Math.Floor(expanded.Y * sy), 0, h - 1),
                        Clamp((int)Math.Ceiling(expanded.Width * sx), 1, w),
                        Clamp((int)Math.Ceiling(expanded.Height * sy), 1, h));
                    origin.Width = Math.Min(origin.Width, w - origin.X);
                    origin.Height = Math.Min(origin.Height, h - origin.Y);
                    if (origin.Width >= 8 && origin.Height >= 8)
                    {
                        boxes.Add(origin);
                    }
                }
            }

            // 近似去重（同一文字被检成多个框时保留面积大的）
            return boxes
                .OrderByDescending(b => b.Width * b.Height)
                .Aggregate(new List<Rect>(), (acc, b) =>
                {
                    if (!acc.Any(k => IoU(k, b) > 0.6))
                    {
                        acc.Add(b);
                    }
                    return acc;
                });
        }

        private static Rect Expand(Rect rect, float distance)
        {
            int d = (int)Math.Round(distance);
            return new Rect(rect.X - d, rect.Y - d, rect.Width + 2 * d, rect.Height + 2 * d);
        }

        private static double IoU(Rect a, Rect b)
        {
            int x1 = Math.Max(a.X, b.X), y1 = Math.Max(a.Y, b.Y);
            int x2 = Math.Min(a.Right, b.Right), y2 = Math.Min(a.Bottom, b.Bottom);
            if (x2 <= x1 || y2 <= y1)
            {
                return 0;
            }
            double inter = (x2 - x1) * (y2 - y1);
            return inter / (a.Width * a.Height + b.Width * b.Height - inter);
        }

        private static int Clamp(int v, int min, int max)
        {
            if (v < min) { return min; }
            return v > max ? max : v;
        }

        /* ============================================================
         * CTC 文本识别
         * ============================================================ */

        private static OcrLine RecognizeBox(Mat src, Rect rect)
        {
            using (var crop = new Mat(src, rect).Clone())
            {
                if (crop.Empty())
                {
                    return null;
                }
                int rw = (int)Math.Round((double)crop.Width * RecHeight / crop.Height);
                rw = Clamp(rw, 16, RecMaxWidth);
                int rw32 = Math.Max(32, (int)Math.Ceiling(rw / 32f) * 32);

                float[] input;
                using (var canvas = new Mat(RecHeight, rw32, MatType.CV_8UC3, Scalar.Black))
                using (var resized = new Mat())
                {
                    Cv2.Resize(crop, resized, new Size(rw, RecHeight));
                    resized.CopyTo(canvas[new Rect(0, 0, rw, RecHeight)]);
                    input = ToChwNormalized(canvas, RecHeight, rw32,
                        new[] { 0.5f, 0.5f, 0.5f }, new[] { 0.5f, 0.5f, 0.5f });
                }

                float[] probs;
                int steps, classes;
                string recInput = _rec.InputNames[0];
                var tensor = new DenseTensor<float>(input, new[] { 1, 3, RecHeight, rw32 });
                using (var results = _rec.Run(new[] { NamedOnnxValue.CreateFromTensor(recInput, tensor) }))
                {
                    var outTensor = results.First().AsTensor<float>();
                    var dims = outTensor.Dimensions;
                    if (dims.Length != 3)
                    {
                        return null;
                    }
                    steps = dims[1];
                    classes = dims[2];
                    probs = outTensor.ToArray();
                }

                var sb = new System.Text.StringBuilder();
                double scoreSum = 0;
                int scoreCount = 0;
                int prev = -1;
                for (int t = 0; t < steps; t++)
                {
                    int off = t * classes;
                    int best = 0;
                    float bestProb = probs[off];
                    for (int c = 1; c < classes; c++)
                    {
                        float p = probs[off + c];
                        if (p > bestProb)
                        {
                            bestProb = p;
                            best = c;
                        }
                    }
                    if (best != 0 && best != prev)
                    {
                        string ch = CharOf(best);
                        if (ch != null)
                        {
                            sb.Append(ch);
                            scoreSum += bestProb;
                            scoreCount++;
                        }
                    }
                    prev = best;
                }
                string text = sb.ToString().Trim();
                if (text.Length == 0)
                {
                    return null;
                }
                return new OcrLine
                {
                    Text = text,
                    Score = scoreCount > 0 ? (float)Math.Round(scoreSum / scoreCount, 4) : 0,
                    X = rect.X,
                    Y = rect.Y,
                    Width = rect.Width,
                    Height = rect.Height
                };
            }
        }

        private static string CharOf(int index)
        {
            // _chars[0] 是 CTC blank，字典从 1 开始，末尾补空格
            if (_chars == null || index <= 0 || index >= _chars.Length)
            {
                return null;
            }
            return _chars[index];
        }

        /* ============================================================
         * 图像预处理
         * ============================================================ */

        /// <summary>BGR Mat → RGB CHW 归一化 float 数组。</summary>
        private static float[] ToChwNormalized(Mat bgr, int height, int width, float[] mean, float[] std)
        {
            int area = height * width;
            var bytes = new byte[area * 3];
            using (var rgb = new Mat())
            {
                Cv2.CvtColor(bgr, rgb, ColorConversionCodes.BGR2RGB);
                if (rgb.IsContinuous())
                {
                    Marshal.Copy(rgb.Data, bytes, 0, bytes.Length);
                }
                else
                {
                    for (int y = 0; y < height; y++)
                    {
                        Marshal.Copy(rgb.Ptr(y), bytes, y * width * 3, width * 3);
                    }
                }
            }

            var arr = new float[3 * area];
            for (int i = 0; i < area; i++)
            {
                int off = i * 3;
                arr[i] = (bytes[off] / 255f - mean[0]) / std[0];
                arr[area + i] = (bytes[off + 1] / 255f - mean[1]) / std[1];
                arr[2 * area + i] = (bytes[off + 2] / 255f - mean[2]) / std[2];
            }
            return arr;
        }
    }
}
