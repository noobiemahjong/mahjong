using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Mahjong.Core.Protocol;

namespace Mahjong.Session.Network;

/// <summary>
/// 大厅与握手设置值：Welcome 的六键与拒绝链判定都从这一份取，session 层不另存键表。
/// </summary>
/// <param name="ContentHash">本机内容哈希 32 字节，与 Hello 的三元组比对用。</param>
/// <param name="RoomCode">本房房间码；空串表示单房，不做房间码比对。</param>
/// <param name="Password">本房密码；空串表示无密码。</param>
/// <param name="TickRate">逻辑 tick 率，写进 Welcome。</param>
/// <param name="TurnTimeoutTicks">回合超时 tick，写进 settings。</param>
/// <param name="ResponseTimeoutTicks">响应窗口超时 tick，写进 settings。</param>
/// <param name="SpectatorLimit">观战上限，写进 settings；实际满员判定归 <see cref="SpectatorDirectory"/>。</param>
/// <param name="OmniscientSpectator">是否全知观战，写进 settings 并决定新观战槽位。</param>
/// <param name="RoundContinueTimeoutTicks">第 1–7 局局间确认等待 tick；为 0 时不写入 settings 以兼容既有六键。</param>
public readonly record struct HandshakeSettings(
    ReadOnlyMemory<byte> ContentHash,
    string RoomCode,
    string Password,
    byte TickRate,
    int TurnTimeoutTicks,
    int ResponseTimeoutTicks,
    int SpectatorLimit,
    bool OmniscientSpectator,
    int RoundContinueTimeoutTicks = 0)
{
    /// <summary>组织 Welcome 的 settings 条目，顺序与 protocol §2 一致；仅当 <see cref="RoundContinueTimeoutTicks"/> 非 0 时追加可选键。</summary>
    public WelcomeSetting[] ToWelcomeSettings()
    {
        if (RoundContinueTimeoutTicks == 0)
        {
            return
            [
                new(HandshakeSettingsKeys.Rules, RulesVersion.Value.ToString(CultureInfo.InvariantCulture)),
                new(HandshakeSettingsKeys.TurnTimeoutTicks, TurnTimeoutTicks.ToString(CultureInfo.InvariantCulture)),
                new(HandshakeSettingsKeys.ResponseTimeoutTicks, ResponseTimeoutTicks.ToString(CultureInfo.InvariantCulture)),
                new(HandshakeSettingsKeys.SpectatorLimit, SpectatorLimit.ToString(CultureInfo.InvariantCulture)),
                new(HandshakeSettingsKeys.OmniscientSpectator, OmniscientSpectator ? "1" : "0"),
                new(HandshakeSettingsKeys.RoomCode, RoomCode),
            ];
        }

        return
        [
            new(HandshakeSettingsKeys.Rules, RulesVersion.Value.ToString(CultureInfo.InvariantCulture)),
            new(HandshakeSettingsKeys.TurnTimeoutTicks, TurnTimeoutTicks.ToString(CultureInfo.InvariantCulture)),
            new(HandshakeSettingsKeys.ResponseTimeoutTicks, ResponseTimeoutTicks.ToString(CultureInfo.InvariantCulture)),
            new(HandshakeSettingsKeys.SpectatorLimit, SpectatorLimit.ToString(CultureInfo.InvariantCulture)),
            new(HandshakeSettingsKeys.OmniscientSpectator, OmniscientSpectator ? "1" : "0"),
            new(HandshakeSettingsKeys.RoomCode, RoomCode),
            new(HandshakeSettingsKeys.RoundContinueTimeoutTicks, RoundContinueTimeoutTicks.ToString(CultureInfo.InvariantCulture)),
        ];
    }

    /// <summary>按 protocol §2 的 Welcome 布局算整帧字节数，供写侧一次性申请缓冲。</summary>
    /// <param name="roomCode">欢迎帧回显的房间码。</param>
    /// <param name="settings">六个 settings 条目。</param>
    /// <returns>含长度前缀与 type 的整帧字节数。</returns>
    public static int WelcomeFrameBytes(string roomCode, IReadOnlyList<WelcomeSetting> settings)
    {
        int payloadBytes = 1 + HandshakeCodec.PlayerTokenBytes + 1 + Encoding.UTF8.GetByteCount(roomCode)
            + 1 + sizeof(ushort);
        foreach (WelcomeSetting setting in settings)
        {
            payloadBytes += sizeof(ushort) + Encoding.UTF8.GetByteCount(setting.Key)
                + sizeof(ushort) + Encoding.UTF8.GetByteCount(setting.Value);
        }

        return FrameCodec.HeaderBytes + payloadBytes;
    }
}

