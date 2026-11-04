using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using GB28181.Server.Data;
using Microsoft.Data.Sqlite;

namespace GB28181.Server.WebAdmin
{
    /// <summary>一条操作日志：控制台/接口调用平台接口的一次流水。</summary>
    public sealed class OperationLogEntry
    {
        public long Seq { get; set; }
        public string Time { get; set; }
        public string DeviceId { get; set; }
        public string ChannelId { get; set; }
        public string Action { get; set; }
        public string HttpMethod { get; set; }
        public int StatusCode { get; set; }
        public bool Success { get; set; }
        public int LatencyMs { get; set; }
        public string Source { get; set; }
        public string Detail { get; set; }
    }

    /// <summary>
    /// 操作日志：记录控制台对平台接口的调用流水，落库（gb_operation_log，state 挂载卷，
    /// 发布重建容器不丢、可查询历史）。保留 30 天，写入走统一串行写队列。
    /// 与「通讯记录」区分：通讯记录是 SIP 报文与流媒体响应，这里记的是对平台接口的调用。
    /// </summary>
    public static class OperationLogStore
    {
        /// <summary>日志保留天数，超期在写入时顺带清理</summary>
        public const int RetentionDays = 30;
        private const string TimeFmt = "yyyy-MM-dd HH:mm:ss";
        private static readonly object _lock = new object();
        private static long _insertedSinceCleanup;

