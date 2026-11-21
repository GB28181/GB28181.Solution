using System;
using System.Collections.Generic;
using GB28181.Logger4Net;
using GB28181.Sys.XML;
using Microsoft.Data.Sqlite;

namespace GB28181.Server.Data
{
    /// <summary>一条设备报警记录（gb_alarm_record 一行）</summary>
    internal sealed class AlarmRecord
    {
        public long Id { get; set; }
        /// <summary>上报报警的设备/通道编码</summary>
        public string DeviceId { get; set; }
        public string AlarmTime { get; set; }
        /// <summary>报警级别 1-4</summary>
        public string Priority { get; set; }
        /// <summary>报警方式编码</summary>
        public string Method { get; set; }
        /// <summary>报警类型编码（Info/AlarmType）</summary>
        public string AlarmType { get; set; }
        public string Description { get; set; }
        public double Longitude { get; set; }
        public double Latitude { get; set; }
        public string CreatedAt { get; set; }
    }

    /// <summary>报警订阅状态（gb_alarm_subscription 一行）</summary>
    internal sealed class AlarmSubscription
    {
        public string DeviceId { get; set; }
        public bool Enabled { get; set; }
        public string LastError { get; set; }
        public string UpdatedAt { get; set; }
    }

    internal sealed class AlarmQueryResult
    {
        public List<AlarmRecord> Records { get; set; }
        public long Total { get; set; }
        public long TodayCount { get; set; }
        public string LastAlarmTime { get; set; }
    }

    /// <summary>
    /// 设备报警记录与订阅状态的读写。
    /// 报警入库挂在 SIP 报警回调上（见 MainProcess），查询与订阅开关供控制台「预警信息」页面使用。
    /// </summary>
    internal static class AlarmRecordRepository
    {
        private static readonly ILog logger = LogManager.GetLogger("RpcServer");
        private const string TimeFmt = "yyyy-MM-dd HH:mm:ss";

        /// <summary>报警上报入库；异常只记日志，绝不向 SIP 回调线程抛出</summary>
        internal static void Save(Alarm alarm)
        {
            if (alarm == null || string.IsNullOrWhiteSpace(alarm.DeviceID)) { return; }
            try
            {
                string now = DateTime.Now.ToString(TimeFmt);
                string deviceId = alarm.DeviceID.Trim();
                string alarmTime = NormalizeTime(alarm.AlarmTime, now);
                string priority = alarm.AlarmPriority ?? "";
                string method = alarm.AlarmMethod ?? "";
                string alarmType = alarm.InfoEx != null ? (alarm.InfoEx.AlarmType ?? "") : "";
                string description = alarm.AlarmDescription ?? "";

                SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
                {
                    using (SqliteCommand cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = @"INSERT INTO gb_alarm_record
(device_id, alarm_time, priority, method, alarm_type, description, longitude, latitude, created_at)
VALUES ($device, $time, $priority, $method, $type, $desc, $lng, $lat, $created);";
                        cmd.Parameters.AddWithValue("$device", deviceId);
                        cmd.Parameters.AddWithValue("$time", alarmTime);
                        cmd.Parameters.AddWithValue("$priority", priority);
                        cmd.Parameters.AddWithValue("$method", method);
                        cmd.Parameters.AddWithValue("$type", alarmType);
                        cmd.Parameters.AddWithValue("$desc", description);
                        cmd.Parameters.AddWithValue("$lng", alarm.Longitude);
                        cmd.Parameters.AddWithValue("$lat", alarm.Latitude);
                        cmd.Parameters.AddWithValue("$created", now);
                        cmd.ExecuteNonQuery();
                    }
                    return 0;
                });
            }
            catch (Exception ex)
            {
                logger.Warn("报警记录入库失败: " + ex.Message);
            }
        }

        /// <summary>
        /// 查询某设备（或其任一通道）的报警记录。
        /// deviceId 既可以传设备编码也可以传通道编码：设备会连同其下通道一起查。
        /// </summary>
        internal static AlarmQueryResult Query(string deviceId, string type, string keyword, int limit, int offset)
        {
            string id = (deviceId ?? "").Trim();
            string filter = @"WHERE ($device = '' OR device_id = $device
      OR device_id IN (SELECT channel_id FROM gb_channel WHERE device_id = $device AND deleted = 0)
      OR device_id = (SELECT device_id FROM gb_channel WHERE channel_id = $device AND deleted = 0))
  AND ($type = '' OR alarm_type = $type OR method = $type)
  AND ($kw = '' OR description LIKE $kw OR device_id LIKE $kw OR alarm_type LIKE $kw OR method LIKE $kw)";
            string kw = string.IsNullOrWhiteSpace(keyword) ? "" : "%" + keyword.Trim() + "%";

