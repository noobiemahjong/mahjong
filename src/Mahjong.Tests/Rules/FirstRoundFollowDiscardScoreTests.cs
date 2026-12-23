using Mahjong.Core.Rules;
using Xunit;

namespace Mahjong.Tests.Rules;

/// <summary>
/// 首轮跟庄（四家连续打同牌种，庄家赔三家）计分账本单元测试。
/// </summary>
public sealed class FirstRoundFollowDiscardScoreTests
{
    [Fact]
    public void ApplyFirstRoundFollowDiscard_PaysThreeSeatsAndMarksBanker()
    {
        var scores = new ScoreManager();
        scores.ApplyFirstRoundFollowDiscard(bankerSeat: 2, amount: 1);

        Assert.Equal(new short[] { 1, 1, -3, 1 }, scores.RoundDelta.ToArray());
        Assert.Equal(0, scores.RoundDelta.Sum(v => v));
        Assert.Equal(ScoreActionType.FollowDiscard, scores.RoundActionType);
        Assert.Equal(ScoreActionType.None, scores.SeatActionTypes[0]);
        Assert.Equal(ScoreActionType.None, scores.SeatActionTypes[1]);
        Assert.Equal(ScoreActionType.FollowDiscard, scores.SeatActionTypes[2]);
        Assert.Equal(ScoreActionType.None, scores.SeatActionTypes[3]);
    }

    [Fact]
    public void ApplyFirstRoundFollowDiscard_StacksWithSelfDrawnWin()
    {
        var scores = new ScoreManager();
        scores.ApplyFirstRoundFollowDiscard(bankerSeat: 0, amount: 1);
        scores.ApplySelfDrawn(winnerSeat: 1, hasJoker: true, sevenPairs: false, kongUpFlower: false);
        scores.ApplyFollowingTheBanker(winnerSeat: 1, bankerSeat: 0, amount: 1);

        Assert.Equal(new short[] { -6, 8, -1, -1 }, scores.RoundDelta.ToArray());
        Assert.Equal(
            ScoreActionType.FollowDiscard | ScoreActionType.SelfDrawn | ScoreActionType.FollowingTheBanker,
            scores.RoundActionType);
        Assert.Equal(ScoreActionType.FollowDiscard, scores.SeatActionTypes[0]);
        Assert.Equal(ScoreActionType.SelfDrawn | ScoreActionType.FollowingTheBanker, scores.SeatActionTypes[1]);
    }

    [Fact]
    public void ApplyFirstRoundFollowDiscard_ZeroAmount_DoesNotWriteOrSetFlag()
    {
        var scores = new ScoreManager();
        scores.ApplyFirstRoundFollowDiscard(bankerSeat: 0, amount: 0);

        Assert.Equal(new short[] { 0, 0, 0, 0 }, scores.RoundDelta.ToArray());
        Assert.Equal(ScoreActionType.None, scores.RoundActionType);
        Assert.All(scores.SeatActionTypes, f => Assert.Equal(ScoreActionType.None, f));
    }

    [Fact]
    public void ApplyFirstRoundFollowDiscard_InvalidArguments_ThrowWithoutMutation()
    {
        var scores = new ScoreManager();
        scores.Apply(0, 2, ScoreActionType.None);

        Assert.Throws<ArgumentOutOfRangeException>(() => scores.ApplyFirstRoundFollowDiscard(bankerSeat: 4, amount: 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => scores.ApplyFirstRoundFollowDiscard(bankerSeat: 0, amount: -1));

        Assert.Equal(new short[] { 2, 0, 0, 0 }, scores.RoundDelta.ToArray());
        Assert.Equal(ScoreActionType.None, scores.RoundActionType);
    }
}
