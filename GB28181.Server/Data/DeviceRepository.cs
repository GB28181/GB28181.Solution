﻿using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Data.Sqlite;
using GB28181.Servers;
using GB28181.Sys.XML;

namespace GB28181.Server.Data
{
    /// <summary>gb_device 表里的一行（启动时回填内存用）</summary>
    internal sealed class PersistedDevice
    {
        public string DeviceId { get; set; }
        public string RemoteEp { get; set; }
        public DateTime LastRegister { get; set; }
        public DateTime LastKeepalive { get; set; }
        public DateTime LastMessage { get; set; }
    }

    /// <summary>gb_play_session 表里处于 PLAYING 的一行（会话对账用）</summary>
    internal sealed class ActivePlaySession
    {
        public string SessionId { get; set; }
        public string DeviceId { get; set; }
        public string BusinessType { get; set; }
        public string MediaIp { get; set; }
        public int MediaPort { get; set; }
        public uint Ssrc { get; set; }
        public DateTime StartedAt { get; set; }
    }

    /// <summary>
    /// 设备、通道、注册记录、点播会话等业务表的读写。
    ///
    /// 约定：时间统一存 "yyyy-MM-dd HH:mm:ss" 文本，便于直接用 SQLite 工具查看；
    /// 未发生过的事件存 NULL，而不是空串，避免 upsert 时把已有值覆盖成空。
    /// </summary>
    internal static class DeviceRepository
    {
        private const string TimeFmt = "yyyy-MM-dd HH:mm:ss";

        // ------------------------------------------------------------ 设备

