using Mahjong.Core.Bot;
using Mahjong.Core.Rules;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Rules;
using Mahjong.Tests.Support;
using Xunit;

namespace Mahjong.Tests.Bot;

/// <summary>
/// <see cref="BotDifficulty"/> 三档策略单元测试：构造校验、简单档弱化行为、普通档兼容默认、
/// 困难档四项增强（十三幺高门槛顺势做牌与绝张/残局退避、真实进张估算、12 张承包/补杠抢杠防守、七对深化与首轮跟庄）、
/// 以及三档确定性/不消费 Random/不改局面。
/// </summary>
[Collection("table-catalog")]
public sealed class TableBotPolicyDifficultyTests
{
    private readonly TableCatalogFixture _fixture;
    private readonly WinChecker _wins;
    private readonly CardAndSkillVerifier _verifier;

    public TableBotPolicyDifficultyTests(TableCatalogFixture fixture)
    {
        _fixture = fixture;
        _wins = new WinChecker(fixture.Catalog);
        _verifier = new CardAndSkillVerifier(_wins, BotTestSupport.Joker);
    }

    private TableBotPolicy CreatePolicy(BotDifficulty difficulty) =>
        new(_fixture.Catalog, _wins, _verifier, BotTestSupport.Joker, difficulty: difficulty);

