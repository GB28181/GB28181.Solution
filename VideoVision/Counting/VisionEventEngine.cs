using System;
using System.Collections.Generic;
using VideoVision.Models;

namespace VideoVision.Counting
{
    /// <summary>
    /// 业务事件引擎：把“逐帧跟踪结果”变成可对接告警的业务事件。
    ///
    /// 规则来自 <see cref="CountingZone"/>：一个 ROI 多边形（区域）+ 一条虚拟线。
    /// 事件类型见 <see cref="VisionEventKind"/>：进入 / 离开 / 区域滞留 / 越线。
    ///
    /// 状态机要点（与 DeploySharp 的 ROI 事件处理保持一致）：
    ///   - 进入/离开需要连续稳定观测（MinStableObservations）且持续 DebounceMs，避免边界抖动；
    ///   - 离开判定带空间滞回（HysteresisPixels），进入仍要求点真正落在区域内；
    ///   - 同一目标 + 同一规则 + 同一事件受 EventCooldownMs 冷却，防刷屏；
    ///   - 目标丢失超过 MissingTrackTimeoutMs 自动补发 Exited 并清理状态（即使该帧没有任何目标）；
    ///   - 每帧先校验输入再改状态，坏帧不会部分更新。
    /// </summary>
    public class VisionEventEngine
    {
        private readonly string _deviceId;
        private readonly CountingZone _zone;
        private readonly VisionTaskConfig _options;
        private readonly PtF[] _region;
        private readonly double _regionArea;
        private readonly bool _hasRegion;
        private readonly bool _hasLine;
        private readonly PtF _lineA;
        private readonly PtF _lineB;

        // 归一化几何按帧尺寸解析成像素（分辨率变化时重建），滞回距离才与配置的像素值一致
        private PtF[] _regionPixels;
        private PtF _lineAPixels;
        private PtF _lineBPixels;
        private int _geometryWidth;
        private int _geometryHeight;

        private readonly Dictionary<int, TrackState> _tracks = new Dictionary<int, TrackState>();
        private readonly Dictionary<string, int> _counts = new Dictionary<string, int>(StringComparer.Ordinal);

        private int _enterTotal;
        private int _leaveTotal;

        public VisionEventEngine(string deviceId, CountingZone zone, VisionTaskConfig options)
        {
            _deviceId = deviceId ?? string.Empty;
            _zone = zone;
            _options = options ?? new VisionTaskConfig();

            if (zone != null && zone.EnableRegion && zone.Region != null && zone.Region.Count >= 3)
            {
                _hasRegion = true;
                _region = new PtF[zone.Region.Count];
                for (int i = 0; i < zone.Region.Count; i++)
                {
                    _region[i] = new PtF((float)zone.Region[i].X, (float)zone.Region[i].Y);
                }
                _regionArea = PolygonArea(zone.Region);
            }
            if (zone != null && zone.EnableLine && zone.LineStart != null && zone.LineEnd != null)
            {
                _hasLine = true;
                _lineA = new PtF((float)zone.LineStart.X, (float)zone.LineStart.Y);
                _lineB = new PtF((float)zone.LineEnd.X, (float)zone.LineEnd.Y);
            }
        }

        /// <summary>一次 Update 的结果：实时指标 + 本帧产生的业务事件。</summary>
        public sealed class FrameResult
        {
            public VisionMetrics Metrics { get; set; }
            public List<VisionEvent> Events { get; set; }
        }

