using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GB28181.Server.Data;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;

namespace GB28181.Server.Services
{
    /// <summary>一条云录像文件（内置流媒体落盘的 MPEG-TS）</summary>
    internal sealed class CloudRecordItem
    {
        public string FileName { get; set; }
        /// <summary>通道编码（GB28181 通道 ID，也是点播时的 gbid）</summary>
        public string ChannelId { get; set; }
        public string ChannelName { get; set; }
        public string DeviceId { get; set; }
        public string DeviceName { get; set; }
        /// <summary>录像所属节点（目前只有内置流媒体）</summary>
        public string Node { get; set; }
        public DateTime StartTime { get; set; }
        public double DurationSeconds { get; set; }
        public long SizeBytes { get; set; }
        /// <summary>文件最近仍在写入（流还没停）</summary>
        public bool Recording { get; set; }
    }

    internal sealed class CloudRecordQuery
    {
        public List<CloudRecordItem> Items { get; set; }
        public int Total { get; set; }
        public long TotalBytes { get; set; }
        public double TotalDuration { get; set; }
        public string RecordDir { get; set; }
        public string Node { get; set; }
    }

    /// <summary>
    /// 云录像记录查询。
    ///
    /// 数据来源取舍：平台没有独立的「云端录像」对象存储，内置流媒体在收流时会把 H.264+G.711
    /// 封装成 MPEG-TS 落盘（RecordSession，命名 {SSRC8}_{yyyyMMdd_HHmmss}.ts）。
    /// 因此这里直接扫描该录像目录，再用文件名里的 SSRC 关联 gb_play_session（点播时 gbid=通道编码），
    /// 从而得到设备 / 通道。文件时长按「文件名时间 → 文件最后写入时间」估算，不解析 TS。
    /// </summary>
    internal static class CloudRecordService
    {
        private static readonly Regex FilePattern =
            new Regex(@"^(?<ssrc>[0-9A-Fa-f]{8})_(?<time>\d{8}_\d{6})\.ts$", RegexOptions.Compiled);

        private static readonly TimeSpan RecordingWindow = TimeSpan.FromSeconds(15);

        internal static CloudRecordQuery Query(string channelId, string deviceId, string keyword,
            string date, int page, int pageSize)
        {
            string dir, node;
            ResolveNode(out dir, out node);

            var result = new CloudRecordQuery
            {
                Items = new List<CloudRecordItem>(),
                RecordDir = dir,
                Node = node
            };
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            {
                return result;
            }

            Dictionary<string, string> ssrcChannels = LoadSessionChannels();
            Dictionary<string, ChannelBrief> channels = LoadChannels();
            Dictionary<string, string> devices = LoadDeviceNames();

            var all = new List<CloudRecordItem>();
            string root = Path.GetFullPath(dir);
            // 录像按 file/{设备码}/{通道码}/{日期}/video 分层存放，需要递归扫描
            foreach (string path in Directory.EnumerateFiles(dir, "*.ts", SearchOption.AllDirectories))
            {
                Match m = FilePattern.Match(Path.GetFileName(path));
                if (!m.Success) { continue; }

                DateTime start;
                if (!DateTime.TryParseExact(m.Groups["time"].Value, "yyyyMMdd_HHmmss",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out start))
                {
                    continue;
                }

                FileInfo fi;
                try { fi = new FileInfo(path); } catch { continue; }
                if (!fi.Exists) { continue; }

                // 优先按分层路径取通道；历史平铺文件再按 SSRC 映射兜底
                string chan = ChannelFromPath(root, path);
                ChannelBrief brief = null;
                if (!string.IsNullOrEmpty(chan))
                {
                    channels.TryGetValue(chan, out brief);
                }
                if (brief == null)
                {
                    string ssrc = m.Groups["ssrc"].Value.ToUpperInvariant();
                    ssrcChannels.TryGetValue(ssrc, out chan);
                    if (!string.IsNullOrEmpty(chan))
                    {
                        channels.TryGetValue(chan, out brief);
                    }
                }

                string devId = brief == null ? "" : (brief.DeviceId ?? "");
                string devName = "";
                if (!string.IsNullOrEmpty(devId))
                {
                    devices.TryGetValue(devId, out devName);
                    if (string.IsNullOrEmpty(devName)) { devName = devId; }
                }

                DateTime last = fi.LastWriteTime;
                double seconds = (last - start).TotalSeconds;
                if (seconds < 0) { seconds = 0; }

                all.Add(new CloudRecordItem
                {
                    FileName = fi.Name,
                    ChannelId = chan,
                    ChannelName = brief == null ? chan : (string.IsNullOrEmpty(brief.Name) ? chan : brief.Name),
                    DeviceId = devId,
                    DeviceName = devName,
                    Node = node,
                    StartTime = start,
                    DurationSeconds = Math.Round(seconds, 1),
                    SizeBytes = fi.Length,
                    Recording = (DateTime.Now - last) < RecordingWindow
                });
            }

            IEnumerable<CloudRecordItem> filtered = all;
            if (!string.IsNullOrEmpty(channelId))
            {
                filtered = filtered.Where(x => string.Equals(x.ChannelId, channelId, StringComparison.OrdinalIgnoreCase));
            }
            if (!string.IsNullOrEmpty(deviceId))
            {
                filtered = filtered.Where(x => string.Equals(x.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
            }
            if (!string.IsNullOrEmpty(date))
            {
                filtered = filtered.Where(x => x.StartTime.ToString("yyyy-MM-dd") == date);
            }
            if (!string.IsNullOrEmpty(keyword))
            {
                filtered = filtered.Where(x =>
                    Contains(x.FileName, keyword) || Contains(x.ChannelName, keyword)
                    || Contains(x.ChannelId, keyword) || Contains(x.DeviceName, keyword));
            }

            List<CloudRecordItem> list = filtered
                .OrderByDescending(x => x.StartTime)
                .ToList();

            result.Total = list.Count;
            result.TotalBytes = list.Sum(x => x.SizeBytes);
            result.TotalDuration = Math.Round(list.Sum(x => x.DurationSeconds), 1);

            if (pageSize <= 0) { pageSize = 20; }
            if (pageSize > 200) { pageSize = 200; }
            if (page <= 0) { page = 1; }
            result.Items = list.Skip((page - 1) * pageSize).Take(pageSize).ToList();
            return result;
        }

        /// <summary>按文件名取一条录像的物理路径；文件名不在白名单内时返回 null（防目录穿越）</summary>
        internal static string ResolveFile(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName) || !FilePattern.IsMatch(fileName))
            {
                return null;
            }
            string dir, node;
            ResolveNode(out dir, out node);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) { return null; }

