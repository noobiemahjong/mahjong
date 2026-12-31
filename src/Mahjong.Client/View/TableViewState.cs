using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;

namespace Mahjong.Client.View;

/// <summary>牌的可展示快照：物理牌 id、ASCII 标签、鬼牌标记与逻辑牌种；不含规则层其它字段。</summary>
public readonly record struct TileView(
    ushort Id,
    string Label,
    bool IsJoker,
    TileType Type = default,
    bool IsBack = false,
    bool IsWinning = false);

/// <summary>一组副露的展示快照：种类、其中 3–4 张牌（暗杠前三张标记牌背）与目标在当前视角下的屏幕相对座位（无目标为 <see cref="Meld.NoTargetSeat"/>）。</summary>
public sealed record MeldGroupView(
    MeldKind Kind,
    IReadOnlyList<TileView> Tiles,
    byte TargetRelativeSeat = Meld.NoTargetSeat);

/// <summary>局间结算阶段玩家头像旁的胶囊徽章状态。</summary>
public enum RoundContinueBadge : byte
{
    /// <summary>不显示（非等待期或 Bot / 托管 / 离线）。</summary>
    None = 0,

    /// <summary>仍在查看局间结算弹窗。</summary>
    Settling = 1,

    /// <summary>已点击「继续」，等待其他玩家。</summary>
    Ready = 2,
}

/// <summary>
/// 一个座位的展示快照。相对座位 0 是自己、1 下家、2 对家、3 上家；
/// 他人手牌默认只暴露张数；回放全景把真牌面放 <see cref="HandTiles"/>，本地对局恒为空集合。
/// <see cref="RevealedTiles"/> 是该座已公开揭示的手牌，会话投影恒空，由消费 `0x1B Reveal` 的下游填充（T-4/T-5）；
/// <see cref="SeatState"/>/<see cref="IsOnline"/> 取会话的座位状态视图。
/// </summary>
public sealed record PlayerView(
    byte Seat,
    byte RelativeSeat,
    string Name,
    short Score,
    bool IsBanker,
    bool IsCurrent,
    int HandCount,
    IReadOnlyList<TileView> Melds,
    IReadOnlyList<TileView> Discards,
    IReadOnlyList<TileView> HandTiles,
    IReadOnlyList<TileView> RevealedTiles,
    SeatState SeatState,
    bool IsOnline,
    ushort AvatarId = 1,
    IReadOnlyList<MeldGroupView>? MeldGroups = null,
    ushort? LastDrawnTileId = null,
    bool HasDrawnTile = false,
    RoundContinueBadge RoundContinueBadge = RoundContinueBadge.None,
    bool IsBot = false);

/// <summary>自己手牌的展示项：展示序号与手牌域真实槽位分离，提交命令必须用 <see cref="HandSlot"/>。</summary>
public readonly record struct HandTileView(
    ushort Id,
    string Label,
    bool IsJoker,
    int HandSlot,
    TileType Type = default);

/// <summary>一帧的牌桌快照：由权威 GameState 与开放请求投影得到，视图只读它、不读会话。</summary>
public sealed record TableViewState(
    byte RoundNo,
    byte ViewerSeat,
    ushort WallCount,
    IReadOnlyList<PlayerView> Players,
    IReadOnlyList<HandTileView> Hand,
    ushort? SelectedTileId,
    IReadOnlyList<CommandVerb> EnabledActions,
    string StatusLine,
    IReadOnlyList<TileView>? HorseTiles = null,
    ushort? LastDiscardTileId = null,
    int CountdownSeconds = -1,
    string? SpectatorModeLabel = null,
    TenpaiHint? Tenpai = null,
    byte TotalRounds = 8,
    TileView? JokerTile = null,
    TileView? JokerIndicatorTile = null,
    bool IsRobbingKongPrompt = false);

/// <summary>听牌提示阶段：打出前（14 张折算）与打出后等待（13 张折算）。</summary>
public enum TenpaiPhase
{
    /// <summary>轮到己方出牌：<see cref="TenpaiHint.DiscardHints"/> 有值。</summary>
    Discarding,

    /// <summary>己方已出牌处于听牌：<see cref="TenpaiHint.Waits"/> 有值。</summary>
    Waiting,
}

/// <summary>一种听牌：牌种、当前剩余张数与是否鬼牌牌种。</summary>
public readonly record struct TenpaiWait(TileType Type, int Remaining, bool IsJoker);

/// <summary>
/// 己方听牌提示快照；无听牌时 <see cref="TableViewState.Tenpai"/> 为 null。
/// <see cref="Signature"/> 由阶段、各听牌牌种与剩余张数折算，供牌桌重绘差分。
/// </summary>
public sealed record TenpaiHint(
    TenpaiPhase Phase,
    IReadOnlyDictionary<ushort, IReadOnlyList<TenpaiWait>> DiscardHints,
    IReadOnlyList<TenpaiWait> Waits,
    int Signature,
    bool IsAnyWait = false,
    IReadOnlySet<ushort>? AnyDiscardTypes = null);
