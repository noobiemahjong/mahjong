using Mahjong.Core.Content.Tables;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Stream;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Rules;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Network;

/// <summary>
/// 下发与过滤面：<see cref="GameSession.GetStream"/> 的视角选择、request 类事件的帧级可见性，
/// 以及 <c>0x1B Reveal</c>/<c>0x1C HandCount</c> 六流同载荷与两个结算点的产出位置。
/// <c>0x15 RequestOpened</c> 只投目标座与全景：身份盲观战与其他座位在该事件上整帧缺失（不产空帧）；
/// <c>0x16 RequestClosed</c> 仍是六流公开事件。
/// </summary>
[Collection("table-catalog")]
public sealed class StreamFilteringTests
{
    private readonly TableCatalogFixture _fixture;

    public StreamFilteringTests(TableCatalogFixture fixture) => _fixture = fixture;

    [Fact]
    public void GetStream_MapsSeatAndPanoramaViews_AndRejectsOtherValues()
    {
        GameSession session = SessionTestSupport.CreateFourBots(_fixture.Catalog, seed: 42);

        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            ISessionStream stream = session.GetStream(seat);
            Assert.Same(session.Streams.ForSeat(seat), stream);
            Assert.Equal(StreamVisibility.Seat, stream.Visibility.Kind);
            Assert.Equal(seat, stream.Visibility.Seat);
        }

