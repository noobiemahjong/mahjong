using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Mahjong.Core.Protocol;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Session.Network.Discovery;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Network.Discovery;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Network;

/// <summary>
/// 两房隔离单测（T-5 §2）：同进程双宿主 + 双发现端口，验证房间列表不串、
/// 用 A 房 <c>RoomCode</c> 连 B 房回 <c>Reject(reason=6)</c>、tick/seq/事件流不串、
/// 座位状态迁移与托管不串、端口冲突返回 <c>DiscoveryStartError.PortInUse</c>。
/// </summary>
[Collection("network-loopback")]
public sealed class TwoRoomIsolationTests
{
    private readonly TableCatalogFixture _tables;

    public TwoRoomIsolationTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public async Task TwoRooms_DiscoveryAndHandshakeAndSessionsAreFullyIsolated()
    {
        TcpSessionHostOptions optA = NetworkTestKit.CreateOptions(SessionTestSupport.Content, _tables.Catalog, roomCode: "ABCDEF");
        TcpSessionHostOptions optB = NetworkTestKit.CreateOptions(SessionTestSupport.Content, _tables.Catalog, roomCode: "UVWXYZ");
        await using TcpSessionHost hostA = NetworkTestKit.CreateHost(optA);
        await using TcpSessionHost hostB = NetworkTestKit.CreateHost(optB);
        Assert.NotEqual(hostA.Port, hostB.Port);

        int discPortA = ReserveFreeUdpPort();
        int discPortB = ReserveFreeUdpPort();
        Assert.NotEqual(discPortA, discPortB);

        TestAdvertisement advA = new()
        {
            RoomCode = "ABCDEF",
            RoomName = "RoomA",
            HostName = "HostA",
            GamePort = (ushort)hostA.Port,
            RoomId = TestAdvertisement.CreateRoomId(0xA1),
        };
        TestAdvertisement advB = new()
        {
            RoomCode = "UVWXYZ",
            RoomName = "RoomB",
            HostName = "HostB",
            GamePort = (ushort)hostB.Port,
            RoomId = TestAdvertisement.CreateRoomId(0xB2),
        };

        using LanDiscoveryResponder respA = new(discPortA, advA, jitterMs: static () => 0);
        using LanDiscoveryResponder respB = new(discPortB, advB, jitterMs: static () => 0);
        Assert.True(respA.Start().Started);
        Assert.True(respB.Start().Started);

        // 重复绑定同一发现端口显式失败 PortInUse
        using LanDiscoveryResponder conflict = new(discPortA, advB, jitterMs: static () => 0);
        DiscoveryStartResult conflictResult = conflict.Start();
        Assert.False(conflictResult.Started);
        Assert.Equal(DiscoveryStartError.PortInUse, conflictResult.Error);

        // 房间列表不串：各自只见自己的房
        using LanDiscoveryClient clientA = new(
            new DiscoveryOptions { DiscoveryPort = discPortA, ProbeLoopback = true },
            transport: null,
            localContentHash: SessionTestSupport.Content.ContentHash);
        using LanDiscoveryClient clientB = new(
            new DiscoveryOptions { DiscoveryPort = discPortB, ProbeLoopback = true },
            transport: null,
            localContentHash: SessionTestSupport.Content.ContentHash);
        RoomCandidate candA = Assert.Single(await clientA.RefreshAsync(CancellationToken.None));
        RoomCandidate candB = Assert.Single(await clientB.RefreshAsync(CancellationToken.None));
        Assert.Equal("ABCDEF", candA.RoomCode);
        Assert.Equal(hostA.Port, candA.GamePort);
        Assert.Equal("UVWXYZ", candB.RoomCode);
        Assert.Equal(hostB.Port, candB.GamePort);

        // 用 A 房 RoomCode 连 B 房端口 → Reject(reason=6)
        await using (LoopbackClient wrongRoom = new(hostB))
        {
            await wrongRoom.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, roomCode: "ABCDEF"));
            (byte type, byte[] payload) = await wrongRoom.ExpectFrameAsync();
            Assert.Equal(FrameTypes.Reject, type);
            Assert.Single(payload);
            Assert.Equal(RejectReasons.RoomNotFound, payload[0]);
            await wrongRoom.AssertClosedAsync();
        }

        // 两房各自开局并独立推进，互不串 tick/seq/托管状态
        await using LoopbackClient playerA = new(hostA);
        await using LoopbackClient playerB = new(hostB);
        await playerA.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, roomCode: "ABCDEF"));
        await playerB.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, roomCode: "UVWXYZ"));
        Assert.Equal((byte)0, (await playerA.ReadWelcomeAsync()).SelfSeat);
        Assert.Equal((byte)0, (await playerB.ReadWelcomeAsync()).SelfSeat);

        // 先只开 A 房，B 房仍处于 Waiting、无会话
        byte[] startFrame = BuildCommand(0, 1, LobbyVerbs.Start);
        await playerA.SendAsync(startFrame);
        await NetworkTestKit.WaitUntilAsync(() => hostA.ActiveSession is { IsStarted: true } s && s.Tick >= 3, "等待 A 房推进。");
        Assert.Null(hostB.ActiveSession);
        Assert.True(hostB.Lobby.IsWaiting);

        // 再开 B 房，B 房首条 SyncBatch 的 seqBase 从 1 开始
        await playerB.SendAsync(startFrame);
        long firstSeqB = -1;
        using CancellationTokenSource timeout = new(NetworkTestKit.FrameTimeout);
        while (firstSeqB < 0)
        {
            (byte Type, byte[] Payload)? f = await playerB.ReadFrameAsync(timeout.Token);
            Assert.NotNull(f);
            if (f.Value.Type == FrameTypes.SyncBatch)
            {
                Assert.True(SyncBatchCodec.TryReadPayload(f.Value.Payload, out SyncBatchHeader header, out _));
                firstSeqB = header.SeqBase;
            }
        }

        Assert.Equal(1, firstSeqB);

        // A 房座 0 进 Grace 不影响 B 房座 0
        await playerA.DisposeAsync();
        await NetworkTestKit.WaitUntilAsync(
            () => hostA.ActiveSession is { } sa && sa.GetSeatState(0) == SeatState.Grace,
            "等待 A 房进 Grace。");
        Assert.Equal(SeatState.Online, hostB.ActiveSession!.GetSeatState(0));
    }

    private static int ReserveFreeUdpPort()
    {
        using UdpClient probe = new(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }

    private static byte[] BuildCommand(long requestId, long clientSeq, byte verb)
    {
        byte[] frame = new byte[FrameCodec.HeaderBytes + 21];
        int length = FrameCodec.WriteCommand(frame, new CommandMessage(requestId, clientSeq, verb, 0, 0));
        return frame[..length];
    }
}
