namespace Mahjong.Session.Network.Discovery;

/// <summary>
/// 发现报文的长度上界：接收缓冲取 <see cref="MaxDatagramBytes"/>，合法应答不超过 <see cref="MaxResponseBytes"/>。
/// 两个值只用于分配缓冲与整帧丢弃判定，不参与字段编码。
/// </summary>
public static class DiscoveryLimits
{
    /// <summary>单个 UDP 数据报的接收缓冲上界（字节）；更长的数据报被截断后按长度不符丢弃。</summary>
    public const int MaxDatagramBytes = 1024;

    /// <summary>
    /// 应答的最长字节数：固定段 9（MJDP 4 + 版本 1 + nonce 4）+ 房间名 1+255 + 房主名 1+255 + roomCode 6 + players 1 + maxPlayers 1 + gamePort 2 + protocolVersion 2 + rulesVersion 2 + contentHash 32 + roomId 16 + tickRate 1 + flags 1 = 585。
    /// </summary>
    public const int MaxResponseBytes = 585;
}
