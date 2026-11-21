using System;
using System.Collections.Generic;
using System.Globalization;
using GB28181.Logger4Net;
using Microsoft.Data.Sqlite;

namespace GB28181.Server.Data
{
    /// <summary>人脸库人员（gb_face_person 一行，照片/特征片单独读取）。</summary>
    internal sealed class FacePersonRecord
    {
        public long Id { get; set; }
        public string Name { get; set; } = "";
        public string Code { get; set; } = "";
        public string Department { get; set; } = "";
        public string Remark { get; set; } = "";
        public bool HasPhoto { get; set; }
        public bool HasChip { get; set; }
        public string CreatedAt { get; set; } = "";
        public string UpdatedAt { get; set; } = "";
    }

    /// <summary>人脸比对样本：人员信息 + 归一化特征片（JPEG）。</summary>
    internal sealed class FaceChipSample
    {
        public long PersonId { get; set; }
        public string Name { get; set; } = "";
        public string Code { get; set; } = "";
        public string Department { get; set; } = "";
        public byte[] Chip { get; set; }
    }

    /// <summary>一条人脸识别记录（gb_face_record 一行，截图单独读取）。</summary>
    internal sealed class FaceRecordRow
    {
        public long Id { get; set; }
        public string DeviceId { get; set; } = "";
        public string DeviceName { get; set; } = "";
        public string ChannelId { get; set; } = "";
        public string ChannelName { get; set; } = "";
        public int FaceCount { get; set; }
        public int MatchedCount { get; set; }
        /// <summary>匹配明细 JSON 数组：[{name,code,department,score,matched}]</summary>
        public string Matches { get; set; } = "";
        public string Engine { get; set; } = "";
        public bool HasSnapshot { get; set; }
        public string RecognizedAt { get; set; } = "";
    }

    /// <summary>
    /// 人脸库 + 人脸识别记录。人脸库保存人员信息、登记照片与归一化人脸特征片，
    /// 识别时由 FaceLibraryMatcher 用 LBPH 做 1:N 比对；识别记录供控制台查询。
    /// </summary>
    internal static class FaceRepository
    {
        private const string TimeFmt = "yyyy-MM-dd HH:mm:ss";
        private const int MaxPhotoBytes = 8 * 1024 * 1024;
        private const int MaxSnapshotBytes = 2 * 1024 * 1024;
        private static readonly ILog logger = LogManager.GetLogger("RpcServer");

        /* ============================ 人脸库 ============================ */

