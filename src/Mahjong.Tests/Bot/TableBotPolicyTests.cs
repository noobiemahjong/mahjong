using Mahjong.Core.Bot;
using Mahjong.Core.Content;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Rules;
using Mahjong.Tests.Support;
using Xunit;

namespace Mahjong.Tests.Bot;

/// <summary>
/// <see cref="TableBotPolicy"/> 契约与策略测试：构造/异常边界、自己回合优先级（七对→自摸→杠→最优牌效出牌）、
/// 听牌与可见剩余张数加权、死听不压活听、响应窗口有益碰杠/无益过、确定性、不消费 Random、不改局面。
/// </summary>
[Collection("table-catalog")]
public sealed class TableBotPolicyTests
{
    private readonly TableCatalogFixture _fixture;
    private readonly WinChecker _wins;
    private readonly CardAndSkillVerifier _verifier;
    private readonly TableBotPolicy _policy;

    public TableBotPolicyTests(TableCatalogFixture fixture)
    {
        _fixture = fixture;
        _wins = new WinChecker(fixture.Catalog);
        _verifier = new CardAndSkillVerifier(_wins, BotTestSupport.Joker);
        _policy = new TableBotPolicy(fixture.Catalog, _wins, _verifier, BotTestSupport.Joker);
    }

    [Fact]
    public void Constructor_RejectsNullArguments()
    {
        Assert.Throws<ArgumentNullException>(() => new TableBotPolicy(null!, _wins, _verifier));
        Assert.Throws<ArgumentNullException>(() => new TableBotPolicy(_fixture.Catalog, null!, _verifier));
        Assert.Throws<ArgumentNullException>(() => new TableBotPolicy(_fixture.Catalog, _wins, null!));
    }

    [Fact]
    public void Decide_RejectsNullAndInvalidContext()
    {
        Assert.Throws<ArgumentNullException>(() => _policy.Decide(null!));

        GameState state = BotTestSupport.DiscardBoard14();
        state.CurrentSeat = 1;
        var ctx = new BotContext(state, state.Players[0], [], new ThrowingRandom());
        Assert.Throws<InvalidOperationException>(() => _policy.Decide(ctx));

        GameState board13 = BotTestSupport.ThrowBoard13();
        var ctx13 = new BotContext(board13, board13.Players[0], [], new ThrowingRandom());
        Assert.Throws<InvalidOperationException>(() => _policy.Decide(ctx13));
    }

    [Fact]
    public void Turn_SevenPairsWinsOverRegularWinAndDiscard()
    {
        // 七对：1万×2, 2万×2, 3万×2, 1筒×2, 2筒×2, 3筒×2, 东×2（共 14 张）
        GameState state = BotTestSupport.NewState();
        BotTestSupport.FillHand(state, 0, [.. BotTestSupport.Hand(0, 0, 1, 1, 2, 2, 9, 9, 10, 10, 18, 18, 27, 27)]);
        var ctx = new BotContext(
            state,
            state.Players[0],
            [SkillId.SelfDrawn, SkillId.SelfDrawnWith7Pairs, SkillId.Kong],
            new ThrowingRandom());

        BotDecision decision = _policy.Decide(ctx);
        Assert.Equal(SkillId.SelfDrawnWith7Pairs, decision.Skill);
        Assert.Null(decision.Card);
    }

    [Fact]
    public void Turn_RegularWinChosenWhenLegal()
    {
        // 普通自摸：123万 456万 789万 111筒 东×2
        GameState state = BotTestSupport.NewState();
        BotTestSupport.FillHand(state, 0, [.. BotTestSupport.Hand(0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 9, 9, 27, 27)]);
        var ctx = new BotContext(
            state,
            state.Players[0],
            [SkillId.SelfDrawn, SkillId.SelfDrawnWith7Pairs],
            new ThrowingRandom());

        BotDecision decision = _policy.Decide(ctx);
        Assert.Equal(SkillId.SelfDrawn, decision.Skill);
        Assert.Null(decision.Card);
    }

