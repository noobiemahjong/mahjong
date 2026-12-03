using Mahjong.Core.Flow;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Session.Sync;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Reconnect;

/// <summary>
/// <c>clientSeq</c> 单调性（C4）：非单调（<c>&lt;= lastAcceptedClientSeq</c>）命令丢弃并记日志；
/// 重连后 <c>lastAcceptedClientSeq</c> 不清零，续发递增序号不被误判乱序。
/// </summary>
[Collection("table-catalog")]
public sealed class ClientSeqOrderTests
{
    private readonly TableCatalogFixture _fixture;

    public ClientSeqOrderTests(TableCatalogFixture fixture) => _fixture = fixture;

    [Fact]
    public void NonMonotonicClientSeq_IsDropped_AndReconnectContinuationSucceeds()
    {
        IsomorphicGameSession session = NetworkSessionFactory.Create(
            new SessionConfig(0, 3),
            SessionTestSupport.Content,
            _fixture.Catalog,
            seed: 606);
        session.Start();

        SeatDirectory seats = new();
        SpectatorDirectory spectators = new(8);
        byte[] token = new byte[32];
        token[0] = 3;
        seats.TryBind(0, 1, token, out _);
        List<string> logs = [];
        NetworkSessionAdapter adapter = new(session, seats, spectators, () => 10, logs.Add);

        long tick = AdvanceToSeat0TurnAction(session, 0);
        DecisionContext decision1 = session.ActiveDecision!.Value;
        SubmitResult ok1 = SubmitForDecision(adapter, session, decision1, clientSeq: 5, tick);
        Assert.True(ok1.Accepted);
        Assert.Equal(5, adapter.GetLastAcceptedClientSeq(0));

        // 推进到下一个属于 0 座的回合决策点
        tick = AdvancePastDecision(session, tick, decision1.DecisionId);
        tick = AdvanceToSeat0TurnAction(session, tick);
        DecisionContext decision2 = session.ActiveDecision!.Value;

        // 非单调 clientSeq（相等 5 与回退 4）丢弃并记日志
        SubmitResult dupSeq = SubmitForDecision(adapter, session, decision2, clientSeq: 5, tick);
        Assert.False(dupSeq.Accepted);
        Assert.Equal("client-seq-out-of-order", dupSeq.Reason);

        SubmitResult lowerSeq = SubmitForDecision(adapter, session, decision2, clientSeq: 4, tick);
        Assert.False(lowerSeq.Accepted);
        Assert.Equal("client-seq-out-of-order", lowerSeq.Reason);
        Assert.Contains(logs, line => line.Contains("non-monotonic", StringComparison.Ordinal));

        // 模拟重连换绑连接号 2：lastAcceptedClientSeq 不清零，续发 6 正常通过
        seats.TryBind(0, 2, token, out _);
        Assert.Equal(5, adapter.GetLastAcceptedClientSeq(0));
        SubmitResult ok2 = SubmitForDecision(adapter, session, decision2, clientSeq: 6, tick);
        Assert.True(ok2.Accepted);
        Assert.Equal(6, adapter.GetLastAcceptedClientSeq(0));
    }

    private static long AdvanceToSeat0TurnAction(IsomorphicGameSession session, long tick)
    {
        while (!session.IsGameOver && tick < 5000)
        {
            if (session.ActiveDecision is { Kind: DecisionKind.TurnAction } && session.State.CurrentSeat == 0)
            {
                return tick;
            }

            tick++;
            session.Step(tick);
        }

        Assert.True(session.ActiveDecision is { Kind: DecisionKind.TurnAction } && session.State.CurrentSeat == 0);
        return tick;
    }

    private static long AdvancePastDecision(IsomorphicGameSession session, long tick, long decisionId)
    {
        while (!session.IsGameOver && session.ActiveDecision?.DecisionId == decisionId && tick < 5000)
        {
            tick++;
            session.Step(tick);
        }

        return tick;
    }

    private static SubmitResult SubmitForDecision(
        NetworkSessionAdapter adapter,
        IsomorphicGameSession session,
        DecisionContext decision,
        long clientSeq,
        long tick)
    {
        CommandVerb verb = decision.Kind == DecisionKind.TurnAction ? CommandVerb.Discard : CommandVerb.Pass;
        ushort cardId = verb == CommandVerb.Discard ? session.State.Players[0].Hand[0].Id : (ushort)0;
        return adapter.Submit(new GameCommand(clientSeq, tick, 0, verb, 0, cardId, decision.DecisionId));
    }
}
