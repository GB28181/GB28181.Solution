using System;
using System.Collections.Generic;
using GB28181.Logger4Net;
using Microsoft.Data.Sqlite;
using VideoVision.Models;

namespace GB28181.Server.Data
{
    /// <summary>
    /// 视频识别业务事件（gb_vision_event）的读写。
    /// 写入挂在识别任务的事件回调上（见 VisionController），走统一写队列异步落库，
    /// 禁止在检测线程同步执行数据库操作；查询供「人数识别」页面的事件列表使用。
    /// </summary>
    internal static class VisionEventRepository
    {
        private static readonly ILog logger = LogManager.GetLogger("RpcServer");
        private const string TimeFmt = "yyyy-MM-dd HH:mm:ss";

        internal sealed class QueryResult
        {
            public List<VisionEvent> Records { get; set; } = new List<VisionEvent>();
            public long Total { get; set; }
        }

        /// <summary>
        /// 批量落库并返回每条事件的自增 id（与传入顺序一一对应），供事件快照关联。
        /// 异常只记日志，绝不向检测线程抛出。
        /// </summary>
        internal static List<long> Save(string deviceId, IReadOnlyList<VideoVision.Models.VisionEvent> events)
        {
            var ids = new List<long>();
            if (events == null || events.Count == 0)
            {
                return ids;
            }
            try
            {
                string now = DateTime.Now.ToString(TimeFmt);
                SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
                {
                    using (SqliteCommand cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = @"INSERT INTO gb_vision_event
(device_id, kind, rule_id, rule_type, track_id, class_id, class_name, timestamp_ms,
 frame_index, x, y, inside_ms, count, direction, created_at)
VALUES ($device, $kind, $rule, $rtype, $track, $class, $classname, $ts,
 $frame, $x, $y, $inside, $count, $direction, $created);";
                        var p = cmd.Parameters;
                        p.AddWithValue("$device", deviceId);
                        p.AddWithValue("$kind", "");
                        p.AddWithValue("$rule", "");
                        p.AddWithValue("$rtype", "");
                        p.AddWithValue("$track", 0);
                        p.AddWithValue("$class", -1);
                        p.AddWithValue("$classname", "");
                        p.AddWithValue("$ts", 0L);
                        p.AddWithValue("$frame", -1L);
                        p.AddWithValue("$x", 0.0);
                        p.AddWithValue("$y", 0.0);
                        p.AddWithValue("$inside", 0L);
                        p.AddWithValue("$count", 0);
                        p.AddWithValue("$direction", "");
                        p.AddWithValue("$created", now);
                        foreach (VideoVision.Models.VisionEvent e in events)
                        {
                            p["$device"].Value = e.DeviceId ?? "";
                            p["$kind"].Value = e.Kind.ToString();
                            p["$rule"].Value = e.RuleId ?? "";
                            p["$rtype"].Value = e.RuleType ?? "";
                            p["$track"].Value = e.TrackId;
                            p["$class"].Value = e.ClassId;
                            p["$classname"].Value = e.ClassName ?? "";
                            p["$ts"].Value = e.TimestampMs;
                            p["$frame"].Value = e.FrameIndex;
                            p["$x"].Value = e.X;
                            p["$y"].Value = e.Y;
                            p["$inside"].Value = e.InsideMs;
                            p["$count"].Value = e.Count;
                            p["$direction"].Value = e.Direction ?? "";
                            cmd.ExecuteNonQuery();
                            ids.Add(LastInsertRowId(conn));
                        }
                    }
                    return 0;
                });
            }
            catch (Exception ex)
            {
                logger.Warn("识别事件入库失败: " + ex.Message);
            }
            return ids;
        }

        /// <summary>读取上次插入的自增主键（同一连接内调用）。</summary>
        private static long LastInsertRowId(SqliteConnection conn)
        {
            using (SqliteCommand idCmd = conn.CreateCommand())
            {
                idCmd.CommandText = "SELECT last_insert_rowid();";
                object value = idCmd.ExecuteScalar();
                return value == null || value == DBNull.Value ? 0 : Convert.ToInt64(value);
            }
        }