    [Fact]
    public void Turn_NeverDiscardsJoker_AndSelectsLiveTenpaiDiscard()
    {
        // 123万 456万 789万 111筒 + 东(27) + 中(31鬼牌) + 白(33) -> 打出 白(33) 保留东+鬼牌双听（或者打东保留白+鬼牌）
        // 构造更明确的活听：123万 456万 789万 11筒 22筒 + 北(30) + 西(29)，弃掉 3 个北在场可见 -> 必打北(30)留下听口更好的西(29)
        GameState state = BotTestSupport.NewState();
        BotTestSupport.FillHand(state, 0, [.. BotTestSupport.Hand(0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 9, 10, 10, 30)]);
        // 改为 123万 456万 789万 11筒 + 东(27) + 西(29) + 北(30) 共14张
        state = BotTestSupport.NewState();
        BotTestSupport.FillHand(state, 0, [.. BotTestSupport.Hand(0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 9, 10, 29, 30)]);
        // 更简单：123万 456万 789万 12筒(双面听0/3) + 11条 + 北(30)
        state = BotTestSupport.NewState();
        BotTestSupport.FillHand(state, 0, [.. BotTestSupport.Hand(0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 18, 18, 30)]);
        var ctx = new BotContext(state, state.Players[0], [], new ThrowingRandom());

        BotDecision decision = _policy.Decide(ctx);
        Assert.Null(decision.Skill);
        Assert.NotNull(decision.Card);
        Assert.Equal(30, decision.Card!.Value.Type.Id);
        Assert.True(_verifier.Verify(state, state.Players[0], null, decision.Card, null));

        // 鬼牌绝不打出
        GameState jokerState = BotTestSupport.NewState();
        BotTestSupport.FillHand(jokerState, 0, [.. BotTestSupport.Hand(31, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 18, 30)]);
        var jokerCtx = new BotContext(jokerState, jokerState.Players[0], [], new ThrowingRandom());
        BotDecision jokerDecision = _policy.Decide(jokerCtx);
        Assert.Null(jokerDecision.Skill);
        Assert.NotNull(jokerDecision.Card);
        Assert.NotEqual(BotTestSupport.JokerTypeId, jokerDecision.Card!.Value.Type.Id);
    }

    [Fact]
    public void Turn_PrefersLiveTenpaiOverDeadTenpai()
    {
        // 手牌：123万 456万 789万 111筒 东(27) 南(28)
        // 若打东(27)则听南(28)；若打南(28)则听东(27)。
        // 把其余 3 张东(27)放在他家弃牌区 -> 打南(28)是死听，打东(27)是活听(剩3张南)。
        GameState state = BotTestSupport.NewState();
        BotTestSupport.FillHand(state, 0, [.. BotTestSupport.Hand(0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 9, 9, 27, 28)]);
        BotTestSupport.FillDiscards(state, 1, BotTestSupport.T(27, 1), BotTestSupport.T(27, 2), BotTestSupport.T(27, 3));

        var ctx = new BotContext(state, state.Players[0], [], new ThrowingRandom());
        BotDecision decision = _policy.Decide(ctx);
        Assert.Null(decision.Skill);
        Assert.NotNull(decision.Card);
        Assert.Equal(27, decision.Card!.Value.Type.Id);
    }

    [Fact]
    public void Turn_AcceptsHelpfulConcealedKong_WhenTenpaiKept()
    {
        // 123万 456万 1111筒(暗杠) 11条 东(27) -> 14 张，暗杠 1 筒后剩 10 张 + 1 副露(折算13张)
        // 构造：123万 456万 1111筒 23条 东(27) 其实是 14 张（1111=4, 123=3, 456=3, 23=2, 东=1, 南=1）
        // 更好：123万 456万 1111筒 999条 东(27) -> 暗杠 1111 筒后剩 123万 456万 999条 东(27) 单钓东，保持活听！
        GameState state = BotTestSupport.NewState();
        BotTestSupport.FillHand(state, 0, [.. BotTestSupport.Hand(0, 1, 2, 3, 4, 5, 9, 9, 9, 9, 26, 26, 26, 27)]);
        BotTestSupport.FillWall(state, BotTestSupport.T(33, 0));

        var ctx = new BotContext(
            state,
            state.Players[0],
            [SkillId.SelfDrawn, SkillId.SelfDrawnWith7Pairs, SkillId.Kong],
            new ThrowingRandom());

        BotDecision decision = _policy.Decide(ctx);
        Assert.Equal(SkillId.Kong, decision.Skill);
        Assert.Null(decision.Card);
        Assert.True(_verifier.Verify(state, state.Players[0], SkillId.Kong, null, null));
    }

    [Fact]
    public void Response_PassesWhenPongLowersValueOrBreaksTenpai()
    {
        // 已经听牌（单听东），手牌 123万 456万 789万 99筒 东(27) 南(28) 13 张？
        // 构造：123万 456万 789万 11筒 22筒，13张听 1筒/2筒；他家打 1筒(9)，若碰则必须打掉一张，破坏更优面子？
        // 更直接：123万 456万 789万 111筒(3张) 东(27) -> 听东，他家打 东 无法碰；
        // 用：123万 456万 789万 11筒 23筒 -> 不碰 1筒，因为现在听 1/4 筒(或 1筒对)，碰完 23 筒变成废搭子！
        // 验证：123万 456万 789万 11筒 23筒 = 9 + 4 = 13 张，听 1筒/4筒！
        GameState state = BotTestSupport.NewState();
        BotTestSupport.FillHand(state, 0, [.. BotTestSupport.Hand(0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 9, 10, 11)]);
        Tile target = BotTestSupport.T(9, 2);
        BotTestSupport.FillDiscards(state, 1, target);
        state.CurrentSeat = 2;

        var ctx = new BotContext(state, state.Players[0], [SkillId.Pong, SkillId.Kong], new ThrowingRandom(), targetCard: target);
        BotDecision decision = _policy.Decide(ctx);
        Assert.Equal(default, decision);
    }

