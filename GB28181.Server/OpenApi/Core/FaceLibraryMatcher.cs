using System;
using System.Collections.Generic;
using System.Linq;
using GB28181.Logger4Net;
using GB28181.Server.Data;
using OpenCvSharp;
using OpenCvSharp.Face;
using VideoVision.Detection;

namespace GB28181.Server.OpenApi.Core
{
    /// <summary>单张人脸的比对结果（未匹配时 Matched=false，人名为空）。</summary>
    internal sealed class FaceMatchResult
    {
        /// <summary>对应入参人脸框下标</summary>
        public int Index { get; set; }
        public long PersonId { get; set; }
        public string Name { get; set; } = "";
        public string Code { get; set; } = "";
        public string Department { get; set; } = "";
        /// <summary>比对距离（越小越像；未匹配也返回，便于排查）</summary>
        public double Distance { get; set; }
        /// <summary>相似度 0~100（距离换算，仅用于展示）</summary>
        public double Similarity { get; set; }
        public bool Matched { get; set; }
    }

    /// <summary>
    /// 人脸库比对：登记时截取归一化人脸特征片（灰度 160×160 + 直方图均衡），
    /// 识别时用 OpenCV LBPH 做 1:N 比对；库内只有 1 人时退化为模板相关性比对。
    /// LBPH 距离阈值 70：同一人通常 &lt;40，不同人通常 &gt;90。
    /// </summary>
    internal static class FaceLibraryMatcher
    {
        private const int ChipSize = 160;
        private const double LbphThreshold = 70.0;
        private const double TemplateThreshold = 0.50;

        private static readonly object _lock = new object();
        private static LBPHFaceRecognizer _model;
        private static string _modelSignature = "";
        private static Dictionary<int, FaceChipSample> _labels = new Dictionary<int, FaceChipSample>();
        private static readonly ILog logger = LogManager.GetLogger("RpcServer");

        /// <summary>登记照片 → 归一化特征片（JPEG）。未检测到人脸时返回 null 并给出 error。</summary>
        internal static byte[] Enroll(byte[] jpeg, out string error)
        {
            error = null;
            if (jpeg == null || jpeg.Length == 0)
            {
                error = "照片为空";
                return null;
            }
            using (var mat = Cv2.ImDecode(jpeg, ImreadModes.Color))
            {
                if (mat == null || mat.Empty())
                {
                    error = "图片解码失败（仅支持 jpg/png）";
                    return null;
                }
                List<FaceBox> faces = FaceHaarDetector.Detect(mat);
                if (faces == null || faces.Count == 0)
                {
                    error = "未检测到人脸，请上传清晰的正面照片";
                    return null;
                }
                // 取面积最大的脸作为登记特征
                FaceBox box = faces.OrderByDescending(f => f.Width * f.Height).First();
                using (Mat chip = ExtractChip(mat, box))
                {
                    return chip.ToBytes(".jpg", new[] { (int)ImwriteFlags.JpegQuality, 92 });
                }
            }
        }

        /// <summary>对画面中的每张人脸做 1:N 比对；人脸库为空时返回空列表。</summary>
        internal static List<FaceMatchResult> Match(Mat image, IReadOnlyList<FaceBox> boxes)
        {
            var results = new List<FaceMatchResult>();
            if (image == null || image.Empty() || boxes == null || boxes.Count == 0) { return results; }

            lock (_lock)
            {
                List<FaceChipSample> samples;
                try
                {
                    samples = FaceRepository.LoadChips();
                }
                catch (Exception ex)
                {
                    logger.Warn("人脸库加载失败: " + ex.Message);
                    return results;
                }
                if (samples.Count == 0) { return results; }

                EnsureModel(samples);

                for (int i = 0; i < boxes.Count; i++)
                {
                    FaceBox box = boxes[i];
                    if (box == null) { continue; }
                    using (Mat chip = ExtractChip(image, box))
                    {
                        FaceMatchResult result = _model != null && samples.Count >= 2
                            ? PredictLbph(chip, i)
                            : PredictTemplate(chip, samples, i);
                        results.Add(result);
                    }
                }
                return results;
            }
        }

        private static FaceMatchResult PredictLbph(Mat chip, int index)
        {
            var result = new FaceMatchResult { Index = index };
            try
            {
                _model.Predict(chip, out int label, out double distance);
                result.Distance = Math.Round(distance, 1);
                result.Similarity = Math.Max(0, Math.Min(100, Math.Round(100 - distance, 0)));
                if (_labels.TryGetValue(label, out FaceChipSample sample))
                {
                    result.PersonId = sample.PersonId;
                    result.Name = sample.Name;
                    result.Code = sample.Code;
                    result.Department = sample.Department;
                    result.Matched = distance <= LbphThreshold;
                }
            }
            catch (Exception ex)
            {
                logger.Warn("人脸 LBPH 比对失败: " + ex.Message);
                result.Distance = 999;
                result.Similarity = 0;
            }
            return result;
        }

