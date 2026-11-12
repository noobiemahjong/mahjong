using System.Security.Cryptography;
using Mahjong.Core.Protocol;

namespace Mahjong.Session.Network;

/// <summary>
/// 一个座位的绑定记录：座位号、宿主分配的连接号与 token 原文。目录只记录，不分配连接号（D-M2-43）。
/// </summary>
/// <param name="Seat">座位 0–3。</param>
/// <param name="ConnectionId">宿主连接表分配的唯一连接号。</param>
/// <param name="PlayerToken">32 字节 token 原文；<c>Welcome</c> 回显同一份，比对用定长比较。</param>
public readonly record struct SeatConnectionRef(byte Seat, long ConnectionId, ReadOnlyMemory<byte> PlayerToken);

/// <summary>
/// 四座绑定表：座位 → 连接号 + token 原文。只记录、只在宿主 Pump 线程增删（T-3 §1、CR-M2T2-01）。
/// 首次绑定记 32B 原文；已绑定且 token 逐字节相同则换绑并返回旧引用；token 不同不改绑定。
/// </summary>
public sealed class SeatDirectory
{
    /// <summary>座位数（四座）；公开契约只按 T-3 §1 的 TryBind/TryGet/Unbind，本常量留给宿主与测试。</summary>
    internal const int SeatCount = 4;

    private readonly SeatConnectionRef?[] _seats = new SeatConnectionRef?[SeatCount];

    /// <summary>
    /// 记录（或换绑）一个座位的连接；token 比对用 <see cref="CryptographicOperations.FixedTimeEquals"/>。
    /// </summary>
    /// <param name="seat">座位 0–3。</param>
    /// <param name="connectionId">宿主分配的连接号，必须为正。</param>
    /// <param name="playerToken">32 字节 token；首次连接的 token 由调用方生成。</param>
    /// <param name="previous">换绑成功时是换绑前的绑定；座位原本空闲或 token 不同时为该座位既有绑定（可能为默认值）。</param>
    /// <returns>座位原本已绑定且 token 命中、已换绑到 <paramref name="connectionId"/> 时为 true；首次绑定或 token 不同为 false。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="seat"/> 不在 0–3，或 <paramref name="connectionId"/> 不为正。</exception>
    /// <exception cref="ArgumentException"><paramref name="playerToken"/> 不是 32 字节。</exception>
    public bool TryBind(byte seat, long connectionId, ReadOnlySpan<byte> playerToken, out SeatConnectionRef previous)
    {
        ValidateSeat(seat);
        if (connectionId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(connectionId), connectionId, "连接号必须为正。");
        }

        if (playerToken.Length != HandshakeCodec.PlayerTokenBytes)
        {
            throw new ArgumentException($"playerToken 必须恰好 {HandshakeCodec.PlayerTokenBytes} 字节。", nameof(playerToken));
        }

        previous = default;
        if (_seats[seat] is { } existing)
        {
            previous = existing;
            if (!CryptographicOperations.FixedTimeEquals(existing.PlayerToken.Span, playerToken))
            {
                return false;
            }

            _seats[seat] = new SeatConnectionRef(seat, connectionId, playerToken.ToArray());
            return true;
        }

        _seats[seat] = new SeatConnectionRef(seat, connectionId, playerToken.ToArray());
        return false;
    }

    /// <summary>读取一个座位的绑定。</summary>
    /// <param name="seat">座位 0–3。</param>
    /// <param name="reference">成功时为该座位的绑定快照。</param>
    /// <returns>该座位已绑定返回 true。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="seat"/> 不在 0–3。</exception>
    public bool TryGet(byte seat, out SeatConnectionRef reference)
    {
        ValidateSeat(seat);
        if (_seats[seat] is { } existing)
        {
            reference = existing;
            return true;
        }

        reference = default;
        return false;
    }

    /// <summary>解绑一个座位；只有连接号命中才解绑，过期断开忽略（不误删新绑定）。</summary>
    /// <param name="seat">座位 0–3。</param>
    /// <param name="connectionId">要解绑的连接号。</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="seat"/> 不在 0–3。</exception>
    public void Unbind(byte seat, long connectionId)
    {
        ValidateSeat(seat);
        if (_seats[seat] is { } existing && existing.ConnectionId == connectionId)
        {
            _seats[seat] = null;
        }
    }

    private static void ValidateSeat(byte seat)
    {
        if (seat >= SeatCount)
        {
            throw new ArgumentOutOfRangeException(nameof(seat), seat, "座位必须是 0–3。");
        }
    }
}
