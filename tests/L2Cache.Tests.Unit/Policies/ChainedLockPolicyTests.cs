using L2Cache.Abstractions.Policies;
using L2Cache.Policies;

namespace L2Cache.Tests.Unit.Policies;

/// <summary>
/// 组合锁策略测试：分布式锁降级时仍保持内存锁
/// </summary>
public class ChainedLockPolicyTests
{
    [Test]
    public async Task AcquireAsync_WhenSecondLevelDegrades_ShouldKeepMemoryLockHeld()
    {
        var chained = new ChainedLockPolicy(
            new MemoryLockPolicy(TimeSpan.FromMilliseconds(150)),
            new AlwaysDegradedLockPolicy());

        var first = await chained.AcquireAsync("users:1");
        await Assert.That(first).IsNotNull();
        await Assert.That(first!.Acquired).IsTrue();

        // 第一级内存锁仍被持有：同 Key 再次获取应等待超时并降级
        var second = await chained.AcquireAsync("users:1");
        await Assert.That(second).IsNotNull();
        await Assert.That(second!.Acquired).IsFalse();
        await second.DisposeAsync();

        await first.DisposeAsync();

        var third = await chained.AcquireAsync("users:1");
        await Assert.That(third!.Acquired).IsTrue();
        await third.DisposeAsync();
    }

    private sealed class AlwaysDegradedLockPolicy : ILockPolicy
    {
        public ValueTask<ICacheLockHandle?> AcquireAsync(string resourceKey, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<ICacheLockHandle?>(new DegradedHandle());

        private sealed class DegradedHandle : ICacheLockHandle
        {
            public bool Acquired => false;

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
