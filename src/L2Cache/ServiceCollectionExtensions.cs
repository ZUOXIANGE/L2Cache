using L2Cache.Abstractions;
using L2Cache.Abstractions.Invalidation;
using L2Cache.Abstractions.Policies;
using L2Cache.Abstractions.Stores;
using L2Cache.Abstractions.Telemetry;
using L2Cache.Background;
using L2Cache.Configuration;
using L2Cache.Core;
using L2Cache.Internal;
using L2Cache.Invalidation;
using L2Cache.Stores;
using L2Cache.Telemetry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

// ReSharper disable once CheckNamespace
namespace L2Cache;

/// <summary>
/// L2Cache 构建器：提供流式注册缓存区域的 API。
/// </summary>
public interface IL2CacheBuilder
{
    /// <summary>服务集合。</summary>
    IServiceCollection Services { get; }

    /// <summary>
    /// 注册一个缓存区域。
    /// </summary>
    /// <typeparam name="TKey">业务 Key 类型。</typeparam>
    /// <typeparam name="TValue">缓存值类型。</typeparam>
    /// <param name="cacheName">区域名称（Redis Key 前缀与失效频道后缀）。</param>
    /// <param name="configure">区域配置（TTL、锁、空值策略等）。</param>
    /// <returns>区域构建器，可继续配置 Loader 与后台刷新。</returns>
    IL2CacheRegionBuilder<TKey, TValue> AddCache<TKey, TValue>(string cacheName, Action<CacheRegionOptions>? configure = null) where TKey : notnull;
}

/// <summary>
/// 缓存区域构建器：为该区域配置回源加载器与后台刷新。
/// </summary>
public interface IL2CacheRegionBuilder<TKey, TValue> where TKey : notnull
{
    /// <summary>服务集合。</summary>
    IServiceCollection Services { get; }

    /// <summary>注册回源加载器类型（从 DI 解析，可注入 Scoped 依赖如 DbContext 仓储）。</summary>
    IL2CacheRegionBuilder<TKey, TValue> WithLoader<TLoader>() where TLoader : class, ILoader<TKey, TValue>;

    /// <summary>通过工厂注册回源加载器。</summary>
    IL2CacheRegionBuilder<TKey, TValue> WithLoader(Func<IServiceProvider, ILoader<TKey, TValue>> loaderFactory);

    /// <summary>
    /// 启用后台刷新：L1 中活跃的 Key 将按配置间隔自动刷新（优先采用 L2 最新值，否则回源）。
    /// </summary>
    /// <param name="configure">覆盖区域的后台刷新配置（间隔等）。</param>
    IL2CacheRegionBuilder<TKey, TValue> WithBackgroundRefresh(Action<BackgroundRefreshOptions>? configure = null);
}

/// <summary>
/// L2Cache 服务注册扩展。
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// 注册 L2Cache 核心服务，并返回构建器以继续注册缓存区域。
    /// </summary>
    /// <param name="services">服务集合。</param>
    /// <param name="configure">全局配置（是否启用 L1/L2、Redis 连接等）。</param>
    public static IL2CacheBuilder AddL2Cache(this IServiceCollection services, Action<L2CacheOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        var options = new L2CacheOptions();
        configure(options);

        // 配置只构建一次：同一实例同时注册为 L2CacheOptions 与 IOptions<L2CacheOptions>，
        // 避免 Configure 回调在解析 IOptions/IOptionsMonitor 时再次执行、产生与单例不一致的配置。
        services.AddSingleton(options);
        services.AddSingleton<IOptions<L2CacheOptions>>(Options.Create(options));

        if (options.UseLocalCache)
        {
            services.AddMemoryCache();
            services.TryAddSingleton<IL1CacheStore, MemoryCacheStore>();
        }

        if (options.UseRedis)
        {
            services.AddSingleton<IConnectionMultiplexer>(sp =>
            {
                var config = ConfigurationOptions.Parse(options.Redis.ConnectionString);
                config.AbortOnConnectFail = options.Redis.AbortOnConnectFail;
                return ConnectionMultiplexer.Connect(config);
            });
            services.TryAddSingleton<IL2CacheStore, RedisCacheStore>();
            services.TryAddSingleton<ICacheInvalidationBus, RedisPubSubInvalidationBus>();
        }

        // 遥测：默认 NoOp，可通过 AddL2CacheTelemetry 替换为 DefaultTelemetryProvider
        services.TryAddSingleton(options.Telemetry);
        services.TryAddSingleton<ITelemetryProvider, NoOpTelemetryProvider>();

        services.AddSingleton<CacheOrchestrator>();
        services.TryAddSingleton<CacheNodeIdentity>();

        // 失效订阅（进程单例）：同时启用 L1 与 Redis 时才有跨节点 L1 同步需求
        if (options.UseLocalCache && options.UseRedis)
        {
            services.AddHostedService<InvalidationSubscriber>();
        }

        return new L2CacheBuilder(services, options);
    }
}

/// <summary>L2Cache 构建器实现。</summary>
internal sealed class L2CacheBuilder(IServiceCollection services, L2CacheOptions options) : IL2CacheBuilder
{
    public IServiceCollection Services => services;

