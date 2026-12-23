using Mahjong.Core.Rules;
using Xunit;

namespace Mahjong.Tests.Rules;

/// <summary>
/// 逐座行为标记契约：<see cref="ScoreManager.SeatActionTypes"/> 按归属精确记录赢家、杠家与承包者标记，
/// 互不串座；RollbackRound/Release 清零；<see cref="RoundResult.SeatActionTypes"/> 快照不可变。
/// </summary>
public sealed class SeatActionTypesTests
{
    [Fact]
    public void ApplySelfDrawnAndKong_RecordsPerSeatWithoutCrossContamination()
    {
        ScoreManager scores = new();

        scores.ApplyKong(1, MeldKind.KongExposed, sourceSeat: 3);
        scores.ApplyKong(2, MeldKind.KongConcealed);
        scores.ApplyKong(0, MeldKind.KongSupplement);
        scores.ApplySelfDrawn(winnerSeat: 2, hasJoker: false, sevenPairs: false, kongUpFlower: true);
        scores.ApplyFollowingTheBanker(winnerSeat: 2, bankerSeat: 0, amount: 1);
        scores.ApplyHorseBonus(winnerSeat: 2, horseBonus: 1);

        Assert.Equal(ScoreActionType.KongSupplement, scores.SeatActionTypes[0]);
        Assert.Equal(ScoreActionType.ExposedKong, scores.SeatActionTypes[1]);
        Assert.Equal(
            ScoreActionType.ConcealedKong
                | ScoreActionType.SelfDrawn
                | ScoreActionType.NoJoker
                | ScoreActionType.KongUpFlower
                | ScoreActionType.FollowingTheBanker
                | ScoreActionType.HorseWinner,
            scores.SeatActionTypes[2]);
        Assert.Equal(ScoreActionType.None, scores.SeatActionTypes[3]);
    }

    [Fact]
    public void ApplySevenPairsAndDealerStreak_AssignsOnlyToOwner()
    {
        ScoreManager scores = new();

        scores.ApplySevenPairsSelfDrawn(winnerSeat: 3, hasJoker: true);
        scores.ApplyDealerStreak(bankerSeat: 3, bonus: 2);

        Assert.Equal(ScoreActionType.None, scores.SeatActionTypes[0]);
        Assert.Equal(ScoreActionType.None, scores.SeatActionTypes[1]);
        Assert.Equal(ScoreActionType.None, scores.SeatActionTypes[2]);
        Assert.Equal(
            ScoreActionType.SelfDrawn | ScoreActionType.SevenPairs | ScoreActionType.DealerStreak,
            scores.SeatActionTypes[3]);
    }

    [Fact]
    public void ApplyRobbingKong_SplitsWinnerAndPayerFlags()
    {
        ScoreManager scores = new();

        scores.ApplyRobbingKong(winnerSeat: 1, robbedSeat: 2, basePer: 4, sevenPairs: true);

        Assert.Equal(ScoreActionType.None, scores.SeatActionTypes[0]);
        Assert.Equal(ScoreActionType.RobbingTheKong | ScoreActionType.SevenPairs, scores.SeatActionTypes[1]);
        Assert.Equal(ScoreActionType.RobbingTheKongPayForEveryone, scores.SeatActionTypes[2]);
        Assert.Equal(ScoreActionType.None, scores.SeatActionTypes[3]);
    }

    [Fact]
    public void ApplyKongUpFlowerContract_SplitsWinnerAndPayerFlags()
    {
        ScoreManager scores = new();

        scores.ApplyKongUpFlowerContract(winnerSeat: 0, payerSeat: 3, basePer: 4, hasJoker: false, sevenPairs: false);

        Assert.Equal(
            ScoreActionType.SelfDrawn | ScoreActionType.KongUpFlower | ScoreActionType.NoJoker,
            scores.SeatActionTypes[0]);
        Assert.Equal(ScoreActionType.None, scores.SeatActionTypes[1]);
        Assert.Equal(ScoreActionType.None, scores.SeatActionTypes[2]);
        Assert.Equal(ScoreActionType.KongUpFlowerPayForEveryone, scores.SeatActionTypes[3]);
    }

    [Fact]
    public void ApplyTwelveCardsContract_SplitsWinnerAndPayerFlags()
    {
        ScoreManager scores = new();

        scores.ApplyTwelveCardsContract(winnerSeat: 2, payerSeat: 1, basePer: 2, hasJoker: true);

        Assert.Equal(ScoreActionType.None, scores.SeatActionTypes[0]);
        Assert.Equal(ScoreActionType.TwelveCardsConceded, scores.SeatActionTypes[1]);
        Assert.Equal(ScoreActionType.SelfDrawn, scores.SeatActionTypes[2]);
        Assert.Equal(ScoreActionType.None, scores.SeatActionTypes[3]);
    }

    [Fact]
    public void RollbackAndRelease_ClearSeatActionTypes()
    {
        ScoreManager scores = new();

        scores.ApplyKong(1, MeldKind.KongConcealed);
        Assert.Equal(ScoreActionType.ConcealedKong, scores.SeatActionTypes[1]);
        scores.RollbackRound();
        Assert.All(scores.SeatActionTypes, flags => Assert.Equal(ScoreActionType.None, flags));

        scores.ApplySelfDrawn(0, hasJoker: true, sevenPairs: false, kongUpFlower: false);
        scores.Release();
        Assert.All(scores.SeatActionTypes, flags => Assert.Equal(ScoreActionType.None, flags));
    }

    [Fact]
    public void RoundResult_SeatActionTypes_CopiesSnapshotDefaultsAndValidatesLength()
    {
        short[] zeros = [0, 0, 0, 0];
        ScoreActionType[] source = [ScoreActionType.SelfDrawn, ScoreActionType.ExposedKong, ScoreActionType.None, ScoreActionType.None];

        RoundResult withActions = new(1, 0, 0, ScoreActionType.SelfDrawn | ScoreActionType.ExposedKong, zeros, zeros, source);
        source[0] = ScoreActionType.None;
        Assert.Equal(ScoreActionType.SelfDrawn, withActions.SeatActionTypes[0]);
        Assert.Equal(ScoreActionType.ExposedKong, withActions.SeatActionTypes[1]);

        RoundResult defaulted = new(1, 0, RoundResult.NoWinnerSeat, ScoreActionType.None, zeros, zeros);
        Assert.Equal(4, defaulted.SeatActionTypes.Count);
        Assert.All(defaulted.SeatActionTypes, flags => Assert.Equal(ScoreActionType.None, flags));

        Assert.Throws<ArgumentException>(() =>
            new RoundResult(1, 0, 0, ScoreActionType.None, zeros, zeros, [ScoreActionType.None]));
    }
}
