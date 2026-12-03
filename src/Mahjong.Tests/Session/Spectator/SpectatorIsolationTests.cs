using Mahjong.Core.Protocol;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Session.Sync;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Network;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Spectator;

/// <summary>
/// 观战隔离（T-4 §5/C8）：观战断开不改对局且不产 <c>SeatStateChanged</c>；
/// 观战在线不影响 tick、请求与座位重连。
/// </summary>
[Collection("network-loopback")]
public sealed class SpectatorIsolationTests
{
    private readonly TableCatalogFixture _tables;

    public SpectatorIsolationTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public async Task SpectatorDisconnect_DoesNotEmitSeatStateChanged_AndCoexistsWithSeatReconnect()
    {
        TcpSessionHostOptions options = NetworkTestKit.CreateOptions(SessionTestSupport.Content, _tables.Catalog);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options);

        byte[] playerToken;
        LoopbackClient player = new(host);
        try
        {
            await player.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content));
            WelcomeMessage pw = await player.ReadWelcomeAsync();
            Assert.Equal((byte)0, pw.SelfSeat);
            playerToken = pw.PlayerToken;

            byte[] start = new byte[FrameCodec.HeaderBytes + 21];
            int len = FrameCodec.WriteCommand(start, new CommandMessage(0, 1, LobbyVerbs.Start, 0, 0));
            await player.SendAsync(start[..len]);
            await NetworkTestKit.WaitUntilAsync(() => host.ActiveSession is { IsStarted: true } s && s.Tick >= 2, "等待开局。");

            // 观战接入再断开
            int seatChangedBefore = host.ActiveSession!.StreamHub!.ForPanorama().GetRecordsFrom(1)
                .Count(r => r.Kind == SyncKind.SeatControl && r.SeatControl.ControlKind == SeatControlKind.SeatState);

            await using (LoopbackClient spec = new(host))
            {
                await spec.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, role: HandshakeRoles.Spectator));
                _ = await spec.ReadWelcomeAsync();
                await NetworkTestKit.WaitUntilAsync(() => host.Spectators.Count == 1, "观战应已登记。");
            }

            await NetworkTestKit.WaitUntilAsync(() => host.Spectators.Count == 0, "观战断开后应释放槽位。");
            int seatChangedAfter = host.ActiveSession.StreamHub!.ForPanorama().GetRecordsFrom(1)
                .Count(r => r.Kind == SyncKind.SeatControl && r.SeatControl.ControlKind == SeatControlKind.SeatState);
            Assert.Equal(seatChangedBefore, seatChangedAfter);
            Assert.Equal(SeatState.Online, host.ActiveSession.GetSeatState(0));
        }
        finally
        {
            await player.DisposeAsync();
        }

        // 玩家断线期间新观战在线，不影响玩家 token 重连恢复
        await NetworkTestKit.WaitUntilAsync(() => host.ActiveSession!.GetSeatState(0) == SeatState.Grace, "等待玩家进 Grace。");
        await using LoopbackClient activeSpec = new(host);
        await activeSpec.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, role: HandshakeRoles.Spectator));
        _ = await activeSpec.ReadWelcomeAsync();

        await using LoopbackClient reconnected = new(host);
        await reconnected.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, playerToken: playerToken));
        Assert.Equal((byte)0, (await reconnected.ReadWelcomeAsync()).SelfSeat);

        byte[] resume = new byte[FrameCodec.HeaderBytes + HandshakeCodec.PlayerTokenBytes + sizeof(long)];
        int rLen = HandshakeCodec.WriteResume(resume, new ResumeMessage(playerToken, 0));
        await reconnected.SendAsync(resume[..rLen]);

        await NetworkTestKit.WaitUntilAsync(() => host.ActiveSession!.GetSeatState(0) == SeatState.Online, "玩家应正常重连恢复 Online。");
        Assert.Equal(1, host.Spectators.Count);
    }
}
