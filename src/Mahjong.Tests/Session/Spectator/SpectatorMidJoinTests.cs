using Mahjong.Core.Protocol;
using Mahjong.Core.Rules;
using Mahjong.Session.Network;
using Mahjong.Session.Sync;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Network;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Spectator;

/// <summary>
/// 观战中途加入重放（C3/C5）：局中接入后无需 Resume，严格按
/// <c>SeatControl(UiDetached)</c> → <c>seq = 1..snapshotLastSeq</c> 连续 <c>SyncBatch</c>
/// → <c>SeatControl(UiAttached)</c> → <c>Sync kind 4</c> 定序，无跳号、无 <c>Sync kind 2</c>。
/// </summary>
[Collection("network-loopback")]
public sealed class SpectatorMidJoinTests
{
    private readonly TableCatalogFixture _tables;

    public SpectatorMidJoinTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public async Task MidGameSpectator_ReplaysFromSeq1WithUiDetachAttach_AndNeverReceivesSyncKind2()
    {
        TcpSessionHostOptions options = NetworkTestKit.CreateOptions(SessionTestSupport.Content, _tables.Catalog);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options);

        await using LoopbackClient player = new(host);
        await player.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content));
        WelcomeMessage playerWelcome = await player.ReadWelcomeAsync();
        Assert.Equal((byte)0, playerWelcome.SelfSeat);
        await player.SendAsync(BuildCommand(0, 1, LobbyVerbs.Start));
        await NetworkTestKit.WaitUntilAsync(() => host.ActiveSession is { IsStarted: true } s && s.Tick >= 5, "等待对局推进。");

        // 局中观战接入
        await using LoopbackClient spectator = new(host);
        await spectator.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, role: HandshakeRoles.Spectator));
        WelcomeMessage specWelcome = await spectator.ReadWelcomeAsync();
        Assert.Equal(byte.MaxValue, specWelcome.SelfSeat);

        // 读到权威 Sync kind 4（重放结束标记）为止
        List<(long SeqBase, ushort Count)> inStreamBatches = [];
        bool sawDetached = false;
        bool sawAttached = false;
        bool sawLobbySync = false;
        using CancellationTokenSource timeout = new(NetworkTestKit.FrameTimeout);
        while (!sawLobbySync)
        {
            (byte Type, byte[] Payload)? frame = await spectator.ReadFrameAsync(timeout.Token);
            Assert.NotNull(frame);
            Assert.NotEqual(FrameTypes.Batch, frame.Value.Type);

            if (frame.Value.Type == FrameTypes.SyncBatch)
            {
                Assert.True(SyncBatchCodec.TryReadPayload(frame.Value.Payload, out SyncBatchHeader header, out SyncBatchRecord[] records));
                if (header.SeqBase == 0)
                {
                    SyncBatchRecord control = Assert.Single(records);
                    Assert.Equal(SyncBatchRecordKind.SeatControl, control.Kind);
                    Assert.Equal(SyncSeatControlKinds.UiAttachMode, control.ControlKind);
                    Assert.Equal(ZoneId.PublicSeat, control.Seat);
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
                }
                else
                {
                    Assert.True(sawDetached);
                    inStreamBatches.Add((header.SeqBase, header.Count));
                }
            }
            else if (frame.Value.Type == FrameTypes.Sync)
            {
                Assert.NotEqual(SyncKinds.SeatState, frame.Value.Payload[0]);
                if (frame.Value.Payload[0] == SyncKinds.Lobby)
                {
                    Assert.True(sawAttached);
                    sawLobbySync = true;
                }
            }
        }

        Assert.True(sawDetached);
        Assert.True(sawAttached);
        Assert.NotEmpty(inStreamBatches);
        Assert.Equal(1, inStreamBatches[0].SeqBase);

        long prevEnd = 0;
        foreach ((long seqBase, ushort count) in inStreamBatches)
        {
            Assert.True(count >= 1);
            Assert.Equal(prevEnd + 1, seqBase);
            prevEnd = seqBase + count - 1;
        }
    }

    private static byte[] BuildCommand(long decisionId, long clientSeq, byte verb)
    {
        byte[] frame = new byte[FrameCodec.HeaderBytes + 21];
        int length = FrameCodec.WriteCommand(frame, new CommandMessage(decisionId, clientSeq, verb, 0, 0));
        return frame[..length];
    }
}
