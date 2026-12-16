using L2Cache.Abstractions;
using L2Cache.Abstractions.Policies;
using L2Cache.Configuration;
using L2Cache.Core;
using L2Cache.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace L2Cache.Tests.Unit.Core;

/// <summary>
/// 服务注册行为测试：同类型多区域 Keyed 解析、区域级策略优先、配置只求值一次、后台刷新跟踪与失败退避
/// </summary>
public class ServiceCollectionExtensionsTests
{
    [Test]
    public async Task AddCache_SameKeyValueTypes_ShouldResolvePerRegionClient()
    {
        var services = new ServiceCollection();
        var builder = services.AddL2Cache(o =>
        {
            o.UseLocalCache = true;
            o.UseRedis = false;
        });

        builder.AddCache<int, string>("region-a").WithLoader(_ => new PrefixLoader("a"));
        builder.AddCache<int, string>("region-b").WithLoader(_ => new PrefixLoader("b"));

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var clientA = scope.ServiceProvider.GetRequiredKeyedService<ICacheClient<int, string>>("region-a");
        var clientB = scope.ServiceProvider.GetRequiredKeyedService<ICacheClient<int, string>>("region-b");
        var defaultClient = scope.ServiceProvider.GetRequiredService<ICacheClient<int, string>>();

        await Assert.That(await clientA.GetOrLoadAsync(1)).IsEqualTo("a-1");
        await Assert.That(await clientB.GetOrLoadAsync(1)).IsEqualTo("b-1");
        await Assert.That(clientA.CacheName).IsEqualTo("region-a");
        await Assert.That(clientB.CacheName).IsEqualTo("region-b");
        await Assert.That(defaultClient.CacheName).IsEqualTo("region-b");
    }

    [Test]
    public async Task AddCache_ShouldPreferRegionKeyedPolicies()
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IKeyBuilder<int>>("region-a", new ConstantKeyBuilder());

        var builder = services.AddL2Cache(o =>
        {
            o.UseLocalCache = true;
            o.UseRedis = false;
        });
        builder.AddCache<int, string>("region-a");
        builder.AddCache<int, string>("region-b");

        using var provider = services.BuildServiceProvider();
        var descriptorA = provider.GetRequiredKeyedService<CacheDescriptor<int, string>>("region-a");
        var descriptorB = provider.GetRequiredKeyedService<CacheDescriptor<int, string>>("region-b");

        await Assert.That(descriptorA.KeyBuilder is ConstantKeyBuilder).IsTrue();
        await Assert.That(descriptorA.BuildFullKey(42)).IsEqualTo("region-a:const");
        await Assert.That(descriptorB.KeyBuilder is DefaultKeyBuilder<int>).IsTrue();
        await Assert.That(descriptorB.BuildFullKey(42)).IsEqualTo("region-b:42");
    }

    [Test]
    public async Task AddL2Cache_ShouldEvaluateConfigureOnceAndShareOptionsInstance()
    {
        var calls = 0;
        var services = new ServiceCollection();
        services.AddL2Cache(o =>
        {
            calls++;
            o.UseLocalCache = true;
            o.UseRedis = false;
        });

        using var provider = services.BuildServiceProvider();
        var direct = provider.GetRequiredService<L2CacheOptions>();
        var viaOptions = provider.GetRequiredService<IOptions<L2CacheOptions>>().Value;

        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(ReferenceEquals(direct, viaOptions)).IsTrue();
        await Assert.That(direct.UseLocalCache).IsTrue();
    }

    [Test]
    public async Task BackgroundRefresh_ShouldTrackLoadedKeysAndBackoffOnFailure()
    {
        var loader = new FlakyLoader();
        var services = new ServiceCollection();
        var builder = services.AddL2Cache(o =>
        {
            o.UseLocalCache = true;
            o.UseRedis = false;
        });

        builder.AddCache<int, string>("bg")
            .WithLoader(_ => loader)
            .WithBackgroundRefresh(o => o.Interval = TimeSpan.FromMilliseconds(50));

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<ICacheClient<int, string>>();
        var refreshable = scope.ServiceProvider.GetRequiredService<ICacheRefreshable<int>>();

        // 首次回源写入 L1 后应登记到后台刷新跟踪器
        await client.GetOrLoadAsync(1);
        var tracker = provider.GetRequiredService<CacheKeyTracker<int, string>>();
        await Assert.That(tracker.GetDueKeys()).IsEmpty();

        await Task.Delay(150);
        await Assert.That(tracker.GetDueKeys().ToList()).IsEquivalentTo([1]);

        // 刷新失败后应推进下次刷新时间，不再处于到期状态（避免每个 100ms 轮询周期重试）
        loader.ThrowOnLoad = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => refreshable.RefreshKeyAsync(1));
        await Assert.That(tracker.GetDueKeys()).IsEmpty();
    }

    private sealed class PrefixLoader(string prefix) : ILoader<int, string>
    {
        public Task<string?> LoadAsync(int key, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>($"{prefix}-{key}");

        public Task<Dictionary<int, string>> LoadManyAsync(IReadOnlyList<int> keys, CancellationToken cancellationToken = default)
            => Task.FromResult(keys.ToDictionary(k => k, k => $"{prefix}-{k}"));
    }

    private sealed class FlakyLoader : ILoader<int, string>
    {
        public bool ThrowOnLoad { get; set; }

        public Task<string?> LoadAsync(int key, CancellationToken cancellationToken = default)
            => ThrowOnLoad
                ? throw new InvalidOperationException("source down")
                : Task.FromResult<string?>($"v-{key}");

        public Task<Dictionary<int, string>> LoadManyAsync(IReadOnlyList<int> keys, CancellationToken cancellationToken = default)
            => Task.FromResult(keys.ToDictionary(k => k, k => $"v-{k}"));
    }

    private sealed class ConstantKeyBuilder : IKeyBuilder<int>
    {
        public string Build(int key) => "const";
    }
}
