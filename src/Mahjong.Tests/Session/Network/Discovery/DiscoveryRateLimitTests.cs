using System.Net;
using Mahjong.Session.Network.Discovery;
using Xunit;

namespace Mahjong.Tests.Session.Network.Discovery;

/// <summary>
/// 单飞与 500ms 限速：相邻两轮起点间隔不足 500ms、或上一轮尚未结束时，<see cref="LanDiscoveryClient.RefreshAsync"/>
/// 直接返回 <see cref="LanDiscoveryClient.LastSnapshot"/> 且不发送新请求；正好 500ms 放行。
/// 时间只经注入的 <see cref="ManualTimeProvider"/> 前进，不用 sleep。
/// </summary>
public sealed class DiscoveryRateLimitTests
{
    /// <summary>应答来源端点。</summary>
    private static readonly IPEndPoint Source = new(IPAddress.Parse("127.0.0.1"), 41000);

    [Fact]
    public async Task RateLimitsRounds()
    {
        ManualTimeProvider timeProvider = new();
        using FakeDiscoveryTransport transport = new();
        transport.EnqueueResponse(new TestAdvertisement { RoomName = "Round One" }, Source);
        using LanDiscoveryClient client = DiscoveryTestFixtures.CreateClient(transport, timeProvider);
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));

        IReadOnlyList<RoomCandidate> first = await client.RefreshAsync(cts.Token);
        Assert.Equal("Round One", Assert.Single(first).RoomName);
        Assert.Single(first[0].EndPoints);
        Assert.Equal(first[0].EndPoints[0], first[0].EndPoint);
        int sendsAfterFirstRound = transport.SendCount;
        Assert.True(sendsAfterFirstRound >= 1);

        // 499ms：直接返回上一轮快照，不发请求、也不消耗队列里的下一帧。
        timeProvider.Advance(TimeSpan.FromMilliseconds(499));
        transport.EnqueueResponse(new TestAdvertisement { RoomName = "Round Two" }, Source);
        IReadOnlyList<RoomCandidate> tooSoon = await client.RefreshAsync(cts.Token);
        Assert.Same(first, tooSoon);
        Assert.Equal(sendsAfterFirstRound, transport.SendCount);

        // 正好 500ms：边界放行，开新一轮并取到第二帧。
        timeProvider.Advance(TimeSpan.FromMilliseconds(1));
        IReadOnlyList<RoomCandidate> atBoundary = await client.RefreshAsync(cts.Token);
        Assert.NotSame(first, atBoundary);
        Assert.Equal("Round Two", Assert.Single(atBoundary).RoomName);
        Assert.True(transport.SendCount > sendsAfterFirstRound);
    }

    [Fact]
    public async Task ReentrantRefreshReturnsSnapshotWithoutSending()
    {
        ManualTimeProvider timeProvider = new();
        using SilentDiscoveryTransport transport = new();
        using LanDiscoveryClient client = DiscoveryTestFixtures.CreateClient(transport, timeProvider);
        using CancellationTokenSource roundToken = new();

        Task<IReadOnlyList<RoomCandidate>> running = client.RefreshAsync(roundToken.Token);
        await transport.FirstSend.WaitAsync(TimeSpan.FromSeconds(5));
        int sendsWhileRunning = transport.SendCount;
        Assert.True(sendsWhileRunning >= 1);

        // 手动时钟已推过 500ms：此时还能挡住第二次调用的只剩「上一轮未结束」这一条。
        timeProvider.Advance(TimeSpan.FromMilliseconds(600));
        IReadOnlyList<RoomCandidate> reentrant = await client.RefreshAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(reentrant);
        Assert.Same(client.LastSnapshot, reentrant);
        Assert.Equal(sendsWhileRunning, transport.SendCount);

        roundToken.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }
}
