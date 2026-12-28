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
/// 大厅态 payload：<c>state u8, players u8, maxPlayers u8, readyMask u8, hostSeat u8, settlingMask u8</c>（protocol §3 kind 4）。
/// 座位集合只留宿主内存，Bot 补位 = 4 − Players，观战计数不进 payload。
/// </summary>
/// <param name="State">0 Waiting / 1 Playing / 2 Closed。</param>
/// <param name="Players">已加入玩家数 0–4。</param>
/// <param name="MaxPlayers">座位数上限，固定 4。</param>
/// <param name="ReadyMask">Ready 位图，bit0–3 对应座位 0–3。</param>
/// <param name="HostSeat">房主座位 0–3；尚无房主时为 255。</param>
/// <param name="SettlingMask">大结算后仍在看结算页面的座位位图，bit0–3 对应座位 0–3。</param>
public readonly record struct LobbyStatePayload(
    byte State,
    byte Players,
    byte MaxPlayers,
    byte ReadyMask,
    byte HostSeat,
    byte SettlingMask = 0)
{
    /// <summary>座位数上限。</summary>
    public const byte SeatCount = 4;

    /// <summary>payload 固定字节数。</summary>
    public const int PayloadBytes = 6;

    /// <summary>尚无房主时的 <see cref="HostSeat"/> 取值。</summary>
    public const byte NoHost = byte.MaxValue;

    /// <summary>空房间的初始大厅态：Waiting、0 人、4 座、无 Ready、无房主、无结算中。</summary>
    public static LobbyStatePayload Empty => new(LobbyStates.Waiting, 0, SeatCount, 0, NoHost, 0);

    /// <summary>按 protocol §3 的 kind 4 布局写出 6 字节 payload。</summary>
    /// <param name="destination">目标缓冲，至少 <see cref="PayloadBytes"/> 字节。</param>
    /// <exception cref="ArgumentException"><paramref name="destination"/> 不足 6 字节。</exception>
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
        destination[5] = SettlingMask;
    }

    /// <summary>从 6 字节 payload 解析大厅态。</summary>
    /// <param name="body">kind 之后的载荷字节。</param>
    /// <param name="payload">解析结果。</param>
    /// <returns>长度匹配返回 true。</returns>
    public static bool TryRead(ReadOnlySpan<byte> body, out LobbyStatePayload payload)
    {
        if (body.Length != PayloadBytes)
        {
            payload = default;
            return false;
        }

        payload = new LobbyStatePayload(body[0], body[1], body[2], body[3], body[4], body[5]);
        return true;
    }
}

/// <summary>
/// 局间结算等待态 payload：<c>pendingMask u8, readyMask u8</c>（protocol §3 kind 6）。
/// bit0–3 对应座位 0–3；全 0 表示不在局间等待期。
/// </summary>
/// <param name="PendingMask">仍在看局间结算弹窗的真人座位位图。</param>
/// <param name="ReadyMask">已点击「继续」的真人座位位图。</param>
public readonly record struct RoundContinueStatePayload(byte PendingMask, byte ReadyMask)
{
    /// <summary>payload 固定字节数。</summary>
    public const int PayloadBytes = 2;

    /// <summary>按 protocol §3 的 kind 6 布局写出 2 字节 payload。</summary>
    /// <param name="destination">目标缓冲，至少 <see cref="PayloadBytes"/> 字节。</param>
    /// <exception cref="ArgumentException"><paramref name="destination"/> 不足 2 字节。</exception>
    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < PayloadBytes)
        {
            throw new ArgumentException($"局间结算态 payload 需要 {PayloadBytes} 字节。", nameof(destination));
        }

        destination[0] = PendingMask;
        destination[1] = ReadyMask;
    }

    /// <summary>从 2 字节 payload 解析局间结算等待态。</summary>
    /// <param name="body">kind 之后的载荷字节。</param>
    /// <param name="payload">解析结果。</param>
    /// <returns>长度匹配返回 true。</returns>
    public static bool TryRead(ReadOnlySpan<byte> body, out RoundContinueStatePayload payload)
    {
        if (body.Length != PayloadBytes)
        {
            payload = default;
            return false;
        }

        payload = new RoundContinueStatePayload(body[0], body[1]);
        return true;
    }
}
