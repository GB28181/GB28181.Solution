using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;

namespace GB28181.Server.Data
{
    /// <summary>
    /// 设备级联的一个上级平台（gb_cascade_platform 一行）。
    /// 本平台以 LocalId 作为 SIP 用户向 UpperAddr:UpperPort 发起 REGISTER。
    /// </summary>
    internal sealed class CascadePlatformRecord
    {
        public long Id { get; set; }
        public string Name { get; set; }
        /// <summary>上级平台 ID（SIP 用户 / 上级平台编码）</summary>
        public string UpperId { get; set; }
        public string UpperDomain { get; set; }
        public string UpperAddr { get; set; }
        public int UpperPort { get; set; }
        /// <summary>UDP / TCP</summary>
        public string Transport { get; set; }
        public string AuthUser { get; set; }
        public string AuthPassword { get; set; }
        /// <summary>本平台 SIP ID；为空时取平台配置的 LocalID</summary>
        public string LocalId { get; set; }
        /// <summary>本平台 SIP 地址；为空时取平台配置的 LocalIP</summary>
        public string LocalIp { get; set; }
        /// <summary>本平台 SIP 端口；0 表示取平台配置的 LocalPort</summary>
        public int LocalPort { get; set; }
        /// <summary>共享通道编码，逗号分隔；空串表示共享全部普通设备通道</summary>
        public string SharedChannels { get; set; }
        public bool Enabled { get; set; }
        /// <summary>注册有效期（秒）</summary>
        public int RegisterExpiry { get; set; }
        /// <summary>心跳周期（秒）</summary>
        public int HeartbeatInterval { get; set; }
        /// <summary>运行状态：等待注册 / 注册中 / 已注册 / 注册失败 / 已停用</summary>
        public string State { get; set; }
        public string LastError { get; set; }
        public string LastRegisterAt { get; set; }
        public string CreatedAt { get; set; }
        public string UpdatedAt { get; set; }

        internal List<string> SharedChannelList()
        {
            var list = new List<string>();
            foreach (string item in (SharedChannels ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                list.Add(item.Trim());
            }
            return list;
        }
    }

    /// <summary>设备级联上级平台的读写。运行状态由 CascadeService 回写，重启后仍能看到上次结果。</summary>
    internal static class CascadePlatformRepository
    {
        private const string TimeFmt = "yyyy-MM-dd HH:mm:ss";
        private const string Columns = @"id, name, upper_id, upper_domain, upper_addr, upper_port, transport,
auth_user, auth_password, local_id, local_ip, local_port, shared_channels, enabled,
register_expiry, heartbeat_interval, state, last_error, last_register_at, created_at, updated_at";