        /// <summary>
        /// 用当前帧目标推进状态机。tracks 为空时仍会处理丢失目标过期（补发 Exited）。
        /// </summary>
        public FrameResult Update(List<TrackTarget> tracks, int frameWidth, int frameHeight, long nowMs, long frameIndex)
        {
            if (tracks == null)
            {
                tracks = new List<TrackTarget>();
            }
            EnsureGeometry(frameWidth, frameHeight);

            var events = new List<VisionEvent>();
            var seen = new HashSet<int>();
            int regionCount = 0;

            for (int i = 0; i < tracks.Count; i++)
            {
                TrackTarget track = tracks[i];
                if (track == null || track.Box == null)
                {
                    continue;
                }
                seen.Add(track.TrackId);
                TrackState state = GetOrCreateState(track.TrackId);
                state.LastSeenMs = nowMs;
                state.ClassId = track.Box.ClassId;
                state.ClassName = track.Box.ClassName;

                var center = new PtF(track.Box.CenterX, track.Box.CenterY);
                state.LastPoint = center;

                if (_hasRegion)
                {
                    bool wasInside = state.Region != null && state.Region.StableInside;
                    bool inside = IsInside(center, wasInside);
                    bool stableInside = UpdateRegionState(state, inside, nowMs, center, frameIndex, events);
                    if (stableInside)
                    {
                        regionCount++;
                    }
                }
                else
                {
                    // 未配置区域：全画面人数（与旧行为一致）
                    regionCount++;
                }

                if (_hasLine)
                {
                    UpdateLineCross(state, center, nowMs, frameIndex, events);
                }

                state.PreviousPoint = center;
                state.HasPreviousPoint = true;
            }

            // 丢失过期：补发 Exited，避免“只进不出”与状态无界增长
            if (_options.MissingTrackTimeoutMs > 0 && _tracks.Count > 0)
            {
                List<int> expired = null;
                foreach (var pair in _tracks)
                {
                    if (seen.Contains(pair.Key))
                    {
                        continue;
                    }
                    if (nowMs - pair.Value.LastSeenMs < _options.MissingTrackTimeoutMs)
                    {
                        continue;
                    }
                    if (expired == null)
                    {
                        expired = new List<int>();
                    }
                    expired.Add(pair.Key);

                    if (_hasRegion && pair.Value.Region != null && pair.Value.Region.StableInside)
                    {
                        long insideMs = Math.Max(0, nowMs - pair.Value.Region.InsideSince);
                        AddEvent(events, pair.Value, VisionEventKind.Exited, RegionId, "region",
                            new PtF(pair.Value.LastPoint.X, pair.Value.LastPoint.Y), insideMs, frameIndex, null, nowMs);
                        pair.Value.Region.StableInside = false;
                    }
                }
                if (expired != null)
                {
                    foreach (int id in expired)
                    {
                        _tracks.Remove(id);
                    }
                }
            }

            var metrics = new VisionMetrics
            {
                Timestamp = nowMs,
                RegionCount = regionCount,
                CurrentCount = regionCount,
                EnterCount = _enterTotal,
                LeaveCount = _leaveTotal,
                CrowdLevel = _hasRegion && _regionArea > 0 ? regionCount / _regionArea : 0
            };
            return new FrameResult { Metrics = metrics, Events = events };
        }

        /// <summary>区域状态推进；返回该目标是否稳定位于区域内。</summary>
        private bool UpdateRegionState(TrackState state, bool inside, long nowMs, PtF center,
            long frameIndex, List<VisionEvent> events)
        {
            if (state.Region == null)
            {
                state.Region = new RegionState
                {
                    CandidateInside = inside,
                    CandidateSince = nowMs,
                    CandidateObservations = 1,
                    StableInside = false
                };
                return false;
            }

            RegionState region = state.Region;
            if (inside != region.CandidateInside)
            {
                region.CandidateInside = inside;
                region.CandidateSince = nowMs;
                region.CandidateObservations = 1;
            }
            else
            {
                region.CandidateObservations++;
            }

            int minimum = Math.Max(1, _options.MinStableObservations);
            if (region.StableInside != region.CandidateInside
                && region.CandidateObservations >= minimum
                && nowMs - region.CandidateSince >= Math.Max(0, _options.DebounceMs))
            {
                region.StableInside = region.CandidateInside;
                region.DwellRaised = false;
                if (region.StableInside)
                {
                    region.InsideSince = nowMs;
                    AddEvent(events, state, VisionEventKind.Entered, RegionId, "region", center, 0, frameIndex, null, nowMs);
                }
                else
                {
                    long insideMs = Math.Max(0, nowMs - region.InsideSince);
                    AddEvent(events, state, VisionEventKind.Exited, RegionId, "region", center, insideMs, frameIndex, null, nowMs);
                }
            }

            if (region.StableInside && _options.DwellMs > 0 && !region.DwellRaised
                && nowMs - region.InsideSince >= _options.DwellMs)
            {
                region.DwellRaised = true;
                AddEvent(events, state, VisionEventKind.Dwell, RegionId, "region", center,
                    Math.Max(0, nowMs - region.InsideSince), frameIndex, null, nowMs);
            }
            return region.StableInside;
        }

