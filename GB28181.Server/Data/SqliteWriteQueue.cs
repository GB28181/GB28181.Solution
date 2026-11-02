using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using GB28181.Logger4Net;
using Microsoft.Data.Sqlite;

namespace GB28181.Server.Data
{
    /// <summary>
    /// SQLite 全局单写队列（唯一写线程 + 唯一 <see cref="Channel{T}"/>）。
    ///
    /// 背景：SQLite 在任一时刻只允许一个写事务（写锁是库级独占的）。平台里有多处写入方
    /// （设备/通道/注册/信令追溯/点播会话由后台持久化服务写，流媒体探查计划由探查任务写，
    /// 系统配置由控制台接口写），多写并发时会报 "database is locked"（SQLITE_BUSY）。
    ///
    /// 做法：进程内只保留一个后台写线程，所有写操作投递到无界 Channel 由它串行执行；
    /// 调用方同步等待结果（<see cref="Run{T}"/>），因此「写完即可读」的语义不变
    /// （读走各自独立连接，WAL 下读不阻塞写）。
    ///
    /// 两种调用方式：
    /// 1) <see cref="Run{T}(string, Func{SqliteConnection, T})"/>：由本类按连接串缓存专用连接，
    ///    首次使用时设置 WAL / busy_timeout / synchronous=NORMAL（本平台各 Store 使用）；
    /// 2) <see cref="Run{T}(Func{T})"/> / <see cref="Run(Action)"/>：任务体自行打开连接。
    ///
    /// 约束与保证：
    /// 1) 队列静态唯一，全进程（Server / WebAdmin 接口层）共用同一个写线程；
    /// 2) 任务体内的异常原样抛回调用方（保留堆栈），写线程本身不会因异常退出；
    /// 3) 写任务里再次调用 Run（递归）时直接当次执行，避免自锁；
    /// 4) 进程退出前可调用 <see cref="Drain"/> 把队列中剩余写入刷完。
    /// </summary>
    internal static class SqliteWriteQueue
    {
        /// <summary>待执行任务队列：无界、单读者（只有一个写线程）</summary>
        private static readonly Channel<Action> Queue = Channel.CreateUnbounded<Action>(
            new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            });

        /// <summary>唯一的写线程</summary>
        private static readonly Thread Worker;

        /// <summary>标记“当前线程就是写线程”，用于递归调用时直接执行</summary>
        [ThreadStatic]
        private static bool _insideWorker;

        /// <summary>写线程专用的连接缓存（key=连接串）：同一库复用同一连接，避免反复打开与 PRAGMA 设置。</summary>
        private static readonly Dictionary<string, SqliteConnection> Connections = new Dictionary<string, SqliteConnection>(StringComparer.Ordinal);

        private static readonly ILog logger = LogManager.GetLogger("Persistence");

        private static long _pending;
        private static long _processed;

        static SqliteWriteQueue()
        {
            Worker = new Thread(Consume)
            {
                IsBackground = true,
                Name = "sqlite-write-queue"
            };
            Worker.Start();
        }

        /// <summary>队列中尚未执行完的写入数（诊断用）。</summary>
        public static long PendingCount => Interlocked.Read(ref _pending);

        /// <summary>累计已执行的写入数（诊断用）。</summary>
        public static long ProcessedCount => Interlocked.Read(ref _processed);

        /// <summary>排队执行的写入（有返回值）；任务体自行打开 SQLite 连接。</summary>
        public static T Run<T>(Func<T> work) => Enqueue(work);

        /// <summary>排队执行的写入（无返回值）；任务体自行打开 SQLite 连接。</summary>
        public static void Run(Action work)
        {
            ArgumentNullException.ThrowIfNull(work);
            Run(() =>
            {
                work();
                return true;
            });
        }