    public IL2CacheRegionBuilder<TKey, TValue> AddCache<TKey, TValue>(string cacheName, Action<CacheRegionOptions>? configure = null) where TKey : notnull
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheName);

        var regionOptions = new CacheRegionOptions { CacheName = cacheName };
        configure?.Invoke(regionOptions);

        // 区域描述符（单例）：注册期冻结区域配置与默认策略。
        // 按区域名注册 Keyed 单例，支持同 (TKey,TValue) 的多个区域各自持有描述符与锁；
        // 非 Keyed 注册指向最近一次 AddCache 的区域（兼容单区域同类型用法）。
        services.AddKeyedSingleton<CacheDescriptor<TKey, TValue>>(cacheName, (sp, _) => CacheDescriptor<TKey, TValue>.Create(sp, options, regionOptions));
        services.AddSingleton(sp => sp.GetRequiredKeyedService<CacheDescriptor<TKey, TValue>>(cacheName));

        // 缓存客户端（Scoped）：Loader 可能是 Scoped 服务（如 DbContext 仓储）。
        // Keyed 注册支持同类型多区域并存；非 Keyed 注册保持向后兼容。
        services.AddKeyedScoped<CacheClient<TKey, TValue>>(cacheName, (sp, _) => CreateClient<TKey, TValue>(sp, cacheName));
        services.AddScoped(sp => sp.GetRequiredKeyedService<CacheClient<TKey, TValue>>(cacheName));

        services.AddKeyedScoped<ICacheClient<TKey, TValue>>(cacheName, (sp, _) => sp.GetRequiredKeyedService<CacheClient<TKey, TValue>>(cacheName));
        services.AddScoped<ICacheClient<TKey, TValue>>(sp => sp.GetRequiredKeyedService<CacheClient<TKey, TValue>>(cacheName));

        services.AddKeyedScoped<ICacheRefreshable<TKey>>(cacheName, (sp, _) => sp.GetRequiredKeyedService<CacheClient<TKey, TValue>>(cacheName));
        services.AddScoped<ICacheRefreshable<TKey>>(sp => sp.GetRequiredKeyedService<CacheClient<TKey, TValue>>(cacheName));

        return new L2CacheRegionBuilder<TKey, TValue>(services, regionOptions);
    }

    /// <summary>构建区域客户端：描述符按区域名解析，Loader 与跟踪器优先取区域级 Keyed 注册。</summary>
    private static CacheClient<TKey, TValue> CreateClient<TKey, TValue>(IServiceProvider sp, string cacheName) where TKey : notnull
        => new(
            sp.GetRequiredKeyedService<CacheDescriptor<TKey, TValue>>(cacheName),
            sp.GetRequiredService<CacheOrchestrator>(),
            sp.GetKeyedService<ILoader<TKey, TValue>>(cacheName) ?? sp.GetService<ILoader<TKey, TValue>>(),
            sp.GetKeyedService<CacheKeyTracker<TKey, TValue>>(cacheName) ?? sp.GetService<CacheKeyTracker<TKey, TValue>>());
}

/// <summary>缓存区域构建器实现。</summary>
internal sealed class L2CacheRegionBuilder<TKey, TValue>(IServiceCollection services, CacheRegionOptions regionOptions) : IL2CacheRegionBuilder<TKey, TValue> where TKey : notnull
{
    public IServiceCollection Services => services;

    public IL2CacheRegionBuilder<TKey, TValue> WithLoader<TLoader>() where TLoader : class, ILoader<TKey, TValue>
    {
        // Keyed 注册：同 (TKey,TValue) 的不同区域可各自拥有 Loader；非 Keyed 保留兼容直接解析 ILoader 的代码
        services.AddKeyedScoped<ILoader<TKey, TValue>, TLoader>(regionOptions.CacheName);
        services.AddScoped<ILoader<TKey, TValue>, TLoader>();
        return this;
    }

    public IL2CacheRegionBuilder<TKey, TValue> WithLoader(Func<IServiceProvider, ILoader<TKey, TValue>> loaderFactory)
    {
        services.AddKeyedScoped<ILoader<TKey, TValue>>(regionOptions.CacheName, (sp, _) => loaderFactory(sp));
        services.AddScoped(loaderFactory);
        return this;
    }

    public IL2CacheRegionBuilder<TKey, TValue> WithBackgroundRefresh(Action<BackgroundRefreshOptions>? configure = null)
    {
        var background = regionOptions.BackgroundRefresh;
        background.Enabled = true;
        configure?.Invoke(background);

        // 跟踪器按区域名注册为 Keyed 单例（同类型多区域各自独立跟踪），并保留非 Keyed 兼容注册（指向最后注册的区域）。
        // 刷新策略默认由 CacheDescriptor 内部创建（依赖描述符本身），自定义策略可通过 Keyed/非 Keyed 注册 ICacheRefreshPolicy 覆盖。
        services.AddKeyedSingleton<CacheKeyTracker<TKey, TValue>>(regionOptions.CacheName,
            (_, _) => new CacheKeyTracker<TKey, TValue> { IsEnabled = true });
        services.TryAddSingleton<CacheKeyTracker<TKey, TValue>>(sp => sp.GetRequiredKeyedService<CacheKeyTracker<TKey, TValue>>(regionOptions.CacheName));

        // 每个区域一个刷新后台服务，绑定该区域自己的跟踪器/描述符/刷新策略
        services.AddHostedService<CacheRefreshBackgroundService<TKey, TValue>>(sp =>
        {
            var descriptor = sp.GetRequiredKeyedService<CacheDescriptor<TKey, TValue>>(regionOptions.CacheName);
            return new CacheRefreshBackgroundService<TKey, TValue>(
                sp,
                sp.GetRequiredKeyedService<CacheKeyTracker<TKey, TValue>>(regionOptions.CacheName),
                descriptor,
                descriptor.RefreshPolicy ?? new DefaultCacheRefreshPolicy<TKey, TValue>(descriptor),
                sp.GetRequiredService<ILogger<CacheRefreshBackgroundService<TKey, TValue>>>());
        });

        return this;
    }
}
