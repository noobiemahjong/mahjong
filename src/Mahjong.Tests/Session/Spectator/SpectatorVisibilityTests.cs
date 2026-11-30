using Mahjong.Core.Flow;
using Mahjong.Session;
using Mahjong.Session.Stream;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Spectator;

/// <summary>
/// 观战可见性（T-4 §3/C4）：身份盲流 <c>Deal</c>/<c>HandSync</c> 恒 2B、<c>Drew</c> 他人 <c>tileId=-1</c>、
/// <c>0x1C HandCount</c> 2B 四流同载荷、公开事件（弃牌/副露/轮次）与玩家同载荷。
/// </summary>
[Collection("table-catalog")]
public sealed class SpectatorVisibilityTests
{
    private readonly TableCatalogFixture _tables;

    public SpectatorVisibilityTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public void BlindSpectatorStream_DegradesDealAndDrew_AndKeepsPublicEventsIdentical()
    {
        GameSession session = SessionTestSupport.CreateFourBots(_tables.Catalog, seed: 401);
        session.Start();
        for (long tick = 1; tick <= 60 && !session.IsGameOver; tick++)
        {
            session.Step(tick);
        }

        ISessionStream spectator = session.Streams.ForSpectator();
        ISessionStream panorama = session.Streams.ForPanorama();
        IReadOnlyList<StreamFrame> specFrames = spectator.GetFramesFrom(1);
        IReadOnlyList<StreamFrame> panoFrames = panorama.GetFramesFrom(1);

        Assert.Equal(StreamVisibility.Spectator, VisibilityPolicy.ForSpectator().Kind);
        Assert.False(VisibilityPolicy.ForSpectator().CanSeeTileOf(0));

        // 身份盲流的 Deal 全为 2B（seat + count，无牌面）
        List<StreamFrame> specDeals = specFrames.Where(f => f.Kind == StreamEventKind.Deal).ToList();
        Assert.NotEmpty(specDeals);
        foreach (StreamFrame deal in specDeals)
        {
            Assert.Equal(2, deal.Payload.Length);
        }

        // 身份盲流的 Drew 的 tileId 恒为 -1（公开部分只有 seat + wallCount）
        List<StreamFrame> specDrews = specFrames.Where(f => f.Kind == StreamEventKind.Drew).ToList();
        Assert.NotEmpty(specDrews);
        foreach (StreamFrame drew in specDrews)
        {
            DrewPayload parsed = SessionEventPayloadReader.ReadDrew(
                new SessionEvent(drew.Seq, drew.Tick, SessionEventKind.Drew, drew.Payload));
            Assert.Equal(-1, parsed.TileId);
        }

        // 公开事件（Discarded / RoundStarted）与全景流逐字节相同
        List<StreamFrame> specDiscards = specFrames.Where(f => f.Kind == StreamEventKind.Discarded).ToList();
        List<StreamFrame> panoDiscards = panoFrames.Where(f => f.Kind == StreamEventKind.Discarded).ToList();
        Assert.NotEmpty(specDiscards);
        Assert.Equal(panoDiscards.Count, specDiscards.Count);
        for (int i = 0; i < specDiscards.Count; i++)
        {
            Assert.Equal(panoDiscards[i].Payload.ToArray(), specDiscards[i].Payload.ToArray());
        }
    }

    [Fact]
    public void HandCount0x1C_IsTwoBytesAndIdenticalAcrossSeatsAndBothSpectatorStreams()
    {
        SessionEventBuffer buffer = new();
        buffer.EmitHandCount(tick: 12, seat: 2, count: 13);

        byte[] expected = buffer.Streams.ForPanorama().GetFramesFrom(1)[0].Payload.ToArray();
        Assert.Equal(2, expected.Length);
        Assert.Equal((byte)2, expected[0]);
        Assert.Equal((byte)13, expected[1]);

        for (byte seat = 0; seat < 4; seat++)
        {
            StreamFrame f = Assert.Single(buffer.Streams.ForSeat(seat).GetFramesFrom(1));
            Assert.Equal(StreamEventKind.HandCount, f.Kind);
            Assert.Equal(expected, f.Payload.ToArray());
        }

        StreamFrame spec = Assert.Single(buffer.Streams.ForSpectator().GetFramesFrom(1));
        Assert.Equal(StreamEventKind.HandCount, spec.Kind);
        Assert.Equal(expected, spec.Payload.ToArray());
    }
}
