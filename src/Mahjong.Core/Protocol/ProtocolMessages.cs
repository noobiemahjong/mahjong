namespace Mahjong.Core.Protocol;

/// <summary>
/// 十类帧的 type 码与白名单，取值见 protocol §1；<see cref="IsKnown"/> 是收发两侧唯一的帧类型判定。
/// </summary>
public static class FrameTypes
{
    /// <summary>C→S Hello。</summary>
    public const byte Hello = 0x01;

    /// <summary>S→C Welcome。</summary>
    public const byte Welcome = 0x02;

    /// <summary>S→C Reject。</summary>
    public const byte Reject = 0x03;

    /// <summary>C→S Command。</summary>
    public const byte Command = 0x10;

    /// <summary>S→C Batch。</summary>
    public const byte Batch = 0x20;

    /// <summary>S→C Sync。</summary>
    public const byte Sync = 0x21;

    /// <summary>C→S Ack。</summary>
    public const byte Ack = 0x22;

    /// <summary>S→C SyncBatch（D25 同构同步批）。</summary>
    public const byte SyncBatch = 0x23;

    /// <summary>C→S Resume。</summary>
    public const byte Resume = 0x30;

    /// <summary>C→S Ping。</summary>
    public const byte Ping = 0x40;

    /// <summary>S→C Pong。</summary>
    public const byte Pong = 0x41;

    /// <summary>是否为已定义的帧类型；未知 type 按坏帧处理。</summary>
    /// <param name="type">帧首字节。</param>
    /// <returns>已知帧类型返回 true。</returns>
    public static bool IsKnown(byte type) => type switch
    {
        Hello or Welcome or Reject or Command or Batch or Sync or Ack or SyncBatch or Resume or Ping or Pong => true,
        _ => false,
    };
}

/// <summary>Reject 的 reason 取值，见 protocol §2；顺序与归属（首连/重连两链）只在实现侧使用。</summary>
public static class RejectReasons
{
    /// <summary>协议版本不匹配。</summary>
    public const byte Protocol = 0;

    /// <summary>规则版本不匹配。</summary>
    public const byte Rules = 1;

    /// <summary>内容哈希不匹配。</summary>
    public const byte Content = 2;

    /// <summary>房间已满。</summary>
    public const byte RoomFull = 3;

    /// <summary>密码错误。</summary>
    public const byte Password = 4;

    /// <summary>重连 token 无效。</summary>
    public const byte TokenInvalid = 5;

    /// <summary>房间不存在。</summary>
    public const byte RoomNotFound = 6;

    /// <summary>观战位已满。</summary>
    public const byte SpectatorFull = 7;
}

/// <summary>Sync 帧的 kind 取值，见 protocol §3。</summary>
public static class SyncKinds
{
    /// <summary>庄家：payload <c>seat u8</c>。</summary>
    public const byte Dealer = 0;

    /// <summary>鬼牌：payload <c>tileId u16</c>。</summary>
    public const byte Joker = 1;

    /// <summary>座位状态：payload <c>seat u8, state u8</c>，state 0 在线/1 宽限/2 托管/3 离线。</summary>
    public const byte SeatState = 2;

    /// <summary>tick 校准：payload <c>serverTick i64</c>。</summary>
    public const byte TickCalibration = 3;

    /// <summary>大厅态：payload <c>state u8, players u8, maxPlayers u8, readyMask u8, hostSeat u8, settlingMask u8</c>。</summary>
    public const byte Lobby = 4;

    /// <summary>四座档案：4 座依次为 <c>occupied u8, isBot u8, avatarId u16, voiceGender u8, nameLen u16 + UTF8 name</c>。</summary>
    public const byte SeatProfiles = 5;

    /// <summary>局间结算等待态：payload <c>pendingMask u8, readyMask u8</c>（bit0–3 对应座位 0–3）。</summary>
    public const byte RoundContinue = 6;
}

/// <summary>语音性别线取值（protocol §2/§3）：0 女声 / 1 男声。</summary>
public static class VoiceGenders
{
    /// <summary>女声。</summary>
    public const byte Female = 0;

    /// <summary>男声。</summary>
    public const byte Male = 1;

    /// <summary>把客户端设置字符串映射为线取值。</summary>
    public static byte FromSetting(string? gender) =>
        string.Equals(gender, "male", StringComparison.OrdinalIgnoreCase) ? Male : Female;

    /// <summary>把线取值映射为客户端设置字符串。</summary>
    public static string ToSetting(byte value) => value == Male ? "male" : "female";

    /// <summary>按内置头像编号（1–18）返回匹配的语音性别；越界默认回退女声。</summary>
    public static byte ForAvatar(ushort avatarId) => avatarId switch
    {
        1 or 3 or 4 or 7 or 8 or 9 or 10 or 14 or 15 or 18 => Male,
        _ => Female,
    };
}

