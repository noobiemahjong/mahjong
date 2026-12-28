using Mahjong.Core.Protocol;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Session.Sync;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Network;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Reconnect;

/// <summary>
/// Resume 全量重放与尾部拼接（C3/C5）：
/// 不二次 Welcome；严格按 <c>SeatControl(UiDetached)</c> → 从 <c>seq = 1</c> 全量历史 <c>SyncBatch</c>
/// → <c>ResumeSeat</c> → <c>SeatControl(UiAttached)</c> → 实时帧（含 <c>SeatControl(SeatState=Online)</c>）定序，
/// 无重叠、无跳号、纯 SyncBatch 追赶。
/// </summary>
[Collection("network-loopback")]
public sealed class ResumeReplayTests
{
    private readonly TableCatalogFixture _tables;

    public ResumeReplayTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public async Task Resume_ReplaysFromSeq1_SplicesWithoutOverlap_AndEmitsUiDetachAttachSequence()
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

        // 严格校验：UiDetached(seqBase=0) → seq=1..snapshotLastSeq 连续 SyncBatch → UiAttached(seqBase=0) → 实时帧含 SeatState=Online
        List<(long SeqBase, ushort Count, long Tick)> inStreamBatches = [];
        bool sawDetached = false;
        bool sawAttached = false;
        bool sawOnlineAfterAttached = false;
        using CancellationTokenSource timeout = new(NetworkTestKit.FrameTimeout);
        while (!sawOnlineAfterAttached)
        {
            (byte Type, byte[] Payload)? frame = await reconnected.ReadFrameAsync(timeout.Token);
            Assert.NotNull(frame);
            Assert.NotEqual(FrameTypes.Welcome, frame.Value.Type);
            Assert.NotEqual(FrameTypes.Batch, frame.Value.Type);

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
                Assert.Equal((byte)0, control.Seat);
                if (control.ControlValue == (byte)UiAttachMode.Detached)
                {
                    Assert.False(sawDetached);
                    Assert.Empty(inStreamBatches);
                    sawDetached = true;
                }
                else
                {
                    Assert.Equal((byte)UiAttachMode.Attached, control.ControlValue);
                    Assert.True(sawDetached);
                    Assert.NotEmpty(inStreamBatches);
                    sawAttached = true;
                }

                continue;
            }

            Assert.True(sawDetached, "历史 SyncBatch 必须位于 UiDetached 之后。");
            inStreamBatches.Add((header.SeqBase, header.Count, header.Tick));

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
        Assert.NotEmpty(inStreamBatches);
        Assert.Equal(1, inStreamBatches[0].SeqBase);

        // 所有流内 SyncBatch 的 seq 严格连续 1..N（无重叠、无跳号、无回退）
        long prevEnd = 0;
        foreach ((long seqBase, ushort count, _) in inStreamBatches)
        {
            Assert.True(count >= 1);
            Assert.Equal(prevEnd + 1, seqBase);
            prevEnd = seqBase + count - 1;
        }

        await NetworkTestKit.WaitUntilAsync(
            () => host.ActiveSession is { } s && s.GetSeatState(0) == SeatState.Online,
            "重放完成后座位 0 应恢复 Online。");
    }

    internal static byte[] BuildCommand(long decisionId, long clientSeq, byte verb, ushort slot = 0)
    {
        byte[] frame = new byte[FrameCodec.HeaderBytes + 21];
        int length = FrameCodec.WriteCommand(frame, new CommandMessage(decisionId, clientSeq, verb, slot, 0));
        return frame[..length];
    }

    internal static byte[] BuildResume(byte[] token, long lastAckSeq)
    {
        byte[] frame = new byte[FrameCodec.HeaderBytes + HandshakeCodec.PlayerTokenBytes + sizeof(long)];
        int length = HandshakeCodec.WriteResume(frame, new ResumeMessage(token, lastAckSeq));
        return frame[..length];
    }
}
