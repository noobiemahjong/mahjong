using Mahjong.Client.View;
using Mahjong.Core.Rules;

namespace Mahjong.Client.UI;

/// <summary>单局结算顶部横幅种类。</summary>
public enum RoundResultBannerKind : byte
{
    Win = 0,
    Lose = 1,
    Draw = 2,
}

/// <summary>单局结算弹窗内的一条行为标签（按视觉色调分类）。</summary>
public enum SettlementTagTone : byte
{
    Win = 0,
    Kong = 1,
    Penalty = 2,
    Bonus = 3,
}

/// <summary>单局结算行内的一个行为标签。</summary>
public readonly record struct SettlementActionTag(string Text, SettlementTagTone Tone);

/// <summary>单局结算弹窗内的一行玩家数据（纯快照，不引用 Session）。</summary>
public sealed record RoundSettlementRow(
    byte Seat,
    byte RelativeSeat,
    string Name,
    ushort AvatarId,
    bool IsBanker,
    bool IsWinner,
    short ScoreDelta,
    short TotalScore,
    IReadOnlyList<SettlementActionTag> ActionTags,
    IReadOnlyList<MeldGroupView> MeldGroups,
    IReadOnlyList<TileView> HandTiles,
    TileView? WinningTile,
    bool IsBot = false);

/// <summary>单局结算弹窗数据快照。</summary>
public sealed record RoundSettlementData(
    byte RoundNo,
    RoundResultBannerKind BannerKind,
    IReadOnlyList<RoundSettlementRow> Rows,
    IReadOnlyList<TileView> Horses,
    bool IsLan,
    bool IsSpectator,
    int CountdownSeconds,
    bool IsFinalRound = false);

/// <summary>终局大结算弹窗内的一行排名数据。</summary>
public sealed record GameSettlementRow(
    int Rank,
    byte Seat,
    string Name,
    ushort AvatarId,
    short TotalScore,
    bool IsSelf,
    bool IsBot = false);

/// <summary>终局大结算弹窗数据快照。</summary>
public sealed record GameSettlementData(
    bool IsPositive,
    IReadOnlyList<GameSettlementRow> Rows,
    bool ShowRestart,
    string RestartButtonText = "再来一局",
    bool ShowBack = true);

/// <summary>单局结算行为标签组装辅助（纯函数，无反射、AOT 安全）。</summary>
public static class SettlementTagBuilder
{
    /// <summary>
    /// 按固定可读顺序将单座 <see cref="ScoreActionType"/> 与中马张数转为行内胶囊标签。
    /// 流局时传入 <see cref="ScoreActionType.None"/> 与 0 返回空列表。
    /// </summary>
    public static IReadOnlyList<SettlementActionTag> Build(ScoreActionType seatFlags, int horseHitCount)
    {
        if (seatFlags == ScoreActionType.None && horseHitCount <= 0)
        {
            return Array.Empty<SettlementActionTag>();
        }

        var tags = new List<SettlementActionTag>(8);
        if ((seatFlags & ScoreActionType.SelfDrawn) != 0)
        {
            tags.Add(new SettlementActionTag("自摸", SettlementTagTone.Win));
        }

        if ((seatFlags & ScoreActionType.RobbingTheKong) != 0)
        {
            tags.Add(new SettlementActionTag("抢杠胡", SettlementTagTone.Win));
        }

        if ((seatFlags & ScoreActionType.ThirteenOrphans) != 0)
        {
            tags.Add(new SettlementActionTag("十三幺", SettlementTagTone.Win));
        }

        if ((seatFlags & ScoreActionType.SevenPairs) != 0)
        {
            tags.Add(new SettlementActionTag("七对", SettlementTagTone.Win));
        }

        if ((seatFlags & ScoreActionType.KongUpFlower) != 0)
        {
            tags.Add(new SettlementActionTag("杠上开花", SettlementTagTone.Win));
        }

        if ((seatFlags & ScoreActionType.NoJoker) != 0)
        {
            tags.Add(new SettlementActionTag("无鬼", SettlementTagTone.Bonus));
        }

        if ((seatFlags & ScoreActionType.DealerStreak) != 0)
        {
            tags.Add(new SettlementActionTag("连庄", SettlementTagTone.Bonus));
        }

        if ((seatFlags & ScoreActionType.FollowingTheBanker) != 0)
        {
            tags.Add(new SettlementActionTag("破庄", SettlementTagTone.Bonus));
        }

        if ((seatFlags & ScoreActionType.HorseWinner) != 0 || horseHitCount > 0)
        {
            string label = horseHitCount > 1 ? $"中马×{horseHitCount}" : "中马";
            tags.Add(new SettlementActionTag(label, SettlementTagTone.Bonus));
        }

        if ((seatFlags & ScoreActionType.ExposedKong) != 0)
        {
            tags.Add(new SettlementActionTag("明杠", SettlementTagTone.Kong));
        }

        if ((seatFlags & ScoreActionType.ConcealedKong) != 0)
        {
            tags.Add(new SettlementActionTag("暗杠", SettlementTagTone.Kong));
        }

        if ((seatFlags & ScoreActionType.KongSupplement) != 0)
        {
            tags.Add(new SettlementActionTag("补杠", SettlementTagTone.Kong));
        }

        if ((seatFlags & ScoreActionType.RobbingTheKongPayForEveryone) != 0)
        {
            tags.Add(new SettlementActionTag("抢杠包三家", SettlementTagTone.Penalty));
        }

        if ((seatFlags & ScoreActionType.KongUpFlowerPayForEveryone) != 0)
        {
            tags.Add(new SettlementActionTag("杠开包三家", SettlementTagTone.Penalty));
        }

        if ((seatFlags & ScoreActionType.TwelveCardsConceded) != 0)
        {
            tags.Add(new SettlementActionTag("12张包三家", SettlementTagTone.Penalty));
        }

        if ((seatFlags & ScoreActionType.FollowDiscard) != 0)
        {
            tags.Add(new SettlementActionTag("被跟庄", SettlementTagTone.Penalty));
        }

        return tags;
    }

    /// <summary>将摊牌视图拆分为已排序常规手牌与赢家最后一张胡牌。</summary>
    public static (IReadOnlyList<TileView> HandTiles, TileView? WinningTile) SplitWinningTile(
        IReadOnlyList<TileView> revealedTiles,
        bool isWinner)
    {
        if (revealedTiles.Count == 0)
        {
            return (Array.Empty<TileView>(), null);
        }

        if (!isWinner)
        {
            return (revealedTiles, null);
        }

        int lastIndex = revealedTiles.Count - 1;
        TileView winning = revealedTiles[lastIndex];
        if (!winning.IsWinning)
        {
            return (revealedTiles, null);
        }

        if (lastIndex == 0)
        {
            return (Array.Empty<TileView>(), winning);
        }

        var hand = new TileView[lastIndex];
        for (int index = 0; index < lastIndex; index++)
        {
            hand[index] = revealedTiles[index];
        }

        return (hand, winning);
    }
}
