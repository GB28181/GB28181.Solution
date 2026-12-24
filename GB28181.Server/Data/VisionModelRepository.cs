using System;
using System.Collections.Generic;
using System.Threading;
using GB28181.Logger4Net;
using GB28181.Server.OpenApi.Core;
using Microsoft.Data.Sqlite;
using VideoVision.Models;

namespace GB28181.Server.Data
{
    /// <summary>
    /// 视觉大模型配置读写（gb_vision_model）。
    /// 控制台「系统管理 → 模型管理」维护，场景识别 / AI 大模型识别按 id 选用。
    /// 早期版本配置存在 gb_system_config.vision_config 的 JSON 里，
    /// 首次读取时若表为空会把旧配置导入本表（见 ImportLegacy）。
    /// </summary>
    internal static class VisionModelRepository
    {
        private static readonly ILog logger = LogManager.GetLogger("Persistence");
        private const string TimeFmt = "yyyy-MM-dd HH:mm:ss";

        /// <summary>旧配置导入只尝试一次（0=未尝试，1=已尝试）</summary>
        private static int _legacyChecked;

        internal static List<VisionLlmConfig> LoadAll()
        {
            List<VisionLlmConfig> list = QueryAll();

            // 表为空且旧版 vision_config 里还有模型配置时，导入一次（升级兼容）
            if (list.Count == 0 && Interlocked.CompareExchange(ref _legacyChecked, 1, 0) == 0)
            {
                ImportLegacy(VisionConfigStore.ReadLegacyModels());
                list = QueryAll();
            }
            return list;
        }

        private static List<VisionLlmConfig> QueryAll()
        {
            var list = new List<VisionLlmConfig>();
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT id, name, base_url, api_key, model, system_prompt, timeout_sec, enabled
FROM gb_vision_model ORDER BY created_at, id;";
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

        internal static VisionLlmConfig Get(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) { return null; }
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT id, name, base_url, api_key, model, system_prompt, timeout_sec, enabled
FROM gb_vision_model WHERE id=$id;";
                cmd.Parameters.AddWithValue("$id", id.Trim());
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    return reader.Read() ? ReadRow(reader) : null;
                }
            }
        }

        /// <summary>新增或覆盖一条配置（Id 为空时生成），返回最终 Id。</summary>
        internal static string Save(VisionLlmConfig cfg)
        {
            if (cfg == null)
            {
                throw new ArgumentException("配置为空");
            }
            if (string.IsNullOrWhiteSpace(cfg.Name) || string.IsNullOrWhiteSpace(cfg.BaseUrl)
                || string.IsNullOrWhiteSpace(cfg.Model))
            {
                throw new ArgumentException("名称、API 地址、模型名必填");
            }

            string id = string.IsNullOrWhiteSpace(cfg.Id)
                ? "llm-" + Guid.NewGuid().ToString("N").Substring(0, 8)
                : cfg.Id.Trim();
            if (string.IsNullOrWhiteSpace(cfg.ApiKey) && !string.IsNullOrWhiteSpace(cfg.Id))
            {
                VisionLlmConfig existing = Get(id);
                if (existing != null)
                {
                    cfg.ApiKey = existing.ApiKey;
                }
            }
            string now = DateTime.Now.ToString(TimeFmt);
            int timeout = cfg.TimeoutSec > 0 ? cfg.TimeoutSec : 60;

            GbDatabase.Ensure();
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"INSERT INTO gb_vision_model(id, name, base_url, api_key, model, system_prompt, timeout_sec, enabled, created_at, updated_at)
VALUES($id, $name, $url, $key, $model, $prompt, $timeout, $enabled, $now, $now)
ON CONFLICT(id) DO UPDATE SET
  name=excluded.name,
  base_url=excluded.base_url,
  api_key=excluded.api_key,
  model=excluded.model,
  system_prompt=excluded.system_prompt,
  timeout_sec=excluded.timeout_sec,
  enabled=excluded.enabled,
  updated_at=excluded.updated_at;";
                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.Parameters.AddWithValue("$name", cfg.Name.Trim());
                    cmd.Parameters.AddWithValue("$url", cfg.BaseUrl.Trim());
                    cmd.Parameters.AddWithValue("$key", Text(cfg.ApiKey));
                    cmd.Parameters.AddWithValue("$model", cfg.Model.Trim());
                    cmd.Parameters.AddWithValue("$prompt", Text(cfg.SystemPrompt));
                    cmd.Parameters.AddWithValue("$timeout", timeout);
                    cmd.Parameters.AddWithValue("$enabled", cfg.Enabled ? 1 : 0);
                    cmd.Parameters.AddWithValue("$now", now);
                    cmd.ExecuteNonQuery();
                }
            });
            cfg.Id = id;
            return id;
        }

        internal static int Delete(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) { return 0; }
            GbDatabase.Ensure();
            return SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM gb_vision_model WHERE id=$id;";
                    cmd.Parameters.AddWithValue("$id", id.Trim());
                    return cmd.ExecuteNonQuery();
                }
            });
        }

        /// <summary>
        /// 旧版 vision_config JSON 里的模型列表导入本表（仅当表为空时执行一次）。
        /// 导入失败只记日志，不影响识别功能使用新表。
        /// </summary>
        internal static void ImportLegacy(List<VisionLlmConfig> legacy)
        {
            if (legacy == null || legacy.Count == 0) { return; }
            try
            {
                using (SqliteConnection conn = GbDatabase.Open())
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT COUNT(1) FROM gb_vision_model;";
                    if (Convert.ToInt32(cmd.ExecuteScalar()) > 0) { return; }
                }

                int count = 0;
                foreach (VisionLlmConfig cfg in legacy)
                {
                    if (cfg == null || string.IsNullOrWhiteSpace(cfg.BaseUrl) || string.IsNullOrWhiteSpace(cfg.Model))
                    {
                        continue;
                    }
                    if (string.IsNullOrWhiteSpace(cfg.Name))
                    {
                        cfg.Name = cfg.Model;
                    }
                    if (string.IsNullOrWhiteSpace(cfg.Id))
                    {
                        cfg.Id = "llm-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                    }
                    Save(cfg);
                    count++;
                }
                if (count > 0)
                {
                    logger.Info("已将 " + count + " 条旧版大模型配置从 vision_config 导入 gb_vision_model");
                }
            }
            catch (Exception ex)
            {
                logger.Warn("导入旧版大模型配置失败: " + ex.Message);
            }
        }

        private static object Text(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? (object)DBNull.Value : value.Trim();
        }

        private static VisionLlmConfig ReadRow(SqliteDataReader reader)
        {
            return new VisionLlmConfig
            {
                Id = reader.IsDBNull(0) ? "" : reader.GetString(0),
                Name = reader.IsDBNull(1) ? "" : reader.GetString(1),
                BaseUrl = reader.IsDBNull(2) ? "" : reader.GetString(2),
                ApiKey = reader.IsDBNull(3) ? "" : reader.GetString(3),
                Model = reader.IsDBNull(4) ? "" : reader.GetString(4),
                SystemPrompt = reader.IsDBNull(5) ? "" : reader.GetString(5),
                TimeoutSec = reader.IsDBNull(6) ? 60 : reader.GetInt32(6),
                Enabled = reader.IsDBNull(7) || reader.GetInt32(7) != 0
            };
        }
    }
}
