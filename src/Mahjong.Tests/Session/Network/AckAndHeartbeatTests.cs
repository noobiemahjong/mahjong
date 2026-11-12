using Mahjong.Session.Network;
using Mahjong.Tests.Session.Network.Discovery;
using Xunit;

namespace Mahjong.Tests.Session.Network;

/// <summary>
/// Ack 与心跳（A11/C12、protocol §3、S7）：<c>lastAckSeq</c> 单调不减、越界与负 ack 断开且不夹取、
/// 5s Ping 与 15s 判死（含边界与判死优先）。时间用 <see cref="ManualTimeProvider"/> 手动推进，不 sleep。
/// </summary>
public sealed class AckAndHeartbeatTests
{
    [Fact]
    public void AckInRange_AdvancesLastAckMonotonically()
    {
        Assert.Equal(AckDecision.Update, AckRules.Evaluate(5, 10, 0, out long first));
        Assert.Equal(5, first);

        Assert.Equal(AckDecision.Ignore, AckRules.Evaluate(3, 10, 5, out long older));
        Assert.Equal(5, older);

        Assert.Equal(AckDecision.Ignore, AckRules.Evaluate(5, 10, 5, out long same));
        Assert.Equal(5, same);

        Assert.Equal(AckDecision.Update, AckRules.Evaluate(10, 10, 5, out long upper));
        Assert.Equal(10, upper);
    }

    [Fact]
    public void AckBeyondLastSeq_ClosesWithoutClamping()
    {
        Assert.Equal(AckDecision.Close, AckRules.Evaluate(11, 10, 5, out long lastAckSeq));
        Assert.Equal(5, lastAckSeq);
    }

    [Fact]
    public void NegativeAck_ClosesWithoutClamping()
    {
        Assert.Equal(AckDecision.Close, AckRules.Evaluate(-1, 10, 5, out long lastAckSeq));
        Assert.Equal(5, lastAckSeq);
    }

    [Fact]
    public void HeartbeatPingsEveryFiveSeconds()
    {
        ManualTimeProvider clock = new();
        HeartbeatMonitor monitor = new(clock);
        monitor.Register(1);
        long lastFrame = clock.GetTimestamp();

        clock.Advance(TimeSpan.FromMilliseconds(HeartbeatMonitor.PingIntervalMilliseconds - 1));
        Assert.Equal(HeartbeatAction.None, monitor.Next(1, lastFrame));

        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(HeartbeatAction.Ping, monitor.Next(1, lastFrame));

        clock.Advance(TimeSpan.FromMilliseconds(HeartbeatMonitor.PingIntervalMilliseconds - 1));
        Assert.Equal(HeartbeatAction.None, monitor.Next(1, lastFrame));

        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(HeartbeatAction.Ping, monitor.Next(1, lastFrame));
    }

    [Fact]
    public void HeartbeatDeclaresDeadAfterFifteenSecondsWithoutValidFrame()
    {
        ManualTimeProvider clock = new();
        HeartbeatMonitor monitor = new(clock);
        monitor.Register(1);
        long lastFrame = clock.GetTimestamp();

        clock.Advance(TimeSpan.FromMilliseconds(HeartbeatMonitor.DeadTimeoutMilliseconds - 1));
        Assert.False(monitor.IsDead(lastFrame));

        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(monitor.IsDead(lastFrame));
        // 判死优先于同拍的 Ping。
        Assert.Equal(HeartbeatAction.Dead, monitor.Next(1, lastFrame));

        // 新的有效帧刷新后复活。
        lastFrame = clock.GetTimestamp();
        Assert.False(monitor.IsDead(lastFrame));
    }

    [Fact]
    public void HeartbeatTracksEachConnectionIndependently()
    {
        ManualTimeProvider clock = new();
        HeartbeatMonitor monitor = new(clock);
        monitor.Register(1);
        clock.Advance(TimeSpan.FromSeconds(5));
        monitor.Register(2);

        Assert.Equal(HeartbeatAction.Ping, monitor.Next(1, clock.GetTimestamp()));
        Assert.Equal(HeartbeatAction.None, monitor.Next(2, clock.GetTimestamp()));
        Assert.Equal(2, monitor.RegistrationCount);

        monitor.Forget(1);
        Assert.Equal(1, monitor.RegistrationCount);
        Assert.Equal(HeartbeatAction.None, monitor.Next(1, clock.GetTimestamp()));
    }
}
