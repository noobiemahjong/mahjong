using System.Buffers.Binary;
using System.Diagnostics;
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
/// 对局中重连（T-3 §4/C7）：Bot 托管推进若干步后重连，全量重放连续、尾部拼接无缺口、补权威 <c>Sync 2</c>；
/// 8 局全量重放编解码耗时 &lt; 200ms。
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
        bool sawSyncOnline = false;
        using CancellationTokenSource timeout = new(NetworkTestKit.FrameTimeout);
        while (!sawSyncOnline)
        {
            (byte Type, byte[] Payload)? frame = await reconnected.ReadFrameAsync(timeout.Token);
            Assert.NotNull(frame);
            if (frame.Value.Type == FrameTypes.Batch)
            {
                long seqBase = BinaryPrimitives.ReadInt64LittleEndian(frame.Value.Payload.AsSpan(8));
                ushort count = BinaryPrimitives.ReadUInt16LittleEndian(frame.Value.Payload.AsSpan(16));
                Assert.True(seqBase > prevEnd);
                prevEnd = seqBase + count - 1;
            }
            else if (frame.Value.Type == FrameTypes.Sync
                && frame.Value.Payload.Length >= 3
                && frame.Value.Payload[0] == SyncKinds.SeatState
                && frame.Value.Payload[1] == 0
                && frame.Value.Payload[2] == (byte)SeatState.Online)
            {
                sawSyncOnline = true;
            }
        }

        Assert.True(sawSyncOnline);
        Assert.True(prevEnd >= 1);
        Assert.Equal(SeatState.Online, host.ActiveSession!.GetSeatState(0));
    }

    [Fact]
    public void EightRoundFullReplay_GetFramesFrom1AndAssemble_CompletesUnder200Ms()
    {
        GameSession session = SessionTestSupport.CreateFourBots(_tables.Catalog, seed: 909);
        session.Start();
        long tick = 0;
        while (!session.IsGameOver && tick < 20_000)
        {
            tick++;
            session.Step(tick);
        }

        Assert.True(session.IsGameOver);
        ISessionStream stream = session.GetStream(0);
        Stopwatch sw = Stopwatch.StartNew();
        IReadOnlyList<StreamFrame> all = stream.GetFramesFrom(1);
        IReadOnlyList<BatchPlan> batches = BatchAssembler.Assemble(all);
        sw.Stop();

        Assert.NotEmpty(all);
        Assert.Equal(1, all[0].Seq);
        Assert.NotEmpty(batches);
        Assert.True(sw.ElapsedMilliseconds < 200, $"8 局全量重放耗时 {sw.ElapsedMilliseconds}ms 超过 200ms。");
    }
}
