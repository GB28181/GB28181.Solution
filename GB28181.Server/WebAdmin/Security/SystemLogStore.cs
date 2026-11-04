using System;
using System.Collections.Generic;
using System.Text;
using GB28181.Server.Data;
using Microsoft.Data.Sqlite;

namespace GB28181.Server.WebAdmin.Security
{
    /// <summary>一条系统操作日志：登录/登出、账号与角色的增删改等控制台后台操作。</summary>
    public sealed class SystemLogEntry
    {
        public long Id { get; set; }
        public string Time { get; set; }
        public long UserId { get; set; }
        public string Username { get; set; }
        public string DisplayName { get; set; }
        public string Action { get; set; }
        public string ActionName { get; set; }
        public string Result { get; set; }
        public string Detail { get; set; }
        public string Ip { get; set; }
        public string UserAgent { get; set; }
    }

    /// <summary>
    /// 系统操作日志（gb_system_log）：登录成功/失败、登出、用户与角色变更。
    /// 与「控制台接口调用流水（gb_operation_log）」区分：这里只记"谁在什么时候做了什么后台操作"。
    /// 保留 180 天，写入时按 500 条频率顺带清理。
    /// </summary>
    public static class SystemLogStore
    {
        public const int RetentionDays = 180;
        private const string TimeFmt = "yyyy-MM-dd HH:mm:ss";
        private static readonly object _lock = new object();
        private static long _insertedSinceCleanup;