        internal static List<FacePersonRecord> LoadPersons(string keyword = "")
        {
            var list = new List<FacePersonRecord>();
            string kw = (keyword ?? "").Trim();
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT id, name, code, department, remark,
CASE WHEN photo_data IS NULL THEN 0 ELSE 1 END,
CASE WHEN chip_data IS NULL THEN 0 ELSE 1 END, created_at, updated_at
FROM gb_face_person
WHERE ($kw = '' OR name LIKE $kw OR code LIKE $kw OR department LIKE $kw)
ORDER BY id DESC;";
                cmd.Parameters.AddWithValue("$kw", kw.Length == 0 ? "" : "%" + kw + "%");
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        list.Add(new FacePersonRecord
                        {
                            Id = reader.GetInt64(0),
                            Name = reader.IsDBNull(1) ? "" : reader.GetString(1),
                            Code = reader.IsDBNull(2) ? "" : reader.GetString(2),
                            Department = reader.IsDBNull(3) ? "" : reader.GetString(3),
                            Remark = reader.IsDBNull(4) ? "" : reader.GetString(4),
                            HasPhoto = !reader.IsDBNull(5) && reader.GetInt64(5) != 0,
                            HasChip = !reader.IsDBNull(6) && reader.GetInt64(6) != 0,
                            CreatedAt = reader.IsDBNull(7) ? "" : reader.GetString(7),
                            UpdatedAt = reader.IsDBNull(8) ? "" : reader.GetString(8)
                        });
                    }
                }
            }
            return list;
        }

        internal static FacePersonRecord GetPerson(long id)
        {
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT id, name, code, department, remark,
CASE WHEN photo_data IS NULL THEN 0 ELSE 1 END,
CASE WHEN chip_data IS NULL THEN 0 ELSE 1 END, created_at, updated_at
FROM gb_face_person WHERE id = $id;";
                cmd.Parameters.AddWithValue("$id", id);
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    if (!reader.Read()) { return null; }
                    return new FacePersonRecord
                    {
                        Id = reader.GetInt64(0),
                        Name = reader.IsDBNull(1) ? "" : reader.GetString(1),
                        Code = reader.IsDBNull(2) ? "" : reader.GetString(2),
                        Department = reader.IsDBNull(3) ? "" : reader.GetString(3),
                        Remark = reader.IsDBNull(4) ? "" : reader.GetString(4),
                        HasPhoto = !reader.IsDBNull(5) && reader.GetInt64(5) != 0,
                        HasChip = !reader.IsDBNull(6) && reader.GetInt64(6) != 0,
                        CreatedAt = reader.IsDBNull(7) ? "" : reader.GetString(7),
                        UpdatedAt = reader.IsDBNull(8) ? "" : reader.GetString(8)
                    };
                }
            }
        }

        /// <summary>读取登记照片；返回 null 表示无照片。</summary>
        internal static byte[] GetPhoto(long id, out string contentType)
        {
            contentType = "image/jpeg";
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT photo_type, photo_data FROM gb_face_person WHERE id = $id;";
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

        /// <summary>全部已登记特征片（比对用）。</summary>
        internal static List<FaceChipSample> LoadChips()
        {
            var list = new List<FaceChipSample>();
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT id, name, COALESCE(code, ''), COALESCE(department, ''), chip_data
FROM gb_face_person WHERE chip_data IS NOT NULL;";
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        if (reader.IsDBNull(4)) { continue; }
                        list.Add(new FaceChipSample
                        {
                            PersonId = reader.GetInt64(0),
                            Name = reader.IsDBNull(1) ? "" : reader.GetString(1),
                            Code = reader.IsDBNull(2) ? "" : reader.GetString(2),
                            Department = reader.IsDBNull(3) ? "" : reader.GetString(3),
                            Chip = (byte[])reader.GetValue(4)
                        });
                    }
                }
            }
            return list;
        }

        /// <summary>人脸库版本标识：人员数量 + 最近更新时间，用于缓存 LBPH 模型。</summary>
        internal static string LibrarySignature()
        {
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT COUNT(*), COALESCE(MAX(updated_at), '')
FROM gb_face_person WHERE chip_data IS NOT NULL;";
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    if (!reader.Read()) { return "0|"; }
                    return reader.GetInt64(0).ToString(CultureInfo.InvariantCulture) + "|" +
                        (reader.IsDBNull(1) ? "" : reader.GetString(1));
                }
            }
        }

        /// <summary>新增 / 更新人员；photo/chip 传 null 表示保留原图片，只改人员信息。</summary>
        internal static long SavePerson(long id, string name, string code, string department, string remark,
            byte[] photo, byte[] chip, out string error)
        {
            error = null;
            name = (name ?? "").Trim();
            if (name.Length == 0)
            {
                error = "姓名不能为空";
                return 0;
            }
            if (photo != null && photo.Length > MaxPhotoBytes)
            {
                error = "照片过大（超过 8MB）";
                return 0;
            }

            string now = DateTime.Now.ToString(TimeFmt);
            long savedId = id;
            string localError = null;
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    if (id > 0)
                    {
                        cmd.CommandText = @"UPDATE gb_face_person SET name=$name, code=$code, department=$dept,
 remark=$remark, updated_at=$now
WHERE id=$id;";
                        cmd.Parameters.AddWithValue("$id", id);
                        cmd.Parameters.AddWithValue("$name", Limit(name, 60));
                        cmd.Parameters.AddWithValue("$code", Limit(code, 40));
                        cmd.Parameters.AddWithValue("$dept", Limit(department, 80));
                        cmd.Parameters.AddWithValue("$remark", Limit(remark, 300));
                        cmd.Parameters.AddWithValue("$now", now);
                        int rows = cmd.ExecuteNonQuery();
                        if (rows <= 0)
                        {
                            savedId = 0;
                            localError = "人员不存在";
                            return 0;
                        }
                        if (photo != null)
                        {
                            using (SqliteCommand img = conn.CreateCommand())
                            {
                                img.CommandText = "UPDATE gb_face_person SET photo_type='image/jpeg', photo_data=$p, chip_data=$c WHERE id=$id;";
                                img.Parameters.AddWithValue("$p", photo);
                                img.Parameters.AddWithValue("$c", (object)chip ?? DBNull.Value);
                                img.Parameters.AddWithValue("$id", id);
                                img.ExecuteNonQuery();
                            }
                        }
                        else if (chip != null)
                        {
                            using (SqliteCommand chipCmd = conn.CreateCommand())
                            {
                                chipCmd.CommandText = "UPDATE gb_face_person SET chip_data=$c WHERE id=$id;";
                                chipCmd.Parameters.AddWithValue("$c", chip);
                                chipCmd.Parameters.AddWithValue("$id", id);
                                chipCmd.ExecuteNonQuery();
                            }
                        }
                    }
                    else
                    {
                        cmd.CommandText = @"INSERT INTO gb_face_person
(name, code, department, remark, photo_type, photo_data, chip_data, created_at, updated_at)
VALUES ($name, $code, $dept, $remark, $photoType, $photo, $chip, $now, $now);
SELECT last_insert_rowid();";
                        cmd.Parameters.AddWithValue("$name", Limit(name, 60));
                        cmd.Parameters.AddWithValue("$code", Limit(code, 40));
                        cmd.Parameters.AddWithValue("$dept", Limit(department, 80));
                        cmd.Parameters.AddWithValue("$remark", Limit(remark, 300));
                        cmd.Parameters.AddWithValue("$photoType", photo == null ? "" : "image/jpeg");
                        cmd.Parameters.AddWithValue("$photo", (object)photo ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("$chip", (object)chip ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("$now", now);
                        savedId = Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
                    }
                }
                return 0;
            });
            error = localError;
            return savedId;
        }

        internal static bool DeletePerson(long id)
        {
            if (id <= 0) { return false; }
            int rows = 0;
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM gb_face_person WHERE id = $id;";
                    cmd.Parameters.AddWithValue("$id", id);
                    rows = cmd.ExecuteNonQuery();
                }
                return 0;
            });
            return rows > 0;
        }

        /* ============================ 识别记录 ============================ */

        /// <summary>人脸场景识别后写入记录；snapshot 超过 2MB 时只留文字信息。</summary>
        internal static long SaveFaceRecord(string gbid, int faceCount, int matchedCount,
            string matchesJson, byte[] snapshotJpeg, string engine)
        {
            try
            {
                string deviceId, deviceName, channelId, channelName;
                ParkingRepository.ResolveNames(gbid, out deviceId, out deviceName, out channelId, out channelName);
                byte[] image = snapshotJpeg != null && snapshotJpeg.Length <= MaxSnapshotBytes ? snapshotJpeg : null;
                string now = DateTime.Now.ToString(TimeFmt);
                long id = 0;
                SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
                {
                    using (SqliteCommand cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = @"INSERT INTO gb_face_record
(device_id, device_name, channel_id, channel_name, face_count, matched_count, matches,
 engine, snapshot_type, snapshot_data, recognized_at)
VALUES ($device, $deviceName, $channel, $channelName, $faces, $matched, $matches,
 $engine, $snapType, $snap, $now);
SELECT last_insert_rowid();";
                        cmd.Parameters.AddWithValue("$device", Limit(deviceId, 64));
                        cmd.Parameters.AddWithValue("$deviceName", Limit(deviceName, 120));
                        cmd.Parameters.AddWithValue("$channel", Limit(channelId, 64));
                        cmd.Parameters.AddWithValue("$channelName", Limit(channelName, 120));
                        cmd.Parameters.AddWithValue("$faces", Math.Max(0, faceCount));
                        cmd.Parameters.AddWithValue("$matched", Math.Max(0, matchedCount));
                        cmd.Parameters.AddWithValue("$matches", Limit(matchesJson, 4000));
                        cmd.Parameters.AddWithValue("$engine", Limit(engine, 40));
                        cmd.Parameters.AddWithValue("$snapType", image == null ? "" : "image/jpeg");
                        cmd.Parameters.AddWithValue("$snap", (object)image ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("$now", now);
                        id = Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
                    }
                    return 0;
                });
                return id;
            }
            catch (Exception ex)
            {
                logger.Warn("人脸识别记录入库失败: " + ex.Message);
                return 0;
            }
        }

        internal static List<FaceRecordRow> QueryRecords(string keyword, int limit, int offset, out long total)
        {
            string kw = (keyword ?? "").Trim();
            string filter = @"WHERE ($kw = '' OR matches LIKE $kw OR device_id LIKE $kw OR channel_id LIKE $kw
  OR device_name LIKE $kw OR channel_name LIKE $kw)";
            var list = new List<FaceRecordRow>();
            total = 0;
            using (SqliteConnection conn = GbDatabase.Open())
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT COUNT(*) FROM gb_face_record " + filter + ";";
                    cmd.Parameters.AddWithValue("$kw", kw.Length == 0 ? "" : "%" + kw + "%");
                    total = Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
                }
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"SELECT id, device_id, device_name, channel_id, channel_name,
face_count, matched_count, matches, engine,
CASE WHEN snapshot_data IS NULL THEN 0 ELSE 1 END, recognized_at
FROM gb_face_record " + filter + " ORDER BY id DESC LIMIT $limit OFFSET $offset;";
                    cmd.Parameters.AddWithValue("$kw", kw.Length == 0 ? "" : "%" + kw + "%");
                    cmd.Parameters.AddWithValue("$limit", Math.Max(1, limit));
                    cmd.Parameters.AddWithValue("$offset", Math.Max(0, offset));
                    using (SqliteDataReader reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            list.Add(new FaceRecordRow
                            {
                                Id = reader.GetInt64(0),
                                DeviceId = reader.IsDBNull(1) ? "" : reader.GetString(1),
                                DeviceName = reader.IsDBNull(2) ? "" : reader.GetString(2),
                                ChannelId = reader.IsDBNull(3) ? "" : reader.GetString(3),
                                ChannelName = reader.IsDBNull(4) ? "" : reader.GetString(4),
                                FaceCount = reader.IsDBNull(5) ? 0 : reader.GetInt32(5),
                                MatchedCount = reader.IsDBNull(6) ? 0 : reader.GetInt32(6),
                                Matches = reader.IsDBNull(7) ? "" : reader.GetString(7),
                                Engine = reader.IsDBNull(8) ? "" : reader.GetString(8),
                                HasSnapshot = !reader.IsDBNull(9) && reader.GetInt64(9) != 0,
                                RecognizedAt = reader.IsDBNull(10) ? "" : reader.GetString(10)
                            });
                        }
                    }
                }
            }
            return list;
        }

        internal static byte[] GetRecordSnapshot(long id, out string contentType)
        {
            contentType = "image/jpeg";
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT snapshot_type, snapshot_data FROM gb_face_record WHERE id = $id;";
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

        internal static bool DeleteRecord(long id)
        {
            if (id <= 0) { return false; }
            int rows = 0;
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM gb_face_record WHERE id = $id;";
                    cmd.Parameters.AddWithValue("$id", id);
                    rows = cmd.ExecuteNonQuery();
                }
                return 0;
            });
            return rows > 0;
        }

        private static string Limit(string value, int max)
        {
            value = (value ?? "").Trim();
            if (value.Length <= max) { return value; }
            return value.Substring(0, max);
        }
    }
}
