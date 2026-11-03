using System;
using System.IO;
using Microsoft.Data.Sqlite;

namespace GB28181.Server.Data
{
    /// <summary>
    /// 平台业务库（SQLite：state/gb28181.db）。
    ///
    /// 放在 state/ 下是因为该目录在容器里是挂载卷（docker-compose 的 ./state:/app/state），
    /// 重新发布/重建容器不会丢设备、位置树、名称与标签等控制台维护的数据。
    /// 旧版本放在 Config/ 下，首次启动会自动迁移过去。
    /// 与流媒体探查计划库（Config/schedule.db）分开存放：那个库由探查任务独占。
    /// 迁移用 schema_version 表记录已应用的版本，保证同一份建表 SQL 不会重复执行。
    /// </summary>
    internal static class GbDatabase
    {
        /// <summary>当前 schema 版本，新增表/字段时 +1 并追加一段迁移 SQL</summary>
        internal const int SchemaVersion = 7;

        private static readonly object _lock = new object();
        private static bool _created;

        internal static string DbPath
        {
            get { return Path.Combine(AppContext.BaseDirectory, "state", "gb28181.db"); }
        }

        /// <summary>旧路径（镜像内 Config/）：仅用于首次启动时迁移到挂载卷</summary>
        private static string LegacyDbPath
        {
            get { return Path.Combine(AppContext.BaseDirectory, "Config", "gb28181.db"); }
        }

        internal static string ConnStr
        {
            get { return "Data Source=" + DbPath; }
        }

        /// <summary>建库 + 迁移；进程内只执行一次（多线程调用时串行等待第一次完成）。
        /// 建表/迁移是写操作，统一走串行写队列，避免与业务写入并发触发 SQLITE_BUSY。</summary>
        internal static void Ensure()
        {
            if (_created) { return; }
            lock (_lock)
            {
                if (_created) { return; }

                string dir = Path.GetDirectoryName(DbPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                // 旧版本把库放在 Config/（镜像内，重建容器即丢）：首次启动迁到 state/ 挂载卷
                try
                {
                    if (!File.Exists(DbPath) && File.Exists(LegacyDbPath))
                    {
                        File.Copy(LegacyDbPath, DbPath, false);
                    }
                }
                catch
                {
                    // 迁移失败不阻断启动，后续会新建空库
                }

                SqliteWriteQueue.Run(ConnStr, conn =>
                {
                    using (SqliteCommand cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS schema_version (
  version    INTEGER PRIMARY KEY,
  applied_at TEXT NOT NULL
);";
                        cmd.ExecuteNonQuery();
                    }

                    int current = CurrentVersion(conn);
                    if (current < 1)
                    {
                        ApplyMigration(conn, 1, V1);
                    }
                    if (current < 2)
                    {
                        ApplyMigration(conn, 2, V2);
                    }
                    if (current < 3)
                    {
                        ApplyMigration(conn, 3, V3);
                    }
                    if (current < 4)
                    {
                        ApplyMigration(conn, 4, V4);
                    }
                    if (current < 5)
                    {
                        ApplyMigration(conn, 5, V5);
                    }
                    if (current < 6)
                    {
                        ApplyMigration(conn, 6, V6);
                    }
                    if (current < 7)
                    {
                        ApplyMigration(conn, 7, V7);
                    }
                    // 后续版本在这里继续 if (current < 8) ApplyMigration(conn, 8, V8);
                });

                _created = true;
            }
        }

        /// <summary>打开一个已建库的连接，调用方负责 Dispose</summary>
        internal static SqliteConnection Open()
        {
            Ensure();
            SqliteConnection conn = new SqliteConnection(ConnStr);
            conn.Open();
            return conn;
        }

        private static int CurrentVersion(SqliteConnection conn)
        {
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_version;";
                object value = cmd.ExecuteScalar();
                return value == null || value == DBNull.Value ? 0 : Convert.ToInt32(value);
            }
        }

        private static void ApplyMigration(SqliteConnection conn, int version, string sql)
        {
            using (SqliteTransaction tx = conn.BeginTransaction())
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = sql;
                    cmd.ExecuteNonQuery();
                }
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT INTO schema_version(version, applied_at) VALUES($v, $t);";
                    cmd.Parameters.AddWithValue("$v", version);
                    cmd.Parameters.AddWithValue("$t", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
            }
        }

