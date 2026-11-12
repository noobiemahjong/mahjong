using System.Net;
using Mahjong.Session.Network.Discovery;
using Xunit;

namespace Mahjong.Tests.Session.Network.Discovery;

/// <summary>
/// 客户端 nonce 去重与按房间聚合：只接受本轮 nonce、同房间同端点同 nonce 只留首帧、同 roomId 的多来源端点
/// 合成 1 个候选（端点去重升序、主端点=首个、字段取首帧）、不同 roomId 各成 1 个候选、
/// 跨轮快照整体替换且无残留。全部走内存传输，不碰真实套接字。
/// </summary>
public sealed class DiscoveryNonceDedupTests
{
    /// <summary>应答来源端点。</summary>
    private static readonly IPEndPoint Source = new(IPAddress.Parse("127.0.0.1"), 41000);

    /// <summary>同房两个来源端点中地址较小者：聚合后必须成为主端点。</summary>
    private static readonly IPEndPoint Lower = new(IPAddress.Parse("10.0.0.5"), 41000);

    /// <summary>同房两个来源端点中地址较大者：乱序入队以验证端点排序。</summary>
    private static readonly IPEndPoint Higher = new(IPAddress.Parse("10.0.0.6"), 41000);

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
        TestAdvertisement roomE1 = new() { RoomName = "Room E1", RoomId = TestAdvertisement.CreateRoomId(0xE1) };
        TestAdvertisement roomE2 = new() { RoomName = "Room E2", RoomId = TestAdvertisement.CreateRoomId(0xE2) };
        using FakeDiscoveryTransport transport = new();
        // 两个不同 roomId 各成一个候选；故意先大地址后小地址地乱序入队：结果必须按主端点升序。
        transport.EnqueueResponse(roomE2, Higher);
        transport.EnqueueResponse(roomE1, Lower);
        transport.EnqueueResponse(new TestAdvertisement { RoomName = "Duplicate E1", RoomId = roomE1.RoomId }, Lower);
        using LanDiscoveryClient client = DiscoveryTestFixtures.CreateClient(transport, new ManualTimeProvider());
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));

        IReadOnlyList<RoomCandidate> snapshot = await client.RefreshAsync(cts.Token);

        Assert.Equal(2, snapshot.Count);
        Assert.Equal(new[] { "Room E1", "Room E2" }, snapshot.Select(candidate => candidate.RoomName).ToArray());
        Assert.Equal(new[] { Lower, Higher }, snapshot.Select(candidate => candidate.EndPoint).ToArray());
        Assert.All(snapshot, candidate => Assert.Single(candidate.EndPoints));
        Assert.Equal(roomE1.RoomId.ToArray(), snapshot[0].RoomId.ToArray());
        Assert.Equal(roomE2.RoomId.ToArray(), snapshot[1].RoomId.ToArray());
    }

    /// <summary>
    /// C9 主用例：同一 roomId 的两个来源端点合并成 1 个候选；端点去重升序、主端点=排序首个；
    /// 重复帧不增端点；非首帧不覆盖房间字段（名字与人数取首帧）。
    /// </summary>
    [Fact]
    public async Task AggregatesSameRoomEndPoints()
    {
        byte[] roomId = TestAdvertisement.CreateRoomId(0x31);
        using FakeDiscoveryTransport transport = new();
        // 首帧来自较大端点：合并后主端点必须被重排成较小端点。
        transport.EnqueueResponse(new TestAdvertisement { RoomName = "Room First", Players = 2, RoomId = roomId }, Higher);
        transport.EnqueueResponse(new TestAdvertisement { RoomName = "Room Later", Players = 4, RoomId = roomId }, Lower);
        // 同端点同 nonce 的重复帧只丢弃：不新增端点，也不覆盖首帧字段。
        transport.EnqueueResponse(new TestAdvertisement { RoomName = "Room Again", Players = 3, RoomId = roomId }, Lower);
        using LanDiscoveryClient client = DiscoveryTestFixtures.CreateClient(transport, new ManualTimeProvider());
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));

        IReadOnlyList<RoomCandidate> snapshot = await client.RefreshAsync(cts.Token);

        RoomCandidate room = Assert.Single(snapshot);
        Assert.Equal(roomId, room.RoomId.ToArray());
        Assert.Equal("Room First", room.RoomName);
        Assert.Equal((byte)2, room.Players);
        Assert.Equal(new[] { Lower, Higher }, room.EndPoints);
        Assert.Equal(Lower, room.EndPoint);
        Assert.Equal(room.EndPoints[0], room.EndPoint);
    }

    /// <summary>异 roomId 各成 1 个候选：两房两候选，各带单端点，按主端点升序。</summary>
    [Fact]
    public async Task SeparatesDifferentRoomIds()
    {
        byte[] roomA = TestAdvertisement.CreateRoomId(0x41);
        byte[] roomB = TestAdvertisement.CreateRoomId(0x42);
        using FakeDiscoveryTransport transport = new();
        transport.EnqueueResponse(new TestAdvertisement { RoomName = "Room B", RoomId = roomB }, Higher);
        transport.EnqueueResponse(new TestAdvertisement { RoomName = "Room A", RoomId = roomA }, Lower);
        using LanDiscoveryClient client = DiscoveryTestFixtures.CreateClient(transport, new ManualTimeProvider());
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));

        IReadOnlyList<RoomCandidate> snapshot = await client.RefreshAsync(cts.Token);

        Assert.Equal(2, snapshot.Count);
        Assert.Equal(new[] { "Room A", "Room B" }, snapshot.Select(candidate => candidate.RoomName).ToArray());
        Assert.Equal(new[] { Lower, Higher }, snapshot.Select(candidate => candidate.EndPoint).ToArray());
        Assert.Equal(roomA, snapshot[0].RoomId.ToArray());
        Assert.Equal(roomB, snapshot[1].RoomId.ToArray());
        Assert.All(snapshot, candidate => Assert.Single(candidate.EndPoints));
    }

    /// <summary>快照整体替换：第二轮只含本轮出现过的房间，上一轮的房间与端点都不残留。</summary>
    [Fact]
    public async Task ReplacesSnapshotAcrossRounds()
    {
        ManualTimeProvider timeProvider = new();
        byte[] roomA = TestAdvertisement.CreateRoomId(0x51);
        byte[] roomB = TestAdvertisement.CreateRoomId(0x52);
        using FakeDiscoveryTransport transport = new();
        transport.EnqueueResponse(new TestAdvertisement { RoomName = "Room A", RoomId = roomA }, Lower);
        transport.EnqueueResponse(new TestAdvertisement { RoomName = "Room B", RoomId = roomB }, Higher);
        using LanDiscoveryClient client = DiscoveryTestFixtures.CreateClient(transport, timeProvider);
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));

        IReadOnlyList<RoomCandidate> firstRound = await client.RefreshAsync(cts.Token);
        Assert.Equal(2, firstRound.Count);

        // 跨过硬限速边界后开第二轮：房间 A 换到较大端点，房间 B 本轮不再应答。
        timeProvider.Advance(TimeSpan.FromMilliseconds(500));
        transport.EnqueueResponse(new TestAdvertisement { RoomName = "Room A Again", RoomId = roomA }, Higher);

        IReadOnlyList<RoomCandidate> secondRound = await client.RefreshAsync(cts.Token);

        RoomCandidate room = Assert.Single(secondRound);
        Assert.NotSame(firstRound, secondRound);
        Assert.Equal("Room A Again", room.RoomName);
        Assert.Equal(new[] { Higher }, room.EndPoints);
        Assert.Equal(Higher, room.EndPoint);
        Assert.DoesNotContain(secondRound, candidate => candidate.RoomName == "Room B");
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

        // 跨过硬限速边界后新 nonce 才生效；同 roomId 同端点的新帧重写本轮唯一候选，而不是并列成两行。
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
