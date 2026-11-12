using System.Net;
using System.Net.Sockets;
using Mahjong.Session.Network.Discovery;
using Xunit;

namespace Mahjong.Tests.Session.Network.Discovery;

/// <summary>
/// 广播目标推导与同机回环命中：/24、/16、/20 掩码推导、回环网卡跳过、
/// <c>ProbeLoopback</c> 时并入 127.0.0.1，以及真实 UDP 回环能收到应答并按 roomId 聚合成 1 个候选。
/// </summary>
[Collection("discovery-network")]
public sealed class DiscoveryBroadcastTests
{
    [Fact]
    public void ComputesDirectedBroadcastForCommonMasks()
    {
        Assert.Equal(
            IPAddress.Parse("192.168.1.255"),
            BroadcastAddresses.ComputeDirectedBroadcast(IPAddress.Parse("192.168.1.7"), IPAddress.Parse("255.255.255.0")));
        Assert.Equal(
            IPAddress.Parse("172.16.255.255"),
            BroadcastAddresses.ComputeDirectedBroadcast(IPAddress.Parse("172.16.5.9"), IPAddress.Parse("255.255.0.0")));
        Assert.Equal(
            IPAddress.Parse("10.20.31.255"),
            BroadcastAddresses.ComputeDirectedBroadcast(IPAddress.Parse("10.20.30.40"), IPAddress.Parse("255.255.240.0")));

        // /32 的定向广播就是地址本身。
        Assert.Equal(
            IPAddress.Parse("10.1.2.3"),
            BroadcastAddresses.ComputeDirectedBroadcast(IPAddress.Parse("10.1.2.3"), IPAddress.Parse("255.255.255.255")));

        Assert.Null(BroadcastAddresses.ComputeDirectedBroadcast(IPAddress.IPv6Loopback, IPAddress.Parse("255.255.255.0")));
        Assert.Null(BroadcastAddresses.ComputeDirectedBroadcast(IPAddress.Parse("192.168.1.7"), IPAddress.IPv6Any));
    }

    [Fact]
    public void ResolveTargets_AddsLoopbackLastOnlyWhenProbed()
    {
        IReadOnlyList<IPAddress> withoutLoopback = BroadcastAddresses.ResolveTargets(false);
        IReadOnlyList<IPAddress> withLoopback = BroadcastAddresses.ResolveTargets(true);

        Assert.Contains(IPAddress.Broadcast, withoutLoopback);
        Assert.DoesNotContain(IPAddress.Loopback, withoutLoopback);
        Assert.Contains(IPAddress.Loopback, withLoopback);
        Assert.Equal(IPAddress.Loopback, withLoopback[^1]);
        Assert.Equal(withoutLoopback.Count + 1, withLoopback.Count);
        Assert.Equal(withLoopback.Count, withLoopback.Distinct().Count());
        Assert.All(withLoopback, address => Assert.Equal(AddressFamily.InterNetwork, address.AddressFamily));

        // 回环网卡必须跳过：若把 127.0.0.1/8 的单播地址当普通网卡，会推出 127.255.255.255 这个定向广播。
        Assert.DoesNotContain(IPAddress.Parse("127.255.255.255"), withLoopback);
    }

    [Fact]
    public async Task ProbeLoopbackFindsResponderOnSameMachine()
    {
        byte[] roomId = TestAdvertisement.CreateRoomId(0xD1);
        TestAdvertisement advertisement = new()
        {
            RoomName = "Loopback Room",
            HostName = "Loopback Host",
            GamePort = 47810,
            RoomId = roomId,
        };
        (LanDiscoveryResponder responder, int port) = DiscoveryTestPorts.StartResponder(advertisement);

        using (responder)
        {
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
            using LanDiscoveryClient client = DiscoveryTestFixtures.CreateLoopbackClient(port);

            IReadOnlyList<RoomCandidate> snapshot = await client.RefreshAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5));

            // 回环与各网卡源地址的回帧都带同一 roomId：聚合后只剩 1 个候选，端点数随环境（不假设网卡数）。
            RoomCandidate candidate = Assert.Single(snapshot);
            Assert.Equal("Loopback Room", candidate.RoomName);
            Assert.Equal("Loopback Host", candidate.HostName);
            Assert.Equal((ushort)47810, candidate.GamePort);
            Assert.True(candidate.Compatible);
            Assert.Equal(roomId, candidate.RoomId.ToArray());
            Assert.Equal(port, candidate.EndPoint.Port);
            Assert.True(candidate.EndPoints.Count >= 1, "至少要有回环这一条来源端点。");
            Assert.Equal(candidate.EndPoints[0], candidate.EndPoint);
            Assert.All(candidate.EndPoints, endPoint => Assert.Equal(port, endPoint.Port));
        }
    }
}