        /// <summary>v1：设备、通道、注册记录三张表</summary>
        private const string V1 = @"
CREATE TABLE IF NOT EXISTS gb_device (
  device_id      TEXT PRIMARY KEY,
  remote_ep      TEXT NULL,
  online         INTEGER NOT NULL DEFAULT 0,
  first_register TEXT NULL,
  last_register  TEXT NULL,
  last_keepalive TEXT NULL,
  last_message   TEXT NULL,
  updated_at     TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS gb_channel (
  channel_id    TEXT PRIMARY KEY,
  device_id     TEXT NOT NULL,
  name          TEXT NULL,
  manufacturer  TEXT NULL,
  model         TEXT NULL,
  owner         TEXT NULL,
  civil_code    TEXT NULL,
  address       TEXT NULL,
  parent_id     TEXT NULL,
  status        TEXT NULL,
  longitude     REAL NULL,
  latitude      REAL NULL,
  updated_at    TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_gb_channel_device ON gb_channel(device_id);

CREATE TABLE IF NOT EXISTS gb_registration (
  id          INTEGER PRIMARY KEY AUTOINCREMENT,
  device_id   TEXT NOT NULL,
  remote_ep   TEXT NULL,
  event       TEXT NOT NULL,
  occurred_at TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_gb_registration_device ON gb_registration(device_id, occurred_at);
";

        /// <summary>v2：SIP 信令追溯（设备通讯日志落库，重启后仍可查）</summary>
        private const string V2 = @"
CREATE TABLE IF NOT EXISTS gb_sip_trace (
  id          INTEGER PRIMARY KEY AUTOINCREMENT,
  device_id   TEXT NOT NULL,
  remote_ep   TEXT NULL,
  occurred_at TEXT NOT NULL,
  direction   TEXT NULL,
  method      TEXT NULL,
  cmd_type    TEXT NULL,
  summary     TEXT NULL
);

CREATE INDEX IF NOT EXISTS idx_gb_sip_trace_device ON gb_sip_trace(device_id, occurred_at);
CREATE INDEX IF NOT EXISTS idx_gb_sip_trace_time ON gb_sip_trace(occurred_at);
";

        /// <summary>
        /// v3：点播会话（实时/回放/下载）落库。
        /// state 只有两个值：PLAYING（媒体仍在推）和 ENDED（已回收，ended_at/end_reason 有值），
        /// 重启后 PLAYING 行不会有对应的 SIP 会话，启动时会统一收尾。
        /// </summary>
        private const string V3 = @"
CREATE TABLE IF NOT EXISTS gb_play_session (
  session_id    TEXT PRIMARY KEY,
  device_id     TEXT NOT NULL,
  business_type TEXT NOT NULL,
  media_ip      TEXT NULL,
  media_port    INTEGER NULL,
  ssrc          INTEGER NULL,
  started_at    TEXT NOT NULL,
  ended_at      TEXT NULL,
  end_reason    TEXT NULL,
  state         TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_gb_play_session_device ON gb_play_session(device_id, state);
CREATE INDEX IF NOT EXISTS idx_gb_play_session_state ON gb_play_session(state, started_at);
";

        /// <summary>
        /// v4：平台系统配置（key-value），目前用于「数据保留期」等可由控制台设置的项。
        /// </summary>
        private const string V4 = @"
CREATE TABLE IF NOT EXISTS gb_system_config (
  key        TEXT PRIMARY KEY,
  value      TEXT NULL,
  updated_at TEXT NOT NULL
);
";

        /// <summary>
        /// v5：gb_device 增加协议版本字段（设备上报 X-GB-Ver / 有效版本 / 版本来源）。
        /// </summary>
        private const string V5 = @"
ALTER TABLE gb_device ADD COLUMN reported_version TEXT NULL;
ALTER TABLE gb_device ADD COLUMN effective_version TEXT NULL;
ALTER TABLE gb_device ADD COLUMN effective_version_source TEXT NULL;
";

        /// <summary>
        /// v6：设备位置树（gb_location）+ 设备扩展字段（名称 alias / 所属位置 location_id / 标签 tags）。
        /// 这三个字段由控制台维护，不参与 SIP 注册流程。
        /// </summary>
        private const string V6 = @"
CREATE TABLE IF NOT EXISTS gb_location (
  id         INTEGER PRIMARY KEY AUTOINCREMENT,
  parent_id  INTEGER NULL,
  name       TEXT NOT NULL,
  sort_order INTEGER NOT NULL DEFAULT 0,
  created_at TEXT NOT NULL,
  updated_at TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_gb_location_parent ON gb_location(parent_id);

ALTER TABLE gb_device ADD COLUMN alias TEXT NULL;
ALTER TABLE gb_device ADD COLUMN location_id INTEGER NULL;
ALTER TABLE gb_device ADD COLUMN tags TEXT NULL;
";

        /// <summary>
        /// v7：操作日志落库（控制台接口调用流水），保留 30 天，可查历史。
        /// </summary>
        private const string V7 = @"
CREATE TABLE IF NOT EXISTS gb_operation_log (
  id          INTEGER PRIMARY KEY AUTOINCREMENT,
  time        TEXT NOT NULL,
  device_id   TEXT NULL,
  channel_id  TEXT NULL,
  action      TEXT NULL,
  method      TEXT NULL,
  status_code INTEGER NULL,
  success     INTEGER NOT NULL DEFAULT 1,
  latency_ms  INTEGER NULL,
  source      TEXT NULL,
  detail      TEXT NULL
);

CREATE INDEX IF NOT EXISTS idx_gb_oplog_time ON gb_operation_log(time);
CREATE INDEX IF NOT EXISTS idx_gb_oplog_device ON gb_operation_log(device_id, time);
";
    }
}
