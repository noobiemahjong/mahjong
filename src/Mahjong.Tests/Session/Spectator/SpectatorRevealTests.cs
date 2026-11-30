using Mahjong.Session;
using Mahjong.Session.Stream;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Spectator;

/// <summary>
/// 规则性摊牌（T-4 §3/C9）：<c>0x1B Reveal</c> 在四座与两档观战流中逐字节相同。
/// </summary>
[Collection("table-catalog")]
public sealed class SpectatorRevealTests
{
    private readonly TableCatalogFixture _tables;

    public SpectatorRevealTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public void Reveal0x1B_HasIdenticalPayloadAcrossAllFourSeatsAndBothSpectatorStreams()
    {
        GameSession session = SessionTestSupport.CreateFourBots(_tables.Catalog, seed: 402);
        session.Start();

        long tick = 0;
        while (!session.IsGameOver && tick < 20_000)
        {
            tick++;
            session.Step(tick);
            if (session.Streams.ForPanorama().GetFramesFrom(1).Any(f => f.Kind == StreamEventKind.Reveal))
            {
                break;
            }
        }

        List<StreamFrame> panoReveals = session.Streams.ForPanorama().GetFramesFrom(1)
            .Where(f => f.Kind == StreamEventKind.Reveal)
            .ToList();
        Assert.NotEmpty(panoReveals);

        List<StreamFrame> blindReveals = session.Streams.ForSpectator().GetFramesFrom(1)
            .Where(f => f.Kind == StreamEventKind.Reveal)
            .ToList();
        Assert.Equal(panoReveals.Count, blindReveals.Count);
        for (int i = 0; i < panoReveals.Count; i++)
        {
            Assert.Equal(panoReveals[i].Payload.ToArray(), blindReveals[i].Payload.ToArray());
        }

        for (byte seat = 0; seat < 4; seat++)
        {
            List<StreamFrame> seatReveals = session.Streams.ForSeat(seat).GetFramesFrom(1)
                .Where(f => f.Kind == StreamEventKind.Reveal)
                .ToList();
            Assert.Equal(panoReveals.Count, seatReveals.Count);
            for (int i = 0; i < panoReveals.Count; i++)
            {
                Assert.Equal(panoReveals[i].Payload.ToArray(), seatReveals[i].Payload.ToArray());
            }
        }
    }
}
