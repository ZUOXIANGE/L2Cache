namespace L2Cache.Configuration;

/// <summary>
/// L2Cache 全局配置选项。
/// <para>区域级配置（TTL、锁、空值策略等）请使用 <see cref="CacheRegionOptions"/>，通过
/// <c>AddL2Cache(...).AddCache&lt;TKey,TValue&gt;(name, configure)</c> 设置。</para>
/// </summary>
public class L2CacheOptions
{
    /// <summary>
    /// 是否启用本地缓存（L1）。
    /// </summary>
    public bool UseLocalCache { get; set; } = true;

    /// <summary>
    /// 是否启用 Redis 缓存（L2）。
    /// </summary>
    public bool UseRedis { get; set; }

    /// <summary>
    /// Redis 连接配置。
    /// </summary>
    public RedisCacheOptions Redis { get; set; } = new();

    /// <summary>
    /// 失效消息频道的名称前缀（频道完整名为 "{Prefix}:{CacheName}"）。
    /// </summary>
    public string InvalidationChannelPrefix { get; set; } = "l2cache:sync";

    /// <summary>
    /// 后台刷新的全局默认配置（区域可通过 <c>WithBackgroundRefresh</c> 覆盖）。
    /// </summary>
    public BackgroundRefreshOptions BackgroundRefresh { get; set; } = new();

    /// <summary>
    /// 遥测配置。
    /// </summary>
    public L2Cache.Abstractions.Telemetry.TelemetryOptions Telemetry { get; set; } = new();

    /// <summary>
    /// Redis 连接配置。
    /// </summary>
    public class RedisCacheOptions
    {
        /// <summary>连接字符串。</summary>
        public string ConnectionString { get; set; } = "localhost:6379";

        /// <summary>数据库索引。</summary>
        public int Database { get; set; }

        /// <summary>
        /// 初始连接失败时是否直接抛出异常。默认 false（与缓存"容忍连接故障、降级为纯内存"的定位一致）：
        /// 启动时 Redis 不可用不会让应用启动失败，连接由 StackExchange.Redis 在后台自动重连。
        /// </summary>
        public bool AbortOnConnectFail { get; set; }
    }
}

/// <summary>
/// 后台刷新配置。
/// </summary>
public class BackgroundRefreshOptions
{
    /// <summary>是否启用后台刷新。</summary>
    public bool Enabled { get; set; }

    /// <summary>默认刷新间隔（可被 ICacheRefreshPolicy 按Key 覆盖）。</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(1);
}
