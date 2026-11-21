using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using GB28181.Logger4Net;
using VideoVision.Models;

namespace VideoVision.Detection
{
    /// <summary>
    /// 进程内共享的有界推理池：同一个模型（路径 + 输入尺寸 + 线程 + 设备）只保留固定数量的独立 Session，
    /// 所有识别任务按租约借用，避免“每路通道一个 InferenceSession”带来的模型副本、线程池与显存重复占用。
    /// 借出的检测器由调用方在 finally 中释放；长期闲置的模型池（如运行中切换模型配置）会被机会性回收，
    /// 避免孤儿 Session 泄漏。
    /// </summary>
    public sealed class VisionInferencePool : IDisposable
    {
        private static readonly ILog logger = LogManager.GetLogger("Vision");

        /// <summary>模型池闲置超过此时长（毫秒）即回收（配合 GetPool 的机会性清理）。</summary>
        private const long IdleTimeoutMs = 10 * 60 * 1000;

        private readonly object _gate = new object();
        private readonly Dictionary<string, ModelPool> _pools = new Dictionary<string, ModelPool>(StringComparer.OrdinalIgnoreCase);
        private bool _disposed;

        /// <summary>当前已创建的模型池数量（诊断用）</summary>
        public int PoolCount
        {
            get { lock (_gate) { return _pools.Count; } }
        }

        /// <summary>
        /// 借用一台检测器；同一模型最多 ConcurrentCount 个调用并行，超出时等待。
        /// </summary>
        /// <param name="modelOptions">模型级配置（模型路径 / 输入尺寸 / 线程数 / Session 数 / 是否 GPU）</param>
        /// <param name="detector">借出的检测器</param>
        /// <returns>归还租约，必须 Dispose</returns>
        public IDisposable Lease(DetectionOptions modelOptions, out YoloOnnxDetector detector)
        {
            if (modelOptions == null)
            {
                throw new ArgumentNullException(nameof(modelOptions));
            }
            ModelPool pool = GetPool(modelOptions);
            return pool.Lease(out detector);
        }

        /// <summary>借用检测器执行一次操作并自动归还。</summary>
        public T Run<T>(DetectionOptions modelOptions, Func<YoloOnnxDetector, T> work)
        {
            if (work == null)
            {
                throw new ArgumentNullException(nameof(work));
            }
            using (Lease(modelOptions, out YoloOnnxDetector detector))
            {
                return work(detector);
            }
        }

        /// <summary>预创建模型池（应用启动或切换模型时可提前加载，避免首个请求等待模型初始化）。</summary>
        public void WarmUp(DetectionOptions modelOptions)
        {
            using (Lease(modelOptions, out _)) { }
        }