        /// <summary>为事件保存一张联动截图（事件发生时抓的当帧画面）。</summary>
        internal static void SaveSnapshot(long eventId, byte[] jpeg)
        {
            if (eventId <= 0 || jpeg == null || jpeg.Length == 0)
            {
                return;
            }
            try
            {
                string now = DateTime.Now.ToString(TimeFmt);
                SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
                {
                    using (SqliteCommand cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = @"INSERT OR REPLACE INTO gb_vision_event_snapshot (event_id, data, created_at)
VALUES ($event, $data, $created);";
                        cmd.Parameters.AddWithValue("$event", eventId);
                        cmd.Parameters.AddWithValue("$data", jpeg);
                        cmd.Parameters.AddWithValue("$created", now);
                        cmd.ExecuteNonQuery();
                    }
                    return 0;
                });
            }
            catch (Exception ex)
            {
                logger.Warn("事件快照入库失败: " + ex.Message);
            }
        }

        /// <summary>读取事件截图（无则返回 null）。</summary>
        internal static byte[] GetSnapshot(long eventId)
        {
            if (eventId <= 0)
            {
                return null;
            }
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT data FROM gb_vision_event_snapshot WHERE event_id = $event;";
                cmd.Parameters.AddWithValue("$event", eventId);
                var result = cmd.ExecuteScalar();
                return result == null || result == DBNull.Value ? null : (byte[])result;
            }
        }

        /// <summary>查询某通道的识别事件；kind 为空查全部（Entered/Exited/Dwell/LineCrossed）。</summary>
        internal static QueryResult Query(string deviceId, string kind, int limit, int offset)
        {
            string id = (deviceId ?? "").Trim();
            string kindFilter = string.IsNullOrWhiteSpace(kind) ? "" : kind.Trim();
            string where = @"WHERE ($device = '' OR device_id = $device)
  AND ($kind = '' OR UPPER(kind) = UPPER($kind))";

            var result = new QueryResult();
            using (SqliteConnection conn = GbDatabase.Open())
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT COUNT(*) FROM gb_vision_event " + where + ";";
                    cmd.Parameters.AddWithValue("$device", id);
                    cmd.Parameters.AddWithValue("$kind", kindFilter);
                    result.Total = Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
                }

                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"SELECT e.id, e.device_id, e.kind, e.rule_id, e.rule_type, e.track_id, e.class_id, e.class_name,
e.timestamp_ms, e.frame_index, e.x, e.y, e.inside_ms, e.count, e.direction,
EXISTS(SELECT 1 FROM gb_vision_event_snapshot s WHERE s.event_id = e.id) AS has_snap
FROM gb_vision_event e " + where +
                        " ORDER BY e.id DESC LIMIT $limit OFFSET $offset;";
                    cmd.Parameters.AddWithValue("$device", id);
                    cmd.Parameters.AddWithValue("$kind", kindFilter);
                    cmd.Parameters.AddWithValue("$limit", Math.Max(1, Math.Min(limit, 200)));
                    cmd.Parameters.AddWithValue("$offset", Math.Max(0, offset));
                    using (SqliteDataReader reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            var record = new VideoVision.Models.VisionEvent
                            {
                                DeviceId = reader.IsDBNull(1) ? "" : reader.GetString(1),
                                Kind = ParseKind(reader.IsDBNull(2) ? "" : reader.GetString(2)),
                                RuleId = reader.IsDBNull(3) ? "" : reader.GetString(3),
                                RuleType = reader.IsDBNull(4) ? "" : reader.GetString(4),
                                TrackId = reader.IsDBNull(5) ? 0 : reader.GetInt32(5),
                                ClassId = reader.IsDBNull(6) ? -1 : reader.GetInt32(6),
                                ClassName = reader.IsDBNull(7) ? "" : reader.GetString(7),
                                TimestampMs = reader.IsDBNull(8) ? 0 : reader.GetInt64(8),
                                FrameIndex = reader.IsDBNull(9) ? -1 : reader.GetInt64(9),
                                X = reader.IsDBNull(10) ? 0 : reader.GetDouble(10),
                                Y = reader.IsDBNull(11) ? 0 : reader.GetDouble(11),
                                InsideMs = reader.IsDBNull(12) ? 0 : reader.GetInt64(12),
                                Count = reader.IsDBNull(13) ? 0 : reader.GetInt32(13),
                                Direction = reader.IsDBNull(14) ? "" : reader.GetString(14)
                            };
                            record.Id = reader.GetInt64(0);
                            record.HasSnapshot = !reader.IsDBNull(15) && reader.GetInt64(15) != 0;
                            result.Records.Add(record);
                        }
                    }
                }
            }
            return result;
        }

        private static VisionEventKind ParseKind(string text)
        {
            VisionEventKind kind;
            return Enum.TryParse(text, true, out kind) ? kind : VisionEventKind.Entered;
        }
    }
}
