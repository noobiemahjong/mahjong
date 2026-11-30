using Mahjong.Session.Network;
using Mahjong.Tests.Session.Network.Discovery;
using Xunit;

namespace Mahjong.Tests.Session.Reconnect;

/// <summary>
/// 心跳与重连退避（T-3 §2/C10）：5s <c>Ping</c> 节奏、15s 无有效帧判死、有效帧（含 <c>Pong</c>）刷新计时、
/// 半开连接 15s 判死；客户端重连退避 1s→2s→4s→8s（30s 宽限内），取消即停。
/// </summary>
public sealed class HeartbeatTimeoutTests
{
    [Fact]
    public void HeartbeatMonitor_PingsEvery5s_RefreshesOnPong_AndKillsAt15s()
    {
        Assert.Equal(5000, HeartbeatMonitor.PingIntervalMilliseconds);
        Assert.Equal(15000, HeartbeatMonitor.DeadTimeoutMilliseconds);

        ManualTimeProvider clock = new();
        HeartbeatMonitor monitor = new(clock);
        monitor.Register(1);
        long lastFrame = clock.GetTimestamp();

        // 4.9s 不 Ping、不死
        clock.Advance(TimeSpan.FromMilliseconds(4999));
        Assert.Equal(HeartbeatAction.None, monitor.Next(1, lastFrame));

        // 5.0s 触发 Ping
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(HeartbeatAction.Ping, monitor.Next(1, lastFrame));

        // 收到 Pong 刷新 lastFrame
        clock.Advance(TimeSpan.FromSeconds(4));
        lastFrame = clock.GetTimestamp();
        Assert.False(monitor.IsDead(lastFrame));

        // 14.999s 仍存活（半开连接在 15s 前不断）
        clock.Advance(TimeSpan.FromMilliseconds(14999));
        Assert.False(monitor.IsDead(lastFrame));

        // 满 15s 判死（判死优先于 Ping）
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(monitor.IsDead(lastFrame));
        Assert.Equal(HeartbeatAction.Dead, monitor.Next(1, lastFrame));
    }

    [Fact]
    public void ReconnectBackoff_DoublesFrom1sTo8sWithin30s_AndStopsOnCancel()
    {
        ManualTimeProvider clock = new();
        ReconnectBackoff backoff = new(clock);

        Assert.True(backoff.TryNextDelay(out TimeSpan d1));
        Assert.Equal(TimeSpan.FromSeconds(1), d1);
        clock.Advance(d1);

        Assert.True(backoff.TryNextDelay(out TimeSpan d2));
        Assert.Equal(TimeSpan.FromSeconds(2), d2);
        clock.Advance(d2);

        Assert.True(backoff.TryNextDelay(out TimeSpan d3));
        Assert.Equal(TimeSpan.FromSeconds(4), d3);
        clock.Advance(d3);

        Assert.True(backoff.TryNextDelay(out TimeSpan d4));
        Assert.Equal(TimeSpan.FromSeconds(8), d4);
        clock.Advance(d4);

        Assert.True(backoff.TryNextDelay(out TimeSpan d5));
        Assert.Equal(TimeSpan.FromSeconds(8), d5);
        clock.Advance(d5);

        // 累计 23s，仍在 30s 内，继续上限 8s
        Assert.True(backoff.TryNextDelay(out TimeSpan d6));
        Assert.Equal(TimeSpan.FromSeconds(8), d6);
        clock.Advance(d6);

        // 累计 31s >= 30s，停止重试
        Assert.False(backoff.TryNextDelay(out TimeSpan expired));
        Assert.Equal(TimeSpan.Zero, expired);

        // 重置后取消即停
        backoff.Reset();
        backoff.Cancel();
        Assert.True(backoff.IsCancelled);
        Assert.False(backoff.TryNextDelay(out _));
    }
}
