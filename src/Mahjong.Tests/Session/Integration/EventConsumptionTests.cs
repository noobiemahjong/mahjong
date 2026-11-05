using Mahjong.Core.Content.Tables;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Stream;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Integration;

/// <summary>
/// 事件消费与可见性：seq 跨 Drain 连续递增且不重复、排空后不再返回；viewer=本人时他人 Deal 无 tileIds、
/// Drew.TileId=-1，viewer=255 全量且本人 tileIds 与全量视图逐元素相等；viewer 只影响本次编码，
/// 不改变事件顺序与其它事件 payload。
/// </summary>
/// <remarks>
/// 固定 seed 的来源：seq 用例用四 Bot 扫描选定的赢家 seed（7），事件种类覆盖赢家局；
/// 可见性用例用脚本化单人 seed 8，仅依赖「本人与他人的 Deal/Drew 都出现」（8 局必然满足），不依赖胜负。
/// </remarks>
[Collection("table-catalog")]
public sealed class EventConsumptionTests
{
    private readonly TableCatalogFixture _fixture;

    public EventConsumptionTests(TableCatalogFixture fixture) => _fixture = fixture;

    [Fact]
    public void SeqIsContiguousAcrossDrainsAndDrainIsDestructive()
    {
        GameSession session = SessionTestSupport.CreateFourBots(_fixture.Catalog, seed: 7);
        session.Start();

        List<SessionEvent> collected = [];
        long expectedSeq = 1;
        long lastTick = -1;

        Consume(session.DrainEvents(IntegrationSupport.FullViewSeat));
        while (!session.IsGameOver)
        {
            session.Step(session.Tick + 1);
            Consume(session.DrainEvents(IntegrationSupport.FullViewSeat));
        }

        // C8：各流独立消费；同 viewer 二次 Drain 为空。座位 0 流有自己的游标，全景排空不影响它。
        Assert.Empty(session.DrainEvents(IntegrationSupport.FullViewSeat));
        IReadOnlyList<SessionEvent> seatZero = session.DrainEvents(0);
        Assert.Equal(collected.Count, seatZero.Count);
        Assert.Empty(session.DrainEvents(0));
        Assert.True(collected.Count > 100, "整场事件过少，序号连续性断言可能空转。");
        Assert.Equal(collected.Count, expectedSeq - 1);

        // C8：座位流与全景流同 seq / 同 tick / 同种类；手牌类按座位 0 策略编码，其余事件逐字节相同。
        for (int index = 0; index < collected.Count; index++)
        {
            SessionEvent full = collected[index];
            SessionEvent seatEvent = seatZero[index];
            Assert.Equal(full.Seq, seatEvent.Seq);
            Assert.Equal(full.Tick, seatEvent.Tick);
            Assert.Equal(full.Kind, seatEvent.Kind);
            switch (full.Kind)
            {
                case SessionEventKind.Deal:
                {
                    DealPayload seatDeal = SessionEventPayloadReader.ReadDeal(seatEvent);
                    DealPayload fullDeal = SessionEventPayloadReader.ReadDeal(full);
                    Assert.Equal(fullDeal.Seat, seatDeal.Seat);
                    Assert.Equal(fullDeal.Count, seatDeal.Count);
                    if (seatDeal.Seat == 0)
                    {
                        Assert.Equal(fullDeal.TileIds, seatDeal.TileIds);
                    }
                    else
                    {
                        Assert.Empty(seatDeal.TileIds);
                        Assert.Equal(2, seatEvent.Payload.Length);
                    }

                    break;
                }

                case SessionEventKind.Drew:
                {
                    DrewPayload seatDrew = SessionEventPayloadReader.ReadDrew(seatEvent);
                    DrewPayload fullDrew = SessionEventPayloadReader.ReadDrew(full);
                    Assert.Equal(fullDrew.Seat, seatDrew.Seat);
                    Assert.Equal(fullDrew.WallCount, seatDrew.WallCount);
                    Assert.Equal(seatDrew.Seat == 0 ? fullDrew.TileId : -1, seatDrew.TileId);
                    break;
                }

                default:
                    Assert.True(
                        full.Payload.Span.SequenceEqual(seatEvent.Payload.Span),
                        $"事件 {index}（{full.Kind}）在全景与座位 0 流之间不应有差异。");
                    break;
            }
        }

        void Consume(IReadOnlyList<SessionEvent> batch)
        {
            foreach (SessionEvent sessionEvent in batch)
            {
                Assert.Equal(expectedSeq, sessionEvent.Seq);
                expectedSeq++;
                Assert.True(sessionEvent.Tick >= lastTick, "事件 Tick 不得倒退。");
                lastTick = sessionEvent.Tick;
                collected.Add(sessionEvent);
            }
        }
    }

