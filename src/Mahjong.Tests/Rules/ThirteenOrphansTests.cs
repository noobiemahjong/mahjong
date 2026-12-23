using Mahjong.Core.Bot;
using Mahjong.Core.Rules;
using Mahjong.Tests.Bot;
using Mahjong.Tests.Content.Tables;
using Xunit;

namespace Mahjong.Tests.Rules;

/// <summary>
/// 十三幺（国士无双）契约测试：判定、听牌、技能优先级、Bot 决策与 13 倍计分（自摸/抢杠）。
/// </summary>
[Collection("table-catalog")]
public sealed class ThirteenOrphansTests
{
    private static readonly int[] ThirteenTypes = [0, 8, 9, 17, 18, 26, 27, 28, 29, 30, 31, 32, 33];

    private readonly WinChecker _checker;

    public ThirteenOrphansTests(TableCatalogFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        _checker = new WinChecker(fixture.Catalog);
    }

    private static int[] Ids(IEnumerable<TileType> types) => types.Select(type => (int)type.Id).ToArray();

    [Fact]
    public void IsThirteenOrphans_NullHand_Throws() =>
        Assert.Throws<ArgumentNullException>(() => _checker.IsThirteenOrphans(null!, default));

    [Fact]
    public void GetThirteenOrphansWinningTypes_NullHand_Throws() =>
        Assert.Throws<ArgumentNullException>(() => _checker.GetThirteenOrphansWinningTypes(null!, default));

    [Fact]
    public void IsThirteenOrphans_UnknownTile_Throws()
    {
        List<Tile> hand = WinCheckerTestData.Hand([.. ThirteenTypes, 0]);
        hand[0] = Tile.Unknown;

        Assert.Throws<InvalidOperationException>(() => _checker.IsThirteenOrphans(hand, WinCheckerTestData.NoJoker));
    }

    [Fact]
    public void IsThirteenOrphans_StandardNoJoker_ReturnsTrue()
    {
        List<Tile> hand = WinCheckerTestData.Hand([.. ThirteenTypes, 0]);

        Assert.True(_checker.IsThirteenOrphans(hand, WinCheckerTestData.NoJoker));
    }

    [Fact]
    public void IsThirteenOrphans_WithJokersIncludingRedDragon_ReturnsTrue()
    {
        // 红中(31) 作为鬼牌时可补缺失幺九（31 与 33）与将；无鬼时因两对(0,31)且缺 33 不成立。
        List<Tile> oneJoker = WinCheckerTestData.Hand(0, 8, 9, 17, 18, 26, 27, 28, 29, 30, 32, 0, 31, 31);
        Assert.True(_checker.IsThirteenOrphans(oneJoker, WinCheckerTestData.Joker));
        Assert.False(_checker.IsThirteenOrphans(oneJoker, WinCheckerTestData.NoJoker));

        // 4 张鬼牌补齐 4 个空缺（仍只包含幺九且至多 1 对）。
        List<Tile> fourJokers = WinCheckerTestData.Hand(0, 8, 9, 17, 18, 26, 27, 28, 29, 30, 31, 31, 31, 31);
        Assert.True(_checker.IsThirteenOrphans(fourJokers, WinCheckerTestData.Joker));
    }

    [Theory]
    [InlineData(1)]  // 二万（非幺九）
    [InlineData(13)] // 五筒（非幺九）
    [InlineData(20)] // 三条（非幺九）
    public void IsThirteenOrphans_RejectsNonOrphanTile(int nonOrphanType)
    {
        List<Tile> hand = WinCheckerTestData.Hand(0, 8, 9, 17, 18, 26, 27, 28, 29, 30, 32, 33, 31, nonOrphanType);

        Assert.False(_checker.IsThirteenOrphans(hand, WinCheckerTestData.Joker));
    }

    [Fact]
    public void IsThirteenOrphans_RejectsTwoPairsAndTripletAndWrongSize()
    {
        // 两对（0 与 8 各 2 张）
        List<Tile> twoPairs = WinCheckerTestData.Hand(0, 0, 8, 8, 9, 17, 18, 26, 27, 28, 29, 30, 32, 31);
        Assert.False(_checker.IsThirteenOrphans(twoPairs, WinCheckerTestData.Joker));

        // 三张同种（0 有 3 张）
        List<Tile> triplet = WinCheckerTestData.Hand(0, 0, 0, 8, 9, 17, 18, 26, 27, 28, 29, 30, 32, 31);
        Assert.False(_checker.IsThirteenOrphans(triplet, WinCheckerTestData.Joker));

        // 13 张非 14 张
        List<Tile> thirteen = WinCheckerTestData.Hand(ThirteenTypes);
        Assert.False(_checker.IsThirteenOrphans(thirteen, WinCheckerTestData.NoJoker));
    }

