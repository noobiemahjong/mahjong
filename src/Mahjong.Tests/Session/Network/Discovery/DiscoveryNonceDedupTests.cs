using System.Net;
using Mahjong.Session.Network.Discovery;
using Xunit;

namespace Mahjong.Tests.Session.Network.Discovery;

/// <summary>
/// 客户端 nonce 与去重：只接受本轮 nonce、同端点同 nonce 只留首帧、不同端点各留一帧、
/// 跨轮新 nonce 覆盖同端点旧行、快照对调用方只读。全部走内存传输，不碰真实套接字。
/// </summary>
public sealed class DiscoveryNonceDedupTests
{
    /// <summary>应答来源端点。</summary>
    private static readonly IPEndPoint Source = new(IPAddress.Parse("127.0.0.1"), 41000);

    [Fact]
    public async Task DedupesByNonce()
    {
        ManualTimeProvider timeProvider = new();
        using FakeDiscoveryTransport transport = new();
        transport.EnqueueResponse(new TestAdvertisement { RoomName = "First Answer" }, Source);
        transport.EnqueueResponse(new TestAdvertisement { RoomName = "Second Answer" }, Source);
        using LanDiscoveryClient client = DiscoveryTestFixtures.CreateClient(transport, timeProvider);
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));

        IReadOnlyList<RoomCandidate> snapshot = await client.RefreshAsync(cts.Token);

        Assert.Equal("First Answer", Assert.Single(snapshot).RoomName);
        Assert.True(transport.SendCount >= 1);
        Assert.All(transport.SentPayloads, payload => Assert.Equal(DiscoveryMessage.RequestLength, payload.Length));
    }

    [Fact]
    public async Task KeepsOneFramePerEndPoint()
    {
        IPEndPoint first = new(IPAddress.Parse("10.0.0.5"), 41000);
        IPEndPoint second = new(IPAddress.Parse("10.0.0.6"), 41000);
        using FakeDiscoveryTransport transport = new();
        // 故意先大地址后小地址地乱序入队：结果必须按端点升序，未排序的实现会保留到达顺序。
        transport.EnqueueResponse(new TestAdvertisement { RoomName = "Room E2" }, second);
        transport.EnqueueResponse(new TestAdvertisement { RoomName = "Room E1" }, first);
        transport.EnqueueResponse(new TestAdvertisement { RoomName = "Duplicate E1" }, first);
        using LanDiscoveryClient client = DiscoveryTestFixtures.CreateClient(transport, new ManualTimeProvider());
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));

        IReadOnlyList<RoomCandidate> snapshot = await client.RefreshAsync(cts.Token);

        Assert.Equal(2, snapshot.Count);
        Assert.Equal(new[] { "Room E1", "Room E2" }, snapshot.Select(candidate => candidate.RoomName).ToArray());
        Assert.Equal(new[] { first, second }, snapshot.Select(candidate => candidate.EndPoint).ToArray());
    }

    [Fact]
    public async Task DropsFramesWithForeignNonce()
    {
        using FakeDiscoveryTransport transport = new();
        transport.EnqueueResponseWithNonce(0xAAAAAAAA, new TestAdvertisement { RoomName = "Stale Answer" }, Source);
        transport.EnqueueResponse(new TestAdvertisement { RoomName = "Current Answer" }, Source);
        using LanDiscoveryClient client = DiscoveryTestFixtures.CreateClient(transport, new ManualTimeProvider());
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));

        IReadOnlyList<RoomCandidate> snapshot = await client.RefreshAsync(cts.Token);

        Assert.Equal("Current Answer", Assert.Single(snapshot).RoomName);
        Assert.NotEqual(0xAAAAAAAAu, transport.LastNonce);
    }

    [Fact]
    public async Task NewRoundNonceReplacesSameEndPointRow()
    {
        ManualTimeProvider timeProvider = new();
        using FakeDiscoveryTransport transport = new();
        transport.EnqueueResponse(new TestAdvertisement { RoomName = "Round One" }, Source);
        using LanDiscoveryClient client = DiscoveryTestFixtures.CreateClient(transport, timeProvider);
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));

        IReadOnlyList<RoomCandidate> firstRound = await client.RefreshAsync(cts.Token);
        Assert.Equal("Round One", Assert.Single(firstRound).RoomName);

        // 跨过硬限速边界后新 nonce 才生效；同端点的新帧覆盖旧行而不是并列成两行。
        timeProvider.Advance(TimeSpan.FromMilliseconds(500));
        transport.EnqueueResponse(new TestAdvertisement { RoomName = "Round Two" }, Source);

        IReadOnlyList<RoomCandidate> secondRound = await client.RefreshAsync(cts.Token);
        Assert.Equal("Round Two", Assert.Single(secondRound).RoomName);
        Assert.NotSame(firstRound, secondRound);
    }

    [Fact]
    public async Task SnapshotCannotBeMutatedByCaller()
    {
        using FakeDiscoveryTransport transport = new();
        transport.EnqueueResponse(new TestAdvertisement { RoomName = "Room One" }, Source);
        using LanDiscoveryClient client = DiscoveryTestFixtures.CreateClient(transport, new ManualTimeProvider());
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));

        IReadOnlyList<RoomCandidate> snapshot = await client.RefreshAsync(cts.Token);

        IList<RoomCandidate> list = Assert.IsAssignableFrom<IList<RoomCandidate>>(snapshot);
        Assert.Throws<NotSupportedException>(() => list.Add(snapshot[0]));
        Assert.Throws<NotSupportedException>(() => list.Clear());
        Assert.Single(client.LastSnapshot);
    }
}
