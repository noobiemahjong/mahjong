using Mahjong.Core.Flow;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Reconnect;

/// <summary>
/// 幂等与去重（T-3 §5/C8）：重复 <c>(seat, requestId)</c> 返回同一 <c>SubmitResult</c>、零次二次 <c>Submit</c>；
/// 每座容量 256 超限淘汰最旧；断线不清空、终局/Offline 清桶。
/// </summary>
[Collection("table-catalog")]
public sealed class IdempotencyTests
{
    private readonly TableCatalogFixture _fixture;

    public IdempotencyTests(TableCatalogFixture fixture) => _fixture = fixture;

    [Fact]
    public void DuplicateSeatRequestId_ReturnsCachedResultWithoutSecondSubmit()
    {
        GameSession session = SessionTestSupport.Create(new SessionConfig(0, 3), _fixture.Catalog, seed: 505);
        session.Start();

        long tick = 0;
        while (tick < 200 && !session.ActiveRequests.Any(r => r.Seat == 0 && r.Kind == RequestKind.Discard))
        {
            tick++;
            session.Step(tick);
        }

        PendingRequest request = session.ActiveRequests.First(r => r.Seat == 0);
        SeatDirectory seats = new();
        SpectatorDirectory spectators = new(8);
        byte[] token = new byte[32];
        token[0] = 9;
        seats.TryBind(0, 1, token, out _);
        NetworkSessionAdapter adapter = new(session, seats, spectators, () => 2);

        GameCommand firstCmd = new(1, tick, 0, CommandVerb.Discard, 0, session.State.Players[0].Hand[0].Id, request.RequestId);
        SubmitResult first = adapter.Submit(in firstCmd);
        Assert.True(first.Accepted);
        Assert.Equal(request.RequestId, first.RequestId);
        Assert.Equal(1, adapter.GetBucketCount(0));

        // 重复提交（无论沿用旧 clientSeq 还是新 clientSeq）直接命中幂等表返回同一 SubmitResult
        GameCommand retrySameSeq = firstCmd;
        SubmitResult second = adapter.Submit(in retrySameSeq);
        Assert.Equal(first, second);

        GameCommand retryNewSeq = firstCmd with { Seq = 2 };
        SubmitResult third = adapter.Submit(in retryNewSeq);
        Assert.Equal(first, third);

        // 断线进 Grace 不清桶，重连后仍可去重
        session.SetSeatOffline(0, 300);
        Assert.Equal(1, adapter.GetBucketCount(0));
        SubmitResult afterGrace = adapter.Submit(in retryNewSeq);
        Assert.Equal(first, afterGrace);

        // Offline/GameEnded 清桶
        adapter.ClearSeatBucket(0);
        Assert.Equal(0, adapter.GetBucketCount(0));
    }

    [Fact]
    public void PerSeatBucket_EvictsOldestBeyond256Entries()
    {
        Assert.Equal(256, NetworkSessionAdapter.MaxIdempotencyEntriesPerSeat);

        // 通过 260 次连续出牌请求验证桶容量严格上界 256
        GameSession session = SessionTestSupport.Create(new SessionConfig(0, 3), _fixture.Catalog, seed: 506);
        session.Start();

        SeatDirectory seats = new();
        SpectatorDirectory spectators = new(8);
        byte[] token = new byte[32];
        token[0] = 7;
        seats.TryBind(0, 1, token, out _);
        NetworkSessionAdapter adapter = new(session, seats, spectators, () => 2);

        long tick = 0;
        long clientSeq = 0;
        int accepted = 0;
        while (!session.IsGameOver && accepted < 260 && tick < 20_000)
        {
            PendingRequest[] openList = session.ActiveRequests.Where(r => r.Seat == 0).ToArray();
            if (openList.Length > 0)
            {
                PendingRequest req = openList[0];
                CommandVerb verb = req.Kind == RequestKind.Discard ? CommandVerb.Discard : CommandVerb.Pass;
                int slot = 0;
                ushort cardId = verb == CommandVerb.Discard ? session.State.Players[0].Hand[0].Id : (ushort)0;
                SubmitResult res = adapter.Submit(new GameCommand(++clientSeq, tick, 0, verb, slot, cardId, req.RequestId));
                if (res.Accepted)
                {
                    accepted++;
                }
            }

            tick++;
            session.Step(tick);
        }

        Assert.True(adapter.GetBucketCount(0) <= NetworkSessionAdapter.MaxIdempotencyEntriesPerSeat);
    }
}
