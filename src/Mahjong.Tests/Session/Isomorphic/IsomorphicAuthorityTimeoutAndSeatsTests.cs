using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Sync;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Isomorphic;

/// <summary>
/// M2.6 T-3a 判据 C4（超时）与 C6（座位状态机 Online/Grace/Bot/Offline、ScanGraceDeadlines、ResumeSeat）单测。
/// </summary>
[Collection("table-catalog")]
public sealed class IsomorphicAuthorityTimeoutAndSeatsTests
{
    private readonly TableCatalogFixture _fixture;

    public IsomorphicAuthorityTimeoutAndSeatsTests(TableCatalogFixture fixture) => _fixture = fixture;

    [Fact]
    public void TurnTimeout_AutoDiscardsFirstLegalNonJokerSlotAtExactDeadlineTick()
    {
        var config = new SessionConfig(
            HumanSeat: 0,
            BotCount: 3,
            TickRate: 10,
            TurnTimeoutTicks: 20,
            ResponseTimeoutTicks: 10,
            GraceTicks: 30);
        var sink = new RecordingPresentationSink();
        GameSession session = LocalSessionFactory.CreateAuthority(
            config, SessionTestSupport.Content, _fixture.Catalog, seed: 7, presentation: sink);
        session.Start();

        // 推进直到 0 号真人回合
        int guard = 0;
        while (session.ActiveDecision is not { Kind: DecisionKind.TurnAction } || session.State.CurrentSeat != 0)
        {
            session.Step(session.Tick + 1);
            Assert.True(++guard < 500, "未在 500 tick 内轮到 0 号真人。");
        }

        DecisionContext decision = session.ActiveDecision!.Value;
        long startTick = decision.StartTick;
        long deadlineTick = decision.DeadlineTick;
        Assert.Equal(startTick + 20, deadlineTick);

        // 把 0 号手牌槽位 0 换成鬼牌（红中，typeId=31），确认超时自动出牌跳过鬼牌选槽位 1
        PlayerState human = session.State.Players[0];
        Tile jokerTile = new(125, new TileType(31, SuitType.Dragon, 1));
        Tile firstLegal = new(1, new TileType(0, SuitType.Character, 1));
        Tile[] oldHand = human.Hand.Items.ToArray();
        human.Hand.Clear();
        human.Hand.Append(jokerTile);
        human.Hand.Append(firstLegal);
        for (int i = 2; i < oldHand.Length; i++)
        {
            if (oldHand[i].Id != jokerTile.Id && oldHand[i].Id != firstLegal.Id)
            {
                human.Hand.Append(oldHand[i]);
            }
            else
            {
                human.Hand.Append(new Tile((ushort)(40 + i), new TileType((ushort)((40 + i - 1) / 4), SuitType.Dot, 2)));
            }
        }

        // deadline - 1 时仍未出牌
        while (session.Tick < deadlineTick - 1)
        {
            session.Step(session.Tick + 1);
        }

        Assert.Equal(decision.DecisionId, session.ActiveDecision!.Value.DecisionId);

        // 到达 deadlineTick 当拍自动出牌槽位 1
        session.Step(deadlineTick);

        IReadOnlyList<SyncRecord> panorama = session.StreamHub!.ForPanorama().GetRecordsFrom(1);
        ActionAnswerPayload answer = panorama
            .Where(r => r.Kind == SyncKind.ActionAnswer && r.ActionAnswer.DecisionId == decision.DecisionId)
            .Select(r => r.ActionAnswer)
            .Single();
        Assert.Equal((byte)0, answer.Seat);
        Assert.Equal(CommandVerb.Discard, answer.Verb);
        Assert.Equal((ushort)1, answer.Slot);
        Assert.Equal(deadlineTick, answer.AuthorityTick);
    }