            var result = new AlarmQueryResult { Records = new List<AlarmRecord>() };
            using (SqliteConnection conn = GbDatabase.Open())
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT COUNT(*), COALESCE(MAX(alarm_time), '') FROM gb_alarm_record " + filter + ";";
                    BindFilters(cmd, id, type, kw);
                    using (SqliteDataReader reader = cmd.ExecuteReader())
                    {
                        if (reader.Read())
                        {
                            result.Total = reader.GetInt64(0);
                            result.LastAlarmTime = reader.IsDBNull(1) ? "" : reader.GetString(1);
                        }
                    }
                }

                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT COUNT(*) FROM gb_alarm_record " + filter + " AND alarm_time >= $today;";
                    BindFilters(cmd, id, type, kw);
                    cmd.Parameters.AddWithValue("$today", DateTime.Today.ToString("yyyy-MM-dd"));
                    result.TodayCount = Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
                }

                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"SELECT id, device_id, alarm_time, priority, method, alarm_type, description,
longitude, latitude, created_at FROM gb_alarm_record " + filter + " ORDER BY id DESC LIMIT $limit OFFSET $offset;";
                    BindFilters(cmd, id, type, kw);
                    cmd.Parameters.AddWithValue("$limit", Math.Max(1, limit));
                    cmd.Parameters.AddWithValue("$offset", Math.Max(0, offset));
                    using (SqliteDataReader reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            result.Records.Add(new AlarmRecord
                            {
                                Id = reader.GetInt64(0),
                                DeviceId = reader.GetString(1),
                                AlarmTime = reader.IsDBNull(2) ? "" : reader.GetString(2),
                                Priority = reader.IsDBNull(3) ? "" : reader.GetString(3),
                                Method = reader.IsDBNull(4) ? "" : reader.GetString(4),
                                AlarmType = reader.IsDBNull(5) ? "" : reader.GetString(5),
                                Description = reader.IsDBNull(6) ? "" : reader.GetString(6),
                                Longitude = reader.IsDBNull(7) ? 0 : reader.GetDouble(7),
                                Latitude = reader.IsDBNull(8) ? 0 : reader.GetDouble(8),
                                CreatedAt = reader.IsDBNull(9) ? "" : reader.GetString(9)
                            });
                        }
                    }
                }
            }
            return result;
        }

        internal static AlarmSubscription GetSubscription(string deviceId)
        {
            var sub = new AlarmSubscription { DeviceId = (deviceId ?? "").Trim(), Enabled = false, LastError = "", UpdatedAt = "" };
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT enabled, COALESCE(last_error, ''), updated_at FROM gb_alarm_subscription WHERE device_id = $device;";
                cmd.Parameters.AddWithValue("$device", sub.DeviceId);
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        sub.Enabled = reader.GetInt64(0) != 0;
                        sub.LastError = reader.GetString(1);
                        sub.UpdatedAt = reader.IsDBNull(2) ? "" : reader.GetString(2);
                    }
                }
            }
            return sub;
        }

        internal static void SetSubscription(string deviceId, bool enabled, string lastError)
        {
            string id = (deviceId ?? "").Trim();
            if (id.Length == 0) { return; }
            string now = DateTime.Now.ToString(TimeFmt);
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"INSERT INTO gb_alarm_subscription (device_id, enabled, last_error, updated_at)
VALUES ($device, $enabled, $error, $updated)
ON CONFLICT(device_id) DO UPDATE SET enabled = excluded.enabled, last_error = excluded.last_error, updated_at = excluded.updated_at;";
                    cmd.Parameters.AddWithValue("$device", id);
                    cmd.Parameters.AddWithValue("$enabled", enabled ? 1 : 0);
                    cmd.Parameters.AddWithValue("$error", lastError ?? "");
                    cmd.Parameters.AddWithValue("$updated", now);
                    cmd.ExecuteNonQuery();
                }
                return 0;
            });
        }

        private static void BindFilters(SqliteCommand cmd, string deviceId, string type, string keyword)
        {
            cmd.Parameters.AddWithValue("$device", deviceId);
            cmd.Parameters.AddWithValue("$type", (type ?? "").Trim());
            cmd.Parameters.AddWithValue("$kw", keyword);
        }

        /// <summary>设备上报的时间可能是 ISO（含 T/Z），统一成 yyyy-MM-dd HH:mm:ss，解析不了就取入库时间</summary>
        private static string NormalizeTime(string raw, string fallback)
        {
            if (string.IsNullOrWhiteSpace(raw)) { return fallback; }
            string text = raw.Trim().Replace('T', ' ').TrimEnd('Z');
            DateTime parsed;
            if (DateTime.TryParse(text, out parsed)) { return parsed.ToString(TimeFmt); }
            return text;
        }
    }
}
