using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace GB28181.Server.Data
{
    /// <summary>设备位置树上的一个节点（gb_location）</summary>
    internal sealed class LocationRecord
    {
        public long Id { get; set; }
        public long? ParentId { get; set; }
        public string Name { get; set; }
        public int SortOrder { get; set; }
    }

    /// <summary>设备在平台侧的附加信息（名称 / 所属位置 / 标签 / 设备形态），与 SIP 运行状态分开存</summary>
    internal sealed class DeviceProfile
    {
        public string DeviceId { get; set; }
        public string Alias { get; set; }
        public long? LocationId { get; set; }
        public string Tags { get; set; }
        /// <summary>设备形态：normal=普通设备，virtual=虚拟设备</summary>
        public string Form { get; set; }
        /// <summary>安装地：省 / 市 / 区（县）</summary>
        public string Province { get; set; }
        public string City { get; set; }
        public string District { get; set; }
        /// <summary>安装位置（详细地址）</summary>
        public string Address { get; set; }
        /// <summary>安装坐标，WGS84（GB/T 28181 约定），地图页渲染时再转换为百度 BD09</summary>
        public double? Longitude { get; set; }
        public double? Latitude { get; set; }
    }

    /// <summary>
    /// 设备位置树 + 设备扩展信息（名称/位置/标签）。
    /// 与 DeviceRepository（SIP 运行状态）分开，避免把控制台维护的业务字段混进注册流程。
    /// </summary>
    internal static class DeviceProfileRepository
    {
        private const string TimeFmt = "yyyy-MM-dd HH:mm:ss";

        // ------------------------------------------------------------ 位置树

        internal static List<LocationRecord> LoadLocations()
        {
            var list = new List<LocationRecord>();
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT id, parent_id, name, sort_order FROM gb_location ORDER BY sort_order, id;";
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        list.Add(new LocationRecord
                        {
                            Id = reader.GetInt64(0),
                            ParentId = reader.IsDBNull(1) ? (long?)null : reader.GetInt64(1),
                            Name = reader.IsDBNull(2) ? "" : reader.GetString(2),
                            SortOrder = reader.IsDBNull(3) ? 0 : reader.GetInt32(3)
                        });
                    }
                }
            }
            return list;
        }

        /// <summary>ancestorId 是否落在 nodeId 的子树里（防止把节点挂到自己的下级之下）</summary>
        private static bool IsDescendant(SqliteConnection conn, long ancestorId, long nodeId)
        {
            var queue = new Queue<long>();
            queue.Enqueue(nodeId);
            while (queue.Count > 0)
            {
                long cur = queue.Dequeue();
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT id FROM gb_location WHERE parent_id=$p;";
                    cmd.Parameters.AddWithValue("$p", cur);
                    using (SqliteDataReader reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            long child = reader.GetInt64(0);
                            if (child == ancestorId) { return true; }
                            queue.Enqueue(child);
                        }
                    }
                }
            }
            return false;
        }

        /// <summary>新增（id=0）或重命名/改父节点（id&gt;0）。返回位置 Id。</summary>
        internal static long SaveLocation(long id, long? parentId, string name)
        {
            string trimmed = (name ?? "").Trim();
            if (trimmed.Length == 0) { throw new ArgumentException("位置名称不能为空"); }
            if (id > 0 && parentId.HasValue && parentId.Value == id)
            {
                throw new ArgumentException("上级位置不能是自己");
            }

            GbDatabase.Ensure();
            return SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                string now = DateTime.Now.ToString(TimeFmt);
                if (id > 0)
                {
                    // 防御：不能把节点挂到自己的下级之下（前端树递归渲染会死循环）
                    if (parentId.HasValue && IsDescendant(conn, parentId.Value, id))
                    {
                        throw new ArgumentException("不能把位置移动到自己的下级之下");
                    }
                    using (SqliteCommand cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = "UPDATE gb_location SET parent_id=$p, name=$n, updated_at=$t WHERE id=$id;";
                        cmd.Parameters.AddWithValue("$p", (object)parentId ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("$n", trimmed);
                        cmd.Parameters.AddWithValue("$t", now);
                        cmd.Parameters.AddWithValue("$id", id);
                        cmd.ExecuteNonQuery();
                    }
                    return id;
                }

                int order = 0;
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT COALESCE(MAX(sort_order), 0) + 1 FROM gb_location WHERE ($p IS NULL AND parent_id IS NULL) OR parent_id = $p;";
                    cmd.Parameters.AddWithValue("$p", (object)parentId ?? DBNull.Value);
                    object v = cmd.ExecuteScalar();
                    order = v == null || v == DBNull.Value ? 1 : Convert.ToInt32(v);
                }

                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"INSERT INTO gb_location(parent_id, name, sort_order, created_at, updated_at)
VALUES($p, $n, $o, $t, $t); SELECT last_insert_rowid();";
                    cmd.Parameters.AddWithValue("$p", (object)parentId ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$n", trimmed);
                    cmd.Parameters.AddWithValue("$o", order);
                    cmd.Parameters.AddWithValue("$t", now);
                    return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
                }
            });
        }

        /// <summary>删除位置（连同下级位置），该范围内的设备回到「未设位置」。返回删除的位置数。</summary>
        internal static int DeleteLocation(long id)
        {
            if (id <= 0) { return 0; }
            GbDatabase.Ensure();
            return SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                var ids = new List<long>();
                var queue = new Queue<long>();
                queue.Enqueue(id);
                while (queue.Count > 0)
                {
                    long cur = queue.Dequeue();
                    if (ids.Contains(cur)) { continue; }
                    ids.Add(cur);
                    using (SqliteCommand cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = "SELECT id FROM gb_location WHERE parent_id=$p;";
                        cmd.Parameters.AddWithValue("$p", cur);
                        using (SqliteDataReader reader = cmd.ExecuteReader())
                        {
                            while (reader.Read()) { queue.Enqueue(reader.GetInt64(0)); }
                        }
                    }
                }

                using (SqliteTransaction tx = conn.BeginTransaction())
                {
                    foreach (long locId in ids)
                    {
                        using (SqliteCommand cmd = conn.CreateCommand())
                        {
                            cmd.Transaction = tx;
                            cmd.CommandText = "UPDATE gb_device SET location_id = NULL WHERE location_id = $id;";
                            cmd.Parameters.AddWithValue("$id", locId);
                            cmd.ExecuteNonQuery();
                        }
                        using (SqliteCommand cmd = conn.CreateCommand())
                        {
                            cmd.Transaction = tx;
                            cmd.CommandText = "DELETE FROM gb_location WHERE id = $id;";
                            cmd.Parameters.AddWithValue("$id", locId);
                            cmd.ExecuteNonQuery();
                        }
                    }
                    tx.Commit();
                }
                return ids.Count;
            });
        }

        // ------------------------------------------------------------ 设备扩展信息

        internal static Dictionary<string, DeviceProfile> LoadProfiles()
        {
            var map = new Dictionary<string, DeviceProfile>(StringComparer.OrdinalIgnoreCase);
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT device_id, alias, location_id, tags, device_form,
       province, city, district, address, longitude, latitude
FROM gb_device;";
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        string id = reader.IsDBNull(0) ? "" : reader.GetString(0);
                        if (id.Length == 0) { continue; }
                        map[id] = new DeviceProfile
                        {
                            DeviceId = id,
                            Alias = reader.IsDBNull(1) ? "" : reader.GetString(1),
                            LocationId = reader.IsDBNull(2) ? (long?)null : reader.GetInt64(2),
                            Tags = reader.IsDBNull(3) ? "" : reader.GetString(3),
                            Form = reader.IsDBNull(4) ? "" : reader.GetString(4),
                            Province = reader.IsDBNull(5) ? "" : reader.GetString(5),
                            City = reader.IsDBNull(6) ? "" : reader.GetString(6),
                            District = reader.IsDBNull(7) ? "" : reader.GetString(7),
                            Address = reader.IsDBNull(8) ? "" : reader.GetString(8),
                            Longitude = reader.IsDBNull(9) ? (double?)null : reader.GetDouble(9),
                            Latitude = reader.IsDBNull(10) ? (double?)null : reader.GetDouble(10)
                        };
                    }
                }
            }
            return map;
        }

        /// <summary>更新设备的名称 / 所属位置 / 标签 / 设备形态 / 安装地与坐标（只动这些列，不影响注册状态）。</summary>
        internal static void UpdateProfile(string deviceId, string alias, long? locationId, string tags, string form,
            string province, string city, string district, string address, double? longitude, double? latitude)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) { throw new ArgumentException("缺少设备编码"); }
            string normalizedForm = string.Equals((form ?? "").Trim(), "virtual", StringComparison.OrdinalIgnoreCase)
                ? "virtual" : "normal";
            GbDatabase.Ensure();
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"UPDATE gb_device SET alias=$a, location_id=$l, tags=$t, device_form=$f,
       province=$p, city=$c, district=$d, address=$ad, longitude=$lon, latitude=$lat, updated_at=$u