    [Fact]
    public void C6_GraceDeadline_SwitchesProxyToBotAndPublishesSeatState()
    {
        var config = new SessionConfig(
            HumanSeat: 0,
            BotCount: 3,
            TickRate: 10,
            TurnTimeoutTicks: 200,
            ResponseTimeoutTicks: 100,
            GraceTicks: 5);
        var sink = new RecordingPresentationSink();
        GameSession session = LocalSessionFactory.CreateAuthority(
            config, SessionTestSupport.Content, _fixture.Catalog, seed: 7, presentation: sink);
        session.Start();

        Assert.Equal(SeatState.Online, session.GetSeatState(0));
        Assert.Equal(SeatState.Bot, session.GetSeatState(1));
        Assert.IsType<LocalUiPlayerProxy>(session.GetActiveProxy(0));

        // 推进到 0 号真人回合
        int guard = 0;
        while (session.ActiveDecision is not { Kind: DecisionKind.TurnAction } || session.State.CurrentSeat != 0)
        {
            session.Step(session.Tick + 1);
            Assert.True(++guard < 500);
        }

        long decisionId = session.ActiveDecision!.Value.DecisionId;
        long offlineTick = session.Tick;
        session.SetSeatOffline(0, graceTicks: 5);
        Assert.Equal(SeatState.Grace, session.GetSeatState(0));
        Assert.Equal(offlineTick + 5, session.Seats[0].GraceDeadlineTick);

        // 宽限期内重复 SetSeatOffline 为自环，不延长截止
        session.SetSeatOffline(0, graceTicks: 50);
        Assert.Equal(offlineTick + 5, session.Seats[0].GraceDeadlineTick);

        // 到 deadline - 1 仍为 Grace，代理未切
        for (int i = 0; i < 4; i++)
        {
            session.Step(session.Tick + 1);
        }

        Assert.Equal(SeatState.Grace, session.GetSeatState(0));
        Assert.IsType<LocalUiPlayerProxy>(session.GetActiveProxy(0));

        // 到达 deadline 当拍切 BotPlayerProxy 并发布 SeatControl(Bot)
        session.Step(session.Tick + 1);
        Assert.Equal(SeatState.Bot, session.GetSeatState(0));
        Assert.True(session.Seats[0].BotDriven);
        Assert.IsType<BotPlayerProxy>(session.GetActiveProxy(0));

        // 通道六流收到 Grace 与 Bot 状态控制记录
        IReadOnlyList<SyncRecord> panorama = session.StreamHub!.ForPanorama().GetRecordsFrom(1);
        SeatState[] seat0Transitions = panorama
            .Where(r => r.Kind == SyncKind.SeatControl
                && r.SeatControl.ControlKind == SeatControlKind.SeatState
                && r.SeatControl.Seat == 0)
            .Select(r => (SeatState)r.SeatControl.Value)
            .ToArray();
        Assert.Equal([SeatState.Online, SeatState.Grace, SeatState.Bot], seat0Transitions);

        // Bot 接管后在 DelayTicks（10Hz=10 tick）内自动完成当前未决决策
        int delayTicks = BotPlayerProxy.ComputeDelayTicks(10);
        for (int i = 0; i < delayTicks; i++)
        {
            session.Step(session.Tick + 1);
        }

        Assert.Contains(
            session.StreamHub!.ForPanorama().GetRecordsFrom(1),
            r => r.Kind == SyncKind.ActionAnswer && r.ActionAnswer.DecisionId == decisionId);
    }

