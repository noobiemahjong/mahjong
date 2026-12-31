using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Protocol;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Session.Sync;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Network;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session;

[Collection("network-loopback")]
public sealed class PacingPresentationSinkTests
{
    private readonly TableCatalogFixture _tables;

    public PacingPresentationSinkTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public void Constructor_ThrowsForInvalidTickRate()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PacingPresentationSink(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PacingPresentationSink(-5));
    }

    [Theory]
    [InlineData(10, 26, 24, 12, 18, 20)]
    [InlineData(20, 52, 48, 24, 36, 40)]
    public void Callbacks_ComputeExpectedPauseTicks(
        int tickRate,
        int expectedRound1,
        int expectedRound2,
        int expectedSkill,
        int expectedFollow,
        int expectedTwelve)
    {
        var sink = new PacingPresentationSink(tickRate);

        sink.OnRoundStarted(roundNo: 1, bankerSeat: 0, wallCount: 83, dealerStreak: 1);
        Assert.Equal(expectedRound1, sink.PauseTicksRemaining);

        sink.Reset();
        Assert.Equal(0, sink.PauseTicksRemaining);

        sink.OnRoundStarted(roundNo: 2, bankerSeat: 1, wallCount: 83, dealerStreak: 1);
        Assert.Equal(expectedRound2, sink.PauseTicksRemaining);

        sink.Reset();
        sink.OnMeld(seat: 0, MeldKind.Pong, Array.Empty<Tile>(), targetSeat: 1);
        Assert.Equal(expectedSkill, sink.PauseTicksRemaining);

        sink.Reset();
        sink.OnMeld(seat: 0, MeldKind.KongExposed, Array.Empty<Tile>(), targetSeat: 1);
        Assert.Equal(expectedSkill, sink.PauseTicksRemaining);

        sink.Reset();
        sink.OnMeld(seat: 0, MeldKind.KongConcealed, Array.Empty<Tile>(), targetSeat: Meld.NoTargetSeat);
        Assert.Equal(expectedSkill, sink.PauseTicksRemaining);

        sink.Reset();
        sink.OnSupplementKongDeclared(seat: 0, new Tile(1, new TileType(0, SuitType.Character, 1)));
        Assert.Equal(expectedSkill, sink.PauseTicksRemaining);

        // 补杠落地不再重复加停顿（已在声明时停顿过）。
        sink.Reset();
        sink.OnMeld(seat: 0, MeldKind.KongSupplement, Array.Empty<Tile>(), targetSeat: Meld.NoTargetSeat);
        Assert.Equal(0, sink.PauseTicksRemaining);

        sink.OnFirstRoundFollowDiscard(bankerSeat: 0);
        Assert.Equal(expectedFollow, sink.PauseTicksRemaining);

        sink.Reset();
        sink.OnTwelveCardsContractArmed(winnerSeat: 0, payerSeat: 1);
        Assert.Equal(expectedTwelve, sink.PauseTicksRemaining);
    }

    [Fact]
    public void NonPacingCallbacks_AndMaxSemantics_WorkCorrectly()
    {
        var sink = new PacingPresentationSink(tickRate: 10);
        var tile = new Tile(1, new TileType(0, SuitType.Character, 1));

        sink.OnDealt(0, Array.Empty<Tile>());
        sink.OnTurnStarted(0, 600);
        sink.OnDrew(0, tile, 82);
        sink.OnDiscarded(0, 0, tile);
        sink.OnHorseRevealed(0, tile);
        sink.OnTilesRevealed(0, Array.Empty<Tile>());
        sink.OnRoundEnded(new RoundResult(
            roundNo: 1,
            bankerSeat: 0,
            winnerSeat: RoundResult.NoWinnerSeat,
            actionType: ScoreActionType.None,
            scoreDelta: [0, 0, 0, 0],
            totalScores: [0, 0, 0, 0]));
        sink.OnGameEnded([0, 0, 0, 0], [0, 1, 2, 3], "replay");
        sink.OnSeatStateChanged(0, SeatState.Bot);
        Assert.Equal(0, sink.PauseTicksRemaining);
        Assert.False(sink.TryConsumePauseTick());

        sink.OnRoundStarted(roundNo: 1, bankerSeat: 0, wallCount: 83, dealerStreak: 1);
        Assert.Equal(26, sink.PauseTicksRemaining);
        // 较短的停顿不覆盖较长的剩余停顿。
        sink.OnMeld(0, MeldKind.Pong, Array.Empty<Tile>(), 1);
        Assert.Equal(26, sink.PauseTicksRemaining);

        for (int i = 0; i < 26; i++)
        {
            Assert.True(sink.TryConsumePauseTick());
        }

        Assert.Equal(0, sink.PauseTicksRemaining);
        Assert.False(sink.TryConsumePauseTick());
    }

    [Fact]
    public async Task TcpSessionHost_WithPacingEnabled_FlushesDealBatchThenFreezesSessionTick()
    {
        var template = new SessionConfig(HumanSeat: null, BotCount: 4, TickRate: 10);
        TcpSessionHostOptions options = new(
            RoomCode: "PACE01",
            Password: string.Empty,
            Template: template,
            Content: SessionTestSupport.Content,
            Tables: _tables.Catalog,
            EnablePresentationPacing: true);

        await using TcpSessionHost host = new(options, new PacingTestSessionFactory(), TimeProvider.System, _ => { });
        host.Bind(0);
        host.Start();

        await using LoopbackClient client = new(host);
        await client.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content));
        WelcomeMessage welcome = await client.ReadWelcomeAsync();
        Assert.Equal((byte)0, welcome.SelfSeat);

        // 单人开局（其余 3 座 Bot）立即触发第 1 局发牌并下发首个 SyncBatch。
        await client.SendAsync(BuildStartCommand(clientSeq: 1));
        (byte type, byte[] payload) = await ReadUntilAsync(client, FrameTypes.SyncBatch);
        Assert.Equal(FrameTypes.SyncBatch, type);
        Assert.True(SyncBatchCodec.TryReadPayload(payload, out SyncBatchHeader header, out SyncBatchRecord[] records));
        Assert.True(header.Count >= 1);
        Assert.Equal(header.Count, records.Length);

        GameSession session = host.ActiveSession!;
        long tickRightAfterDeal = session.Tick;

        // 刚发牌后处于 2.6s 暂停窗口内：200ms 后逻辑 tick 应仍冻结在发牌拍。
        await Task.Delay(200);
        Assert.Equal(tickRightAfterDeal, session.Tick);
    }

    [Fact]
    public async Task TcpSessionHost_WithPacingDisabled_AdvancesSessionTickImmediately()
    {
        var template = new SessionConfig(HumanSeat: null, BotCount: 4, TickRate: 10);
        TcpSessionHostOptions options = new(
            RoomCode: "PACE02",
            Password: string.Empty,
            Template: template,
            Content: SessionTestSupport.Content,
            Tables: _tables.Catalog,
            EnablePresentationPacing: false);

        await using TcpSessionHost host = new(options, new PacingTestSessionFactory(), TimeProvider.System, _ => { });
        host.Bind(0);
        host.Start();

        await using LoopbackClient client = new(host);
        await client.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content));
        _ = await client.ReadWelcomeAsync();

        await client.SendAsync(BuildStartCommand(clientSeq: 1));
        _ = await ReadUntilAsync(client, FrameTypes.SyncBatch);

        GameSession session = host.ActiveSession!;
        long tickRightAfterDeal = session.Tick;
        await Task.Delay(350);
        Assert.True(session.Tick > tickRightAfterDeal, $"expected tick to advance beyond {tickRightAfterDeal}, got {session.Tick}");
    }

    private static byte[] BuildStartCommand(long clientSeq)
    {
        byte[] frame = new byte[FrameCodec.HeaderBytes + 21];
        int length = FrameCodec.WriteCommand(frame, new CommandMessage(0, clientSeq, LobbyVerbs.Start, 0, 0));
        return frame[..length];
    }

    private static async Task<(byte Type, byte[] Payload)> ReadUntilAsync(LoopbackClient client, byte expectedType)
    {
        using CancellationTokenSource timeout = new(NetworkTestKit.FrameTimeout);
        while (true)
        {
            (byte Type, byte[] Payload)? frame = await client.ReadFrameAsync(timeout.Token);
            if (frame is null)
            {
                throw new InvalidOperationException("连接在目标帧之前被关闭。");
            }

            if (frame.Value.Type == expectedType)
            {
                return frame.Value;
            }
        }
    }

    private sealed class PacingTestSessionFactory : ISessionHostFactory
    {
        public GameSession Create(
            SessionConfig config,
            ContentCatalog content,
            TableCatalog tables,
            ulong seed,
            ISyncRecorder? recorder,
            string replayId) =>
            NetworkSessionFactory.Create(config, content, tables, seed, recorder, replayId);

        public GameSession Create(
            SessionConfig config,
            ContentCatalog content,
            TableCatalog tables,
            ulong seed,
            ISyncRecorder? recorder,
            string replayId,
            IPresentationSink? presentation) =>
            NetworkSessionFactory.Create(config, content, tables, seed, recorder, replayId, presentation: presentation);
    }
}
