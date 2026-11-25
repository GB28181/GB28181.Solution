using System;
using Microsoft.Extensions.Logging;
using FileLogLevel = GB28181.Logger4Net.LogLevel;

namespace GB28181.Server.Main
{
    /// <summary>
    /// 把 ASP.NET Core / Microsoft.Extensions.Logging 的框架日志桥接到本项目统一的文件日志通道，
    /// 使框架日志与业务日志落在同一个日志文件夹。
    /// 只写文件、不重复输出控制台（控制台已由 Console Provider 负责）。
    /// </summary>
    public sealed class MsFileLoggerProvider : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new MsFileLogger(categoryName);

        public void Dispose()
        {
        }

        private sealed class MsFileLogger : ILogger
        {
            private readonly string _category;

            public MsFileLogger(string category)
            {
                _category = string.IsNullOrEmpty(category) ? "Microsoft" : category;
            }

            public IDisposable BeginScope<TState>(TState state) => NullScope.Instance;

            public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
                Func<TState, Exception, string> formatter)
            {
                if (formatter == null || logLevel == LogLevel.None)
                {
                    return;
                }

                FileLogLevel level;
                switch (logLevel)
                {
                    case LogLevel.Trace:
                    case LogLevel.Debug:
                        level = FileLogLevel.Debug;
                        break;
                    case LogLevel.Information:
                        level = FileLogLevel.Info;
                        break;
                    case LogLevel.Warning:
                        level = FileLogLevel.Warn;
                        break;
                    case LogLevel.Error:
                    case LogLevel.Critical:
                        level = FileLogLevel.Error;
                        break;
                    default:
                        return;
                }

                string message = formatter(state, exception);
                if (exception != null)
                {
                    message = message
                        + Environment.NewLine + "   [Exception]:" + exception.Message
                        + Environment.NewLine + "   [StackTrace]:" + exception.StackTrace;
                }
                GB28181.Logger4Net.FileLogger.WriteFile(level, _category, message);
            }

            private sealed class NullScope : IDisposable
            {
                public static readonly NullScope Instance = new NullScope();

                public void Dispose()
                {
                }
            }
        }
    }
}
