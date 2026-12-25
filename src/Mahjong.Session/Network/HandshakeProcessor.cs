using System.Security.Cryptography;
using Mahjong.Core.Crypto;
using Mahjong.Core.Protocol;

namespace Mahjong.Session.Network;

/// <summary>握手处理器给出的动作：发 Welcome、发 Reject 后断开、或不发帧直接断开。</summary>
public enum HandshakeAction : byte
{
    /// <summary>写 Welcome 并完成握手。</summary>
    Welcome = 0,

    /// <summary>写 Reject（原因见 <see cref="HandshakeDecision.Reason"/>）后关连接。</summary>
    Reject = 1,

    /// <summary>不回 Reject，直接关连接（坏帧、房间已关闭、握手阶段的非 Hello 帧）。</summary>
    Close = 2,
}

/// <summary>
/// 一次握手判定的结果；帧字节已编码完毕，宿主只负责入队、写连接态与关闭旧连接。
/// </summary>
/// <param name="Action">判定动作。</param>
/// <param name="Seat">绑定的座位 0–3；观战为 255。</param>
/// <param name="Reason">Reject 的 reason；非 Reject 时为 0。</param>
/// <param name="Role">Hello 的 role 0/1。</param>
/// <param name="Frame">Welcome 或 Reject 的整帧字节；Close 时为 null。</param>
/// <param name="ReplacedConnectionId">token 命中换绑时被替换的旧连接号；无旧连接为 0。</param>
/// <param name="IsReconnect">是否带 token 的重连。</param>
/// <param name="CloseReason">Close 动作的日志原因。</param>
public readonly record struct HandshakeDecision(
    HandshakeAction Action,
    byte Seat,
    byte Reason,
    byte Role,
    byte[]? Frame,
    long ReplacedConnectionId,
    bool IsReconnect,
    string? CloseReason)
{
    /// <summary>未绑定座位的取值（观战、未加入）。</summary>
    public const byte UnboundSeat = byte.MaxValue;

    internal static HandshakeDecision CreateClose(string reason) =>
        new(HandshakeAction.Close, UnboundSeat, 0, 0, null, 0, false, reason);

    internal static HandshakeDecision CreateReject(byte reason, byte role)
    {
        byte[] frame = new byte[FrameCodec.HeaderBytes + 1];
        int written = HandshakeCodec.WriteReject(frame, reason);
        return new(
            HandshakeAction.Reject,
            UnboundSeat,
            reason,
            role,
            written == frame.Length ? frame : frame[..written],
            0,
            false,
            null);
    }

    internal static HandshakeDecision CreateWelcome(
        byte seat,
        byte role,
        byte[] playerToken,
        in HandshakeSettings settings,
        bool isReconnect,
        long replacedConnectionId)
    {
        WelcomeSetting[] entries = settings.ToWelcomeSettings();
        WelcomeMessage welcome = new(seat, playerToken, settings.RoomCode, settings.TickRate, entries);
        byte[] frame = new byte[HandshakeSettings.WelcomeFrameBytes(settings.RoomCode, entries)];
        int written = HandshakeCodec.WriteWelcome(frame, welcome);
        return new(
            HandshakeAction.Welcome,
            seat,
            0,
            role,
            written == frame.Length ? frame : frame[..written],
            replacedConnectionId,
            isReconnect,
            null);
    }
}

/// <summary>
/// 握手处理器：Hello 解析 → 版本三元组与房间码/密码判定 → 两链 Reject（链内取最小、按 role 分流）
/// → 座位/观战槽位登记 → Welcome（selfSeat、token、roomCode、tickRate、settings 六键）。
/// 只碰两个目录与传入的快照，不发帧、不关连接、不读时钟；副作用（写队列、关旧连接）归宿主。
/// </summary>
public sealed class HandshakeProcessor
{
    private readonly SeatDirectory _seats;
    private readonly SpectatorDirectory _spectators;

    /// <summary>创建处理器。</summary>
    /// <param name="seats">四座绑定表；只在宿主 Pump 线程读写。</param>
    /// <param name="spectators">观战槽位目录；上限由它自己的 ctor 决定。</param>
    /// <exception cref="ArgumentNullException">任一参数为 null。</exception>
    public HandshakeProcessor(SeatDirectory seats, SpectatorDirectory spectators)
    {
        ArgumentNullException.ThrowIfNull(seats);
        ArgumentNullException.ThrowIfNull(spectators);
        _seats = seats;
        _spectators = spectators;
    }

    /// <summary>
    /// 处理握手阶段的一帧。非 Hello 帧一律直接断开（含「握手前 Command」），不回 Reject（protocol §5）。
    /// </summary>
    /// <param name="connectionId">宿主分配的连接号。</param>
    /// <param name="frameType">帧 type；只有 <see cref="FrameTypes.Hello"/> 被接受。</param>
    /// <param name="payload">帧 payload。</param>
    /// <param name="room">当前大厅态与会话 tick。</param>
    /// <param name="settings">本房握手设置：内容哈希、房间码、密码、tick 率与 settings 六键取值。</param>
    /// <returns>判定结果；需要入队的帧已在 <see cref="HandshakeDecision.Frame"/>。</returns>
    public HandshakeDecision Process(
        long connectionId,
        byte frameType,
        ReadOnlySpan<byte> payload,
        in HandshakeRoomState room,
        in HandshakeSettings settings)
    {
        if (connectionId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(connectionId), connectionId, "连接号必须为正。");
        }

        if (frameType != FrameTypes.Hello)
        {
            return HandshakeDecision.CreateClose("unexpected-frame");
        }

        if (!HandshakeCodec.TryReadHello(payload, out HelloMessage hello))
        {
            return HandshakeDecision.CreateClose("malformed-hello");
        }

