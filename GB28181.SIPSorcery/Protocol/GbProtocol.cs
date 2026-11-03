using System;

namespace GB28181.Protocol
{
    /// <summary>
    /// GB/T 28181 协议版本的识别与线格式决策（参考 UVP 项目 protocol 包的结构）。
    ///
    /// 只做"交互走哪个版本"这一件事：X-GB-Ver 解析、Profile 生成、版本优先级解析。
    /// 不依赖 SIP 层与数据库，注册、信令、持久化各处复用同一套逻辑。
    ///
    /// 版本口径：
    ///  - X-GB-Ver（设备在 REGISTER 里声明）：1.x=2011、2.0=2016、3.0=2022；
    ///    缺失/非法/无法识别一律回落 2016 兼容 profile，但保留警告码便于留痕。
    ///  - 平台配置 GbVersion：GB-2011 / GB-2016 / GB-2022，容错 GB-2014 / GB-2018 等历史值。
    /// </summary>
    public static class GbProtocol
    {
        // ---- 版本标识 ----
        public const string Version2016 = "2016";
        public const string Version2022 = "2022";

        // ---- 版本来源 ----
        public const string SourceOverride = "override"; // 设备级人工强制覆盖
        public const string SourceRegister = "register"; // 本次 REGISTER 声明（X-GB-Ver）
        public const string SourceHistory = "history";   // 历史有效版本（重启回填）
        public const string SourcePlatform = "platform"; // 平台默认配置（GbVersion）
        public const string SourceDefault = "default";   // 兜底 2016

        // ---- 警告码 ----
        public const string WarningNone = "";
        public const string WarningMissingVersion = "missing_version";
        public const string WarningLegacyVersion = "legacy_version";
        public const string WarningInvalidVersion = "invalid_version";
        public const string WarningUnknownVersion = "unknown_version";

        /// <summary>X-GB-Ver 解析结果</summary>
        public sealed class AdvertisedVersion
        {
            /// <summary>归一化版本：Version2016 / Version2022</summary>
            public string Version;
            /// <summary>原始 X-GB-Ver 值</summary>
            public string Raw;
            /// <summary>警告码（WarningNone 表示正常）</summary>
            public string WarningCode;
            /// <summary>人类可读说明</summary>
            public string Warning;
        }

        /// <summary>
        /// 解析设备在 REGISTER 里声明的 X-GB-Ver（附录 I「协议版本标识」）。
        /// 缺失/格式无效/无法识别都**不阻断注册**，一律回落 2016 兼容 profile，但必须留痕。
        /// </summary>
        public static AdvertisedVersion ResolveAdvertisedVersion(string raw)
        {
            string trimmed = (raw ?? "").Trim();
            if (trimmed.Length == 0)
            {
                return new AdvertisedVersion
                {
                    Version = Version2016,
                    Raw = trimmed,
                    WarningCode = WarningMissingVersion,
                    Warning = "设备未声明 X-GB-Ver，按 2016 兼容 profile 运行"
                };
            }

            int major, minor;
            if (!TrySplitVersion(trimmed, out major, out minor))
            {
                return new AdvertisedVersion
                {
                    Version = Version2016,
                    Raw = trimmed,
                    WarningCode = WarningInvalidVersion,
                    Warning = "设备 X-GB-Ver \"" + trimmed + "\" 格式无效，按 2016 兼容 profile 运行"
                };
            }

            if (major == 1 && (minor == 0 || minor == 1))
            {
                return new AdvertisedVersion
                {
                    Version = Version2016,
                    Raw = trimmed,
                    WarningCode = WarningLegacyVersion,
                    Warning = "设备声明 GB/T 28181-2011 版本 \"" + trimmed + "\"，按 2016 兼容 profile 运行"
                };
            }
            if (major == 2 && minor == 0)
            {
                return new AdvertisedVersion { Version = Version2016, Raw = trimmed };
            }
            if (major == 3 && minor == 0)
            {
                return new AdvertisedVersion { Version = Version2022, Raw = trimmed };
            }

            return new AdvertisedVersion
            {
                Version = Version2016,
                Raw = trimmed,
                WarningCode = WarningUnknownVersion,
                Warning = "设备 X-GB-Ver \"" + trimmed + "\" 无法识别，按 2016 兼容 profile 运行"
            };
        }

        /// <summary>
        /// 解析平台配置里的 GbVersion（GB-2011 / GB-2016 / GB-2022）。
        /// 容错历史值：GB-2014 / GB-2018 等一律按 2016 兼容。返回 Version2016/Version2022/"2011"，无法识别返回空串。
        /// </summary>
        public static string ParsePlatformConfig(string configValue)
        {
            string v = (configValue ?? "").Trim().ToUpperInvariant();
            if (v.StartsWith("GB-2022", StringComparison.Ordinal)) { return Version2022; }
            if (v.StartsWith("GB-2011", StringComparison.Ordinal)) { return "2011"; }
            if (v.StartsWith("GB-2016", StringComparison.Ordinal)) { return Version2016; }
            if (v.StartsWith("GB-201", StringComparison.Ordinal)) { return Version2016; } // GB-2014/GB-2018 等历史值
            return "";
        }

