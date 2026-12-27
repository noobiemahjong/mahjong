using Mahjong.Core.Flow;
using Mahjong.Core.Rules;

namespace Mahjong.Session.Sync;

/// <summary>
/// 同构同步原语种类（D25 四类原语）。数值是协议与回放编码的一部分，已发布后不得改动。
/// </summary>
public enum SyncKind : byte
{
    /// <summary>同步随机标量（闭集 <see cref="SyncTag"/>）。</summary>
    SyncValue = 1,

    /// <summary>牌面身份唯一载体：就地揭示某槽位物理牌。</summary>
    CardReveal = 2,

    /// <summary>某决策点的唯一权威裁决（不携带牌面 id）。</summary>
    ActionAnswer = 3,

    /// <summary>座位托管与追帧状态控制。</summary>
    SeatControl = 4,
}

/// <summary>
/// 权威同步标量标签（闭集）。包含首局随机庄家与终局下发的回放种子；任何新增须同步递增 ProtocolVersion。
/// </summary>
public enum SyncTag : byte
{
    /// <summary>首局随机庄家座位（0–3）。</summary>
    Banker = 1,

    /// <summary>终局公开下发的 8B 回放种子（<c>ulong</c> 位模式），仅在终局前发布。</summary>
    ReplaySeed = 2,
}

/// <summary>物理牌揭示原因，用于区分私有手牌揭示与公开揭示的业务语义。</summary>
public enum RevealReason : byte
{
    /// <summary>发牌（私有）。</summary>
    Deal = 1,

    /// <summary>墙头正常摸牌（私有）。</summary>
    Draw = 2,

    /// <summary>墙尾杠补摸牌（私有）。</summary>
    KongDraw = 3,

    /// <summary>弃牌（公开）。</summary>
    Discard = 4,

    /// <summary>副露材料：碰/明杠/暗杠/补杠（公开）。</summary>
    MeldMaterial = 5,

    /// <summary>翻马（公开）。</summary>
    Horse = 6,

    /// <summary>胡牌或流局摊牌（公开）。</summary>
    Showdown = 7,

    /// <summary>翻鬼指示牌（公开）。</summary>
    JokerIndicator = 8,
}

/// <summary>座位控制原语子类型。</summary>
public enum SeatControlKind : byte
{
    /// <summary>座位在线/宽限/托管/离线状态，载荷值为 <see cref="Mahjong.Session.SeatState"/>。</summary>
    SeatState = 1,

    /// <summary>重连或中途观战追帧的表现层静默开关，载荷值为 <see cref="Sync.UiAttachMode"/>。</summary>
    UiAttachMode = 2,
}

/// <summary>追帧表现层静默模式。</summary>
public enum UiAttachMode : byte
{
    /// <summary>追帧静默：抑制 <see cref="IPresentationSink"/> 表现回调。</summary>
    Detached = 0,

    /// <summary>恢复表现：重新转发 <see cref="IPresentationSink"/> 表现回调。</summary>
    Attached = 1,
}

/// <summary>同步随机标量载荷；全员公开。</summary>
/// <param name="Tag">闭集标量标签。</param>
/// <param name="Value">权威标量值。</param>
/// <param name="AuthorityTick">产出该标量时的权威逻辑 tick。</param>
public readonly record struct SyncValuePayload(
    SyncTag Tag,
    long Value,
    long AuthorityTick);

/// <summary>牌面身份揭示载荷；牌面身份的唯一载体。</summary>
/// <param name="Zone">目标牌区种类。</param>
/// <param name="Seat">目标座位 0–3，公共区为 <see cref="ZoneId.PublicSeat"/>。</param>
/// <param name="Slot">目标槽位下标（插入序）。</param>
/// <param name="TileId">物理牌 id（1–136）。</param>
/// <param name="Reason">揭示原因。</param>
public readonly record struct CardRevealPayload(
    ZoneKind Zone,
    byte Seat,
    ushort Slot,
    ushort TileId,
    RevealReason Reason);

/// <summary>
/// 某决策点的唯一权威裁决载荷；全员公开。
/// 刻意不携带物理牌 id：牌面身份唯一由 <see cref="CardRevealPayload"/> 承载，补杠与出牌由 <see cref="Slot"/> 显式指明槽位。
/// </summary>
/// <param name="DecisionId">同构决策点编号。</param>
/// <param name="Seat">胜出或行动座位 0–3（全桌无人响应的 Pass 可记为公共或发起座，由流程层定口径）。</param>
/// <param name="Verb">裁决动词。</param>
/// <param name="Slot">手牌槽位（出牌或补杠时显式指明；其余动词为 0）。</param>
/// <param name="AuthorityTick">权威裁决时的逻辑 tick。</param>
public readonly record struct ActionAnswerPayload(
    long DecisionId,
    byte Seat,
    CommandVerb Verb,
    ushort Slot,
    long AuthorityTick);