        if (room.IsClosed)
        {
            return HandshakeDecision.CreateClose("room-closed");
        }

        byte role = hello.Role;
        bool reconnect = role == HandshakeRoles.Player && !IsAllZero(hello.PlayerToken);

        // 两链顺序逐 reason：0 protocol → 1 rules → 2 content → 6 roomCode →（首连）4 password →
        // 3 room full（只 role=0）→ 7 spectator full（只 role=1）；（重连）5 token invalid。
        foreach (byte reason in HandshakeRejectChains.For(role, reconnect))
        {
            if (reason == RejectReasons.TokenInvalid)
            {
                if (!TryRebindSeat(connectionId, hello.PlayerToken, out byte seat, out long replaced))
                {
                    return HandshakeDecision.CreateReject(RejectReasons.TokenInvalid, role);
                }

                _seats.TryGet(seat, out SeatConnectionRef bound);
                return HandshakeDecision.CreateWelcome(seat, role, bound.PlayerToken.ToArray(), in settings, true, replaced);
            }

            if (reason == RejectReasons.RoomFull)
            {
                if (room.IsPlaying || !HasFreeSeat())
                {
                    return HandshakeDecision.CreateReject(RejectReasons.RoomFull, role);
                }

                continue;
            }

            if (reason == RejectReasons.SpectatorFull)
            {
                if (_spectators.Count >= settings.SpectatorLimit)
                {
                    return HandshakeDecision.CreateReject(RejectReasons.SpectatorFull, role);
                }

                continue;
            }

            if (Matches(reason, hello, settings))
            {
                return HandshakeDecision.CreateReject(reason, role);
            }
        }

        return role == HandshakeRoles.Player
            ? ProcessNewPlayer(connectionId, hello, in settings)
            : ProcessNewSpectator(connectionId, role, in room, in settings);
    }

    /// <summary>首连链全部通过后的 role=0 分支：取最小空座、生成 token、写 Welcome。</summary>
    private HandshakeDecision ProcessNewPlayer(long connectionId, in HelloMessage hello, in HandshakeSettings settings)
    {
        for (byte seat = 0; seat < SeatDirectory.SeatCount; seat++)
        {
            if (_seats.TryGet(seat, out _))
            {
                continue;
            }

            byte[] playerToken = EntropySource.GetBytes(HandshakeCodec.PlayerTokenBytes);
            _seats.TryBind(seat, connectionId, playerToken, out _);
            return HandshakeDecision.CreateWelcome(seat, hello.Role, playerToken, in settings, false, 0);
        }

        return HandshakeDecision.CreateReject(RejectReasons.RoomFull, hello.Role);
    }

    /// <summary>首连链全部通过后的 role=1 分支：登记观战槽位、写 selfSeat=255 与全 0 token 的 Welcome。</summary>
    private HandshakeDecision ProcessNewSpectator(
        long connectionId,
        byte role,
        in HandshakeRoomState room,
        in HandshakeSettings settings)
    {
        if (!_spectators.TryAdd(connectionId, room.SessionTick, settings.OmniscientSpectator, out _))
        {
            return HandshakeDecision.CreateReject(RejectReasons.SpectatorFull, role);
        }

        byte[] playerToken = new byte[HandshakeCodec.PlayerTokenBytes];
        return HandshakeDecision.CreateWelcome(HandshakeDecision.UnboundSeat, role, playerToken, in settings, false, 0);
    }

    /// <summary>重连链的 token 命中：逐座调用 <see cref="SeatDirectory.TryBind"/>，命中即换绑并返回旧连接号。</summary>
    private bool TryRebindSeat(long connectionId, ReadOnlySpan<byte> playerToken, out byte seat, out long replacedConnectionId)
    {
        for (byte candidate = 0; candidate < SeatDirectory.SeatCount; candidate++)
        {
            if (!_seats.TryGet(candidate, out _))
            {
                continue;
            }

            if (!_seats.TryBind(candidate, connectionId, playerToken, out SeatConnectionRef previous))
            {
                continue;
            }

            seat = candidate;
            replacedConnectionId = previous.ConnectionId != connectionId ? previous.ConnectionId : 0;
            return true;
        }

        seat = 0;
        replacedConnectionId = 0;
        return false;
    }

    private bool HasFreeSeat()
    {
        for (byte seat = 0; seat < SeatDirectory.SeatCount; seat++)
        {
            if (!_seats.TryGet(seat, out _))
            {
                return true;
            }
        }

        return false;
    }

    private static bool Matches(byte reason, in HelloMessage hello, in HandshakeSettings settings) => reason switch
    {
        RejectReasons.Protocol => hello.ProtocolVersion != ProtocolVersion.Value,
        RejectReasons.Rules => hello.RulesVersion != RulesVersion.Value,
        RejectReasons.Content => !CryptographicOperations.FixedTimeEquals(hello.ContentHash, settings.ContentHash.Span),
        // 空 Hello.roomCode 是单房通配（protocol §2：单房间 LAN 可为 0）：房主带 --room 时，
        // 不带房间码的 --join（T-2 §7）仍可进房；双方都给码且不等才落 6（CR-M2T2-26）。
        RejectReasons.RoomNotFound =>
            settings.RoomCode.Length > 0
            && hello.RoomCode.Length > 0
            && !string.Equals(hello.RoomCode, settings.RoomCode, StringComparison.OrdinalIgnoreCase),
        RejectReasons.Password => !string.Equals(hello.Password, settings.Password, StringComparison.Ordinal),
        _ => false,
    };

    private static bool IsAllZero(ReadOnlySpan<byte> value)
    {
        foreach (byte item in value)
        {
            if (item != 0)
            {
                return false;
            }
        }

        return true;
    }
}
