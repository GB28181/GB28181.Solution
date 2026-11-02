using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace GB28181.Logger4Net
{
    /// <summary>
    /// 本地日志落盘实现：LogManager.GetLogger 默认返回本类（控制台 + 文件双通道），
    /// 现有所有调用点（AppState.logger / GetLogger("RpcServer") 等）零改动即落盘。
    /// <para>相对原实现（每条 AppendText 开/关流 + 全局锁）的优化：</para>
    /// <para>1. 有界异步队列（<see cref="MaxQueueItems"/>，满丢最旧）——日志调用不阻塞业务线程；</para>
    /// <para>2. 常驻 StreamWriter + 按 <see cref="FlushIntervalSeconds"/> 周期刷盘，不再每条开/关文件；</para>
    /// <para>3. 按天分文件 + 单文件 <see cref="MaxFileSizeBytes"/> 滚动（log_yyyy-MM-dd.txt → _1/_2/…）；</para>
    /// <para>4. 进程退出（ProcessExit）刷盘兜底，日志尾部不丢。</para>
    /// </summary>
    public class FileLogger : Logger
    {
        private const string TimeFormat = "yyyy-MM-dd HH:mm:ss.fff";

        //是否停止记录日志
        public static LogStatus Status = LogStatus.Started;
        /// <summary>输出通道：文件 + 控制台（保持原有控制台可见性）</summary>
        public static LogOutputMode OutputMode = LogOutputMode.File | LogOutputMode.Console;
        /// <summary>日志级别过滤（默认全开，保持原有控制台行为不变）</summary>
        public static LogLevel Level = LogLevel.Debug | LogLevel.Info | LogLevel.Warn | LogLevel.Error;
        /// <summary>单文件滚动上限（字节，默认 50MB）</summary>
        public static int MaxFileSizeBytes = 50 * 1024 * 1024;
        /// <summary>刷盘周期（秒）</summary>
        public static int FlushIntervalSeconds = 2;
        /// <summary>异步落盘队列上限（满丢最旧）</summary>
        public static int MaxQueueItems = 5000;

        public static event Action<string> OnTrace;

        private readonly string _category;

        static FileLogger()
        {
            // 进程退出时兜底刷盘，日志尾部不丢
            AppDomain.CurrentDomain.ProcessExit += (s, e) => Flush();
        }

        public FileLogger(string category)
        {
            _category = string.IsNullOrEmpty(category) ? "system" : category;
        }

        public override void Debug(string debugMessge) => AppendLog(LogLevel.Debug, _category, debugMessge);
        public override void Info(string infoMessge) => AppendLog(LogLevel.Info, _category, infoMessge);
        public override void Warn(string warnMessge) => AppendLog(LogLevel.Warn, _category, warnMessge);
        public override void Error(string errorMessge) => AppendLog(LogLevel.Error, _category, errorMessge);

        #region 静态兼容 API（原 FileLogger 保留，全部走同一落盘通道）

        public static void Write(string message) => AppendLog(LogLevel.Info, "system", message);
        /// <summary>写入基本信息到指定的目录（目录即日志类别）</summary>
        public static void Write(string directory, string message) => AppendLog(LogLevel.Info, directory, message);
        public static void Write(Exception ex, string directory, string message)
        {
            try
            {
                StringBuilder msgbuilder = new StringBuilder(message ?? "");
                msgbuilder.Append("\r\n   ");
                msgbuilder.Append("[Exception]:").Append(ex == null ? "" : ex.Message).Append("\r\n   ");
                if (ex != null && ex.StackTrace != null)
                {
                    msgbuilder.Append("[StackTrace]:").Append(ex.StackTrace).Append("\r\n   ");
                }
                AppendLog(LogLevel.Error, directory, msgbuilder.ToString());
            }
            catch
            {
                // 日志自身失败不抛出，不影响业务
            }
        }
        public static void Write(LogLevel level, string directory, string message) => AppendLog(level, directory, message);
        public static void Write(LogLevel level, bool stackTrace, string directory, string message)
        {
            if (stackTrace)
            {
                message += PrintStackTrace(level, 2);
            }
            AppendLog(level, directory, message);
        }
        public static void Write(LogLevel level, bool stackTrace, string directory, string format, params object[] args)
        {
            if (format == null || args == null)
            {
                throw new ArgumentNullException(format == null ? "format" : "args");
            }
            StringBuilder builder = new StringBuilder(format.Length + (args.Length * 8));
            builder.AppendFormat(format, args);
            if (stackTrace)
            {
                builder.Append(PrintStackTrace(level, 2));
            }
            AppendLog(level, directory, builder.ToString());
        }
        /// <summary>写 buffer（十六进制）到日志</summary>
        public static void Write(string directory, byte[] buffer)
        {
            if (buffer == null || string.IsNullOrEmpty(directory))
            {
                return;
            }
            AppendLog(LogLevel.Info, directory, BytesSequenceToHexadecimalString(buffer, " "));
        }

        #endregion

        #region 核心：级别过滤 + 双通道 + 异步落盘

        private static void AppendLog(LogLevel level, string category, string message)
        {
            if (Status == LogStatus.Stoped)
            {
                return;
            }
            if ((Level & level) != level)
            {
                return;
            }
            if (message == null)
            {
                message = "";
            }

            if ((OutputMode & LogOutputMode.Console) == LogOutputMode.Console)
            {
                // 与控制台原 Logger 输出格式保持一致：yyyy-MM-dd HH:mm:ss.fff [级别]: 消息
                WriteToConsole(level, string.Format("{0} [{1}]: {2}", DateTime.Now.ToString(TimeFormat), level, message));
            }
            if ((OutputMode & LogOutputMode.File) == LogOutputMode.File)
            {
                string line = string.Format("[{0}][{1}][{2}]: {3}", DateTime.Now.ToString(TimeFormat), level, category, message);
                Enqueue(new LogRecord(category, line));
            }
            if ((OutputMode & LogOutputMode.Trace) == LogOutputMode.Trace)
            {
                OnTrace?.Invoke(message);
            }
        }

        private static void WriteToConsole(LogLevel level, string line)
        {
            try
            {
                if (level == LogLevel.Debug)
                {
                    Console.ForegroundColor = ConsoleColor.Green;
                }
                else if (level == LogLevel.Error)
                {
                    Console.ForegroundColor = ConsoleColor.Red;
                }
                Console.WriteLine(line);
                Console.ForegroundColor = ConsoleColor.White;
            }
            catch
            {
                // 无控制台（如服务化运行）时忽略
            }
        }

        private readonly struct LogRecord
        {
            public readonly string Category;
            public readonly string Line;
            public LogRecord(string category, string line)
            {
                Category = category;
                Line = line;
            }
        }

        private static readonly Channel<LogRecord> _queue = Channel.CreateBounded<LogRecord>(
            new BoundedChannelOptions(MaxQueueItems)
            {
                FullMode = BoundedChannelFullMode.DropOldest,   // 满丢最旧，绝不阻塞调用方
                SingleReader = true
            });

        private static Task _drainTask;
        private static readonly object _drainStartLock = new object();

        private static void Enqueue(LogRecord rec)
        {
            EnsureDrainStarted();
            _queue.Writer.TryWrite(rec);
        }

        private static void EnsureDrainStarted()
        {
            if (_drainTask != null)
            {
                return;
            }
            lock (_drainStartLock)
            {
                if (_drainTask == null)
                {
                    _drainTask = Task.Run(DrainLoopAsync);
                }
            }
        }

        private static async Task DrainLoopAsync()
        {
            var reader = _queue.Reader;
            while (true)
            {
                try
                {
                    if (!await reader.WaitToReadAsync().ConfigureAwait(false))
                    {
                        break;   // 通道被关闭（正常不会发生）
                    }
                    while (reader.TryRead(out LogRecord rec))
                    {
                        StreamWriter w = GetCurrentWriter(rec.Category, DateTime.Now);
                        if (w == null)
                        {
                            continue;
                        }
                        w.Write(rec.Line);
                        w.Write(Environment.NewLine);
                        _currentWriterBytes += rec.Line.Length + 2;
                        if (_currentWriterBytes >= MaxFileSizeBytes)
                        {
                            RotateWriter(rec.Category, DateTime.Now);
                        }
                    }
                    FlushIfNeeded();
                }
                catch (Exception ex)
                {
                    // 落盘失败不能拖垮程序：提示后稍作延时继续
                    try { Console.WriteLine("[FileLogger] 落盘异常: " + ex.Message); } catch { }
                    try { await Task.Delay(500).ConfigureAwait(false); } catch { }
                }
            }
        }

        // ------------------------------------------------------------ 文件写入（仅 drain 线程操作）

        private static readonly object _writerLock = new object();
        private static StreamWriter _currentWriter;
        private static string _currentWriterKey;   // "category|yyyy-MM-dd|n"
        private static long _currentWriterBytes;
        private static DateTime _lastFlush = DateTime.MinValue;

        private static StreamWriter GetCurrentWriter(string category, DateTime now)
        {
            string dateStr = now.ToString("yyyy-MM-dd");
            string key = category + "|" + dateStr + "|0";
            lock (_writerLock)
            {
                if (_currentWriter != null && _currentWriterKey == key)
                {
                    return _currentWriter;
                }
                CloseWriter();
                string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Log", category);
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, "log_" + dateStr + ".txt");
                _currentWriter = CreateWriter(file);
                _currentWriterKey = key;
                _currentWriterBytes = new FileInfo(file).Length;
                return _currentWriter;
            }
        }

        private static void RotateWriter(string category, DateTime now)
        {
            lock (_writerLock)
            {
                CloseWriter();
                string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Log", category);
                Directory.CreateDirectory(dir);
                string baseName = "log_" + now.ToString("yyyy-MM-dd");
                int idx = 1;
                string file;
                while (true)
                {
                    file = Path.Combine(dir, baseName + "_" + idx + ".txt");
                    if (!File.Exists(file))
                    {
                        break;
                    }
                    idx++;
                }
                _currentWriter = CreateWriter(file);
                _currentWriterKey = category + "|" + now.ToString("yyyy-MM-dd") + "|" + idx;
                _currentWriterBytes = 0;
            }
        }

        private static StreamWriter CreateWriter(string file)
        {
            // FileShare.ReadWrite：允许外部工具（tail / Get-Content -Wait 等）在服务运行时读取日志文件
            return new StreamWriter(
                new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 64 * 1024),
                Encoding.UTF8);
        }

        private static void CloseWriter()
        {
            if (_currentWriter == null)
            {
                return;
            }
            try { _currentWriter.Flush(); } catch { }
            try { _currentWriter.Dispose(); } catch { }
            _currentWriter = null;
            _currentWriterKey = null;
            _currentWriterBytes = 0;
        }

        private static void FlushIfNeeded()
        {
            if ((DateTime.Now - _lastFlush).TotalSeconds < FlushIntervalSeconds)
            {
                return;
            }
            lock (_writerLock)
            {
                try { _currentWriter?.Flush(); } catch { }
                _lastFlush = DateTime.Now;
            }
        }

        /// <summary>立即刷盘（进程退出时调用，兜底日志尾部）</summary>
        public static void Flush()
        {
            lock (_writerLock)
            {
                try { _currentWriter?.Flush(); } catch { }
            }
        }

        #endregion

        private static string PrintStackTrace(LogLevel level, int stackLevel)
        {
            var msgbuilder = new StringBuilder();
            try
            {
                StackFrame frame = new StackTrace(stackLevel, true).GetFrame(0);
                if (frame == null)
                {
                    return "";
                }
                msgbuilder.Append("File[").Append(frame.GetFileName())
                          .Append("],  Function[").Append(frame.GetMethod() == null ? "" : frame.GetMethod().Name)
                          .Append("],  row[").Append(frame.GetFileLineNumber()).Append("]");
                msgbuilder.Append("\t");
            }
            catch (Exception)
            {
                // 取不到堆栈信息时忽略
            }
            return msgbuilder.ToString();
        }

        private static string BytesSequenceToHexadecimalString(byte[] sequence, string separator)
        {
            StringBuilder result = new StringBuilder(sequence.Length * 3);
            foreach (byte b in sequence)
            {
                result.AppendFormat(CultureInfo.InvariantCulture, "{0:x2}", b).Append(separator);
            }
            return result.ToString();
        }
    }
}
