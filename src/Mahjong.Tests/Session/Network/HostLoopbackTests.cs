using System.Buffers.Binary;
using Mahjong.Core.Protocol;
using Mahjong.Session.Network;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Network;

/// <summary>
/// 宿主回环（A7/C7/C12、T-2 §8）：4 客户端经真实 socket 走大厅开局并收到 Batch、系统分配端口、
/// 两宿主互不共享座位与生命周期，以及 <c>Stop</c> 逐槽释放观战并关闭连接（O1）。
/// 大厅 verb 6/7 由大厅消费、不进 <c>GameSession.Submit</c>：若它们进了提交路径，命令入站会因拒绝关闭连接，
/// 四个客户端都不可能继续收到 Batch（O3）。
/// </summary>
[Collection("network-loopback")]
public sealed class HostLoopbackTests
{
    private readonly TableCatalogFixture _tables;

    public HostLoopbackTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public async Task FourClients_ReadyAndStartAreConsumedByLobbyAndBatchesArrive()
    {
        TcpSessionHostOptions options = NetworkTestKit.CreateOptions(SessionTestSupport.Content, _tables.Catalog);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options);

        LoopbackClient[] clients = new LoopbackClient[LobbyStatePayload.SeatCount];
        try
        {
            for (byte seat = 0; seat < LobbyStatePayload.SeatCount; seat++)
            {
                clients[seat] = new LoopbackClient(host);
                await clients[seat].SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content));
                WelcomeMessage welcome = await clients[seat].ReadWelcomeAsync();
                Assert.Equal(seat, welcome.SelfSeat);
            }

            // verb 7 三座 Ready，verb 6 房主 Start：两条路径都由大厅消费（O3/C6）。
            for (byte seat = 1; seat < LobbyStatePayload.SeatCount; seat++)
            {
                await clients[seat].SendAsync(CommandFrame(requestId: 0, clientSeq: seat, verb: LobbyVerbs.Ready));
            }

            // F3：先读到大厅广播的 ReadyMask = bit1–3，才证明三帧 verb 7 真由大厅消费（连接未断不足以证明）。
            byte readyMask = 0;
            for (int attempt = 0; attempt < 8 && readyMask != 0b1110; attempt++)
            {
                readyMask = (await ReadLobbyPayloadAsync(clients[1]))[3];
            }

            Assert.Equal((byte)0b1110, readyMask);

            await clients[0].SendAsync(CommandFrame(requestId: 0, clientSeq: 10, verb: LobbyVerbs.Start));

            for (byte seat = 0; seat < LobbyStatePayload.SeatCount; seat++)
            {
                (byte type, byte[] payload) = await ReadUntilAsync(clients[seat], FrameTypes.SyncBatch);
                Assert.Equal(FrameTypes.SyncBatch, type);
                Assert.True(SyncBatchCodec.TryReadPayload(payload, out SyncBatchHeader header, out SyncBatchRecord[] records));
                Assert.True(header.Count >= 1);
                Assert.Equal(header.Count, records.Length);
                Assert.Equal(1, header.SeqBase);
                Assert.True(header.Tick >= 0);
            }

            Assert.True(host.Lobby.IsPlaying);
            Assert.Equal((byte)0b1110, host.Lobby.ReadyMask);
            Assert.Equal(LobbyStatePayload.SeatCount, host.Lobby.PlayerCount);
            Assert.NotNull(host.Adapter);
        }
        finally
        {
            foreach (LoopbackClient? client in clients)
            {
                if (client is not null)
                {
                    await client.DisposeAsync();
                }
            }
        }
    }

    [Fact]
    public async Task SystemAssignedPort_IsReportedAndAcceptsConnections()
    {
        TcpSessionHostOptions options = NetworkTestKit.CreateOptions(SessionTestSupport.Content, _tables.Catalog);
        await using TcpSessionHost host = new(options, new TestSessionHostFactory(), TimeProvider.System, _ => { });
        host.Bind(0);
        host.Start();

        Assert.InRange(host.Port, 1, 65535);
        Assert.Equal(1, host.NextConnectionId);

        await using LoopbackClient client = new(host);
        await client.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content));
        WelcomeMessage welcome = await client.ReadWelcomeAsync();

        Assert.Equal((byte)0, welcome.SelfSeat);
        Assert.Equal(2, host.NextConnectionId);
        Assert.Equal(1, host.Lobby.PlayerCount);
    }

    [Fact]
    public async Task TwoHosts_DoNotShareSeatsOrLifecycle()
    {
        TcpSessionHostOptions options = NetworkTestKit.CreateOptions(SessionTestSupport.Content, _tables.Catalog);
        await using TcpSessionHost first = NetworkTestKit.CreateHost(options);
        await using TcpSessionHost second = NetworkTestKit.CreateHost(options);
        Assert.NotEqual(first.Port, second.Port);

        await using LoopbackClient player = new(first);
        await player.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content));
        Assert.Equal((byte)0, (await player.ReadWelcomeAsync()).SelfSeat);
        // Welcome 先入队、Join 紧随其后；读到 Join 后重发的大厅态才算座位已登记。
        Assert.Equal((byte)1, (await ReadLobbyPayloadAsync(player))[1]);

        await using LoopbackClient spectator = new(second);
        await spectator.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, role: HandshakeRoles.Spectator));
        Assert.Equal(byte.MaxValue, (await spectator.ReadWelcomeAsync()).SelfSeat);

        Assert.Equal(1, first.Lobby.PlayerCount);
        Assert.Equal(0, second.Lobby.PlayerCount);
        Assert.Equal(0, first.Spectators.Count);
        Assert.Equal(1, second.Spectators.Count);

        // 停第一个宿主：连接关闭、观战槽释放，第二个宿主仍能接受新玩家。
        first.Stop();
        Assert.Equal(0, first.Spectators.Count);
        await player.AssertClosedAsync();

        await using LoopbackClient late = new(second);
        await late.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content));
        // 第二个宿主只有观战、没有玩家：新玩家仍拿首个空座 0。
        Assert.Equal((byte)0, (await late.ReadWelcomeAsync()).SelfSeat);
        Assert.Equal((byte)1, (await ReadLobbyPayloadAsync(late))[1]);
        Assert.Equal(1, second.Lobby.PlayerCount);
    }

    [Fact]
    public async Task Stop_ReleasesSpectatorSlotsAndClosesClients()
    {
        TcpSessionHostOptions options = NetworkTestKit.CreateOptions(SessionTestSupport.Content, _tables.Catalog);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options);

        await using LoopbackClient spectator = new(host);
        await spectator.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, role: HandshakeRoles.Spectator));
        Assert.Equal(byte.MaxValue, (await spectator.ReadWelcomeAsync()).SelfSeat);
        Assert.Equal(1, host.Spectators.Count);

        await using LoopbackClient player = new(host);
        await player.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content));
        Assert.Equal((byte)0, (await player.ReadWelcomeAsync()).SelfSeat);
        Assert.Equal(1, host.Lobby.PlayerCount);

        host.Stop();

        // O1：Stop 以 HostStopped 逐槽释放观战（T-4 §1 释放三源含 Stop），连接同时被关闭。
        Assert.Equal(0, host.Spectators.Count);
        await spectator.AssertClosedAsync();
        await player.AssertClosedAsync();
    }

    private static byte[] CommandFrame(long requestId, long clientSeq, byte verb)
    {
        byte[] frame = new byte[FrameCodec.HeaderBytes + 21];
        int length = FrameCodec.WriteCommand(frame, new CommandMessage(requestId, clientSeq, verb, 0, 0));
        return frame[..length];
    }

    private static async Task<(byte Type, byte[] Payload)> ReadUntilAsync(LoopbackClient client, byte wantedType)
    {
        using CancellationTokenSource timeout = new(NetworkTestKit.FrameTimeout);
        while (true)
        {
            (byte Type, byte[] Payload)? frame = await client.ReadFrameAsync(timeout.Token);
            if (frame is null)
            {
                throw new InvalidOperationException("连接在目标帧之前被关闭。");
            }

            if (frame.Value.Type == wantedType)
            {
                return frame.Value;
            }
        }
    }

    private static async Task<byte[]> ReadLobbyPayloadAsync(LoopbackClient client)
    {
        while (true)
        {
            (byte type, byte[] payload) = await ReadUntilAsync(client, FrameTypes.Sync);
            Assert.Equal(FrameTypes.Sync, type);
            if (payload.Length >= SyncEncoder.KindBytes && payload[0] == SyncKinds.Lobby)
            {
                return payload[SyncEncoder.KindBytes..];
            }
        }
    }

    private static (long Tick, long SeqBase, ushort Count) ParseBatch(byte[] payload) =>
        (
            BinaryPrimitives.ReadInt64LittleEndian(payload),
            BinaryPrimitives.ReadInt64LittleEndian(payload.AsSpan(8)),
            BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(16))
        );
}
