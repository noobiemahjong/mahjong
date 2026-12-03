namespace Mahjong.Session.Sync;

/// <summary>
/// 通用非阻塞追帧驱动器（D25）：供回放拖动/选局与局域网断线重连/中途观战共用。
/// 追帧开始时将 <see cref="DetachablePresentationSink"/> 置为 <see cref="UiAttachMode.Detached"/>，
/// 在单帧有界步数预算内循环驱动镜像 <see cref="IsomorphicGameSession.Step"/> 消化历史流，
/// 直至到达目标 tick、队列排空或终局，再切回 <see cref="UiAttachMode.Attached"/> 并触发一次恢复回调。
/// 追帧期间零表现回调、零本地超时、零线程阻塞。
/// </summary>
public sealed class MirrorCatchupRunner
{
    /// <summary>默认单帧最大逻辑步数预算。</summary>
    public const int DefaultMaxStepsPerFrame = 256;

    private readonly IsomorphicGameSession _session;
    private readonly MirrorSyncChannel _channel;
    private readonly DetachablePresentationSink _presentation;
    private readonly int _maxStepsPerFrame;
    private long? _targetAuthorityTick;
    private bool _active;

    /// <summary>构造镜像追帧驱动器。</summary>
    /// <param name="session">镜像模式同构会话（<see cref="IsomorphicGameSession.IsAuthority"/> 必须为 <c>false</c>）。</param>
    /// <param name="channel">与 <paramref name="session"/> 绑定的镜像同步通道。</param>
    /// <param name="presentation">挂接在 <paramref name="session"/> 上的可静默表现接收器。</param>
    /// <param name="maxStepsPerFrame">单帧允许推进的最大逻辑步数预算，至少为 1。</param>
    /// <exception cref="ArgumentNullException">任一必需参数为 null。</exception>
    /// <exception cref="ArgumentException"><paramref name="session"/> 不是镜像模式，或通道实例不匹配。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxStepsPerFrame"/> 小于 1。</exception>
    public MirrorCatchupRunner(
        IsomorphicGameSession session,
        MirrorSyncChannel channel,
        DetachablePresentationSink presentation,
        int maxStepsPerFrame = DefaultMaxStepsPerFrame)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(presentation);
        if (session.IsAuthority)
        {
            throw new ArgumentException("MirrorCatchupRunner 只能驱动镜像模式会话。", nameof(session));
        }

        if (!ReferenceEquals(session.Channel, channel))
        {
            throw new ArgumentException("传入的 MirrorSyncChannel 必须与会话绑定的通道为同一实例。", nameof(channel));
        }

