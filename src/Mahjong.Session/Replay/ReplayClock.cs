namespace Mahjong.Session.Replay;

/// <summary>
/// 回放时钟：按 tickRate × Speed 的帧率累计 delta，每满一帧返回一步；单次推进最多
/// <see cref="MaxStepsPerFrame"/> 步、超出部分丢弃累计。不持有帧数据、不认识 <see cref="ReplaySource"/>、不引 Godot。
/// 末帧语义由宿主处理：本类型不知道帧总数，只提供 <see cref="MoveTo"/>。
/// </summary>
public sealed class ReplayClock
{
    /// <summary>单次 <see cref="Advance"/> 允许推进的帧数上限；超出部分丢弃累计，避免卡顿后追帧雪崩。</summary>
    public const int MaxStepsPerFrame = 5;

    /// <summary>倍速白名单：只接受 0.5、1、2、4、8，其余取值不改变速度。</summary>
    private static readonly double[] AllowedSpeeds = [0.5, 1.0, 2.0, 4.0, 8.0];

    private double _accumulator;

    /// <summary>创建时钟。</summary>
    /// <param name="tickRate">每秒逻辑帧数，必须为正。</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="tickRate"/> 不大于 0。</exception>
    public ReplayClock(int tickRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tickRate);
        TickRate = tickRate;
        Speed = 1.0;
    }

    /// <summary>每秒逻辑帧数，构造后不变。</summary>
    public int TickRate { get; }

    /// <summary>当前帧序号，0 基；只由 <see cref="Advance"/> 与 <see cref="MoveTo"/> 改变。</summary>
    public int FrameIndex { get; private set; }

    /// <summary>倍速，默认 1.0；只由 <see cref="SetSpeed"/> 在白名单内改变。</summary>
    public double Speed { get; private set; }

    /// <summary>是否在播放，默认 false；暂停时 <see cref="Advance"/> 不累计。</summary>
    public bool IsPlaying { get; private set; }

    /// <summary>开始播放；已播放时是无效操作。</summary>
    public void Play() => IsPlaying = true;

    /// <summary>暂停；已暂停时是无效操作。</summary>
    public void Pause() => IsPlaying = false;

    /// <summary>在播放与暂停之间切换。</summary>
    public void Toggle() => IsPlaying = !IsPlaying;

    /// <summary>设置倍速；不在白名单内时返回 false 且不改变 <see cref="Speed"/>。</summary>
    /// <param name="speed">目标倍速，白名单为 0.5、1、2、4、8。</param>
    /// <returns>接受该取值时为 true；否则 false。</returns>
    public bool SetSpeed(double speed)
    {
        int index = Array.IndexOf(AllowedSpeeds, speed);
        if (index < 0)
        {
            return false;
        }

        Speed = AllowedSpeeds[index];
        return true;
    }

    /// <summary>
    /// 按 delta 推进：帧率 = <see cref="TickRate"/> × <see cref="Speed"/>，每满一帧计一步；
    /// 单次至多 <see cref="MaxStepsPerFrame"/> 步，达到上限时丢弃累计。暂停时不累计、返回 0。
    /// </summary>
    /// <param name="deltaSeconds">距上次推进的秒数，不能为负。</param>
    /// <returns>本次推进的帧数，范围 0 至 <see cref="MaxStepsPerFrame"/>。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="deltaSeconds"/> 为负。</exception>
    public int Advance(double deltaSeconds)
    {
        if (deltaSeconds < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds), deltaSeconds, "推进时长不能为负。");
        }

        if (!IsPlaying)
        {
            return 0;
        }

        double frameDuration = 1.0 / (TickRate * Speed);
        if (deltaSeconds > 0)
        {
            _accumulator += deltaSeconds;
        }

        int steps = 0;
        while (steps < MaxStepsPerFrame && _accumulator >= frameDuration)
        {
            _accumulator -= frameDuration;
            steps++;
        }

        if (steps == MaxStepsPerFrame)
        {
            _accumulator = 0;
        }

        FrameIndex += steps;
        return steps;
    }

    /// <summary>把帧序号移到位并清空累计；负值夹到 0。</summary>
    /// <param name="frameIndex">目标帧序号。</param>
    public void MoveTo(int frameIndex)
    {
        FrameIndex = frameIndex < 0 ? 0 : frameIndex;
        _accumulator = 0;
    }
}