        /// <summary>读取全部设备历史（重启时回填 DeviceCommRegistry）</summary>
        internal static List<PersistedDevice> LoadDevices()
        {
            var list = new List<PersistedDevice>();
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT device_id, remote_ep, last_register, last_keepalive, last_message FROM gb_device;";
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        list.Add(new PersistedDevice
                        {
                            DeviceId = reader.IsDBNull(0) ? "" : reader.GetString(0),
                            RemoteEp = reader.IsDBNull(1) ? "" : reader.GetString(1),
                            LastRegister = ParseTime(reader.IsDBNull(2) ? null : reader.GetString(2)),
                            LastKeepalive = ParseTime(reader.IsDBNull(3) ? null : reader.GetString(3)),
                            LastMessage = ParseTime(reader.IsDBNull(4) ? null : reader.GetString(4))
                        });
                    }
                }
            }
            return list;
        }

        /// <summary>写入/更新一台设备的运行状态（时间只前进不后退，空值不覆盖已有值）</summary>
        internal static void UpsertDevice(DeviceRuntimeInfo info)
        {
            if (info == null || string.IsNullOrEmpty(info.DeviceId)) { return; }

            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
INSERT INTO gb_device(device_id, remote_ep, online, first_register, last_register, last_keepalive, last_message, updated_at)
VALUES($id, $ep, $online, $lr, $lr, $lk, $lm, $now)
ON CONFLICT(device_id) DO UPDATE SET
  remote_ep      = CASE WHEN excluded.remote_ep IS NULL OR excluded.remote_ep = '' THEN gb_device.remote_ep ELSE excluded.remote_ep END,
  online         = excluded.online,
  first_register = COALESCE(gb_device.first_register, excluded.first_register),
  last_register  = CASE WHEN excluded.last_register IS NULL THEN gb_device.last_register ELSE excluded.last_register END,
  last_keepalive = CASE WHEN excluded.last_keepalive IS NULL THEN gb_device.last_keepalive ELSE excluded.last_keepalive END,
  last_message   = CASE WHEN excluded.last_message IS NULL THEN gb_device.last_message ELSE excluded.last_message END,
  updated_at     = excluded.updated_at;";
                cmd.Parameters.AddWithValue("$id", info.DeviceId);
                cmd.Parameters.Add("$ep", SqliteType.Text).Value = string.IsNullOrEmpty(info.RemoteEP) ? (object)DBNull.Value : info.RemoteEP;
                cmd.Parameters.AddWithValue("$online", info.Online ? 1 : 0);
                cmd.Parameters.Add("$lr", SqliteType.Text).Value = Text(info.LastRegister);
                cmd.Parameters.Add("$lk", SqliteType.Text).Value = Text(info.LastKeepalive);
                cmd.Parameters.Add("$lm", SqliteType.Text).Value = Text(info.LastMessage);
                cmd.Parameters.AddWithValue("$now", DateTime.Now.ToString(TimeFmt, CultureInfo.InvariantCulture));
                cmd.ExecuteNonQuery();
            }
        }

        // ------------------------------------------------------------ 注册记录

        /// <summary>追加一条注册/注销记录（历史流水，只增不改）</summary>
        internal static void AddRegistration(string deviceId, string remoteEp, string evt, DateTime occurredAt)
        {
            if (string.IsNullOrEmpty(deviceId)) { return; }

            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "INSERT INTO gb_registration(device_id, remote_ep, event, occurred_at) VALUES($id, $ep, $evt, $t);";
                cmd.Parameters.AddWithValue("$id", deviceId);
                cmd.Parameters.Add("$ep", SqliteType.Text).Value = string.IsNullOrEmpty(remoteEp) ? (object)DBNull.Value : remoteEp;
                cmd.Parameters.AddWithValue("$evt", evt ?? "");
                cmd.Parameters.AddWithValue("$t", occurredAt.ToString(TimeFmt, CultureInfo.InvariantCulture));
                cmd.ExecuteNonQuery();
            }
        }

        // ------------------------------------------------------------ SIP 信令追溯

        /// <summary>追加一条设备通讯日志（与内存日志同一份内容，供重启后追溯）</summary>
        internal static void AddTrace(string deviceId, string remoteEp, string occurredAt,
            string direction, string method, string cmdType, string summary)
        {
            if (string.IsNullOrEmpty(deviceId)) { return; }

            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
INSERT INTO gb_sip_trace(device_id, remote_ep, occurred_at, direction, method, cmd_type, summary)
VALUES($id, $ep, $t, $dir, $m, $ct, $s);";
                cmd.Parameters.AddWithValue("$id", deviceId);
                cmd.Parameters.Add("$ep", SqliteType.Text).Value = Text(remoteEp);
                cmd.Parameters.AddWithValue("$t", occurredAt ?? DateTime.Now.ToString(TimeFmt, CultureInfo.InvariantCulture));
                cmd.Parameters.Add("$dir", SqliteType.Text).Value = Text(direction);
                cmd.Parameters.Add("$m", SqliteType.Text).Value = Text(method);
                cmd.Parameters.Add("$ct", SqliteType.Text).Value = Text(cmdType);
                cmd.Parameters.Add("$s", SqliteType.Text).Value = Text(summary);
                cmd.ExecuteNonQuery();
            }
        }

        /// <summary>读取某台设备最近的通讯日志（新的在前），只用于内存为空时的兜底</summary>
        internal static List<DeviceCommEntry> QueryTrace(string deviceId, int limit)
        {
            var list = new List<DeviceCommEntry>();
            if (string.IsNullOrEmpty(deviceId)) { return list; }
            if (limit <= 0 || limit > 300) { limit = 100; }

            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
SELECT occurred_at, direction, method, cmd_type, summary
FROM gb_sip_trace
WHERE device_id = $id
ORDER BY id DESC
LIMIT $lim;";
                cmd.Parameters.AddWithValue("$id", deviceId);
                cmd.Parameters.AddWithValue("$lim", limit);
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        list.Add(new DeviceCommEntry
                        {
                            Time = reader.IsDBNull(0) ? "" : reader.GetString(0),
                            Direction = reader.IsDBNull(1) ? "" : reader.GetString(1),
                            Method = reader.IsDBNull(2) ? "" : reader.GetString(2),
                            CmdType = reader.IsDBNull(3) ? "" : reader.GetString(3),
                            Summary = reader.IsDBNull(4) ? "" : reader.GetString(4)
                        });
                    }
                }
            }
            return list;
        }

        /// <summary>删除超过保留期的追溯记录；保留期 &lt;= 0 表示不清理</summary>
        internal static int PruneTrace(int retentionDays)
        {
            if (retentionDays <= 0) { return 0; }
            string cutoff = DateTime.Now.AddDays(-retentionDays).ToString(TimeFmt, CultureInfo.InvariantCulture);
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "DELETE FROM gb_sip_trace WHERE occurred_at < $cut;";
                cmd.Parameters.AddWithValue("$cut", cutoff);
                return cmd.ExecuteNonQuery();
            }
        }

        // ------------------------------------------------------------ 通道

        /// <summary>把一次目录查询/订阅得到的通道写入 gb_channel（按通道编码 upsert）</summary>
        internal static void UpsertChannels(string deviceId, List<Catalog.Item> items)
        {
            if (string.IsNullOrEmpty(deviceId) || items == null || items.Count == 0) { return; }

            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteTransaction tx = conn.BeginTransaction())
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = @"
INSERT INTO gb_channel(channel_id, device_id, name, manufacturer, model, owner, civil_code, address, parent_id, status, longitude, latitude, updated_at)
VALUES($cid, $did, $name, $mf, $model, $owner, $civil, $addr, $pid, $status, $lng, $lat, $now)
ON CONFLICT(channel_id) DO UPDATE SET
  device_id    = excluded.device_id,
  name         = excluded.name,
  manufacturer = excluded.manufacturer,
  model        = excluded.model,
  owner        = excluded.owner,
  civil_code   = excluded.civil_code,
  address      = excluded.address,
  parent_id    = excluded.parent_id,
  status       = excluded.status,
  longitude    = excluded.longitude,
  latitude     = excluded.latitude,
  updated_at   = excluded.updated_at;";

                    cmd.Parameters.Add("$cid", SqliteType.Text);
                    cmd.Parameters.Add("$did", SqliteType.Text);
                    cmd.Parameters.Add("$name", SqliteType.Text);
                    cmd.Parameters.Add("$mf", SqliteType.Text);
                    cmd.Parameters.Add("$model", SqliteType.Text);
                    cmd.Parameters.Add("$owner", SqliteType.Text);
                    cmd.Parameters.Add("$civil", SqliteType.Text);
                    cmd.Parameters.Add("$addr", SqliteType.Text);
                    cmd.Parameters.Add("$pid", SqliteType.Text);
                    cmd.Parameters.Add("$status", SqliteType.Text);
                    cmd.Parameters.Add("$lng", SqliteType.Real);
                    cmd.Parameters.Add("$lat", SqliteType.Real);
                    cmd.Parameters.Add("$now", SqliteType.Text);

                    string now = DateTime.Now.ToString(TimeFmt, CultureInfo.InvariantCulture);
                    foreach (Catalog.Item item in items)
                    {
                        if (item == null || string.IsNullOrEmpty(item.DeviceID)) { continue; }

                        cmd.Parameters["$cid"].Value = item.DeviceID;
                        cmd.Parameters["$did"].Value = deviceId;
                        cmd.Parameters["$name"].Value = Text(item.Name);
                        cmd.Parameters["$mf"].Value = Text(item.Manufacturer);
                        cmd.Parameters["$model"].Value = Text(item.Model);
                        cmd.Parameters["$owner"].Value = Text(item.Owner);
                        cmd.Parameters["$civil"].Value = Text(item.CivilCode);
                        cmd.Parameters["$addr"].Value = Text(item.Address);
                        cmd.Parameters["$pid"].Value = Text(item.ParentID);
                        cmd.Parameters["$status"].Value = Text(item.Status.ToString());
                        cmd.Parameters["$lng"].Value = item.Longitude.HasValue ? (object)item.Longitude.Value : DBNull.Value;
                        cmd.Parameters["$lat"].Value = item.Latitude.HasValue ? (object)item.Latitude.Value : DBNull.Value;
                        cmd.Parameters["$now"].Value = now;
                        cmd.ExecuteNonQuery();
                    }
                }
                tx.Commit();
            }
        }

        /// <summary>某台设备已写入的通道数（目录缓存是内存态，重启后用它兜底）</summary>
        internal static int CountChannels(string deviceId)
        {
            if (string.IsNullOrEmpty(deviceId)) { return 0; }
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM gb_channel WHERE device_id = $id;";
                cmd.Parameters.AddWithValue("$id", deviceId);
                object value = cmd.ExecuteScalar();
                return value == null || value == DBNull.Value ? 0 : Convert.ToInt32(value);
            }
        }

        // ------------------------------------------------------------ 点播会话

        /// <summary>
        /// 记录一次点播会话开始（同一 CallId 重复进来时重置为 PLAYING）。
        /// 注意：会话标识用 SIP 的 CallId，Stop 时也按它定位。
        /// </summary>
        internal static void AddPlaySession(string sessionId, string deviceId, string businessType,
            string mediaIp, int mediaPort, uint ssrc, DateTime startedAt)
        {
            if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(deviceId)) { return; }

            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