    [Fact]
    public void C6_BeginReconnectPausesGraceAndResumeSeatRestoresProxyAndResetsDeadline()
    {
        var config = new SessionConfig(
            HumanSeat: 0,
            BotCount: 3,
            TickRate: 10,
            TurnTimeoutTicks: 30,
            ResponseTimeoutTicks: 15,
            GraceTicks: 5);
        GameSession session = LocalSessionFactory.CreateAuthority(
            config, SessionTestSupport.Content, _fixture.Catalog, seed: 7);
        session.Start();

        int guard = 0;
        while (session.ActiveDecision is not { Kind: DecisionKind.TurnAction } || session.State.CurrentSeat != 0)
        {
            session.Step(session.Tick + 1);
            Assert.True(++guard < 500);
        }

        IPlayerProxy originalProxy = session.GetActiveProxy(0);
        var uiProxy = Assert.IsType<LocalUiPlayerProxy>(originalProxy);
        DecisionContext initialDecision = session.ActiveDecision!.Value;
        long initialDeadline = initialDecision.DeadlineTick;

        // 1. 断线进入宽限，挂起重连后跨过 graceDeadline 不切 Bot
        session.SetSeatOffline(0, graceTicks: 5);
        session.BeginReconnect(0);
        for (int i = 0; i < 7; i++)
        {
            session.Step(session.Tick + 1);
        }

        Assert.Equal(SeatState.Grace, session.GetSeatState(0));

        // 2. 取消重连后下一拍即切 Bot
        session.CancelReconnect(0);
        session.Step(session.Tick + 1);
        Assert.Equal(SeatState.Bot, session.GetSeatState(0));
        Assert.IsType<BotPlayerProxy>(session.GetActiveProxy(0));

        // 3. 在 Bot 延迟到期前 ResumeSeat：切回原代理、状态回 Online、重置未决决策 deadline
        long resumeTick = session.Tick;
        session.ResumeSeat(0);
        Assert.Equal(SeatState.Online, session.GetSeatState(0));
        Assert.False(session.Seats[0].BotDriven);
        Assert.Same(originalProxy, session.GetActiveProxy(0));

        DecisionContext resetDecision = session.ActiveDecision!.Value;
        Assert.Equal(initialDecision.DecisionId, resetDecision.DecisionId);
        Assert.Equal(resumeTick + config.TurnTimeoutTicks, resetDecision.DeadlineTick);
        Assert.True(resetDecision.DeadlineTick > initialDeadline);

        // 跨过原 deadline 仍不超时，且真人可以正常提交出牌
        while (session.Tick < initialDeadline + 2)
        {
            session.Step(session.Tick + 1);
        }

        Assert.Equal(initialDecision.DecisionId, session.ActiveDecision!.Value.DecisionId);

        int legalSlot = FirstLegalSlot(session, 0);
        Assert.True(uiProxy.SubmitFromUi(initialDecision.DecisionId, CommandVerb.Discard, legalSlot));
        session.Step(session.Tick + 1);

        Assert.Contains(
            session.StreamHub!.ForPanorama().GetRecordsFrom(1),
            r => r.Kind == SyncKind.ActionAnswer
                && r.ActionAnswer.DecisionId == initialDecision.DecisionId
                && r.ActionAnswer.Seat == 0
                && r.ActionAnswer.Verb == CommandVerb.Discard
                && r.ActionAnswer.Slot == (ushort)legalSlot);
    }

    [Fact]
    public void C6_GameOver_MarksAllSeatsOfflineAndIgnoresSubsequentSeatTransitions()
    {
        GameSession session = LocalSessionFactory.CreateFourBots(
            SessionTestSupport.Content, _fixture.Catalog, seed: 7);
        session.Start();
        for (int step = 0; step < 200_000 && !session.IsGameOver; step++)
        {
            session.Step(session.Tick + 1);
        }

        Assert.True(session.IsGameOver);
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            Assert.Equal(SeatState.Offline, session.GetSeatState(seat));
        }

        long lastSeq = session.StreamHub!.ForPanorama().LastSeq;
        session.SetSeatOffline(0, 10);
        session.ResumeSeat(0);
        session.TakeoverByBot(0);
        Assert.Equal(lastSeq, session.StreamHub.ForPanorama().LastSeq);
        Assert.Equal(SeatState.Offline, session.GetSeatState(0));
    }

    private static int FirstLegalSlot(GameSession session, byte seat)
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
}
