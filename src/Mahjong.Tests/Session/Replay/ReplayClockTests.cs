using Mahjong.Session.Replay;
using Xunit;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// <see cref="ReplayClock"/> 的推进语义：帧率 = TickRate × Speed、累加满一帧计一步、
/// 单帧至多 5 步且溢出清零、暂停不累计、倍速只认白名单。
/// 期望值全部手算（取 2Hz、0.5S 等二进制精确时长），不由被测实现生成。
/// </summary>
public sealed class ReplayClockTests
{
    [Fact]
    public void Constructor_RejectsNonPositiveTickRate()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReplayClock(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReplayClock(-10));
    }

    [Fact]
    public void NewClock_StartsPausedAtFrameZeroWithNormalSpeed()
    {
        ReplayClock clock = new(10);

        Assert.Equal(10, clock.TickRate);
        Assert.Equal(0, clock.FrameIndex);
        Assert.Equal(1.0, clock.Speed);
        Assert.False(clock.IsPlaying);
    }

    [Fact]
    public void Advance_AccumulatesWholeFramesAtTickRate()
    {
        ReplayClock clock = new(2);
        clock.Play();

        // 2Hz：一帧 0.5s；1.5s → 3 帧，0.4s 不满一帧，再 0.1s 凑满第 4 帧。
        Assert.Equal(3, clock.Advance(1.5));
        Assert.Equal(3, clock.FrameIndex);

        Assert.Equal(0, clock.Advance(0.4));
        Assert.Equal(3, clock.FrameIndex);

        Assert.Equal(1, clock.Advance(0.1));
        Assert.Equal(4, clock.FrameIndex);
    }

    [Fact]
    public void Advance_IsNoOpWhilePaused()
    {
        ReplayClock clock = new(2);

        // 暂停中喂 10s（在 2Hz 下够 20 帧）：不累计、不推进。
        Assert.Equal(0, clock.Advance(10.0));
        Assert.Equal(0, clock.FrameIndex);

        clock.Play();

        // 恢复后先喂不足一帧的 0.4s：若暂停期间的 10s 被累计，这里会一次跳满上限 5 帧。
        Assert.Equal(0, clock.Advance(0.4));
        Assert.Equal(0, clock.FrameIndex);

        // 再补 0.1s 凑满一帧（2Hz 一帧 0.5s）：只前进 1 帧，恢复后不补帧。
        Assert.Equal(1, clock.Advance(0.1));
        Assert.Equal(1, clock.FrameIndex);

        // 播放中再暂停并喂 10s：同样不累计，恢复后也不补帧。
        clock.Pause();
        Assert.Equal(0, clock.Advance(10.0));
        Assert.Equal(1, clock.FrameIndex);

        clock.Play();
        Assert.Equal(0, clock.Advance(0.4));
        Assert.Equal(1, clock.FrameIndex);
        Assert.Equal(1, clock.Advance(0.1));
        Assert.Equal(2, clock.FrameIndex);
    }

    [Fact]
    public void Advance_ScalesFrameRateBySpeed()
    {
        ReplayClock clock = new(2);
        clock.Play();

        // 2Hz × 2 = 4 帧/秒：1.0s → 4 帧。
        Assert.True(clock.SetSpeed(2));
        Assert.Equal(4, clock.Advance(1.0));
        Assert.Equal(4, clock.FrameIndex);

        // 2Hz × 0.5 = 1 帧/秒：2.0s → 2 帧。
        Assert.True(clock.SetSpeed(0.5));
        Assert.Equal(2, clock.Advance(2.0));
        Assert.Equal(6, clock.FrameIndex);
    }

    [Fact]
    public void SetSpeed_OnlyAcceptsWhitelistedValues()
    {
        ReplayClock clock = new(10);

        foreach (double speed in new[] { 0.5, 1.0, 2.0, 4.0, 8.0 })
        {
            Assert.True(clock.SetSpeed(speed));
            Assert.Equal(speed, clock.Speed);
        }

        foreach (double speed in new[] { 0.0, 3.0, 0.25, 16.0, -1.0 })
        {
            Assert.False(clock.SetSpeed(speed));
            Assert.Equal(8.0, clock.Speed);
        }
    }

    [Fact]
    public void Advance_CapsAtFiveStepsAndDropsRemainder()
    {
        ReplayClock clock = new(2);
        clock.Play();

        // 10s 在 2Hz 下够 20 帧，单次上限 5 帧。
        Assert.Equal(5, clock.Advance(10.0));
        Assert.Equal(5, clock.FrameIndex);

        // 上限后累计清零：0.1s 不满半帧，不再出步；若残留 7.5s，会再满 5 步。
        Assert.Equal(0, clock.Advance(0.1));
        Assert.Equal(5, clock.FrameIndex);
    }

    [Fact]
    public void MoveTo_ClampsNegativeAndDropsAccumulatedTime()
    {
        ReplayClock clock = new(2);
        clock.Play();
        Assert.Equal(0, clock.Advance(0.4));

        clock.MoveTo(-5);
        Assert.Equal(0, clock.FrameIndex);

        // 累计已清：0.1s 不满半帧；若未清，0.4 + 0.1 会凑满一帧。
        Assert.Equal(0, clock.Advance(0.1));
        Assert.Equal(0, clock.FrameIndex);

        clock.MoveTo(3);
        Assert.Equal(3, clock.FrameIndex);
        Assert.Equal(2, clock.Advance(1.0));
        Assert.Equal(5, clock.FrameIndex);
    }

    [Fact]
    public void PlayPauseToggle_ChangeIsPlaying()
    {
        ReplayClock clock = new(10);

        clock.Play();
        clock.Play();
        Assert.True(clock.IsPlaying);

        clock.Pause();
        clock.Pause();
        Assert.False(clock.IsPlaying);

        clock.Toggle();
        Assert.True(clock.IsPlaying);

        clock.Toggle();
        Assert.False(clock.IsPlaying);
    }

    [Fact]
    public void Advance_RejectsNegativeDelta()
    {
        ReplayClock clock = new(10);
        clock.Play();

        Assert.Throws<ArgumentOutOfRangeException>(() => clock.Advance(-0.1));
        Assert.Equal(0, clock.FrameIndex);
    }

    [Fact]
    public void SetSpeed_AppliesWhilePaused()
    {
        ReplayClock clock = new(2);
        clock.Pause();

        Assert.True(clock.SetSpeed(4));
        Assert.Equal(4.0, clock.Speed);
        Assert.False(clock.IsPlaying);

        clock.Play();

        // 2Hz × 4 = 8 帧/秒：0.5s → 4 帧。
        Assert.Equal(4, clock.Advance(0.5));
        Assert.Equal(4, clock.FrameIndex);
    }
}
