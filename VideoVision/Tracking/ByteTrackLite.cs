using System;
using System.Collections.Generic;
using System.Linq;
using VideoVision.Models;

namespace VideoVision.Tracking
{
    /// <summary>
    /// 轻量级多目标跟踪（简化 ByteTrack）：
    /// 恒速中心预测 + IoU 贪心匹配（同类别才允许匹配），为每个目标分配稳定 TrackId，
    /// 丢失超时（毫秒）或超过最大丢失帧数后回收。不做完整卡尔曼滤波，控制台实时统计场景足够。
    /// </summary>
    public class ByteTrackLite
    {
        private readonly int _maxLostFrames;
        private readonly long _missingTimeoutMs;
        private readonly float _matchIoUThreshold;
        private readonly List<TrackTarget> _tracks = new List<TrackTarget>();
        private int _nextId = 1;

        public ByteTrackLite(int maxLostFrames = 30, float matchIoUThreshold = 0.3f, long missingTimeoutMs = 2000)
        {
            _maxLostFrames = maxLostFrames;
            _matchIoUThreshold = matchIoUThreshold;
            _missingTimeoutMs = missingTimeoutMs;
        }

        /// <summary>当前存活的目标列表（按 TrackId 排序）。</summary>
        public List<TrackTarget> Tracks => _tracks.OrderBy(t => t.TrackId).ToList();

        /// <summary>
        /// 用最新一帧检测结果更新跟踪器。
        /// </summary>
        /// <param name="detections">本帧检测目标（已过滤类别与置信度）</param>
        /// <param name="nowMs">当前时间戳（毫秒）</param>
        /// <returns>更新后的存活目标列表</returns>
        public List<TrackTarget> Update(List<DetectionBox> detections, long nowMs)
        {
            if (detections == null)
            {
                detections = new List<DetectionBox>();
            }

            // 1) 预测每个存活目标的下一帧中心（恒速）
            foreach (var t in _tracks)
            {
                t.PredictedCenter = new PtF(
                    t.Box.CenterX + t.VelocityX,
                    t.Box.CenterY + t.VelocityY);
            }

            // 2) 构造匹配候选：预测框（沿用上次 w/h）与检测框做 IoU 匹配（类别必须一致）
            var matchedDet = new HashSet<int>();      // 已匹配的检测框下标
            var matchedTrack = new HashSet<int>();    // 已匹配的 track 下标
            var pairs = new List<(int ti, int di, float iou)>();

            for (int ti = 0; ti < _tracks.Count; ti++)
            {
                var t = _tracks[ti];
                var pred = new DetectionBox
                {
                    X = t.PredictedCenter.X - t.Box.Width / 2f,
                    Y = t.PredictedCenter.Y - t.Box.Height / 2f,
                    Width = t.Box.Width,
                    Height = t.Box.Height,
                    ClassId = t.Box.ClassId,
                    Confidence = t.Box.Confidence
                };
                for (int di = 0; di < detections.Count; di++)
                {
                    // 类别不同不匹配：避免车辆“接管”行人的 TrackId（换成多类模型后尤其重要）
                    if (detections[di].ClassId != t.Box.ClassId)
                    {
                        continue;
                    }
                    float iou = pred.IoU(detections[di]);
                    if (iou >= _matchIoUThreshold)
                    {
                        pairs.Add((ti, di, iou));
                    }
                }
            }

            // 按 IoU 从高到低贪心匹配（一对一）
            foreach (var p in pairs.OrderByDescending(x => x.iou))
            {
                if (matchedTrack.Contains(p.ti) || matchedDet.Contains(p.di))
                {
                    continue;
                }
                matchedTrack.Add(p.ti);
                matchedDet.Add(p.di);

                var t = _tracks[p.ti];
                var det = detections[p.di];
                float vx = det.CenterX - t.Box.CenterX;
                float vy = det.CenterY - t.Box.CenterY;
                // 速度做平滑（防抖动）
                t.VelocityX = t.VelocityX * 0.5f + vx * 0.5f;
                t.VelocityY = t.VelocityY * 0.5f + vy * 0.5f;
                t.Box = det;
                t.Trail.Add(new PtF(det.CenterX, det.CenterY));
                if (t.Trail.Count > 40)
                {
                    t.Trail.RemoveAt(0);
                }
                t.LostFrames = 0;
                t.LastSeenMs = nowMs;
            }

            // 3) 未匹配的检测 → 新建目标（先保留少量帧历史，避免新建即消失）
            for (int di = 0; di < detections.Count; di++)
            {
                if (matchedDet.Contains(di))
                {
                    continue;
                }
                var det = detections[di];
                _tracks.Add(new TrackTarget
                {
                    TrackId = _nextId++,
                    Box = det,
                    PredictedCenter = new PtF(det.CenterX, det.CenterY),
                    Trail = new List<PtF> { new PtF(det.CenterX, det.CenterY) },
                    LostFrames = 0,
                    LastSeenMs = nowMs
                });
            }

            // 4) 未匹配的 track：丢失帧数 +1；超过帧数上限或丢失时间上限则回收
            for (int ti = _tracks.Count - 1; ti >= 0; ti--)
            {
                if (matchedTrack.Contains(ti))
                {
                    continue;
                }
                var t = _tracks[ti];
                t.LostFrames++;
                bool expiredByFrames = _maxLostFrames > 0 && t.LostFrames > _maxLostFrames;
                bool expiredByTime = _missingTimeoutMs > 0 && nowMs - t.LastSeenMs >= _missingTimeoutMs;
                if (expiredByFrames || expiredByTime)
                {
                    _tracks.RemoveAt(ti);
                }
            }

            return Tracks;
        }

        /// <summary>清空全部目标（任务重启时调用）。</summary>
        public void Clear()
        {
            _tracks.Clear();
            _nextId = 1;
        }
    }
}
