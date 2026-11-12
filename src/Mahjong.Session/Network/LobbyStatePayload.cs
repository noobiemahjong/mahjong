namespace Mahjong.Session.Network;

/// <summary>大厅态取值（protocol §3 <c>Sync kind 4</c>、T-2 §3）。</summary>
public static class LobbyStates
{
    /// <summary>等待凑桌：成员与 Ready 变化重发大厅态。</summary>
    public const byte Waiting = 0;

    /// <summary>对局进行中：房主 Start 或四座全 Ready 自动开局后进入。</summary>
    public const byte Playing = 1;

    /// <summary>房间已关闭：<c>GameEnded</c> 后进入，随后断开全部连接（含观战）。</summary>
    public const byte Closed = 2;
}

/// <summary>
/// 大厅态 payload：<c>state u8, players u8, maxPlayers u8, readyMask u8, hostSeat u8</c>（protocol §3 kind 4）。
/// 五字段即全部：座位集合只留宿主内存，Bot 补位 = 4 − Players，观战计数不进 payload。
/// </summary>
/// <param name="State">0 Waiting / 1 Playing / 2 Closed。</param>
/// <param name="Players">已加入玩家数 0–4。</param>
/// <param name="MaxPlayers">座位数上限，固定 4。</param>
/// <param name="ReadyMask">Ready 位图，bit0–3 对应座位 0–3。</param>
/// <param name="HostSeat">房主座位 0–3；尚无房主时为 255。</param>
public readonly record struct LobbyStatePayload(byte State, byte Players, byte MaxPlayers, byte ReadyMask, byte HostSeat)
{
    /// <summary>座位数上限。</summary>
    public const byte SeatCount = 4;

    /// <summary>payload 固定字节数。</summary>
    public const int PayloadBytes = 5;

    /// <summary>尚无房主时的 <see cref="HostSeat"/> 取值。</summary>
    public const byte NoHost = byte.MaxValue;

    /// <summary>空房间的初始大厅态：Waiting、0 人、4 座、无 Ready、无房主。</summary>
    public static LobbyStatePayload Empty => new(LobbyStates.Waiting, 0, SeatCount, 0, NoHost);

    /// <summary>按 protocol §3 的 kind 4 布局写出 5 字节 payload。</summary>
    /// <param name="destination">目标缓冲，至少 <see cref="PayloadBytes"/> 字节。</param>
    /// <exception cref="ArgumentException"><paramref name="destination"/> 不足 5 字节。</exception>
    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < PayloadBytes)
        {
            throw new ArgumentException($"大厅态 payload 需要 {PayloadBytes} 字节。", nameof(destination));
        }

        destination[0] = State;
        destination[1] = Players;
        destination[2] = MaxPlayers;
        destination[3] = ReadyMask;
        destination[4] = HostSeat;
    }
}