/// <summary>座位托管或追帧控制载荷。</summary>
/// <param name="ControlKind">控制子类型。</param>
/// <param name="Seat">目标座位 0–3（观战追帧可用 <see cref="ZoneId.PublicSeat"/>）。</param>
/// <param name="Value">状态编码：<see cref="Mahjong.Session.SeatState"/> 或 <see cref="UiAttachMode"/>。</param>
public readonly record struct SeatControlPayload(
    SeatControlKind ControlKind,
    byte Seat,
    byte Value)
{
    /// <summary>构造座位状态控制载荷。</summary>
    public static SeatControlPayload ForSeatState(byte seat, SeatState state) =>
        new(SeatControlKind.SeatState, seat, (byte)state);

    /// <summary>构造追帧表现层静默开关载荷。</summary>
    public static SeatControlPayload ForUiAttachMode(byte seat, UiAttachMode mode) =>
        new(SeatControlKind.UiAttachMode, seat, (byte)mode);
}

/// <summary>
/// 单条同步记录（不可变值类型，AOT 兼容）：携带每条流独立连续递增的 <see cref="Seq"/> 与四选一载荷。
/// </summary>
public readonly record struct SyncRecord
{
    private SyncRecord(
        long seq,
        SyncKind kind,
        SyncValuePayload syncValue,
        CardRevealPayload cardReveal,
        ActionAnswerPayload actionAnswer,
        SeatControlPayload seatControl)
    {
        Seq = seq;
        Kind = kind;
        SyncValue = syncValue;
        CardReveal = cardReveal;
        ActionAnswer = actionAnswer;
        SeatControl = seatControl;
    }

    /// <summary>所属视角流内的连续序号（1..N）；入流前或带外控制可为 0。</summary>
    public long Seq { get; }

    /// <summary>同步原语种类。</summary>
    public SyncKind Kind { get; }

    /// <summary>当 <see cref="Kind"/> 为 <see cref="SyncKind.SyncValue"/> 时有效。</summary>
    public SyncValuePayload SyncValue { get; }

    /// <summary>当 <see cref="Kind"/> 为 <see cref="SyncKind.CardReveal"/> 时有效。</summary>
    public CardRevealPayload CardReveal { get; }

    /// <summary>当 <see cref="Kind"/> 为 <see cref="SyncKind.ActionAnswer"/> 时有效。</summary>
    public ActionAnswerPayload ActionAnswer { get; }

    /// <summary>当 <see cref="Kind"/> 为 <see cref="SyncKind.SeatControl"/> 时有效。</summary>
    public SeatControlPayload SeatControl { get; }

    /// <summary>创建 <see cref="SyncKind.SyncValue"/> 记录。</summary>
    public static SyncRecord FromSyncValue(in SyncValuePayload payload, long seq = 0) =>
        new(seq, SyncKind.SyncValue, payload, default, default, default);

    /// <summary>创建 <see cref="SyncKind.CardReveal"/> 记录。</summary>
    public static SyncRecord FromCardReveal(in CardRevealPayload payload, long seq = 0) =>
        new(seq, SyncKind.CardReveal, default, payload, default, default);

    /// <summary>创建 <see cref="SyncKind.ActionAnswer"/> 记录。</summary>
    public static SyncRecord FromActionAnswer(in ActionAnswerPayload payload, long seq = 0) =>
        new(seq, SyncKind.ActionAnswer, default, default, payload, default);

    /// <summary>创建 <see cref="SyncKind.SeatControl"/> 记录。</summary>
    public static SyncRecord FromSeatControl(in SeatControlPayload payload, long seq = 0) =>
        new(seq, SyncKind.SeatControl, default, default, default, payload);

    /// <summary>返回赋予指定 <paramref name="seq"/> 的副本。</summary>
    public SyncRecord WithSeq(long seq) =>
        new(seq, Kind, SyncValue, CardReveal, ActionAnswer, SeatControl);
}

/// <summary>
/// 镜像消费同步流时检测到顺序错位、序号不连续或字段不匹配（Desync）时立即抛出的异常。
/// </summary>
public sealed class SyncStreamMismatchException : Exception
{
    /// <summary>构造同步流失步异常。</summary>
    /// <param name="message">描述期望值与实际队头记录差异的诊断信息。</param>
    public SyncStreamMismatchException(string message)
        : base(message)
    {
    }

    /// <summary>构造带内部异常的同步流失步异常。</summary>
    /// <param name="message">诊断信息。</param>
    /// <param name="innerException">内部异常。</param>
    public SyncStreamMismatchException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