        private ModelPool GetPool(DetectionOptions options)
        {
            string key = BuildKey(options);
            List<ModelPool> stale = null;
            lock (_gate)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(VisionInferencePool));
                }
                if (!_pools.TryGetValue(key, out ModelPool existing))
                {
                    existing = new ModelPool(key, options);
                    _pools[key] = existing;
                    logger.Info($"VisionInferencePool 创建模型池: {key} sessions={existing.Capacity}");
                }
                // 机会性回收：顺带清理长期闲置且完全空闲的其它模型池（运行中切换模型配置的场景）
                if (_pools.Count > 1)
                {
                    long now = Environment.TickCount64;
                    foreach (var pair in _pools)
                    {
                        if (pair.Key == key)
                        {
                            continue;
                        }
                        if (now - pair.Value.LastUsedTick >= IdleTimeoutMs && pair.Value.IsIdle)
                        {
                            if (stale == null)
                            {
                                stale = new List<ModelPool>();
                            }
                            stale.Add(pair.Value);
                        }
                    }
                    if (stale != null)
                    {
                        foreach (ModelPool pool in stale)
                        {
                            _pools.Remove(pool.Key);
                        }
                    }
                }
            }
            if (stale != null)
            {
                foreach (ModelPool pool in stale)
                {
                    logger.Info($"VisionInferencePool 回收闲置模型池: {pool.Key}");
                    pool.Dispose();
                }
            }
            return _pools[key];
        }

        private static string BuildKey(DetectionOptions options)
        {
            string model = options.ModelPath;
            if (string.IsNullOrWhiteSpace(model))
            {
                model = Path.Combine(AppContext.BaseDirectory, "Models", "yolov8n.onnx");
            }
            model = Path.GetFullPath(model);
            int inputSize = options.InputSize > 0 ? options.InputSize : YoloOnnxDetector.DefaultInputSize;
            return model + "|" + inputSize + "|t" + options.ThreadCount + "|" + (options.UseGpu ? "gpu" : "cpu");
        }

        public void Dispose()
        {
            List<ModelPool> pools;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }
                _disposed = true;
                pools = new List<ModelPool>(_pools.Values);
                _pools.Clear();
            }
            foreach (ModelPool pool in pools)
            {
                pool.Dispose();
            }
        }

        /// <summary>单个模型池：固定数量检测器 + 信号量闸门；记录最近借用时间与空闲状态供回收。</summary>
        private sealed class ModelPool : IDisposable
        {
            private readonly string _key;
            private readonly SemaphoreSlim _gate;
            private readonly ConcurrentBag<YoloOnnxDetector> _detectors = new ConcurrentBag<YoloOnnxDetector>();
            private readonly List<YoloOnnxDetector> _all = new List<YoloOnnxDetector>();
            private long _lastUsedTick;
            private bool _disposed;

            public string Key => _key;
            public int Capacity { get; }

            /// <summary>最近一次借用时间（毫秒时间戳）。</summary>
            public long LastUsedTick => Interlocked.Read(ref _lastUsedTick);

            /// <summary>是否完全空闲（无在途借用）。</summary>
            public bool IsIdle => _gate.CurrentCount == Capacity;

            public ModelPool(string key, DetectionOptions options)
            {
                _key = key;
                Capacity = Math.Max(1, Math.Min(4, options.SessionCount));
                _gate = new SemaphoreSlim(Capacity, Capacity);
                try
                {
                    for (int i = 0; i < Capacity; i++)
                    {
                        var detector = new YoloOnnxDetector(options);
                        _all.Add(detector);
                        _detectors.Add(detector);
                    }
                }
                catch
                {
                    foreach (YoloOnnxDetector detector in _all)
                    {
                        try { detector.Dispose(); } catch { }
                    }
                    _gate.Dispose();
                    throw;
                }
                Interlocked.Exchange(ref _lastUsedTick, Environment.TickCount64);
            }

            public IDisposable Lease(out YoloOnnxDetector detector)
            {
                _gate.Wait();
                Interlocked.Exchange(ref _lastUsedTick, Environment.TickCount64);
                if (_disposed || !_detectors.TryTake(out detector))
                {
                    _gate.Release();
                    throw new ObjectDisposedException("VisionInferencePool.ModelPool");
                }
                return new DetectorLease(this, detector);
            }

            private void Return(YoloOnnxDetector detector)
            {
                if (detector != null)
                {
                    _detectors.Add(detector);
                }
                _gate.Release();
            }

            public void Dispose()
            {
                lock (_all)
                {
                    if (_disposed)
                    {
                        return;
                    }
                    _disposed = true;
                }
                // 等待所有在途调用归还，避免释放仍在推理的 Session
                for (int i = 0; i < Capacity; i++)
                {
                    _gate.Wait();
                }
                foreach (YoloOnnxDetector detector in _all)
                {
                    try { detector.Dispose(); } catch { }
                }
                _all.Clear();
                _gate.Dispose();
            }

            private sealed class DetectorLease : IDisposable
            {
                private ModelPool _owner;
                private YoloOnnxDetector _detector;

                public DetectorLease(ModelPool owner, YoloOnnxDetector detector)
                {
                    _owner = owner;
                    _detector = detector;
                }

                public void Dispose()
                {
                    ModelPool owner = Interlocked.Exchange(ref _owner, null);
                    if (owner == null)
                    {
                        return;
                    }
                    YoloOnnxDetector detector = Interlocked.Exchange(ref _detector, null);
                    owner.Return(detector);
                }
            }
        }
    }
}
