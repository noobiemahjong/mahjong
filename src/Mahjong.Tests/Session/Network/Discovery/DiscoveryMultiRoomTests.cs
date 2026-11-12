using System.Net;
using System.Net.Sockets;
using Mahjong.Session.Network.Discovery;
using Xunit;

namespace Mahjong.Tests.Session.Network.Discovery;

/// <summary>真实 UDP 回环用例的禁并行集合定义。</summary>
[CollectionDefinition("discovery-network", DisableParallelization = true)]
public sealed class DiscoveryNetworkCollection
{
}

/// <summary>
/// 同机多房：两个 responder 用不同 roomId 绑不同发现端口，各自的客户端只发现自己的房间，
/// 聚合后每房 1 个候选；同一 responder 经回环与各网卡源地址回帧也只成 1 个候选（端点数随环境，不假设）。
/// 端口一律用「绑 0 取空闲端口再释放」的助手取得，绑定失败重试不超过 5 次，不占用固定端口。
/// </summary>
[Collection("discovery-network")]
public sealed class DiscoveryMultiRoomTests
{
    [Fact]
    public void Start_RejectsPortZero()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new LanDiscoveryResponder(0, new TestAdvertisement(), static () => 0));
    }

    [Fact]
    public void Start_RejectsInvalidRoomCode()
    {
        int port = DiscoveryTestPorts.ReserveUdpPort();
        using LanDiscoveryResponder responder = new(port, new TestAdvertisement { RoomCode = "ABC" }, static () => 0);

        Assert.Throws<ArgumentOutOfRangeException>(() => responder.Start());
    }

    [Fact]
    public void Start_RejectsInvalidRoomId()
    {
        int port = DiscoveryTestPorts.ReserveUdpPort();
        using LanDiscoveryResponder responder = new(port, new TestAdvertisement { RoomId = new byte[15] }, static () => 0);

        Assert.Throws<ArgumentException>(() => responder.Start());
    }

    [Fact]
    public void Start_ReportsPortInUse()
    {
        int port = DiscoveryTestPorts.ReserveUdpPort();
        using UdpClient holder = new(new IPEndPoint(IPAddress.Any, port));
        using LanDiscoveryResponder responder = new(port, new TestAdvertisement(), static () => 0);

        DiscoveryStartResult result = responder.Start();

        Assert.False(result.Started);
        Assert.Equal(DiscoveryStartError.PortInUse, result.Error);
    }

    [Fact]
    public async Task DiscoversOnlyTheRoomOnItsOwnPort()
    {
        byte[] roomIdA = TestAdvertisement.CreateRoomId(0xA1);
        byte[] roomIdB = TestAdvertisement.CreateRoomId(0xB1);
        TestAdvertisement roomA = new() { RoomName = "Room-A", HostName = "Host-A", GamePort = 47801, RoomId = roomIdA };
        TestAdvertisement roomB = new() { RoomName = "Room-B", HostName = "Host-B", GamePort = 47802, RoomId = roomIdB };

        (LanDiscoveryResponder responderA, int portA) = DiscoveryTestPorts.StartResponder(roomA);
        (LanDiscoveryResponder responderB, int portB) = DiscoveryTestPorts.StartResponder(roomB);

        using (responderA)
        using (responderB)
        {
            Assert.NotEqual(portA, portB);
            Assert.NotEqual(roomA.RoomId.ToArray(), roomB.RoomId.ToArray());
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));

            using LanDiscoveryClient clientA = DiscoveryTestFixtures.CreateLoopbackClient(portA);
            IReadOnlyList<RoomCandidate> snapshotA = await clientA.RefreshAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5));
            AssertOnlyRoom(snapshotA, "Room-A", "Host-A", roomA.GamePort, roomIdA, portA);

            using LanDiscoveryClient clientB = DiscoveryTestFixtures.CreateLoopbackClient(portB);
            IReadOnlyList<RoomCandidate> snapshotB = await clientB.RefreshAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5));
            AssertOnlyRoom(snapshotB, "Room-B", "Host-B", roomB.GamePort, roomIdB, portB);
        }
    }

    [Fact]
    public async Task DiscoversWithInjectedJitterDelay()
    {
        byte[] roomId = TestAdvertisement.CreateRoomId(0xC1);
        TestAdvertisement room = new() { RoomName = "Jitter Room", HostName = "Jitter Host", GamePort = 47803, RoomId = roomId };
        (LanDiscoveryResponder responder, int port) = DiscoveryTestPorts.StartResponder(room, static () => 20);

        using (responder)
        {
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
            using LanDiscoveryClient client = DiscoveryTestFixtures.CreateLoopbackClient(port);

            IReadOnlyList<RoomCandidate> snapshot = await client.RefreshAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5));

            AssertOnlyRoom(snapshot, "Jitter Room", "Jitter Host", room.GamePort, roomId, port);
        }
    }

    /// <summary>
    /// 同机多网卡：同一 roomId 经回环与各网卡源地址回帧，聚合后仍是 1 个候选；
    /// 端点数随环境（不假设网卡数），只要求至少 1 个、去重升序、主端点=首个。
    /// </summary>
    [Fact]
    public async Task AggregatesSameRoomAcrossLocalInterfaces()
    {
        byte[] roomId = TestAdvertisement.CreateRoomId(0x3C);
        TestAdvertisement room = new()
        {
            RoomName = "Aggregated Room",
            HostName = "Aggregated Host",
            GamePort = 47804,
            RoomId = roomId,
        };
        (LanDiscoveryResponder responder, int port) = DiscoveryTestPorts.StartResponder(room);

        using (responder)
        {
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
            using LanDiscoveryClient client = DiscoveryTestFixtures.CreateLoopbackClient(port);

            IReadOnlyList<RoomCandidate> snapshot = await client.RefreshAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5));

            RoomCandidate candidate = Assert.Single(snapshot);
            Assert.True(candidate.EndPoints.Count >= 1, "至少要有回环这一条来源端点。");
            Assert.Equal(candidate.EndPoints[0], candidate.EndPoint);
            Assert.Equal(port, candidate.EndPoint.Port);
            Assert.All(candidate.EndPoints, endPoint => Assert.Equal(port, endPoint.Port));
            Assert.Equal(roomId, candidate.RoomId.ToArray());
            AssertEndPointsAscending(candidate.EndPoints);
        }
    }

    private static void AssertOnlyRoom(
        IReadOnlyList<RoomCandidate> snapshot,
        string roomName,
        string hostName,
        ushort gamePort,
        byte[] roomId,
        int discoveryPort)
    {
        // 同 roomId 的回环与各网卡帧聚合后只留 1 个候选；端点数随环境变化，只断言下界与主端点。
        RoomCandidate candidate = Assert.Single(snapshot);
        Assert.Equal(roomName, candidate.RoomName);
        Assert.Equal(hostName, candidate.HostName);
        Assert.Equal(gamePort, candidate.GamePort);
        Assert.Equal(TestAdvertisement.LocalHash, candidate.ContentHash.ToArray());
        Assert.Equal(roomId, candidate.RoomId.ToArray());
        Assert.True(candidate.Compatible);
        Assert.True(candidate.EndPoints.Count >= 1, "至少要有回环这一条来源端点。");
        Assert.Equal(candidate.EndPoints[0], candidate.EndPoint);
        Assert.All(candidate.EndPoints, endPoint => Assert.Equal(discoveryPort, endPoint.Port));
        AssertEndPointsAscending(candidate.EndPoints);
    }

    private static void AssertEndPointsAscending(IReadOnlyList<IPEndPoint> endPoints)
    {
        for (int index = 1; index < endPoints.Count; index++)
        {
            Assert.True(
                Compare(endPoints[index - 1], endPoints[index]) < 0,
                "EndPoints 必须按地址字节与端口严格升序且去重。");
        }
    }

    private static int Compare(IPEndPoint left, IPEndPoint right)
    {
        int addressOrder = left.Address.GetAddressBytes().AsSpan().SequenceCompareTo(right.Address.GetAddressBytes());
        return addressOrder != 0 ? addressOrder : left.Port.CompareTo(right.Port);
    }
}

