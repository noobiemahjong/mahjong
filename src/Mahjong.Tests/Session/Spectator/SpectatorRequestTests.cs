using Mahjong.Session;
using Mahjong.Session.Stream;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Spectator;

/// <summary>
/// 观战请求过滤（T-4 §3/C6/C9）：身份盲流零 <c>RequestOpened</c>；全知档（全景流）收到同一 <c>RequestOpened</c>；
/// <c>RequestClosed</c> 公开载荷两档都收且逐字节一致。
/// </summary>
[Collection("table-catalog")]
public sealed class SpectatorRequestTests
{
    private readonly TableCatalogFixture _tables;

    public SpectatorRequestTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public void BlindStreamHasZeroRequestOpened_OmniscientReceivesAll_BothReceiveIdenticalRequestClosed()
    {
        GameSession session = SessionTestSupport.CreateFourBots(_tables.Catalog, seed: 403);
        session.Start();
        for (long tick = 1; tick <= 80 && !session.IsGameOver; tick++)
        {
            session.Step(tick);
        }

        IReadOnlyList<StreamFrame> blind = session.Streams.ForSpectator().GetFramesFrom(1);
        IReadOnlyList<StreamFrame> omniscient = session.GetStream(255).GetFramesFrom(1);

        Assert.DoesNotContain(blind, f => f.Kind == StreamEventKind.RequestOpened);
        Assert.Contains(omniscient, f => f.Kind == StreamEventKind.RequestOpened);

        List<StreamFrame> blindClosed = blind.Where(f => f.Kind == StreamEventKind.RequestClosed).ToList();
        List<StreamFrame> omniClosed = omniscient.Where(f => f.Kind == StreamEventKind.RequestClosed).ToList();
        Assert.NotEmpty(blindClosed);
        Assert.Equal(omniClosed.Count, blindClosed.Count);
        for (int i = 0; i < blindClosed.Count; i++)
        {
            Assert.Equal(omniClosed[i].Payload.ToArray(), blindClosed[i].Payload.ToArray());
        }
    }
}
