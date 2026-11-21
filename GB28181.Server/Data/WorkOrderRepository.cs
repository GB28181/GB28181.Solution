using System;
using System.Collections.Generic;
using GB28181.Logger4Net;
using GB28181.Sys.XML;
using Microsoft.Data.Sqlite;

namespace GB28181.Server.Data
{
    /// <summary>一条客服工单（gb_work_order 一行，截图 BLOB 单独读取）</summary>
    internal sealed class WorkOrderRecord
    {
        public long Id { get; set; }
        public string Title { get; set; }
        /// <summary>工单类型：画面异常 / 设备故障 / 录像问题 / 其他</summary>
        public string Category { get; set; }
        /// <summary>优先级：低 / 中 / 高 / 紧急</summary>
        public string Priority { get; set; }
        /// <summary>来源，如「多屏直播」「自动」</summary>
        public string Source { get; set; }
        public string DeviceId { get; set; }
        public string DeviceName { get; set; }
        public string ChannelId { get; set; }
        public string ChannelName { get; set; }
        public string Content { get; set; }
        public string ImageType { get; set; }
        public bool HasImage { get; set; }
        /// <summary>pending=待处理，processing=处理中，done=已完成，closed=已关闭，rejected=已驳回</summary>
        public string Status { get; set; }
        public string Handler { get; set; }
        public string HandleNote { get; set; }
        public string CreatedBy { get; set; }
        public string CreatedAt { get; set; }
        public string UpdatedAt { get; set; }
        public string HandledAt { get; set; }
    }

    /// <summary>工单处理流水（gb_work_order_log 一行）</summary>
    internal sealed class WorkOrderLog
    {
        public long Id { get; set; }
        public long OrderId { get; set; }
        /// <summary>create / handle / reopen</summary>
        public string Action { get; set; }
        public string Status { get; set; }
        public string Operator { get; set; }
        public string Note { get; set; }
        public string CreatedAt { get; set; }
    }

    internal sealed class WorkOrderQueryResult
    {
        public List<WorkOrderRecord> Records { get; set; }
        public long Total { get; set; }
        public long Pending { get; set; }
        public long Processing { get; set; }
        public long Done { get; set; }
    }

    /// <summary>
    /// 客服工单读写：多屏直播「下工单」创建（含截图），控制台「客服工单」页查询与处理；
    /// 设备离线 / 报警上报时也会自动建单（来源=自动）。
    /// </summary>
    internal static class WorkOrderRepository
    {
        private static readonly ILog logger = LogManager.GetLogger("RpcServer");
        private const string TimeFmt = "yyyy-MM-dd HH:mm:ss";
        /// <summary>截图上限，避免控制台请求体过大（画布截图通常 100~300KB）</summary>
        private const int MaxImageBytes = 4 * 1024 * 1024;
        private const string AutoSource = "自动";
        private const string SystemUser = "系统自动";