        ISessionStream panorama = session.GetStream(255);
        Assert.Same(session.Streams.ForPanorama(), panorama);
        Assert.Equal(StreamVisibility.Panorama, panorama.Visibility.Kind);
        Assert.Throws<ArgumentOutOfRangeException>(() => session.GetStream(4));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.GetStream(254));
    }

    [Fact]
    public void RequestOpened_OnlyTargetSeatAndPanoramaGetAFrame()
    {
        var buffer = new SessionEventBuffer();
        buffer.EmitRequestOpened(
            tick: 3,
            new PendingRequest(7, 1, RequestKind.Discard, AllowedVerbs.Discard | AllowedVerbs.Kong, 615));
        buffer.EmitRequestOpened(
            tick: 3,
            new PendingRequest(8, 3, RequestKind.Pong, AllowedVerbs.Pong | AllowedVerbs.Pass, 700));

        // C11：目标座各收自己的一条；其余座位与身份盲观战零帧；全景收两条。
        RequestOpenedPayload ownSeat = Assert.Single(OpenedPayloads(buffer.Streams.ForSeat(1)));
        Assert.Equal(7, ownSeat.RequestId);
        Assert.Equal((byte)1, ownSeat.Seat);
        Assert.Equal(RequestKind.Discard, ownSeat.Kind);
        Assert.Equal(AllowedVerbs.Discard | AllowedVerbs.Kong, ownSeat.Allowed);
        Assert.Equal(615, ownSeat.DeadlineTick);

        Assert.Empty(OpenedPayloads(buffer.Streams.ForSeat(0)));
        Assert.Empty(OpenedPayloads(buffer.Streams.ForSeat(2)));
        Assert.Equal(8L, Assert.Single(OpenedPayloads(buffer.Streams.ForSeat(3))).RequestId);
        Assert.Empty(OpenedPayloads(buffer.Streams.ForSpectator()));

        RequestOpenedPayload[] panorama = OpenedPayloads(buffer.Streams.ForPanorama());
        Assert.Equal(new long[] { 7, 8 }, panorama.Select(payload => payload.RequestId).ToArray());
        Assert.Equal(new byte[] { 1, 3 }, panorama.Select(payload => payload.Seat).ToArray());

        // 载荷是公开元数据：投递出去的帧恒 20B，且只投两条座位流与全景。
        StreamFrame[] delivered = DeliveredRequestOpened(buffer);
        Assert.Equal(4, delivered.Length);
        Assert.All(delivered, frame => Assert.Equal(20, frame.Payload.Length));
        Assert.Equal(panorama[0], ReadOpened(delivered[0]));
        Assert.Equal(panorama[1], ReadOpened(delivered[3]));
    }

    [Fact]
    public void RequestClosed_IsPublicAndIdenticalInAllSixStreams()
    {
        var buffer = new SessionEventBuffer();
        PendingRequest request = new(9, 2, RequestKind.Pong, AllowedVerbs.Pong | AllowedVerbs.Kong | AllowedVerbs.Pass, 300);
        buffer.EmitRequestOpened(tick: 4, request);
        buffer.EmitRequestClosed(
            tick: 4,
            request,
            RequestOutcomeKind.Answered,
            new GameCommand(4, 15, 2, CommandVerb.Kong, 2, 21, 9));

        byte[][] payloads = PayloadsOf(buffer, StreamEventKind.RequestClosed);

        // C11：结算仍是公开事件——六条流各一帧，观战与全景同字节。
        Assert.All(payloads, payload => Assert.Equal(16, payload.Length));
        Assert.All(payloads, payload => Assert.Equal(payloads[4], payload));
        Assert.All(payloads, payload => Assert.Equal(payloads[5], payload));

        // C11：同一 tick 的请求打开帧只进 2 号座位流与全景，观战与其他座位没有该帧。
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            IReadOnlyList<StreamFrame> frames = buffer.Streams.ForSeat(seat).GetFramesFrom(1);
            Assert.Single(frames, frame => frame.Kind == StreamEventKind.RequestClosed);
            Assert.Equal(seat == 2, frames.Any(frame => frame.Kind == StreamEventKind.RequestOpened));
        }

        IReadOnlyList<StreamFrame> spectator = buffer.Streams.ForSpectator().GetFramesFrom(1);
        Assert.Single(spectator, frame => frame.Kind == StreamEventKind.RequestClosed);
        Assert.DoesNotContain(spectator, frame => frame.Kind == StreamEventKind.RequestOpened);
        Assert.Equal(
            2,
            buffer.Streams.ForPanorama().GetFramesFrom(1).Count(frame =>
                frame.Kind == StreamEventKind.RequestOpened || frame.Kind == StreamEventKind.RequestClosed));

        RequestClosedPayload closed = SessionEventPayloadReader.ReadRequestClosed(
            Assert.Single(buffer.Drain(255), sessionEvent => sessionEvent.Kind == SessionEventKind.RequestClosed));
        Assert.Equal(RequestOutcomeKind.Answered, closed.Outcome);
        Assert.Equal(CommandVerb.Kong, closed.Answer!.Value.Verb);
    }

    [Fact]
    public void Reveal_IsIdenticalInAllSixStreams_WithFullTileIds()
    {
        var buffer = new SessionEventBuffer();
        buffer.EmitReveal(tick: 5, seat: 2, tiles: ThirteenTiles());

        byte[][] payloads = PayloadsOf(buffer, StreamEventKind.Reveal);

        // 公开事件：身份盲观战与全景同字节，长度 2 + 13 × 2。
        Assert.All(payloads, payload => Assert.Equal(28, payload.Length));
        Assert.All(payloads, payload => Assert.Equal(payloads[5], payload));
        RevealPayload reveal = SessionEventPayloadReader.ReadReveal(Assert.Single(buffer.Drain(0)));
        Assert.Equal((byte)2, reveal.Seat);
        Assert.Equal((byte)13, reveal.Count);
        Assert.Equal(ThirteenTiles().Select(tile => tile.Id).ToArray(), reveal.TileIds);
    }

    [Fact]
    public void Reveal_IsNotDegradedForOtherSeatStreams_UnlikeDeal()
    {
        var buffer = new SessionEventBuffer();
        buffer.EmitDeal(tick: 2, seat: 2, tiles: ThirteenTiles());
        buffer.EmitReveal(tick: 2, seat: 2, tiles: ThirteenTiles());

        IReadOnlyList<StreamFrame> otherSeat = buffer.Streams.ForSeat(0).Drain(0);
        byte[] deal = Assert.Single(otherSeat, frame => frame.Kind == StreamEventKind.Deal).Payload.ToArray();
        byte[] reveal = Assert.Single(otherSeat, frame => frame.Kind == StreamEventKind.Reveal).Payload.ToArray();
        byte[] ownSeatDeal = Assert.Single(
            buffer.Streams.ForSeat(2).Drain(0),
            frame => frame.Kind == StreamEventKind.Deal).Payload.ToArray();

        Assert.Equal(2, deal.Length);
        Assert.Equal(28, ownSeatDeal.Length);
        Assert.Equal(28, reveal.Length);
        Assert.Equal(otherSeat[1].Payload.ToArray(), reveal);
    }

    [Fact]
    public void HandCount_IsTwoBytesInAllSixStreams()
    {
        var buffer = new SessionEventBuffer();
        buffer.EmitHandCount(tick: 6, seat: 3, count: 13);

        byte[][] payloads = PayloadsOf(buffer, StreamEventKind.HandCount);

        Assert.All(payloads, payload => Assert.Equal(new byte[] { 3, 13 }, payload));
        HandCountPayload counted = SessionEventPayloadReader.ReadHandCount(Assert.Single(buffer.Drain(255)));
        Assert.Equal((byte)3, counted.Seat);
        Assert.Equal((byte)13, counted.Count);
    }

    [Fact]
    public void RevealAtWin_PrecedesRoundEnded_WithWinnerHand()
    {
        GameSession session = SessionTestSupport.CreateFourBots(_fixture.Catalog, seed: 7);
        session.Start();
        SessionDriver driver = SessionTestSupport.CreateDriver(session, _fixture.Catalog);
        Assert.True(driver.RunUntil(() => driver.Events.Any(sessionEvent =>
            sessionEvent.Kind == SessionEventKind.RoundEnded
            && SessionEventPayloadReader.ReadRoundEnded(sessionEvent).WinnerSeat >= 0)));

        int endIndex = driver.Events
            .Select((sessionEvent, index) => (sessionEvent, index))
            .First(pair => pair.sessionEvent.Kind == SessionEventKind.RoundEnded
                && SessionEventPayloadReader.ReadRoundEnded(pair.sessionEvent).WinnerSeat >= 0)
            .index;
        SessionEvent ended = driver.Events[endIndex];
        byte winner = (byte)SessionEventPayloadReader.ReadRoundEnded(ended).WinnerSeat;

        Assert.Equal(SessionEventKind.Reveal, driver.Events[endIndex - 1].Kind);
        RevealPayload reveal = SessionEventPayloadReader.ReadReveal(driver.Events[endIndex - 1]);
        Assert.Equal(ended.Tick, driver.Events[endIndex - 1].Tick);
        Assert.Equal(winner, reveal.Seat);
        // 手牌张数已扣除副露（每副露 3 张）：赢家手牌 + 3 × 副露数 = 14，故只断言非空且计数自洽。
        Assert.InRange(reveal.Count, 2, 14);
        Assert.Equal(reveal.Count, reveal.TileIds.Length);
        Assert.All(reveal.TileIds, tileId => Assert.InRange(tileId, 1, 136));

        // 胡牌只摊赢家：同 tick 的 Reveal 恰一条。
        Assert.Single(
            driver.Events.Take(endIndex),
            sessionEvent => sessionEvent.Kind == SessionEventKind.Reveal && sessionEvent.Tick == ended.Tick);
    }

    [Fact]
    public void RevealAtDraw_EmitsAllFourSeatsBeforeRoundEnded()
    {
        GameSession session = SessionTestSupport.CreateFourBots(_fixture.Catalog, seed: 7);
        session.Start();
        SessionDriver driver = SessionTestSupport.CreateDriver(session, _fixture.Catalog);
        Assert.True(driver.RunUntil(() => driver.Events.Any(sessionEvent =>
            sessionEvent.Kind == SessionEventKind.RoundEnded
            && SessionEventPayloadReader.ReadRoundEnded(sessionEvent).WinnerSeat == -1)));

        int endIndex = driver.Events
            .Select((sessionEvent, index) => (sessionEvent, index))
            .First(pair => pair.sessionEvent.Kind == SessionEventKind.RoundEnded
                && SessionEventPayloadReader.ReadRoundEnded(pair.sessionEvent).WinnerSeat == -1)
            .index;
        SessionEvent ended = driver.Events[endIndex];

        RevealPayload[] reveals = driver.Events
            .Take(endIndex)
            .Where(sessionEvent => sessionEvent.Kind == SessionEventKind.Reveal && sessionEvent.Tick == ended.Tick)
            .Select(SessionEventPayloadReader.ReadReveal)
            .ToArray();

        Assert.Equal(GameState.PlayerCount, reveals.Length);
        Assert.Equal(new byte[] { 0, 1, 2, 3 }, reveals.Select(reveal => reveal.Seat).ToArray());
        Assert.All(reveals, reveal => Assert.Equal(reveal.Count, reveal.TileIds.Length));
        Assert.All(reveals, reveal => Assert.All(reveal.TileIds, tileId => Assert.InRange(tileId, 1, 136)));
        Assert.Equal(SessionEventKind.Reveal, driver.Events[endIndex - 1].Kind);
    }

    /// <summary>本流收到的请求打开帧，按 seq 升序。</summary>
    private static RequestOpenedPayload[] OpenedPayloads(ISessionStream stream) =>
    [
        .. stream.GetFramesFrom(1)
            .Where(frame => frame.Kind == StreamEventKind.RequestOpened)
            .Select(ReadOpened),
    ];

    /// <summary>六条流里实际投递出去的请求打开帧，按 0–3 座位、观战、全景的顺序拼接。</summary>
    private static StreamFrame[] DeliveredRequestOpened(SessionEventBuffer buffer) =>
    [
        .. new[]
            {
                buffer.Streams.ForSeat(0),
                buffer.Streams.ForSeat(1),
                buffer.Streams.ForSeat(2),
                buffer.Streams.ForSeat(3),
                buffer.Streams.ForSpectator(),
                buffer.Streams.ForPanorama(),
            }
            .SelectMany(stream => stream.GetFramesFrom(1))
            .Where(frame => frame.Kind == StreamEventKind.RequestOpened),
    ];

    private static RequestOpenedPayload ReadOpened(StreamFrame frame) =>
        SessionEventPayloadReader.ReadRequestOpened(
            new SessionEvent(frame.Seq, frame.Tick, SessionEventKind.RequestOpened, frame.Payload));

    private static byte[][] PayloadsOf(SessionEventBuffer buffer, StreamEventKind kind)
    {
        byte[][] payloads = new byte[6][];
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            payloads[seat] = PayloadOf(buffer.Streams.ForSeat(seat).Drain(0), kind);
        }

        payloads[4] = PayloadOf(buffer.Streams.ForSpectator().Drain(0), kind);
        payloads[5] = PayloadOf(buffer.Streams.ForPanorama().Drain(0), kind);
        return payloads;
    }

    private static byte[] PayloadOf(IReadOnlyList<StreamFrame> frames, StreamEventKind kind) =>
        Assert.Single(frames, frame => frame.Kind == kind).Payload.ToArray();

    private static Tile[] ThirteenTiles() =>
        Enumerable.Range(1, 13).Select(RulesTestData.FromId).ToArray();
}
