using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Primitives;

namespace GB28181.Cache
{
    /// <summary>
    /// 进程内统一缓存入口（基于 Microsoft.Extensions.Caching.Memory 的 IMemoryCache）。
    /// <para>特征：单实例专用、多实例不共享；对象直接存托管堆（存引用、不序列化）。</para>
    /// <para>策略：滑动过期（每次访问顺延）/ 绝对过期 / 容量上限（超限按比例驱逐）。</para>
    /// <para>对比裸 ConcurrentDictionary：自带过期与驱逐，解决「只增不减、无过期」的缓存泄漏问题；</para>
    /// <para>IMemoryCache 本身不支持枚举，这里额外维护一个只含 key 的注册表，
    /// 供前缀批量删除（如按设备清理会话）与遍历使用（如会话清扫）。</para>
    /// </summary>
    public static class AppCache
    {
        /// <summary>容量上限：超限时按 CompactionPercentage 比例驱逐条目（安全阀，正常业务不会触发）</summary>
        private const long SizeLimit = 100000;

        private static readonly MemoryCache _cache = new MemoryCache(new MemoryCacheOptions
        {
            SizeLimit = SizeLimit,
            CompactionPercentage = 0.3
        });

        /// <summary>
        /// 键注册表：只记录 key 不存值，供枚举 / 前缀删除；条目被逐出或显式删除时同步摘除。
        /// 必须与 IMemoryCache 一致采用区分大小写的比较（IMemoryCache 键查找默认区分大小写），
        /// 否则同一键大小写变体会导致注册表与缓存失同步（枚举/前缀删除漏条目）。
        /// </summary>
        private static readonly ConcurrentDictionary<string, byte> _keys =
            new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

        /// <summary>分组键：group + ":" + key，业务侧用不同 group 区分各类缓存，避免单实例下的 key 冲突。</summary>
        public static string MakeKey(string group, string key) => group + ":" + key;

        /// <summary>取缓存值；不存在或已过期返回 default。</summary>
        public static T Get<T>(string key) => TryGet<T>(key, out T value) ? value : default;

        /// <summary>尝试取缓存值；不存在或已过期返回 false。</summary>
        public static bool TryGet<T>(string key, out T value)
        {
            if (_cache.TryGetValue(key, out object obj) && obj is T typed)
            {
                value = typed;
                return true;
            }
            value = default;
            return false;
        }

        /// <summary>键是否存在且未过期。</summary>
        public static bool ContainsKey(string key) => _cache.TryGetValue(key, out _);

        /// <summary>写入缓存（滑动过期：每次访问会顺延过期时间）。</summary>
        public static void Set<T>(string key, T value, TimeSpan slidingExpiration)
        {
            SetInternal(key, value, slidingExpiration, null);
        }

        /// <summary>写入缓存（绝对过期；或同时指定滑动 + 绝对上限）。</summary>
        public static void Set<T>(string key, T value, TimeSpan? slidingExpiration = null, TimeSpan? absoluteExpiration = null)
        {
            SetInternal(key, value, slidingExpiration, absoluteExpiration);
        }

        private static void SetInternal<T>(string key, T value, TimeSpan? slidingExpiration, TimeSpan? absoluteExpiration)
        {
            var options = new MemoryCacheEntryOptions
            {
                SlidingExpiration = slidingExpiration,
                AbsoluteExpirationRelativeToNow = absoluteExpiration,
                Size = 1   // 开启 SizeLimit 后每条目必须带 Size
            };
            options.PostEvictionCallbacks.Add(new PostEvictionCallbackRegistration
            {
                EvictionCallback = (k, v, reason, state) =>
                {
                    // 条目被逐出/删除时同步摘除键注册表，保持枚举与实际缓存一致。
                    // 注意：覆盖写时被替换的旧条目，其驱逐回调是延迟触发的，
                    // 此时缓存里可能已有同键的新条目——必须先确认该键已不在缓存中，
                    // 否则会误删刚重新登记的注册表键（缓存有值但注册表缺键）。
                    if (k is string s && !_cache.TryGetValue(s, out _))
                    {
                        _keys.TryRemove(s, out _);
                    }
                }
            });
            _cache.Set(key, value, options);
            _keys[key] = 1;
        }

        /// <summary>删除指定缓存条目；返回是否存在并已删除。</summary>
        public static bool Remove(string key)
        {
            _keys.TryRemove(key, out _);
            bool existed = _cache.TryGetValue(key, out _);
            _cache.Remove(key);
            return existed;
        }

        /// <summary>按前缀批量删除（例如删除某设备全部保活会话：RemoveByPrefix("keepalive:" + deviceId + ",")）。</summary>
        public static void RemoveByPrefix(string keyPrefix)
        {
            foreach (string key in GetKeys(keyPrefix))
            {
                Remove(key);
            }
        }

        /// <summary>已登记的键快照（可按前缀过滤）。IMemoryCache 不支持枚举，这里走注册表。</summary>
        public static IReadOnlyList<string> GetKeys(string keyPrefix = null)
        {
            if (string.IsNullOrEmpty(keyPrefix))
            {
                return _keys.Keys.ToList();
            }
            return _keys.Keys.Where(k => k.StartsWith(keyPrefix, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        /// <summary>
        /// 遍历缓存内容（可按前缀过滤）；已过期/已逐出的条目会被跳过。
        /// IMemoryCache 的过期驱逐是惰性的（物理逐出需后台扫描，约 1 分钟），
        /// 这里在遍历时顺手把已失效的键从注册表摘除，让枚举自愈。
        /// </summary>
        public static IEnumerable<KeyValuePair<string, T>> GetAll<T>(string keyPrefix = null)
        {
            foreach (string key in GetKeys(keyPrefix))
            {
                if (TryGet<T>(key, out T value))
                {
                    yield return new KeyValuePair<string, T>(key, value);
                }
                else
                {
                    _keys.TryRemove(key, out _);
                }
            }
        }

        /// <summary>清空全部缓存。</summary>
        public static void Clear()
        {
            _cache.Clear();
            _keys.Clear();
        }
    }
}
