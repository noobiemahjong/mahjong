using Mahjong.Core.Protocol;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Network;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Reconnect;

/// <summary>
/// 宽限期内重连（T-3 §1/§4/C2/C3）：
/// <c>ReconnectPending</c> 期间即使 tick 超过 <c>graceDeadlineTick</c> 也不落 Bot；
/// 若重连在 <c>ResumeSeat</c> 前中断则清除挂起并还原原 <c>Grace</c> 剩余 deadline；
/// <c>BeginReconnect</c> 幂等 no-op。
/// </summary>
[Collection("network-loopback")]
public sealed class ReconnectWithinGraceTests
{
    private readonly TableCatalogFixture _tables;

    public ReconnectWithinGraceTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public void ReconnectPending_SuspendsGraceExpiry_AndAbortRestoresOriginalDeadline()
    {
        SessionConfig config = new(HumanSeat: 0, BotCount: 3, TickRate: 10, GraceTicks: 10);
        GameSession session = SessionTestSupport.Create(config, _tables.Catalog, seed: 808);
        session.Start();
        session.Step(1);

        session.SetSeatOffline(0, config.GraceTicks);
        long originalDeadline = session.Seats[0].GraceDeadlineTick;
        Assert.Equal(11, originalDeadline);

        // Hello(token) 到达：BeginReconnect 挂起宽限扫描（重复调用幂等）
        session.BeginReconnect(0);
        session.BeginReconnect(0);
        Assert.True(session.IsReconnectPending(0));

        // 推进超过 originalDeadline（tick=15）：因 ReconnectPending 不落 Bot
        for (long tick = 2; tick <= 15; tick++)
        {
            session.Step(tick);
        }

        Assert.Equal(SeatState.Grace, session.GetSeatState(0));
        Assert.Equal(originalDeadline, session.Seats[0].GraceDeadlineTick);

        // 若此时重连在 ResumeSeat 前中断：清 ReconnectPending，还原原 deadline，下一 tick 立即落 Bot
        session.CancelReconnect(0);
        Assert.False(session.IsReconnectPending(0));
        Assert.Equal(SeatState.Grace, session.GetSeatState(0));
        Assert.Equal(originalDeadline, session.Seats[0].GraceDeadlineTick);

        session.Step(16);
        Assert.Equal(SeatState.Bot, session.GetSeatState(0));
    }

    [Fact]
    public async Task ReconnectAbortedBeforeResume_CancelsReconnectPendingOnHost()
    {
        SessionConfig template = new(HumanSeat: null, BotCount: 4, TickRate: 10, GraceTicks: 200);
        TcpSessionHostOptions options = new("", "", template, SessionTestSupport.Content, _tables.Catalog);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options);

        byte[] token;
        await using (LoopbackClient first = new(host))
        {
            await first.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content));
            WelcomeMessage welcome = await first.ReadWelcomeAsync();
            token = welcome.PlayerToken;
            await first.SendAsync(ResumeReplayTests.BuildCommand(0, 1, LobbyVerbs.Start));
            await NetworkTestKit.WaitUntilAsync(() => host.ActiveSession is { IsStarted: true } s && s.Tick >= 2, "等待开局。");
        }

        await NetworkTestKit.WaitUntilAsync(
            () => host.ActiveSession is { } s && s.GetSeatState(0) == SeatState.Grace,
            "断开后应进 Grace。");
        long originalDeadline = host.ActiveSession!.Seats[0].GraceDeadlineTick;

        // 重连只发 Hello 不发 Resume 就断开：应清除 ReconnectPending 并保留原 Grace deadline
        await using (LoopbackClient aborted = new(host))
        {
            await aborted.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, playerToken: token));
            WelcomeMessage welcome = await aborted.ReadWelcomeAsync();
            Assert.Equal((byte)0, welcome.SelfSeat);
            await NetworkTestKit.WaitUntilAsync(() => host.ActiveSession.IsReconnectPending(0), "Hello 后应置 ReconnectPending。");
        }

        await NetworkTestKit.WaitUntilAsync(() => !host.ActiveSession.IsReconnectPending(0), "重连中断应清除 ReconnectPending。");
        Assert.Equal(SeatState.Grace, host.ActiveSession.GetSeatState(0));
        Assert.Equal(originalDeadline, host.ActiveSession.Seats[0].GraceDeadlineTick);
    }
}
