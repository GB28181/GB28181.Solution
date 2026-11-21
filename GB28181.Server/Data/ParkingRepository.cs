using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Nodes;
using GB28181.Logger4Net;
using Microsoft.Data.Sqlite;

namespace GB28181.Server.Data
{
    /// <summary>一条车牌识别记录（gb_plate_record 一行，截图单独读取）</summary>
    internal sealed class PlateRecord
    {
        public long Id { get; set; }
        public string PlateNo { get; set; }
        public string PlateColor { get; set; }
        public string PlateType { get; set; }
        public double Confidence { get; set; }
        public string DeviceId { get; set; }
        public string DeviceName { get; set; }
        public string ChannelId { get; set; }
        public string ChannelName { get; set; }
        public string Engine { get; set; }
        public bool HasSnapshot { get; set; }
        public string RecognizedAt { get; set; }
        public string CreatedAt { get; set; }
    }

    /// <summary>月保车辆（gb_parking_monthly 一行）</summary>
    internal sealed class MonthlyVehicle
    {
        public long Id { get; set; }
        public string PlateNo { get; set; }
        public string Owner { get; set; }
        public string Phone { get; set; }
        public string SpaceNo { get; set; }
        public string ValidFrom { get; set; }
        public string ValidTo { get; set; }
        public string Remark { get; set; }
        public bool Enabled { get; set; }
        public string CreatedAt { get; set; }
        public string UpdatedAt { get; set; }
    }

    /// <summary>临保车辆（gb_parking_temp 一行，一次停放）</summary>
    internal sealed class TempVehicle
    {
        public long Id { get; set; }
        public string PlateNo { get; set; }
        public string Owner { get; set; }
        public string Phone { get; set; }
        public string EntryTime { get; set; }
        public string ExitTime { get; set; }
        public double Fee { get; set; }
        /// <summary>in=场内，out=已离场</summary>
        public string Status { get; set; }
        public string Remark { get; set; }
        public string CreatedAt { get; set; }
        public string UpdatedAt { get; set; }
    }

    /// <summary>进出记录（gb_parking_access 一行）</summary>
    internal sealed class ParkingAccess
    {
        public long Id { get; set; }
        public string PlateNo { get; set; }
        /// <summary>in=入场，out=出场</summary>
        public string Direction { get; set; }
        /// <summary>monthly=月保，temp=临保，unknown=未知</summary>
        public string VehicleType { get; set; }
        public string AccessTime { get; set; }
        public string DeviceId { get; set; }
        public string DeviceName { get; set; }
        public string ChannelId { get; set; }
        public string ChannelName { get; set; }
        public double Fee { get; set; }
        public string Remark { get; set; }
        public string CreatedAt { get; set; }
    }

    internal sealed class AccessCreateResult
    {
        public long Id { get; set; }
        public string VehicleType { get; set; }
        public double Fee { get; set; }
        public long TempId { get; set; }
        public string Message { get; set; }
    }

    /// <summary>
    /// 停车场业务读写：车牌识别记录、月保车辆、临保车辆、进出记录。
    /// 识别记录由场景识别（车牌）成功后写入；进出登记时自动判定月保/临保并维护临保停放单。
    /// </summary>
    internal static class ParkingRepository
    {
        private static readonly ILog logger = LogManager.GetLogger("RpcServer");
        private const string TimeFmt = "yyyy-MM-dd HH:mm:ss";
        private const string DateFmt = "yyyy-MM-dd";
        private const int MaxSnapshotBytes = 2 * 1024 * 1024;

        /* ============================ 车牌识别记录 ============================ */

