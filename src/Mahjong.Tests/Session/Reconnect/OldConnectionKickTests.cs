using Mahjong.Core.Protocol;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Network;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Reconnect;

/// <summary>
/// 同 token 重复连接踢旧（T-3 §6/C9）：
/// <c>SeatDirectory.TryBind</c> 命中换绑返回旧 <c>ConnectionId</c> 并关闭旧连接（末次生效）；
/// 旧连接断开按 <c>ConnectionId</c> 忽略，不触发 <c>SetSeatOffline</c>/Grace。
/// </summary>
[Collection("network-loopback")]
public sealed class OldConnectionKickTests
{
    private readonly TableCatalogFixture _tables;

    public OldConnectionKickTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public async Task SameTokenReconnect_KicksOldConnection_AndOldDisconnectDoesNotTriggerGrace()
    {
        List<string> logs = [];
        TcpSessionHostOptions options = NetworkTestKit.CreateOptions(SessionTestSupport.Content, _tables.Catalog);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options, log: logs);

        await using LoopbackClient oldClient = new(host);
        await oldClient.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content));
        WelcomeMessage welcome1 = await oldClient.ReadWelcomeAsync();
        Assert.Equal((byte)0, welcome1.SelfSeat);
        byte[] token = welcome1.PlayerToken;

        await oldClient.SendAsync(ResumeReplayTests.BuildCommand(0, 1, LobbyVerbs.Start));
        await NetworkTestKit.WaitUntilAsync(() => host.ActiveSession is { IsStarted: true } s && s.Tick >= 2, "等待开局。");
        Assert.Equal(SeatState.Online, host.ActiveSession!.GetSeatState(0));

        // 旧连接未主动断开，新连接直接用同 token 顶号
        await using LoopbackClient newClient = new(host);
        await newClient.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, playerToken: token));
        WelcomeMessage welcome2 = await newClient.ReadWelcomeAsync();
        Assert.Equal((byte)0, welcome2.SelfSeat);

        // 旧连接应被宿主关闭
        await oldClient.AssertClosedAsync();

        // 新连接发 Resume 完成接管，座位始终不进 Grace
        await newClient.SendAsync(ResumeReplayTests.BuildResume(token, lastAckSeq: 0));
        await NetworkTestKit.WaitUntilAsync(
            () => host.ActiveSession.GetSeatState(0) == SeatState.Online && !host.ActiveSession.IsReconnectPending(0),
            "新连接应保持 Online。");
        Assert.DoesNotContain(logs, line => line.Contains("LAN GRACE seat=0", StringComparison.Ordinal));
    }
}
