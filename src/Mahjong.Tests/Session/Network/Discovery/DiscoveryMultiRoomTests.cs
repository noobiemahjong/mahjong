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
/// 同机多房与启动失败分类：两个 responder 绑不同发现端口，各自的客户端只发现自己的房间；
/// 端口一律用「绑 0 取空闲端口再释放」的助手取得，绑定失败重试不超过 5 次，不占用固定端口。
/// 回环与网卡源地址可能各回一帧，断言按房间名筛选，不假设行数恰 1。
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
        TestAdvertisement roomA = new() { RoomName = "Room-A", HostName = "Host-A", GamePort = 47801 };
        TestAdvertisement roomB = new() { RoomName = "Room-B", HostName = "Host-B", GamePort = 47802 };

        (LanDiscoveryResponder responderA, int portA) = DiscoveryTestPorts.StartResponder(roomA);
        (LanDiscoveryResponder responderB, int portB) = DiscoveryTestPorts.StartResponder(roomB);

        using (responderA)
        using (responderB)
        {
            Assert.NotEqual(portA, portB);
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));

            using LanDiscoveryClient clientA = DiscoveryTestFixtures.CreateLoopbackClient(portA);
            IReadOnlyList<RoomCandidate> snapshotA = await clientA.RefreshAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5));
            AssertOnlyRoom(snapshotA, "Room-A", "Host-A", roomA.GamePort);

            using LanDiscoveryClient clientB = DiscoveryTestFixtures.CreateLoopbackClient(portB);
            IReadOnlyList<RoomCandidate> snapshotB = await clientB.RefreshAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5));
            AssertOnlyRoom(snapshotB, "Room-B", "Host-B", roomB.GamePort);
        }
    }

    [Fact]
    public async Task DiscoversWithInjectedJitterDelay()
    {
        TestAdvertisement room = new() { RoomName = "Jitter Room", HostName = "Jitter Host", GamePort = 47803 };
        (LanDiscoveryResponder responder, int port) = DiscoveryTestPorts.StartResponder(room, static () => 20);

        using (responder)
        {
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
            using LanDiscoveryClient client = DiscoveryTestFixtures.CreateLoopbackClient(port);

            IReadOnlyList<RoomCandidate> snapshot = await client.RefreshAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5));

            AssertOnlyRoom(snapshot, "Jitter Room", "Jitter Host", room.GamePort);
        }
    }

    private static void AssertOnlyRoom(IReadOnlyList<RoomCandidate> snapshot, string roomName, string hostName, ushort gamePort)
    {
        // R-U2-2：同一 responder 可能经回环与网卡源地址各回一帧，因此按房间名与存在性筛选，不假设行数恰 1。
        Assert.NotEmpty(snapshot);
        Assert.All(snapshot, candidate => Assert.Equal(roomName, candidate.RoomName));
        Assert.All(snapshot, candidate => Assert.Equal(hostName, candidate.HostName));
        Assert.All(snapshot, candidate => Assert.Equal(gamePort, candidate.GamePort));
        Assert.All(snapshot, candidate => Assert.Equal(TestAdvertisement.LocalHash, candidate.ContentHash.ToArray()));
        Assert.All(snapshot, candidate => Assert.True(candidate.Compatible));
        Assert.Single(snapshot.Select(candidate => candidate.RoomName).Distinct());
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