/// <summary>Welcome settings 的六个键名（protocol §2），顺序与写入顺序一致。</summary>
public static class HandshakeSettingsKeys
{
    /// <summary>规则版本。</summary>
    public const string Rules = "rules";

    /// <summary>回合超时 tick。</summary>
    public const string TurnTimeoutTicks = "turnTimeoutTicks";

    /// <summary>响应窗口超时 tick。</summary>
    public const string ResponseTimeoutTicks = "responseTimeoutTicks";

    /// <summary>观战上限。</summary>
    public const string SpectatorLimit = "spectatorLimit";

    /// <summary>是否全知观战，0/1。</summary>
    public const string OmniscientSpectator = "omniscientSpectator";

    /// <summary>房间码。</summary>
    public const string RoomCode = "roomCode";

    /// <summary>局间确认停顿超时 tick（可选追加键；0 关闭，&gt;0 有限超时，&lt;0 无限等待）。</summary>
    public const string RoundContinueTimeoutTicks = "roundContinueTimeoutTicks";
}

/// <summary>握手时看到的大厅状态：只读快照，供拒绝链判「Playing 新玩家落 3」与 Closed 直接断开。</summary>
/// <param name="State">大厅态 0 Waiting / 1 Playing / 2 Closed。</param>
/// <param name="SessionTick">当前会话 tick；未开局时为 0，观战槽位 <c>JoinTick</c> 取它。</param>
public readonly record struct HandshakeRoomState(byte State, long SessionTick)
{
    /// <summary>大厅在等待开局。</summary>
    public bool IsWaiting => State == LobbyStates.Waiting;

    /// <summary>对局进行中：新玩家落 <c>Reject(3)</c>，观战仍可加入。</summary>
    public bool IsPlaying => State == LobbyStates.Playing;

    /// <summary>房间已关闭：新连接直接断开，不发 Welcome、不回 Reject。</summary>
    public bool IsClosed => State == LobbyStates.Closed;
}

/// <summary>
/// 两链 reason 顺序（protocol §2、D-M2-33）：首连 <c>0→1→2→6→4→3→7</c>、重连 <c>0→1→2→6→5</c>。
/// 链内取最小、不跨链；<c>3</c> 只对 role=0、<c>7</c> 只对 role=1，<c>5</c> 只在重连链。
/// </summary>
public static class HandshakeRejectChains
{
    private static readonly byte[] FirstChain = [0, 1, 2, 6, 4, 3, 7];

    private static readonly byte[] ReconnectChain = [0, 1, 2, 6, 5];

    /// <summary>首连链（role=0 与 role=1 的公共顺序，含两端分流项）。</summary>
    public static ReadOnlySpan<byte> First => FirstChain;

    /// <summary>重连链：只对带非零 token 的 role=0 求值。</summary>
    public static ReadOnlySpan<byte> Reconnect => ReconnectChain;

    /// <summary>按角色与连接类型取实际求值顺序：重连链去掉 role 分流项，首连链按 role 只留本角色的一项。</summary>
    /// <param name="role">0 玩家 / 1 观战。</param>
    /// <param name="reconnect">是否带 token 的重连（只对 role=0 成立）。</param>
    /// <returns>该连接实际逐项求值的 reason 顺序。</returns>
    public static ReadOnlySpan<byte> For(byte role, bool reconnect)
    {
        if (reconnect)
        {
            return ReconnectChain;
        }

        return role == HandshakeRoles.Spectator ? SpectatorFirstChain : PlayerFirstChain;
    }

    private static readonly byte[] PlayerFirstChain =
        [.. FirstChain.Where(reason => reason != RejectReasons.SpectatorFull)];

    private static readonly byte[] SpectatorFirstChain =
        [.. FirstChain.Where(reason => reason != RejectReasons.RoomFull)];
}

/// <summary>握手期 5s 超时的唯一判定（protocol §2、T-3 §2）；由宿主心跳步骤调用，不读真实时钟。</summary>
public static class HandshakeTimeouts
{
    /// <summary>默认握手超时秒数（<see cref="TcpSessionHostOptions.HandshakeTimeoutSeconds"/> 的默认值）。</summary>
    public const int DefaultSeconds = 5;