        public static void Add(OperationLogEntry entry)
        {
            if (entry == null) { return; }
            GbDatabase.Ensure();

            string time = string.IsNullOrEmpty(entry.Time)
                ? DateTime.Now.ToString(TimeFmt)
                : entry.Time;
            string device = Limit(entry.DeviceId, 64);
            string channel = Limit(entry.ChannelId, 64);
            string action = Limit(entry.Action, 128);
            string method = Limit(entry.HttpMethod, 16);
            string source = Limit(entry.Source, 64);
            string detail = Limit(entry.Detail, 1000);

            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"INSERT INTO gb_operation_log(time, device_id, channel_id, action, method, status_code, success, latency_ms, source, detail)
VALUES($t, $d, $c, $a, $m, $s, $ok, $l, $src, $dtl);";
                    cmd.Parameters.AddWithValue("$t", time);
                    cmd.Parameters.AddWithValue("$d", (object)device ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$c", (object)channel ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$a", (object)action ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$m", (object)method ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$s", entry.StatusCode);
                    cmd.Parameters.AddWithValue("$ok", entry.Success ? 1 : 0);
                    cmd.Parameters.AddWithValue("$l", entry.LatencyMs);
                    cmd.Parameters.AddWithValue("$src", (object)source ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$dtl", (object)detail ?? DBNull.Value);
                    cmd.ExecuteNonQuery();
                }

                // 顺带清理超期数据（约每 500 条一次，避免频繁 DELETE）
                lock (_lock)
                {
                    _insertedSinceCleanup++;
                    if (_insertedSinceCleanup < 500) { return; }
                    _insertedSinceCleanup = 0;
                }
                try
                {
                    using (SqliteCommand del = conn.CreateCommand())
                    {
                        del.CommandText = "DELETE FROM gb_operation_log WHERE time < datetime('now', 'localtime', ?1);";
                        del.Parameters.AddWithValue("?1", "-" + RetentionDays + " days");
                        del.ExecuteNonQuery();
                    }
                }
                catch
                {
                }
            });
        }

        /// <summary>
        /// 按设备 / 通道 / 关键字过滤，返回最新的在前（查库，支持历史）。
        /// deviceId 同时匹配「请求里的设备编码」和该设备下通道的请求（记录时已补全归属）。
        /// </summary>
        public static List<OperationLogEntry> Query(string deviceId, string channelId, string keyword, int limit)
        {
            if (limit <= 0) { limit = 200; }
            if (limit > 2000) { limit = 2000; }
            GbDatabase.Ensure();

            var list = new List<OperationLogEntry>();
            var sql = new StringBuilder();
            var where = new List<string>();
            var parameters = new List<SqliteParameter>();

            string dev = (deviceId ?? "").Trim();
            string ch = (channelId ?? "").Trim();
            string kw = (keyword ?? "").Trim();

            if (ch.Length > 0)
            {
                where.Add("channel_id = $ch");
                parameters.Add(new SqliteParameter("$ch", ch));
            }
            if (dev.Length > 0)
            {
                where.Add("device_id = $dev");
                parameters.Add(new SqliteParameter("$dev", dev));
            }
            if (kw.Length > 0)
            {
                where.Add("(COALESCE(device_id,'') || ' ' || COALESCE(channel_id,'') || ' ' || COALESCE(action,'') || ' ' || COALESCE(detail,'') || ' ' || COALESCE(source,'')) LIKE $kw");
                parameters.Add(new SqliteParameter("$kw", "%" + kw + "%"));
            }

            sql.Append("SELECT id, time, device_id, channel_id, action, method, status_code, success, latency_ms, source, detail FROM gb_operation_log");
            if (where.Count > 0) { sql.Append(" WHERE " + string.Join(" AND ", where)); }
            sql.Append(" ORDER BY id DESC LIMIT $lim;");
            parameters.Add(new SqliteParameter("$lim", limit));

            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = sql.ToString();
                cmd.Parameters.AddRange(parameters.ToArray());
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        list.Add(new OperationLogEntry
                        {
                            Seq = reader.GetInt64(0),
                            Time = reader.IsDBNull(1) ? "" : reader.GetString(1),
                            DeviceId = reader.IsDBNull(2) ? "" : reader.GetString(2),
                            ChannelId = reader.IsDBNull(3) ? "" : reader.GetString(3),
                            Action = reader.IsDBNull(4) ? "" : reader.GetString(4),
                            HttpMethod = reader.IsDBNull(5) ? "" : reader.GetString(5),
                            StatusCode = reader.IsDBNull(6) ? 0 : reader.GetInt32(6),
                            Success = !reader.IsDBNull(7) && reader.GetInt32(7) == 1,
                            LatencyMs = reader.IsDBNull(8) ? 0 : reader.GetInt32(8),
                            Source = reader.IsDBNull(9) ? "" : reader.GetString(9),
                            Detail = reader.IsDBNull(10) ? "" : reader.GetString(10)
                        });
                    }
                }
            }
            return list;
        }

        public static int Count()
        {
            GbDatabase.Ensure();
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM gb_operation_log;";
                object v = cmd.ExecuteScalar();
                return v == null || v == DBNull.Value ? 0 : Convert.ToInt32(v, CultureInfo.InvariantCulture);
            }
        }

        private static string Limit(string value, int max)
        {
            if (string.IsNullOrEmpty(value)) { return ""; }
            return value.Length > max ? value.Substring(0, max) : value;
        }
    }

    /// <summary>
    /// 通道 → 设备 的映射缓存：接口调用只带通道编码时，用它补出所属设备，
    /// 这样按设备筛选也能包含该设备下所有通道的操作。缓存 60 秒，数据量大时也只查一次库。
    /// </summary>
    internal static class ChannelDeviceIndex
    {
        private static readonly object _lock = new object();
        private static Dictionary<string, string> _map =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static DateTime _updatedAt = DateTime.MinValue;

        internal static string Resolve(string channelId)
        {
            if (string.IsNullOrWhiteSpace(channelId)) { return ""; }
            lock (_lock)
            {
                if ((DateTime.Now - _updatedAt).TotalSeconds > 60)
                {
                    try
                    {
                        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var c in DeviceRepository.LoadChannels(""))
                        {
                            if (c == null || string.IsNullOrEmpty(c.ChannelId)) { continue; }
                            map[c.ChannelId] = c.DeviceId ?? "";
                        }
                        _map = map;
                    }
                    catch
                    {
                        // 读库失败时保留上次结果，下次再试
                    }
                    _updatedAt = DateTime.Now;
                }

                string device;
                if (_map.TryGetValue(channelId, out device) && !string.IsNullOrEmpty(device))
                {
                    return device;
                }
            }

            // 库里没有该通道（目录只在内存里查过）时按 GB28181 编码规则推算：
            // 通道 131xxxxxxx 与设备 132xxxxxxx 前 10 位相同，只需替换类型段
            if (channelId.Length == 20 && channelId.Substring(10, 3) == "131")
            {
                return channelId.Substring(0, 10) + "132" + channelId.Substring(13);
            }
            return "";
        }
    }
}
