using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OpenCvSharp;
using VideoVision.Detection;
using VideoVision.Ocr;

namespace VideoVision.Scenes
{
    /// <summary>本地（OpenCV / ONNX）识别结果。</summary>
    public sealed class LocalSceneOutcome
    {
        /// <summary>是否在本机得到可用结果（true 时无需再调大模型）</summary>
        public bool Found { get; set; }

        /// <summary>结构化结果（与场景 JSON 字段一致，前端可直接渲染）</summary>
        public JsonObject Data { get; set; }

        /// <summary>人脸框（仅人脸场景）</summary>
        public List<FaceBox> Faces { get; set; }

        /// <summary>OCR 行（车牌/文字/水表场景）</summary>
        public List<OcrLine> Lines { get; set; }

        /// <summary>未识别到目标时的说明</summary>
        public string Note { get; set; }

        /// <summary>本地耗时</summary>
        public long CostMs { get; set; }

        /// <summary>本地引擎不可用/异常时的原因（此时应回退大模型）</summary>
        public string Error { get; set; }
    }

    /// <summary>
    /// 本地优先的场景识别：车牌 / 文字 / 水表走本地 PP-OCR，人脸走 OpenCV Haar。
    /// 全部在本机完成，不产生模型调用费用；识别不到目标时由调用方决定是否回退大模型。
    /// </summary>
    public static class LocalSceneRecognizer
    {
        /// <summary>车牌号：省份简称 + 字母 + 5~6 位字母数字（去掉间隔点后）</summary>
        private static readonly Regex PlatePattern = new Regex(
            @"[京津沪渝冀豫云辽黑湘皖鲁新苏浙赣鄂桂甘晋蒙陕吉闽贵粤青藏川宁琼使领警学港澳]" +
            @"[A-Z][A-Z0-9]{5,6}",
            RegexOptions.Compiled);

        private static readonly char[] PlateSeparators = { '·', '.', '。', '-', '_', ' ', '・', '|' };

        /// <summary>执行本地识别。image 为已完成预处理的 BGR 图像。</summary>
        public static LocalSceneOutcome Recognize(string scene, Mat image)
        {
            var outcome = new LocalSceneOutcome();
            if (image == null || image.Empty())
            {
                outcome.Note = "图像为空";
                return outcome;
            }

            var sw = Stopwatch.StartNew();
            try
            {
                switch ((scene ?? "").Trim().ToLowerInvariant())
                {
                    case "face":
                        RecognizeFace(image, outcome);
                        break;
                    case "plate":
                        RecognizePlate(image, outcome);
                        break;
                    case "meter":
                        RecognizeMeter(image, outcome);
                        break;
                    case "ocr":
                        RecognizeText(image, outcome);
                        break;
                    default:
                        outcome.Error = "不支持的本地识别场景: " + scene;
                        break;
                }
            }
            catch (Exception ex)
            {
                outcome.Error = ex.Message;
                if (outcome.Data == null)
                {
                    outcome.Data = new JsonObject();
                }
                outcome.Note = "本地识别异常：" + ex.Message;
            }
            sw.Stop();
            outcome.CostMs = sw.ElapsedMilliseconds;
            return outcome;
        }

        /* ============================================================
         * 人脸：OpenCV Haar 级联（无需 OCR）
         * ============================================================ */

        private static void RecognizeFace(Mat image, LocalSceneOutcome outcome)
        {
            if (!FaceHaarDetector.IsAvailable())
            {
                outcome.Error = "人脸检测模型未安装（Models/haarcascade_frontalface_default.xml）";
                return;
            }
            var faces = FaceHaarDetector.Detect(image) ?? new List<FaceBox>();
            outcome.Faces = faces;

            var data = new JsonObject
            {
                ["count"] = faces.Count,
                ["faces"] = new JsonArray(),
                ["detector"] = "opencv-haar"
            };
            outcome.Data = data;
            outcome.Found = faces.Count > 0;
            if (!outcome.Found)
            {
                outcome.Note = "本地未检测到人脸";
            }
        }

        /* ============================================================
         * 车牌：本地 OCR + 车牌号规则校验
         * ============================================================ */

        private static void RecognizePlate(Mat image, LocalSceneOutcome outcome)
        {
            if (!PaddleOcrEngine.IsAvailable)
            {
                outcome.Error = PaddleOcrEngine.UnavailableReason;
                return;
            }
            var lines = PaddleOcrEngine.Recognize(image, 1600);
            outcome.Lines = lines;

            var plates = new JsonArray();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines)
            {
                string normalized = NormalizePlateText(line.Text);
                foreach (Match m in PlatePattern.Matches(normalized))
                {
                    string plate = m.Value;
                    if (!seen.Add(plate))
                    {
                        continue;
                    }
                    string color = GuessPlateColor(image, line);
                    plates.Add(new JsonObject
                    {
                        ["plate"] = plate,
                        ["color"] = color,
                        ["type"] = GuessPlateType(plate, color),
                        ["position"] = PositionOf(line, image),
                        ["confidence"] = Math.Round(line.Score * 100) / 100,
                        ["source"] = "opencv-ocr"
                    });
                }
            }

