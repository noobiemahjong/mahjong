using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Stream;
using Mahjong.Tests.Rules;
using Xunit;

namespace Mahjong.Tests.Session.Events;

/// <summary>
/// 手牌可见性只在 Deal/HandSync/Drew 编码时降级：viewer 为该事件座位或 255 才给牌 id；
/// 其他座位只得到真实 count / tileId=-1。请求打开是帧级可见性：只有目标座与全景收到该帧，
/// 观战与其他座位整帧缺失（不产空帧）；其余事件对任何 viewer 都全量编码。
/// 同一事件在座位流、观战流与全景流上取同一 seq，载荷按各自策略不同。
/// </summary>
public sealed class EventVisibilityTests
{
    [Fact]
    public void Deal_OwnerAndFullViewSeeTileIds_OthersSeeCountOnly()
    {
        DealPayload owner = ReadDeal(seat: 1, viewer: 1);
        Assert.Equal((byte)1, owner.Seat);
        Assert.Equal((byte)3, owner.Count);
        Assert.Equal(new ushort[] { 1, 2, 3 }, owner.TileIds);

        DealPayload full = ReadDeal(seat: 1, viewer: 255);
        Assert.Equal(new ushort[] { 1, 2, 3 }, full.TileIds);

        DealPayload other = ReadDeal(seat: 1, viewer: 0);
        Assert.Equal((byte)1, other.Seat);
        Assert.Equal((byte)3, other.Count);
        Assert.Empty(other.TileIds);
    }

    [Fact]
    public void Deal_HiddenEncoding_IsTwoBytes_AndKeepsRealCount()
    {
        var buffer = new SessionEventBuffer();
        buffer.EmitDeal(tick: 0, seat: 2, tiles: ThirteenTiles());

        SessionEvent sessionEvent = Assert.Single(buffer.Drain(0));

        Assert.Equal(2, sessionEvent.Payload.Length);
        Assert.Equal(new byte[] { 0x02, 0x0D }, sessionEvent.Payload.ToArray());
        DealPayload decoded = SessionEventPayloadReader.ReadDeal(sessionEvent);
        Assert.Equal((byte)13, decoded.Count);
        Assert.Empty(decoded.TileIds);
    }

    [Fact]
    public void HandSync_OwnerAndFullViewSeeTileIds_OthersSeeCountOnly()
    {
        HandSyncPayload owner = ReadHandSync(seat: 3, viewer: 3);
        Assert.Equal((byte)3, owner.Seat);
        Assert.Equal((byte)3, owner.Count);
        Assert.Equal(new ushort[] { 1, 2, 3 }, owner.TileIds);

        HandSyncPayload full = ReadHandSync(seat: 3, viewer: 255);
        Assert.Equal(new ushort[] { 1, 2, 3 }, full.TileIds);

        HandSyncPayload other = ReadHandSync(seat: 3, viewer: 2);
        Assert.Equal((byte)3, other.Seat);
        Assert.Equal((byte)3, other.Count);
        Assert.Empty(other.TileIds);
    }

    [Fact]
    public void Drew_OwnerAndFullViewGetRealId_OthersGetMinusOne()
    {
        Assert.Equal(21, ReadDrew(seat: 2, viewer: 2).TileId);
        Assert.Equal(21, ReadDrew(seat: 2, viewer: 255).TileId);

        DrewPayload hidden = ReadDrew(seat: 2, viewer: 0);
        Assert.Equal((byte)2, hidden.Seat);
        Assert.Equal(-1, hidden.TileId);
        Assert.Equal((ushort)83, hidden.WallCount);
    }

    [Fact]
    public void Drew_PayloadLengthIsSevenBytesForEveryViewer()
    {
        var buffer = new SessionEventBuffer();
        buffer.EmitDrew(tick: 0, seat: 2, tileId: 21, wallCount: 83);

        SessionEvent sessionEvent = Assert.Single(buffer.Drain(0));

        Assert.Equal(7, sessionEvent.Payload.Length);
    }

    [Fact]
    public void OtherEventKinds_AreNotDegraded_AndRequestOpenedOnlyReachesItsTargetSeat()
    {
        byte[] asTargetSeat = DrainOtherEvents(1);
        byte[] asFullView = DrainOtherEvents(255);

        // C11：非手牌类不因 viewer 降级；1 号座位是请求目标座，载荷与全景逐字节相同。
        Assert.Equal(asFullView, asTargetSeat);

        // C11：0 号座位看不到 1 号座位的请求帧（整帧缺失），其余三类事件仍在且载荷不变。
        IReadOnlyList<SessionEvent> otherSeat = DrainOtherEventList(0);
        Assert.DoesNotContain(otherSeat, sessionEvent => sessionEvent.Kind == SessionEventKind.RequestOpened);
        Assert.Equal(
            DrainOtherEventList(1)
                .Where(sessionEvent => sessionEvent.Kind != SessionEventKind.RequestOpened)
                .SelectMany(sessionEvent => sessionEvent.Payload.ToArray())
                .ToArray(),
            otherSeat.SelectMany(sessionEvent => sessionEvent.Payload.ToArray()).ToArray());
    }

