using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using GB28181.Logger4Net;
using GB28181.Servers.SIPMonitor;
using Microsoft.Data.Sqlite;

namespace GB28181.Server.Data
{
    /// <summary>
    /// <see cref="LiveSessionStore"/> 的 SQLite 后端：把点播会话（补发 BYE 用）写入主库
    /// gb28181.db 的 gb_live_session 表（state 挂载卷），与设备/账号/配置统一备份迁移。
    /// 首次使用时把旧的 state/live_sessions.json 导入一次，之后不再读该文件。
    /// </summary>
    internal sealed class SqliteLiveSessionBackend : LiveSessionStore.IPersistBackend
    {
        private static readonly ILog logger = LogManager.GetLogger("RpcServer");
        private static readonly object _importLock = new object();
        private static bool _imported;

        public List<LiveSessionStore.Record> Load()
        {
            GbDatabase.Ensure();
            ImportLegacyJsonOnce();

            var list = new List<LiveSessionStore.Record>();
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT session_id, device_id, cseq, COALESCE(from_tag, ''), COALESCE(to_tag, ''), created_at
FROM gb_live_session;";
                using (SqliteDataReader rd = cmd.ExecuteReader())
                {
                    while (rd.Read())
                    {
                        list.Add(new LiveSessionStore.Record
                        {
                            CallId = rd.GetString(0),
                            DeviceId = rd.GetString(1),
                            CSeq = rd.GetInt32(2),
                            FromTag = rd.GetString(3),
                            ToTag = rd.GetString(4),
                            Created = ParseTime(rd.GetString(5))
                        });
                    }
                }
            }
            return list;
        }

        public void Upsert(LiveSessionStore.Record record)
        {
            if (record == null || string.IsNullOrEmpty(record.CallId)) { return; }
            GbDatabase.Ensure();
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"INSERT INTO gb_live_session(session_id, device_id, cseq, from_tag, to_tag, created_at)
VALUES($id, $d, $s, $f, $t, $c)
ON CONFLICT(session_id) DO UPDATE SET device_id=$d, cseq=$s, from_tag=$f, to_tag=$t, created_at=$c;";
                    cmd.Parameters.AddWithValue("$id", record.CallId);
                    cmd.Parameters.AddWithValue("$d", record.DeviceId ?? "");
                    cmd.Parameters.AddWithValue("$s", record.CSeq);
                    cmd.Parameters.AddWithValue("$f", (object)record.FromTag ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$t", (object)record.ToTag ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$c", record.Created.ToString("o"));
                    cmd.ExecuteNonQuery();
                }
            });
        }

        public void Remove(string callId)
        {
            if (string.IsNullOrEmpty(callId)) { return; }
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM gb_live_session WHERE session_id = $id;";
                    cmd.Parameters.AddWithValue("$id", callId);
                    cmd.ExecuteNonQuery();
                }
            });
        }

        /// <summary>旧 live_sessions.json → 主库（表为空时才导入；幂等）</summary>
        private void ImportLegacyJsonOnce()
        {
            lock (_importLock)
            {
                if (_imported) { return; }
                string path = Path.Combine(AppContext.BaseDirectory, "state", "live_sessions.json");
                if (!File.Exists(path)) { _imported = true; return; }

                int existing;
                using (SqliteConnection conn = GbDatabase.Open())
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT COUNT(*) FROM gb_live_session;";
                    existing = Convert.ToInt32(cmd.ExecuteScalar());
                }
                if (existing > 0) { _imported = true; return; }

                try
                {
                    var list = JsonSerializer.Deserialize<List<LiveSessionStore.Record>>(File.ReadAllText(path));
                    int imported = 0;
                    if (list != null)
                    {
                        foreach (LiveSessionStore.Record r in list)
                        {
                            if (r == null || string.IsNullOrEmpty(r.CallId)) { continue; }
                            Upsert(r);
                            imported++;
                        }
                    }
                    if (imported > 0)
                    {
                        logger.Info("已将旧 live_sessions.json 的 " + imported + " 条会话记录导入主库 gb28181.db");
                    }
                }
                catch (Exception ex)
                {
                    logger.Warn("导入旧 live_sessions.json 失败（忽略）: " + ex.Message);
                }
                _imported = true;
            }
        }

        private static DateTime ParseTime(string value)
        {
            DateTime result;
            return DateTime.TryParse(value, null, System.Globalization.DateTimeStyles.RoundtripKind, out result)
                ? result : DateTime.MinValue;
        }
    }
}
