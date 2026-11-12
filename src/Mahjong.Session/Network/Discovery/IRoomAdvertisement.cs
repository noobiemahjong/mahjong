namespace Mahjong.Session.Network.Discovery;

/// <summary>
/// 一个房间对外公布的发现面：应答的全部字段由承载进程提供，发现层只读。
/// 一次应答内会多次读取，实现应返回同一时刻的稳定快照。
/// </summary>
public interface IRoomAdvertisement
{
    /// <summary>
    /// 房间身份的 16 字节原始值：房间实例创建时由随机数生成器产生，整个房间生命周期内不变；不透明、不展示，不要求非全 0。
    /// 写入应答要求恰好 16 字节，长度不符时抛 <see cref="ArgumentException"/>。
    /// </summary>
    ReadOnlyMemory<byte> RoomId { get; }

    /// <summary>房间码：空串表示单房（应答写 6 个 0）；非空时是 6 个 0x20-0x7E 的可见 ASCII 字符。</summary>
    string RoomCode { get; }

    /// <summary>房间名：UTF-8 编码后不超过 255 字节。</summary>
    string RoomName { get; }

    /// <summary>房主名：UTF-8 编码后不超过 255 字节。</summary>
    string HostName { get; }

    /// <summary>已加入的玩家数；不得超过 <see cref="MaxPlayers"/>。</summary>
    byte Players { get; }

    /// <summary>座位数上限。</summary>
    byte MaxPlayers { get; }

    /// <summary>对局用的 TCP 端口，客户端据此连接。</summary>
    ushort GamePort { get; }

    /// <summary>协议版本，取 <c>Mahjong.Core.Protocol.ProtocolVersion.Value</c>。</summary>
    ushort ProtocolVersion { get; }

    /// <summary>规则版本，取 <c>Mahjong.Core.Protocol.RulesVersion.Value</c>。</summary>
    ushort RulesVersion { get; }

    /// <summary>内容哈希的原始 32 字节，取 <c>ContentCatalog.ContentHash</c>；版本门控按字节比较。</summary>
    ReadOnlyMemory<byte> ContentHash { get; }

    /// <summary>逻辑 tick 率，取 <c>SessionConfig.TickRate</c>；写入应答时要求 1-255。</summary>
    byte TickRate { get; }

    /// <summary>房间是否设了密码；只影响列表提示，不参与版本门控。</summary>
    bool HasPassword { get; }

    /// <summary>房间是否在对局中；只影响列表提示，不参与版本门控。</summary>
    bool IsPlaying { get; }
}
