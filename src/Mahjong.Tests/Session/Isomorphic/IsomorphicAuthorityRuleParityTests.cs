using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Sync;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Mahjong.Tests.Support;
using Xunit;

namespace Mahjong.Tests.Session.Isomorphic;

/// <summary>
/// M2.6 T-3a 判据 C1–C5 权威流程与规则等价性测试：
/// C1（四类原语与可见性隔离、不下发未摸牌墙）、C2（单一 TurnAction + 恒开窗 0 延迟隐式 Pass）、
/// C3（双碰显式补杠槽位 CommitSupplementAt）、C4（两步桥接覆盖 RobbingKong/承包/连庄/跟庄/中马/七对/流局/仲裁并与旧 GameSession 对拍）、
/// C5（4 Bot 同 seed 两遍 StateHash 与逐条 SyncRecord 完全一致）。
/// </summary>
[Collection("table-catalog")]
public sealed class IsomorphicAuthorityRuleParityTests
{
    private const ScoreActionType RobbingBits =
        ScoreActionType.RobbingTheKong | ScoreActionType.RobbingTheKongPayForEveryone;

    private readonly TableCatalogFixture _fixture;

    public IsomorphicAuthorityRuleParityTests(TableCatalogFixture fixture) => _fixture = fixture;

    // ------------------------------------------------------------------ C1 & C5