        internal static long Create(string title, string category, string priority, string source,
            string deviceId, string deviceName, string channelId, string channelName,
            string content, string createdBy, string imageDataUrl, out string error)
        {
            error = "";
            string now = DateTime.Now.ToString(TimeFmt);
            byte[] image = null;
            string imageType = "";
            if (!string.IsNullOrWhiteSpace(imageDataUrl))
            {
                if (!TryParseDataUrl(imageDataUrl, out image, out imageType))
                {
                    error = "截图数据格式不正确";
                    return 0;
                }
                if (image.Length > MaxImageBytes)
                {
                    error = "截图文件过大，请重新截屏后再提交";
                    return 0;
                }
            }

            long id = 0;
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"INSERT INTO gb_work_order
(title, category, priority, source, device_id, device_name, channel_id, channel_name,
 content, image_type, image_data, status, created_by, created_at, updated_at)
VALUES ($title, $category, $priority, $source, $device, $deviceName, $channel, $channelName,
 $content, $imageType, $image, 'pending', $createdBy, $created, $updated)
RETURNING id;";
                    cmd.Parameters.AddWithValue("$title", Limit(title, 200));
                    cmd.Parameters.AddWithValue("$category", Limit(category, 40));
                    cmd.Parameters.AddWithValue("$priority", Limit(priority, 20));
                    cmd.Parameters.AddWithValue("$source", Limit(source, 40));
                    cmd.Parameters.AddWithValue("$device", Limit(deviceId, 64));
                    cmd.Parameters.AddWithValue("$deviceName", Limit(deviceName, 120));
                    cmd.Parameters.AddWithValue("$channel", Limit(channelId, 64));
                    cmd.Parameters.AddWithValue("$channelName", Limit(channelName, 120));
                    cmd.Parameters.AddWithValue("$content", Limit(content, 4000));
                    cmd.Parameters.AddWithValue("$imageType", image == null ? "" : imageType);
                    cmd.Parameters.AddWithValue("$image", (object)image ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$createdBy", Limit(createdBy, 64));
                    cmd.Parameters.AddWithValue("$created", now);
                    cmd.Parameters.AddWithValue("$updated", now);
                    object value = cmd.ExecuteScalar();
                    id = value == null || value == DBNull.Value ? 0 : Convert.ToInt64(value);
                }
                if (id > 0)
                {
                    InsertLog(conn, id, "create", "pending", createdBy, "创建工单", now);
                }
                return 0;
            });
            return id;
        }

        /// <summary>
        /// 自动建单（设备离线 / 报警）：同设备、同类型在 dedupeMinutes 内已有未完成工单时跳过，
        /// 避免设备反复上下线或报警持续上报时刷出大量重复工单。
        /// </summary>
        internal static long CreateAutoOrder(string title, string category, string priority,
            string deviceId, string deviceName, string content, int dedupeMinutes)
        {
            try
            {
                if (HasRecentOpenAuto(deviceId, category, dedupeMinutes))
                {
                    return 0;
                }
                string error;
                return Create(title, category, priority, AutoSource, deviceId, deviceName, "", "",
                    content, SystemUser, null, out error);
            }
            catch (Exception ex)
            {
                logger.Warn("自动工单创建失败: " + ex.Message);
                return 0;
            }
        }

        /// <summary>报警上报时自动建单（由 SIP 报警回调调用，异常不外抛）</summary>
        internal static void CreateFromAlarm(Alarm alarm)
        {
            if (alarm == null || string.IsNullOrWhiteSpace(alarm.DeviceID)) { return; }
            try
            {
                string deviceId = alarm.DeviceID.Trim();
                string type = alarm.InfoEx != null && !string.IsNullOrWhiteSpace(alarm.InfoEx.AlarmType)
                    ? alarm.InfoEx.AlarmType.Trim() : "报警";
                string now = DateTime.Now.ToString(TimeFmt);
                string alarmTime = string.IsNullOrWhiteSpace(alarm.AlarmTime) ? now : alarm.AlarmTime.Trim();
                string desc = string.IsNullOrWhiteSpace(alarm.AlarmDescription) ? "（无描述）" : alarm.AlarmDescription.Trim();
                string content = "报警时间：" + alarmTime + "\n报警类型：" + type + "\n报警描述：" + desc;
                CreateAutoOrder("设备报警：" + type, "设备故障", "高", deviceId, deviceId, content, 10);
            }
            catch (Exception ex)
            {
                logger.Warn("报警自动工单失败: " + ex.Message);
            }
        }

        internal static WorkOrderQueryResult Query(string status, string keyword, string handler,
            string startDate, string endDate, int limit, int offset)
        {
            string st = NormalizeStatus(status);
            string kw = string.IsNullOrWhiteSpace(keyword) ? "" : "%" + keyword.Trim() + "%";
            string who = string.IsNullOrWhiteSpace(handler) ? "" : "%" + handler.Trim() + "%";
            string start = NormalizeDate(startDate, false);
            string end = NormalizeDate(endDate, true);
            string filter = @"WHERE ($status = '' OR status = $status)
  AND ($kw = '' OR title LIKE $kw OR content LIKE $kw OR device_id LIKE $kw
       OR device_name LIKE $kw OR channel_id LIKE $kw OR channel_name LIKE $kw
       OR handler LIKE $kw OR created_by LIKE $kw)
  AND ($handler = '' OR handler LIKE $handler)
  AND ($start = '' OR created_at >= $start)
  AND ($end = '' OR created_at <= $end)";

            var result = new WorkOrderQueryResult { Records = new List<WorkOrderRecord>() };
            using (SqliteConnection conn = GbDatabase.Open())
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT COUNT(*) FROM gb_work_order " + filter + ";";
                    BindFilters(cmd, st, kw, who, start, end);
                    result.Total = Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
                }

                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"SELECT
  SUM(CASE WHEN status = 'pending' THEN 1 ELSE 0 END),
  SUM(CASE WHEN status = 'processing' THEN 1 ELSE 0 END),
  SUM(CASE WHEN status IN ('done', 'closed') THEN 1 ELSE 0 END)
