using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Sync;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Isomorphic;

/// <summary>
/// 桌面提示态（<see cref="GameSession.LastDiscard"/> / <see cref="GameSession.GetDrawnTile"/> /
/// <see cref="GameSession.PendingSupplementKong"/> / <see cref="GameSession.RoundHorses"/>）对拍：
/// 权威与各视角镜像在每个决策点一致，且静默追帧重建的镜像与持续在线镜像一致（追帧期零表现回调）。
/// </summary>
[Collection("table-catalog")]
public sealed class MirrorTableCuesTests
{
    /// <summary>身份盲观战视角：不对应任何座位，他家摸牌只比是否存在。</summary>
    private const byte SpectatorView = byte.MaxValue - 1;

    private readonly TableCatalogFixture _fixture;

    public MirrorTableCuesTests(TableCatalogFixture fixture) => _fixture = fixture;

    [Fact]
    public void TableCues_MatchAuthorityOnAllViewsAtEveryDecisionPoint()
    {
        var harness = new SevenWayParityHarness(SessionTestSupport.Content, _fixture.Catalog, seed: 404);
        harness.StartAll();

        int lastDiscardObserved = 0;
        int steps = 0;
        while (!harness.Authority.IsGameOver)
        {
            Assert.True(++steps <= 200_000);
            int traceBefore = harness.AuthorityTrace.Entries.Count;
            harness.StepAndVerify();
            if (harness.AuthorityTrace.Entries.Count == traceBefore)
            {
                continue;
            }

            if (harness.Authority.LastDiscard is not null)
            {
                lastDiscardObserved++;
            }

            AssertCuesEqual(harness.Authority, harness.PanoramaMirror, viewerSeat: null);
            AssertCuesEqual(harness.Authority, harness.SpectatorMirror, viewerSeat: SpectatorView);
            for (byte seat = 0; seat < GameState.PlayerCount; seat++)
            {
                AssertCuesEqual(harness.Authority, harness.SeatMirrors[seat], viewerSeat: seat);
            }
        }

        Assert.True(lastDiscardObserved > 0, "整场对局必须出现过仍留在弃牌区的最近弃牌。");
    }

    [Fact]
    public void TableCues_RebuiltBySilentCatchup_MatchOnlineMirror()
    {
        var harness = new SevenWayParityHarness(SessionTestSupport.Content, _fixture.Catalog, seed: 505);
        harness.StartAll();

        int decisionCounter = 0;
        int verified = 0;
        int verifiedWithLastDiscard = 0;
        int steps = 0;
        while (!harness.Authority.IsGameOver)
        {
            Assert.True(++steps <= 200_000);
            int traceBefore = harness.AuthorityTrace.Entries.Count;
            harness.StepAndVerify();
            if (harness.AuthorityTrace.Entries.Count == traceBefore || harness.Authority.ActiveDecision is null)
            {
                continue;
            }

            if (++decisionCounter % 37 != 0)
            {
                continue;
            }

            byte seat = (byte)(decisionCounter % GameState.PlayerCount);
            var reconnected = harness.CreateAndCatchUpMirror(SyncStreamViewer.ForSeat(seat), useSeatControlUiAttach: true);
            Assert.Equal(0, reconnected.InnerSink.TotalCallbacks);
            AssertCuesEqual(harness.SeatMirrors[seat], reconnected.Mirror, viewerSeat: seat, sameViewer: true);
            Assert.Equal(harness.SeatMirrors[seat].ActiveDecision?.DecisionId, reconnected.Mirror.ActiveDecision?.DecisionId);
            Assert.Equal(harness.SeatMirrors[seat].State.CurrentSeat, reconnected.Mirror.State.CurrentSeat);

            var spectator = harness.CreateAndCatchUpMirror(SyncStreamViewer.Spectator, useSeatControlUiAttach: true);
            Assert.Equal(0, spectator.InnerSink.TotalCallbacks);
            AssertCuesEqual(harness.SpectatorMirror, spectator.Mirror, viewerSeat: SpectatorView, sameViewer: true);

            verified++;
            if (reconnected.Mirror.LastDiscard is not null)
            {
                verifiedWithLastDiscard++;
            }
        }

        Assert.True(verified >= 3, "整场至少需完成 3 次追帧重建校验。");
        Assert.True(verifiedWithLastDiscard > 0, "至少一次追帧重建须落在仍有最近弃牌的局面上。");
    }

    /// <summary>
    /// 对拍两端桌面提示态。<paramref name="viewerSeat"/> 为 null 表示全景逐牌一致；
    /// 否则他家摸牌只比是否存在，本座摸牌与公开牌按物理 id 比对。<paramref name="sameViewer"/> 为 true 时两端同视角，逐值一致。
    /// </summary>
    private static void AssertCuesEqual(GameSession expected, GameSession actual, byte? viewerSeat, bool sameViewer = false)
    {
        Assert.Equal(expected.LastDiscard?.Seat, actual.LastDiscard?.Seat);
        Assert.Equal(expected.LastDiscard?.Tile.Id, actual.LastDiscard?.Tile.Id);
        Assert.Equal(expected.PendingSupplementKong?.Seat, actual.PendingSupplementKong?.Seat);
        Assert.Equal(expected.PendingSupplementKong?.Tile.Id, actual.PendingSupplementKong?.Tile.Id);

        Assert.Equal(expected.RoundHorses.Count, actual.RoundHorses.Count);
        for (int index = 0; index < expected.RoundHorses.Count; index++)
        {
            Assert.Equal(expected.RoundHorses[index].HorseSeat, actual.RoundHorses[index].HorseSeat);
            Assert.Equal(expected.RoundHorses[index].Tile.Id, actual.RoundHorses[index].Tile.Id);
        }

        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            Tile? expectedDrawn = expected.GetDrawnTile(seat);
            Tile? actualDrawn = actual.GetDrawnTile(seat);
            Assert.Equal(expectedDrawn is not null, actualDrawn is not null);
            if (expectedDrawn is Tile e && actualDrawn is Tile a && (sameViewer || viewerSeat is null || viewerSeat == seat))
            {
                Assert.Equal(e.Id, a.Id);
            }
        }
    }
}