INSERT INTO gb_play_session(session_id, device_id, business_type, media_ip, media_port, ssrc, started_at, ended_at, end_reason, state)
VALUES($sid, $did, $bt, $ip, $port, $ssrc, $start, NULL, NULL, 'PLAYING')
ON CONFLICT(session_id) DO UPDATE SET
  device_id     = excluded.device_id,
  business_type = excluded.business_type,
  media_ip      = excluded.media_ip,
  media_port    = excluded.media_port,
  ssrc          = excluded.ssrc,
  started_at    = excluded.started_at,
  ended_at      = NULL,
  end_reason    = NULL,
  state         = 'PLAYING';";
                cmd.Parameters.AddWithValue("$sid", sessionId);
                cmd.Parameters.AddWithValue("$did", deviceId);
                cmd.Parameters.AddWithValue("$bt", businessType ?? "");
                cmd.Parameters.Add("$ip", SqliteType.Text).Value = Text(mediaIp);
                cmd.Parameters.AddWithValue("$port", mediaPort);
                cmd.Parameters.AddWithValue("$ssrc", (long)ssrc);
                cmd.Parameters.AddWithValue("$start", startedAt.ToString(TimeFmt, CultureInfo.InvariantCulture));
                cmd.ExecuteNonQuery();
            }
        }

        /// <summary>把会话标记为已结束；已经结束的行不重复更新（保留首次的结束原因）</summary>
        internal static void EndPlaySession(string sessionId, string reason)
        {
            if (string.IsNullOrEmpty(sessionId)) { return; }

            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
UPDATE gb_play_session
SET state = 'ENDED', ended_at = $end, end_reason = $reason
WHERE session_id = $sid AND state = 'PLAYING';";
                cmd.Parameters.AddWithValue("$sid", sessionId);
                cmd.Parameters.AddWithValue("$end", DateTime.Now.ToString(TimeFmt, CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("$reason", reason ?? "");
                cmd.ExecuteNonQuery();
            }
        }

        /// <summary>读取所有仍为 PLAYING 的会话（启动时用来收尾上次进程留下的残会话）</summary>
        internal static List<ActivePlaySession> LoadActivePlaySessions()
        {
            var list = new List<ActivePlaySession>();
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
SELECT session_id, device_id, business_type, media_ip, media_port, ssrc, started_at
FROM gb_play_session
WHERE state = 'PLAYING';";
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        list.Add(new ActivePlaySession
                        {
                            SessionId = reader.IsDBNull(0) ? "" : reader.GetString(0),
                            DeviceId = reader.IsDBNull(1) ? "" : reader.GetString(1),
                            BusinessType = reader.IsDBNull(2) ? "" : reader.GetString(2),
                            MediaIp = reader.IsDBNull(3) ? "" : reader.GetString(3),
                            MediaPort = reader.IsDBNull(4) ? 0 : reader.GetInt32(4),
                            Ssrc = reader.IsDBNull(5) ? 0 : (uint)reader.GetInt64(5),
                            StartedAt = ParseTime(reader.IsDBNull(6) ? null : reader.GetString(6))
                        });
                    }
                }
            }
            return list;
        }

        // ------------------------------------------------------------ 内部

        /// <summary>空值（未发生的事件）写入 NULL，避免 upsert 时把已有值覆盖成空</summary>
        private static object Text(string value)
        {
            return string.IsNullOrEmpty(value) ? (object)DBNull.Value : value;
        }

        private static DateTime ParseTime(string value)
        {
            if (string.IsNullOrEmpty(value)) { return DateTime.MinValue; }
            DateTime result;
            if (DateTime.TryParseExact(value, TimeFmt, CultureInfo.InvariantCulture, DateTimeStyles.None, out result))
            {
                return result;
            }
            return DateTime.MinValue;
        }
    }
}