        /// <summary>
        /// 场景识别出车牌后批量入库。plate 节点字段：plate/number、color、type、confidence。
        /// 异常只记日志，不影响识别接口返回。
        /// </summary>
        internal static int SavePlateRecords(string gbid, JsonArray plates, byte[] snapshotJpeg, string engine)
        {
            if (plates == null || plates.Count == 0) { return 0; }
            int saved = 0;
            try
            {
                string deviceId, deviceName, channelId, channelName;
                ResolveNames(gbid, out deviceId, out deviceName, out channelId, out channelName);
                string now = DateTime.Now.ToString(TimeFmt);
                byte[] image = snapshotJpeg != null && snapshotJpeg.Length <= MaxSnapshotBytes ? snapshotJpeg : null;

                foreach (JsonNode node in plates)
                {
                    var obj = node as JsonObject;
                    if (obj == null) { continue; }
                    string plateNo = NormalizePlate(Text(obj, "plate") ?? Text(obj, "number"));
                    if (plateNo.Length == 0) { continue; }
                    string color = Text(obj, "color") ?? "";
                    string type = Text(obj, "type") ?? "";
                    double confidence = Number(obj, "confidence");

                    SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
                    {
                        using (SqliteCommand cmd = conn.CreateCommand())
                        {
                            cmd.CommandText = @"INSERT INTO gb_plate_record
(plate_no, plate_color, plate_type, confidence, device_id, device_name, channel_id, channel_name,
 engine, snapshot_type, snapshot_data, recognized_at, created_at)
VALUES ($plate, $color, $type, $confidence, $device, $deviceName, $channel, $channelName,
 $engine, $snapType, $snap, $time, $time);";
                            cmd.Parameters.AddWithValue("$plate", Limit(plateNo, 20));
                            cmd.Parameters.AddWithValue("$color", Limit(color, 20));
                            cmd.Parameters.AddWithValue("$type", Limit(type, 40));
                            cmd.Parameters.AddWithValue("$confidence", confidence);
                            cmd.Parameters.AddWithValue("$device", Limit(deviceId, 64));
                            cmd.Parameters.AddWithValue("$deviceName", Limit(deviceName, 120));
                            cmd.Parameters.AddWithValue("$channel", Limit(channelId, 64));
                            cmd.Parameters.AddWithValue("$channelName", Limit(channelName, 120));
                            cmd.Parameters.AddWithValue("$engine", Limit(engine, 40));
                            cmd.Parameters.AddWithValue("$snapType", image == null ? "" : "image/jpeg");
                            cmd.Parameters.AddWithValue("$snap", (object)image ?? DBNull.Value);
                            cmd.Parameters.AddWithValue("$time", now);
                            cmd.ExecuteNonQuery();
                        }
                        return 0;
                    });
                    saved++;
                }
            }
            catch (Exception ex)
            {
                logger.Warn("车牌识别记录入库失败: " + ex.Message);
            }
            return saved;
        }

