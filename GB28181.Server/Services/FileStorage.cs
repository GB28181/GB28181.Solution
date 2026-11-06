using System;
using System.IO;
using System.Text;

namespace GB28181.Server.Services
{
    /// <summary>
    /// 业务文件存储：应用根目录下的 file/ 文件夹，图片与云录像分开存。
    /// 目录结构：file/{设备码}/{通道码}/{yyyyMMdd}/image 与 .../video。
    /// </summary>
    internal static class FileStorage
    {
        internal const string RootFolderName = "file";
        internal const string ImageFolderName = "image";
        internal const string VideoFolderName = "video";

        /// <summary>file 根目录（应用目录下）</summary>
        internal static string Root => Path.Combine(AppContext.BaseDirectory, RootFolderName);

        /// <summary>录像子目录（相对录像根目录），由内置流媒体在录像开始时拼接</summary>
        internal static string VideoSubDir(string deviceId, string channelId, DateTime time)
        {
            return Path.Combine(Segment(deviceId), Segment(channelId), time.ToString("yyyyMMdd"), VideoFolderName);
        }

        /// <summary>保存一张通道图片（截图下载 / 截图封面），返回完整路径</summary>
        internal static string SaveChannelImage(string deviceId, string channelId, string extension, byte[] data)
        {
            DateTime now = DateTime.Now;
            string dir = Path.Combine(Root, Segment(deviceId), Segment(channelId),
                now.ToString("yyyyMMdd"), ImageFolderName);
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, now.ToString("yyyyMMdd_HHmmss_fff") + NormalizeExtension(extension));
            File.WriteAllBytes(path, data);
            return path;
        }

        /// <summary>把完整路径转成便于展示/排查的相对路径，例如 file/3402.../7897.../20261106/image/x.jpg</summary>
        internal static string ToRelative(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath)) { return ""; }
            string root = AppContext.BaseDirectory;
            string relative = fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                ? fullPath.Substring(root.Length)
                : fullPath;
            return relative.Replace('\\', '/').TrimStart('/');
        }

        private static string NormalizeExtension(string extension)
        {
            string ext = (extension ?? "").Trim().TrimStart('.').ToLowerInvariant();
            if (ext == "jpeg") { ext = "jpg"; }
            if (ext != "jpg" && ext != "png") { ext = "jpg"; }
            return "." + ext;
        }

        /// <summary>目录名只保留字母数字和 -_，避免编码里的异常字符跑出 file 目录</summary>
        private static string Segment(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) { return "unknown"; }
            var sb = new StringBuilder(value.Length);
            foreach (char c in value.Trim())
            {
                sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
            }
            string text = sb.ToString();
            return text.Length == 0 ? "unknown" : text;
        }
    }
}
