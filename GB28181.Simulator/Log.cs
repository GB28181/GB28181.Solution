using System;

namespace GB28181.Simulator
{
    /// <summary>
    /// 极简控制台日志：带时间戳、级别与设备标签，多设备并发时便于区分来源。
    /// 不引入日志框架，保持模拟器零外部依赖（除编码包）。
    /// </summary>
    internal static class Log
    {
        private static readonly object Gate = new object();

        public static void Info(string tag, string message)
        {
            Write("INFO", tag, message);
        }

        public static void Warn(string tag, string message)
        {
            Write("WARN", tag, message);
        }

        public static void Error(string tag, string message)
        {
            Write("ERR ", tag, message);
        }

        public static void Recv(string tag, string message)
        {
            Write("RECV", tag, message);
        }

        public static void Send(string tag, string message)
        {
            Write("SEND", tag, message);
        }

        private static void Write(string level, string tag, string message)
        {
            lock (Gate)
            {
                Console.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + " [" + level + "] [" + tag + "] " + message);
            }
        }
    }
}
