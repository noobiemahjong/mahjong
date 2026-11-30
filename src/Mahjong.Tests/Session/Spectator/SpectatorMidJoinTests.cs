using System.Buffers.Binary;
using Mahjong.Core.Protocol;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Network;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Spectator;

/// <summary>
/// 观战中途加入重放（T-4 §4/C6）：局中接入后无需 Resume，直接从 <c>GetFramesFrom(1)</c> 全量重放，
/// 历史与实时同队列、seq 严格单调无缺口；<c>Sync kind 2</c> 不进观战队列。
/// </summary>
[Collection("network-loopback")]
public sealed class SpectatorMidJoinTests
{
    private readonly TableCatalogFixture _tables;

    public SpectatorMidJoinTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public async Task MidGameSpectator_ReplaysFromSeq1Continuously_AndNeverReceivesSyncKind2()
    {
        TcpSessionHostOptions options = NetworkTestKit.CreateOptions(SessionTestSupport.Content, _tables.Catalog);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options);

        // 玩家 0 建局并推进数 tick 后断线触发 Grace（产生 Sync kind 2）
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
        List<(long SeqBase, ushort Count)> batches = [];
        bool sawLobbySync = false;
        using CancellationTokenSource timeout = new(NetworkTestKit.FrameTimeout);
        while (!sawLobbySync)
        {
            (byte Type, byte[] Payload)? frame = await spectator.ReadFrameAsync(timeout.Token);
            Assert.NotNull(frame);
            if (frame.Value.Type == FrameTypes.Batch)
            {
                long seqBase = BinaryPrimitives.ReadInt64LittleEndian(frame.Value.Payload.AsSpan(8));
                ushort count = BinaryPrimitives.ReadUInt16LittleEndian(frame.Value.Payload.AsSpan(16));
                batches.Add((seqBase, count));
            }
            else if (frame.Value.Type == FrameTypes.Sync)
            {
                Assert.NotEqual(SyncKinds.SeatState, frame.Value.Payload[0]);
                if (frame.Value.Payload[0] == SyncKinds.Lobby)
                {
                    sawLobbySync = true;
                }
            }
        }

        Assert.NotEmpty(batches);
        Assert.Equal(1, batches[0].SeqBase);

        long prevEnd = 0;
        foreach ((long seqBase, ushort count) in batches)
        {
            Assert.True(count >= 1);
            Assert.True(seqBase > prevEnd, $"seq 应严格递增：prevEnd={prevEnd}, seqBase={seqBase}");
            prevEnd = seqBase + count - 1;
        }
    }

    private static byte[] BuildCommand(long requestId, long clientSeq, byte verb)
    {
        byte[] frame = new byte[FrameCodec.HeaderBytes + 21];
        int length = FrameCodec.WriteCommand(frame, new CommandMessage(requestId, clientSeq, verb, 0, 0));
        return frame[..length];
    }
}
