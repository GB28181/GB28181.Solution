using System;
using System.Collections.Generic;
using VideoVision.Models;

namespace VideoVision.Counting
{
    /// <summary>
    /// 计数引擎：虚拟线（进/出）+ ROI 区域（当前人数/滞留/拥挤度）。
    /// 虚拟线/ROI 均可不画——都不画时只统计全画面当前人数。
    /// 归一化坐标（0~1）在内部按帧宽高换算为像素。
    /// </summary>
    public class CountingEngine
    {
        private readonly CountingZone _zone;
        private readonly long _antiFlickerMs;

        // 进/出累计值：跨帧累计（每次 Update 只增量，不重置）
        private int _enterTotal;
        private int _leaveTotal;

        public CountingEngine(CountingZone zone, long antiFlickerMs = 1500)
        {
            _zone = zone;
            _antiFlickerMs = antiFlickerMs;
        }

        /// <summary>
        /// 用当前帧目标更新计数指标。
        /// </summary>
        /// <param name="tracks">当前存活目标</param>
        /// <param name="frameWidth">帧宽（像素）</param>
        /// <param name="frameHeight">帧高（像素）</param>
        /// <param name="nowMs">时间戳（毫秒）</param>
        public VisionMetrics Update(List<TrackTarget> tracks, int frameWidth, int frameHeight, long nowMs)
        {
            var m = new VisionMetrics { Timestamp = nowMs };

            if (tracks == null || tracks.Count == 0)
            {
                return m;
            }

            bool hasLine = _zone?.EnableLine == true
                           && _zone.LineStart != null && _zone.LineEnd != null;
            bool hasRegion = _zone?.EnableRegion == true
                             && _zone.Region != null && _zone.Region.Count >= 3;

            PtF lineA = hasLine
                ? ToPixel(_zone.LineStart, frameWidth, frameHeight)
                : default;
            PtF lineB = hasLine
                ? ToPixel(_zone.LineEnd, frameWidth, frameHeight)
                : default;

            // ROI 多边形（像素坐标）
            PtF[] region = null;
            if (hasRegion)
            {
                region = new PtF[_zone.Region.Count];
                for (int i = 0; i < _zone.Region.Count; i++)
                {
                    region[i] = ToPixel(_zone.Region[i], frameWidth, frameHeight);
                }
            }

            int regionCount = 0;
            foreach (var t in tracks)
            {
                var c = new PtF(t.Box.CenterX, t.Box.CenterY);

                // ---- 区域人数 ----
                bool inRegion = region != null && PointInPolygon(c, region);
                if (hasRegion && inRegion)
                {
                    regionCount++;
                }
                else if (!hasRegion)
                {
                    regionCount++; // 未画区域：全画面人数
                }

                // ---- 虚拟线穿越 ----
                if (hasLine && t.Trail.Count >= 2)
                {
                    var prev = t.Trail[t.Trail.Count - 2];
                    var cur = t.Trail[t.Trail.Count - 1];
                    int sPrev = Side(prev, lineA, lineB);
                    int sCur = Side(cur, lineA, lineB);

                    if (sPrev != 0 && sCur != 0 && sPrev != sCur)
                    {
                        // 防折返/抖动：同一目标在窗口内只计一次
                        if (nowMs - t.LastLineCrossMs >= _antiFlickerMs)
                        {
                            if (sPrev > 0 && sCur < 0)
                            {
                                _enterTotal++;   // 从正向侧（线左侧）穿到负向侧 → 进入
                            }
                            else if (sPrev < 0 && sCur > 0)
                            {
                                _leaveTotal++;   // 反向 → 离开
                            }
                            t.LastLineCrossMs = nowMs;
                        }
                    }
                }
            }

            m.RegionCount = regionCount;
            m.CurrentCount = regionCount;
            m.EnterCount = _enterTotal;   // 跨帧累计值
            m.LeaveCount = _leaveTotal;

            // 拥挤度 = 区域内人数 / 区域归一化面积（单位正方形面积）
            if (hasRegion)
            {
                double area = PolygonArea(_zone.Region);
                if (area > 0)
                {
                    m.CrowdLevel = regionCount / area;
                }
            }
            return m;
        }

        /// <summary>判断点相对有向线段 AB 的侧向：>0 左侧，&lt;0 右侧，=0 在线上。</summary>
        private static int Side(PtF p, PtF a, PtF b)
        {
            float cross = (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);
            const float eps = 1e-3f;
            if (cross > eps) return 1;
            if (cross < -eps) return -1;
            return 0;
        }

        /// <summary>射线法：点是否在多边形内（含边界）。</summary>
        private static bool PointInPolygon(PtF p, PtF[] poly)
        {
            bool inside = false;
            int n = poly.Length;
            for (int i = 0, j = n - 1; i < n; j = i++)
            {
                var pi = poly[i];
                var pj = poly[j];
                if ((pi.Y > p.Y) != (pj.Y > p.Y) &&
                    p.X < (pj.X - pi.X) * (p.Y - pi.Y) / (pj.Y - pi.Y) + pi.X)
                {
                    inside = !inside;
                }
            }
            return inside;
        }

        /// <summary>归一化坐标 → 像素坐标。</summary>
        private static PtF ToPixel(NormPoint p, int w, int h)
        {
            return new PtF((float)(p.X * w), (float)(p.Y * h));
        }

        /// <summary>归一化多边形面积（单位正方形坐标系）。</summary>
        private static double PolygonArea(List<NormPoint> pts)
        {
            double area = 0;
            int n = pts.Count;
            for (int i = 0, j = n - 1; i < n; j = i++)
            {
                area += (pts[j].X + pts[i].X) * (pts[j].Y - pts[i].Y);
            }
            return Math.Abs(area / 2.0);
        }
    }
}
