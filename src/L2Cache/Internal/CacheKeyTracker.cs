using System.Collections.Concurrent;

namespace L2Cache.Internal;

/// <summary>
/// 后台刷新活跃 Key 跟踪器：记录每个 Key 的刷新间隔与下次刷新时间。
/// <para>
/// 下次刷新时间以 UTC ticks 存储并通过 <see cref="Volatile"/> 读写，避免 16 字节
/// <see cref="DateTimeOffset"/> 结构体无同步写入时的撕裂读；同一 Key 重复 <see cref="Track"/>
/// 且间隔未变时不重置下次刷新时间，避免每次 L2 命中都写字典。
/// </para>
/// </summary>
public class CacheKeyTracker<TKey, TValue> where TKey : notnull
{
    private sealed class RefreshEntry
    {
        private long _intervalTicks;
        private long _nextRefreshTicks;

        public RefreshEntry(long intervalTicks, long nextRefreshTicks)
        {
            _intervalTicks = intervalTicks;
            _nextRefreshTicks = nextRefreshTicks;
        }

        public long IntervalTicks => Volatile.Read(ref _intervalTicks);

        public long NextRefreshTicks => Volatile.Read(ref _nextRefreshTicks);

        public void Reset(long intervalTicks, long nextRefreshTicks)
        {
            Volatile.Write(ref _intervalTicks, intervalTicks);
            Volatile.Write(ref _nextRefreshTicks, nextRefreshTicks);
        }

        public void UpdateNextRefresh(long nextRefreshTicks) => Volatile.Write(ref _nextRefreshTicks, nextRefreshTicks);
    }

    private readonly ConcurrentDictionary<TKey, RefreshEntry> _entries = new();
    private volatile bool _isEnabled;

    public bool IsEnabled
    {
        get => _isEnabled;
        set => _isEnabled = value;
    }

    public void Track(TKey key, TimeSpan interval)
    {
        if (!_isEnabled)
        {
            return;
        }

        var intervalTicks = interval.Ticks;
        var nextRefreshTicks = DateTime.UtcNow.Ticks + intervalTicks;

        if (_entries.TryGetValue(key, out var existing))
        {
            // 已跟踪且间隔未变：保留原定刷新时间，不重置计划（Track 在每次 L2 命中回填时都会被调用）
            if (existing.IntervalTicks == intervalTicks)
            {
                return;
            }

            existing.Reset(intervalTicks, nextRefreshTicks);
            return;
        }

        _entries.TryAdd(key, new RefreshEntry(intervalTicks, nextRefreshTicks));
    }

    public void Untrack(TKey key) => _entries.TryRemove(key, out _);

    /// <summary>
    /// 获取需要刷新的Key
    /// </summary>
    public IEnumerable<TKey> GetDueKeys()
    {
        var nowTicks = DateTime.UtcNow.Ticks;
        var dueKeys = new List<TKey>();

        foreach (var kvp in _entries)
        {
            if (kvp.Value.NextRefreshTicks <= nowTicks)
            {
                dueKeys.Add(kvp.Key);
            }
        }

        return dueKeys;
    }

    /// <summary>
    /// 更新Key的下一次刷新时间
    /// </summary>
    public void UpdateNextRefresh(TKey key)
    {
        if (_entries.TryGetValue(key, out var entry))
        {
            entry.UpdateNextRefresh(DateTime.UtcNow.Ticks + entry.IntervalTicks);
        }
    }
}