        /// <summary>版本相关的能力位（由协议版本推导，不是设备上报能力）</summary>
        public sealed class Capabilities
        {
            /// <summary>2022 精准云台（PTZ 精准控制，2016 只有 8 字节指令）</summary>
            public bool PrecisePTZ;
            /// <summary>2022 看守位信息查询（控制层 2016 就有，回读查询是 2022 新增）</summary>
            public bool HomePositionQuery;
            /// <summary>2022 巡航轨迹查询（控制层 2016 就有，回读查询是 2022 新增）</summary>
            public bool CruiseTrackQuery;
            /// <summary>2022 视频参数属性配置类型（DeviceConfig/ConfigDownload 命令 2016 就有，新配置类型是 2022 新增）</summary>
            public bool VideoParamAttribute;
        }

        /// <summary>一个协议版本的线格式决策集合（不可变语义，可在一次操作上快照复用）</summary>
        public sealed class GbProfile
        {
            public string Version;
            /// <summary>XML 报文编码：2016=GB2312、2022=GB18030</summary>
            public string Charset;
            /// <summary>关键帧命令元素名：2016=IFameCmd（标准原文拼写）、2022=IFrameCmd</summary>
            public string IFrameElement;
            public Capabilities Caps = new Capabilities();
        }

        /// <summary>按版本生成 profile；未知版本统一走 2016 兼容 profile</summary>
        public static GbProfile ProfileFor(string version)
        {
            if (version == Version2022)
            {
                return new GbProfile
                {
                    Version = Version2022,
                    Charset = "GB18030",
                    IFrameElement = "IFrameCmd",
                    Caps = new Capabilities { PrecisePTZ = true, HomePositionQuery = true, CruiseTrackQuery = true, VideoParamAttribute = true }
                };
            }
            return new GbProfile
            {
                Version = Version2016,
                Charset = "GB2312",
                IFrameElement = "IFameCmd",
                Caps = new Capabilities { PrecisePTZ = false, HomePositionQuery = false, CruiseTrackQuery = false, VideoParamAttribute = false }
            };
        }

        /// <summary>版本解析的最终结果</summary>
        public sealed class Resolution
        {
            public GbProfile Profile;
            /// <summary>来源：override / register / history / platform / default</summary>
            public string Source;
            /// <summary>生效版本的原始表示（GB-2022 / 3.0 / 2.0 / 空）</summary>
            public string RawVersion;
            /// <summary>设备本次上报的原始 X-GB-Ver 值</summary>
            public string RawRegisterVersion;
            /// <summary>警告码（仅设备上报缺失/非法时非空）</summary>
            public string WarningCode;
            public string Warning;
        }

        /// <summary>
        /// 按优先级决定一台设备的有效协议版本：
        /// 设备级强制覆盖 &gt; 本次 REGISTER 声明（X-GB-Ver）&gt; 历史有效版本 &gt; 平台默认配置 &gt; 2016 兜底。
        ///
        /// 兼容策略：平台配置 GB-2016（默认）时行为与改造前完全一致；
        /// 配置 GB-2022 时，对未上报版本的设备按 2022 profile 交互。
        /// </summary>
        public static Resolution Resolve(string overrideVersion, string registerVersion, string historyVersion, string platformDefault)
        {
            string ov = (overrideVersion ?? "").Trim();
            if (ov.Length > 0)
            {
                string v = ParsePlatformConfig(ov);
                if (v == Version2016 || v == Version2022)
                {
                    return Make(v, SourceOverride, ov, registerVersion ?? "", WarningNone, "");
                }
            }

            AdvertisedVersion advertised = ResolveAdvertisedVersion(registerVersion);
            if (advertised.Raw.Length > 0)
            {
                string v = advertised.Version == Version2022 ? Version2022 : Version2016;
                return Make(v, SourceRegister, advertised.Raw, advertised.Raw, advertised.WarningCode, advertised.Warning);
            }

            string history = ParsePlatformConfig(historyVersion);
            if (history == Version2016 || history == Version2022)
            {
                return Make(history, SourceHistory, historyVersion ?? "", registerVersion ?? "", WarningNone, "");
            }

            string platform = ParsePlatformConfig(platformDefault);
            if (platform == Version2016 || platform == Version2022)
            {
                return Make(platform, SourcePlatform, platformDefault ?? "", registerVersion ?? "", WarningNone, "");
            }
            if (platform == "2011")
            {
                return Make(Version2016, SourcePlatform, platformDefault ?? "", registerVersion ?? "", WarningLegacyVersion,
                    "平台配置声明 GB/T 28181-2011，按 2016 兼容 profile 运行");
            }

            return Make(Version2016, SourceDefault, "", registerVersion ?? "", WarningNone, "");
        }

        private static Resolution Make(string version, string source, string rawVersion, string rawRegister, string warningCode, string warning)
        {
            return new Resolution
            {
                Profile = ProfileFor(version),
                Source = source,
                RawVersion = rawVersion,
                RawRegisterVersion = rawRegister,
                WarningCode = warningCode,
                Warning = warning
            };
        }

        private static bool TrySplitVersion(string raw, out int major, out int minor)
        {
            major = -1;
            minor = -1;
            string[] parts = raw.Split('.');
            if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
            {
                return false;
            }
            return int.TryParse(parts[0], out major) && int.TryParse(parts[1], out minor) && major >= 0 && minor >= 0;
        }
    }
}