        internal static List<CascadePlatformRecord> LoadAll()
        {
            var list = new List<CascadePlatformRecord>();
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT " + Columns + " FROM gb_cascade_platform ORDER BY id;";
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        list.Add(ReadRow(reader));
                    }
                }
            }
            return list;
        }

        internal static CascadePlatformRecord Load(long id)
        {
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT " + Columns + " FROM gb_cascade_platform WHERE id=$id;";
                cmd.Parameters.AddWithValue("$id", id);
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    return reader.Read() ? ReadRow(reader) : null;
                }
            }
        }

        /// <summary>新增（Id=0）或更新，返回记录 Id</summary>
        internal static long Save(CascadePlatformRecord record)
        {
            if (record == null) { throw new ArgumentException("缺少上级平台信息"); }
            if (string.IsNullOrWhiteSpace(record.Name)) { throw new ArgumentException("请填写平台名称"); }
            if (string.IsNullOrWhiteSpace(record.UpperId)) { throw new ArgumentException("请填写上级平台 ID"); }
            if (string.IsNullOrWhiteSpace(record.UpperDomain)) { throw new ArgumentException("请填写上级域"); }
            if (string.IsNullOrWhiteSpace(record.UpperAddr)) { throw new ArgumentException("请填写上级地址"); }

            string now = DateTime.Now.ToString(TimeFmt);

            GbDatabase.Ensure();
            return SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    if (record.Id > 0)
                    {
                        cmd.CommandText = @"UPDATE gb_cascade_platform SET
  name=$name, upper_id=$uid, upper_domain=$domain, upper_addr=$addr, upper_port=$port,
  transport=$transport, auth_user=$user, auth_password=$pwd, local_id=$lid, local_ip=$lip,
  local_port=$lport, shared_channels=$channels, enabled=$enabled, register_expiry=$expiry,
  heartbeat_interval=$heartbeat, updated_at=$now
WHERE id=$id;";
                        cmd.Parameters.AddWithValue("$id", record.Id);
                    }
                    else
                    {
                        cmd.CommandText = @"INSERT INTO gb_cascade_platform(
  name, upper_id, upper_domain, upper_addr, upper_port, transport, auth_user, auth_password,
  local_id, local_ip, local_port, shared_channels, enabled, register_expiry, heartbeat_interval,
  state, created_at, updated_at)
VALUES($name, $uid, $domain, $addr, $port, $transport, $user, $pwd,
  $lid, $lip, $lport, $channels, $enabled, $expiry, $heartbeat, '等待注册', $now, $now);";
                    }

                    cmd.Parameters.AddWithValue("$name", record.Name.Trim());
                    cmd.Parameters.AddWithValue("$uid", record.UpperId.Trim());
                    cmd.Parameters.AddWithValue("$domain", record.UpperDomain.Trim());
                    cmd.Parameters.AddWithValue("$addr", record.UpperAddr.Trim());
                    cmd.Parameters.AddWithValue("$port", record.UpperPort);
                    cmd.Parameters.AddWithValue("$transport", (record.Transport ?? "UDP").Trim().ToUpperInvariant());
                    cmd.Parameters.AddWithValue("$user", (object)(record.AuthUser ?? "") ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$pwd", (object)(record.AuthPassword ?? "") ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$lid", (object)(record.LocalId ?? "") ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$lip", (object)(record.LocalIp ?? "") ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$lport", record.LocalPort);
                    cmd.Parameters.AddWithValue("$channels", (object)(record.SharedChannels ?? "") ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$enabled", record.Enabled ? 1 : 0);
                    cmd.Parameters.AddWithValue("$expiry", record.RegisterExpiry > 0 ? record.RegisterExpiry : 3600);
                    cmd.Parameters.AddWithValue("$heartbeat", record.HeartbeatInterval > 0 ? record.HeartbeatInterval : 60);
                    cmd.Parameters.AddWithValue("$now", now);
                    cmd.ExecuteNonQuery();
                }

                if (record.Id > 0) { return record.Id; }
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT last_insert_rowid();";
                    return Convert.ToInt64(cmd.ExecuteScalar());
                }
            });
        }

        internal static int Delete(long id)
        {
            GbDatabase.Ensure();
            return SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM gb_cascade_platform WHERE id=$id;";
                    cmd.Parameters.AddWithValue("$id", id);
                    return cmd.ExecuteNonQuery();
                }
            });
        }

        /// <summary>回写运行状态（注册成功 / 失败 / 停用）</summary>
        internal static void UpdateState(long id, string state, string lastError, string lastRegisterAt)
        {
            GbDatabase.Ensure();
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"UPDATE gb_cascade_platform
SET state=$state, last_error=$err, last_register_at=COALESCE($at, last_register_at) WHERE id=$id;";
                    cmd.Parameters.AddWithValue("$state", (object)(state ?? "") ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$err", (object)(lastError ?? "") ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$at", (object)lastRegisterAt ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.ExecuteNonQuery();
                }
                return 0;
            });
        }

        internal static void UpdateEnabled(long id, bool enabled)
        {
            GbDatabase.Ensure();
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "UPDATE gb_cascade_platform SET enabled=$e, state=$s, updated_at=$t WHERE id=$id;";
                    cmd.Parameters.AddWithValue("$e", enabled ? 1 : 0);
                    cmd.Parameters.AddWithValue("$s", enabled ? "等待注册" : "已停用");
                    cmd.Parameters.AddWithValue("$t", DateTime.Now.ToString(TimeFmt));
                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.ExecuteNonQuery();
                }
                return 0;
            });
        }

        private static CascadePlatformRecord ReadRow(SqliteDataReader reader)
        {
            return new CascadePlatformRecord
            {
                Id = reader.GetInt64(0),
                Name = reader.IsDBNull(1) ? "" : reader.GetString(1),
                UpperId = reader.IsDBNull(2) ? "" : reader.GetString(2),
                UpperDomain = reader.IsDBNull(3) ? "" : reader.GetString(3),
                UpperAddr = reader.IsDBNull(4) ? "" : reader.GetString(4),
                UpperPort = reader.IsDBNull(5) ? 5060 : reader.GetInt32(5),
                Transport = reader.IsDBNull(6) ? "UDP" : reader.GetString(6),
                AuthUser = reader.IsDBNull(7) ? "" : reader.GetString(7),
                AuthPassword = reader.IsDBNull(8) ? "" : reader.GetString(8),
                LocalId = reader.IsDBNull(9) ? "" : reader.GetString(9),
                LocalIp = reader.IsDBNull(10) ? "" : reader.GetString(10),
                LocalPort = reader.IsDBNull(11) ? 0 : reader.GetInt32(11),
                SharedChannels = reader.IsDBNull(12) ? "" : reader.GetString(12),
                Enabled = !reader.IsDBNull(13) && reader.GetInt32(13) != 0,
                RegisterExpiry = reader.IsDBNull(14) ? 3600 : reader.GetInt32(14),
                HeartbeatInterval = reader.IsDBNull(15) ? 60 : reader.GetInt32(15),
                State = reader.IsDBNull(16) ? "" : reader.GetString(16),
                LastError = reader.IsDBNull(17) ? "" : reader.GetString(17),
                LastRegisterAt = reader.IsDBNull(18) ? "" : reader.GetString(18),
                CreatedAt = reader.IsDBNull(19) ? "" : reader.GetString(19),
                UpdatedAt = reader.IsDBNull(20) ? "" : reader.GetString(20)
            };
        }
    }
}