            try
            {
                // 文件按 设备/通道/日期/video 分层，逐个目录找同名文件
                return Directory.EnumerateFiles(dir, fileName, SearchOption.AllDirectories).FirstOrDefault();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 从相对录像根目录的路径解析通道编码：形如 {设备码}/{通道码}/{yyyyMMdd}/video/xxx.ts。
        /// 段数不足或第 4 段不是 video 时返回空串（历史平铺文件走 SSRC 映射兜底）。
        /// </summary>
        private static string ChannelFromPath(string root, string path)
        {
            try
            {
                string full = Path.GetFullPath(path);
                if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) { return ""; }
                string[] seg = full.Substring(root.Length)
                    .Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                        StringSplitOptions.RemoveEmptyEntries);
                if (seg.Length >= 5 && string.Equals(seg[3], "video", StringComparison.OrdinalIgnoreCase))
                {
                    return seg[1];
                }
            }
            catch
            {
                // 路径异常按解析失败处理
            }
            return "";
        }

        private static bool Contains(string source, string keyword)
        {
            return !string.IsNullOrEmpty(source)
                   && source.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private sealed class ChannelBrief
        {
            public string DeviceId;
            public string Name;
        }

        /// <summary>录像根目录与节点名：读 Config/mediaServers.json 里 type=builtin 的那一项</summary>
        private static void ResolveNode(out string dir, out string node)
        {
            dir = FileStorage.Root;
            node = "内置流媒体";

            string configPath = Path.Combine(AppContext.BaseDirectory, "Config", "mediaServers.json");
            if (!File.Exists(configPath)) { return; }
            try
            {
                JObject store = JObject.Parse(File.ReadAllText(configPath));
                var servers = store["Servers"] as JArray;
                if (servers == null) { return; }

                string activeId = (string)store["ActiveId"] ?? "";
                var builtins = servers.OfType<JObject>()
                    .Where(x => string.Equals(((string)x["Type"] ?? "").Trim(), "builtin",
                        StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (builtins.Count == 0) { return; }

                JObject server = builtins.FirstOrDefault(x =>
                                      string.Equals((string)x["Id"], activeId, StringComparison.OrdinalIgnoreCase))
                                  ?? builtins[0];

                string name = ((string)server["Name"] ?? "").Trim();
                if (!string.IsNullOrEmpty(name)) { node = name; }

                string configured = ((string)server["RecordDir"] ?? "").Trim();
                if (!string.IsNullOrEmpty(configured))
                {
                    dir = Path.IsPathRooted(configured)
                        ? configured
                        : Path.Combine(AppContext.BaseDirectory, configured);
                }
            }
            catch
            {
                // 配置坏了就退回默认目录，不影响页面
            }
        }

        /// <summary>SSRC(8 位十六进制) → 通道编码（gb_play_session.device_id 存的是点播时下发的 gbid）</summary>
        private static Dictionary<string, string> LoadSessionChannels()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT ssrc, device_id FROM gb_play_session
WHERE ssrc IS NOT NULL AND ssrc <> 0 ORDER BY started_at DESC;";
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        if (reader.IsDBNull(0) || reader.IsDBNull(1)) { continue; }
                        long ssrc = reader.GetInt64(0);
                        if (ssrc <= 0 || ssrc > uint.MaxValue) { continue; }
                        string key = ((uint)ssrc).ToString("X8");
                        if (map.ContainsKey(key)) { continue; }
                        map[key] = reader.GetString(1);
                    }
                }
            }
            return map;
        }

        private static Dictionary<string, ChannelBrief> LoadChannels()
        {
            var map = new Dictionary<string, ChannelBrief>(StringComparer.OrdinalIgnoreCase);
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT channel_id, device_id, name FROM gb_channel WHERE deleted = 0;";
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        if (reader.IsDBNull(0)) { continue; }
                        map[reader.GetString(0)] = new ChannelBrief
                        {
                            DeviceId = reader.IsDBNull(1) ? "" : reader.GetString(1),
                            Name = reader.IsDBNull(2) ? "" : reader.GetString(2)
                        };
                    }
                }
            }
            return map;
        }

        private static Dictionary<string, string> LoadDeviceNames()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT device_id, alias FROM gb_device;";
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        if (reader.IsDBNull(0)) { continue; }
                        map[reader.GetString(0)] = reader.IsDBNull(1) ? "" : reader.GetString(1);
                    }
                }
            }
            return map;
        }

        // ---------------- 在线播放：TS 转封装 ----------------
        // 浏览器既不能直接播 MPEG-TS，也不支持 G.711 音频，所以播放前先用 ffmpeg 转封装成 MP4
        // （H.264 视频直接 copy，其它编码转 H.264；音频统一转 AAC），再带 Range 输出以支持拖动。

        private static readonly ConcurrentDictionary<string, SemaphoreSlim> PlayLocks =
            new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);

        private static readonly TimeSpan PlayCacheRetention = TimeSpan.FromDays(7);

        private static string PlaybackCacheDir =>
            Path.Combine(AppContext.BaseDirectory, "cache", "record-play");

        /// <summary>
        /// 准备一条录像的播放文件。成功返回 MP4 路径；失败时 Error 说明原因，NotFound 表示文件已不存在。
        /// 转换结果按「源文件 + 修改时间 + 大小」缓存，同一份录像只转一次。
        /// </summary>
        internal static async Task<CloudPlayback> PreparePlaybackAsync(string fileName, CancellationToken ct)
        {
            string src = ResolveFile(fileName);
            if (src == null) { return CloudPlayback.NotFoundOf("录像文件不存在"); }

            FileInfo fi;
            try { fi = new FileInfo(src); } catch { return CloudPlayback.NotFoundOf("录像文件不存在"); }
            if (!fi.Exists) { return CloudPlayback.NotFoundOf("录像文件不存在"); }

            string cacheDir = PlaybackCacheDir;
            Directory.CreateDirectory(cacheDir);
            CleanupCache(cacheDir);

            string key = fi.Name + "." + fi.LastWriteTimeUtc.Ticks + "." + fi.Length;
            string dst = Path.Combine(cacheDir, key + ".mp4");
            if (File.Exists(dst) && new FileInfo(dst).Length > 0) { return new CloudPlayback { Path = dst }; }

            string ffmpeg = FindTool("ffmpeg");

            SemaphoreSlim gate = PlayLocks.GetOrAdd(dst, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct).ConfigureAwait(false);
            string tmp = dst + ".part";
            try
            {
                // 等锁期间可能已被另一次请求转好
                if (File.Exists(dst) && new FileInfo(dst).Length > 0) { return new CloudPlayback { Path = dst }; }

                try { if (File.Exists(tmp)) { File.Delete(tmp); } } catch { /* 旧残留删不掉就覆盖 */ }

                var args = new List<string>
                {
                    "-y", "-hide_banner", "-loglevel", "error",
                    "-i", src,
                    "-map", "0:v:0",
                    "-map", "0:a:0?"
                };
                // H.264 可以原样 copy，转封装几秒完成；其它编码（如 H.265）转 H.264 才能被浏览器解码
                if (IsH264(FindTool("ffprobe"), src))
                {
                    args.AddRange(new[] { "-c:v", "copy" });
                }
                else
                {
                    args.AddRange(new[] { "-c:v", "libx264", "-preset", "veryfast", "-crf", "25" });
                }
                args.AddRange(new[]
                {
                    "-c:a", "aac", "-b:a", "96k",
                    "-movflags", "+faststart",
                    "-f", "mp4", tmp
                });

                string stderr;
                using (var process = new Process())
                {
                    process.StartInfo = new ProcessStartInfo(ffmpeg)
                    {
                        UseShellExecute = false,
                        RedirectStandardError = true,
                        RedirectStandardOutput = true,
                        CreateNoWindow = true
                    };
                    foreach (string a in args) { process.StartInfo.ArgumentList.Add(a); }

                    try { process.Start(); }
                    catch (Win32Exception) { return CloudPlayback.FailOf("服务端未安装 ffmpeg，无法在线播放，请先下载"); }

                    Task<string> errTask = process.StandardError.ReadToEndAsync();
                    _ = process.StandardOutput.ReadToEndAsync();   // 丢弃 stdout，避免管道写满把进程卡住

                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        timeout.CancelAfter(TimeSpan.FromMinutes(5));
                        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException)
                        {
                            try { process.Kill(true); } catch { /* 已退出 */ }
                            DeleteQuietly(tmp);
                            return CloudPlayback.FailOf("转封装超时或已取消：录像过大 / 仍在写入，可稍后重试或直接下载");
                        }
                    }
                    stderr = await errTask.ConfigureAwait(false);
                    if (process.ExitCode != 0)
                    {
                        DeleteQuietly(tmp);
                        return CloudPlayback.FailOf("转封装失败：" + LastLine(stderr));
                    }
                }

                try { File.Move(tmp, dst, true); }
                catch (Exception ex)
                {
                    DeleteQuietly(tmp);
                    return CloudPlayback.FailOf("转封装结果不可用：" + ex.Message);
                }
                if (!File.Exists(dst) || new FileInfo(dst).Length <= 0)
                {
                    DeleteQuietly(dst);
                    return CloudPlayback.FailOf("转封装结果为空：" + LastLine(stderr));
                }
                return new CloudPlayback { Path = dst };
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>取 ffmpeg / ffprobe 的可执行路径；容器内装在 /usr/bin，找不到时交给 PATH 解析</summary>
        private static string FindTool(string name)
        {
            string linux = "/usr/bin/" + name;
            if (File.Exists(linux)) { return linux; }
            return name;
        }

        /// <summary>用 ffprobe 看首个视频流编码；探不出来时按 H.264 处理（直接 copy）</summary>
        private static bool IsH264(string ffprobe, string src)
        {
            try
            {
                using (var process = new Process())
                {
                    process.StartInfo = new ProcessStartInfo(ffprobe)
                    {
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    foreach (string a in new[]
                    {
                        "-v", "error", "-select_streams", "v:0",
                        "-show_entries", "stream=codec_name",
                        "-of", "default=nw=1:nk=1", src
                    })
                    {
                        process.StartInfo.ArgumentList.Add(a);
                    }

                    process.Start();
                    string output = process.StandardOutput.ReadToEnd();
                    process.WaitForExit(5000);
                    return string.Equals(output.Trim(), "h264", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
                return true;
            }
        }

        private static void DeleteQuietly(string path)
        {
            try { if (File.Exists(path)) { File.Delete(path); } } catch { /* 忽略 */ }
        }

        private static string LastLine(string text)
        {
            if (string.IsNullOrEmpty(text)) { return "ffmpeg 未输出信息"; }
            string line = text.Trim()
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .LastOrDefault();
            if (string.IsNullOrEmpty(line)) { return "ffmpeg 未输出信息"; }
            return line.Length > 200 ? line.Substring(0, 200) : line;
        }

        /// <summary>清理过期播放缓存，避免转出来的 MP4 越积越多（失败不影响播放）</summary>
        private static void CleanupCache(string cacheDir)
        {
            try
            {
                DateTime limit = DateTime.Now - PlayCacheRetention;
                foreach (string path in Directory.EnumerateFiles(cacheDir))
                {
                    try
                    {
                        if (string.Equals(Path.GetExtension(path), ".part", StringComparison.OrdinalIgnoreCase))
                        {
                            if (File.GetLastWriteTime(path) < DateTime.Now - TimeSpan.FromHours(1)) { File.Delete(path); }
                        }
                        else if (File.GetLastWriteTime(path) < limit)
                        {
                            File.Delete(path);
                        }
                    }
                    catch { /* 单个文件删不掉不影响其它 */ }
                }
            }
            catch { /* 目录不存在 / 无权限 */ }
        }
    }

    /// <summary>一次播放准备的结果</summary>
    internal sealed class CloudPlayback
    {
        public string Path { get; set; }
        public string Error { get; set; }
        public bool NotFound { get; set; }

        public static CloudPlayback FailOf(string message) { return new CloudPlayback { Error = message }; }

        public static CloudPlayback NotFoundOf(string message)
        {
            return new CloudPlayback { Error = message, NotFound = true };
        }
    }
}