        /// <summary>
        /// 排队执行的写入（有返回值）：由本类提供该连接串对应的专用连接。
        /// 连接首次使用时创建，并设置 WAL / busy_timeout / synchronous=NORMAL。
        /// </summary>
        public static T Run<T>(string connectionString, Func<SqliteConnection, T> work)
        {
            ArgumentNullException.ThrowIfNull(work);
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new ArgumentException("连接串不能为空", nameof(connectionString));
            }
            return Enqueue(() => work(GetConnection(connectionString)));
        }

        /// <summary>排队执行的写入（无返回值）：由本类提供该连接串对应的专用连接。</summary>
        public static void Run(string connectionString, Action<SqliteConnection> work)
        {
            ArgumentNullException.ThrowIfNull(work);
            Run(connectionString, conn =>
            {
                work(conn);
                return true;
            });
        }

        /// <summary>等待队列清空（用于进程退出前刷盘）。只等待、不关闭队列。</summary>
        public static bool Drain(TimeSpan timeout)
        {
            var sw = Stopwatch.StartNew();
            while (PendingCount > 0 && sw.Elapsed < timeout)
            {
                Thread.Sleep(20);
            }
            return PendingCount == 0;
        }

        /// <summary>
        /// 入队并同步等待结果。若调用方已在写线程上（某写方法内部又调用了另一个写方法），
        /// 直接在当次执行，避免自死锁。
        /// </summary>
        private static T Enqueue<T>(Func<T> work)
        {
            ArgumentNullException.ThrowIfNull(work);
            if (_insideWorker)
            {
                return work();
            }

            T result = default!;
            Exception error = null;
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Interlocked.Increment(ref _pending);

            bool queued = Queue.Writer.TryWrite(() =>
            {
                try
                {
                    result = work();
                }
                catch (Exception ex)
                {
                    error = ex;
                }
                finally
                {
                    Interlocked.Decrement(ref _pending);
                    Interlocked.Increment(ref _processed);
                    tcs.TrySetResult(true);
                }
            });

            if (!queued)
            {
                // 队列已关闭（进程退出中）：退化为直接执行，避免丢写
                Interlocked.Decrement(ref _pending);
                return work();
            }

            tcs.Task.GetAwaiter().GetResult();
            if (error != null)
            {
                ExceptionDispatchInfo.Capture(error).Throw();
            }
            return result;
        }

        /// <summary>取（或创建）连接串对应的专用连接；只会在唯一写线程上执行，不存在并发使用。</summary>
        private static SqliteConnection GetConnection(string connectionString)
        {
            if (Connections.TryGetValue(connectionString, out SqliteConnection conn))
            {
                return conn;
            }

            conn = new SqliteConnection(connectionString);
            conn.Open();
            try
            {
                using SqliteCommand cmd = conn.CreateCommand();
                // WAL：写不阻塞读、读不阻塞写（持久模式，一次设置长期生效）
                cmd.CommandText = "PRAGMA journal_mode=WAL;";
                cmd.ExecuteScalar();
                // busy_timeout：极端情况下等待锁释放而非立即失败
                cmd.CommandText = "PRAGMA busy_timeout=5000;";
                cmd.ExecuteNonQuery();
                cmd.CommandText = "PRAGMA synchronous=NORMAL;";
                cmd.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                logger?.Warn("SqliteWriteQueue: 设置 PRAGMA 失败 " + ex.Message);
            }
            Connections[connectionString] = conn;
            return conn;
        }

        /// <summary>唯一的写线程主循环：逐个串行执行任务，单条任务异常不影响后续任务。</summary>
        private static void Consume()
        {
            _insideWorker = true;
            try
            {
                while (Queue.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
                {
                    while (Queue.Reader.TryRead(out Action job))
                    {
                        try
                        {
                            job();
                        }
                        catch (Exception ex)
                        {
                            // 任务体自身已经捕获异常并回抛给调用方，这里只是兜底，保证写线程存活
                            logger?.Warn("SqliteWriteQueue: 任务异常 " + ex.Message);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logger?.Warn("SqliteWriteQueue: 写线程退出 " + ex.Message);
            }
        }
    }
}
