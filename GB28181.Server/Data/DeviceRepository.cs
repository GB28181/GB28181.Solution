﻿﻿using System;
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
        /// <summary>设备最近一次 REGISTER 声明的 X-GB-Ver 原始值</summary>
        public string ReportedVersion { get; set; }
        /// <summary>解析后的有效协议版本（2016 / 2022）</summary>
        public string EffectiveVersion { get; set; }
        /// <summary>有效版本来源：override / register / history / platform / default</summary>
        public string EffectiveVersionSource { get; set; }
        /// <summary>首次注册时间（原样文本），控制台用于显示设备创建时间</summary>
        public string FirstRegister { get; set; }
        /// <summary>最近一次「离线后重新上线」的时间（原样文本）</summary>
        public string OnlineSince { get; set; }
        /// <summary>最近一次落库时的在线状态（内存注册表缺失时兜底）</summary>
        public bool Online { get; set; }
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

    /// <summary>gb_play_session 的一行（播放记录列表用，附带通道名与所属设备）</summary>
    internal sealed class PlaySessionRow
    {
        public string SessionId { get; set; }
        /// <summary>通道编码（gb_play_session.device_id 存的是通道国标编码）</summary>
        public string ChannelId { get; set; }
        public string ChannelName { get; set; }
        /// <summary>通道所属设备编码（gb_channel.device_id）</summary>
        public string DeviceId { get; set; }
        public string BusinessType { get; set; }
        public string MediaIp { get; set; }
        public int MediaPort { get; set; }
        public uint Ssrc { get; set; }
        public string StartedAt { get; set; }
        public string EndedAt { get; set; }
        public string EndReason { get; set; }
        public string State { get; set; }
    }

    /// <summary>gb_channel 表里的一行（控制台通道列表用）</summary>
    internal sealed class PersistedChannel
    {
        public string ChannelId { get; set; }
        public string DeviceId { get; set; }
        public string Name { get; set; }
        public string Manufacturer { get; set; }
        public string Model { get; set; }
        public string Owner { get; set; }
        public string CivilCode { get; set; }
        public string Address { get; set; }
        public string ParentId { get; set; }
        public string Status { get; set; }
        public double Longitude { get; set; }
        public double Latitude { get; set; }
        public string UpdatedAt { get; set; }
        /// <summary>控制台编辑的通道名称；为空表示沿用设备目录上报的名称</summary>
        public string Alias { get; set; }
        /// <summary>封面图更新时间；为空表示该通道还没有封面</summary>
        public string CoverUpdatedAt { get; set; }
    }

    /// <summary>gb_channel 的汇总信息</summary>
    internal sealed class ChannelStats
    {
        public int Count { get; set; }
        public string UpdatedAt { get; set; } = "";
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
                cmd.CommandText = @"SELECT device_id, remote_ep, last_register, last_keepalive, last_message,
       reported_version, effective_version, effective_version_source, first_register, online, online_since FROM gb_device;";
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
                            LastMessage = ParseTime(reader.IsDBNull(4) ? null : reader.GetString(4)),
                            ReportedVersion = reader.IsDBNull(5) ? "" : reader.GetString(5),
                            EffectiveVersion = reader.IsDBNull(6) ? "" : reader.GetString(6),
                            EffectiveVersionSource = reader.IsDBNull(7) ? "" : reader.GetString(7),
                            FirstRegister = reader.IsDBNull(8) ? "" : reader.GetString(8),
                            Online = !reader.IsDBNull(9) && reader.GetInt64(9) != 0,
                            OnlineSince = reader.IsDBNull(10) ? "" : reader.GetString(10)
                        });
                    }
                }
            }
            return list;
        }

        /// <summary>
        /// 删除一台设备的全部平台侧记录：设备行（含名称/位置/标签）、通道、注册历史、信令追溯、点播会话。
        /// 操作日志（gb_operation_log）保留，作为审计记录。
        /// </summary>
        internal static int DeleteDevice(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) { return 0; }
            string id = deviceId.Trim();
            GbDatabase.Ensure();
            return SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                int total = 0;
                string[] statements =
                {
                    "DELETE FROM gb_channel WHERE device_id=$id;",
                    "DELETE FROM gb_registration WHERE device_id=$id;",
                    "DELETE FROM gb_sip_trace WHERE device_id=$id;",
                    "DELETE FROM gb_play_session WHERE device_id=$id;",
                    "DELETE FROM gb_device WHERE device_id=$id;"
                };
                foreach (string sql in statements)
                {
                    using (SqliteCommand cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = sql;
                        cmd.Parameters.AddWithValue("$id", id);
                        total += cmd.ExecuteNonQuery();
                    }
                }
                return total;
            });
        }

        /// <summary>写入/更新一台设备的运行状态（时间只前进不后退，空值不覆盖已有值）。写操作统一走串行写队列。</summary>
        internal static void UpsertDevice(DeviceRuntimeInfo info)
        {
            if (info == null || string.IsNullOrEmpty(info.DeviceId)) { return; }

            GbDatabase.Ensure();
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"
INSERT INTO gb_device(device_id, remote_ep, online, online_since, first_register, last_register, last_keepalive, last_message, reported_version, effective_version, effective_version_source, updated_at)
VALUES($id, $ep, $online, $os, $lr, $lr, $lk, $lm, $rv, $ev, $vs, $now)
ON CONFLICT(device_id) DO UPDATE SET
  remote_ep        = CASE WHEN excluded.remote_ep IS NULL OR excluded.remote_ep = '' THEN gb_device.remote_ep ELSE excluded.remote_ep END,
  online           = excluded.online,
  online_since     = CASE WHEN excluded.online_since IS NULL OR excluded.online_since = '' THEN gb_device.online_since ELSE excluded.online_since END,
  first_register   = COALESCE(gb_device.first_register, excluded.first_register),
  last_register    = CASE WHEN excluded.last_register IS NULL THEN gb_device.last_register ELSE excluded.last_register END,
  last_keepalive   = CASE WHEN excluded.last_keepalive IS NULL THEN gb_device.last_keepalive ELSE excluded.last_keepalive END,
  last_message     = CASE WHEN excluded.last_message IS NULL THEN gb_device.last_message ELSE excluded.last_message END,
  reported_version = CASE WHEN excluded.reported_version IS NULL OR excluded.reported_version = '' THEN gb_device.reported_version ELSE excluded.reported_version END,
  effective_version = CASE WHEN excluded.effective_version IS NULL OR excluded.effective_version = '' THEN gb_device.effective_version ELSE excluded.effective_version END,
  effective_version_source = CASE WHEN excluded.effective_version_source IS NULL OR excluded.effective_version_source = '' THEN gb_device.effective_version_source ELSE excluded.effective_version_source END,
  updated_at       = excluded.updated_at;";
                    cmd.Parameters.AddWithValue("$id", info.DeviceId);
                    cmd.Parameters.Add("$ep", SqliteType.Text).Value = string.IsNullOrEmpty(info.RemoteEP) ? (object)DBNull.Value : info.RemoteEP;
                    cmd.Parameters.AddWithValue("$online", info.Online ? 1 : 0);
                    cmd.Parameters.Add("$os", SqliteType.Text).Value = Text(info.OnlineSince);
                    cmd.Parameters.Add("$lr", SqliteType.Text).Value = Text(info.LastRegister);
                    cmd.Parameters.Add("$lk", SqliteType.Text).Value = Text(info.LastKeepalive);
                    cmd.Parameters.Add("$lm", SqliteType.Text).Value = Text(info.LastMessage);
                    cmd.Parameters.Add("$rv", SqliteType.Text).Value = Text(info.ReportedVersion);
                    cmd.Parameters.Add("$ev", SqliteType.Text).Value = Text(info.EffectiveVersion);
                    cmd.Parameters.Add("$vs", SqliteType.Text).Value = Text(info.EffectiveVersionSource);
                    cmd.Parameters.AddWithValue("$now", DateTime.Now.ToString(TimeFmt, CultureInfo.InvariantCulture));
                    cmd.ExecuteNonQuery();
                }
            });
        }

        // ------------------------------------------------------------ 注册记录

        /// <summary>
        /// 更新一台设备的协议版本（注册时随 X-GB-Ver 解析结果写入；空值不覆盖已有值）。
        /// </summary>
        internal static void UpdateDeviceVersion(string deviceId, string reportedVersion, string effectiveVersion, string effectiveVersionSource)
        {
            if (string.IsNullOrEmpty(deviceId)) { return; }

            GbDatabase.Ensure();
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"
UPDATE gb_device SET
  reported_version        = CASE WHEN $rv IS NULL OR $rv = '' THEN reported_version ELSE $rv END,
  effective_version       = CASE WHEN $ev IS NULL OR $ev = '' THEN effective_version ELSE $ev END,
  effective_version_source = CASE WHEN $vs IS NULL OR $vs = '' THEN effective_version_source ELSE $vs END,
  updated_at              = $now
WHERE device_id = $id;";
                    cmd.Parameters.AddWithValue("$id", deviceId);
                    cmd.Parameters.Add("$rv", SqliteType.Text).Value = Text(reportedVersion);
                    cmd.Parameters.Add("$ev", SqliteType.Text).Value = Text(effectiveVersion);
                    cmd.Parameters.Add("$vs", SqliteType.Text).Value = Text(effectiveVersionSource);
                    cmd.Parameters.AddWithValue("$now", DateTime.Now.ToString(TimeFmt, CultureInfo.InvariantCulture));
                    cmd.ExecuteNonQuery();
                }
            });
        }

        /// <summary>追加一条注册/注销记录（历史流水，只增不改）</summary>
        internal static void AddRegistration(string deviceId, string remoteEp, string evt, DateTime occurredAt)
        {
            if (string.IsNullOrEmpty(deviceId)) { return; }

            GbDatabase.Ensure();
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "INSERT INTO gb_registration(device_id, remote_ep, event, occurred_at) VALUES($id, $ep, $evt, $t);";
                    cmd.Parameters.AddWithValue("$id", deviceId);
                    cmd.Parameters.Add("$ep", SqliteType.Text).Value = string.IsNullOrEmpty(remoteEp) ? (object)DBNull.Value : remoteEp;
                    cmd.Parameters.AddWithValue("$evt", evt ?? "");
                    cmd.Parameters.AddWithValue("$t", occurredAt.ToString(TimeFmt, CultureInfo.InvariantCulture));
                    cmd.ExecuteNonQuery();
                }
            });
        }

        /// <summary>删除超过保留期的注册/注销流水；保留期 &lt;= 0 表示不清理</summary>
        internal static int PruneRegistration(int retentionDays)
        {
            if (retentionDays <= 0) { return 0; }
            GbDatabase.Ensure();
            string cutoff = DateTime.Now.AddDays(-retentionDays).ToString(TimeFmt, CultureInfo.InvariantCulture);
            return SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM gb_registration WHERE occurred_at < $cut;";
                    cmd.Parameters.AddWithValue("$cut", cutoff);
                    return cmd.ExecuteNonQuery();
                }
            });
        }

        // ------------------------------------------------------------ SIP 信令追溯

        /// <summary>追加一条设备通讯日志（与内存日志同一份内容，供重启后追溯）</summary>
        internal static void AddTrace(string deviceId, string remoteEp, string occurredAt,
            string direction, string method, string cmdType, string summary)
        {
            if (string.IsNullOrEmpty(deviceId)) { return; }

            GbDatabase.Ensure();
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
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
            });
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
            GbDatabase.Ensure();
            string cutoff = DateTime.Now.AddDays(-retentionDays).ToString(TimeFmt, CultureInfo.InvariantCulture);
            return SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM gb_sip_trace WHERE occurred_at < $cut;";
                    cmd.Parameters.AddWithValue("$cut", cutoff);
                    return cmd.ExecuteNonQuery();
                }
            });
        }

        // ------------------------------------------------------------ 通道

        /// <summary>把一次目录查询/订阅得到的通道写入 gb_channel（按通道编码 upsert）</summary>
        internal static void UpsertChannels(string deviceId, List<Catalog.Item> items)
        {
            if (string.IsNullOrEmpty(deviceId) || items == null || items.Count == 0) { return; }

            GbDatabase.Ensure();
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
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
  deleted      = 0,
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
            });
        }

        /// <summary>
        /// 目录完整刷新后，把该设备名下已不在目录中的通道标记为已删除（deleted=1，不做物理删除）。
        /// 保留行是为了留住别名/封面等人工维护信息，通道重新出现在目录里时 UpsertChannels 会把 deleted 复位为 0。
        /// <paramref name="keepIds"/> 必须是「一次完整目录」里出现的全部通道编码：
        /// 分页目录只有所有分页都到齐才可调用，否则会把后续分页里的通道误标为删除。
        /// 返回本次被标记删除的通道编码。
        /// </summary>
        internal static List<string> MarkChannelsDeleted(string deviceId, ICollection<string> keepIds)
        {
            var removed = new List<string>();
            if (string.IsNullOrWhiteSpace(deviceId) || keepIds == null || keepIds.Count == 0)
            {
                return removed;
            }

            string id = deviceId.Trim();
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string cid in keepIds)
            {
                if (!string.IsNullOrEmpty(cid)) { keep.Add(cid); }
            }

            GbDatabase.Ensure();
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                var stale = new List<string>();
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT channel_id FROM gb_channel WHERE device_id = $id AND deleted = 0;";
                    cmd.Parameters.AddWithValue("$id", id);
                    using (SqliteDataReader reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            string cid = reader.IsDBNull(0) ? null : reader.GetString(0);
                            if (!string.IsNullOrEmpty(cid) && !keep.Contains(cid))
                            {
                                stale.Add(cid);
                            }
                        }
                    }
                }
                if (stale.Count == 0) { return; }

                using (SqliteTransaction tx = conn.BeginTransaction())
                using (SqliteCommand del = conn.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = "UPDATE gb_channel SET deleted = 1 WHERE channel_id = $cid;";
                    SqliteParameter p = del.Parameters.Add("$cid", SqliteType.Text);
                    foreach (string cid in stale)
                    {
                        p.Value = cid;
                        del.ExecuteNonQuery();
                    }
                    tx.Commit();
                }
                removed.AddRange(stale);
            });
            return removed;
        }

        /// <summary>某台设备已写入的通道数（目录缓存是内存态，重启后用它兜底）</summary>
        internal static int CountChannels(string deviceId)
        {
            if (string.IsNullOrEmpty(deviceId)) { return 0; }
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM gb_channel WHERE device_id = $id AND deleted = 0;";
                cmd.Parameters.AddWithValue("$id", deviceId);
                object value = cmd.ExecuteScalar();
                return value == null || value == DBNull.Value ? 0 : Convert.ToInt32(value);
            }
        }

        /// <summary>读取已落库的通道；deviceId 为空表示全部设备</summary>
        internal static List<PersistedChannel> LoadChannels(string deviceId)
        {
            var list = new List<PersistedChannel>();
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
SELECT c.channel_id, c.device_id,
       CASE WHEN IFNULL(c.alias, '') <> '' THEN c.alias ELSE c.name END AS name,
       c.manufacturer, c.model, c.owner, c.civil_code,
       c.address, c.parent_id, c.status, c.longitude, c.latitude, c.updated_at,
       IFNULL(c.alias, ''),
       IFNULL((SELECT k.updated_at FROM gb_channel_cover k WHERE k.channel_id = c.channel_id), '')
FROM gb_channel c
WHERE c.deleted = 0 AND ($id = '' OR c.device_id = $id)
ORDER BY c.device_id, name, c.channel_id;";
                cmd.Parameters.AddWithValue("$id", deviceId ?? "");

                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        list.Add(new PersistedChannel
                        {
                            ChannelId = reader.IsDBNull(0) ? "" : reader.GetString(0),
                            DeviceId = reader.IsDBNull(1) ? "" : reader.GetString(1),
                            Name = reader.IsDBNull(2) ? "" : reader.GetString(2),
                            Manufacturer = reader.IsDBNull(3) ? "" : reader.GetString(3),
                            Model = reader.IsDBNull(4) ? "" : reader.GetString(4),
                            Owner = reader.IsDBNull(5) ? "" : reader.GetString(5),
                            CivilCode = reader.IsDBNull(6) ? "" : reader.GetString(6),
                            Address = reader.IsDBNull(7) ? "" : reader.GetString(7),
                            ParentId = reader.IsDBNull(8) ? "" : reader.GetString(8),
                            Status = reader.IsDBNull(9) ? "" : reader.GetString(9),
                            Longitude = reader.IsDBNull(10) ? 0 : reader.GetDouble(10),
                            Latitude = reader.IsDBNull(11) ? 0 : reader.GetDouble(11),
                            UpdatedAt = reader.IsDBNull(12) ? "" : reader.GetString(12),
                            Alias = reader.IsDBNull(13) ? "" : reader.GetString(13),
                            CoverUpdatedAt = reader.IsDBNull(14) ? "" : reader.GetString(14)
                        });
                    }
                }
            }
            return list;
        }

        /// <summary>
        /// 保存控制台里编辑的通道名称。写的是 alias 列，设备重新上报目录时只更新 name，
        /// 所以自定义名称不会被覆盖；传入空字符串表示恢复成设备上报的名称。
        /// </summary>
        internal static bool UpdateChannelAlias(string channelId, string alias)
        {
            if (string.IsNullOrWhiteSpace(channelId)) { throw new ArgumentException("缺少通道编码"); }

            string value = (alias ?? "").Trim();
            int rows = 0;
            GbDatabase.Ensure();
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "UPDATE gb_channel SET alias = $alias WHERE channel_id = $id;";
                    cmd.Parameters.AddWithValue("$alias", value);
                    cmd.Parameters.AddWithValue("$id", channelId.Trim());
                    rows = cmd.ExecuteNonQuery();
                }
            });
            return rows > 0;
        }

        /// <summary>通道所属设备编码；通道不存在时返回空串。</summary>
        internal static string GetChannelDeviceId(string channelId)
        {
            if (string.IsNullOrWhiteSpace(channelId)) { return ""; }
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT device_id FROM gb_channel WHERE channel_id = $id AND deleted = 0;";
                cmd.Parameters.AddWithValue("$id", channelId.Trim());
                object value = cmd.ExecuteScalar();
                return value == null || value == DBNull.Value ? "" : value.ToString();
            }
        }

        /// <summary>
        /// 点播会话里按 SSRC 反查「设备编码 / 通道编码」，用于录像按 设备/通道/日期 分目录落盘。
        /// gb_play_session.device_id 存的是通道编码（gbid），这里联表取真正的设备编码。
        /// </summary>
        internal static bool ResolveSsrcChannel(uint ssrc, out string deviceId, out string channelId)
        {
            deviceId = "";
            channelId = "";
            try
            {
                using (SqliteConnection conn = GbDatabase.Open())
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"
SELECT IFNULL(c.device_id, ''), IFNULL(s.device_id, '')
FROM gb_play_session s
LEFT JOIN gb_channel c ON c.channel_id = s.device_id
WHERE s.ssrc = $ssrc
ORDER BY s.started_at DESC
LIMIT 1;";
                    cmd.Parameters.AddWithValue("$ssrc", (long)ssrc);
                    using (SqliteDataReader reader = cmd.ExecuteReader())
                    {
                        if (reader.Read())
                        {
                            string dbDeviceId = reader.IsDBNull(0) ? "" : reader.GetString(0);
                            string dbChannelId = reader.IsDBNull(1) ? "" : reader.GetString(1);
                            if (!string.IsNullOrEmpty(dbChannelId))
                            {
                                deviceId = dbDeviceId;
                                channelId = dbChannelId;
                                return true;
                            }
                        }
                    }
                }
            }
            catch
            {
                // 读库异常时继续走下面的进程内兜底
            }

            // 点播会话是后台任务异步落库的：首包 RTP 到达后立刻催关键帧时，库里可能还没有这一行，
            // 会表现为「SSRC 查不到通道 → 关键帧请求发不出去」，HLS 首片因此退化为等设备自然 I 帧。
            // 进程内映射在 StartLive 返回前就已写入，这里用它兜底。
            string mappedChannelId;
            if (PlaySessionRecorder.TryGetChannel(ssrc, out mappedChannelId))
            {
                channelId = mappedChannelId;
                deviceId = ResolveDeviceOfChannel(mappedChannelId) ?? "";
                return true;
            }
            return false;
        }

        /// <summary>保存通道封面图（整行替换）。data 是 JPEG/PNG 原始字节。</summary>
        internal static void SaveChannelCover(string channelId, string contentType, byte[] data)
        {
            if (string.IsNullOrWhiteSpace(channelId)) { throw new ArgumentException("缺少通道编码"); }
            if (data == null || data.Length == 0) { throw new ArgumentException("封面图内容为空"); }

            GbDatabase.Ensure();
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"
INSERT INTO gb_channel_cover(channel_id, content_type, data, updated_at)
VALUES($id, $ct, $data, $now)
ON CONFLICT(channel_id) DO UPDATE SET
  content_type = excluded.content_type,
  data = excluded.data,
  updated_at = excluded.updated_at;";
                    cmd.Parameters.AddWithValue("$id", channelId.Trim());
                    cmd.Parameters.AddWithValue("$ct", string.IsNullOrWhiteSpace(contentType) ? "image/jpeg" : contentType);
                    cmd.Parameters.Add("$data", SqliteType.Blob).Value = data;
                    cmd.Parameters.AddWithValue("$now", DateTime.Now.ToString(TimeFmt));
                    cmd.ExecuteNonQuery();
                }
            });
        }

        /// <summary>读取通道封面图；没有时返回 null（contentType 同时置空）。</summary>
        internal static byte[] LoadChannelCover(string channelId, out string contentType)
        {
            contentType = null;
            if (string.IsNullOrWhiteSpace(channelId)) { return null; }

            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT content_type, data FROM gb_channel_cover WHERE channel_id = $id;";
                cmd.Parameters.AddWithValue("$id", channelId.Trim());
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    if (!reader.Read()) { return null; }
                    contentType = reader.IsDBNull(0) ? "image/jpeg" : reader.GetString(0);
                    return reader.IsDBNull(1) ? null : (byte[])reader.GetValue(1);
                }
            }
        }

        /// <summary>
        /// 按通道编码反查所属设备编码（持久化表；查不到时按 GB28181 编码规则把 131 段换成 132 推算）。
        /// 供 SIP 侧在目录缓存为空（例如服务刚重启、还没查过目录）时兜底解析通道归属。
        /// </summary>
        internal static string ResolveDeviceOfChannel(string channelId)
        {
            if (string.IsNullOrWhiteSpace(channelId)) { return null; }
            try
            {
                using (SqliteConnection conn = GbDatabase.Open())
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT device_id FROM gb_channel WHERE channel_id = $c AND deleted = 0 LIMIT 1;";
                    cmd.Parameters.AddWithValue("$c", channelId.Trim());
                    object value = cmd.ExecuteScalar();
                    if (value != null && value != DBNull.Value)
                    {
                        string deviceId = Convert.ToString(value);
                        if (!string.IsNullOrEmpty(deviceId)) { return deviceId; }
                    }
                }
            }
            catch
            {
                // 读库失败时退回编码规则推算
            }

            string id = channelId.Trim();
            if (id.Length == 20 && id.Substring(10, 3) == "131")
            {
                return id.Substring(0, 10) + "132" + id.Substring(13);
            }
            return null;
        }

        /// <summary>通道总数与最近一次落库时间（控制台刷新目录后用于提示）</summary>
        internal static ChannelStats GetChannelStats()
        {
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*), COALESCE(MAX(updated_at), '') FROM gb_channel WHERE deleted = 0;";
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    if (!reader.Read()) { return new ChannelStats(); }
                    return new ChannelStats
                    {
                        Count = reader.IsDBNull(0) ? 0 : reader.GetInt32(0),
                        UpdatedAt = reader.IsDBNull(1) ? "" : reader.GetString(1)
                    };
                }
            }
        }

        /// <summary>每台设备已落库的通道数（一次聚合查询，避免按设备逐条 COUNT）</summary>
        internal static Dictionary<string, int> GetChannelCounts()
        {
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT device_id, COUNT(*) FROM gb_channel WHERE deleted = 0 GROUP BY device_id;";
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        if (reader.IsDBNull(0)) { continue; }
                        counts[reader.GetString(0)] = reader.GetInt32(1);
                    }
                }
            }
            return counts;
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

            GbDatabase.Ensure();
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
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
            });
        }

        /// <summary>把会话标记为已结束；已经结束的行不重复更新（保留首次的结束原因）</summary>
        internal static void EndPlaySession(string sessionId, string reason)
        {
            if (string.IsNullOrEmpty(sessionId)) { return; }

            GbDatabase.Ensure();
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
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
            });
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

        /// <summary>
        /// 分页查询点播会话记录（播放记录页与设备详情页共用）。
        /// deviceId 同时匹配「所属设备」和「通道编码」；channelId 只匹配通道；keyword 模糊匹配会话号/编码/通道名。
        /// </summary>
        internal static List<PlaySessionRow> QueryPlaySessions(string deviceId, string channelId, string state,
            string keyword, int limit, int offset, out long total)
        {
            total = 0;
            var terms = new List<string>();
            var values = new List<KeyValuePair<string, string>>();
            if (!string.IsNullOrWhiteSpace(deviceId))
            {
                terms.Add("(c.device_id = $dev OR s.device_id = $dev)");
                values.Add(new KeyValuePair<string, string>("$dev", deviceId.Trim()));
            }
            if (!string.IsNullOrWhiteSpace(channelId))
            {
                terms.Add("s.device_id = $ch");
                values.Add(new KeyValuePair<string, string>("$ch", channelId.Trim()));
            }
            if (!string.IsNullOrWhiteSpace(state))
            {
                terms.Add("s.state = $st");
                values.Add(new KeyValuePair<string, string>("$st", state.Trim().ToUpperInvariant()));
            }
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                terms.Add("(s.session_id LIKE $kw OR s.device_id LIKE $kw OR IFNULL(c.name, '') LIKE $kw OR IFNULL(c.alias, '') LIKE $kw)");
                values.Add(new KeyValuePair<string, string>("$kw", "%" + keyword.Trim() + "%"));
            }

            string whereSql = terms.Count > 0 ? " WHERE " + string.Join(" AND ", terms) : "";
            const string fromSql = @"
