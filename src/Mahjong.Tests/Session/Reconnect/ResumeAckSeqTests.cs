using System.Buffers.Binary;
using Mahjong.Core.Protocol;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Network;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Reconnect;

/// <summary>
/// Resume 的 <c>lastAckSeq</c> 语义（T-3 §4/C6）：
/// <c>Resume</c> 帧为 <c>playerToken 32B + lastAckSeq i64</c>；
/// 无论 <c>lastAckSeq</c> 为何值（含大于 <c>stream.LastSeq</c>），重放起点恒为 1，超界只记日志不断开。
/// </summary>
[Collection("network-loopback")]
public sealed class ResumeAckSeqTests
{
    private readonly TableCatalogFixture _tables;

    public ResumeAckSeqTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public async Task ResumeWithOversizedLastAckSeq_LogsDiagnosticAndStillReplaysFromSeq1()
    {
        List<string> logs = [];
        TcpSessionHostOptions options = NetworkTestKit.CreateOptions(SessionTestSupport.Content, _tables.Catalog);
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

        await NetworkTestKit.WaitUntilAsync(
            () => host.ActiveSession is { } s && s.GetSeatState(0) == SeatState.Grace,
            "等待进 Grace。");

        // 传入远超 stream.LastSeq 的 lastAckSeq = 999999
        await using LoopbackClient reconnected = new(host);
        await reconnected.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, playerToken: token));
        _ = await reconnected.ReadWelcomeAsync();
        await reconnected.SendAsync(ResumeReplayTests.BuildResume(token, lastAckSeq: 999_999));

        long firstSeqBase = -1;
        using CancellationTokenSource timeout = new(NetworkTestKit.FrameTimeout);
        while (firstSeqBase < 0)
        {
            (byte Type, byte[] Payload)? frame = await reconnected.ReadFrameAsync(timeout.Token);
            Assert.NotNull(frame);
            if (frame.Value.Type == FrameTypes.SyncBatch)
            {
                Assert.True(SyncBatchCodec.TryReadPayload(frame.Value.Payload, out SyncBatchHeader header, out _));
                if (header.SeqBase > 0)
                {
                    firstSeqBase = header.SeqBase;
                }
            }
        }

        Assert.Equal(1, firstSeqBase);
        Assert.Contains(logs, line => line.Contains("999999", StringComparison.Ordinal) && line.Contains("replaying from 1", StringComparison.Ordinal));
    }

    [Fact]
    public void ResumeFrameLayout_Is32ByteTokenPlus8ByteLastAckSeq()
    {
        byte[] token = new byte[32];
        token[0] = 0xAB;
        token[31] = 0xCD;
        byte[] frame = ResumeReplayTests.BuildResume(token, lastAckSeq: 12345);

        Assert.True(FrameCodec.TryReadFrame(frame, out byte type, out ReadOnlySpan<byte> payload));
        Assert.Equal(FrameTypes.Resume, type);
        Assert.Equal(40, payload.Length);
        Assert.True(HandshakeCodec.TryReadResume(payload, out ResumeMessage parsed));
        Assert.Equal(token, parsed.PlayerToken);
        Assert.Equal(12345, parsed.LastAckSeq);
    }
}
