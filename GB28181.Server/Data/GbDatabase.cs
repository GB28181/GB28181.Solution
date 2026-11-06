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
    /// 流媒体定时探查计划（v10 前独立 schedule.db）与点播会话补发 BYE 记录（v10 前 live_sessions.json）
    /// 自 v10 起也并入本库，统一备份与迁移。
    /// 迁移用 schema_version 表记录已应用的版本，保证同一份建表 SQL 不会重复执行。
    /// </summary>
    internal static class GbDatabase
    {
        /// <summary>当前 schema 版本，新增表/字段时 +1 并追加一段迁移 SQL</summary>
        internal const int SchemaVersion = 17;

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
                    if (current < 8)
                    {
                        ApplyMigration(conn, 8, V8);
                    }
                    if (current < 9)
                    {
                        ApplyMigration(conn, 9, V9);
                    }
                    if (current < 10)
                    {
                        ApplyMigration(conn, 10, V10);
                    }
                    if (current < 11)
                    {
                        ApplyMigration(conn, 11, V11);
                    }
                    if (current < 12)
                    {
                        ApplyMigration(conn, 12, V12);
                    }
                    if (current < 13)
                    {
                        ApplyMigration(conn, 13, V13);
                    }
                    if (current < 14)
                    {
                        ApplyMigration(conn, 14, V14);
                    }
                    if (current < 15)
                    {
                        ApplyMigration(conn, 15, V15);
                    }
                    if (current < 16)
                    {
                        ApplyMigration(conn, 16, V16);
                    }
                    if (current < 17)
                    {
                        ApplyMigration(conn, 17, V17);
                    }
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

        /// <summary>
        /// v8：设备最近一次「离线后重新上线」的时间（控制台显示“上线时间”）。
        /// </summary>
        private const string V8 = @"
ALTER TABLE gb_device ADD COLUMN online_since TEXT NULL;
";

        /// <summary>
        /// v9：控制台登录与权限（角色 / 用户 / 登录会话）+ 系统操作日志。
        /// 角色权限存菜单路径逗号串，"*" 表示全部；用户、角色删除只做物理删除，日志保留。
        /// </summary>
        private const string V9 = @"
CREATE TABLE IF NOT EXISTS gb_role (
  code        TEXT PRIMARY KEY,
  name        TEXT NOT NULL,
  description TEXT NULL,
  permissions TEXT NULL,
  builtin     INTEGER NOT NULL DEFAULT 0,
  enabled     INTEGER NOT NULL DEFAULT 1,
  created_at  TEXT NOT NULL,
  updated_at  TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS gb_user (
  id            INTEGER PRIMARY KEY AUTOINCREMENT,
  username      TEXT NOT NULL UNIQUE,
  password_hash TEXT NOT NULL,
  display_name  TEXT NULL,
  role_code     TEXT NOT NULL,
  enabled       INTEGER NOT NULL DEFAULT 1,
  created_at    TEXT NOT NULL,
  updated_at    TEXT NOT NULL,
  last_login_at TEXT NULL
);

CREATE INDEX IF NOT EXISTS idx_gb_user_role ON gb_user(role_code);

CREATE TABLE IF NOT EXISTS gb_user_session (
  token      TEXT PRIMARY KEY,
  user_id    INTEGER NOT NULL,
  created_at TEXT NOT NULL,
  expires_at TEXT NOT NULL,
  ip         TEXT NULL,
  user_agent TEXT NULL
);

CREATE INDEX IF NOT EXISTS idx_gb_session_expires ON gb_user_session(expires_at);

CREATE TABLE IF NOT EXISTS gb_system_log (
  id          INTEGER PRIMARY KEY AUTOINCREMENT,
  time        TEXT NOT NULL,
  user_id     INTEGER NULL,
  username    TEXT NULL,
  display_name TEXT NULL,
  action      TEXT NOT NULL,
  action_name TEXT NULL,
  result      TEXT NULL,
  detail      TEXT NULL,
  ip          TEXT NULL,
  user_agent  TEXT NULL
);

CREATE INDEX IF NOT EXISTS idx_gb_syslog_time ON gb_system_log(time);
CREATE INDEX IF NOT EXISTS idx_gb_syslog_action ON gb_system_log(action);
";

        /// <summary>
        /// v10：把原来独立的 schedule.db（流媒体定时探查计划）与 live_sessions.json（点播会话补发 BYE 记录）
        /// 并入主库 gb28181.db（state 挂载卷），统一备份与迁移；旧文件数据在启动时自动导入，之后不再读取。
        /// </summary>
        private const string V10 = @"
CREATE TABLE IF NOT EXISTS gb_probe_schedule (
  server_id        TEXT PRIMARY KEY,
  interval_seconds INTEGER NOT NULL DEFAULT 30,
  enabled          INTEGER NOT NULL DEFAULT 1,
  last_probe_at    TEXT NULL,
  last_result      TEXT NULL
);

CREATE TABLE IF NOT EXISTS gb_live_session (
  session_id  TEXT PRIMARY KEY,
  device_id   TEXT NOT NULL,
  cseq        INTEGER NOT NULL DEFAULT 0,
  from_tag    TEXT NULL,
  to_tag      TEXT NULL,
  created_at  TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_gb_live_session_device ON gb_live_session(device_id);
";

        /// <summary>
        /// v11：gb_device 增加设备形态字段（normal=普通设备 / virtual=虚拟设备）。
        /// 历史数据按「虚拟设备」标签与「模拟设备组」位置回填，其余一律按普通设备处理。
        /// </summary>
        private const string V11 = @"
ALTER TABLE gb_device ADD COLUMN device_form TEXT NOT NULL DEFAULT 'normal';

UPDATE gb_device SET device_form = 'virtual'
WHERE IFNULL(tags, '') LIKE '%虚拟设备%'
   OR location_id IN (SELECT id FROM gb_location WHERE name = '模拟设备组');
";

        /// <summary>
        /// v12：云录像计划（按通道一条）。slots 用 7×48 的 0/1 串表示周一至周日、
        /// 每 30 分钟一格的录像时段，长度固定 336；页面只负责编辑，执行由节点侧录像能力承担。
        /// </summary>
        private const string V12 = @"
CREATE TABLE IF NOT EXISTS gb_record_plan (
  channel_id  TEXT PRIMARY KEY,
  device_id   TEXT NULL,
  name        TEXT NULL,
  enabled     INTEGER NOT NULL DEFAULT 1,
  description TEXT NULL,
  slots       TEXT NULL,
  updated_at  TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_gb_record_plan_device ON gb_record_plan(device_id);
";

        /// <summary>
        /// v13：设备级联（向 SIP 上级平台注册）。一行代表一个上级平台，
        /// 本平台以「本平台 ID」作为 SIP 用户向上级发起 REGISTER；
        /// 共享通道用逗号分隔的通道编码，空串表示共享全部普通设备通道。
        /// </summary>
        private const string V13 = @"
CREATE TABLE IF NOT EXISTS gb_cascade_platform (
  id                 INTEGER PRIMARY KEY AUTOINCREMENT,
  name               TEXT NOT NULL,
  upper_id           TEXT NOT NULL,
  upper_domain       TEXT NOT NULL,
  upper_addr         TEXT NOT NULL,
  upper_port         INTEGER NOT NULL DEFAULT 5060,
  transport          TEXT NOT NULL DEFAULT 'UDP',
  auth_user          TEXT NULL,
  auth_password      TEXT NULL,
  local_id           TEXT NULL,
  local_ip           TEXT NULL,
  local_port         INTEGER NOT NULL DEFAULT 0,
  shared_channels    TEXT NULL,
  enabled            INTEGER NOT NULL DEFAULT 1,
  register_expiry    INTEGER NOT NULL DEFAULT 3600,
  heartbeat_interval INTEGER NOT NULL DEFAULT 60,
  state              TEXT NULL,
  last_error         TEXT NULL,
  last_register_at   TEXT NULL,
  created_at         TEXT NOT NULL,
  updated_at         TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_gb_cascade_upper ON gb_cascade_platform(upper_id);
";

        /// <summary>
        /// v14：设备预警（报警）历史 + 报警订阅状态。
        /// 报警由设备通过 SIP MESSAGE(Notify) 主动上报，服务端收到后逐条入库，按设备/通道编码检索；
        /// 订阅状态单独一张表，记录页面上的开关意图（SIP 订阅本身没有取消接口，关闭只改本地状态）。
        /// </summary>
        private const string V14 = @"
CREATE TABLE IF NOT EXISTS gb_alarm_record (
  id          INTEGER PRIMARY KEY AUTOINCREMENT,
  device_id   TEXT NOT NULL,
  alarm_time  TEXT NULL,
  priority    TEXT NULL,
  method      TEXT NULL,
  alarm_type  TEXT NULL,
  description TEXT NULL,
  longitude   REAL NULL,
  latitude    REAL NULL,
  created_at  TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_gb_alarm_device ON gb_alarm_record(device_id, id DESC);
CREATE INDEX IF NOT EXISTS idx_gb_alarm_time ON gb_alarm_record(alarm_time);

CREATE TABLE IF NOT EXISTS gb_alarm_subscription (
  device_id  TEXT PRIMARY KEY,
  enabled    INTEGER NOT NULL DEFAULT 0,
  last_error TEXT NULL,
  updated_at TEXT NOT NULL
);
";

        /// <summary>
        /// v15：早期版本的通道自定义名称与封面文件路径字段。
        /// 13x 测试库已在 2026-11-06 08:42 应用过这一版（schema_version 记为 15），
        /// 为避免重复执行 ALTER 导致启动失败，这里保留定义原样；实际使用的字段见 v16。
        /// </summary>
        private const string V15 = @"
ALTER TABLE gb_channel ADD COLUMN custom_name TEXT NULL;
ALTER TABLE gb_channel ADD COLUMN cover_file TEXT NULL;
";

        /// <summary>
        /// v16：通道别名（控制台里改的通道名称，目录刷新不覆盖）+ 通道封面图。
        /// 封面图是页面上「截图封面」保存的 JPEG/PNG 原始字节，按通道一行，供设备管理页的通道卡片展示。
        /// </summary>
        private const string V16 = @"
ALTER TABLE gb_channel ADD COLUMN alias TEXT NULL;

CREATE TABLE IF NOT EXISTS gb_channel_cover (
  channel_id   TEXT PRIMARY KEY,
  content_type TEXT NOT NULL,
  data         BLOB NOT NULL,
  updated_at   TEXT NOT NULL
);
";

        /// <summary>
        /// v17：视觉大模型配置表（控制台「系统管理 → 模型管理」维护）。
        /// 一行一个 OpenAI 兼容端点配置（base_url / api_key / model / system_prompt / timeout_sec / enabled），
        /// 供场景识别（车牌 / 人脸 / 文字 / 水表）与「AI 大模型识别」选用。
        /// 早期版本把模型列表放在 vision_config JSON 里，首次启动会导入本表后不再回写。
        /// </summary>
        private const string V17 = @"
CREATE TABLE IF NOT EXISTS gb_vision_model (
  id            TEXT PRIMARY KEY,
  name          TEXT NOT NULL,
  base_url      TEXT NOT NULL,
  api_key       TEXT NULL,
  model         TEXT NOT NULL,
  system_prompt TEXT NULL,
  timeout_sec   INTEGER NOT NULL DEFAULT 60,
  enabled       INTEGER NOT NULL DEFAULT 1,
  created_at    TEXT NOT NULL,
  updated_at    TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_gb_vision_model_enabled ON gb_vision_model(enabled);
";
    }
}