/// <summary>
/// 真实 socket 用例的端口助手：绑 0 取空闲 UDP 端口后立即释放；绑定失败重试不超过 5 次，不使用固定端口。
/// </summary>
internal static class DiscoveryTestPorts
{
    /// <summary>启动 responder 的绑定尝试上限。</summary>
    internal const int MaxAttempts = 5;

    /// <summary>向系统要一个空闲 UDP 端口：绑定 <c>127.0.0.1:0</c> 读取端口后关闭。</summary>
    /// <returns>空闲端口。</returns>
    internal static int ReserveUdpPort()
    {
        using UdpClient probe = new(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }

    /// <summary>取空闲端口并启动 responder；端口被抢占时换新端口重试。</summary>
    /// <param name="advertisement">responder 服务的房间。</param>
    /// <param name="jitterMs">应答延迟提供者；省略时为 0，用例需要正延迟时显式注入。</param>
    /// <returns>已启动的 responder 与端口。</returns>
    /// <exception cref="InvalidOperationException">连续 <see cref="MaxAttempts"/> 次都无法绑定。</exception>
    internal static (LanDiscoveryResponder Responder, int Port) StartResponder(
        IRoomAdvertisement advertisement,
        Func<int>? jitterMs = null)
    {
        for (int attempt = 0; attempt < MaxAttempts; attempt++)
        {
            int port = ReserveUdpPort();
            LanDiscoveryResponder responder = new(port, advertisement, jitterMs ?? (static () => 0));
            if (responder.Start().Started)
            {
                return (responder, port);
            }

            responder.Dispose();
        }

        throw new InvalidOperationException($"无法在 {MaxAttempts} 次内绑定空闲 UDP 发现端口。");
    }
}