    [Fact]
    public void SeatSpectatorAndPanoramaStreams_ShareSeqButDifferOnHandPayloads()
    {
        var buffer = new SessionEventBuffer();
        buffer.EmitDeal(tick: 0, seat: 2, tiles: Tiles(1, 2, 3));
        buffer.EmitDrew(tick: 1, seat: 2, tileId: 21, wallCount: 83);
        buffer.EmitDiscarded(tick: 2, seat: 2, slot: 4, tileId: 21);

        IReadOnlyList<StreamFrame> owner = buffer.Streams.ForSeat(2).GetFramesFrom(1);
        IReadOnlyList<StreamFrame> other = buffer.Streams.ForSeat(0).GetFramesFrom(1);
        IReadOnlyList<StreamFrame> spectator = buffer.Streams.ForSpectator().GetFramesFrom(1);
        IReadOnlyList<StreamFrame> panorama = buffer.Streams.ForPanorama().GetFramesFrom(1);

        // 三流并行同序同 seq：同一事件 Seq 相同而 Payload 可不同。
        Assert.Equal(3, owner.Count);
        Assert.Equal(3, other.Count);
        Assert.Equal(3, spectator.Count);
        Assert.Equal(3, panorama.Count);
        Assert.Equal(new long[] { 1, 2, 3 }, owner.Select(frame => frame.Seq));
        Assert.Equal(owner.Select(frame => frame.Seq), other.Select(frame => frame.Seq));
        Assert.Equal(owner.Select(frame => frame.Seq), spectator.Select(frame => frame.Seq));
        Assert.Equal(owner.Select(frame => frame.Seq), panorama.Select(frame => frame.Seq));

        // Deal：本座与全景 8B 真值；他座与观战 2B 计数。
        Assert.Equal(
            new byte[] { 0x02, 0x03, 0x01, 0x00, 0x02, 0x00, 0x03, 0x00 },
            owner[0].Payload.ToArray());
        Assert.Equal(owner[0].Payload.ToArray(), panorama[0].Payload.ToArray());
        Assert.Equal(new byte[] { 0x02, 0x03 }, other[0].Payload.ToArray());
        Assert.Equal(new byte[] { 0x02, 0x03 }, spectator[0].Payload.ToArray());

        // Drew：本座与全景 21；他座与观战 -1，长度不变。
        Assert.Equal(
            new byte[] { 0x02, 0x15, 0x00, 0x00, 0x00, 0x53, 0x00 },
            owner[1].Payload.ToArray());
        Assert.Equal(owner[1].Payload.ToArray(), panorama[1].Payload.ToArray());
        Assert.Equal(new byte[] { 0x02, 0xFF, 0xFF, 0xFF, 0xFF, 0x53, 0x00 }, other[1].Payload.ToArray());
        Assert.Equal(other[1].Payload.ToArray(), spectator[1].Payload.ToArray());

        // 非手牌类事件四流逐字节相同。
        Assert.Equal(owner[2].Payload.ToArray(), panorama[2].Payload.ToArray());
        Assert.Equal(owner[2].Payload.ToArray(), other[2].Payload.ToArray());
        Assert.Equal(owner[2].Payload.ToArray(), spectator[2].Payload.ToArray());
    }

    private static byte[] DrainOtherEvents(byte viewer) =>
        DrainOtherEventList(viewer).SelectMany(sessionEvent => sessionEvent.Payload.ToArray()).ToArray();

    private static IReadOnlyList<SessionEvent> DrainOtherEventList(byte viewer)
    {
        var buffer = new SessionEventBuffer();
        buffer.EmitDiscarded(tick: 1, seat: 1, slot: 0, tileId: 21);
        buffer.EmitMeld(tick: 2, seat: 1, kind: MeldKind.Pong, tiles: Tiles(1, 2, 3), targetSeat: 2);
        buffer.EmitRequestOpened(tick: 3, new PendingRequest(1, 1, RequestKind.Pong, AllowedVerbs.Pong | AllowedVerbs.Pass, 10));
        buffer.EmitSeatStateChanged(tick: 4, seat: 1, state: 2);

        return buffer.Drain(viewer);
    }

    private static DealPayload ReadDeal(byte seat, byte viewer)
    {
        var buffer = new SessionEventBuffer();
        buffer.EmitDeal(tick: 0, seat: seat, tiles: Tiles(1, 2, 3));
        SessionEvent sessionEvent = Assert.Single(buffer.Drain(viewer));
        return SessionEventPayloadReader.ReadDeal(sessionEvent);
    }

    private static HandSyncPayload ReadHandSync(byte seat, byte viewer)
    {
        var buffer = new SessionEventBuffer();
        buffer.EmitHandSync(tick: 0, seat: seat, tiles: Tiles(1, 2, 3));
        SessionEvent sessionEvent = Assert.Single(buffer.Drain(viewer));
        return SessionEventPayloadReader.ReadHandSync(sessionEvent);
    }

    private static DrewPayload ReadDrew(byte seat, byte viewer)
    {
        var buffer = new SessionEventBuffer();
        buffer.EmitDrew(tick: 0, seat: seat, tileId: 21, wallCount: 83);
        SessionEvent sessionEvent = Assert.Single(buffer.Drain(viewer));
        return SessionEventPayloadReader.ReadDrew(sessionEvent);
    }

    private static Tile[] Tiles(params int[] physicalIds) =>
        physicalIds.Select(RulesTestData.FromId).ToArray();

    private static Tile[] ThirteenTiles() =>
        Enumerable.Range(1, 13).Select(RulesTestData.FromId).ToArray();
}
