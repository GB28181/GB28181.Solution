using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;

namespace GB28181.Server.Data
{
    /// <summary>云录像计划（gb_record_plan）：一个通道一条，slots 为 7×48 的 0/1 串</summary>
    internal sealed class RecordPlanRecord
    {
        public string ChannelId { get; set; }
        public string DeviceId { get; set; }
        public string Name { get; set; }
        public bool Enabled { get; set; }
        public string Description { get; set; }
        /// <summary>周一至周日、每天 48 个 30 分钟格子，长度 336</summary>
        public string Slots { get; set; }
        public string UpdatedAt { get; set; }
    }

    /// <summary>
    /// 云录像计划读写。计划只描述「什么时候录」，本身不触发录像；
    /// 录像文件来自流媒体节点的落盘目录（见 CloudRecordService）。
    /// </summary>
    internal static class RecordPlanRepository
    {
        internal const int DayCount = 7;
        internal const int SlotsPerDay = 48;
        internal const int SlotCount = DayCount * SlotsPerDay;
        private const string TimeFmt = "yyyy-MM-dd HH:mm:ss";

        internal static List<RecordPlanRecord> LoadAll()
        {
            var list = new List<RecordPlanRecord>();
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT channel_id, device_id, name, enabled, description, slots, updated_at
FROM gb_record_plan ORDER BY device_id, channel_id;";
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

        internal static RecordPlanRecord Load(string channelId)
        {
            if (string.IsNullOrWhiteSpace(channelId)) { return null; }
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT channel_id, device_id, name, enabled, description, slots, updated_at
FROM gb_record_plan WHERE channel_id=$c;";
                cmd.Parameters.AddWithValue("$c", channelId.Trim());
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    return reader.Read() ? ReadRow(reader) : null;
                }
            }
        }

        /// <summary>新增或覆盖某个通道的计划</summary>
        internal static void Save(RecordPlanRecord plan)
        {
            if (plan == null || string.IsNullOrWhiteSpace(plan.ChannelId))
            {
                throw new ArgumentException("缺少通道编码");
            }

            string channelId = plan.ChannelId.Trim();
            string slots = NormalizeSlots(plan.Slots);
            string now = DateTime.Now.ToString(TimeFmt);

            GbDatabase.Ensure();
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"INSERT INTO gb_record_plan(channel_id, device_id, name, enabled, description, slots, updated_at)
VALUES($c, $d, $n, $e, $desc, $s, $t)
ON CONFLICT(channel_id) DO UPDATE SET
  device_id=excluded.device_id,
  name=excluded.name,
  enabled=excluded.enabled,
  description=excluded.description,
  slots=excluded.slots,
  updated_at=excluded.updated_at;";
                    cmd.Parameters.AddWithValue("$c", channelId);
                    cmd.Parameters.AddWithValue("$d", (object)(plan.DeviceId ?? "") ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$n", (object)(plan.Name ?? "") ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$e", plan.Enabled ? 1 : 0);
                    cmd.Parameters.AddWithValue("$desc", (object)(plan.Description ?? "") ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$s", slots);
                    cmd.Parameters.AddWithValue("$t", now);
                    cmd.ExecuteNonQuery();
                }
                return 0;
            });
        }

        internal static int Delete(string channelId)
        {
            if (string.IsNullOrWhiteSpace(channelId)) { return 0; }
            GbDatabase.Ensure();
            return SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM gb_record_plan WHERE channel_id=$c;";
                    cmd.Parameters.AddWithValue("$c", channelId.Trim());
                    return cmd.ExecuteNonQuery();
                }
            });
        }

        /// <summary>把任意输入规整成固定长度的 0/1 串（不足补 0，多余截断，非 0/1 字符按 0 处理）</summary>
        private static string NormalizeSlots(string slots)
        {
            var chars = new char[SlotCount];
            for (int i = 0; i < SlotCount; i++)
            {
                chars[i] = i < (slots ?? "").Length && slots[i] == '1' ? '1' : '0';
            }
            return new string(chars);
        }

        private static RecordPlanRecord ReadRow(SqliteDataReader reader)
        {
            return new RecordPlanRecord
            {
                ChannelId = reader.IsDBNull(0) ? "" : reader.GetString(0),
                DeviceId = reader.IsDBNull(1) ? "" : reader.GetString(1),
                Name = reader.IsDBNull(2) ? "" : reader.GetString(2),
                Enabled = !reader.IsDBNull(3) && reader.GetInt32(3) != 0,
                Description = reader.IsDBNull(4) ? "" : reader.GetString(4),
                Slots = NormalizeSlots(reader.IsDBNull(5) ? "" : reader.GetString(5)),
                UpdatedAt = reader.IsDBNull(6) ? "" : reader.GetString(6)
            };
        }
    }
}
