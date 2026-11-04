using System;
using System.Collections.Generic;
using System.IO;
using GB28181.Server.Data;
using Microsoft.Data.Sqlite;

namespace GB28181.Service.Protos.MediaServer
{
    /// <summary>
    /// 定时探查计划表（主库 gb28181.db 的 gb_probe_schedule，state 挂载卷）。
    ///
    /// 参考 GuPiaoWebServer 的做法：定时任务不写死在代码里，而由表驱动 ——
    /// 每台流媒体服务器一行，interval_seconds 决定它的探查周期（0 = 关闭）；
    /// 后台服务每隔几秒扫一次到期行并执行探测，last_probe_at 记录上次执行时间。
    ///
    /// 升级兼容：早期版本放在独立的 state/schedule.db（更早是 Config/schedule.db），
    /// 首次启动会把旧数据导入主库，之后不再读旧文件。
    /// </summary>
    internal static class MediaProbeSchedule
    {
        private static readonly object _lock = new object();
        private static bool _ready;

        private static string LegacyStateDbPath
        {
            get { return Path.Combine(AppContext.BaseDirectory, "state", "schedule.db"); }
        }

        private static string LegacyConfigDbPath
        {
            get { return Path.Combine(AppContext.BaseDirectory, "Config", "schedule.db"); }
        }

        /// <summary>供后台服务显式初始化（内部方法都会自行 Ensure，这里主要让启动日志更有意义）</summary>
        internal static void EnsureCreated()
        {
            Ensure();
        }

        /// <summary>确保表存在，并把旧 schedule.db 的数据导入一次（幂等）</summary>
        private static void Ensure()
        {
            if (_ready) { return; }
            lock (_lock)
            {
                if (_ready) { return; }
                GbDatabase.Ensure();

                try
                {
                    ImportFromLegacyIfEmpty();
                }
                catch (Exception ex)
                {
                    GB28181.Logger4Net.LogManager.GetLogger("RpcServer")
                        .Warn("导入旧 schedule.db 失败（忽略）: " + ex.Message);
                }
                _ready = true;
            }
        }

        /// <summary>旧 schedule.db（state 优先，其次镜像内 Config/）存在且新表为空时，把旧行拷贝过来</summary>
        private static void ImportFromLegacyIfEmpty()
        {
            string legacy = File.Exists(LegacyStateDbPath) ? LegacyStateDbPath
                          : (File.Exists(LegacyConfigDbPath) ? LegacyConfigDbPath : null);
            if (legacy == null) { return; }

            int existing;
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM gb_probe_schedule;";
                existing = Convert.ToInt32(cmd.ExecuteScalar());
            }
            if (existing > 0) { return; }

            using (SqliteConnection legacyConn = new SqliteConnection("Data Source=" + legacy))
            {
                legacyConn.Open();
                using (SqliteCommand read = legacyConn.CreateCommand())
                {
                    read.CommandText = "SELECT server_id, interval_seconds, enabled, last_probe_at, last_result FROM probe_schedule;";
                    using (SqliteDataReader rd = read.ExecuteReader())
                    {
                        while (rd.Read())
                        {
                            string serverId = rd.GetString(0);
                            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
                            {
                                using (SqliteCommand ins = conn.CreateCommand())
                                {
                                    ins.CommandText = @"INSERT OR IGNORE INTO gb_probe_schedule
(server_id, interval_seconds, enabled, last_probe_at, last_result)
VALUES($id, $iv, $en, $at, $r);";
                                    ins.Parameters.AddWithValue("$id", serverId);
                                    ins.Parameters.AddWithValue("$iv", rd.GetInt32(1));
                                    ins.Parameters.AddWithValue("$en", rd.GetInt32(2));
                                    ins.Parameters.AddWithValue("$at",
                                        rd.IsDBNull(3) ? (object)DBNull.Value : rd.GetString(3));
                                    ins.Parameters.AddWithValue("$r",
                                        rd.IsDBNull(4) ? (object)DBNull.Value : rd.GetString(4));
                                    ins.ExecuteNonQuery();
                                }
                            });
                        }
                    }
                }
            }
            GB28181.Logger4Net.LogManager.GetLogger("RpcServer")
                .Info("已将旧 schedule.db 的探查计划导入主库 gb28181.db");
        }

        /// <summary>确保某台服务器有计划行；已存在则保留原间隔（不覆盖页面上的设置）</summary>
        internal static void EnsureRow(string serverId, int defaultInterval)
        {
            if (string.IsNullOrEmpty(serverId)) { return; }
            Ensure();
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "INSERT OR IGNORE INTO gb_probe_schedule(server_id, interval_seconds, enabled) VALUES($id, $iv, 1);";
                    cmd.Parameters.AddWithValue("$id", serverId);
                    cmd.Parameters.AddWithValue("$iv", Math.Max(0, defaultInterval));
                    cmd.ExecuteNonQuery();
                }
            });
        }

        /// <summary>新增/修改服务器时写入探查间隔（0 = 关闭定时探查）</summary>
        internal static void Upsert(string serverId, int intervalSeconds)
        {
            if (string.IsNullOrEmpty(serverId)) { return; }
            Ensure();
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"
INSERT INTO gb_probe_schedule(server_id, interval_seconds, enabled)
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
            if (string.IsNullOrEmpty(serverId)) { return; }
            Ensure();
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM gb_probe_schedule WHERE server_id=$id;";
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
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT server_id, interval_seconds, enabled FROM gb_probe_schedule;";
                using (SqliteDataReader rd = cmd.ExecuteReader())
                {
                    while (rd.Read())
                    {
                        map[rd.GetString(0)] = rd.GetInt32(2) == 0 ? 0 : rd.GetInt32(1);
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
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT server_id, interval_seconds, last_probe_at FROM gb_probe_schedule WHERE enabled=1 AND interval_seconds>0;";
                using (SqliteDataReader rd = cmd.ExecuteReader())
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
            return list;
        }

        /// <summary>记录一次探查结果（手动探测与定时探测都会调用）</summary>
        internal static void MarkRun(string serverId, bool online, string result)
        {
            if (string.IsNullOrEmpty(serverId)) { return; }
            Ensure();
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "UPDATE gb_probe_schedule SET last_probe_at=$at, last_result=$r WHERE server_id=$id;";
                    cmd.Parameters.AddWithValue("$at", DateTime.UtcNow.ToString("o"));
                    cmd.Parameters.AddWithValue("$r", (online ? "在线：" : "离线：") + (result ?? string.Empty));
                    cmd.Parameters.AddWithValue("$id", serverId);
                    cmd.ExecuteNonQuery();
                }
            });
        }
    }
}
