using System;
using OpenCvSharp;

namespace VideoVision.Imaging
{
    /// <summary>归一化裁剪区域（0~1，相对整帧）。</summary>
    public class SceneCrop
    {
        public double X { get; set; }
        public double Y { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }

        public bool IsValid
        {
            get { return Width > 0.01 && Height > 0.01; }
        }
    }

    /// <summary>预处理结果（送给视觉模型的图像）。</summary>
    public class PreprocessResult
    {
        public byte[] Jpeg { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public double Scale { get; set; }
        public bool Cropped { get; set; }
    }

    /// <summary>
    /// 送模前的 OpenCV 预处理：可选裁剪 → 小图上采样 → 轻量锐化。
    /// 摄像头主码流常见的 640/720 宽度下，车牌、表盘、小字属于小目标，
    /// 直接送模型识别率低；放大到 1280~1600 宽并做一次非锐化掩膜可明显改善。
    /// </summary>
    public static class SceneImagePreprocessor
    {
        /// <summary>执行预处理，返回编码后的 JPEG。</summary>
        public static PreprocessResult Prepare(byte[] jpeg, SceneCrop crop, int targetWidth, double maxScale = 3.0)
        {
            if (jpeg == null || jpeg.Length == 0)
            {
                throw new ArgumentException("图像数据为空");
            }
            using (var mat = Cv2.ImDecode(jpeg, ImreadModes.Color))
            {
                if (mat.Empty())
                {
                    throw new Exception("图像解码失败");
                }
                return Prepare(mat, crop, targetWidth, maxScale);
            }
        }

        /// <summary>对已解码图像执行预处理，返回编码后的 JPEG（不释放入参）。</summary>
        public static PreprocessResult Prepare(Mat source, SceneCrop crop, int targetWidth, double maxScale = 3.0)
        {
            if (source == null || source.Empty())
            {
                throw new ArgumentException("图像数据为空");
            }

            Mat work = source;
            Mat owned = null;
            try
            {
                bool cropped = false;
                if (crop != null && crop.IsValid)
                {
                    int x = Clamp((int)Math.Round(crop.X * source.Width), 0, source.Width - 1);
                    int y = Clamp((int)Math.Round(crop.Y * source.Height), 0, source.Height - 1);
                    int w = Clamp((int)Math.Round(crop.Width * source.Width), 1, source.Width - x);
                    int h = Clamp((int)Math.Round(crop.Height * source.Height), 1, source.Height - y);
                    owned = new Mat(source, new Rect(x, y, w, h)).Clone();
                    work = owned;
                    cropped = true;
                }

                double scale = 1.0;
                if (targetWidth > 0 && work.Width < targetWidth)
                {
                    scale = Math.Min(maxScale, (double)targetWidth / work.Width);
                }
                if (scale > 1.01)
                {
                    var up = new Mat();
                    Cv2.Resize(work, up, new Size(), scale, scale, InterpolationFlags.Cubic);
                    if (owned != null)
                    {
                        owned.Dispose();
                    }
                    owned = up;
                    work = up;
                }

                // 非锐化掩膜：得到更清晰的边缘，利于车牌字符/指针刻度
                var sharp = new Mat();
                using (var blur = new Mat())
                {
                    Cv2.GaussianBlur(work, blur, new Size(0, 0), 1.2);
                    Cv2.AddWeighted(work, 1.5, blur, -0.5, 0, sharp);
                }
                if (owned != null)
                {
                    owned.Dispose();
                }
                owned = sharp;
                work = sharp;

                var result = new PreprocessResult
                {
                    Width = work.Width,
                    Height = work.Height,
                    Scale = scale,
                    Cropped = cropped
                };

                Cv2.ImEncode(".jpg", work, out byte[] buf,
                    new ImageEncodingParam(ImwriteFlags.JpegQuality, 90));
                // 超大图（长时间曝光/高分辨率）降质量，避免请求体过大
                if (buf != null && buf.Length > 4 * 1024 * 1024)
                {
                    Cv2.ImEncode(".jpg", work, out buf,
                        new ImageEncodingParam(ImwriteFlags.JpegQuality, 75));
                }
                result.Jpeg = buf;
                return result;
            }
            finally
            {
                owned?.Dispose();
            }
        }

        private static int Clamp(int v, int min, int max)
        {
            if (v < min)
            {
                return min;
            }
            return v > max ? max : v;
        }
    }
}