        /// <summary>库内只有 1 人时 LBPH 无法训练，用归一化相关性直接比对特征片。</summary>
        private static FaceMatchResult PredictTemplate(Mat chip, List<FaceChipSample> samples, int index)
        {
            var result = new FaceMatchResult { Index = index };
            FaceChipSample best = null;
            double bestScore = -1;
            foreach (FaceChipSample sample in samples)
            {
                try
                {
                    using (var stored = Cv2.ImDecode(sample.Chip, ImreadModes.Grayscale))
                    {
                        if (stored == null || stored.Empty()) { continue; }
                        using (var normalized = new Mat())
                        {
                            Cv2.Resize(stored, normalized, new Size(ChipSize, ChipSize));
                            using (var cmp = new Mat())
                            {
                                Cv2.MatchTemplate(normalized, chip, cmp, TemplateMatchModes.CCoeffNormed);
                                Cv2.MinMaxLoc(cmp, out _, out double max);
                                if (max > bestScore)
                                {
                                    bestScore = max;
                                    best = sample;
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger.Warn("人脸模板比对失败: " + ex.Message);
                }
            }

            result.Distance = bestScore < 0 ? 999 : Math.Round((1 - Math.Max(0, bestScore)) * 100, 1);
            result.Similarity = bestScore < 0 ? 0 : Math.Round(Math.Max(0, bestScore) * 100, 0);
            if (best != null && bestScore >= TemplateThreshold)
            {
                result.PersonId = best.PersonId;
                result.Name = best.Name;
                result.Code = best.Code;
                result.Department = best.Department;
                result.Matched = true;
            }
            return result;
        }

        private static void EnsureModel(List<FaceChipSample> samples)
        {
            string signature;
            try { signature = FaceRepository.LibrarySignature(); }
            catch { signature = samples.Count + "|"; }

            if (_model != null && signature == _modelSignature) { return; }

            _model?.Dispose();
            _model = null;
            _labels = new Dictionary<int, FaceChipSample>();
            _modelSignature = signature;

            if (samples.Count < 2) { return; }

            try
            {
                var images = new List<Mat>();
                var labels = new List<int>();
                foreach (FaceChipSample sample in samples)
                {
                    using (var stored = Cv2.ImDecode(sample.Chip, ImreadModes.Grayscale))
                    {
                        if (stored == null || stored.Empty()) { continue; }
                        var normalized = new Mat();
                        Cv2.Resize(stored, normalized, new Size(ChipSize, ChipSize));
                        Cv2.EqualizeHist(normalized, normalized);
                        images.Add(normalized);
                        // LBPH 标签为 int，人员 id 可能超过 int 范围，这里用索引 + 映射
                        labels.Add(images.Count - 1);
                        _labels[images.Count - 1] = sample;
                    }
                }
                if (images.Count < 2)
                {
                    foreach (var img in images) { img.Dispose(); }
                    return;
                }

                var model = LBPHFaceRecognizer.Create();
                model.Train(images, labels);
                _model = model;
                foreach (var img in images) { img.Dispose(); }
            }
            catch (Exception ex)
            {
                logger.Warn("人脸库 LBPH 训练失败，改用模板比对: " + ex.Message);
                _model?.Dispose();
                _model = null;
            }
        }

        /// <summary>按人脸框截取归一化特征片：外扩 18% 取上下文 → 灰度 → 160×160 → 直方图均衡。</summary>
        private static Mat ExtractChip(Mat image, FaceBox box)
        {
            int w = image.Width, h = image.Height;
            int bx = (int)Math.Round(Math.Max(0, box.X) * w);
            int by = (int)Math.Round(Math.Max(0, box.Y) * h);
            int bw = (int)Math.Round(box.Width * w);
            int bh = (int)Math.Round(box.Height * h);
            if (bw < 8 || bh < 8)
            {
                bw = Math.Max(8, bw);
                bh = Math.Max(8, bh);
            }

            int mx = (int)(bw * 0.18), my = (int)(bh * 0.18);
            int x = Math.Max(0, bx - mx);
            int y = Math.Max(0, by - my);
            int rw = Math.Min(w - x, bw + mx * 2);
            int rh = Math.Min(h - y, bh + my * 2);
            if (rw < 8 || rh < 8)
            {
                x = 0; y = 0; rw = w; rh = h;
            }

            var gray = new Mat();
            using (var crop = new Mat(image, new Rect(x, y, rw, rh)))
            {
                if (crop.Channels() > 1)
                {
                    Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);
                }
                else
                {
                    crop.CopyTo(gray);
                }
            }
            Cv2.Resize(gray, gray, new Size(ChipSize, ChipSize));
            Cv2.EqualizeHist(gray, gray);
            return gray;
        }
    }
}
