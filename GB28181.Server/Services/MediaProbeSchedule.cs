using System;
using System.Collections.Generic;
using System.IO;
using GB28181.Server.Data;
using Microsoft.Data.Sqlite;

namespace GB28181.Service.Protos.MediaServer
{
    /// <summary>
    /// 定时探查计划表（SQLite：Config/schedule.db）。
    ///
    /// 参考 GuPiaoWebServer 的做法：定时任务不写死在代码里，而由表驱动 ——
    /// 每台流媒体服务器一行，interval_seconds 决定它的探查周期（0 = 关闭）；
    /// 后台服务每隔几秒扫一次到期行并执行探测，last_probe_at 记录上次执行时间。
    /// </summary>
    internal static class MediaProbeSchedule
    {
        private static readonly object _lock = new object();
        private static bool _created;

        private static string DbPath
        {
            // 放到 state/（挂载卷）：发布重建容器不丢探查计划
            get { return Path.Combine(AppContext.BaseDirectory, "state", "schedule.db"); }
        }

        private static string LegacyDbPath
        {
            get { return Path.Combine(AppContext.BaseDirectory, "Config", "schedule.db"); }
        }

        private static string ConnStr
        {
            get { return "Data Source=" + DbPath; }
        }

        /// <summary>供后台服务显式初始化（内部方法都会自行 Ensure，这里主要让启动日志更有意义）</summary>
        internal static void EnsureCreated()
        {
            Ensure();
        }

        /// <summary>建库建表（进程内只做一次）；建表是写操作，走串行写队列</summary>
        private static void Ensure()
        {
            if (_created) return;
            lock (_lock)
            {
                if (_created) return;
                var dir = Path.GetDirectoryName(DbPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                // 旧版本在 Config/（镜像内）：首次启动迁到 state/ 挂载卷
                try
                {
                    if (!File.Exists(DbPath) && File.Exists(LegacyDbPath))
                    {
                        File.Copy(LegacyDbPath, DbPath, false);
                    }
                }
                catch
                {
                }
                SqliteWriteQueue.Run(ConnStr, conn =>
                {
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS probe_schedule (
  server_id        TEXT PRIMARY KEY,
  interval_seconds INTEGER NOT NULL DEFAULT 30,
  enabled          INTEGER NOT NULL DEFAULT 1,
  last_probe_at    TEXT NULL,
  last_result      TEXT NULL
);";
                        cmd.ExecuteNonQuery();
                    }
                });
                _created = true;
            }
        }

        /// <summary>确保某台服务器有计划行；已存在则保留原间隔（不覆盖页面上的设置）</summary>
        internal static void EnsureRow(string serverId, int defaultInterval)
        {
            if (string.IsNullOrEmpty(serverId)) return;
            Ensure();
            SqliteWriteQueue.Run(ConnStr, conn =>
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "INSERT OR IGNORE INTO probe_schedule(server_id, interval_seconds, enabled) VALUES($id, $iv, 1);";
                    cmd.Parameters.AddWithValue("$id", serverId);
                    cmd.Parameters.AddWithValue("$iv", Math.Max(0, defaultInterval));
                    cmd.ExecuteNonQuery();
                }
            });
        }

        /// <summary>新增/修改服务器时写入探查间隔（0 = 关闭定时探查）</summary>
        internal static void Upsert(string serverId, int intervalSeconds)
        {
            if (string.IsNullOrEmpty(serverId)) return;
            Ensure();
            SqliteWriteQueue.Run(ConnStr, conn =>
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"
INSERT INTO probe_schedule(server_id, interval_seconds, enabled)
VALUES($id, $iv, $en)
ON CONFLICT(server_id) DO UPDATE SET interval_seconds = $iv, enabled = $en;";
                    cmd.Parameters.AddWithValue("$id", serverId);
                    cmd.Parameters.AddWithValue("$iv", Math.Max(0, intervalSeconds));
                    cmd.Parameters.AddWithValue("$en", intervalSeconds > 0 ? 1 : 0);
                    cmd.ExecuteNonQuery();
                }
            });
        }

        internal static void Remove(string serverId)
        {
            if (string.IsNullOrEmpty(serverId)) return;
            Ensure();
            SqliteWriteQueue.Run(ConnStr, conn =>
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM probe_schedule WHERE server_id=$id;";
                    cmd.Parameters.AddWithValue("$id", serverId);
                    cmd.ExecuteNonQuery();
                }
            });
        }

        /// <summary>serverId → 探查间隔（秒）；0 表示该服务器的定时探查已关闭</summary>
        internal static Dictionary<string, int> GetIntervals()
        {
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            Ensure();
            lock (_lock)
            {
                using (var conn = new SqliteConnection(ConnStr))
                {
                    conn.Open();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = "SELECT server_id, interval_seconds, enabled FROM probe_schedule;";
                        using (var rd = cmd.ExecuteReader())
                        {
                            while (rd.Read())
                            {
                                map[rd.GetString(0)] = rd.GetInt32(2) == 0 ? 0 : rd.GetInt32(1);
                            }
                        }
                    }
                }
            }
            return map;
        }

        /// <summary>取已到期的服务器 id（enabled=1、interval&gt;0 且距上次探查已达间隔）</summary>
        internal static List<string> GetDueIds()
        {
            var list = new List<string>();
            var now = DateTime.UtcNow;
            Ensure();
            lock (_lock)
            {
                using (var conn = new SqliteConnection(ConnStr))
                {
                    conn.Open();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = "SELECT server_id, interval_seconds, last_probe_at FROM probe_schedule WHERE enabled=1 AND interval_seconds>0;";
                        using (var rd = cmd.ExecuteReader())
                        {
                            while (rd.Read())
                            {
                                string id = rd.GetString(0);
                                int interval = rd.GetInt32(1);
                                if (rd.IsDBNull(2))
                                {
                                    list.Add(id);
                                    continue;
                                }
                                DateTime last;
                                if (!DateTime.TryParse(rd.GetString(2), null,
                                        System.Globalization.DateTimeStyles.RoundtripKind, out last))
                                {
                                    list.Add(id);
                                    continue;
                                }
                                if ((now - last.ToUniversalTime()).TotalSeconds >= interval)
                                {
                                    list.Add(id);
                                }
                            }
                        }
                    }
                }
            }
            return list;
        }

        /// <summary>记录一次探查结果（手动探测与定时探测都会调用）</summary>
        internal static void MarkRun(string serverId, bool online, string result)
        {
            if (string.IsNullOrEmpty(serverId)) return;
            Ensure();
            SqliteWriteQueue.Run(ConnStr, conn =>
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "UPDATE probe_schedule SET last_probe_at=$at, last_result=$r WHERE server_id=$id;";
                    cmd.Parameters.AddWithValue("$at", DateTime.UtcNow.ToString("o"));
                    cmd.Parameters.AddWithValue("$r", (online ? "在线：" : "离线：") + (result ?? string.Empty));
                    cmd.Parameters.AddWithValue("$id", serverId);
                    cmd.ExecuteNonQuery();
                }
            });
        }
    }
}