    [Fact]
    public void ViewerSeatFiltersOnlyOwnDealAndDrewWhileFullViewIsComplete()
    {
        // seed 8：0 号真人、8 局；只要求本人/他人 Deal、Drew 均出现，不依赖起庄与胜负。
        const ulong seed = 8;
        IntegrationRun ownView = IntegrationSupport.RunScriptedSinglePlayer(
            _fixture.Catalog,
            seed,
            viewerSeat: 0);
        IntegrationRun fullView = IntegrationSupport.RunScriptedSinglePlayer(_fixture.Catalog, seed);

        Assert.True(ownView.GameOver);
        Assert.True(fullView.GameOver);
        Assert.Equal(fullView.Events.Count, ownView.Events.Count);

        int ownDeals = 0;
        int otherDeals = 0;
        int ownDraws = 0;
        int otherDraws = 0;

        for (int index = 0; index < fullView.Events.Count; index++)
        {
            SessionEvent own = ownView.Events[index];
            SessionEvent full = fullView.Events[index];
            Assert.Equal(full.Seq, own.Seq);
            Assert.Equal(full.Tick, own.Tick);
            Assert.Equal(full.Kind, own.Kind);

            switch (full.Kind)
            {
                case SessionEventKind.Deal:
                {
                    DealPayload ownDeal = SessionEventPayloadReader.ReadDeal(own);
                    DealPayload fullDeal = SessionEventPayloadReader.ReadDeal(full);
                    Assert.Equal(fullDeal.Seat, ownDeal.Seat);
                    Assert.Equal((byte)13, fullDeal.Count);
                    Assert.Equal(fullDeal.Count, ownDeal.Count);
                    Assert.Equal(13, fullDeal.TileIds.Length);
                    if (ownDeal.Seat == 0)
                    {
                        // 本人 Deal 的 tileIds 必须与全量视图逐元素相等（长度正确但内容写错/乱序也要判死）。
                        Assert.Equal(fullDeal.TileIds, ownDeal.TileIds);
                        Assert.Equal(13, ownDeal.TileIds.Length);
                        Assert.All(ownDeal.TileIds, tileId => Assert.InRange(tileId, 1, IntegrationSupport.TotalTileCount));
                        ownDeals++;
                    }
                    else
                    {
                        Assert.Empty(ownDeal.TileIds);
                        otherDeals++;
                    }

                    break;
                }

                case SessionEventKind.Drew:
                {
                    DrewPayload ownDrew = SessionEventPayloadReader.ReadDrew(own);
                    DrewPayload fullDrew = SessionEventPayloadReader.ReadDrew(full);
                    Assert.Equal(fullDrew.Seat, ownDrew.Seat);
                    Assert.Equal(fullDrew.WallCount, ownDrew.WallCount);
                    Assert.InRange(fullDrew.TileId, 1, IntegrationSupport.TotalTileCount);
                    if (ownDrew.Seat == 0)
                    {
                        Assert.Equal(fullDrew.TileId, ownDrew.TileId);
                        ownDraws++;
                    }
                    else
                    {
                        Assert.Equal(-1, ownDrew.TileId);
                        otherDraws++;
                    }

                    break;
                }

                case SessionEventKind.HandSync:
                    Assert.Fail("M0.2 不产出 HandSync。");
                    break;

                default:
                    Assert.True(
                        full.Payload.Span.SequenceEqual(own.Payload.Span),
                        $"事件 {index}（{full.Kind}）不应受观察座位影响。");
                    break;
            }
        }

        // 非空断言：本人与他人的 Deal/Drew 都实际出现过。
        Assert.True(ownDeals > 0);
        Assert.True(otherDeals > 0);
        Assert.True(ownDraws > 0);
        Assert.True(otherDraws > 0);
    }

