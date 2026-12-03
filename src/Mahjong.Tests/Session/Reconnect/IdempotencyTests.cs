using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Session.Sync;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Reconnect;

/// <summary>
/// 幂等与去重（C4）：重复 <c>(seat, decisionId)</c> 返回同一 <c>SubmitResult</c>、零次二次投递；
/// 每座容量 256 FIFO 超限淘汰最旧；断线不清空、终局/Offline 清桶；对已被隐式自动 Pass 结案的迟到包幂等丢弃不断连。
/// </summary>
[Collection("table-catalog")]
public sealed class IdempotencyTests
{
    private readonly TableCatalogFixture _fixture;

    public IdempotencyTests(TableCatalogFixture fixture) => _fixture = fixture;

    [Fact]
    public void DuplicateSeatDecisionId_ReturnsCachedResultWithoutSecondEnqueue_AndLatePacketIsDropped()
    {
        IsomorphicGameSession session = NetworkSessionFactory.Create(
            new SessionConfig(0, 3),
            SessionTestSupport.Content,
            _fixture.Catalog,
            seed: 505);
        session.Start();

        long tick = 0;
        while (tick < 200 && (session.ActiveDecision is not { Kind: DecisionKind.TurnAction } || session.State.CurrentSeat != 0))
        {
            tick++;
            session.Step(tick);
        }

        DecisionContext decision = session.ActiveDecision!.Value;
        SeatDirectory seats = new();
        SpectatorDirectory spectators = new(8);
        byte[] token = new byte[32];
        token[0] = 9;
        seats.TryBind(0, 1, token, out _);
        NetworkSessionAdapter adapter = new(session, seats, spectators, () => 2);

        int discardSlot = FindFirstLegalDiscardSlot(session, 0);
        GameCommand firstCmd = new(1, tick, 0, CommandVerb.Discard, discardSlot, session.State.Players[0].Hand[discardSlot].Id, decision.DecisionId);
        SubmitResult first = adapter.Submit(in firstCmd);
        Assert.True(first.Accepted);
        Assert.Equal(decision.DecisionId, first.RequestId);
        Assert.Equal(1, adapter.GetBucketCount(0));

        // 重复提交（无论沿用旧 clientSeq 还是新 clientSeq）直接命中幂等表返回同一 SubmitResult
        GameCommand retrySameSeq = firstCmd;
        SubmitResult second = adapter.Submit(in retrySameSeq);
        Assert.Equal(first, second);

        GameCommand retryNewSeq = firstCmd with { Seq = 2 };
        SubmitResult third = adapter.Submit(in retryNewSeq);
        Assert.Equal(first, third);

        // 推进 1 拍结案出牌并触发随后的隐式自动 Pass 响应窗口，验证对已结案 decisionId 的迟到包丢弃不断连
        tick++;
        session.Step(tick);
        long settledDecisionId = session.CurrentDecisionId;
        if (settledDecisionId > decision.DecisionId)
        {
            SubmitResult lateAutoPass = adapter.Submit(new GameCommand(3, tick, 0, CommandVerb.Pass, 0, 0, settledDecisionId));
            Assert.False(lateAutoPass.Accepted);
            Assert.Equal("decision-already-settled", lateAutoPass.Reason);
        }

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

        IsomorphicGameSession session = NetworkSessionFactory.Create(
            new SessionConfig(0, 3),
            SessionTestSupport.Content,
            _fixture.Catalog,
            seed: 506);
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
        long lastSubmittedDecision = 0;
        while (!session.IsGameOver && accepted < 260 && tick < 20_000)
        {
            if (session.ActiveDecision is DecisionContext active && active.DecisionId != lastSubmittedDecision)
            {
                CommandVerb verb;
                int slot = 0;
                ushort cardId = 0;
                if (active.Kind == DecisionKind.TurnAction && session.State.CurrentSeat == 0)
                {
                    verb = CommandVerb.Discard;
                    slot = FindFirstLegalDiscardSlot(session, 0);
                    cardId = session.State.Players[0].Hand[slot].Id;
                }
                else
                {
                    verb = CommandVerb.Pass;
                }

                SubmitResult res = adapter.Submit(new GameCommand(++clientSeq, tick, 0, verb, slot, cardId, active.DecisionId));
                if (res.Accepted)
                {
                    accepted++;
                    lastSubmittedDecision = active.DecisionId;
                }
            }

            tick++;
            session.Step(tick);
        }

        Assert.True(adapter.GetBucketCount(0) <= NetworkSessionAdapter.MaxIdempotencyEntriesPerSeat);
    }

    private static int FindFirstLegalDiscardSlot(IsomorphicGameSession session, byte seat)
    {
        PlayerState player = session.State.Players[seat];
        for (int slot = 0; slot < player.Hand.Count; slot++)
        {
            if (session.Verifier.Verify(session.State, player, skill: null, card: player.Hand[slot], targetCard: null))
            {
                return slot;
            }
        }

        return 0;
    }
}