/// <summary>单个座位的档案快照（<see cref="SyncKinds.SeatProfiles"/>）。</summary>
/// <param name="Occupied">座位是否已占用（真人或 Bot）。</param>
/// <param name="IsBot">是否为 Bot 补位。</param>
/// <param name="AvatarId">头像编号 1–18。</param>
/// <param name="VoiceGender">语音性别：0 女声 / 1 男声。</param>
/// <param name="Name">显示名；真人取玩家昵称，Bot 由宿主按头像性别分配，空座为空串（旧版或空串时客户端保留兜底）。</param>
public readonly record struct SeatProfileEntry(
    bool Occupied,
    bool IsBot,
    ushort AvatarId,
    byte VoiceGender,
    string Name);

/// <summary>Hello 帧的 role 取值，见 protocol §2。</summary>
public static class HandshakeRoles
{
    /// <summary>玩家。</summary>
    public const byte Player = 0;

    /// <summary>观战者。</summary>
    public const byte Spectator = 1;
}

/// <summary>
/// Command 帧的解码结果，21 字节小端：<c>decisionId i64, clientSeq i64, verb u8, slot u16, cardId u16</c>。
/// </summary>
/// <param name="DecisionId">同构决策点编号；0 为大厅/非决策命令，负值由宿主按坏帧断开。</param>
/// <param name="ClientSeq">客户端序号，只作 <c>GameCommand.Seq</c>；负值由宿主按坏帧断开。</param>
/// <param name="Verb">命令动词 1–7，codec 不做业务校验。</param>
/// <param name="Slot">目标牌张槽位。</param>
/// <param name="CardId">牌 id。</param>
public readonly record struct CommandMessage(long DecisionId, long ClientSeq, byte Verb, ushort Slot, ushort CardId);

/// <summary>
/// Batch 帧头，字段序与 protocol §3 一致：<c>tick i64, seqBase i64, count u16</c>；子帧从 <c>seqBase</c> 起连续。
/// </summary>
/// <param name="Tick">本批所属 tick。</param>
/// <param name="SeqBase">本批第一帧的 seq。</param>
/// <param name="Count">子帧个数；由调用方保证与 payload 中的子帧数一致。</param>
public readonly record struct BatchHeader(long Tick, long SeqBase, ushort Count);

/// <summary>
/// Hello 帧的字段，字段序与 protocol §2 一致；字符串已按 UTF-8 解码，哈希与 token 是原样 32 字节副本。
/// </summary>
/// <param name="ProtocolVersion">客户端协议版本。</param>
/// <param name="RulesVersion">客户端规则版本。</param>
/// <param name="ContentHash">内容哈希，32 字节。</param>
/// <param name="PlayerToken">玩家 token，32 字节；首次连接全 0。</param>
/// <param name="Role">0 玩家 / 1 观战。</param>
/// <param name="RoomCode">房间码，单房 LAN 可为空串。</param>
/// <param name="Password">房间密码，可为空串。</param>
/// <param name="Name">显示名。</param>
/// <param name="AvatarId">头像 id。</param>
/// <param name="VoiceGender">语音性别：0 女声 / 1 男声。</param>
public readonly record struct HelloMessage(
    ushort ProtocolVersion,
    ushort RulesVersion,
    byte[] ContentHash,
    byte[] PlayerToken,
    byte Role,
    string RoomCode,
    string Password,
    string Name,
    ushort AvatarId,
    byte VoiceGender = VoiceGenders.Female);

/// <summary>Resume 帧的字段，字段序与 protocol §4 一致：<c>playerToken 32B, lastAckSeq i64</c>。</summary>
/// <param name="PlayerToken">重连 token，32 字节。</param>
/// <param name="LastAckSeq">客户端最后应用的 seq。</param>
public readonly record struct ResumeMessage(byte[] PlayerToken, long LastAckSeq);

/// <summary>Welcome 的 settings 条目：<c>keyLen u16 + UTF-8 key + valLen u16 + UTF-8 val</c>。</summary>
/// <param name="Key">settings 键，v1 为 protocol §2 的六个键名之一。</param>
/// <param name="Value">settings 值，十进制或 0/1。</param>
public readonly record struct WelcomeSetting(string Key, string Value);

/// <summary>
/// Welcome 帧的字段，字段序与 protocol §2 一致：<c>selfSeat u8, playerToken 32B, roomCodeLen u8 + roomCode,
/// tickRate u8, settingsCount u16 + entries</c>。
/// </summary>
/// <param name="SelfSeat">本连接座位 0–3；观战为 255。</param>
/// <param name="PlayerToken">服务端保存的 token 原文，32 字节。</param>
/// <param name="RoomCode">房间码。</param>
/// <param name="TickRate">逻辑 tick 频率。</param>
/// <param name="Settings">settings 条目，按发送顺序写出。</param>
public readonly record struct WelcomeMessage(
    byte SelfSeat,
    byte[] PlayerToken,
    string RoomCode,
    byte TickRate,
    IReadOnlyList<WelcomeSetting> Settings);
