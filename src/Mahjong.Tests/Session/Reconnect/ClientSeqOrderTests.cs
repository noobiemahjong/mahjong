using Mahjong.Core.Flow;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Reconnect;

/// <summary>
/// <c>clientSeq</c> 单调性（T-3 §5/C8）：非单调（<c>&lt;= lastAcceptedClientSeq</c>）命令丢弃并记日志；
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
        GameSession session = SessionTestSupport.Create(new SessionConfig(0, 3), _fixture.Catalog, seed: 606);
        session.Start();

        SeatDirectory seats = new();
        SpectatorDirectory spectators = new(8);
        byte[] token = new byte[32];
        token[0] = 3;
        seats.TryBind(0, 1, token, out _);
        List<string> logs = [];
        NetworkSessionAdapter adapter = new(session, seats, spectators, () => 10, logs.Add);

        long tick = AdvanceToSeat0Request(session, 0);
        PendingRequest req1 = session.ActiveRequests.First(r => r.Seat == 0);
        SubmitResult ok1 = SubmitForRequest(adapter, session, req1, clientSeq: 5, tick);
        Assert.True(ok1.Accepted);
        Assert.Equal(5, adapter.GetLastAcceptedClientSeq(0));

        // 推进到下一个请求
        tick = AdvancePastRequest(session, tick, req1.RequestId);
        tick = AdvanceToSeat0Request(session, tick);
        PendingRequest req2 = session.ActiveRequests.First(r => r.Seat == 0);

        // 非单调 clientSeq（相等 5 与回退 4）丢弃并记日志
        SubmitResult dupSeq = SubmitForRequest(adapter, session, req2, clientSeq: 5, tick);
        Assert.False(dupSeq.Accepted);
        Assert.Equal("client-seq-out-of-order", dupSeq.Reason);

        SubmitResult lowerSeq = SubmitForRequest(adapter, session, req2, clientSeq: 4, tick);
        Assert.False(lowerSeq.Accepted);
        Assert.Equal("client-seq-out-of-order", lowerSeq.Reason);
        Assert.Contains(logs, line => line.Contains("non-monotonic", StringComparison.Ordinal));

        // 模拟重连换绑连接号 2：lastAcceptedClientSeq 不清零，续发 6 正常通过
        seats.TryBind(0, 2, token, out _);
        Assert.Equal(5, adapter.GetLastAcceptedClientSeq(0));
        SubmitResult ok2 = SubmitForRequest(adapter, session, req2, clientSeq: 6, tick);
        Assert.True(ok2.Accepted);
        Assert.Equal(6, adapter.GetLastAcceptedClientSeq(0));
    }

    private static long AdvanceToSeat0Request(GameSession session, long tick)
    {
        while (!session.IsGameOver && !session.ActiveRequests.Any(r => r.Seat == 0) && tick < 5000)
        {
            tick++;
            session.Step(tick);
        }

        Assert.Contains(session.ActiveRequests, r => r.Seat == 0);
        return tick;
    }

    private static long AdvancePastRequest(GameSession session, long tick, long requestId)
    {
        while (!session.IsGameOver && session.ActiveRequests.Any(r => r.RequestId == requestId) && tick < 5000)
        {
            tick++;
            session.Step(tick);
        }

        return tick;
    }

    private static SubmitResult SubmitForRequest(
        NetworkSessionAdapter adapter,
        GameSession session,
        PendingRequest request,
        long clientSeq,
        long tick)
    {
        CommandVerb verb = request.Kind == RequestKind.Discard ? CommandVerb.Discard : CommandVerb.Pass;
        ushort cardId = verb == CommandVerb.Discard ? session.State.Players[0].Hand[0].Id : (ushort)0;
        return adapter.Submit(new GameCommand(clientSeq, tick, 0, verb, 0, cardId, request.RequestId));
    }
}
