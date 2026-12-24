using System.Diagnostics;
using System.Net;
using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Protocol;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Session.Network.Discovery;
using Mahjong.Session.Sync;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Network;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Reconnect;

/// <summary>
/// 对局中重连（C3/C5）：Bot 托管推进若干步后重连，严格按
/// <c>SeatControl(UiDetached)</c> → 连续历史 <c>SyncBatch(1..snapshotLastSeq)</c> → <c>SeatControl(UiAttached)</c> → 实时帧定序；
/// 8 局全量重放组批耗时 &lt; 200ms。
/// </summary>
[Collection("network-loopback")]
public sealed class MidGameReconnectTests
{
    private readonly TableCatalogFixture _tables;

    public MidGameReconnectTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public async Task MidGameReconnectAfterBotTakeover_ReplaysContinuouslyAndRestoresOnline()
    {
        SessionConfig template = new(HumanSeat: null, BotCount: 4, TickRate: 20, GraceTicks: 5);
        List<string> logs = [];
        TcpSessionHostOptions options = new("", "", template, SessionTestSupport.Content, _tables.Catalog);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options, log: logs);

        byte[] token;
        await using (LoopbackClient first = new(host))
        {
            await first.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content));
            WelcomeMessage welcome = await first.ReadWelcomeAsync();
            token = welcome.PlayerToken;
            await first.SendAsync(ResumeReplayTests.BuildCommand(0, 1, LobbyVerbs.Start));
            await NetworkTestKit.WaitUntilAsync(() => host.ActiveSession is { IsStarted: true } s && s.Tick >= 2, "等待开局。");
        }

        // 宽限 5 tick 到期后进入 Bot 托管，继续推进若干 tick
        await NetworkTestKit.WaitUntilAsync(
            () => host.ActiveSession is { } s && s.GetSeatState(0) == SeatState.Bot && s.Tick >= 15,
            "应进入 Bot 托管并推进。");
        Assert.Contains(logs, line => line.Contains("LAN BOT TAKEOVER seat=0", StringComparison.Ordinal));

        // 托管期重连
        await using LoopbackClient reconnected = new(host);
        await reconnected.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, playerToken: token));
        WelcomeMessage welcome2 = await reconnected.ReadWelcomeAsync();
        Assert.Equal((byte)0, welcome2.SelfSeat);

        await reconnected.SendAsync(ResumeReplayTests.BuildResume(token, lastAckSeq: 2));

        long prevEnd = 0;
        bool sawDetached = false;
        bool sawAttached = false;
        bool sawOnlineAfterAttached = false;
        using CancellationTokenSource timeout = new(NetworkTestKit.FrameTimeout);
        while (!sawOnlineAfterAttached)
        {
            (byte Type, byte[] Payload)? frame = await reconnected.ReadFrameAsync(timeout.Token);
            Assert.NotNull(frame);
            if (frame.Value.Type != FrameTypes.SyncBatch)
            {
                continue;
            }

            Assert.True(SyncBatchCodec.TryReadPayload(frame.Value.Payload, out SyncBatchHeader header, out SyncBatchRecord[] records));
            if (header.SeqBase == 0)
            {
                SyncBatchRecord control = Assert.Single(records);
                Assert.Equal(SyncBatchRecordKind.SeatControl, control.Kind);
                Assert.Equal(SyncSeatControlKinds.UiAttachMode, control.ControlKind);
                if (control.ControlValue == (byte)UiAttachMode.Detached)
                {
                    Assert.False(sawDetached);
                    Assert.Equal(0, prevEnd);
                    sawDetached = true;
                }
                else
                {
                    Assert.True(sawDetached);
                    Assert.True(prevEnd >= 1);
                    sawAttached = true;
                }

                continue;
            }

            Assert.True(sawDetached);
            Assert.Equal(prevEnd + 1, header.SeqBase);
            prevEnd = header.SeqBase + header.Count - 1;

            if (sawAttached)
            {
                foreach (SyncBatchRecord record in records)
                {
                    if (record.Kind == SyncBatchRecordKind.SeatControl
                        && record.ControlKind == SyncSeatControlKinds.SeatState
                        && record.Seat == 0
                        && record.ControlValue == (byte)SeatState.Online)
                    {
                        sawOnlineAfterAttached = true;
                    }
                }
            }
        }

        Assert.True(sawDetached);
        Assert.True(sawAttached);
        Assert.True(sawOnlineAfterAttached);
        Assert.Equal(SeatState.Online, host.ActiveSession!.GetSeatState(0));
    }

    [Fact]
    public void EightRoundFullReplay_GetRecordsFrom1AndAssemble_CompletesUnder200Ms()
    {
        GameSession session = LocalSessionFactory.CreateFourBots(SessionTestSupport.Content, _tables.Catalog, seed: 909);
        session.Start();
        long tick = 0;
        while (!session.IsGameOver && tick < 20_000)
        {
            tick++;
            session.Step(tick);
        }

        Assert.True(session.IsGameOver);
        ISyncStream stream = session.StreamHub!.ForSeat(0);
        Stopwatch sw = Stopwatch.StartNew();
        IReadOnlyList<SyncRecord> all = stream.GetRecordsFrom(1);
        IReadOnlyList<SyncBatchPlan> batches = BatchAssembler.Assemble(session.Tick, all);
        sw.Stop();

        Assert.NotEmpty(all);
        Assert.Equal(1, all[0].Seq);
        Assert.NotEmpty(batches);
        Assert.True(sw.ElapsedMilliseconds < 200, $"8 局全量重放耗时 {sw.ElapsedMilliseconds}ms 超过 200ms。");
    }

    [Fact]
    public async Task RoomJoinClient_WithPlayerToken_ReconnectsToOriginalSeat()
    {
        SessionConfig template = new(HumanSeat: null, BotCount: 4, TickRate: 20, GraceTicks: 20);
        TcpSessionHostOptions options = new("", "", template, SessionTestSupport.Content, _tables.Catalog);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options);

        byte[] token;
        await using (LoopbackClient first = new(host))
        {
            await first.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content));
            WelcomeMessage welcome = await first.ReadWelcomeAsync();
            token = welcome.PlayerToken;
            await first.SendAsync(ResumeReplayTests.BuildCommand(0, 1, LobbyVerbs.Start));
            await NetworkTestKit.WaitUntilAsync(() => host.ActiveSession is { IsStarted: true }, "等待开局。");
        }

        await NetworkTestKit.WaitUntilAsync(() => host.ActiveSession!.GetSeatState(0) != SeatState.Online, "等待原连接断开。");

        RoomCandidate candidate = RoomCandidate.CreateLocal(
            new IPEndPoint(IPAddress.Loopback, host.Port),
            "",
            SessionTestSupport.Content.ContentHash,
            ProtocolVersion.Value,
            RulesVersion.Value,
            20);
        RoomJoinClient joiner = new(new TcpTransport(), TimeProvider.System, SessionTestSupport.Content.ContentHash);
        RoomJoinRequest request = new("重连玩家", "", 1, HandshakeRoles.Player, token);

        RoomJoinResult result = await joiner.JoinAsync(candidate, request, CancellationToken.None);
        Assert.Equal(RoomJoinStatus.Joined, result.Status);
        Assert.NotNull(result.Welcome);
        Assert.NotNull(result.Connection);
        try
        {
            Assert.Equal((byte)0, result.Welcome.Value.SelfSeat);
            Assert.Equal(token, result.Welcome.Value.PlayerToken);
        }
        finally
        {
            await result.Connection.DisposeAsync();
        }
    }

    [Fact]
    public async Task RoomJoinClient_WhenRoomClosedAfterGameEnded_ReturnsRoomClosedReason()
    {
        SessionConfig template = new(HumanSeat: null, BotCount: 4, TickRate: 255, GraceTicks: 1);
        TcpSessionHostOptions options = new("", "", template, SessionTestSupport.Content, _tables.Catalog);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options, factory: new FastGameSessionFactory());

        byte[] token;
        await using (LoopbackClient first = new(host))
        {
            await first.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content));
            WelcomeMessage welcome = await first.ReadWelcomeAsync();
            token = welcome.PlayerToken;
            await first.SendAsync(ResumeReplayTests.BuildCommand(0, 1, LobbyVerbs.Start));
            await NetworkTestKit.WaitUntilAsync(() => host.ActiveSession is { IsStarted: true }, "等待开局。");
        }

        await NetworkTestKit.WaitUntilAsync(() => host.Lobby.IsClosed && host.ActiveSession is { IsGameOver: true }, "等待终局关房。");

        RoomCandidate candidate = RoomCandidate.CreateLocal(
            new IPEndPoint(IPAddress.Loopback, host.Port),
            "",
            SessionTestSupport.Content.ContentHash,
            ProtocolVersion.Value,
            RulesVersion.Value,
            20);
        RoomJoinClient joiner = new(new TcpTransport(), TimeProvider.System, SessionTestSupport.Content.ContentHash);
        RoomJoinRequest request = new("重连玩家", "", 1, HandshakeRoles.Player, token);

        RoomJoinResult result = await joiner.JoinAsync(candidate, request, CancellationToken.None);
        Assert.Equal(RoomJoinStatus.Failed, result.Status);
        Assert.Equal(RoomJoinClient.RoomClosedReason, result.FailureReason);
        Assert.Null(result.Connection);
    }

    private sealed class FastGameSessionFactory : ISessionHostFactory
    {
        public GameSession Create(
            SessionConfig config,
            ContentCatalog content,
            TableCatalog tables,
            ulong seed,
            ISyncRecorder? recorder,
            string replayId) =>
            NetworkSessionFactory.Create(config with { TickRate = 1 }, content, tables, seed, recorder, replayId);
    }
}
