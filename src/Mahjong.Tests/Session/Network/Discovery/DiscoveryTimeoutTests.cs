using System.Diagnostics;
using System.Net;
using Mahjong.Session.Network.Discovery;
using Xunit;

namespace Mahjong.Tests.Session.Network.Discovery;

/// <summary>
/// 收集窗口与取消：内部 1 秒窗口到点返回空列表且不抛、外部取消原样抛、64 帧提前收满即返回。
/// 阻塞等待只用 <c>Task.Delay(Timeout.Infinite, ct)</c>，由窗口取消唤醒，不用 sleep。
/// </summary>
public sealed class DiscoveryTimeoutTests
{
    [Fact]
    public async Task ReturnsEmptyOnTimeout()
    {
        using SilentDiscoveryTransport transport = new();
        using LanDiscoveryClient client = DiscoveryTestFixtures.CreateClient(transport, new ManualTimeProvider());
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));

        Stopwatch stopwatch = Stopwatch.StartNew();
        IReadOnlyList<RoomCandidate> snapshot = await client.RefreshAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(8));
        stopwatch.Stop();

        Assert.Empty(snapshot);
        Assert.Empty(client.LastSnapshot);
        Assert.True(transport.SendCount >= 1);
        Assert.True(
            stopwatch.Elapsed >= TimeSpan.FromMilliseconds(500),
            $"内部 1s 窗口应真实等待，实际只用了 {stopwatch.Elapsed}。");
    }

    [Fact]
    public async Task ThrowsWhenTokenAlreadyCancelled()
    {
        using FakeDiscoveryTransport transport = new();
        using LanDiscoveryClient client = DiscoveryTestFixtures.CreateClient(transport, new ManualTimeProvider());
        using CancellationTokenSource cts = new();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => client.RefreshAsync(cts.Token));

        Assert.Equal(0, transport.SendCount);
        Assert.Empty(client.LastSnapshot);
    }

    [Fact]
    public async Task ReturnsAfterSixtyFourFrames()
    {
        using FakeDiscoveryTransport transport = new();
        IPEndPoint[] endpoints = new IPEndPoint[65];
        for (int index = 0; index < endpoints.Length; index++)
        {
            endpoints[index] = new IPEndPoint(new IPAddress(new byte[] { 10, 0, 0, (byte)(index + 1) }), 41000);
            // 65 个不同 roomId 才能得到 65 个房间：同 roomId 会聚合成 1 个候选，测不出 64 帧上限。
            transport.EnqueueResponse(
                new TestAdvertisement { RoomName = $"Room-{index:D2}", RoomId = TestAdvertisement.CreateRoomId((byte)(index + 1)) },
                endpoints[index]);
        }

        using LanDiscoveryClient client = DiscoveryTestFixtures.CreateClient(transport, new ManualTimeProvider());
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));

        IReadOnlyList<RoomCandidate> snapshot = await client.RefreshAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5));

        // 第 65 帧被 64 帧上限截断：多收一帧的实现会返回 65 行。
        Assert.Equal(64, snapshot.Count);
        Assert.Equal(endpoints[..64], snapshot.Select(candidate => candidate.EndPoint).ToArray());
        Assert.All(snapshot, candidate => Assert.Single(candidate.EndPoints));
        Assert.Equal("Room-00", snapshot[0].RoomName);
        Assert.Equal("Room-63", snapshot[63].RoomName);
        Assert.DoesNotContain("Room-64", snapshot.Select(candidate => candidate.RoomName));
    }

    [Fact]
    public async Task ReturnsEmptyWhenTransportEndsImmediately()
    {
        using FakeDiscoveryTransport transport = new();
        transport.EnqueueNothing();
        using LanDiscoveryClient client = DiscoveryTestFixtures.CreateClient(transport, new ManualTimeProvider());
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));

        IReadOnlyList<RoomCandidate> snapshot = await client.RefreshAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(snapshot);
        Assert.Empty(client.LastSnapshot);
        Assert.True(transport.SendCount >= 1);
    }
}
