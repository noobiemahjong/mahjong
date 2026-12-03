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
/// 观战大厅与终局（T-4 §2/§4/C8）：
/// Waiting 期观战只收 <c>Sync kind 4</c> 大厅态；房主 <c>Start</c> 后从 seq 1 接流；
/// <c>GameEnded</c> → <c>Closed</c> 释放观战槽位并断开全部连接（含观战）。
/// </summary>
[Collection("network-loopback")]
public sealed class SpectatorLobbyTests
{
    private readonly TableCatalogFixture _tables;

    public SpectatorLobbyTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public async Task WaitingSpectator_ReceivesLobbySync_StartsFromSeq1_AndClosesOnGameEnded()
    {
        SessionConfig template = new(HumanSeat: null, BotCount: 4, TickRate: 255, GraceTicks: 1);
        TcpSessionHostOptions options = new("", "", template, SessionTestSupport.Content, _tables.Catalog);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options, factory: new FastGameFactory());

        await using LoopbackClient spectator = new(host);
        await spectator.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, role: HandshakeRoles.Spectator));
        Assert.Equal(byte.MaxValue, (await spectator.ReadWelcomeAsync()).SelfSeat);

        // Waiting 期收到 Sync kind 4 (state=Waiting)
        using CancellationTokenSource timeout = new(NetworkTestKit.FrameTimeout);
        (byte Type, byte[] Payload)? lobbyFrame = await spectator.ReadFrameAsync(timeout.Token);
        Assert.NotNull(lobbyFrame);
        Assert.Equal(FrameTypes.Sync, lobbyFrame.Value.Type);
        Assert.Equal(SyncKinds.Lobby, lobbyFrame.Value.Payload[0]);
        Assert.Equal(LobbyStates.Waiting, lobbyFrame.Value.Payload[1]);

        // 房主加入并开局后断线（由 Bot 迅速打完 8 局）
        await using (LoopbackClient player = new(host))
        {
            await player.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content));
            Assert.Equal((byte)0, (await player.ReadWelcomeAsync()).SelfSeat);

            byte[] start = new byte[FrameCodec.HeaderBytes + 21];
            int len = FrameCodec.WriteCommand(start, new CommandMessage(0, 1, LobbyVerbs.Start, 0, 0));
            await player.SendAsync(start[..len]);

            // 观战首条 SyncBatch 必从 seqBase == 1 开始
            long firstSeqBase = -1;
            while (firstSeqBase < 0)
            {
                (byte Type, byte[] Payload)? f = await spectator.ReadFrameAsync(timeout.Token);
                Assert.NotNull(f);
                if (f.Value.Type == FrameTypes.SyncBatch)
                {
                    Assert.True(SyncBatchCodec.TryReadPayload(f.Value.Payload, out SyncBatchHeader header, out _));
                    firstSeqBase = header.SeqBase;
                }
            }

            Assert.Equal(1, firstSeqBase);
        }

        // 等 8 局完局：房间转 Closed、观战槽释放、观战连接被关闭
        await NetworkTestKit.WaitUntilAsync(() => host.Lobby.IsClosed, "等待终局关房。");
        Assert.Equal(0, host.Spectators.Count);
        await spectator.AssertClosedAsync();
    }

    private sealed class FastGameFactory : ISessionHostFactory
    {
        public IsomorphicGameSession Create(
            SessionConfig config,
            Mahjong.Core.Content.ContentCatalog content,
            Mahjong.Core.Content.Tables.TableCatalog tables,
            ulong seed,
            Mahjong.Session.Sync.ISyncRecorder? recorder,
            string replayId) =>
            NetworkSessionFactory.Create(config with { TickRate = 1, GraceTicks = 1 }, content, tables, seed, recorder, replayId);
    }
}
