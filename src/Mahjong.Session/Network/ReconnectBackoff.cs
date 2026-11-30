namespace Mahjong.Session.Network;

/// <summary>
/// 客户端重连退避调度（T-3 §2）：退避从 1s 起逐次翻倍、上限 8s，在 30s 宽限窗口内允许重试；
/// 取消或回大厅即停，退避不改服务端宽限时长。时间取注入的 <see cref="TimeProvider"/>，无 sleep。
/// </summary>
public sealed class ReconnectBackoff
{
    /// <summary>首次重试退避（1s）。</summary>
    public static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(1);

    /// <summary>退避上限（8s）。</summary>
    public static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(8);

    /// <summary>默认宽限窗口（30s）。</summary>
    public static readonly TimeSpan DefaultGraceWindow = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _clock;
    private readonly TimeSpan _graceWindow;
    private long _startedTimestamp;
    private TimeSpan _nextDelay = InitialDelay;
    private bool _started;
    private bool _cancelled;

    /// <summary>创建退避调度器。</summary>
    /// <param name="clock">时间源；默认 <see cref="TimeProvider.System"/>。</param>
    /// <param name="graceWindow">允许重试的总窗口；默认 30s。</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="graceWindow"/> 不大于 0。</exception>
    public ReconnectBackoff(TimeProvider? clock = null, TimeSpan? graceWindow = null)
    {
        _clock = clock ?? TimeProvider.System;
        TimeSpan window = graceWindow ?? DefaultGraceWindow;
        if (window <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(graceWindow), window, "宽限窗口必须大于 0。");
        }

        _graceWindow = window;
    }

    /// <summary>是否已取消（用户取消或回大厅）。</summary>
    public bool IsCancelled => _cancelled;

    /// <summary>取消后续重试（回大厅或重连成功时调用）。</summary>
    public void Cancel() => _cancelled = true;

    /// <summary>重置退避状态（新一次断线时调用）。</summary>
    public void Reset()
    {
        _started = false;
        _cancelled = false;
        _startedTimestamp = 0;
        _nextDelay = InitialDelay;
    }

    /// <summary>
    /// 取下一次重试前的等待时长；超过宽限窗口或已取消时返回 false。
    /// 首次调用启动窗口计时；返回值依次为 1s → 2s → 4s → 8s → 8s…（不超过剩余宽限）。
    /// </summary>
    /// <param name="delay">本次应等待的退避时长；返回 false 时为 <see cref="TimeSpan.Zero"/>。</param>
    /// <returns>仍在宽限窗口内且未取消返回 true。</returns>
    public bool TryNextDelay(out TimeSpan delay)
    {
        if (_cancelled)
        {
            delay = TimeSpan.Zero;
            return false;
        }

        long now = _clock.GetTimestamp();
        if (!_started)
        {
            _started = true;
            _startedTimestamp = now;
        }

        TimeSpan elapsed = _clock.GetElapsedTime(_startedTimestamp, now);
        if (elapsed >= _graceWindow)
        {
            delay = TimeSpan.Zero;
            return false;
        }

        delay = _nextDelay;
        TimeSpan doubled = TimeSpan.FromTicks(_nextDelay.Ticks * 2);
        _nextDelay = doubled > MaxDelay ? MaxDelay : doubled;
        return true;
    }
}