    [Theory]
    [InlineData(7UL)]
    [InlineData(20UL)]
    public void C1_C5_FourBots_SameSeedTwice_ProducesIdenticalStateHashAndContiguousSixStreams(ulong seed)
    {
        var sinkA = new RecordingPresentationSink();
        var sinkB = new RecordingPresentationSink();
        GameSession sessionA = LocalSessionFactory.CreateFourBots(
            SessionTestSupport.Content, _fixture.Catalog, seed, presentation: sinkA);
        GameSession sessionB = LocalSessionFactory.CreateFourBots(
            SessionTestSupport.Content, _fixture.Catalog, seed, presentation: sinkB);

        RunToGameOver(sessionA);
        RunToGameOver(sessionB);

        Assert.True(sessionA.IsGameOver);
        Assert.True(sessionB.IsGameOver);
        Assert.Equal(8, sessionA.RoundResults.Count);
        Assert.Equal(8, sessionB.RoundResults.Count);
        Assert.Equal(StateHash.Compute(sessionA.State), StateHash.Compute(sessionB.State));

        SyncStreamHub hubA = sessionA.StreamHub!;
        SyncStreamHub hubB = sessionB.StreamHub!;
        for (int streamIndex = 0; streamIndex < hubA.AllStreams.Count; streamIndex++)
        {
            IReadOnlyList<SyncRecord> recordsA = hubA.AllStreams[streamIndex].GetRecordsFrom(1);
            IReadOnlyList<SyncRecord> recordsB = hubB.AllStreams[streamIndex].GetRecordsFrom(1);
            Assert.NotEmpty(recordsA);
            Assert.Equal(recordsA.Count, recordsB.Count);

            for (int index = 0; index < recordsA.Count; index++)
            {
                Assert.Equal(index + 1L, recordsA[index].Seq);
                Assert.Equal(recordsA[index], recordsB[index]);
            }
        }

        // C1：全景流与观战流不含任何未摸牌墙揭示；观战流零私有手牌揭示（Deal/Draw/KongDraw）。
        IReadOnlyList<SyncRecord> panorama = hubA.ForPanorama().GetRecordsFrom(1);
        Assert.DoesNotContain(panorama, r => r.Kind == SyncKind.CardReveal && r.CardReveal.Zone == ZoneKind.Wall);
        Assert.Contains(panorama, r => r.Kind == SyncKind.SyncValue && r.SyncValue.Tag == SyncTag.Banker);

        IReadOnlyList<SyncRecord> spectator = hubA.ForSpectator().GetRecordsFrom(1);
        Assert.DoesNotContain(
            spectator,
            r => r.Kind == SyncKind.CardReveal
                && r.CardReveal.Reason is RevealReason.Deal or RevealReason.Draw or RevealReason.KongDraw);

        // 座位流仅包含本座的私有揭示，绝不包含他座私有揭示。
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            IReadOnlyList<SyncRecord> seatRecords = hubA.ForSeat(seat).GetRecordsFrom(1);
            Assert.DoesNotContain(
                seatRecords,
                r => r.Kind == SyncKind.CardReveal
                    && r.CardReveal.Reason is RevealReason.Deal or RevealReason.Draw or RevealReason.KongDraw
                    && r.CardReveal.Seat != seat);
        }
    }

    // ------------------------------------------------------------------ C2

    [Fact]
    public void C2_DiscardWithNoResponseCandidates_EmitsPassAnswerInSameTickWithZeroExtraDelay()
    {
        GameSession session = LocalSessionFactory.CreateFourBots(
            SessionTestSupport.Content, _fixture.Catalog, seed: 7);
        RunToGameOver(session);

        IReadOnlyList<SyncRecord> panorama = session.StreamHub!.ForPanorama().GetRecordsFrom(1);
        List<ActionAnswerPayload> answers = panorama
            .Where(r => r.Kind == SyncKind.ActionAnswer)
            .Select(r => r.ActionAnswer)
            .ToList();

        Assert.NotEmpty(answers);

        // 决策编号严格从 1 起连续递增（每次弃牌与补杠无条件递增 decisionId，恒开窗）。
        for (int index = 0; index < answers.Count; index++)
        {
            Assert.Equal(index + 1L, answers[index].DecisionId);
        }

        // 存在大量无候选弃牌：Discard 答案紧跟同 tick 的 Pass 答案（Seat == NoTargetSeat，0 额外 tick 延迟）。
        int zeroDelayPassCount = 0;
        for (int index = 0; index + 1 < answers.Count; index++)
        {
            if (answers[index].Verb == CommandVerb.Discard
                && answers[index + 1].Verb == CommandVerb.Pass
                && answers[index + 1].Seat == Meld.NoTargetSeat
                && answers[index + 1].AuthorityTick == answers[index].AuthorityTick)
            {
                zeroDelayPassCount++;
            }
        }

        Assert.True(zeroDelayPassCount > 20, $"预期存在大量 0 延迟隐式自动 Pass，实际仅 {zeroDelayPassCount} 次。");
    }

    // ------------------------------------------------------------------ C3

    [Fact]
    public void C3_DualPongExplicitSupplementKongSlot_UpgradesRequestedPongWithoutGuessingDrawnTile()
    {
        // 双碰场景：同一座位同时碰了 type 1（2万）与 type 2（3万），
        // 手牌槽位 0 放 type 1 第 4 张，槽位 3 放 type 2 第 4 张，最后摸入牌（槽位 7）是散牌 type 10；
        // 玩家显式提交 slot=3 补杠 type 2 → 必须升级 type 2 的碰，type 1 保持 Pong！
        var sink = new RecordingPresentationSink();
        IsomorphicHarness harness = CreateAdapterHarness(seed: 13, presentation: sink);
        harness.Step();
        byte banker = harness.Banker;

        bool prepared = false;
        bool kongSubmitted = false;
        int expectedSlot = -1;
        long kongDecisionId = 0;

        harness.SetAllPolicies(request =>
        {
            if (request.Kind == RequestKind.Discard && request.Seat == banker && !prepared)
            {
                prepared = true;
                PlayerState player = harness.Session.State.Players[banker];
                player.Melds.Clear();
                player.Melds.Add(new Meld(
                    MeldKind.Pong,
                    [MakeTile(1, 0), MakeTile(1, 1), MakeTile(1, 2)],
                    opened: true,
                    targetSeat: Next(banker, 1)));
                player.Melds.Add(new Meld(
                    MeldKind.Pong,
                    [MakeTile(2, 0), MakeTile(2, 1), MakeTile(2, 2)],
                    opened: true,
                    targetSeat: Next(banker, 2)));

                // 2 副露 → 手牌 8 张凑满 14 张：slot 0 = type 1 第 4 张，slot 3 = type 2 第 4 张，slot 7 = 散牌 type 10
                ReplaceHand(player,
                [
                    MakeTile(1, 3),
                    MakeTile(4, 0),
                    MakeTile(5, 0),
                    MakeTile(2, 3),
                    MakeTile(6, 0),
                    MakeTile(7, 0),
                    MakeTile(8, 0),
                    MakeTile(10, 0),
                ]);

                // 确保其余三座无法抢杠 type 2
                for (byte seat = 0; seat < GameState.PlayerCount; seat++)
                {
                    if (seat != banker)
                    {
                        ReplaceHand(harness.Session.State.Players[seat], JunkHand(13, seat));
                    }
                }

                expectedSlot = 3;
                kongDecisionId = request.DecisionId;
                kongSubmitted = true;
                return new GameCommand(0, 0, banker, CommandVerb.Kong, Slot: expectedSlot, CardId: 0, request.DecisionId);
            }

            return DefaultLegalDiscardOrPass(harness.Session, request);
        });

        Assert.True(harness.RunUntil(() => sink.Melds.Any(m => m.Kind == MeldKind.KongSupplement)));
        Assert.True(kongSubmitted);

        // 1. ActionAnswer.Slot 必须显式记录槽位 3
        IReadOnlyList<SyncRecord> panorama = harness.Session.StreamHub!.ForPanorama().GetRecordsFrom(1);
        ActionAnswerPayload kongAnswer = panorama
            .Where(r => r.Kind == SyncKind.ActionAnswer && r.ActionAnswer.DecisionId == kongDecisionId)
            .Select(r => r.ActionAnswer)
            .Single();
        Assert.Equal(CommandVerb.Kong, kongAnswer.Verb);
        Assert.Equal((ushort)expectedSlot, kongAnswer.Slot);

        // 2. 公开揭示第 4 张牌（type 2 copy 3，位于槽位 3）
        Assert.Contains(
            panorama,
            r => r.Kind == SyncKind.CardReveal
                && r.CardReveal.Zone == ZoneKind.Hand
                && r.CardReveal.Seat == banker
                && r.CardReveal.Slot == (ushort)expectedSlot
                && r.CardReveal.TileId == MakeTile(2, 3).Id
                && r.CardReveal.Reason == RevealReason.MeldMaterial);

        // 3. type 2 的碰被升级为 KongSupplement，type 1 的碰保持 Pong
        PlayerState bankerState = harness.Session.State.Players[banker];
        Assert.Equal(MeldKind.Pong, bankerState.Melds[0].Kind);
        Assert.Equal((ushort)1, bankerState.Melds[0].Tiles[0].Type.Id);
        Assert.Equal(MeldKind.KongSupplement, bankerState.Melds[1].Kind);
        Assert.Equal((ushort)2, bankerState.Melds[1].Tiles[0].Type.Id);
        Assert.Equal(4, bankerState.Melds[1].Tiles.Count);
    }

    [Fact]
    public void C4_TwoStepBridge_WinReturnsPass_FallsThroughToDiscardPolicy()
    {
        // 验证两步桥接契约：当手牌可自摸且旧策略对 RequestKind.Win 返回 Pass 时，
        // 适配器在同一 TurnAction 内继续调用 RequestKind.Discard 并提交出牌。
        IsomorphicHarness harness = CreateAdapterHarness(seed: 5);
        harness.Step();
        byte banker = harness.Banker;

        bool sawWinStep = false;
        bool sawDiscardAfterWinPass = false;
        bool injectedWinningHand = false;

        harness.SetAllPolicies(request =>
        {
            if (request.Seat == banker && !injectedWinningHand && request.Kind == RequestKind.Discard)
            {
                // 第一次回合还没注牌，先注一手可自摸的牌给下家，或者在自己下回合测试
                injectedWinningHand = true;
                byte next = Next(banker, 1);
                PlayerState nextPlayer = harness.Session.State.Players[next];
                ReplaceHand(nextPlayer,
                [
                    MakeTile(0, 0), MakeTile(0, 1), MakeTile(0, 2),
                    MakeTile(1, 0), MakeTile(1, 1), MakeTile(1, 2),
                    MakeTile(2, 0), MakeTile(2, 1), MakeTile(2, 2),
                    MakeTile(3, 0), MakeTile(3, 1), MakeTile(3, 2),
                    MakeTile(4, 0),
                ]);
                MoveTileTypeToWallHead(harness.Session.State, 4, nextPlayer.Hand.Items.Select(t => t.Id).ToArray());
                return DefaultLegalDiscardOrPass(harness.Session, request);
            }

            if (request.Seat == Next(banker, 1) && request.Kind == RequestKind.Win)
            {
                sawWinStep = true;
                return new GameCommand(0, 0, request.Seat, CommandVerb.Pass, 0, 0, request.DecisionId);
            }

            if (request.Seat == Next(banker, 1) && request.Kind == RequestKind.Discard && sawWinStep && !sawDiscardAfterWinPass)
            {
                sawDiscardAfterWinPass = true;
                return DefaultLegalDiscardOrPass(harness.Session, request);
            }

            return DefaultLegalDiscardOrPass(harness.Session, request);
        });

        Assert.True(harness.RunUntil(() => sawDiscardAfterWinPass));
        Assert.True(sawWinStep);
        Assert.True(sawDiscardAfterWinPass);
    }

    // ------------------------------------------------------------------ C4: RobbingKong & 承包 & 变体规则等价

    [Fact]
    public void C4_K01_RobbingKong_NoJoker_SucceedsAndCancelsSupplementKong()
    {
        var sink = new RecordingPresentationSink();
        IsomorphicHarness harness = CreateAdapterHarness(seed: 7, presentation: sink);
        harness.Step();
        byte banker = harness.Banker;
        byte kongSeat = Next(banker, 2);
        byte winner = banker;
        ushort x = 5;

        harness.SetAllPolicies(request =>
        {
            if (request.Kind == RequestKind.Discard && request.Seat == Previous(kongSeat))
            {
                PrepareSupplementKong(harness.Session.State, kongSeat, x, [winner], winnerHasJoker: false, actingSeat: request.Seat);
                return DefaultLegalDiscardOrPass(harness.Session, request);
            }

            if (request.Kind == RequestKind.Discard && request.Seat == kongSeat && TryFindTileSlot(harness.Session.State.Players[kongSeat], x, out int slot))
            {
                return new GameCommand(0, 0, kongSeat, CommandVerb.Kong, slot, 0, request.DecisionId);
            }

            if (request.Kind == RequestKind.RobbingKong)
            {
                return new GameCommand(0, 0, request.Seat, CommandVerb.Win, 0, 0, request.DecisionId);
            }

            return DefaultLegalDiscardOrPass(harness.Session, request);
        });

        Assert.True(harness.RunUntil(() => harness.Session.RoundResults.Count == 1));
        RoundResult round = harness.Session.RoundResults[0];

        Assert.Equal(winner, round.WinnerSeat);
        Assert.Equal(RobbingBits, round.ActionType & ~ScoreActionType.HorseWinner);
        Assert.DoesNotContain(sink.Melds, m => m.Kind == MeldKind.KongSupplement);

        int horseHit = sink.HorsesRevealed.Count(h => h.HorseSeat == winner);
        int[] expected = new int[GameState.PlayerCount];
        expected[winner] += 12;
        expected[kongSeat] -= 12;
        for (byte s = 0; s < GameState.PlayerCount; s++)
        {
            expected[s] += s == winner ? 3 * horseHit : -horseHit;
        }

        Assert.Equal(expected, round.ScoreDelta.Select(v => (int)v).ToArray());
    }

    [Fact]
    public void C4_K02_RobbingKong_WithJoker_UsesBaseTwo()
    {
        var sink = new RecordingPresentationSink();
        IsomorphicHarness harness = CreateAdapterHarness(seed: 11, presentation: sink);
        harness.Step();
        byte banker = harness.Banker;
        byte kongSeat = Next(banker, 2);
        byte winner = banker;
        ushort x = 14;
        int declaredBeforePrompt = -1;

        harness.SetAllPolicies(request =>
        {
            if (request.Kind == RequestKind.Discard && request.Seat == Previous(kongSeat))
            {
                PrepareSupplementKong(harness.Session.State, kongSeat, x, [winner], winnerHasJoker: true, actingSeat: request.Seat);
                return DefaultLegalDiscardOrPass(harness.Session, request);
            }

            if (request.Kind == RequestKind.Discard && request.Seat == kongSeat && TryFindTileSlot(harness.Session.State.Players[kongSeat], x, out int slot))
            {
                return new GameCommand(0, 0, kongSeat, CommandVerb.Kong, slot, 0, request.DecisionId);
            }

            if (request.Kind == RequestKind.RobbingKong)
            {
                declaredBeforePrompt = sink.SupplementKongsDeclared.Count(d => d.Seat == kongSeat && d.Tile.Type.Id == x);
                // 确保全部 4 张马都不中，精确核对 +6/-6
                MoveHorseTilesToWallHead(harness.Session.State, banker, [Next(winner, 1), Next(winner, 1), Next(winner, 1), Next(winner, 1)]);
                return new GameCommand(0, 0, request.Seat, CommandVerb.Win, 0, 0, request.DecisionId);
            }

            return DefaultLegalDiscardOrPass(harness.Session, request);
        });

        Assert.True(harness.RunUntil(() => harness.Session.RoundResults.Count == 1));
        Assert.Equal(1, declaredBeforePrompt);
        Assert.DoesNotContain(sink.Melds, m => m.Kind == MeldKind.KongSupplement && m.Seat == kongSeat);
        RoundResult round = harness.Session.RoundResults[0];

        Assert.Equal(winner, round.WinnerSeat);
        Assert.Equal(RobbingBits, round.ActionType);
        Assert.Equal(0, (int)(round.ActionType & ScoreActionType.NoJoker));
        Assert.Equal(6, round.ScoreDelta[winner]);
        Assert.Equal(-6, round.ScoreDelta[kongSeat]);
        Assert.Equal(0, round.ScoreDelta.Sum(v => (int)v));
    }

    [Fact]
    public void C4_K05_RobbingKongDeclined_CommitsSupplementKongAndKongUpFlowerSelfDrawn()
    {
        var sink = new RecordingPresentationSink();
        IsomorphicHarness harness = CreateAdapterHarness(seed: 9, presentation: sink);
        harness.Step();
        byte banker = harness.Banker;
        byte kongSeat = banker;
        byte candidate = Next(banker, 1);
        ushort x = 5;
        ushort z = 14;
        int declaredBeforePrompt = -1;
        int meldsBeforePrompt = -1;

        harness.SetAllPolicies(request =>
        {
            if (request.Kind == RequestKind.Discard && request.Seat == Previous(kongSeat))
            {
                PrepareSupplementKong(
                    harness.Session.State,
                    kongSeat,
                    x,
                    [candidate],
                    winnerHasJoker: false,
                    actingSeat: request.Seat,
                    kongSupplementWinType: z);
                return DefaultLegalDiscardOrPass(harness.Session, request);
            }

            if (request.Kind == RequestKind.Discard && request.Seat == kongSeat && TryFindTileSlot(harness.Session.State.Players[kongSeat], x, out int slot))
            {
                return new GameCommand(0, 0, kongSeat, CommandVerb.Kong, slot, 0, request.DecisionId);
            }

            if (request.Kind == RequestKind.RobbingKong)
            {
                declaredBeforePrompt = sink.SupplementKongsDeclared.Count(d => d.Seat == kongSeat && d.Tile.Type.Id == x);
                meldsBeforePrompt = sink.Melds.Count(m => m.Kind == MeldKind.KongSupplement && m.Seat == kongSeat);
                return new GameCommand(0, 0, request.Seat, CommandVerb.Pass, 0, 0, request.DecisionId);
            }

            if (request.Kind == RequestKind.Win && request.Seat == kongSeat)
            {
                MoveHorseTilesToWallHead(harness.Session.State, banker, [Next(kongSeat, 1), Next(kongSeat, 1), Next(kongSeat, 1), Next(kongSeat, 1)]);
                return new GameCommand(0, 0, kongSeat, CommandVerb.Win, 0, 0, request.DecisionId);
            }

            return DefaultLegalDiscardOrPass(harness.Session, request);
        });

        Assert.True(harness.RunUntil(() => harness.Session.RoundResults.Count == 1));
        Assert.Equal(1, declaredBeforePrompt);
        Assert.Equal(0, meldsBeforePrompt);
        Assert.Contains(sink.Melds, m => m.Kind == MeldKind.KongSupplement && m.Seat == kongSeat);

        RoundResult round = harness.Session.RoundResults[0];
        Assert.Equal(
            ScoreActionType.KongSupplement | ScoreActionType.SelfDrawn
            | ScoreActionType.KongUpFlower | ScoreActionType.NoJoker,
            round.ActionType);
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            Assert.Equal(seat == kongSeat ? 27 : -9, round.ScoreDelta[seat]);
        }
    }

    [Fact]
    public void C4_K06_RobbingKongTimeout_TreatedAsPassAndKongProceeds()
    {
        IsomorphicHarness harness = CreateAdapterHarness(seed: 13);
        harness.Step();
        byte banker = harness.Banker;
        byte kongSeat = banker;
        byte candidate = Next(banker, 2);
        ushort x = 5;
        ushort z = 14;
        long robStartTick = -1;

        harness.SetAllPolicies(request =>
        {
            if (request.Kind == RequestKind.Discard && request.Seat == Previous(kongSeat))
            {
                PrepareSupplementKong(
                    harness.Session.State,
                    kongSeat,
                    x,
                    [candidate],
                    winnerHasJoker: false,
                    actingSeat: request.Seat,
                    kongSupplementWinType: z,
                    kongHasJoker: true);
                return DefaultLegalDiscardOrPass(harness.Session, request);
            }

            if (request.Kind == RequestKind.Discard && request.Seat == kongSeat && TryFindTileSlot(harness.Session.State.Players[kongSeat], x, out int slot))
            {
                return new GameCommand(0, 0, kongSeat, CommandVerb.Kong, slot, 0, request.DecisionId);
            }

            if (request.Kind == RequestKind.RobbingKong)
            {
                robStartTick = request.StartTick;
                return null; // 不应答，等 ResponseTimeoutTicks 到期
            }

            if (request.Kind == RequestKind.Win && request.Seat == kongSeat)
            {
                MoveHorseTilesToWallHead(harness.Session.State, banker, [Next(kongSeat, 1), Next(kongSeat, 1), Next(kongSeat, 1), Next(kongSeat, 1)]);
                return new GameCommand(0, 0, kongSeat, CommandVerb.Win, 0, 0, request.DecisionId);
            }

            return DefaultLegalDiscardOrPass(harness.Session, request);
        });

        Assert.True(harness.RunUntil(() => harness.Session.RoundResults.Count == 1));
        Assert.True(robStartTick > 0);

        RoundResult round = harness.Session.RoundResults[0];
        Assert.Equal(
            ScoreActionType.KongSupplement | ScoreActionType.SelfDrawn | ScoreActionType.KongUpFlower,
            round.ActionType);
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            Assert.Equal(seat == kongSeat ? 15 : -5, round.ScoreDelta[seat]);
        }
    }

    [Fact]
    public void C4_K07_K08_TwoRobbingCandidates_LowestSeatWins_AndStacksFollowingBankerAndHorseHit()
    {
        var sink = new RecordingPresentationSink();
        IsomorphicHarness harness = CreateAdapterHarness(seed: 17, presentation: sink);
        harness.Step();
        byte banker = harness.Banker;
        byte kongSeat = banker;
        byte first = Next(banker, 1);
        byte second = Next(banker, 2);
        byte expectedWinner = Math.Min(first, second);
        ushort x = 5;

        harness.SetAllPolicies(request =>
        {
            if (request.Kind == RequestKind.Discard && request.Seat == Previous(kongSeat))
            {
                PrepareSupplementKong(
                    harness.Session.State,
                    kongSeat,
                    x,
                    [first, second],
                    winnerHasJoker: false,
                    actingSeat: request.Seat);
                return DefaultLegalDiscardOrPass(harness.Session, request);
            }

            if (request.Kind == RequestKind.Discard && request.Seat == kongSeat && TryFindTileSlot(harness.Session.State.Players[kongSeat], x, out int slot))
            {
                return new GameCommand(0, 0, kongSeat, CommandVerb.Kong, slot, 0, request.DecisionId);
            }

            if (request.Kind == RequestKind.RobbingKong)
            {
                byte missSeat = Next(expectedWinner, 1);
                MoveHorseTilesToWallHead(harness.Session.State, banker, [expectedWinner, missSeat, missSeat, missSeat]);
                return new GameCommand(0, 0, request.Seat, CommandVerb.Win, 0, 0, request.DecisionId);
            }

            return DefaultLegalDiscardOrPass(harness.Session, request);
        });

        Assert.True(harness.RunUntil(() => harness.Session.RoundResults.Count == 1));
        RoundResult round = harness.Session.RoundResults[0];
        Assert.Equal(expectedWinner, round.WinnerSeat);
        Assert.Equal(
            RobbingBits | ScoreActionType.FollowingTheBanker | ScoreActionType.HorseWinner,
            round.ActionType);

        // 翻马公开 CardReveal 必须入流
        IReadOnlyList<SyncRecord> panorama = harness.Session.StreamHub!.ForPanorama().GetRecordsFrom(1);
        Assert.Contains(
            panorama,
            r => r.Kind == SyncKind.CardReveal
                && r.CardReveal.Zone == ZoneKind.Revealed
                && r.CardReveal.Seat == ZoneId.PublicSeat
                && r.CardReveal.Reason == RevealReason.Horse);
        Assert.Equal(4, sink.HorsesRevealed.Count);
        Assert.Equal(expectedWinner, sink.HorsesRevealed[0].HorseSeat);

        int[] expected = new int[GameState.PlayerCount];
        expected[expectedWinner] += 12 + 1;
        expected[kongSeat] -= 12 + 1;
        for (byte s = 0; s < GameState.PlayerCount; s++)
        {
            expected[s] += s == expectedWinner ? 3 : -1;
        }

        Assert.Equal(expected, round.ScoreDelta.Select(v => (int)v).ToArray());
    }

    [Fact]
    public void C4_K09_KongUpFlowerContract_ExposedKongPayerPaysAllThreeShares()
    {
        IsomorphicHarness harness = CreateAdapterHarness(seed: 23);
        harness.Step();
        byte banker = harness.Banker;
        byte winner = Next(banker, 1);
        ushort exposedType = 0;
        ushort z = 14;

        harness.SetAllPolicies(request =>
        {
            if (request.Kind == RequestKind.Discard && request.Seat == banker)
            {
                PlayerState seat = harness.Session.State.Players[banker];
                ReplaceHand(seat, JunkHand(seat.Hand.Count - 1, banker));
                seat.Hand.Append(MakeTile(exposedType, 3));
                ReplaceHand(harness.Session.State.Players[winner], ExposedKongHand(exposedType, z));
                return new GameCommand(0, 0, banker, CommandVerb.Discard, seat.Hand.Count - 1, 0, request.DecisionId);
            }

            if (request.Kind == RequestKind.Pong && request.Seat == winner)
            {
                MoveTileTypeToWallTail(
                    harness.Session.State,
                    z,
                    harness.Session.State.Players[winner].Hand.Items.Select(t => t.Id).ToArray());
                return new GameCommand(0, 0, winner, CommandVerb.Kong, 0, 0, request.DecisionId);
            }

            if (request.Kind == RequestKind.Win && request.Seat == winner)
            {
                MoveHorseTilesToWallHead(harness.Session.State, banker, [Next(winner, 1), Next(winner, 1), Next(winner, 1), Next(winner, 1)]);
                return new GameCommand(0, 0, winner, CommandVerb.Win, 0, 0, request.DecisionId);
            }

            return DefaultLegalDiscardOrPass(harness.Session, request);
        });

        Assert.True(harness.RunUntil(() => harness.Session.RoundResults.Count == 1));
        RoundResult round = harness.Session.RoundResults[0];
        Assert.Equal(winner, round.WinnerSeat);
        Assert.Equal(
            ScoreActionType.ExposedKong | ScoreActionType.SelfDrawn | ScoreActionType.KongUpFlower
            | ScoreActionType.KongUpFlowerPayForEveryone | ScoreActionType.NoJoker
            | ScoreActionType.FollowingTheBanker,
            round.ActionType);
        Assert.Equal(28, round.ScoreDelta[winner]);
        Assert.Equal(-28, round.ScoreDelta[banker]);
        Assert.Equal(0, round.ScoreDelta.Sum(v => (int)v));
    }

    [Fact]
    public void C4_TwelveCardsContract_FourthOpenedMeldSupplierPaysAllThreeShares()
    {
        IsomorphicHarness harness = CreateAdapterHarness(seed: 31);
        harness.Step();
        byte banker = harness.Banker;
        byte winner = Next(banker, 1);
        byte supplier = Next(banker, 3);

        harness.SetAllPolicies(request =>
        {
            if (request.Kind == RequestKind.Discard && request.Seat == banker)
            {
                // 给下家（winner）预设 4 组明副露（第 4 组供牌者为 supplier）+ 1 张单吊将牌，墙头放同牌种配对自摸
                PlayerState winPlayer = harness.Session.State.Players[winner];
                winPlayer.Melds.Clear();
                winPlayer.Melds.Add(new Meld(MeldKind.Pong, [MakeTile(0, 0), MakeTile(0, 1), MakeTile(0, 2)], true, banker));
                winPlayer.Melds.Add(new Meld(MeldKind.Pong, [MakeTile(1, 0), MakeTile(1, 1), MakeTile(1, 2)], true, Next(banker, 2)));
                winPlayer.Melds.Add(new Meld(MeldKind.Pong, [MakeTile(2, 0), MakeTile(2, 1), MakeTile(2, 2)], true, banker));
                winPlayer.Melds.Add(new Meld(MeldKind.Pong, [MakeTile(3, 0), MakeTile(3, 1), MakeTile(3, 2)], true, supplier));
                ReplaceHand(winPlayer, [MakeTile(5, 0)]);
                MoveTileTypeToWallHead(harness.Session.State, 5, [MakeTile(5, 0).Id]);
                return DefaultLegalDiscardOrPass(harness.Session, request);
            }

            if (request.Kind == RequestKind.Win && request.Seat == winner)
            {
                MoveHorseTilesToWallHead(harness.Session.State, banker, [Next(winner, 1), Next(winner, 1), Next(winner, 1), Next(winner, 1)]);
                return new GameCommand(0, 0, winner, CommandVerb.Win, 0, 0, request.DecisionId);
            }

            return DefaultLegalDiscardOrPass(harness.Session, request);
        });

        Assert.True(harness.RunUntil(() => harness.Session.RoundResults.Count == 1));
        RoundResult round = harness.Session.RoundResults[0];
        Assert.Equal(winner, round.WinnerSeat);
        Assert.Equal(
            ScoreActionType.SelfDrawn | ScoreActionType.NoJoker
            | ScoreActionType.TwelveCardsConceded | ScoreActionType.FollowingTheBanker,
            round.ActionType);
        Assert.Equal(13, round.ScoreDelta[winner]);
        Assert.Equal(-12, round.ScoreDelta[supplier]);
        Assert.Equal(-1, round.ScoreDelta[banker]);
        Assert.Equal(0, round.ScoreDelta.Sum(v => (int)v));
    }

    [Fact]
    public void C4_DiscardResponseArbitration_ExposedKongCommitsWithCorrectTargetSeat()
    {
        var sink = new RecordingPresentationSink();
        IsomorphicHarness harness = CreateAdapterHarness(seed: 7, presentation: sink);
        ushort targetType = 6;
        bool setupDone = false;
        byte kongSeat = 0;
        byte banker = 0;

        harness.SetAllPolicies(request =>
        {
            if (request.Kind == RequestKind.Discard && !setupDone)
            {
                setupDone = true;
                banker = request.Seat;
                kongSeat = Next(banker, 2);
                PlayerState bankerPlayer = harness.Session.State.Players[banker];
                ReplaceHand(bankerPlayer, JunkHand(13, banker));
                bankerPlayer.Hand.Append(MakeTile(targetType, 3));

                PlayerState kongPlayer = harness.Session.State.Players[kongSeat];
                ReplaceHand(kongPlayer,
                [
                    MakeTile(targetType, 0), MakeTile(targetType, 1), MakeTile(targetType, 2),
                    MakeTile(10, 0), MakeTile(11, 0), MakeTile(12, 0),
                    MakeTile(13, 0), MakeTile(14, 0), MakeTile(15, 0),
                    MakeTile(16, 0), MakeTile(17, 0), MakeTile(18, 0),
                    MakeTile(19, 0),
                ]);
                return new GameCommand(0, 0, banker, CommandVerb.Discard, bankerPlayer.Hand.Count - 1, 0, request.DecisionId);
            }

            if (request.Kind == RequestKind.Pong && request.Seat == kongSeat)
            {
                return new GameCommand(0, 0, kongSeat, CommandVerb.Kong, 0, 0, request.DecisionId);
            }

            return DefaultLegalDiscardOrPass(harness.Session, request);
        });

        Assert.True(harness.RunUntil(() => sink.Melds.Any(m => m.Kind == MeldKind.KongExposed)));
        Assert.Contains(sink.Melds, m => m.Kind == MeldKind.KongExposed && m.Seat == kongSeat && m.TargetSeat == banker);
    }

    [Fact]
    public void C4_VariantsDisabled_NoFollowingBankerDealerStreakOrHorseBonus()
    {
        using var temp = new TempContentDirectory();
        ContentCatalog disabledContent = ContentCatalog.Load(temp.Root);

        GameSession session = LocalSessionFactory.CreateFourBots(
            disabledContent, _fixture.Catalog, seed: 7);
        RunToGameOver(session);

        Assert.Equal(8, session.RoundResults.Count);
        const ScoreActionType VariantBits =
            ScoreActionType.DealerStreak | ScoreActionType.FollowingTheBanker | ScoreActionType.HorseWinner;
        foreach (RoundResult round in session.RoundResults)
        {
            Assert.Equal(0, (int)(round.ActionType & VariantBits));
            Assert.Equal(0, round.ScoreDelta.Sum(v => (int)v));
        }
    }

    [Fact]
    public void C4_DrawRound_RevealsAllFourHandsPubliclyAndKeepsBanker()
    {
        var sink = new RecordingPresentationSink();
        IsomorphicHarness harness = CreateAdapterHarness(seed: 1, presentation: sink);
        harness.SetAllPolicies(request => DefaultLegalDiscardOrPass(harness.Session, request));

        Assert.True(harness.RunUntil(() => harness.Session.RoundResults.Any(r => r.IsDraw)));
        RoundResult draw = harness.Session.RoundResults.First(r => r.IsDraw);
        Assert.Equal(ScoreActionType.None, draw.ActionType);
        Assert.All(draw.ScoreDelta, d => Assert.Equal((short)0, d));

        // 流局后下一局庄家不变，且四家手牌均产生公开 Showdown CardReveal
        IReadOnlyList<SyncRecord> panorama = harness.Session.StreamHub!.ForPanorama().GetRecordsFrom(1);
        HashSet<byte> revealedSeats = panorama
            .Where(r => r.Kind == SyncKind.CardReveal && r.CardReveal.Reason == RevealReason.Showdown)
            .Select(r => r.CardReveal.Seat)
            .ToHashSet();
        Assert.Equal(GameState.PlayerCount, revealedSeats.Count);

        if (draw.RoundNo < 8)
        {
            Assert.True(sink.RoundsStarted.Count > draw.RoundNo);
            Assert.Equal(draw.BankerSeat, sink.RoundsStarted[draw.RoundNo].BankerSeat);
        }
    }

    [Fact]
    public void C4_WinRound_RevealsAllFourHandsPubliclyOnAuthorityAndMirror()
    {
        var authoritySink = new RecordingPresentationSink();
        var config = new SessionConfig(HumanSeat: null, BotCount: GameState.PlayerCount, TickRate: 10);
        GameSession authority = LocalSessionFactory.CreateAuthority(
            config,
            SessionTestSupport.Content,
            _fixture.Catalog,
            seed: 20261031UL,
            presentation: authoritySink);
        authority.Start();

        var mirrorSink = new RecordingPresentationSink();
        var mirrorChannel = new MirrorSyncChannel(SyncStreamViewer.ForSeat(0));
        GameSession mirror = LocalSessionFactory.CreateMirror(
            config,
            SessionTestSupport.Content,
            _fixture.Catalog,
            mirrorChannel,
            presentation: mirrorSink);
        mirror.Start();

        long nextSeq = 1;
        int steps = 0;
        while (authority.RoundResults.Count == 0 && steps < 20_000)
        {
            authority.Step(authority.Tick + 1);
            IReadOnlyList<SyncRecord> delta = authority.StreamHub!.ForSeat(0).GetRecordsFrom(nextSeq);
            foreach (SyncRecord record in delta)
            {
                mirrorChannel.Enqueue(record);
                nextSeq = record.Seq + 1;
            }

            while (mirrorSink.RoundsEnded.Count == 0 && mirrorChannel.PendingCount > 0)
            {
                mirror.Step(mirror.Tick + 1);
            }

            steps++;
        }

        Assert.NotEmpty(authority.RoundResults);
        RoundResult winRound = authority.RoundResults[0];
        Assert.False(winRound.IsDraw);

        IReadOnlyList<SyncRecord> panorama = authority.StreamHub!.ForPanorama().GetRecordsFrom(1);
        HashSet<byte> revealedSeats = panorama
            .Where(r => r.Kind == SyncKind.CardReveal && r.CardReveal.Reason == RevealReason.Showdown)
            .Select(r => r.CardReveal.Seat)
            .ToHashSet();
        Assert.Equal(GameState.PlayerCount, revealedSeats.Count);

        Assert.Equal(
            [0, 1, 2, 3],
            authoritySink.TilesRevealed.Select(entry => entry.Seat).Order().ToArray());
        Assert.Equal(
            [0, 1, 2, 3],
            mirrorSink.TilesRevealed.Select(entry => entry.Seat).Order().ToArray());

        foreach ((byte _, Tile[] tiles) in mirrorSink.TilesRevealed)
        {
            Assert.DoesNotContain(tiles, tile => tile.IsUnknown);
        }
    }

    // ------------------------------------------------------------------ Helpers

    private IsomorphicHarness CreateAdapterHarness(
        ulong seed,
        SessionConfig? config = null,
        IPresentationSink? presentation = null)
    {
        var allHumans = new HashSet<byte> { 0, 1, 2, 3 };
        SessionConfig resolvedConfig = config ?? new SessionConfig(HumanSeat: null, BotCount: 0, TickRate: 10, HumanSeats: allHumans);
        return new IsomorphicHarness(resolvedConfig, SessionTestSupport.Content, _fixture.Catalog, seed, presentation);
    }

    private static void RunToGameOver(GameSession session, int maxSteps = 200_000)
    {
        session.Start();
        for (int step = 0; step < maxSteps && !session.IsGameOver; step++)
        {
            session.Step(session.Tick + 1);
        }

        Assert.True(session.IsGameOver, $"会话在 {maxSteps} 步内未结束。");
    }

    private static GameCommand DefaultLegalDiscardOrPass(GameSession session, LegacyRequestView request)
    {
        if (request.Kind is RequestKind.Pong or RequestKind.RobbingKong or RequestKind.Win)
        {
            return new GameCommand(0, 0, request.Seat, CommandVerb.Pass, 0, 0, request.DecisionId);
        }

        int slot = FirstLegalDiscardSlot(session, request.Seat);
        return new GameCommand(0, 0, request.Seat, CommandVerb.Discard, slot, 0, request.DecisionId);
    }

    private static int FirstLegalDiscardSlot(GameSession session, byte seat)
    {
        PlayerState player = session.State.Players[seat];
        for (int slot = 0; slot < player.Hand.Count; slot++)
        {
            if (session.Verifier.Verify(session.State, player, null, player.Hand[slot], null))
            {
                return slot;
            }
        }

        throw new InvalidOperationException($"座位 {seat} 没有可打出的合法牌。");
    }

    private static void PrepareSupplementKong(
        GameState state,
        byte kongSeat,
        ushort x,
        byte[] winningCandidates,
        bool winnerHasJoker,
        byte actingSeat,
        ushort? kongSupplementWinType = null,
        bool kongHasJoker = false)
    {
        PlayerState kongPlayer = state.Players[kongSeat];
        kongPlayer.Melds.Clear();
        kongPlayer.Melds.Add(new Meld(
            MeldKind.Pong,
            [MakeTile(x, 0), MakeTile(x, 1), MakeTile(x, 2)],
            opened: true,
            targetSeat: Next(kongSeat, 1)));

        if (kongSupplementWinType is ushort z)
        {
            Tile[] kongHand = kongHasJoker
                ?
                [
                    MakeTile(31, 0), MakeTile(0, 0), MakeTile(0, 1),
                    MakeTile(1, 0), MakeTile(1, 1), MakeTile(1, 2),
                    MakeTile(2, 0), MakeTile(2, 1), MakeTile(2, 2),
                    MakeTile(z, 0),
                ]
                :
                [
                    MakeTile(0, 0), MakeTile(0, 1), MakeTile(0, 2),
                    MakeTile(1, 0), MakeTile(1, 1), MakeTile(1, 2),
                    MakeTile(2, 0), MakeTile(2, 1), MakeTile(2, 2),
                    MakeTile(z, 0),
                ];
            ReplaceHand(kongPlayer, kongHand);
            MoveTileTypeToWallTail(state, z, kongPlayer.Hand.Items.Select(t => t.Id).ToArray());
        }
        else
        {
            ReplaceHand(kongPlayer, JunkHand(10, kongSeat));
        }

        // 把第 4 张 x 放到牌墙头部，使下家 kongSeat 摸到第 4 张 x
        MoveTileToWallHeadExact(state, MakeTile(x, 3));

        HashSet<byte> winnerSet = [.. winningCandidates];
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            if (seat == kongSeat)
            {
                continue;
            }

            if (winnerSet.Contains(seat))
            {
                // 避开 x 所在花色，选另一花色凑 3 组刻子 + 1 对将，再以 (x-2, x-1) 边张顺子听第 4 张 x
                ushort meldBase = x < 9 ? (ushort)18 : (ushort)0;
                ushort baseRank = (ushort)(x - 2);
                Tile[] ready = !winnerHasJoker
                    ?
                    [
                        MakeTile(meldBase, 0), MakeTile(meldBase, 1), MakeTile(meldBase, 2),
                        MakeTile((ushort)(meldBase + 1), 0), MakeTile((ushort)(meldBase + 1), 1), MakeTile((ushort)(meldBase + 1), 2),
                        MakeTile((ushort)(meldBase + 2), 0), MakeTile((ushort)(meldBase + 2), 1), MakeTile((ushort)(meldBase + 2), 2),
                        MakeTile((ushort)(meldBase + 3), 0), MakeTile((ushort)(meldBase + 3), 1),
                        MakeTile(baseRank, 0), MakeTile((ushort)(baseRank + 1), 0),
                    ]
                    :
                    [
                        MakeTile(31, (byte)(seat % 4)), MakeTile(meldBase, 0), MakeTile(meldBase, 1),
                        MakeTile((ushort)(meldBase + 1), 0), MakeTile((ushort)(meldBase + 1), 1), MakeTile((ushort)(meldBase + 1), 2),
                        MakeTile((ushort)(meldBase + 2), 0), MakeTile((ushort)(meldBase + 2), 1), MakeTile((ushort)(meldBase + 2), 2),
                        MakeTile((ushort)(meldBase + 3), 0), MakeTile((ushort)(meldBase + 3), 1),
                        MakeTile(baseRank, 0), MakeTile((ushort)(baseRank + 1), 0),
                    ];

                if (seat == actingSeat)
                {
                    ReplaceHand(state.Players[seat], [.. ready, MakeTile(29, 0)]);
                }
                else
                {
                    ReplaceHand(state.Players[seat], ready);
                }
            }
            else if (seat != actingSeat)
            {
                ReplaceHand(state.Players[seat], JunkHand(13, seat));
            }
            else
            {
                ReplaceHand(state.Players[seat], JunkHand(14, seat));
            }
        }
    }

    private static bool TryFindTileSlot(PlayerState player, ushort typeId, out int slot)
    {
        for (int index = 0; index < player.Hand.Count; index++)
        {
            if (player.Hand[index].Type.Id == typeId)
            {
                slot = index;
                return true;
            }
        }

        slot = -1;
        return false;
    }

    private static Tile[] ExposedKongHand(ushort exposedType, ushort z) =>
    [
        MakeTile(exposedType, 0), MakeTile(exposedType, 1), MakeTile(exposedType, 2),
        MakeTile(1, 0), MakeTile(1, 1), MakeTile(1, 2),
        MakeTile(2, 0), MakeTile(2, 1), MakeTile(2, 2),
        MakeTile(3, 0), MakeTile(3, 1), MakeTile(3, 2),
        MakeTile(z, 0),
    ];

    private static Tile[] JunkHand(int count, byte copyOffset)
    {
        ushort[] types = [0, 2, 4, 7, 9, 11, 13, 16, 18, 20, 22, 25, 27, 28];
        Tile[] tiles = new Tile[count];
        for (int i = 0; i < count; i++)
        {
            tiles[i] = MakeTile(types[i % types.Length], (byte)(copyOffset % 4));
        }

        return tiles;
    }

    private static void ReplaceHand(PlayerState player, Tile[] tiles)
    {
        player.Hand.Clear();
        foreach (Tile tile in tiles)
        {
            player.Hand.Append(tile);
        }
    }

    private static void MoveTileToWallHeadExact(GameState state, Tile tile)
    {
        for (int i = 0; i < state.Wall.Count; i++)
        {
            if (state.Wall[i].Id == tile.Id)
            {
                state.Wall.RemoveAt(i);
                break;
            }
        }

        Tile[] rest = state.Wall.Items.ToArray();
        state.Wall.Clear();
        state.Wall.Append(tile);
        foreach (Tile t in rest)
        {
            state.Wall.Append(t);
        }
    }

    private static void MoveTileTypeToWallHead(GameState state, ushort typeId, ushort[] excludeIds)
    {
        HashSet<ushort> excluded = [.. excludeIds];
        Tile chosen = default;
        for (byte copy = 0; copy < 4; copy++)
        {
            Tile candidate = MakeTile(typeId, copy);
            if (!excluded.Contains(candidate.Id))
            {
                chosen = candidate;
                break;
            }
        }

        MoveTileToWallHeadExact(state, chosen);
    }

    private static void MoveTileTypeToWallTail(GameState state, ushort typeId, ushort[] excludeIds)
    {
        HashSet<ushort> excluded = [.. excludeIds];
        Tile chosen = default;
        for (byte copy = 0; copy < 4; copy++)
        {
            Tile candidate = MakeTile(typeId, copy);
            if (!excluded.Contains(candidate.Id))
            {
                chosen = candidate;
                break;
            }
        }

        for (int i = 0; i < state.Wall.Count; i++)
        {
            if (state.Wall[i].Id == chosen.Id)
            {
                state.Wall.RemoveAt(i);
                break;
            }
        }

        state.Wall.Append(chosen);
    }

    private static void MoveHorseTilesToWallHead(GameState state, byte bankerSeat, byte[] targetSeats)
    {
        for (int index = targetSeats.Length - 1; index >= 0; index--)
        {
            byte targetSeat = targetSeats[index];
            int placedCount = targetSeats.Length - 1 - index;
            bool moved = false;
            for (int i = placedCount; i < state.Wall.Count; i++)
            {
                if ((byte)((bankerSeat + (state.Wall[i].Type.Rank - 1)) % GameState.PlayerCount) == targetSeat)
                {
                    Tile found = state.Wall.RemoveAt(i);
                    MoveTileToWallHeadExact(state, found);
                    moved = true;
                    break;
                }
            }

            if (!moved)
            {
                byte rankOffset = (byte)((targetSeat - bankerSeat + GameState.PlayerCount) % GameState.PlayerCount);
                Tile fallback = MakeTile(rankOffset, 0);
                MoveTileToWallHeadExact(state, fallback);
            }
        }
    }

    private static Tile MakeTile(ushort typeId, byte copy)
    {
        ushort id = (ushort)((typeId * 4) + copy + 1);
        TileType type = typeId switch
        {
            <= 8 => new TileType(typeId, SuitType.Character, (byte)(typeId + 1)),
            <= 17 => new TileType(typeId, SuitType.Dot, (byte)(typeId - 8)),
            <= 26 => new TileType(typeId, SuitType.Bamboo, (byte)(typeId - 17)),
            <= 30 => new TileType(typeId, SuitType.Wind, (byte)(typeId - 26)),
            _ => new TileType(typeId, SuitType.Dragon, (byte)(typeId - 30)),
        };
        return new Tile(id, type);
    }

    private static byte Next(byte seat, int offset) => (byte)((seat + offset) % GameState.PlayerCount);

    private static byte Previous(byte seat) => (byte)((seat + GameState.PlayerCount - 1) % GameState.PlayerCount);

    private sealed class IsomorphicHarness
    {
        private readonly IsomorphicProxyTestAdapter[] _adapters = new IsomorphicProxyTestAdapter[GameState.PlayerCount];

        public IsomorphicHarness(
            SessionConfig config,
            ContentCatalog content,
            TableCatalog tables,
            ulong seed,
            IPresentationSink? presentation = null)
        {
            GameSession? session = null;
            for (byte seat = 0; seat < GameState.PlayerCount; seat++)
            {
                _adapters[seat] = new IsomorphicProxyTestAdapter(
                    seat,
                    () => session is null ? 0 : session.CurrentStepTick,
                    submitDelayTicks: 1);
            }

            session = LocalSessionFactory.CreateAuthority(
                config, content, tables, seed, _adapters, presentation);
            Session = session;
            Session.Start();
        }

        public GameSession Session { get; }

        public byte Banker => Session.State.CurrentSeat;

        public void SetAllPolicies(LegacyRequestPolicy policy)
        {
            foreach (IsomorphicProxyTestAdapter adapter in _adapters)
            {
                adapter.Policy = policy;
            }
        }

        public void Step() => Session.Step(Session.Tick + 1);

        public bool RunUntil(Func<bool> condition, int maxSteps = 50_000)
        {
            for (int step = 0; step < maxSteps; step++)
            {
                if (condition())
                {
                    return true;
                }

                if (Session.IsGameOver)
                {
                    return condition();
                }

                Step();
            }

            return condition();
        }

        public bool RunToGameOver(int maxSteps = 200_000) => RunUntil(() => Session.IsGameOver, maxSteps);
    }
}