WHERE device_id=$id;";
                    cmd.Parameters.AddWithValue("$a", (alias ?? "").Trim());
                    cmd.Parameters.AddWithValue("$l", (object)locationId ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$t", (tags ?? "").Trim());
                    cmd.Parameters.AddWithValue("$f", normalizedForm);
                    cmd.Parameters.AddWithValue("$p", (province ?? "").Trim());
                    cmd.Parameters.AddWithValue("$c", (city ?? "").Trim());
                    cmd.Parameters.AddWithValue("$d", (district ?? "").Trim());
                    cmd.Parameters.AddWithValue("$ad", (address ?? "").Trim());
                    cmd.Parameters.AddWithValue("$lon", (object)longitude ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$lat", (object)latitude ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$u", DateTime.Now.ToString(TimeFmt));
                    cmd.Parameters.AddWithValue("$id", deviceId.Trim());
                    cmd.ExecuteNonQuery();
                }
            });
        }

        /// <summary>
        /// 给模拟器生成的设备打「虚拟设备」标签：这些设备的通道名形如 “Channel 1 / Channel 2”，
        /// 真实摄像机的目录名不会长这样。只追加、不覆盖已有标签，重复调用无副作用。
        /// 返回本次新增标签的设备数。
        /// </summary>
        internal static int TagSimulatedDevices()
        {
            List<KeyValuePair<string, int>> candidates;
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT device_id,
       SUM(CASE WHEN name LIKE 'Channel %' THEN 1 ELSE 0 END) AS sim,
       COUNT(*) AS total
FROM gb_channel
WHERE deleted = 0
GROUP BY device_id;";
                var list = new List<KeyValuePair<string, int>>();
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        string id = reader.IsDBNull(0) ? "" : reader.GetString(0);
                        int sim = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
                        int total = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
                        if (id.Length > 0 && total > 0 && sim == total)
                        {
                            list.Add(new KeyValuePair<string, int>(id, total));
                        }
                    }
                }
                candidates = list;
            }
            if (candidates.Count == 0) { return 0; }

            GbDatabase.Ensure();
            return SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                int changed = 0;
                foreach (var pair in candidates)
                {
                    string tags = "";
                    bool exists;
                    using (SqliteCommand q = conn.CreateCommand())
                    {
                        q.CommandText = "SELECT tags FROM gb_device WHERE device_id = $id;";
                        q.Parameters.AddWithValue("$id", pair.Key);
                        object v = q.ExecuteScalar();
                        // ExecuteScalar：设备行不存在返回 null；行存在但 tags 为 NULL 时返回 DBNull
                        exists = v != null;
                        tags = v == null || v == DBNull.Value
                            ? ""
                            : Convert.ToString(v, CultureInfo.InvariantCulture);
                    }
                    if (!exists)
                    {
                        // 设备行还没落库：跳过，等设备注册后再打标
                        continue;
                    }

                    var items = tags.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries)
                                    .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
                    if (items.Any(x => string.Equals(x, "虚拟设备", StringComparison.Ordinal))) { continue; }
                    items.Add("虚拟设备");

                    using (SqliteCommand q = conn.CreateCommand())
                    {
                        q.CommandText = "UPDATE gb_device SET tags = $t, device_form = 'virtual', updated_at = $u WHERE device_id = $id;";
                        q.Parameters.AddWithValue("$t", string.Join(",", items));
                        q.Parameters.AddWithValue("$u", DateTime.Now.ToString(TimeFmt));
                        q.Parameters.AddWithValue("$id", pair.Key);
                        q.ExecuteNonQuery();
                    }
                    changed++;
                }
                return changed;
            });
        }
    }
}
