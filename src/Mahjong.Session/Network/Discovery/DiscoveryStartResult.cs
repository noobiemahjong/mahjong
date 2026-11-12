namespace Mahjong.Session.Network.Discovery;

/// <summary>发现服务的启动结果：是否开始监听，以及失败时的分类。</summary>
/// <param name="Started">为 true 表示已开始收发应答；为 false 表示未监听。</param>
/// <param name="Error">失败分类；<paramref name="Started"/> 为 true 时是 <see cref="DiscoveryStartError.None"/>。</param>
public readonly record struct DiscoveryStartResult(bool Started, DiscoveryStartError Error);
