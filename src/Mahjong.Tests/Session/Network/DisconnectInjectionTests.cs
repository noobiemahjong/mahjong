using Mahjong.Core.Protocol;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Network;

/// <summary>
/// 断线注入集成测试（T-5 §4）：主动 <c>Close</c> 断线后置 <c>SeatState.Grace</c>、
/// 宽限到期后 <c>TakeoverByBot</c> 并输出 <c>LAN GRACE</c>/<c>LAN BOT TAKEOVER</c>；
/// 重连在 <c>Resume</c> 前中途再断沿用原剩余 deadline，不延长宽限。
/// </summary>
[Collection("network-loopback")]
public sealed class DisconnectInjectionTests
{
    private readonly TableCatalogFixture _tables;

    public DisconnectInjectionTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public async Task ActiveClose_TriggersGraceAndBotTakeover_WithExpectedLogMarkers()
    {
        SessionConfig template = new(HumanSeat: null, BotCount: 4, TickRate: 20, GraceTicks: 6);
        List<string> logs = [];
        TcpSessionHostOptions options = new("", "", template, SessionTestSupport.Content, _tables.Catalog);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options, log: logs);

        await using (LoopbackClient player = new(host))
        {
            await player.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content));
            Assert.Equal((byte)0, (await player.ReadWelcomeAsync()).SelfSeat);

            byte[] start = new byte[FrameCodec.HeaderBytes + 21];
            int len = FrameCodec.WriteCommand(start, new CommandMessage(0, 1, LobbyVerbs.Start, 0, 0));
            await player.SendAsync(start[..len]);
            await NetworkTestKit.WaitUntilAsync(() => host.ActiveSession is { IsStarted: true } s && s.Tick >= 2, "等待开局。");
        }

        // 主动 Close 后进入 Grace，再于 6 tick 后自动转 Bot 托管并打 LAN BOT TAKEOVER 标记
        await NetworkTestKit.WaitUntilAsync(
            () => host.ActiveSession is { } s
                && s.GetSeatState(0) == SeatState.Bot
                && logs.Any(line => line.Contains("LAN BOT TAKEOVER seat=0", StringComparison.Ordinal)),
            "宽限到期后应自动转 Bot 托管并输出日志标记。");

        Assert.Contains(logs, line => line.Contains("LAN GRACE seat=0", StringComparison.Ordinal));
        Assert.Contains(logs, line => line.Contains("LAN BOT TAKEOVER seat=0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MidReconnectDisconnect_PreservesRemainingGraceDeadline()
    {
        SessionConfig template = new(HumanSeat: null, BotCount: 4, TickRate: 10, GraceTicks: 300);
        TcpSessionHostOptions options = new("", "", template, SessionTestSupport.Content, _tables.Catalog);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options);

        byte[] token;
        await using (LoopbackClient player = new(host))
        {
            await player.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content));
            WelcomeMessage w = await player.ReadWelcomeAsync();
            token = w.PlayerToken;

            byte[] start = new byte[FrameCodec.HeaderBytes + 21];
            int len = FrameCodec.WriteCommand(start, new CommandMessage(0, 1, LobbyVerbs.Start, 0, 0));
            await player.SendAsync(start[..len]);
            await NetworkTestKit.WaitUntilAsync(() => host.ActiveSession is { IsStarted: true } s && s.Tick >= 2, "等待开局。");
        }

        await NetworkTestKit.WaitUntilAsync(
            () => host.ActiveSession is { } s && s.GetSeatState(0) == SeatState.Grace,
            "等待进 Grace。");
        long deadline = host.ActiveSession!.Seats[0].GraceDeadlineTick;

        // 重连发出 Hello 后立即再次断开（未发 Resume）：沿用原 deadline，不延长
        await using (LoopbackClient retry = new(host))
        {
            await retry.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, playerToken: token));
            _ = await retry.ReadWelcomeAsync();
            await NetworkTestKit.WaitUntilAsync(() => host.ActiveSession.IsReconnectPending(0), "等待挂起子态。");
        }

        await NetworkTestKit.WaitUntilAsync(() => !host.ActiveSession.IsReconnectPending(0), "等待挂起子态清除。");
        Assert.Equal(SeatState.Grace, host.ActiveSession.GetSeatState(0));
        Assert.Equal(deadline, host.ActiveSession.Seats[0].GraceDeadlineTick);
    }
}
