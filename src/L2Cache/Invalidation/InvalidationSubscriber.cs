using L2Cache.Abstractions.Invalidation;
using L2Cache.Abstractions.Stores;
using L2Cache.Internal;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace L2Cache.Invalidation;

/// <summary>
/// 失效消息订阅服务（进程单例）。
/// <para>
/// 启动时订阅失效总线；收到消息后按区域清除本节点 L1 缓存。
/// 忽略本节点自己发布的消息（<see cref="InvalidationMessage.SourceId"/>），避免写入 L1 后又被自身失效清掉。
/// 失效处理（移除 L1）本身幂等，因此不做跨节点版本比较——各节点版本号独立计数、不可比较，
/// 比较反而会误丢其他节点发来的合法失效消息。
/// </para>
/// <para>订阅失败（如启动时 Redis 不可用）时按指数退避持续重试，而不是永久放弃。</para>
/// </summary>
internal sealed class InvalidationSubscriber : BackgroundService
{
    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);

    private readonly ICacheInvalidationBus _bus;
    private readonly IL1CacheStore _l1;
    private readonly CacheNodeIdentity _nodeIdentity;
    private readonly ILogger _logger;
    private readonly TimeSpan _initialRetryDelay;

    public InvalidationSubscriber(
        ICacheInvalidationBus bus,
        IL1CacheStore l1,
        CacheNodeIdentity nodeIdentity,
        ILogger<InvalidationSubscriber> logger)
        : this(bus, l1, nodeIdentity, logger, InitialRetryDelay)
    {
    }

    internal InvalidationSubscriber(
        ICacheInvalidationBus bus,
        IL1CacheStore l1,
        CacheNodeIdentity nodeIdentity,
        ILogger<InvalidationSubscriber> logger,
        TimeSpan initialRetryDelay)
    {
        _bus = bus;
        _l1 = l1;
        _nodeIdentity = nodeIdentity;
        _logger = logger;
        _initialRetryDelay = initialRetryDelay;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var retryDelay = _initialRetryDelay;
        while (!stoppingToken.IsCancellationRequested)
        {
            var subscribed = await _bus.SubscribeAsync(HandleAsync, stoppingToken).ConfigureAwait(false);
            if (subscribed)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 正常关闭
                }

                return;
            }

            _logger.LogWarning(
                "缓存失效订阅未生效，{RetryDelay} 后重试；当前 L1 一致性依赖 MaxL1Ttl 兜底过期。",
                retryDelay);

            try
            {
                await Task.Delay(retryDelay, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            retryDelay = TimeSpan.FromTicks(Math.Min(retryDelay.Ticks * 2, MaxRetryDelay.Ticks));
        }
    }

    internal Task HandleAsync(InvalidationMessage message)
    {
        // 忽略自身发布的消息：本节点写入 L1 时已经是最新值，不需要再清掉
        if (string.Equals(message.SourceId, _nodeIdentity.Id, StringComparison.Ordinal))
        {
            return Task.CompletedTask;
        }

        if (message.Keys is { Length: > 0 } keys)
        {
            foreach (var key in keys)
            {
                if (!string.IsNullOrEmpty(key))
                {
                    _l1.Remove($"{message.CacheName}:{key}");
                }
            }

            return Task.CompletedTask;
        }

        if (string.IsNullOrEmpty(message.Key))
        {
            return Task.CompletedTask;
        }

        _l1.Remove($"{message.CacheName}:{message.Key}");
        return Task.CompletedTask;
    }
}