        if (maxStepsPerFrame < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxStepsPerFrame), maxStepsPerFrame, "每帧步数预算至少为 1。");
        }

        _session = session;
        _channel = channel;
        _presentation = presentation;
        _maxStepsPerFrame = maxStepsPerFrame;
    }

    /// <summary>当前是否处于追帧过程中。</summary>
    public bool IsCatchingUp => _active;

    /// <summary>单帧最大逻辑步数预算。</summary>
    public int MaxStepsPerFrame => _maxStepsPerFrame;

    /// <summary>
    /// 启动追帧会话：将表现层置为 <see cref="UiAttachMode.Detached"/>；
    /// 随后每帧调用 <see cref="StepFrame"/> 推进直至返回 <c>true</c>。
    /// </summary>
    /// <param name="targetAuthorityTick">
    /// 可选目标权威 tick；达到或超过该 tick 时停止追帧。<c>null</c> 表示消化至同步队列排空或终局。
    /// </param>
    public void Begin(long? targetAuthorityTick = null)
    {
        if (targetAuthorityTick is long tick && tick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(targetAuthorityTick), tick, "目标 tick 不能为负。");
        }

        _targetAuthorityTick = targetAuthorityTick;
        _active = true;
        _presentation.ApplyUiAttachMode(UiAttachMode.Detached);
    }

    /// <summary>
    /// 在单帧有界步数预算内推进镜像追帧。
    /// 当目标 tick 已到达、队列已排空、本步未消费任何记录（等待更多数据）或会话终局时，
    /// 自动切回 <see cref="UiAttachMode.Attached"/> 并返回 <c>true</c>；
    /// 若本帧预算耗尽且仍有待消化记录，则保持 <see cref="UiAttachMode.Detached"/> 并返回 <c>false</c>。
    /// </summary>
    /// <param name="stepsExecuted">输出本帧实际执行的 <see cref="IsomorphicGameSession.Step"/> 次数。</param>
    /// <returns>追帧已完成返回 <c>true</c>；需下一帧继续返回 <c>false</c>。</returns>
    public bool StepFrame(out int stepsExecuted)
    {
        stepsExecuted = 0;
        if (!_active)
        {
            return true;
        }

        if (HasReachedStopCondition())
        {
            CompleteCatchup();
            return true;
        }

        for (int step = 0; step < _maxStepsPerFrame; step++)
        {
            int pendingRecordsBefore = _channel.PendingCount;
            int pendingControlsBefore = _channel.PendingSeatControlCount;
            long appliedBefore = _channel.LastAppliedSeq;

            _session.Step(_session.Tick + 1);
            stepsExecuted++;

            if (HasReachedStopCondition())
            {
                CompleteCatchup();
                return true;
            }

            // 若本步未推进任何逻辑记录也未排空控制帧，说明当前阻塞在缺失记录上，立即结束本轮追帧。
            bool progressed = _channel.LastAppliedSeq != appliedBefore
                || _channel.PendingCount != pendingRecordsBefore
                || _channel.PendingSeatControlCount != pendingControlsBefore;
            if (!progressed)
            {
                CompleteCatchup();
                return true;
            }
        }

        // 本帧预算耗尽但仍有待消化记录，保持静默态等待下一帧继续。
        return false;
    }

    /// <summary>
    /// 同步一次性追帧至完成（用于回放选局/拖动或单测全量重放）：
    /// 内部仍保持 <see cref="UiAttachMode.Detached"/> 至完成后切回 <see cref="UiAttachMode.Attached"/>，
    /// 并以 <paramref name="maxTotalSteps"/> 防止损坏流导致死循环。
    /// </summary>
    /// <param name="targetAuthorityTick">可选目标权威 tick；<c>null</c> 表示消化至队列排空或终局。</param>
    /// <param name="maxTotalSteps">总步数安全上限，至少为 1。</param>
    /// <returns>累计执行的逻辑步数。</returns>
    public int RunToCompletion(long? targetAuthorityTick = null, int maxTotalSteps = 1_000_000)
    {
        if (maxTotalSteps < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxTotalSteps), maxTotalSteps, "总步数上限至少为 1。");
        }

        Begin(targetAuthorityTick);
        int totalSteps = 0;
        try
        {
            while (totalSteps < maxTotalSteps)
            {
                bool done = StepFrame(out int frameSteps);
                totalSteps += frameSteps;
                if (done)
                {
                    return totalSteps;
                }
            }

            throw new InvalidOperationException($"镜像追帧超过最大步数上限 {maxTotalSteps} 仍未收敛。");
        }
        finally
        {
            if (_active)
            {
                CompleteCatchup();
            }
        }
    }

    private bool HasReachedStopCondition()
    {
        if (_session.IsGameOver)
        {
            return true;
        }

        if (_targetAuthorityTick is long target && _channel.CurrentAuthorityTick >= target)
        {
            return true;
        }

        return _channel.PendingCount == 0 && _channel.PendingSeatControlCount == 0;
    }

    private void CompleteCatchup()
    {
        _active = false;
        _targetAuthorityTick = null;
        _presentation.ApplyUiAttachMode(UiAttachMode.Attached);
    }
}