            outcome.Data = new JsonObject { ["plates"] = plates };
            outcome.Found = plates.Count > 0;
            if (!outcome.Found)
            {
                outcome.Note = lines.Count == 0 ? "本地未检测到文字区域" : "画面中有文字但不符合车牌号规则";
            }
        }

        /// <summary>去掉间隔符、空格并转大写（OCR 常输出「苏U·C1949」）。</summary>
        private static string NormalizePlateText(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }
            var sb = new System.Text.StringBuilder(text.Length);
            foreach (char c in text)
            {
                if (Array.IndexOf(PlateSeparators, c) >= 0)
                {
                    continue;
                }
                sb.Append(char.ToUpperInvariant(c));
            }
            // 常见误识别纠正：字母 O→0、I→1（仅限省份简称之后的数字段里更可靠，这里只做整体替换）
            return sb.ToString();
        }

        /// <summary>按车牌区域的平均颜色粗分类。</summary>
        private static string GuessPlateColor(Mat image, OcrLine line)
        {
            int x = Math.Max(0, line.X);
            int y = Math.Max(0, line.Y);
            int w = Math.Min(line.Width, image.Width - x);
            int h = Math.Min(line.Height, image.Height - y);
            if (w <= 1 || h <= 1)
            {
                return "";
            }
            using (var roi = new Mat(image, new Rect(x, y, w, h)))
            {
                Scalar mean = Cv2.Mean(roi);
                double b = mean.Val0;
                double g = mean.Val1;
                double r = mean.Val2;
                double max = Math.Max(b, Math.Max(g, r));
                double min = Math.Min(b, Math.Min(g, r));
                double avg = (b + g + r) / 3.0;

                if (max - min < 28)
                {
                    return avg > 130 ? "白" : "黑";
                }
                if (b > r + 25 && b >= g - 15)
                {
                    return "蓝";
                }
                if (g > r + 15 && g > b + 5)
                {
                    return "绿";
                }
                if (r > b + 30 && g > b + 15)
                {
                    return "黄";
                }
                return avg > 140 ? "白" : "蓝";
            }
        }

        private static string GuessPlateType(string plate, string color)
        {
            // 新能源车牌为 8 位（省份+字母+6 位）
            if (plate.Length >= 8)
            {
                return "新能源";
            }
            switch (color)
            {
                case "黄": return "大型汽车";
                case "绿": return "新能源";
                case "白": return "特种车辆";
                case "黑": return "使领馆/外籍";
                default: return "小型汽车";
            }
        }

        /* ============================================================
         * 水表：本地 OCR + 数字提取
         * ============================================================ */

        private static void RecognizeMeter(Mat image, LocalSceneOutcome outcome)
        {
            if (!PaddleOcrEngine.IsAvailable)
            {
                outcome.Error = PaddleOcrEngine.UnavailableReason;
                return;
            }
            // 水表字轮较小，检测阶段放宽到 1600，尽量检出整排读数
            var lines = PaddleOcrEngine.Recognize(image, 1600);
            outcome.Lines = lines;

            OcrLine best = null;
            string bestDigits = null;
            // 字轮读数：整排纯数字（可带 H/L 前缀）、不含小数点，且尽量取字号大的那行
            foreach (var line in lines
                .OrderByDescending(l => IsRegisterLine(l.Text) ? 1 : 0)
                .ThenByDescending(l => l.Height)
                .ThenByDescending(l => DigitCount(l.Text)))
            {
                string text = (line.Text ?? "").Trim();
                if (text.Length == 0 || text.Contains('%') || text.Contains("m3") || text.Contains("m³"))
                {
                    continue;
                }
                int digits = DigitCount(text);
                if (digits < 2)
                {
                    continue;
                }
                best = line;
                bestDigits = new string(text.Where(char.IsDigit).ToArray());
                break;
            }

            string reading = null;
            string source = null;
            float score = 0;
            if (best != null && bestDigits != null)
            {
                Match dec = Regex.Match(best.Text ?? "", @"\d+\s*[.,]\s*\d+");
                if (dec.Success)
                {
                    // 已经带小数点的读数（如 70.000）直接去掉前导零
                    string[] parts = dec.Value.Replace(',', '.').Split('.');
                    string intPart = parts[0].TrimStart('0');
                    reading = (intPart.Length == 0 ? "0" : intPart) + "." + parts[1];
                }
                else
                {
                    // 字轮末位为红色表示小数位；整排以 00 开头时同样按最后一位为小数处理
                    string withPoint = bestDigits;
                    bool leadingZeros = withPoint.Length >= 3 && withPoint[0] == '0' && withPoint[1] == '0';
                    if (withPoint.Length >= 2 && (HasRedTail(image, best) || leadingZeros))
                    {
                        withPoint = withPoint.Insert(withPoint.Length - 1, ".");
                    }
                    string[] parts = withPoint.Split('.');
                    string intPart = parts[0].TrimStart('0');
                    if (intPart.Length == 0)
                    {
                        intPart = "0";
                    }
                    reading = parts.Length > 1 ? intPart + "." + parts[1] : intPart;
                }
                source = best.Text;
                score = best.Score;
            }

            var data = new JsonObject
            {
                ["reading"] = reading ?? "",
                ["unit"] = "m³",
                ["confidence"] = Math.Round(score, 2),
                ["note"] = reading == null ? "本地未读出表盘数字" : "本地 OCR 读数，建议人工复核"
            };
            if (source != null)
            {
                data["source"] = source;
            }
            if (lines.Count > 0)
            {
                var arr = new JsonArray();
                foreach (var l in lines)
                {
                    arr.Add(new JsonObject { ["text"] = l.Text, ["position"] = PositionOf(l, image) });
                }
                data["lines"] = arr;
            }
            outcome.Data = data;
            outcome.Found = reading != null;
            if (!outcome.Found)
            {
                outcome.Note = lines.Count == 0 ? "本地未检测到文字区域" : "画面中有文字但未找到数字读数";
            }
        }

        private static int DigitCount(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return 0;
            }
            int n = 0;
            foreach (char c in text)
            {
                if (c >= '0' && c <= '9') { n++; }
            }
            return n;
        }

        /// <summary>读数行特征：整排纯数字（允许 H/L 等前缀），不含小数点，长度不少于 3。</summary>
        private static bool IsRegisterLine(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Contains('.') || text.Contains(','))
            {
                return false;
            }
            string t = Regex.Replace(text, @"\s", "");
            if (t.Length < 3)
            {
                return false;
            }
            int start = char.IsLetter(t[0]) ? 1 : 0;
            if (t.Length - start < 2)
            {
                return false;
            }
            for (int i = start; i < t.Length; i++)
            {
                if (t[i] < '0' || t[i] > '9')
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>判断数字行最右侧是否红色字轮（水表小数位）。</summary>
        private static bool HasRedTail(Mat image, OcrLine line)
        {
            int x = Math.Max(0, line.X + (int)(line.Width * 0.76));
            int y = Math.Max(0, line.Y);
            int w = Math.Min(line.X + line.Width, image.Width) - x;
            int h = Math.Min(line.Height, image.Height - y);
            if (w <= 1 || h <= 1)
            {
                return false;
            }
            using (var roi = new Mat(image, new Rect(x, y, w, h)))
            {
                int red = 0, total = w * h;
                byte[] bytes = new byte[total * 3];
                if (roi.IsContinuous())
                {
                    System.Runtime.InteropServices.Marshal.Copy(roi.Data, bytes, 0, bytes.Length);
                }
                else
                {
                    for (int row = 0; row < h; row++)
                    {
                        System.Runtime.InteropServices.Marshal.Copy(roi.Ptr(row), bytes, row * w * 3, w * 3);
                    }
                }
                for (int i = 0; i < total; i++)
                {
                    int b = bytes[i * 3], g = bytes[i * 3 + 1], r = bytes[i * 3 + 2];
                    if (r > 95 && r - g > 30 && r - b > 30)
                    {
                        red++;
                    }
                }
                return total > 0 && red * 100 / total >= 3;
            }
        }

        /* ============================================================
         * 文字：本地 OCR 全量输出
         * ============================================================ */

        private static void RecognizeText(Mat image, LocalSceneOutcome outcome)
        {
            if (!PaddleOcrEngine.IsAvailable)
            {
                outcome.Error = PaddleOcrEngine.UnavailableReason;
                return;
            }
            var lines = PaddleOcrEngine.Recognize(image, 1600);
            outcome.Lines = lines;

            var arr = new JsonArray();
            foreach (var l in lines)
            {
                arr.Add(new JsonObject
                {
                    ["text"] = l.Text,
                    ["position"] = PositionOf(l, image),
                    ["confidence"] = Math.Round(l.Score, 2)
                });
            }
            outcome.Data = new JsonObject
            {
                ["fullText"] = string.Join("\n", lines.Select(l => l.Text)),
                ["lines"] = arr
            };
            outcome.Found = lines.Count > 0;
            if (!outcome.Found)
            {
                outcome.Note = "本地未检测到文字";
            }
        }

        /// <summary>九宫格位置描述。</summary>
        private static string PositionOf(OcrLine line, Mat image)
        {
            double cx = (line.X + line.Width / 2.0) / Math.Max(1, image.Width);
            double cy = (line.Y + line.Height / 2.0) / Math.Max(1, image.Height);
            string v = cy < 0.34 ? "上" : (cy < 0.67 ? "中" : "下");
            string hor = cx < 0.34 ? "左" : (cx < 0.67 ? "中" : "右");
            return hor + v;
        }
    }
}