    /// <summary>从接受时刻起的握手窗口是否已到期。</summary>
    /// <param name="connectedTimestamp">接受时刻的 <c>TimeProvider.GetTimestamp()</c>。</param>
    /// <param name="currentTimestamp">当前时间戳，同一时间源。</param>
    /// <param name="timestampFrequency">时间戳频率，通常取 <c>TimeProvider.TimestampFrequency</c>。</param>
    /// <param name="timeoutSeconds">超时秒数，至少 1。</param>
    /// <returns>已到期返回 true；时间戳回退视为未到期。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeoutSeconds"/> 小于 1 或 <paramref name="timestampFrequency"/> 不为正。</exception>
    public static bool HasExpired(long connectedTimestamp, long currentTimestamp, long timestampFrequency, int timeoutSeconds)
    {
        if (timeoutSeconds < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(timeoutSeconds), timeoutSeconds, "握手超时至少 1 秒。");
        }

        if (timestampFrequency <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(timestampFrequency), timestampFrequency, "时间戳频率必须为正。");
        }

        if (currentTimestamp <= connectedTimestamp)
        {
            return false;
        }

        return currentTimestamp - connectedTimestamp >= timeoutSeconds * timestampFrequency;
    }
}

/// <summary>
/// Welcome/Reject 的读侧：客户端加入路径只消费这两帧。布局唯一家是 protocol §2，写侧仍是
/// <see cref="HandshakeCodec.WriteWelcome"/>/<see cref="HandshakeCodec.WriteReject"/>；读写一致由往返测试钉住。
/// </summary>
internal static class HandshakeReader
{
    /// <summary>解析 Welcome payload；长度不符或尾部多余字节返回 false。</summary>
    /// <param name="payload">帧 payload。</param>
    /// <param name="welcome">成功时为解码结果，token 是 32 字节副本。</param>
    /// <returns>布局合法返回 true。</returns>
    internal static bool TryReadWelcome(ReadOnlySpan<byte> payload, out WelcomeMessage welcome)
    {
        welcome = default;
        int offset = 0;
        if (payload.Length < 1 + HandshakeCodec.PlayerTokenBytes + 1 + 1 + sizeof(ushort))
        {
            return false;
        }

        byte selfSeat = payload[offset++];
        byte[] playerToken = payload.Slice(offset, HandshakeCodec.PlayerTokenBytes).ToArray();
        offset += HandshakeCodec.PlayerTokenBytes;

        int roomCodeBytes = payload[offset++];
        if (payload.Length - offset < roomCodeBytes + 1 + sizeof(ushort))
        {
            return false;
        }

        string roomCode = Encoding.UTF8.GetString(payload.Slice(offset, roomCodeBytes));
        offset += roomCodeBytes;
        byte tickRate = payload[offset++];
        int settingsCount = BinaryPrimitives.ReadUInt16LittleEndian(payload[offset..]);
        offset += sizeof(ushort);

        WelcomeSetting[] settings = new WelcomeSetting[settingsCount];
        for (int index = 0; index < settingsCount; index++)
        {
            if (!TryReadUtf8(payload, ref offset, out string key) || !TryReadUtf8(payload, ref offset, out string value))
            {
                return false;
            }

            settings[index] = new WelcomeSetting(key, value);
        }

        if (offset != payload.Length)
        {
            return false;
        }

        welcome = new WelcomeMessage(selfSeat, playerToken, roomCode, tickRate, settings);
        return true;
    }

    /// <summary>解析 Reject payload：恰好 1 字节 reason。</summary>
    /// <param name="payload">帧 payload。</param>
    /// <param name="reason">成功时为 reason 取值。</param>
    /// <returns>长度恰好 1 返回 true。</returns>
    internal static bool TryReadReject(ReadOnlySpan<byte> payload, out byte reason)
    {
        if (payload.Length != 1)
        {
            reason = 0;
            return false;
        }

        reason = payload[0];
        return true;
    }

    private static bool TryReadUtf8(ReadOnlySpan<byte> payload, ref int offset, out string value)
    {
        value = string.Empty;
        if (payload.Length - offset < sizeof(ushort))
        {
            return false;
        }

        int length = BinaryPrimitives.ReadUInt16LittleEndian(payload[offset..]);
        offset += sizeof(ushort);
        if (payload.Length - offset < length)
        {
            return false;
        }

        value = Encoding.UTF8.GetString(payload.Slice(offset, length));
        offset += length;
        return true;
    }
}
