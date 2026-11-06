using System;
using System.Collections.Generic;
using System.IO;
using OpenCvSharp;

namespace VideoVision.Detection
{
    /// <summary>人脸检测框（归一化 0~1）。</summary>
    public class FaceBox
    {
        public double X { get; set; }
        public double Y { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
    }

    /// <summary>
    /// 基于 OpenCV Haar 级联的本地人脸检测（不依赖外部 API，CPU 实时）。
    /// Haar 对正脸有效，侧脸/遮挡会漏检，因此人脸场景仍会同时调用大模型补充属性与数量。
    /// </summary>
    public static class FaceHaarDetector
    {
        private static readonly object _lock = new object();
        private static CascadeClassifier _classifier;
        private static string _loadedPath;

        /// <summary>默认模型路径：程序目录下的 Models/haarcascade_frontalface_default.xml。</summary>
        public static string DefaultModelPath
        {
            get { return Path.Combine(AppContext.BaseDirectory, "Models", "haarcascade_frontalface_default.xml"); }
        }

        /// <summary>模型是否存在。</summary>
        public static bool IsAvailable(string modelPath = null)
        {
            string path = ResolvePath(modelPath);
            return !string.IsNullOrEmpty(path) && File.Exists(path);
        }

        /// <summary>检测人脸，返回归一化框；模型缺失或无脸时返回空列表。</summary>
        public static List<FaceBox> Detect(Mat bgr, string modelPath = null)
        {
            var boxes = new List<FaceBox>();
            if (bgr == null || bgr.Empty())
            {
                return boxes;
            }
            var cc = GetClassifier(modelPath);
            if (cc == null)
            {
                return boxes;
            }

            using (var gray = new Mat())
            {
                if (bgr.Channels() == 3 || bgr.Channels() == 4)
                {
                    Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
                }
                else
                {
                    bgr.CopyTo(gray);
                }
                Cv2.EqualizeHist(gray, gray);

                Rect[] faces;
                // Haar 级联非线程安全，检测段整体加锁
                lock (_lock)
                {
                    faces = cc.DetectMultiScale(gray, 1.1, 5,
                        HaarDetectionTypes.ScaleImage, new Size(30, 30));
                }
                if (faces == null)
                {
                    return boxes;
                }
                double w = bgr.Width;
                double h = bgr.Height;
                foreach (var f in faces)
                {
                    boxes.Add(new FaceBox
                    {
                        X = Math.Round(f.X / w, 4),
                        Y = Math.Round(f.Y / h, 4),
                        Width = Math.Round(f.Width / w, 4),
                        Height = Math.Round(f.Height / h, 4)
                    });
                }
            }
            return boxes;
        }

        private static string ResolvePath(string modelPath)
        {
            if (!string.IsNullOrWhiteSpace(modelPath) && File.Exists(modelPath))
            {
                return modelPath;
            }
            return DefaultModelPath;
        }

        private static CascadeClassifier GetClassifier(string modelPath)
        {
            string path = ResolvePath(modelPath);
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return null;
            }
            lock (_lock)
            {
                if (_classifier != null && _loadedPath == path)
                {
                    return _classifier;
                }
                _classifier?.Dispose();
                var cc = new CascadeClassifier(path);
                if (cc.Empty())
                {
                    cc.Dispose();
                    _classifier = null;
                    _loadedPath = null;
                    return null;
                }
                _classifier = cc;
                _loadedPath = path;
                return _classifier;
            }
        }
    }
}
