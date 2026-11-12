namespace Mahjong.Session.Network;

/// <summary>心跳动作：无动作、发 Ping 或判死。</summary>
internal enum HeartbeatAction : byte
{
    /// <summary>未到 Ping 间隔且未判死。</summary>
    None = 0,

    /// <summary>距上次 Ping 已满 5s：客户端发 Ping（protocol §3 的心跳方向是 C→S）。</summary>
    Ping = 1,

    /// <summary>距最近一个有效帧已满 15s：判死、断开。</summary>
    Dead = 2,
}

/// <summary>
/// 心跳监视（protocol §3、S7、CR-M2T2-02）：<see cref="PingIntervalMilliseconds"/> 间隔产 Ping，
/// <see cref="DeadTimeoutMilliseconds"/> 无有效帧判死，判死优先于 Ping。时间只取注入的 <see cref="TimeProvider"/>，
/// 每条连接的状态按连接号登记，只在宿主 Pump 线程读写。
/// 「有效帧」由调用方按解码成功且 type 已定义的时间戳（<c>LastFrameTimestamp</c>）传入。
/// </summary>
internal sealed class HeartbeatMonitor
{
    /// <summary>Ping 间隔毫秒（protocol §3：客户端每 5s 一次）。</summary>
    internal const int PingIntervalMilliseconds = 5000;

    /// <summary>无有效帧判死毫秒（protocol §3：任一侧 15s）。</summary>
    internal const int DeadTimeoutMilliseconds = 15000;

    private readonly TimeProvider _clock;
    private readonly Dictionary<long, long> _lastPing = [];

    /// <summary>创建监视器。</summary>
    /// <param name="clock">时间源；只供心跳判定（D-M2-03）。</param>
    /// <exception cref="ArgumentNullException"><paramref name="clock"/> 为 null。</exception>
    internal HeartbeatMonitor(TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
    }

    /// <summary>已登记连接数；连接关闭后经 <see cref="Forget"/> 移除。</summary>
    internal int RegistrationCount => _lastPing.Count;

    /// <summary>登记一条连接，Ping 计时从当前时刻起算（首拍不会立刻 Ping）。</summary>
    /// <param name="connectionId">宿主连接号。</param>
    internal void Register(long connectionId) => _lastPing[connectionId] = _clock.GetTimestamp();

    /// <summary>移除一条连接的计时状态；未登记时是 no-op。</summary>
    /// <param name="connectionId">宿主连接号。</param>
    internal void Forget(long connectionId) => _lastPing.Remove(connectionId);

    /// <summary>距最近一个有效帧是否已满 <see cref="DeadTimeoutMilliseconds"/>；以 15s 为含边界。</summary>
    /// <param name="lastFrameTimestamp">最近一个有效帧的时间戳。</param>
    /// <returns>已超时返回 true。</returns>
    internal bool IsDead(long lastFrameTimestamp) =>
        ElapsedMilliseconds(lastFrameTimestamp, _clock.GetTimestamp(), _clock.TimestampFrequency) >= DeadTimeoutMilliseconds;

    /// <summary>
    /// 取本拍动作：先判死，再按 Ping 间隔判定；返回 <see cref="HeartbeatAction.Ping"/> 时已把本次 Ping
    /// 记入计时，下一次 Ping 从此刻起算。
    /// </summary>
    /// <param name="connectionId">宿主连接号；未登记时按当前时刻登记。</param>
    /// <param name="lastFrameTimestamp">最近一个有效帧的时间戳。</param>
    /// <returns>本拍动作。</returns>
    internal HeartbeatAction Next(long connectionId, long lastFrameTimestamp)
    {
        long now = _clock.GetTimestamp();
        if (ElapsedMilliseconds(lastFrameTimestamp, now, _clock.TimestampFrequency) >= DeadTimeoutMilliseconds)
        {
            return HeartbeatAction.Dead;
        }

        if (!_lastPing.TryGetValue(connectionId, out long lastPing))
        {
            _lastPing[connectionId] = now;
            return HeartbeatAction.None;
        }

        if (ElapsedMilliseconds(lastPing, now, _clock.TimestampFrequency) < PingIntervalMilliseconds)
        {
            return HeartbeatAction.None;
        }

        _lastPing[connectionId] = now;
        return HeartbeatAction.Ping;
    }

    /// <summary>两个时间戳之间的毫秒数；整数运算，不读墙钟。</summary>
    private static long ElapsedMilliseconds(long sinceTimestamp, long nowTimestamp, long frequency)
    {
        if (frequency <= 0)
        {
            return 0;
        }

        long ticks = nowTimestamp - sinceTimestamp;
        return ticks <= 0 ? 0 : ticks * 1000 / frequency;
    }
}