    [Fact]
    public void Response_AcceptsPongWhenItImprovesEfficiency()
    {
        // 散牌手牌：有一对东(27,27)，加上多张孤张风箭与边张，碰东明显提升价值。
        GameState state = BotTestSupport.NewState();
        BotTestSupport.FillHand(state, 0, [.. BotTestSupport.Hand(0, 3, 6, 9, 12, 15, 18, 21, 24, 27, 27, 28, 30)]);
        Tile target = BotTestSupport.T(27, 2);
        BotTestSupport.FillDiscards(state, 1, target);
        state.CurrentSeat = 2;

        var ctx = new BotContext(state, state.Players[0], [SkillId.Pong, SkillId.Kong], new ThrowingRandom(), targetCard: target);
        BotDecision decision = _policy.Decide(ctx);
        Assert.Equal(SkillId.Pong, decision.Skill);
        Assert.Null(decision.Card);
        Assert.True(_verifier.Verify(state, state.Players[0], SkillId.Pong, null, target));
    }

    [Fact]
    public void Decide_IsDeterministic_DoesNotMutateState_AndDoesNotConsumeRandom()
    {
        GameState state = BotTestSupport.NewState();
        state.Deal(new Pcg32(20261219), bankerSeat: 0);
        state.DrawFromWall(0);
        string beforeHash = StateHash.Compute(state);
        string beforeSnapshot = BotTestSupport.Snapshot(state);

        var ctx = new BotContext(state, state.Players[0], [SkillId.SelfDrawn, SkillId.SelfDrawnWith7Pairs, SkillId.Kong], new ThrowingRandom());
        BotDecision first = _policy.Decide(ctx);
        BotDecision second = _policy.Decide(ctx);

        Assert.Equal(first, second);
        Assert.Equal(beforeHash, StateHash.Compute(state));
        Assert.Equal(beforeSnapshot, BotTestSupport.Snapshot(state));
        if (first.Skill is SkillId skill)
        {
            Assert.True(_verifier.Verify(state, state.Players[0], skill, null, null));
        }
        else
        {
            Assert.NotNull(first.Card);
            Assert.True(_verifier.Verify(state, state.Players[0], null, first.Card, null));
        }
    }

    [Fact]
    public void FourBots_EightRounds_AreDeterministicAndWinMoreOftenThanSimpleBot()
    {
        ContentCatalog content = ContentCatalog.Load(RepoPaths.ContentDirectory);

        string run1Hash = RunFourBots(content, 20261031UL, out int run1Wins);
        string run2Hash = RunFourBots(content, 20261031UL, out int run2Wins);
        Assert.Equal(run1Hash, run2Hash);
        Assert.Equal(run1Wins, run2Wins);

        ulong[] seeds = [20261031UL, 1UL, 2UL, 3UL, 4UL, 5UL, 42UL, 100UL, 777UL, 999UL];
        int tableWins = 0;
        int simpleWins = 0;
        TileType joker = content.Joker.Mode == JokerMode.FixedType && content.Joker.Type.HasValue
            ? content.Joker.Type.GetValueOrDefault()
            : default;
        var simplePolicy = new SimpleBotPolicy(_wins, new CardAndSkillVerifier(_wins, joker));

        foreach (ulong seed in seeds)
        {
            _ = RunFourBots(content, seed, out int tw);
            tableWins += tw;
            _ = RunFourBots(content, seed, out int sw, simplePolicy);
            simpleWins += sw;
        }

        Assert.True(tableWins > simpleWins, $"Expected TableBotPolicy wins ({tableWins}) > SimpleBotPolicy wins ({simpleWins}).");
    }

    private string RunFourBots(ContentCatalog content, ulong seed, out int winRounds, IBotPolicy? policy = null)
    {
        GameSession session = LocalSessionFactory.CreateFourBots(
            content,
            _fixture.Catalog,
            seed,
            tickRate: 10,
            botPolicy: policy);
        session.Start();
        int steps = 0;
        while (!session.IsGameOver)
        {
            Assert.True(steps < 200_000, $"Seed {seed} did not finish within max steps.");
            session.Step(session.Tick + 1);
            steps++;
        }

        Assert.Equal(8, session.RoundResults.Count);
        winRounds = session.RoundResults.Count(r => !r.IsDraw);
        return StateHash.Compute(session.State);
    }

    private sealed class ThrowingRandom : IRandomSource
    {
        public uint NextUInt() => throw new InvalidOperationException("TableBotPolicy must not consume Random.");
    }
}