FROM gb_play_session s
LEFT JOIN gb_channel c ON c.channel_id = s.device_id";

            void Bind(SqliteCommand cmd)
            {
                foreach (KeyValuePair<string, string> kv in values)
                {
                    cmd.Parameters.AddWithValue(kv.Key, kv.Value);
                }
            }

            var list = new List<PlaySessionRow>();
            using (SqliteConnection conn = GbDatabase.Open())
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT COUNT(*)" + fromSql + whereSql + ";";
                    Bind(cmd);
                    total = Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
                }

                if (total == 0) { return list; }

                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"
SELECT s.session_id, s.device_id, IFNULL(c.alias, ''), IFNULL(c.name, ''), IFNULL(c.device_id, ''),
       s.business_type, s.media_ip, s.media_port, s.ssrc, s.started_at, s.ended_at, s.end_reason, s.state" +
                        fromSql + whereSql + @"
ORDER BY s.started_at DESC, s.session_id DESC
LIMIT $limit OFFSET $offset;";
                    Bind(cmd);
                    cmd.Parameters.AddWithValue("$limit", Math.Max(1, limit));
                    cmd.Parameters.AddWithValue("$offset", Math.Max(0, offset));
                    using (SqliteDataReader reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            string alias = reader.IsDBNull(2) ? "" : reader.GetString(2);
                            string name = reader.IsDBNull(3) ? "" : reader.GetString(3);
                            list.Add(new PlaySessionRow
                            {
                                SessionId = reader.IsDBNull(0) ? "" : reader.GetString(0),
                                ChannelId = reader.IsDBNull(1) ? "" : reader.GetString(1),
                                ChannelName = string.IsNullOrEmpty(alias) ? name : alias,
                                DeviceId = reader.IsDBNull(4) ? "" : reader.GetString(4),
                                BusinessType = reader.IsDBNull(5) ? "" : reader.GetString(5),
                                MediaIp = reader.IsDBNull(6) ? "" : reader.GetString(6),
                                MediaPort = reader.IsDBNull(7) ? 0 : reader.GetInt32(7),
                                Ssrc = reader.IsDBNull(8) ? 0 : (uint)reader.GetInt64(8),
                                StartedAt = reader.IsDBNull(9) ? "" : reader.GetString(9),
                                EndedAt = reader.IsDBNull(10) ? "" : reader.GetString(10),
                                EndReason = reader.IsDBNull(11) ? "" : reader.GetString(11),
                                State = reader.IsDBNull(12) ? "" : reader.GetString(12)
                            });
                        }
                    }
                }
            }
            return list;
        }

        // ------------------------------------------------------------ 系统配置（key-value）

        /// <summary>读取一条系统配置；不存在或为空返回 defaultValue（读操作不走写队列，WAL 下读不阻塞）</summary>
        internal static string GetConfig(string key, string defaultValue = "")
        {
            if (string.IsNullOrEmpty(key)) { return defaultValue; }
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT value FROM gb_system_config WHERE key = $k;";
                cmd.Parameters.AddWithValue("$k", key);
                object value = cmd.ExecuteScalar();
                return value == null || value == DBNull.Value ? defaultValue : value.ToString();
            }
        }

        /// <summary>写入一条系统配置（upsert）</summary>
        internal static void SetConfig(string key, string value)
        {
            if (string.IsNullOrEmpty(key)) { return; }
            GbDatabase.Ensure();
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"
INSERT INTO gb_system_config(key, value, updated_at)
VALUES($k, $v, $now)
ON CONFLICT(key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;";
                    cmd.Parameters.AddWithValue("$k", key);
                    cmd.Parameters.Add("$v", SqliteType.Text).Value = string.IsNullOrEmpty(value) ? (object)DBNull.Value : value;
                    cmd.Parameters.AddWithValue("$now", DateTime.Now.ToString(TimeFmt, CultureInfo.InvariantCulture));
                    cmd.ExecuteNonQuery();
                }
            });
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
