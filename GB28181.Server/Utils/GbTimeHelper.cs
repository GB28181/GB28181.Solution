using System;

namespace GB28181.Server.Utils
{
    /// <summary>
    /// gRPC-HTTP 接口的时间参数解析。
    ///
    /// 接口契约中时间字段声明为 string，实际调用方可能传两种格式：
    ///   1) Unix 秒字符串，如 "1760544000"        —— 国标设备侧使用的时间基准
    ///   2) 日期时间字符串，如 "2026-10-16T00:00:00" —— 便于人工/前端直接填写
    ///
    /// 之前 StartPlayback 只接受格式 1、RecordFileQuery 只接受格式 2，
    /// 同一个接口面里两种时间语义不一致，调用方必然踩坑。这里统一兼容两种。
    /// </summary>
    public static class GbTimeHelper
    {
        private static readonly DateTime UnixEpochUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>解析为 Unix 秒；无法解析时抛 FormatException</summary>
        public static ulong ToUnixSeconds(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new FormatException("时间参数为空");
            }

            string text = value.Trim();

            // 纯数字：按 Unix 秒处理
            ulong seconds;
            if (ulong.TryParse(text, out seconds))
            {
                return seconds;
            }

            // 否则按日期时间处理，未指定时区时视为本地时间（东八区场景即北京时间）
            DateTime parsed;
            if (!DateTime.TryParse(text, out parsed))
            {
                throw new FormatException("无法解析的时间参数：" + value);
            }
            if (parsed.Kind == DateTimeKind.Unspecified)
            {
                parsed = DateTime.SpecifyKind(parsed, DateTimeKind.Local);
            }
            return (ulong)(parsed.ToUniversalTime() - UnixEpochUtc).TotalSeconds;
        }

        /// <summary>解析为本地 DateTime；无法解析时抛 FormatException</summary>
        public static DateTime ToLocalDateTime(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new FormatException("时间参数为空");
            }

            string text = value.Trim();

            ulong seconds;
            if (ulong.TryParse(text, out seconds))
            {
                return UnixEpochUtc.AddSeconds(seconds).ToLocalTime();
            }

            DateTime parsed;
            if (!DateTime.TryParse(text, out parsed))
            {
                throw new FormatException("无法解析的时间参数：" + value);
            }
            return parsed;
        }
    }
}