FROM gb_work_order;";
                    using (SqliteDataReader reader = cmd.ExecuteReader())
                    {
                        if (reader.Read())
                        {
                            result.Pending = reader.IsDBNull(0) ? 0 : reader.GetInt64(0);
                            result.Processing = reader.IsDBNull(1) ? 0 : reader.GetInt64(1);
                            result.Done = reader.IsDBNull(2) ? 0 : reader.GetInt64(2);
                        }
                    }
                }

                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"SELECT id, title, category, priority, source, device_id, device_name,
channel_id, channel_name, content, image_type, CASE WHEN image_data IS NULL THEN 0 ELSE 1 END,
status, handler, handle_note, created_by, created_at, updated_at, handled_at
FROM gb_work_order " + filter + @" ORDER BY
  CASE status WHEN 'pending' THEN 0 WHEN 'processing' THEN 1 WHEN 'rejected' THEN 2 ELSE 3 END, id DESC
LIMIT $limit OFFSET $offset;";
                    BindFilters(cmd, st, kw, who, start, end);
                    cmd.Parameters.AddWithValue("$limit", Math.Max(1, limit));
                    cmd.Parameters.AddWithValue("$offset", Math.Max(0, offset));
                    using (SqliteDataReader reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            result.Records.Add(ReadRecord(reader));
                        }
                    }
                }
            }
            return result;
        }

        internal static WorkOrderRecord Get(long id)
        {
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT id, title, category, priority, source, device_id, device_name,
channel_id, channel_name, content, image_type, CASE WHEN image_data IS NULL THEN 0 ELSE 1 END,
status, handler, handle_note, created_by, created_at, updated_at, handled_at
FROM gb_work_order WHERE id = $id;";
                cmd.Parameters.AddWithValue("$id", id);
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    return reader.Read() ? ReadRecord(reader) : null;
                }
            }
        }

        internal static List<WorkOrderLog> GetLogs(long orderId)
        {
            var list = new List<WorkOrderLog>();
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT id, order_id, action, status, operator, note, created_at
FROM gb_work_order_log WHERE order_id = $id ORDER BY id;";
                cmd.Parameters.AddWithValue("$id", orderId);
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        list.Add(new WorkOrderLog
                        {
                            Id = reader.GetInt64(0),
                            OrderId = reader.GetInt64(1),
                            Action = reader.IsDBNull(2) ? "" : reader.GetString(2),
                            Status = reader.IsDBNull(3) ? "" : reader.GetString(3),
                            Operator = reader.IsDBNull(4) ? "" : reader.GetString(4),
                            Note = reader.IsDBNull(5) ? "" : reader.GetString(5),
                            CreatedAt = reader.IsDBNull(6) ? "" : reader.GetString(6)
                        });
                    }
                }
            }
            return list;
        }

        internal static byte[] GetImage(long id, out string contentType)
        {
            contentType = "image/jpeg";
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COALESCE(image_type, ''), image_data FROM gb_work_order WHERE id = $id;";
                cmd.Parameters.AddWithValue("$id", id);
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    if (!reader.Read() || reader.IsDBNull(1)) { return null; }
                    string type = reader.IsDBNull(0) ? "" : reader.GetString(0);
                    if (!string.IsNullOrWhiteSpace(type)) { contentType = type; }
                    return (byte[])reader.GetValue(1);
                }
            }
        }

        /// <summary>更新工单状态与处理信息，并追加一条处理流水；不存在时返回 false</summary>
        internal static bool Handle(long id, string status, string handler, string note, out string error)
        {
            error = "";
            string st = NormalizeStatus(status);
            if (st.Length == 0)
            {
                error = "状态不正确";
                return false;
            }

            WorkOrderRecord current = Get(id);
            if (current == null)
            {
                error = "工单不存在";
                return false;
            }

            string now = DateTime.Now.ToString(TimeFmt);
            string action = (st == "pending" && IsFinished(current.Status)) ? "reopen" : "handle";
            string logNote = string.IsNullOrWhiteSpace(note) ? "" : note.Trim();
            if (action == "reopen" && logNote.Length == 0) { logNote = "退回重开"; }
            if (logNote.Length == 0) { logNote = "状态更新为 " + st; }

            try
            {
                SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
                {
                    using (SqliteCommand cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = @"UPDATE gb_work_order
SET status = $status, handler = $handler,
    handle_note = CASE WHEN $note = '' THEN handle_note ELSE $note END,
    updated_at = $updated,
    handled_at = CASE WHEN $status IN ('done', 'closed', 'rejected') THEN $updated
                      WHEN $status = 'pending' THEN NULL
                      ELSE handled_at END
WHERE id = $id;";
                        cmd.Parameters.AddWithValue("$status", st);
                        cmd.Parameters.AddWithValue("$handler", Limit(handler, 64));
                        cmd.Parameters.AddWithValue("$note", Limit(note, 2000));
                        cmd.Parameters.AddWithValue("$updated", now);
                        cmd.Parameters.AddWithValue("$id", id);
                        cmd.ExecuteNonQuery();
                    }
                    InsertLog(conn, id, action, st, handler, logNote, now);
                    return 0;
                });
            }
            catch (Exception ex)
            {
                logger.Warn("工单处理失败: " + ex.Message);
                error = ex.Message;
                return false;
            }
            return true;
        }

        /// <summary>同设备同类型在指定分钟数内是否已有未完成的自动工单</summary>
        internal static bool HasRecentOpenAuto(string deviceId, string category, int minutes)
        {
            string since = DateTime.Now.AddMinutes(-Math.Max(1, minutes)).ToString(TimeFmt);
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT COUNT(*) FROM gb_work_order
WHERE device_id = $device AND category = $category AND source = $source
  AND status IN ('pending', 'processing') AND created_at >= $since;";
                cmd.Parameters.AddWithValue("$device", deviceId ?? "");
                cmd.Parameters.AddWithValue("$category", category ?? "");
                cmd.Parameters.AddWithValue("$source", AutoSource);
                cmd.Parameters.AddWithValue("$since", since);
                return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L) > 0;
            }
        }

        private static void InsertLog(SqliteConnection conn, long orderId, string action, string status,
            string operatorName, string note, string now)
        {
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"INSERT INTO gb_work_order_log (order_id, action, status, operator, note, created_at)
VALUES ($order, $action, $status, $operator, $note, $created);";
                cmd.Parameters.AddWithValue("$order", orderId);
                cmd.Parameters.AddWithValue("$action", action ?? "");
                cmd.Parameters.AddWithValue("$status", status ?? "");
                cmd.Parameters.AddWithValue("$operator", Limit(operatorName, 64));
                cmd.Parameters.AddWithValue("$note", Limit(note, 2000));
                cmd.Parameters.AddWithValue("$created", now);
                cmd.ExecuteNonQuery();
            }
        }

        private static WorkOrderRecord ReadRecord(SqliteDataReader reader)
        {
            return new WorkOrderRecord
            {
                Id = reader.GetInt64(0),
                Title = reader.IsDBNull(1) ? "" : reader.GetString(1),
                Category = reader.IsDBNull(2) ? "" : reader.GetString(2),
                Priority = reader.IsDBNull(3) ? "" : reader.GetString(3),
                Source = reader.IsDBNull(4) ? "" : reader.GetString(4),
                DeviceId = reader.IsDBNull(5) ? "" : reader.GetString(5),
                DeviceName = reader.IsDBNull(6) ? "" : reader.GetString(6),
                ChannelId = reader.IsDBNull(7) ? "" : reader.GetString(7),
                ChannelName = reader.IsDBNull(8) ? "" : reader.GetString(8),
                Content = reader.IsDBNull(9) ? "" : reader.GetString(9),
                ImageType = reader.IsDBNull(10) ? "" : reader.GetString(10),
                HasImage = !reader.IsDBNull(11) && reader.GetInt64(11) != 0,
                Status = reader.IsDBNull(12) ? "pending" : reader.GetString(12),
                Handler = reader.IsDBNull(13) ? "" : reader.GetString(13),
                HandleNote = reader.IsDBNull(14) ? "" : reader.GetString(14),
                CreatedBy = reader.IsDBNull(15) ? "" : reader.GetString(15),
                CreatedAt = reader.IsDBNull(16) ? "" : reader.GetString(16),
                UpdatedAt = reader.IsDBNull(17) ? "" : reader.GetString(17),
                HandledAt = reader.IsDBNull(18) ? "" : reader.GetString(18)
            };
        }

        private static void BindFilters(SqliteCommand cmd, string status, string keyword,
            string handler, string start, string end)
        {
            cmd.Parameters.AddWithValue("$status", status);
            cmd.Parameters.AddWithValue("$kw", keyword);
            cmd.Parameters.AddWithValue("$handler", handler);
            cmd.Parameters.AddWithValue("$start", start);
            cmd.Parameters.AddWithValue("$end", end);
        }

        /// <summary>状态只认 pending / processing / done / closed / rejected，空值表示全部</summary>
        private static string NormalizeStatus(string status)
        {
            string st = (status ?? "").Trim().ToLowerInvariant();
            switch (st)
            {
                case "pending":
                case "processing":
                case "done":
                case "closed":
                case "rejected":
                    return st;
                default:
                    return "";
            }
        }

        private static bool IsFinished(string status)
        {
            string st = (status ?? "").Trim().ToLowerInvariant();
            return st == "done" || st == "closed" || st == "rejected";
        }

        /// <summary>把 yyyy-MM-dd 补成整天范围；parse 失败返回空（不参与过滤）</summary>
        private static string NormalizeDate(string raw, bool endOfDay)
        {
            DateTime parsed;
            if (!DateTime.TryParse((raw ?? "").Trim(), out parsed)) { return ""; }
            return parsed.ToString("yyyy-MM-dd") + (endOfDay ? " 23:59:59" : " 00:00:00");
        }

        /// <summary>解析 data:image/jpeg;base64,... 形式的截图</summary>
        private static bool TryParseDataUrl(string dataUrl, out byte[] bytes, out string contentType)
        {
            bytes = null;
            contentType = "";
            string text = (dataUrl ?? "").Trim();
            int comma = text.IndexOf(',');
            if (comma <= 0) { return false; }
            string head = text.Substring(0, comma);
            if (head.IndexOf(";base64", StringComparison.OrdinalIgnoreCase) < 0) { return false; }
            int colon = head.IndexOf(':');
            int semi = head.IndexOf(';');
            if (colon >= 0 && semi > colon)
            {
                contentType = head.Substring(colon + 1, semi - colon - 1).Trim();
            }
            if (contentType.Length == 0) { contentType = "image/jpeg"; }
            try
            {
                bytes = Convert.FromBase64String(text.Substring(comma + 1));
            }
            catch
            {
                return false;
            }
            return bytes.Length > 0;
        }

        private static string Limit(string value, int max)
        {
            if (string.IsNullOrEmpty(value)) { return ""; }
            return value.Length > max ? value.Substring(0, max) : value;
        }
    }
}