        public static void Add(SystemLogEntry entry)
        {
            if (entry == null) { return; }
            string time = string.IsNullOrEmpty(entry.Time) ? DateTime.Now.ToString(TimeFmt) : entry.Time;

            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"INSERT INTO gb_system_log(time, user_id, username, display_name, action, action_name, result, detail, ip, user_agent)
VALUES($t, $uid, $u, $d, $a, $an, $r, $dtl, $ip, $ua);";
                    cmd.Parameters.AddWithValue("$t", time);
                    cmd.Parameters.AddWithValue("$uid", entry.UserId);
                    cmd.Parameters.AddWithValue("$u", Limit(entry.Username, 64));
                    cmd.Parameters.AddWithValue("$d", Limit(entry.DisplayName, 64));
                    cmd.Parameters.AddWithValue("$a", Limit(entry.Action, 64));
                    cmd.Parameters.AddWithValue("$an", Limit(entry.ActionName, 64));
                    cmd.Parameters.AddWithValue("$r", Limit(entry.Result, 16));
                    cmd.Parameters.AddWithValue("$dtl", Limit(entry.Detail, 500));
                    cmd.Parameters.AddWithValue("$ip", Limit(entry.Ip, 64));
                    cmd.Parameters.AddWithValue("$ua", Limit(entry.UserAgent, 300));
                    cmd.ExecuteNonQuery();
                }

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
                        del.CommandText = "DELETE FROM gb_system_log WHERE time < datetime('now', 'localtime', ?1);";
                        del.Parameters.AddWithValue("?1", "-" + RetentionDays + " days");
                        del.ExecuteNonQuery();
                    }
                }
                catch
                {
                }
            });
        }

        /// <summary>分页查询，最新的在前；返回列表与总数</summary>
        public static List<SystemLogEntry> Query(string keyword, string action, string result,
            string startDate, string endDate, int page, int pageSize, out int total)
        {
            if (page <= 0) { page = 1; }
            if (pageSize <= 0) { pageSize = 20; }
            if (pageSize > 200) { pageSize = 200; }

            var where = new List<string>();
            var parameters = new List<SqliteParameter>();

            string kw = (keyword ?? "").Trim();
            if (kw.Length > 0)
            {
                where.Add("(COALESCE(username,'') || ' ' || COALESCE(display_name,'') || ' ' || COALESCE(action_name,'') || ' ' || COALESCE(detail,'') || ' ' || COALESCE(ip,'')) LIKE $kw");
                parameters.Add(new SqliteParameter("$kw", "%" + kw + "%"));
            }
            if (!string.IsNullOrWhiteSpace(action))
            {
                where.Add("action = $a");
                parameters.Add(new SqliteParameter("$a", action.Trim()));
            }
            if (!string.IsNullOrWhiteSpace(result))
            {
                where.Add("result = $r");
                parameters.Add(new SqliteParameter("$r", result.Trim()));
            }
            if (!string.IsNullOrWhiteSpace(startDate))
            {
                where.Add("time >= $start");
                parameters.Add(new SqliteParameter("$start", startDate.Trim() + " 00:00:00"));
            }
            if (!string.IsNullOrWhiteSpace(endDate))
            {
                where.Add("time <= $end");
                parameters.Add(new SqliteParameter("$end", endDate.Trim() + " 23:59:59"));
            }

            string whereSql = where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "";
            var list = new List<SystemLogEntry>();

            using (SqliteConnection conn = GbDatabase.Open())
            {
                using (SqliteCommand countCmd = conn.CreateCommand())
                {
                    countCmd.CommandText = "SELECT COUNT(*) FROM gb_system_log" + whereSql + ";";
                    countCmd.Parameters.AddRange(CloneParameters(parameters));
                    object v = countCmd.ExecuteScalar();
                    total = v == null || v == DBNull.Value ? 0 : Convert.ToInt32(v);
                }

                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"SELECT id, time, COALESCE(user_id, 0), COALESCE(username, ''), COALESCE(display_name, ''),
       COALESCE(action, ''), COALESCE(action_name, ''), COALESCE(result, ''), COALESCE(detail, ''),
       COALESCE(ip, ''), COALESCE(user_agent, '')
FROM gb_system_log" + whereSql + " ORDER BY id DESC LIMIT $lim OFFSET $off;";
                    cmd.Parameters.AddRange(CloneParameters(parameters));
                    cmd.Parameters.AddWithValue("$lim", pageSize);
                    cmd.Parameters.AddWithValue("$off", (page - 1) * pageSize);
                    using (SqliteDataReader reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            list.Add(new SystemLogEntry
                            {
                                Id = reader.GetInt64(0),
                                Time = reader.IsDBNull(1) ? "" : reader.GetString(1),
                                UserId = reader.GetInt64(2),
                                Username = reader.IsDBNull(3) ? "" : reader.GetString(3),
                                DisplayName = reader.IsDBNull(4) ? "" : reader.GetString(4),
                                Action = reader.IsDBNull(5) ? "" : reader.GetString(5),
                                ActionName = reader.IsDBNull(6) ? "" : reader.GetString(6),
                                Result = reader.IsDBNull(7) ? "" : reader.GetString(7),
                                Detail = reader.IsDBNull(8) ? "" : reader.GetString(8),
                                Ip = reader.IsDBNull(9) ? "" : reader.GetString(9),
                                UserAgent = reader.IsDBNull(10) ? "" : reader.GetString(10)
                            });
                        }
                    }
                }
            }
            return list;
        }

        /// <summary>下拉用的操作类型清单（历史里出现过的）</summary>
        public static List<string> LoadActions()
        {
            var list = new List<string>();
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT DISTINCT action FROM gb_system_log WHERE COALESCE(action,'') <> '' ORDER BY action;";
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read()) { list.Add(reader.GetString(0)); }
                }
            }
            return list;
        }

        private static SqliteParameter[] CloneParameters(List<SqliteParameter> source)
        {
            var result = new SqliteParameter[source.Count];
            for (int i = 0; i < source.Count; i++)
            {
                result[i] = new SqliteParameter(source[i].ParameterName, source[i].Value);
            }
            return result;
        }

        private static string Limit(string value, int max)
        {
            if (string.IsNullOrEmpty(value)) { return ""; }
            return value.Length > max ? value.Substring(0, max) : value;
        }
    }
}