        /// <summary>
        /// 虚拟线穿越：用上一帧与当前帧中心点构成的线段与警戒线做**线段求交**。
        /// 只比较两侧符号会在抽帧间隔大/目标移动快时漏检（两点同侧但轨迹实际穿线）。
        /// 方向按 A→B 左侧为正向侧：从正向侧穿到负向侧记为 In。
        /// </summary>
        private void UpdateLineCross(TrackState state, PtF current, long nowMs,
            long frameIndex, List<VisionEvent> events)
        {
            if (!state.HasPreviousPoint)
            {
                return;
            }
            PtF previous = state.PreviousPoint;
            PtF intersection;
            if (!TryIntersectSegment(_lineAPixels, _lineBPixels, previous, current, out intersection))
            {
                return;
            }
            long lastCross;
            state.LastCrossAt.TryGetValue(LineId, out lastCross);
            if (_options.AntiFlickerMs > 0 && nowMs - lastCross < _options.AntiFlickerMs)
            {
                return;
            }
            // 方向沿用旧口径：上一帧在线的正向侧（左侧）→ 穿到另一侧记为进入
            string direction = Side(previous) > 0 ? "In" : "Out";
            if (direction == "In")
            {
                _enterTotal++;
            }
            else
            {
                _leaveTotal++;
            }
            state.LastCrossAt[LineId] = nowMs;
            AddEvent(events, state, VisionEventKind.LineCrossed, LineId, "line", intersection, 0, frameIndex, direction, nowMs);
        }

        /// <summary>两线段是否相交（含端点接触），相交返回交点坐标。</summary>
        private static bool TryIntersectSegment(PtF a, PtF b, PtF p, PtF q, out PtF intersection)
        {
            intersection = default(PtF);
            // 线段 p→q 的两个端点相对直线 AB 的侧向（含在线上）
            int sideAB_p = Side(p, a, b);
            int sideAB_q = Side(q, a, b);
            if (sideAB_p == 0 && sideAB_q == 0)
            {
                return false; // 整段与线共线：不视为穿越（防沿线行走刷屏）
            }
            if (sideAB_p > 0 && sideAB_q > 0 || sideAB_p < 0 && sideAB_q < 0)
            {
                return false; // 同侧：不相交
            }
            // 防延长线误判：直线 AB 的两个端点也须跨在 p→q 两侧
            int sidePQ_a = Side(a, p, q);
            int sidePQ_b = Side(b, p, q);
            if (sidePQ_a > 0 && sidePQ_b > 0 || sidePQ_a < 0 && sidePQ_b < 0)
            {
                return false;
            }
            // 求交点参数 t = d1 / (d1 - d2)
            float d1 = (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);
            float d2 = (b.X - a.X) * (q.Y - a.Y) - (b.Y - a.Y) * (q.X - a.X);
            float denominator = d1 - d2;
            if (denominator == 0f)
            {
                return false;
            }
            float t = d1 / denominator;
            intersection = new PtF(p.X + t * (q.X - p.X), p.Y + t * (q.Y - p.Y));
            return true;
        }

        private TrackState GetOrCreateState(int trackId)
        {
            TrackState state;
            if (!_tracks.TryGetValue(trackId, out state))
            {
                state = new TrackState { TrackId = trackId };
                _tracks[trackId] = state;
            }
            return state;
        }

        /// <summary>按当前帧尺寸把归一化几何解析成像素坐标（只在分辨率变化时重建）。</summary>
        private void EnsureGeometry(int width, int height)
        {
            if (width <= 0 || height <= 0 || (width == _geometryWidth && height == _geometryHeight))
            {
                return;
            }
            _geometryWidth = width;
            _geometryHeight = height;
            if (_hasRegion)
            {
                var pixels = new PtF[_region.Length];
                for (int i = 0; i < _region.Length; i++)
                {
                    pixels[i] = new PtF(_region[i].X * width, _region[i].Y * height);
                }
                _regionPixels = pixels;
            }
            if (_hasLine)
            {
                _lineAPixels = new PtF(_lineA.X * width, _lineA.Y * height);
                _lineBPixels = new PtF(_lineB.X * width, _lineB.Y * height);
            }
        }