        internal static List<PlateRecord> QueryPlateRecords(string plate, string deviceId,
            string startDate, string endDate, int limit, int offset, out long total)
        {
            string p = string.IsNullOrWhiteSpace(plate) ? "" : "%" + NormalizePlate(plate) + "%";
            string dev = (deviceId ?? "").Trim();
            string start = NormalizeDate(startDate, false);
            string end = NormalizeDate(endDate, true);
            string filter = @"WHERE ($plate = '' OR plate_no LIKE $plate)
  AND ($device = '' OR device_id = $device OR channel_id = $device)
  AND ($start = '' OR recognized_at >= $start)
  AND ($end = '' OR recognized_at <= $end)";

            var list = new List<PlateRecord>();
            total = 0;
            using (SqliteConnection conn = GbDatabase.Open())
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT COUNT(*) FROM gb_plate_record " + filter + ";";
                    BindPlateFilters(cmd, p, dev, start, end);
                    total = Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
                }

                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"SELECT id, plate_no, plate_color, plate_type, confidence,
device_id, device_name, channel_id, channel_name, engine,
CASE WHEN snapshot_data IS NULL THEN 0 ELSE 1 END, recognized_at, created_at
FROM gb_plate_record " + filter + " ORDER BY id DESC LIMIT $limit OFFSET $offset;";
                    BindPlateFilters(cmd, p, dev, start, end);
                    cmd.Parameters.AddWithValue("$limit", Math.Max(1, limit));
                    cmd.Parameters.AddWithValue("$offset", Math.Max(0, offset));
                    using (SqliteDataReader reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            list.Add(new PlateRecord
                            {
                                Id = reader.GetInt64(0),
                                PlateNo = reader.IsDBNull(1) ? "" : reader.GetString(1),
                                PlateColor = reader.IsDBNull(2) ? "" : reader.GetString(2),
                                PlateType = reader.IsDBNull(3) ? "" : reader.GetString(3),
                                Confidence = reader.IsDBNull(4) ? 0 : reader.GetDouble(4),
                                DeviceId = reader.IsDBNull(5) ? "" : reader.GetString(5),
                                DeviceName = reader.IsDBNull(6) ? "" : reader.GetString(6),
                                ChannelId = reader.IsDBNull(7) ? "" : reader.GetString(7),
                                ChannelName = reader.IsDBNull(8) ? "" : reader.GetString(8),
                                Engine = reader.IsDBNull(9) ? "" : reader.GetString(9),
                                HasSnapshot = !reader.IsDBNull(10) && reader.GetInt64(10) != 0,
                                RecognizedAt = reader.IsDBNull(11) ? "" : reader.GetString(11),
                                CreatedAt = reader.IsDBNull(12) ? "" : reader.GetString(12)
                            });
                        }
                    }
                }
            }
            return list;
        }

        internal static byte[] GetPlateSnapshot(long id, out string contentType)
        {
            contentType = "image/jpeg";
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT " +
                    "COALESCE(snapshot_type, ''), snapshot_data FROM gb_plate_record WHERE id = $id;";
                cmd.Parameters.AddWithValue("$id", id);
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    if (!reader.Read() || reader.IsDBNull(1)) { return null; }
                    string type = reader.IsDBNull(0) ? "" : reader.GetString(0);
                    if (!string.IsNullOrWhiteSpace(type)) { contentType = type; }
                    return (byte[])reader.GetValue(1);
                }
            }
        }

        internal static bool DeletePlateRecord(long id)
        {
            int affected = 0;
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM gb_plate_record WHERE id = $id;";
                    cmd.Parameters.AddWithValue("$id", id);
                    affected = cmd.ExecuteNonQuery();
                }
                return 0;
            });
            return affected > 0;
        }

        /* ============================ 月保车辆 ============================ */

        internal static List<MonthlyVehicle> QueryMonthly(string keyword)
        {
            string kw = string.IsNullOrWhiteSpace(keyword) ? "" : "%" + keyword.Trim() + "%";
            var list = new List<MonthlyVehicle>();
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT id, plate_no, COALESCE(owner, ''), COALESCE(phone, ''),
COALESCE(space_no, ''), COALESCE(valid_from, ''), COALESCE(valid_to, ''),
COALESCE(remark, ''), enabled, created_at, updated_at
FROM gb_parking_monthly
WHERE ($kw = '' OR plate_no LIKE $kw OR owner LIKE $kw OR phone LIKE $kw OR space_no LIKE $kw)
ORDER BY id DESC;";
                cmd.Parameters.AddWithValue("$kw", kw);
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        list.Add(new MonthlyVehicle
                        {
                            Id = reader.GetInt64(0),
                            PlateNo = reader.GetString(1),
                            Owner = reader.GetString(2),
                            Phone = reader.GetString(3),
                            SpaceNo = reader.GetString(4),
                            ValidFrom = reader.GetString(5),
                            ValidTo = reader.GetString(6),
                            Remark = reader.GetString(7),
                            Enabled = reader.GetInt64(8) != 0,
                            CreatedAt = reader.GetString(9),
                            UpdatedAt = reader.GetString(10)
                        });
                    }
                }
            }
            return list;
        }

        internal static long SaveMonthly(long id, string plateNo, string owner, string phone,
            string spaceNo, string validFrom, string validTo, string remark, bool enabled, out string error)
        {
            error = "";
            string plate = NormalizePlate(plateNo);
            if (plate.Length == 0) { error = "请填写车牌号"; return 0; }
            string now = DateTime.Now.ToString(TimeFmt);
            long result = 0;
            string saveError = "";

            try
            {
                SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
                {
                    using (SqliteCommand check = conn.CreateCommand())
                    {
                        check.CommandText = "SELECT id FROM gb_parking_monthly WHERE plate_no = $plate AND id <> $id;";
                        check.Parameters.AddWithValue("$plate", plate);
                        check.Parameters.AddWithValue("$id", id);
                        object exists = check.ExecuteScalar();
                        if (exists != null && exists != DBNull.Value)
                        {
                            saveError = "该车牌已存在月保档案";
                            return 0;
                        }
                    }

                    using (SqliteCommand cmd = conn.CreateCommand())
                    {
                        if (id > 0)
                        {
                            cmd.CommandText = @"UPDATE gb_parking_monthly
SET plate_no = $plate, owner = $owner, phone = $phone, space_no = $space,
    valid_from = $from, valid_to = $to, remark = $remark, enabled = $enabled, updated_at = $now
WHERE id = $id;";
                            cmd.Parameters.AddWithValue("$id", id);
                        }
                        else
                        {
                            cmd.CommandText = @"INSERT INTO gb_parking_monthly
(plate_no, owner, phone, space_no, valid_from, valid_to, remark, enabled, created_at, updated_at)
VALUES ($plate, $owner, $phone, $space, $from, $to, $remark, $enabled, $now, $now)
RETURNING id;";
                        }
                        cmd.Parameters.AddWithValue("$plate", Limit(plate, 20));
                        cmd.Parameters.AddWithValue("$owner", Limit(owner, 60));
                        cmd.Parameters.AddWithValue("$phone", Limit(phone, 30));
                        cmd.Parameters.AddWithValue("$space", Limit(spaceNo, 30));
                        cmd.Parameters.AddWithValue("$from", Limit(validFrom, 20));
                        cmd.Parameters.AddWithValue("$to", Limit(validTo, 20));
                        cmd.Parameters.AddWithValue("$remark", Limit(remark, 500));
                        cmd.Parameters.AddWithValue("$enabled", enabled ? 1 : 0);
                        cmd.Parameters.AddWithValue("$now", now);
                        if (id > 0)
                        {
                            cmd.ExecuteNonQuery();
                            result = id;
                        }
                        else
                        {
                            object value = cmd.ExecuteScalar();
                            result = value == null || value == DBNull.Value ? 0 : Convert.ToInt64(value);
                        }
                    }
                    return 0;
                });
                if (result <= 0 && saveError.Length > 0) { error = saveError; }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                logger.Warn("保存月保车辆失败: " + ex.Message);
                return 0;
            }
            return result;
        }

        internal static bool DeleteMonthly(long id)
        {
            int affected = 0;
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM gb_parking_monthly WHERE id = $id;";
                    cmd.Parameters.AddWithValue("$id", id);
                    affected = cmd.ExecuteNonQuery();
                }
                return 0;
            });
            return affected > 0;
        }

        /// <summary>判断车牌在某天是否处于月保有效期</summary>
        internal static bool IsMonthlyValid(string plateNo, string accessTime)
        {
            string plate = NormalizePlate(plateNo);
            if (plate.Length == 0) { return false; }
            string day = ToDay(accessTime);
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT COUNT(*) FROM gb_parking_monthly
WHERE plate_no = $plate AND enabled = 1
  AND (valid_from IS NULL OR valid_from = '' OR valid_from <= $day)
  AND (valid_to IS NULL OR valid_to = '' OR valid_to >= $day);";
                cmd.Parameters.AddWithValue("$plate", plate);
                cmd.Parameters.AddWithValue("$day", day);
                return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L) > 0;
            }
        }

        /* ============================ 临保车辆 ============================ */

        internal static List<TempVehicle> QueryTemp(string keyword, string status)
        {
            string kw = string.IsNullOrWhiteSpace(keyword) ? "" : "%" + keyword.Trim() + "%";
            string st = (status ?? "").Trim().ToLowerInvariant();
            if (st != "in" && st != "out") { st = ""; }
            var list = new List<TempVehicle>();
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT id, plate_no, COALESCE(owner, ''), COALESCE(phone, ''),
COALESCE(entry_time, ''), COALESCE(exit_time, ''), fee, status, COALESCE(remark, ''),
created_at, updated_at
FROM gb_parking_temp
WHERE ($kw = '' OR plate_no LIKE $kw OR owner LIKE $kw OR phone LIKE $kw)
  AND ($status = '' OR status = $status)
ORDER BY id DESC;";
                cmd.Parameters.AddWithValue("$kw", kw);
                cmd.Parameters.AddWithValue("$status", st);
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        list.Add(ReadTemp(reader));
                    }
                }
            }
            return list;
        }

        internal static long SaveTemp(long id, string plateNo, string owner, string phone,
            string entryTime, string exitTime, double fee, string status, string remark, out string error)
        {
            error = "";
            string plate = NormalizePlate(plateNo);
            if (plate.Length == 0) { error = "请填写车牌号"; return 0; }
            string st = (status ?? "").Trim().ToLowerInvariant();
            if (st != "in" && st != "out") { st = "in"; }
            string now = DateTime.Now.ToString(TimeFmt);
            long result = id;
            try
            {
                SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
                {
                    using (SqliteCommand cmd = conn.CreateCommand())
                    {
                        if (id > 0)
                        {
                            cmd.CommandText = @"UPDATE gb_parking_temp
SET plate_no = $plate, owner = $owner, phone = $phone, entry_time = $entry, exit_time = $exit,
    fee = $fee, status = $status, remark = $remark, updated_at = $now
WHERE id = $id;";
                            cmd.Parameters.AddWithValue("$id", id);
                        }
                        else
                        {
                            cmd.CommandText = @"INSERT INTO gb_parking_temp
(plate_no, owner, phone, entry_time, exit_time, fee, status, remark, created_at, updated_at)
VALUES ($plate, $owner, $phone, $entry, $exit, $fee, $status, $remark, $now, $now)
RETURNING id;";
                        }
                        cmd.Parameters.AddWithValue("$plate", Limit(plate, 20));
                        cmd.Parameters.AddWithValue("$owner", Limit(owner, 60));
                        cmd.Parameters.AddWithValue("$phone", Limit(phone, 30));
                        cmd.Parameters.AddWithValue("$entry", Limit(entryTime, 20));
                        cmd.Parameters.AddWithValue("$exit", Limit(exitTime, 20));
                        cmd.Parameters.AddWithValue("$fee", fee);
                        cmd.Parameters.AddWithValue("$status", st);
                        cmd.Parameters.AddWithValue("$remark", Limit(remark, 500));
                        cmd.Parameters.AddWithValue("$now", now);
                        if (id > 0)
                        {
                            cmd.ExecuteNonQuery();
                        }
                        else
                        {
                            object value = cmd.ExecuteScalar();
                            result = value == null || value == DBNull.Value ? 0 : Convert.ToInt64(value);
                        }
                    }
                    return 0;
                });
            }
            catch (Exception ex)
            {
                error = ex.Message;
                logger.Warn("保存临保车辆失败: " + ex.Message);
                return 0;
            }
            return result;
        }

        internal static bool DeleteTemp(long id)
        {
            int affected = 0;
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM gb_parking_temp WHERE id = $id;";
                    cmd.Parameters.AddWithValue("$id", id);
                    affected = cmd.ExecuteNonQuery();
                }
                return 0;
            });
            return affected > 0;
        }

        /* ============================ 进出记录 ============================ */

        internal static List<ParkingAccess> QueryAccess(string plate, string direction,
            string startDate, string endDate, int limit, int offset, out long total)
        {
            string p = string.IsNullOrWhiteSpace(plate) ? "" : "%" + NormalizePlate(plate) + "%";
            string dir = (direction ?? "").Trim().ToLowerInvariant();
            if (dir != "in" && dir != "out") { dir = ""; }
            string start = NormalizeDate(startDate, false);
            string end = NormalizeDate(endDate, true);
            string filter = @"WHERE ($plate = '' OR plate_no LIKE $plate)
  AND ($direction = '' OR direction = $direction)
  AND ($start = '' OR access_time >= $start)
  AND ($end = '' OR access_time <= $end)";

            var list = new List<ParkingAccess>();
            total = 0;
            using (SqliteConnection conn = GbDatabase.Open())
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT COUNT(*) FROM gb_parking_access " + filter + ";";
                    BindAccessFilters(cmd, p, dir, start, end);
                    total = Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
                }

                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"SELECT id, plate_no, direction, COALESCE(vehicle_type, ''),
