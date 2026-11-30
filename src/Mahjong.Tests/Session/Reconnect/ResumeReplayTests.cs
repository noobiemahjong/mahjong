using System.Buffers.Binary;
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
/// Resume 全量重放与尾部拼接（T-3 §4/C6/C7）：
/// 不二次 Welcome；<c>GetFramesFrom(1)</c> 覆盖整场、seq 单调连续；
/// 顺序为 历史 → <c>RequestOpened</c>（重置 deadline）→ <c>ResumeSeat</c>(Online) → 权威 <c>Sync 2</c> → 实时帧。
/// </summary>
[Collection("network-loopback")]
public sealed class ResumeReplayTests
{
    private readonly TableCatalogFixture _tables;

    public ResumeReplayTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public async Task Resume_ReplaysFromSeq1_SplicesWithoutOverlap_AndEmitsAuthoritativeSync2()
    {
        List<string> logs = [];
        TcpSessionHostOptions options = NetworkTestKit.CreateOptions(SessionTestSupport.Content, _tables.Catalog);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options, log: logs);

        LoopbackClient first = new(host);
        byte[] token;
        try
        {
            await first.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content));
            WelcomeMessage welcome = await first.ReadWelcomeAsync();
            Assert.Equal((byte)0, welcome.SelfSeat);
            token = welcome.PlayerToken;

            await first.SendAsync(BuildCommand(0, 1, LobbyVerbs.Start));
            await NetworkTestKit.WaitUntilAsync(() => host.ActiveSession is { IsStarted: true } s && s.Tick >= 3, "等待开局推进。");
        }
        finally
        {
            await first.DisposeAsync();
        }

        // 断开后进入 Grace 并记录 LAN GRACE 日志
        await NetworkTestKit.WaitUntilAsync(
            () => host.ActiveSession is { } s && s.GetSeatState(0) == SeatState.Grace,
            "断开后座位 0 应进入 Grace。");
        Assert.Contains(logs, line => line.Contains("LAN GRACE seat=0", StringComparison.Ordinal));

        // 重连：Hello(token) → Welcome → Resume(token, lastAckSeq)
        await using LoopbackClient reconnected = new(host);
        await reconnected.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, playerToken: token));
        WelcomeMessage secondWelcome = await reconnected.ReadWelcomeAsync();
        Assert.Equal((byte)0, secondWelcome.SelfSeat);
        Assert.Equal(token, secondWelcome.PlayerToken);

        await reconnected.SendAsync(BuildResume(token, lastAckSeq: 0));

        // 读取直到权威 Sync kind 2 (seat=0, state=Online)；期间不应出现第二次 Welcome
        List<(long SeqBase, ushort Count, long Tick)> batches = [];
        bool sawOnlineSync2 = false;
        using CancellationTokenSource timeout = new(NetworkTestKit.FrameTimeout);
        while (!sawOnlineSync2)
        {
            (byte Type, byte[] Payload)? frame = await reconnected.ReadFrameAsync(timeout.Token);
            Assert.NotNull(frame);
            Assert.NotEqual(FrameTypes.Welcome, frame.Value.Type);

            if (frame.Value.Type == FrameTypes.Batch)
            {
                long tick = BinaryPrimitives.ReadInt64LittleEndian(frame.Value.Payload);
                long seqBase = BinaryPrimitives.ReadInt64LittleEndian(frame.Value.Payload.AsSpan(8));
                ushort count = BinaryPrimitives.ReadUInt16LittleEndian(frame.Value.Payload.AsSpan(16));
                batches.Add((seqBase, count, tick));
            }
            else if (frame.Value.Type == FrameTypes.Sync
                && frame.Value.Payload.Length >= 3
                && frame.Value.Payload[0] == SyncKinds.SeatState
                && frame.Value.Payload[1] == 0
                && frame.Value.Payload[2] == (byte)SeatState.Online)
            {
                sawOnlineSync2 = true;
            }
        }

        Assert.True(sawOnlineSync2);
        Assert.NotEmpty(batches);
        Assert.Equal(1, batches[0].SeqBase);

        // 所有重放批的 seq 严格递增、无重叠无回退
        long prevEnd = 0;
        foreach ((long seqBase, ushort count, _) in batches)
        {
            Assert.True(count >= 1);
            Assert.True(seqBase > prevEnd, $"seq 不应重叠或回退：prevEnd={prevEnd}, seqBase={seqBase}");
            prevEnd = seqBase + count - 1;
        }

        await NetworkTestKit.WaitUntilAsync(
            () => host.ActiveSession is { } s && s.GetSeatState(0) == SeatState.Online,
            "重放完成后座位 0 应恢复 Online。");
    }

    internal static byte[] BuildCommand(long requestId, long clientSeq, byte verb)
    {
        byte[] frame = new byte[FrameCodec.HeaderBytes + 21];
        int length = FrameCodec.WriteCommand(frame, new CommandMessage(requestId, clientSeq, verb, 0, 0));
        return frame[..length];
    }

    internal static byte[] BuildResume(byte[] token, long lastAckSeq)
    {
        byte[] frame = new byte[FrameCodec.HeaderBytes + HandshakeCodec.PlayerTokenBytes + sizeof(long)];
        int length = HandshakeCodec.WriteResume(frame, new ResumeMessage(token, lastAckSeq));
        return frame[..length];
    }
}
