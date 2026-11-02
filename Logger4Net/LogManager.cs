using System.Collections.Generic;

namespace GB28181.Logger4Net
{
    public static class LogManager
    {
        private static readonly object _sync = new object();
        private static readonly Dictionary<string, ILog> _loggerMapper = new Dictionary<string, ILog>();

        /// <summary>
        /// 统一日志入口：返回 <see cref="FileLogger"/>（控制台 + 本地文件双通道，异步落盘）。
        /// 所有现有调用点（AppState.logger / GetLogger("RpcServer") 等）都汇聚到这里写日志。
        /// </summary>
        public static ILog GetLogger(string loggerName)
        {
            lock (_sync)
            {
                if (!_loggerMapper.TryGetValue(loggerName, out ILog logger))
                {
                    logger = new FileLogger(loggerName);
                    _loggerMapper[loggerName] = logger;
                }
                return logger;
            }
        }
    }
}
