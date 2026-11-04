using System;

namespace VideoVision.Models
{
    /// <summary>
    /// 单个检测目标（像素坐标，相对原始图像坐标系）。
    /// </summary>
    public class DetectionBox
    {
        /// <summary>左上角 X（像素）</summary>
        public float X { get; set; }

        /// <summary>左上角 Y（像素）</summary>
        public float Y { get; set; }

        /// <summary>宽度（像素）</summary>
        public float Width { get; set; }

        /// <summary>高度（像素）</summary>
        public float Height { get; set; }

        /// <summary>置信度（0~1）</summary>
        public float Confidence { get; set; }

        /// <summary>类别 ID（COCO：0=person）</summary>
        public int ClassId { get; set; }

        /// <summary>类别名</summary>
        public string ClassName { get; set; }

        /// <summary>目标中心点 X（像素）</summary>
        public float CenterX => X + Width / 2f;

        /// <summary>目标中心点 Y（像素）</summary>
        public float CenterY => Y + Height / 2f;

        /// <summary>框面积（像素²）</summary>
        public float Area => Width * Height;

        /// <summary>与另一框的 IoU（交集 / 并集）</summary>
        public float IoU(DetectionBox other)
        {
            float ix = Math.Max(0, Math.Min(X + Width, other.X + other.Width) - Math.Max(X, other.X));
            float iy = Math.Max(0, Math.Min(Y + Height, other.Y + other.Height) - Math.Max(Y, other.Y));
            float inter = ix * iy;
            float union = Area + other.Area - inter;
            return union <= 0 ? 0f : inter / union;
        }
    }
}