        /// <summary>断流重连等场景下清空全部状态（计数累计值一并清零）。</summary>
        public void Reset()
        {
            _tracks.Clear();
            _counts.Clear();
            _enterTotal = 0;
            _leaveTotal = 0;
        }

        /// <summary>区域内判定：进入要求点在多边形内；已稳定在内时额外容忍边界滞回距离。</summary>
        private bool IsInside(PtF point, bool wasInside)
        {
            if (PointInPolygon(point, _regionPixels))
            {
                return true;
            }
            if (!wasInside || _options.HysteresisPixels <= 0)
            {
                return false;
            }
            return DistanceToBoundary(point) <= _options.HysteresisPixels;
        }

        private float DistanceToBoundary(PtF point)
        {
            PtF[] polygon = _regionPixels;
            float minimum = float.PositiveInfinity;
            for (int i = 0; i < polygon.Length; i++)
            {
                PtF start = polygon[i];
                PtF end = polygon[(i + 1) % polygon.Length];
                float dx = end.X - start.X;
                float dy = end.Y - start.Y;
                float denominator = dx * dx + dy * dy;
                float t = denominator <= 0 ? 0 : ((point.X - start.X) * dx + (point.Y - start.Y) * dy) / denominator;
                t = Math.Max(0, Math.Min(1, t));
                float nx = start.X + t * dx;
                float ny = start.Y + t * dy;
                float distance = (float)Math.Sqrt((point.X - nx) * (point.X - nx) + (point.Y - ny) * (point.Y - ny));
                if (distance < minimum)
                {
                    minimum = distance;
                }
            }
            return minimum;
        }

        /// <summary>事件冷却 + 计数 + 组装。冷却期内直接丢弃（不计入累计值）。</summary>
        private void AddEvent(List<VisionEvent> events, TrackState state, VisionEventKind kind, string ruleId,
            string ruleType, PtF point, long insideMs, long frameIndex, string direction, long nowMs)
        {
            string key = ruleId + "|" + (int)kind;
            long last;
            if (_options.EventCooldownMs > 0 && state.LastEventAt.TryGetValue(key, out last)
                && nowMs - last < _options.EventCooldownMs)
            {
                return;
            }
            state.LastEventAt[key] = nowMs;

            string countKey = ruleId + "|" + (int)kind;
            int count;
            _counts.TryGetValue(countKey, out count);
            count++;
            _counts[countKey] = count;

            events.Add(new VisionEvent
            {
                DeviceId = _deviceId,
                Kind = kind,
                RuleId = ruleId,
                RuleType = ruleType,
                TrackId = state.TrackId,
                ClassId = state.ClassId,
                ClassName = state.ClassName,
                TimestampMs = nowMs,
                FrameIndex = frameIndex,
                X = Math.Round(point.X, 1),
                Y = Math.Round(point.Y, 1),
                InsideMs = insideMs,
                Count = count,
                Direction = direction
            });
        }

        private string RegionId
        {
            get { return string.IsNullOrWhiteSpace(_zone?.RegionId) ? "region" : _zone.RegionId.Trim(); }
        }

        private string LineId
        {
            get { return string.IsNullOrWhiteSpace(_zone?.LineId) ? "line" : _zone.LineId.Trim(); }
        }

        private int Side(PtF p)
        {
            return Side(p, _lineAPixels, _lineBPixels);
        }

        /// <summary>判断点相对有向线段 AB 的侧向：&gt;0 左侧，&lt;0 右侧，=0 在线上。</summary>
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

        private sealed class TrackState
        {
            public int TrackId;
            public int ClassId;
            public string ClassName;
            public long LastSeenMs;
            public PtF LastPoint;
            public PtF PreviousPoint;
            public bool HasPreviousPoint;
            public RegionState Region;
            public readonly Dictionary<string, long> LastCrossAt = new Dictionary<string, long>(StringComparer.Ordinal);
            public readonly Dictionary<string, long> LastEventAt = new Dictionary<string, long>(StringComparer.Ordinal);
        }

        private sealed class RegionState
        {
            public bool StableInside;
            public long InsideSince;
            public bool DwellRaised;
            public bool CandidateInside;
            public long CandidateSince;
            public int CandidateObservations;
        }
    }
}
