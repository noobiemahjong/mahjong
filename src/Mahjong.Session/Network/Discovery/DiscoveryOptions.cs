namespace Mahjong.Session.Network.Discovery;

/// <summary>
/// 发现客户端的配置：发现端口、是否探测回环、以及时间源。
/// 记录不可变；时间一律经 <see cref="TimeProvider"/> 读取，不读墙钟。
/// </summary>
public sealed record DiscoveryOptions
{
    /// <summary>发现端口默认值的唯一定义处；公开面以 *const* 复用它，不另写数值。</summary>
    internal const int DefaultDiscoveryPort = 47777;

    /// <summary>UDP 发现端口；同一台机器跑多个房间时必须各不相同。</summary>
    public int DiscoveryPort { get; init; } = DefaultDiscoveryPort;

    /// <summary>是否同时向 127.0.0.1 单播探测；仅同机测试与手动 IP 路径使用。</summary>
    public bool ProbeLoopback { get; init; }

    /// <summary>时间源：轮次间隔与行的时间戳都取它，默认 <see cref="TimeProvider.System"/>。</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}