    [Fact]
    public void GetThirteenOrphansWinningTypes_ThirteenWayWait_AndSingleWait()
    {
        List<Tile> thirteenWay = WinCheckerTestData.Hand(ThirteenTypes);
        Assert.Equal(ThirteenTypes, Ids(_checker.GetThirteenOrphansWinningTypes(thirteenWay, WinCheckerTestData.NoJoker)));

        // 有对子(0)缺 33（白）
        List<Tile> singleWait = WinCheckerTestData.Hand(0, 0, 8, 9, 17, 18, 26, 27, 28, 29, 30, 31, 32);
        Assert.Equal([33], Ids(_checker.GetThirteenOrphansWinningTypes(singleWait, WinCheckerTestData.NoJoker)));
    }

    [Fact]
    public void GetThirteenOrphansWinningTypes_MatchesIsThirteenOrphansBruteForce()
    {
        int[][] hands =
        [
            ThirteenTypes,
            [0, 0, 8, 9, 17, 18, 26, 27, 28, 29, 30, 31, 32],
            [0, 8, 9, 17, 18, 26, 27, 28, 29, 30, 32, 33, 31],
            [0, 0, 8, 9, 17, 18, 26, 27, 28, 29, 32, 31, 31],
            [31, 31, 31, 31, 0, 8, 9, 17, 18, 26, 27, 28, 29],
        ];
        foreach (TileType joker in new[] { WinCheckerTestData.NoJoker, WinCheckerTestData.Joker })
        {
            foreach (int[] typeIds in hands)
            {
                List<Tile> hand = WinCheckerTestData.Hand(typeIds);
                var expected = new List<int>();
                for (int typeId = 0; typeId < 34; typeId++)
                {
                    if (typeIds.Count(id => id == typeId) >= 4)
                    {
                        continue;
                    }

                    List<Tile> full = [.. hand, RulesTestData.Physical(typeId, 3)];
                    if (_checker.IsThirteenOrphans(full, joker))
                    {
                        expected.Add(typeId);
                    }
                }

                Assert.Equal(expected, Ids(_checker.GetThirteenOrphansWinningTypes(hand, joker)));
            }
        }
    }

    [Fact]
    public void TenpaiAnalyzer_IncludesThirteenOrphansWaits()
    {
        var analyzer = new TenpaiAnalyzer(_checker);
        List<Tile> hand = WinCheckerTestData.Hand(ThirteenTypes);

        IReadOnlyList<TileType> waits = analyzer.GetWaits(hand, Array.Empty<Meld>(), WinCheckerTestData.NoJoker);
        Assert.Equal(ThirteenTypes, Ids(waits));
    }

    [Fact]
    public void SkillAndVerifier_PrioritizeThirteenOrphansOverSelfDrawn()
    {
        var state = new GameState();
        SkillTestData.FillHand(state, 0, [.. WinCheckerTestData.Hand([.. ThirteenTypes, 0])]);
        var verifier = new CardAndSkillVerifier(_checker, WinCheckerTestData.NoJoker);
        var orphanSkill = new SelfDrawnWith13OrphansSkill(_checker, WinCheckerTestData.NoJoker);
        var selfDrawnSkill = new SelfDrawnSkill(_checker, WinCheckerTestData.NoJoker);
        SkillContext ctx = SkillTestData.Context(state, 0);

        Assert.Equal(SkillId.SelfDrawnWith13Orphans, orphanSkill.Id);
        Assert.True(orphanSkill.Validate(ctx));
        orphanSkill.Commit(ctx);
        Assert.False(selfDrawnSkill.Validate(ctx));
        Assert.True(verifier.Verify(state, state.Players[0], SkillId.SelfDrawnWith13Orphans, null, null));
        Assert.False(verifier.Verify(state, state.Players[0], SkillId.SelfDrawn, null, null));
        Assert.False(verifier.Verify(state, state.Players[0], SkillId.SelfDrawnWith7Pairs, null, null));
    }

