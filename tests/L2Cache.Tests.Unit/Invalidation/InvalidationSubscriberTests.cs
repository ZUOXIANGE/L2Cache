using L2Cache.Abstractions.Invalidation;
using L2Cache.Abstractions.Stores;
using L2Cache.Internal;
using L2Cache.Invalidation;
using Microsoft.Extensions.Logging.Abstractions;

namespace L2Cache.Tests.Unit.Invalidation;

/// <summary>
/// 失效订阅服务测试：自身消息过滤、跨节点消息（含更低版本号）仍生效、批量 Key、订阅失败重试
/// </summary>
public class InvalidationSubscriberTests
{
    private static InvalidationSubscriber CreateSubscriber(
        FakeL1Store l1,
        CacheNodeIdentity identity,
        ICacheInvalidationBus? bus = null,
        TimeSpan? retryDelay = null)
        => new(bus ?? new DummyBus(), l1, identity, NullLogger<InvalidationSubscriber>.Instance, retryDelay ?? TimeSpan.FromMilliseconds(10));

    [Test]
    public async Task HandleAsync_WhenSourceIsSelf_ShouldIgnoreMessage()
    {
        var l1 = new FakeL1Store();
        l1.Set("users:1");
        var identity = new CacheNodeIdentity();
        var subscriber = CreateSubscriber(l1, identity);

        await subscriber.HandleAsync(new InvalidationMessage("users", "1", 1) { SourceId = identity.Id });

        await Assert.That(l1.Exists("users:1")).IsTrue();
    }

    [Test]
    public async Task HandleAsync_WhenFromOtherNode_ShouldRemoveL1Entry()
    {
        var l1 = new FakeL1Store();
        l1.Set("users:1");
        var subscriber = CreateSubscriber(l1, new CacheNodeIdentity());

        await subscriber.HandleAsync(new InvalidationMessage("users", "1", 1) { SourceId = "other-node" });

        await Assert.That(l1.Exists("users:1")).IsFalse();
    }

    [Test]
    public async Task HandleAsync_ShouldNotDropLowerVersionFromOtherNode()
    {
        var l1 = new FakeL1Store();
        l1.Set("users:1");
        l1.Set("users:2");
        var subscriber = CreateSubscriber(l1, new CacheNodeIdentity());

        // 先收到 A 节点的超大版本号消息，再收到 B 节点的低版本号消息（各节点独立计数、不可比较）
        await subscriber.HandleAsync(new InvalidationMessage("users", "1", long.MaxValue) { SourceId = "node-a" });
        l1.Set("users:2");
        await subscriber.HandleAsync(new InvalidationMessage("users", "2", 1) { SourceId = "node-b" });

        await Assert.That(l1.Exists("users:2")).IsFalse();
    }

    [Test]
    public async Task HandleAsync_WithBatchKeys_ShouldRemoveAllEntries()
    {
        var l1 = new FakeL1Store();
        l1.Set("users:1");
        l1.Set("users:2");
        var subscriber = CreateSubscriber(l1, new CacheNodeIdentity());

        await subscriber.HandleAsync(new InvalidationMessage("users", string.Empty, 1)
        {
            SourceId = "other-node",
            Keys = ["1", "2"]
        });

        await Assert.That(l1.Exists("users:1")).IsFalse();
        await Assert.That(l1.Exists("users:2")).IsFalse();
    }

    [Test]
    public async Task ExecuteAsync_WhenSubscribeFails_ShouldRetryUntilSuccess()
    {
        var bus = new FlakyBus(failuresBeforeSuccess: 2);
        var subscriber = CreateSubscriber(new FakeL1Store(), new CacheNodeIdentity(), bus, TimeSpan.FromMilliseconds(10));

        await subscriber.StartAsync(CancellationToken.None);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (bus.SubscribeCalls < 3 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        await subscriber.StopAsync(CancellationToken.None);

        await Assert.That(bus.SubscribeCalls).IsGreaterThanOrEqualTo(3);
    }

    private sealed class DummyBus : ICacheInvalidationBus
    {
        public Task PublishAsync(InvalidationMessage message, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<bool> SubscribeAsync(Func<InvalidationMessage, Task> handler, CancellationToken cancellationToken = default)
            => Task.FromResult(true);
    }

    private sealed class FlakyBus(int failuresBeforeSuccess) : ICacheInvalidationBus
    {
        private int _subscribeCalls;

        public int SubscribeCalls => Volatile.Read(ref _subscribeCalls);

        public Task PublishAsync(InvalidationMessage message, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<bool> SubscribeAsync(Func<InvalidationMessage, Task> handler, CancellationToken cancellationToken = default)
            => Task.FromResult(Interlocked.Increment(ref _subscribeCalls) > failuresBeforeSuccess);
    }

    private sealed class FakeL1Store : IL1CacheStore
    {
        private readonly HashSet<string> _keys = new(StringComparer.Ordinal);

        public void Set(string key) => _keys.Add(key);

        public L1Entry GetValue(string key)
            => _keys.Contains(key) ? new L1Entry(true, false, key) : L1Entry.NotFound;

        public void SetValue(string key, object? value, TimeSpan? ttl) => _keys.Add(key);

        public void Remove(string key) => _keys.Remove(key);

        public bool Exists(string key) => _keys.Contains(key);
    }
}
