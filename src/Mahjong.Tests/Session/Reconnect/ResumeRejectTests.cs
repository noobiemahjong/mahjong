using Mahjong.Core.Protocol;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Session.Stream;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Network;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Reconnect;

/// <summary>
/// 重连拒绝与边界（T-3 §6/C9）：
/// token 错误返回 <c>Reject(reason=5)</c>；未开局重连回大厅态且不建会话；
/// 终局后重连只回 <c>GameEnded</c> 帧、不置 <c>Online</c>。
/// </summary>
[Collection("network-loopback")]
public sealed class ResumeRejectTests
{
    private readonly TableCatalogFixture _tables;

    public ResumeRejectTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public async Task WrongToken_ReturnsRejectReason5_WithoutModifyingSeatState()
    {
        TcpSessionHostOptions options = NetworkTestKit.CreateOptions(SessionTestSupport.Content, _tables.Catalog);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options);

        await using LoopbackClient player = new(host);
        await player.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content));
        WelcomeMessage welcome = await player.ReadWelcomeAsync();
        Assert.Equal((byte)0, welcome.SelfSeat);

        byte[] wrongToken = new byte[32];
        wrongToken[0] = 0x5A;
        await using LoopbackClient intruder = new(host);
        await intruder.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, playerToken: wrongToken));

        (byte type, byte[] payload) = await intruder.ExpectFrameAsync();
        Assert.Equal(FrameTypes.Reject, type);
        Assert.Single(payload);
        Assert.Equal(RejectReasons.TokenInvalid, payload[0]);
        await intruder.AssertClosedAsync();
        Assert.Equal(1, host.Lobby.PlayerCount);
    }

    [Fact]
    public async Task ReconnectBeforeGameStart_ReturnsLobbyStateWithoutCreatingSession()
    {
        TcpSessionHostOptions options = NetworkTestKit.CreateOptions(SessionTestSupport.Content, _tables.Catalog);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options);

        await using LoopbackClient first = new(host);
        await first.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content));
        WelcomeMessage welcome1 = await first.ReadWelcomeAsync();
        byte[] token = welcome1.PlayerToken;

        // 未开局时同 token 重连：换绑、发 Welcome + Sync kind 4（Waiting），不建 GameSession
        await using LoopbackClient second = new(host);
        await second.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, playerToken: token));
        WelcomeMessage welcome2 = await second.ReadWelcomeAsync();
        Assert.Equal((byte)0, welcome2.SelfSeat);

        using CancellationTokenSource timeout = new(NetworkTestKit.FrameTimeout);
        (byte Type, byte[] Payload)? sync = await second.ReadFrameAsync(timeout.Token);
        Assert.NotNull(sync);
        Assert.Equal(FrameTypes.Sync, sync.Value.Type);
        Assert.Equal(SyncKinds.Lobby, sync.Value.Payload[0]);
        Assert.Equal(LobbyStates.Waiting, sync.Value.Payload[1]);
        Assert.Null(host.ActiveSession);
        Assert.True(host.Lobby.IsWaiting);
    }

    [Fact]
    public async Task ReconnectAfterGameEnded_ReceivesOnlyGameEndedAndRemainsOffline()
    {
        // 宿主按高 TickRate 快速 Pump，测试工厂把会话 TickRate 设为 1（BotDelayTicks=1）使 8 局在数秒内完局。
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

        // 等待 Bot 打完 8 局、房间转 Closed
        await NetworkTestKit.WaitUntilAsync(() => host.Lobby.IsClosed && host.ActiveSession is { IsGameOver: true }, "等待终局关房。");
        Assert.Equal(SeatState.Offline, host.ActiveSession!.GetSeatState(0));

        // 终局后用原 token 重连：只回 GameEnded 帧并断开，不置 Online
        await using LoopbackClient late = new(host);
        await late.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, playerToken: token));

        using CancellationTokenSource timeout = new(NetworkTestKit.FrameTimeout);
        (byte Type, byte[] Payload)? frame = await late.ReadFrameAsync(timeout.Token);
        Assert.NotNull(frame);
        Assert.Equal(FrameTypes.Batch, frame.Value.Type);
        Assert.True(BatchFrameReader.TryDecode(
            frame.Value.Payload,
            SubFrameProfile.Live,
            VisibilityPolicy.ForPanorama(),
            out BatchFrame decoded));
        (byte EventType, ReadOnlyMemory<byte> Payload) single = Assert.Single(decoded.Frames);
        Assert.Equal((byte)StreamEventKind.GameEnded, single.EventType);

        await late.AssertClosedAsync();
        Assert.Equal(SeatState.Offline, host.ActiveSession.GetSeatState(0));
    }

    private sealed class FastGameSessionFactory : ISessionHostFactory
    {
        public GameSession Create(
            SessionConfig config,
            Mahjong.Core.Content.ContentCatalog content,
            Mahjong.Core.Content.Tables.TableCatalog tables,
            ulong seed,
            Mahjong.Session.Replay.ReplayRecorder? recorder,
            string replayId)
        {
            SessionConfig fast = config with { TickRate = 1, GraceTicks = 1 };
            return SessionTestSupport.Create(fast, tables, seed);
        }
    }
}