    [Fact]
    public void Constructor_ValidatesDifficulty_AndDefaultsToNormal()
    {
        var defaultPolicy = new TableBotPolicy(_fixture.Catalog, _wins, _verifier, BotTestSupport.Joker);
        Assert.Equal(BotDifficulty.Normal, defaultPolicy.Difficulty);
        Assert.Equal(BotDifficulty.Easy, CreatePolicy(BotDifficulty.Easy).Difficulty);
        Assert.Equal(BotDifficulty.Hard, CreatePolicy(BotDifficulty.Hard).Difficulty);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new TableBotPolicy(_fixture.Catalog, _wins, _verifier, BotTestSupport.Joker, difficulty: (BotDifficulty)99));
    }

    [Fact]
    public void Easy_TakesLegalKongAndPongImmediately_WithoutEfficiencyCheck()
    {
        TableBotPolicy easy = CreatePolicy(BotDifficulty.Easy);

        GameState responseState = BotTestSupport.PongKongBoard(out Tile target, wallTile: true);
        var kongCtx = new BotContext(
            responseState,
            responseState.Players[0],
            [SkillId.Pong, SkillId.Kong],
            new ThrowingRandom(),
            targetCard: target);
        Assert.Equal(SkillId.Kong, easy.Decide(kongCtx).Skill);

        var pongOnlyCtx = new BotContext(
            responseState,
            responseState.Players[0],
            [SkillId.Pong],
            new ThrowingRandom(),
            targetCard: target);
        Assert.Equal(SkillId.Pong, easy.Decide(pongOnlyCtx).Skill);

        // 自己回合有合法暗杠时 Easy 直接杠（无护听/无杠后评估）。
        GameState selfKongState = BotTestSupport.NewState();
        BotTestSupport.FillHand(selfKongState, 0, [.. BotTestSupport.Hand(5, 5, 5, 5, 0, 1, 2, 9, 10, 11, 18, 19, 20, 27)]);
        BotTestSupport.FillWall(selfKongState, BotTestSupport.T(29, 0));
        var selfKongCtx = new BotContext(
            selfKongState,
            selfKongState.Players[0],
            [SkillId.SelfDrawn, SkillId.SelfDrawnWith7Pairs, SkillId.Kong],
            new ThrowingRandom());
        Assert.Equal(SkillId.Kong, easy.Decide(selfKongCtx).Skill);
    }

    [Fact]
    public void Easy_IgnoresDeadWaitVisibility_WhileNormalAndHardAvoidDeadTenpai()
    {
        // 手牌：123万 456万 789万 + 11筒 + 东(27) + 北(30) + 5条(22)
        // 打出 5条 -> 听 1筒/东 双碰；打出 北 -> 听 1筒/东/5条 等？用更干净的双面 vs 死双面：
        // 123万 456万 789万 + 11筒 + 12条(听3条) vs 78条(听6/9条) 改为：
        // 123万 456万 111筒 + 23筒(听1/4筒) + 78条(听6/9条) 放 14 张不可同时听，用单钓：
        // 123万 456万 789万 111筒 + 东(27) + 西(29)，把东在弃牌放 3 张（加上手里 1 张，东全绝死听），西桌面 0 见（活听 3 张）
        GameState state = BotTestSupport.NewState();
        BotTestSupport.FillHand(state, 0, [.. BotTestSupport.Hand(0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 9, 9, 27, 29)]);
        BotTestSupport.FillDiscards(state, 1, BotTestSupport.T(27, 1), BotTestSupport.T(27, 2), BotTestSupport.T(27, 3));

        var ctx = new BotContext(state, state.Players[0], [], new ThrowingRandom());
        BotDecision normalDecision = CreatePolicy(BotDifficulty.Normal).Decide(ctx);
        BotDecision hardDecision = CreatePolicy(BotDifficulty.Hard).Decide(ctx);
        BotDecision easyDecision = CreatePolicy(BotDifficulty.Easy).Decide(ctx);

        // Normal 与 Hard 都必打绝张东(27)，保留活听西(29)。
        Assert.Equal(27, normalDecision.Card!.Value.Type.Id);
        Assert.Equal(27, hardDecision.Card!.Value.Type.Id);
        // Easy 不统计桌面可见余张，东/西都是孤张字牌，按槽位顺序先打东均合法；确认结果稳定且合法。
        Assert.NotNull(easyDecision.Card);
        Assert.True(_verifier.Verify(state, state.Players[0], null, easyDecision.Card, null));
    }

    [Fact]
    public void Easy_DiscardsIsolatedHonorBeforePairsAndMelds()
    {
        // 手牌：123万 + 45筒 + 77条 + 东(27) + 123条 + 55万 + 9万 -> 唯一孤张字牌 东(27) 必须最先打出。
        GameState state = BotTestSupport.NewState();
        BotTestSupport.FillHand(state, 0, [.. BotTestSupport.Hand(0, 1, 2, 12, 13, 24, 24, 27, 18, 19, 20, 4, 4, 8)]);
        var ctx = new BotContext(state, state.Players[0], [], new ThrowingRandom());

        BotDecision decision = CreatePolicy(BotDifficulty.Easy).Decide(ctx);
        Assert.Null(decision.Skill);
        Assert.Equal(27, decision.Card!.Value.Type.Id);
    }

    [Fact]
    public void Normal_MatchesDefaultPolicyDecisions()
    {
        TableBotPolicy defaultPolicy = new(_fixture.Catalog, _wins, _verifier, BotTestSupport.Joker);
        TableBotPolicy normalPolicy = CreatePolicy(BotDifficulty.Normal);

        GameState state = BotTestSupport.NewState();
        state.Deal(new Pcg32(20261226), bankerSeat: 0);
        state.DrawFromWall(0);
        var ctx = new BotContext(
            state,
            state.Players[0],
            [SkillId.SelfDrawn, SkillId.SelfDrawnWith7Pairs, SkillId.SelfDrawnWith13Orphans, SkillId.Kong],
            new ThrowingRandom());

        Assert.Equal(defaultPolicy.Decide(ctx), normalPolicy.Decide(ctx));
    }

    [Fact]
    public void Hard_ThirteenOrphans_OneShantenShapesAndDiscardsJunk()
    {
        // 11 种幺九（缺白 33、南 28，无对子）+ 3 张中张杂牌(4万/5万/6筒)?
        // 凑 14 张 1 向听：11 种幺九 + 1 对(1万) = 12 槽 -> 13 张还差 1 种即听，再加 1 张杂牌=14张：
        // 1万×2(0,0), 9万(8), 1筒(9), 9筒(17), 1条(18), 9条(26), 东(27), 南(28), 西(29), 北(30), 发(32) = 12 张 (distinct=11, pair=true => orphanSlots=12, shanten=1)
        // 再加两张杂牌：5万(4)、5筒(13) -> 打掉其中任意一张后剩 12 槽 (shanten=1)。
        // 对比无杂牌丢幺九：如果打掉 1万/东/发，会变成 shanten=2，分值暴跌；所以 Hard 必打杂牌 5万(4) 或 5筒(13)。
        GameState state = BotTestSupport.NewState();
        BotTestSupport.FillHand(state, 0, [.. BotTestSupport.Hand(0, 0, 8, 9, 17, 18, 26, 27, 28, 29, 30, 32, 4, 13)]);
        FillWallUnique(state, 40);

        var ctx = new BotContext(state, state.Players[0], [], new ThrowingRandom());
        BotDecision decision = CreatePolicy(BotDifficulty.Hard).Decide(ctx);
        Assert.Null(decision.Skill);
        Assert.NotNull(decision.Card);
        Assert.Contains(decision.Card!.Value.Type.Id, new ushort[] { 4, 13 });
    }

    [Fact]
    public void Hard_ThirteenOrphans_BacksOffWhenMissingOrphanDeadOrWallLow()
    {
        // 手牌 11 种幺九 + 5万(4) + 5筒(13)，把缺的 白(33) 在桌面放满 4 张（绝张）且无鬼牌在场 -> Hard 必须放弃做十三幺。
        // 无鬼牌：1万×2, 9万, 1筒, 9筒, 1条, 9条, 东, 南, 西, 北, 发 + 5万(4), 5筒(13) -> 缺 白(33) 4张见全！
        var noJokerVerifier = new CardAndSkillVerifier(_wins, default);
        var hardNoJoker = new TableBotPolicy(_fixture.Catalog, _wins, noJokerVerifier, default, difficulty: BotDifficulty.Hard);

        GameState deadState = BotTestSupport.NewState();
        BotTestSupport.FillHand(deadState, 0, [.. BotTestSupport.Hand(0, 0, 8, 9, 17, 18, 26, 27, 28, 29, 30, 32, 4, 13)]);
        BotTestSupport.FillDiscards(deadState, 1, BotTestSupport.T(33, 0), BotTestSupport.T(33, 1), BotTestSupport.T(33, 2), BotTestSupport.T(33, 3));
        FillWallUnique(deadState, 40);

        var normalNoJoker = new TableBotPolicy(_fixture.Catalog, _wins, noJokerVerifier, default, difficulty: BotDifficulty.Normal);
        var ctx = new BotContext(deadState, deadState.Players[0], [], new ThrowingRandom());
        BotDecision hardDeadDecision = hardNoJoker.Decide(ctx);
        BotDecision normalDecision = normalNoJoker.Decide(ctx);
        Assert.Equal(normalDecision.Card!.Value.Type.Id, hardDeadDecision.Card!.Value.Type.Id);

        // 残局墙空（< 12 张）同样放弃十三幺做牌，不与普通策略冲突。
        GameState lowWallState = BotTestSupport.NewState();
        BotTestSupport.FillHand(lowWallState, 0, [.. BotTestSupport.Hand(0, 0, 8, 9, 17, 18, 26, 27, 28, 29, 30, 32, 4, 13)]);
        FillWallUnique(lowWallState, 6);

        var lowWallCtx = new BotContext(lowWallState, lowWallState.Players[0], [], new ThrowingRandom());
        Assert.Equal(
            normalNoJoker.Decide(lowWallCtx).Card!.Value.Type.Id,
            hardNoJoker.Decide(lowWallCtx).Card!.Value.Type.Id);
    }

    [Fact]
    public void Hard_VisibleUkeire_PrefersLiveShapeOverDeadShape()
    {
        // 手牌结构完全对称：111条(18×3) 999条(26×3) 东东(27×2) + 45万(3,4) + 45筒(12,13) + 南(28) + 西(29)
        // 把 3万(2) 和 6万(5) 各放满 4 张在桌面弃牌 -> 45万 搭子的两面进张全部绝张！
        // 南、西桌面各已见 3 张（只剩手里这 1 张，非常安全且无成对机会），
        // Hard 应该优先拆掉死搭子 45万(3 或 4) 而不是活搭子 45筒(12 或 13)。
        GameState directState = BotTestSupport.NewState();
        BotTestSupport.FillHand(directState, 0, [.. BotTestSupport.Hand(18, 18, 18, 26, 26, 26, 27, 27, 3, 4, 12, 13, 28, 29)]);
        BotTestSupport.FillDiscards(
            directState,
            1,
            BotTestSupport.T(2, 0), BotTestSupport.T(2, 1), BotTestSupport.T(2, 2), BotTestSupport.T(2, 3),
            BotTestSupport.T(5, 0), BotTestSupport.T(5, 1), BotTestSupport.T(5, 2), BotTestSupport.T(5, 3));
        BotTestSupport.FillDiscards(
            directState,
            2,
            BotTestSupport.T(28, 1), BotTestSupport.T(28, 2), BotTestSupport.T(28, 3),
            BotTestSupport.T(29, 1), BotTestSupport.T(29, 2), BotTestSupport.T(29, 3));
        FillWallUnique(directState, 50);

        BotDecision directDecision = CreatePolicy(BotDifficulty.Hard).Decide(new BotContext(directState, directState.Players[0], [], new ThrowingRandom()));
        Assert.NotEqual(12, directDecision.Card!.Value.Type.Id);
        Assert.NotEqual(13, directDecision.Card!.Value.Type.Id);
    }

    [Fact]
    public void Hard_Defense_AvoidsLiveTileAgainstThreeMeldOpponent()
    {
        // 对手 1 号座已经 3 副露（面临 12 张落地承包），弃牌中有 东(27)。
        // 自己手里两张等效孤张：东(27，对手已弃=安全) 和 南(28，桌面 0 见=危险活张)。
        GameState state = BotTestSupport.NewState();
        BotTestSupport.FillHand(state, 0, [.. BotTestSupport.Hand(0, 1, 2, 3, 4, 5, 9, 10, 11, 18, 19, 20, 27, 28)]);
        // 注：此手已听牌！把 18,19,20 改为散牌确保未听牌，防守罚分才生效。
        state = BotTestSupport.NewState();
        BotTestSupport.FillHand(state, 0, [.. BotTestSupport.Hand(0, 1, 3, 4, 9, 10, 12, 13, 18, 21, 24, 25, 27, 28)]);
        state.Players[1].Melds.Add(new Meld(MeldKind.Pong, [BotTestSupport.T(6, 0), BotTestSupport.T(6, 1), BotTestSupport.T(6, 2)], opened: true, targetSeat: 2));
        state.Players[1].Melds.Add(new Meld(MeldKind.Pong, [BotTestSupport.T(15, 0), BotTestSupport.T(15, 1), BotTestSupport.T(15, 2)], opened: true, targetSeat: 2));
        state.Players[1].Melds.Add(new Meld(MeldKind.Pong, [BotTestSupport.T(22, 0), BotTestSupport.T(22, 1), BotTestSupport.T(22, 2)], opened: true, targetSeat: 2));
        BotTestSupport.FillDiscards(state, 1, BotTestSupport.T(27, 1));
        FillWallUnique(state, 40);

        var ctx = new BotContext(state, state.Players[0], [], new ThrowingRandom());
        BotDecision decision = CreatePolicy(BotDifficulty.Hard).Decide(ctx);
        Assert.Equal(27, decision.Card!.Value.Type.Id);
    }

    [Fact]
    public void Hard_Defense_HoldsBackRiskySupplementKongInLateGameWhileTenpai()
    {
        // 手牌已听牌（123万 456万 123筒 55筒 + 7条 单钓 + 已有碰 5条，摸到第 4 张 5条 可补杠）
        // 墙剩 20 张（<= 36），5条 未绝张 -> Hard 为防抢杠包三家应放弃补杠而打 5条 或保持安全。
        GameState state = BotTestSupport.NewState();
        state.Players[0].Melds.Add(new Meld(MeldKind.Pong, [BotTestSupport.T(22, 0), BotTestSupport.T(22, 1), BotTestSupport.T(22, 2)], opened: true, targetSeat: 1));
        // 手牌 11 张：123万 456万 123筒 7条(24) 5条(22c3) -> 打出 5条 即听 7条（活听），补杠 5条 也听 7条但可被抢杠！
        BotTestSupport.FillHand(state, 0, [.. BotTestSupport.Hand(0, 1, 2, 3, 4, 5, 9, 10, 11, 24), BotTestSupport.T(22, 3)]);
        FillWallUnique(state, 20);

        var ctx = new BotContext(
            state,
            state.Players[0],
            [SkillId.SelfDrawn, SkillId.Kong],
            new ThrowingRandom());

        Assert.Equal(SkillId.Kong, CreatePolicy(BotDifficulty.Normal).Decide(ctx).Skill);
        BotDecision hardDecision = CreatePolicy(BotDifficulty.Hard).Decide(ctx);
        Assert.Null(hardDecision.Skill);
        Assert.NotNull(hardDecision.Card);
    }

    [Fact]
    public void Hard_FollowDiscard_FollowsBankerFirstRoundDiscardWithSparseTile()
    {
        // 0 号座庄家首张弃牌 北(30)，自己 1 号座无副露且未弃牌，手牌含两张等效风牌 东(27) 与 北(30)。
        GameState state = BotTestSupport.NewState();
        state.Players[0].IsBanker = true;
        BotTestSupport.FillDiscards(state, 0, BotTestSupport.T(30, 1));
        state.CurrentSeat = 1;
        BotTestSupport.FillHand(state, 1, [.. BotTestSupport.Hand(0, 1, 3, 4, 9, 10, 12, 13, 18, 21, 24, 25, 27, 30)]);
        FillWallUnique(state, 60);

        var ctx = new BotContext(state, state.Players[1], [], new ThrowingRandom());
        BotDecision hardDecision = CreatePolicy(BotDifficulty.Hard).Decide(ctx);
        Assert.Equal(30, hardDecision.Card!.Value.Type.Id);
    }

    [Fact]
    public void AllDifficulties_AreDeterministic_AndDoNotMutateState()
    {
        foreach (BotDifficulty difficulty in new[] { BotDifficulty.Easy, BotDifficulty.Normal, BotDifficulty.Hard })
        {
            TableBotPolicy policy = CreatePolicy(difficulty);
            GameState state = BotTestSupport.NewState();
            state.Deal(new Pcg32(20261226), bankerSeat: 0);
            state.DrawFromWall(0);
            string beforeHash = BotTestSupport.Hash(state);
            var ctx = new BotContext(
                state,
                state.Players[0],
                [SkillId.SelfDrawn, SkillId.SelfDrawnWith7Pairs, SkillId.SelfDrawnWith13Orphans, SkillId.Kong],
                new ThrowingRandom());

            BotDecision first = policy.Decide(ctx);
            BotDecision second = policy.Decide(ctx);

            Assert.Equal(first, second);
            Assert.Equal(beforeHash, BotTestSupport.Hash(state));
        }
    }

    private static void FillWallUnique(GameState state, int count)
    {
        var used = new HashSet<ushort>();
        for (int seat = 0; seat < GameState.PlayerCount; seat++)
        {
            PlayerState p = state.Players[seat];
            foreach (Tile t in p.Hand.Items) used.Add(t.Id);
            foreach (Tile t in p.Discards.Items) used.Add(t.Id);
            foreach (Meld m in p.Melds)
            {
                foreach (Tile t in m.Tiles) used.Add(t.Id);
            }
        }

        int added = 0;
        for (int typeId = 0; typeId < 34 && added < count; typeId++)
        {
            for (int copy = 0; copy < 4 && added < count; copy++)
            {
                Tile t = BotTestSupport.T(typeId, copy);
                if (used.Add(t.Id))
                {
                    state.Wall.Append(t);
                    added++;
                }
            }
        }
    }

    private sealed class ThrowingRandom : IRandomSource
    {
        public uint NextUInt() => throw new InvalidOperationException("TableBotPolicy must not consume Random.");
    }
}
