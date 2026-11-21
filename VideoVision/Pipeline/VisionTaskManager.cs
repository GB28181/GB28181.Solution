using System;
using System.Collections.Concurrent;
using GB28181.Logger4Net;
using VideoVision.Detection;
using VideoVision.Models;

namespace VideoVision.Pipeline
{
    /// <summary>
    /// 识别任务管理器：按通道（key）维度管理任务，同一通道同时只允许一个任务，防止资源耗尽。
    /// 推理使用进程内共享的有界推理池（VisionInferencePool），多通道复用同一批 Session。
    /// </summary>
    public class VisionTaskManager
    {
        private static readonly ILog logger = LogManager.GetLogger("Vision");
        private readonly ConcurrentDictionary<string, VisionTask> _tasks = new ConcurrentDictionary<string, VisionTask>();
        private readonly VisionInferencePool _pool;

        public VisionTaskManager(VisionInferencePool pool)
        {
            _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        }

        /// <summary>
        /// 启动一个识别任务。
        /// </summary>
        /// <param name="key">通道编码（唯一标识，一个通道一个任务）</param>
        /// <param name="config">任务配置（含媒体流地址）</param>
        /// <returns>false 表示该通道已有任务在运行</returns>
        public bool Start(string key, VisionTaskConfig config)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return false;
            }
            if (_tasks.TryGetValue(key, out var existing))
            {
                if (existing.Status == "running")
                {
                    logger.Warn($"VisionTaskManager.Start: 通道已有任务在运行: {key}");
                    return false;
                }
                // 旧任务已结束（stopped/error）：先移除并释放，允许同通道重新启动
                if (_tasks.TryRemove(key, out var old))
                {
                    try { old.Dispose(); } catch (Exception ex) { logger.Warn($"VisionTaskManager.Start 释放旧任务异常: {ex.Message}"); }
                }
            }

            try
            {
                var task = new VisionTask(key, config, _pool);
                if (!_tasks.TryAdd(key, task))
                {
                    task.Dispose();
                    return false;
                }
                task.Start();
                logger.Info($"VisionTaskManager.Start: key={key} url={config?.Url}");
                return true;
            }
            catch (Exception ex)
            {
                logger.Warn($"VisionTaskManager.Start 异常: key={key} {ex.Message}");
                return false;
            }
        }

        /// <summary>停止任务并释放资源。</summary>
        public bool Stop(string key)
        {
            if (_tasks.TryRemove(key, out var task))
            {
                task.Dispose();
                logger.Info($"VisionTaskManager.Stop: key={key}");
                return true;
            }
            return false;
        }

        /// <summary>获取任务（不存在返回 null）。</summary>
        public VisionTask Get(string key)
        {
            return _tasks.TryGetValue(key, out var task) ? task : null;
        }

        /// <summary>当前运行中的任务数量。</summary>
        public int Count => _tasks.Count;

        /// <summary>停止全部任务（服务关闭时调用）。</summary>
        public void StopAll()
        {
            foreach (var kv in _tasks)
            {
                try
                {
                    kv.Value.Dispose();
                }
                catch (Exception ex)
                {
                    logger.Warn($"VisionTaskManager.StopAll: {kv.Key} {ex.Message}");
                }
            }
            _tasks.Clear();
        }
    }
}
