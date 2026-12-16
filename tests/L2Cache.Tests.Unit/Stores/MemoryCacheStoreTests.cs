using L2Cache.Stores;
using Microsoft.Extensions.Caching.Memory;

namespace L2Cache.Tests.Unit.Stores;

/// <summary>
/// MemoryCacheStore 测试：非正 TTL 不应抛异常（L2 剩余 TTL 耗尽时可能传入 0）
/// </summary>
public class MemoryCacheStoreTests
{
    [Test]
    public async Task SetValue_WithNonPositiveTtl_ShouldNotThrowAndShouldRemoveEntry()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var store = new MemoryCacheStore(cache);

        store.SetValue("users:1", "old", TimeSpan.FromMinutes(1));
        await Assert.That(store.Exists("users:1")).IsTrue();

        store.SetValue("users:1", "new", TimeSpan.Zero);

        await Assert.That(store.Exists("users:1")).IsFalse();
    }
}
