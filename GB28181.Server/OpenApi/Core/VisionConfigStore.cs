using System;
using System.IO;
using GB28181.Logger4Net;
using GB28181.Server.Data;
using VideoVision.Models;
using Newtonsoft.Json;

namespace GB28181.Server.OpenApi.Core
{
    /// <summary>
    /// 图像识别配置存储：OpenCV 检测默认参数 + 第三方大模型配置列表。
    /// 检测参数存在 SQLite（gb_system_config.vision_config，state 挂载卷，重建容器不丢），
    /// Config/vision.json 仅作为镜像文件保存一份便于查看；
    /// 第三方大模型配置以 gb_vision_model 表为准（控制台「系统管理 → 模型管理」维护）。
    /// </summary>
    public static class VisionConfigStore
    {
        private static readonly ILog logger = LogManager.GetLogger("RpcServer");
        private static readonly object _lock = new object();
        private static VisionSettings _cache;
        private static readonly JsonSerializerSettings _jsonSettings = new JsonSerializerSettings
        {
            Formatting = Formatting.Indented,
            NullValueHandling = NullValueHandling.Ignore,
            // 与接口返回（System.Text.Json 默认 camelCase）保持一致，便于人工查看/编辑
            ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver()
        };

        private static string ConfigPath => Path.Combine(AppContext.BaseDirectory, "Config", "vision.json");

        private const string DbConfigKey = "vision_config";

        /// <summary>读取配置（进程内缓存，首次从文件加载）。返回深拷贝，避免调用方在锁外修改缓存对象。</summary>
        public static VisionSettings Load()
        {
            lock (_lock)
            {
                if (_cache != null)
                {
                    return JsonConvert.DeserializeObject<VisionSettings>(
                        JsonConvert.SerializeObject(_cache, _jsonSettings));
                }
                try
                {
                    /* 1) 数据库为准 */
                    string stored = DeviceRepository.GetConfig(DbConfigKey, "");
                    if (!string.IsNullOrWhiteSpace(stored))
                    {
                        _cache = JsonConvert.DeserializeObject<VisionSettings>(stored) ?? new VisionSettings();
                    }
                    /* 2) 升级兼容：库里没有时导入既有 vision.json */
                    else if (File.Exists(ConfigPath))
                    {
                        _cache = JsonConvert.DeserializeObject<VisionSettings>(File.ReadAllText(ConfigPath))
                                 ?? new VisionSettings();
                        try
                        {
                            DeviceRepository.SetConfig(DbConfigKey,
                                JsonConvert.SerializeObject(_cache, _jsonSettings));
                            logger.Info("已将 Config/vision.json 导入数据库");
                        }
                        catch (Exception ex)
                        {
                            // 导入失败只影响持久化，不丢已解析的内存配置（否则下次保存会把默认值覆盖原文）
                            logger.Warn("导入 vision.json 到数据库失败（保留内存配置）: " + ex.Message);
                        }
                    }
                    else
                    {
                        _cache = new VisionSettings();
                    }
                }
                catch (Exception ex)
                {
                    logger.Warn("读取图像识别配置失败，使用默认配置: " + ex.Message);
                    _cache = new VisionSettings();
                }

                // 大模型配置以 gb_vision_model 表为准（不再跟随 vision_config JSON）；
                // 表为空且 JSON 里还有旧配置时由 VisionModelRepository 自动导入一次。
                try
                {
                    _cache.LlmConfigs = VisionModelRepository.LoadAll();
                }
                catch (Exception ex)
                {
                    logger.Warn("读取大模型配置表失败（沿用 JSON 中的临时列表）: " + ex.Message);
                }

                return JsonConvert.DeserializeObject<VisionSettings>(
                    JsonConvert.SerializeObject(_cache, _jsonSettings));
            }
        }

        /// <summary>
        /// 读取旧版配置（vision_config JSON / Config/vision.json）里的大模型列表，
        /// 仅供 VisionModelRepository 首次迁移入库使用，不走缓存、不回写。
        /// </summary>
        internal static System.Collections.Generic.List<VisionLlmConfig> ReadLegacyModels()
        {
            try
            {
                string stored = DeviceRepository.GetConfig(DbConfigKey, "");
                VisionSettings settings;
                if (!string.IsNullOrWhiteSpace(stored))
                {
                    settings = JsonConvert.DeserializeObject<VisionSettings>(stored);
                }
                else if (File.Exists(ConfigPath))
                {
                    settings = JsonConvert.DeserializeObject<VisionSettings>(File.ReadAllText(ConfigPath));
                }
                else
                {
                    return new System.Collections.Generic.List<VisionLlmConfig>();
                }
                return settings?.LlmConfigs ?? new System.Collections.Generic.List<VisionLlmConfig>();
            }
            catch (Exception ex)
            {
                logger.Warn("读取旧版大模型配置失败: " + ex.Message);
                return new System.Collections.Generic.List<VisionLlmConfig>();
            }
        }

        /// <summary>保存配置：先落库（权威），再写一份 json 镜像。</summary>
        public static void Save(VisionSettings settings)
        {
            lock (_lock)
            {
                _cache = settings ?? new VisionSettings();
                string json = JsonConvert.SerializeObject(_cache, _jsonSettings);
                try
                {
                    DeviceRepository.SetConfig(DbConfigKey, json);
                }
                catch (Exception ex)
                {
                    logger.Error("写入数据库中的图像识别配置失败: " + ex.Message);
                    throw;
                }

                try
                {
                    string dir = Path.GetDirectoryName(ConfigPath);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }
                    File.WriteAllText(ConfigPath, json);
                }
                catch (Exception ex)
                {
                    logger.Warn("写入 vision.json 失败（数据库已保存）: " + ex.Message);
                }
            }
        }
    }
}
