namespace L2Cache.Internal;

/// <summary>
/// 节点标识（每个 DI 容器一份）：写入失效消息的 <c>SourceId</c>，
/// 订阅端据此忽略本节点自己发布的消息，避免"写完 L1 立刻被自己的失效消息清掉"。
/// </summary>
public sealed class CacheNodeIdentity
{
    /// <summary>节点唯一标识（32 位十六进制 GUID）。</summary>
    public string Id { get; } = Guid.NewGuid().ToString("N");
}