    [Theory]
    [InlineData(false, 52, 156)]
    [InlineData(true, 26, 78)]
    public void ScoreManager_ApplyThirteenOrphansSelfDrawn_Uses13xMultiplier(bool hasJoker, short per, short win)
    {
        var scores = new ScoreManager();
        scores.ApplyThirteenOrphansSelfDrawn(winnerSeat: 1, hasJoker: hasJoker);

        Assert.Equal(new short[] { (short)-per, win, (short)-per, (short)-per }, scores.RoundDelta.ToArray());
        ScoreActionType expected = ScoreActionType.SelfDrawn | ScoreActionType.ThirteenOrphans;
        if (!hasJoker)
        {
            expected |= ScoreActionType.NoJoker;
        }

        Assert.Equal(expected, scores.RoundActionType);
        Assert.Equal(expected, scores.SeatActionTypes[1]);
    }

    [Fact]
    public void ScoreManager_ApplyThirteenOrphansSelfDrawn_AllowsOtherSeatKong()
    {
        var scores = new ScoreManager();
        scores.ApplyKong(seat: 0, MeldKind.KongConcealed);
        scores.ApplyThirteenOrphansSelfDrawn(winnerSeat: 2, hasJoker: false);

        Assert.Equal(new short[] { -46, -54, 154, -54 }, scores.RoundDelta.ToArray());
        Assert.Equal(
            ScoreActionType.ConcealedKong | ScoreActionType.SelfDrawn | ScoreActionType.ThirteenOrphans | ScoreActionType.NoJoker,
            scores.RoundActionType);
    }

    [Theory]
    [InlineData(false, 156)]
    [InlineData(true, 78)]
    public void ScoreManager_ApplyRobbingKong_ThirteenOrphans(bool hasJoker, short total)
    {
        var scores = new ScoreManager();
        int basePer = (hasJoker ? 2 : 4) * 13;
        scores.ApplyRobbingKong(winnerSeat: 2, robbedSeat: 3, basePer: basePer, sevenPairs: false, thirteenOrphans: true);

        Assert.Equal(new short[] { 0, 0, total, (short)-total }, scores.RoundDelta.ToArray());
        Assert.Equal(
            ScoreActionType.RobbingTheKong | ScoreActionType.ThirteenOrphans,
            scores.SeatActionTypes[2]);
        Assert.Equal(ScoreActionType.RobbingTheKongPayForEveryone, scores.SeatActionTypes[3]);
    }

    [Fact]
    public void ScoreManager_ApplyRobbingKong_RejectsSevenPairsAndThirteenOrphansTogether()
    {
        var scores = new ScoreManager();

        Assert.Throws<InvalidOperationException>(
            () => scores.ApplyRobbingKong(0, 1, 4, sevenPairs: true, thirteenOrphans: true));
    }

    [Fact]
    public void SimpleBotPolicy_ChoosesThirteenOrphansBeforeSevenPairsAndSelfDrawn()
    {
        var wins = new ProgrammableWinChecker
        {
            ThirteenOrphans = true,
            SevenPairs = true,
            Win = true,
        };
        var state = new GameState { CurrentSeat = 0 };
        SkillTestData.FillHand(state, 0, [.. WinCheckerTestData.Hand([.. ThirteenTypes, 0])]);
        var policy = new SimpleBotPolicy(wins, new CardAndSkillVerifier(wins, WinCheckerTestData.NoJoker));
        var ctx = new BotContext(
            state,
            state.Players[0],
            [SkillId.SelfDrawn, SkillId.SelfDrawnWith7Pairs, SkillId.SelfDrawnWith13Orphans],
            new Pcg32(1));

        BotDecision decision = policy.Decide(ctx);
        Assert.Equal(SkillId.SelfDrawnWith13Orphans, decision.Skill);
        Assert.Null(decision.Card);
    }

    [Fact]
    public void RoundController_ScoresThirteenOrphansWith13x()
    {
        var rng = new FirstValueRandomSource(0, 42);
        var controller = new RoundController(_checker, rng, WinCheckerTestData.NoJoker);
        var state = new GameState();

        // 使用 StubWinChecker 覆盖 RoundController 的分支优先级与结算调用。
        var stub = new StubWinChecker { ThirteenOrphans = true, SevenPairs = true, Win = true };
        var stubController = new RoundController(stub, new FirstValueRandomSource(0, 42), WinCheckerTestData.NoJoker);
        RoundResult result = stubController.RunRound(state, [RoundCommand.Win(0)]);

        Assert.Equal(0, result.WinnerSeat);
        Assert.Equal(new short[] { 156, -52, -52, -52 }, result.ScoreDelta.ToArray());
        Assert.Equal(
            ScoreActionType.SelfDrawn | ScoreActionType.ThirteenOrphans | ScoreActionType.NoJoker,
            result.ActionType);
        Assert.Equal(["IsThirteenOrphans"], stub.Calls);
        Assert.NotNull(controller);
    }
}