    /// <summary>
    /// C8：座位 1–3 的 <see cref="GameSession.DrainEvents"/> 逐帧等于对应座位流，并按该座策略编码手牌类事件
    /// （本座 Deal/Drew 为真值，他座 Deal 2B、Drew tileId=-1）。映射若错到座位 0 或全景流，
    /// 数量、seq 或 Deal/Drew 的长度与取值会立即不等。
    /// </summary>
    [Fact]
    public void SeatViewersDrainMatchesSeatStreamsAndEncodeOwnSeatHandPolicy()
    {
        GameSession session = SessionTestSupport.CreateFourBots(_fixture.Catalog, seed: 7);
        session.Start();
        int steps = 0;
        while (!session.IsGameOver)
        {
            Assert.True(steps++ < IntegrationSupport.DefaultMaxSteps, "对局未在步数上限内结束。");
            session.Step(session.Tick + 1);
        }

        IReadOnlyList<SessionEvent> panorama = session.DrainEvents(IntegrationSupport.FullViewSeat);
        Assert.True(panorama.Count > 100, "整场事件过少，逐帧比对可能空转。");

        for (byte viewer = 1; viewer < GameState.PlayerCount; viewer++)
        {
            ISessionStream seatStream = session.Streams.ForSeat(viewer);
            IReadOnlyList<SessionEvent> drained = session.DrainEvents(viewer);
            IReadOnlyList<StreamFrame> frames = seatStream.GetFramesFrom(1);

            Assert.Equal(panorama.Count, drained.Count);
            Assert.Equal(frames.Count, drained.Count);
            Assert.Equal((long)drained.Count, seatStream.LastSeq);

            int ownDeals = 0;
            int otherDeals = 0;
            int ownDraws = 0;
            int otherDraws = 0;

            for (int index = 0; index < drained.Count; index++)
            {
                SessionEvent viewerEvent = drained[index];
                SessionEvent full = panorama[index];
                StreamFrame frame = frames[index];

                Assert.Equal((long)index + 1, viewerEvent.Seq);
                Assert.Equal(full.Seq, viewerEvent.Seq);
                Assert.Equal(frame.Seq, viewerEvent.Seq);
                Assert.Equal(frame.Tick, viewerEvent.Tick);
                Assert.Equal(full.Tick, viewerEvent.Tick);
                Assert.Equal(full.Kind, viewerEvent.Kind);
                Assert.Equal(StreamKindMap.ToSession(frame.Kind), viewerEvent.Kind);
                Assert.True(
                    frame.Payload.Span.SequenceEqual(viewerEvent.Payload.Span),
                    $"viewer {viewer} 事件 {index} 的帧 payload 与 DrainEvents 载荷不一致。");

                switch (full.Kind)
                {
                    case SessionEventKind.Deal:
                    {
                        DealPayload ownDeal = SessionEventPayloadReader.ReadDeal(viewerEvent);
                        DealPayload fullDeal = SessionEventPayloadReader.ReadDeal(full);
                        Assert.Equal(fullDeal.Seat, ownDeal.Seat);
                        Assert.Equal(fullDeal.Count, ownDeal.Count);
                        if (ownDeal.Seat == viewer)
                        {
                            Assert.Equal(fullDeal.TileIds, ownDeal.TileIds);
                            Assert.Equal(2 + (2 * ownDeal.Count), viewerEvent.Payload.Length);
                            ownDeals++;
                        }
                        else
                        {
                            Assert.Empty(ownDeal.TileIds);
                            Assert.Equal(2, viewerEvent.Payload.Length);
                            otherDeals++;
                        }

                        break;
                    }

                    case SessionEventKind.Drew:
                    {
                        DrewPayload ownDrew = SessionEventPayloadReader.ReadDrew(viewerEvent);
                        DrewPayload fullDrew = SessionEventPayloadReader.ReadDrew(full);
                        Assert.Equal(fullDrew.Seat, ownDrew.Seat);
                        Assert.Equal(fullDrew.WallCount, ownDrew.WallCount);
                        Assert.Equal(7, viewerEvent.Payload.Length);
                        if (ownDrew.Seat == viewer)
                        {
                            Assert.Equal(fullDrew.TileId, ownDrew.TileId);
                            Assert.InRange(ownDrew.TileId, 1, IntegrationSupport.TotalTileCount);
                            ownDraws++;
                        }
                        else
                        {
                            Assert.Equal(-1, ownDrew.TileId);
                            otherDraws++;
                        }

                        break;
                    }

                    default:
                        Assert.True(
                            full.Payload.Span.SequenceEqual(viewerEvent.Payload.Span),
                            $"viewer {viewer} 事件 {index}（{full.Kind}）不应受观察座位影响。");
                        break;
                }
            }

            Assert.True(ownDeals > 0, $"viewer {viewer} 未观察到本座 Deal。");
            Assert.True(otherDeals > 0, $"viewer {viewer} 未观察到他人 Deal。");
            Assert.True(ownDraws > 0, $"viewer {viewer} 未观察到本座 Drew。");
            Assert.True(otherDraws > 0, $"viewer {viewer} 未观察到他人 Drew。");
            Assert.Empty(session.DrainEvents(viewer));
        }
    }
}