access_time, COALESCE(device_id, ''), COALESCE(device_name, ''), COALESCE(channel_id, ''),
COALESCE(channel_name, ''), fee, COALESCE(remark, ''), created_at
FROM gb_parking_access " + filter + " ORDER BY id DESC LIMIT $limit OFFSET $offset;";
                    BindAccessFilters(cmd, p, dir, start, end);
                    cmd.Parameters.AddWithValue("$limit", Math.Max(1, limit));
                    cmd.Parameters.AddWithValue("$offset", Math.Max(0, offset));
                    using (SqliteDataReader reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            list.Add(new ParkingAccess
                            {
                                Id = reader.GetInt64(0),
                                PlateNo = reader.GetString(1),
                                Direction = reader.GetString(2),
                                VehicleType = reader.GetString(3),
                                AccessTime = reader.GetString(4),
                                DeviceId = reader.GetString(5),
                                DeviceName = reader.GetString(6),
                                ChannelId = reader.GetString(7),
                                ChannelName = reader.GetString(8),
                                Fee = reader.IsDBNull(9) ? 0 : reader.GetDouble(9),
                                Remark = reader.GetString(10),
                                CreatedAt = reader.GetString(11)
                            });
                        }
                    }
                }
            }
            return list;
        }

        /// <summary>
        /// 登记一条进出记录：未指定车辆类型时自动判定月保；临保入场自动开停放单，出场自动关单并记费。
        /// </summary>
        internal static AccessCreateResult CreateAccess(string plateNo, string direction, string accessTime,
            string vehicleType, double fee, string deviceId, string deviceName,
            string channelId, string channelName, string remark)
        {
            var result = new AccessCreateResult { VehicleType = "", Message = "" };
            string plate = NormalizePlate(plateNo);
            if (plate.Length == 0) { result.Message = "请填写车牌号"; return result; }
            string dir = (direction ?? "").Trim().ToLowerInvariant();
            if (dir != "in" && dir != "out") { result.Message = "方向必须是入场或出场"; return result; }
            string time = string.IsNullOrWhiteSpace(accessTime) ? DateTime.Now.ToString(TimeFmt) : accessTime.Trim();

            string type = (vehicleType ?? "").Trim().ToLowerInvariant();
            if (type != "monthly" && type != "temp" && type != "unknown")
            {
                type = IsMonthlyValid(plate, time) ? "monthly" : "temp";
            }
            result.VehicleType = type;
            result.Fee = fee;
            string now = DateTime.Now.ToString(TimeFmt);

            if (type == "temp")
            {
                long openId = FindOpenTempId(plate);
                if (dir == "in" && openId == 0)
                {
                    string err;
                    result.TempId = SaveTemp(0, plate, "", "", time, "", 0, "in", "识别入场自动创建", out err);
                }
                else if (dir == "out" && openId > 0)
                {
                    CloseTemp(openId, time, fee, "出场自动结算");
                    result.TempId = openId;
                }
                else if (dir == "out" && openId == 0)
                {
                    result.Message = "未找到在场临保记录，已仅登记出场流水";
                }
            }

            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"INSERT INTO gb_parking_access
(plate_no, direction, vehicle_type, access_time, device_id, device_name, channel_id, channel_name,
 fee, remark, created_at)
VALUES ($plate, $dir, $type, $time, $device, $deviceName, $channel, $channelName, $fee, $remark, $now)
RETURNING id;";
                    cmd.Parameters.AddWithValue("$plate", Limit(plate, 20));
                    cmd.Parameters.AddWithValue("$dir", dir);
                    cmd.Parameters.AddWithValue("$type", type);
                    cmd.Parameters.AddWithValue("$time", Limit(time, 30));
                    cmd.Parameters.AddWithValue("$device", Limit(deviceId, 64));
                    cmd.Parameters.AddWithValue("$deviceName", Limit(deviceName, 120));
                    cmd.Parameters.AddWithValue("$channel", Limit(channelId, 64));
                    cmd.Parameters.AddWithValue("$channelName", Limit(channelName, 120));
                    cmd.Parameters.AddWithValue("$fee", fee);
                    cmd.Parameters.AddWithValue("$remark", Limit(remark, 500));
                    cmd.Parameters.AddWithValue("$now", now);
                    object value = cmd.ExecuteScalar();
                    result.Id = value == null || value == DBNull.Value ? 0 : Convert.ToInt64(value);
                }
                return 0;
            });
            return result;
        }

        internal static bool DeleteAccess(long id)
        {
            int affected = 0;
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM gb_parking_access WHERE id = $id;";
                    cmd.Parameters.AddWithValue("$id", id);
                    affected = cmd.ExecuteNonQuery();
                }
                return 0;
            });
            return affected > 0;
        }

        /// <summary>由识别记录登记进出：带上识别时的车牌、设备/通道与截图信息</summary>
        internal static AccessCreateResult CreateAccessFromPlate(long plateRecordId, string direction, double fee)
        {
            PlateRecord record = null;
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT id, plate_no, COALESCE(device_id, ''), COALESCE(device_name, ''),
COALESCE(channel_id, ''), COALESCE(channel_name, '') FROM gb_plate_record WHERE id = $id;";
                cmd.Parameters.AddWithValue("$id", plateRecordId);
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        record = new PlateRecord
                        {
                            Id = reader.GetInt64(0),
                            PlateNo = reader.GetString(1),
                            DeviceId = reader.GetString(2),
                            DeviceName = reader.GetString(3),
                            ChannelId = reader.GetString(4),
                            ChannelName = reader.GetString(5)
                        };
                    }
                }
            }
            if (record == null)
            {
                return new AccessCreateResult { Message = "识别记录不存在" };
            }
            return CreateAccess(record.PlateNo, direction, DateTime.Now.ToString(TimeFmt), "", fee,
                record.DeviceId, record.DeviceName, record.ChannelId, record.ChannelName,
                "识别记录 #" + record.Id + " 登记");
        }

        private static long FindOpenTempId(string plate)
        {
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT id FROM gb_parking_temp
WHERE plate_no = $plate AND status = 'in' ORDER BY id DESC LIMIT 1;";
                cmd.Parameters.AddWithValue("$plate", plate);
                object value = cmd.ExecuteScalar();
                return value == null || value == DBNull.Value ? 0 : Convert.ToInt64(value);
            }
        }

        /// <summary>出场结算：只更新出场时间 / 费用 / 状态，保留原入场时间与车主信息</summary>
        private static void CloseTemp(long id, string exitTime, double fee, string remark)
        {
            string now = DateTime.Now.ToString(TimeFmt);
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"UPDATE gb_parking_temp
SET exit_time = $exit, fee = $fee, status = 'out', remark = $remark, updated_at = $now
WHERE id = $id;";
                    cmd.Parameters.AddWithValue("$exit", Limit(exitTime, 20));
                    cmd.Parameters.AddWithValue("$fee", fee);
                    cmd.Parameters.AddWithValue("$remark", Limit(remark, 500));
                    cmd.Parameters.AddWithValue("$now", now);
                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.ExecuteNonQuery();
                }
                return 0;
            });
        }

        private static TempVehicle ReadTemp(SqliteDataReader reader)
        {
            return new TempVehicle
            {
                Id = reader.GetInt64(0),
                PlateNo = reader.GetString(1),
                Owner = reader.GetString(2),
                Phone = reader.GetString(3),
                EntryTime = reader.GetString(4),
                ExitTime = reader.GetString(5),
                Fee = reader.IsDBNull(6) ? 0 : reader.GetDouble(6),
                Status = reader.IsDBNull(7) ? "in" : reader.GetString(7),
                Remark = reader.GetString(8),
                CreatedAt = reader.GetString(9),
                UpdatedAt = reader.GetString(10)
            };
        }

        /* ============================ 工具 ============================ */

        /// <summary>把场景识别的 deviceId 解析为设备/通道编码与可读名称</summary>
        internal static void ResolveNames(string gbid, out string deviceId, out string deviceName,
            out string channelId, out string channelName)
        {
            deviceId = gbid ?? "";
            deviceName = "";
            channelId = "";
            channelName = "";
            if (string.IsNullOrWhiteSpace(gbid)) { return; }
            try
            {
                string parent = DeviceRepository.GetChannelDeviceId(gbid);
                if (!string.IsNullOrWhiteSpace(parent))
                {
                    channelId = gbid;
                    deviceId = parent;
                    foreach (PersistedChannel channel in DeviceRepository.LoadChannels(parent))
                    {
                        if (!string.Equals(channel.ChannelId, gbid, StringComparison.OrdinalIgnoreCase)) { continue; }
                        channelName = string.IsNullOrWhiteSpace(channel.Alias) ? channel.Name : channel.Alias;
                        break;
                    }
                }
                var profiles = DeviceProfileRepository.LoadProfiles();
                DeviceProfile profile;
                if (profiles.TryGetValue(deviceId, out profile) && !string.IsNullOrWhiteSpace(profile.Alias))
                {
                    deviceName = profile.Alias;
                }
            }
            catch (Exception ex)
            {
                logger.Warn("解析识别记录设备名称失败: " + ex.Message);
            }
        }

        /// <summary>车牌归一化：去空格/分隔符，字母转大写</summary>
        internal static string NormalizePlate(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) { return ""; }
            var sb = new System.Text.StringBuilder();
            foreach (char c in raw.Trim())
            {
                if (char.IsWhiteSpace(c) || c == '·' || c == '・' || c == '-' || c == '_' || c == '.') { continue; }
                sb.Append(c);
            }
            return sb.ToString().ToUpperInvariant();
        }

        private static string Text(JsonObject obj, string key)
        {
            JsonNode node = obj[key];
            if (node == null) { return null; }
            try { return node.GetValue<string>(); }
            catch { return node.ToString(); }
        }

        private static double Number(JsonObject obj, string key)
        {
            JsonNode node = obj[key];
            if (node == null) { return 0; }
            double value;
            return double.TryParse(node.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out value) ? value : 0;
        }

        private static string ToDay(string time)
        {
            DateTime parsed;
            if (DateTime.TryParse(time, out parsed)) { return parsed.ToString(DateFmt); }
            return DateTime.Now.ToString(DateFmt);
        }

        private static string NormalizeDate(string raw, bool endOfDay)
        {
            DateTime parsed;
            if (!DateTime.TryParse((raw ?? "").Trim(), out parsed)) { return ""; }
            return parsed.ToString(DateFmt) + (endOfDay ? " 23:59:59" : " 00:00:00");
        }

        private static void BindPlateFilters(SqliteCommand cmd, string plate, string device,
            string start, string end)
        {
            cmd.Parameters.AddWithValue("$plate", plate);
            cmd.Parameters.AddWithValue("$device", device);
            cmd.Parameters.AddWithValue("$start", start);
            cmd.Parameters.AddWithValue("$end", end);
        }

        private static void BindAccessFilters(SqliteCommand cmd, string plate, string direction,
            string start, string end)
        {
            cmd.Parameters.AddWithValue("$plate", plate);
            cmd.Parameters.AddWithValue("$direction", direction);
            cmd.Parameters.AddWithValue("$start", start);
            cmd.Parameters.AddWithValue("$end", end);
        }

        private static string Limit(string value, int max)
        {
            if (string.IsNullOrEmpty(value)) { return ""; }
            return value.Length > max ? value.Substring(0, max) : value;
        }
    }
}
