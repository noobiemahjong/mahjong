using Mahjong.Core.Rules;

namespace Mahjong.Session.Sync;

/// <summary>
/// 成对统一签名的非阻塞同步通道：将权威/镜像模式分支完全下沉进通道实现，使流程业务体逐行同构。
/// 通道及逻辑层零本地时钟依赖、零线程阻塞。
/// </summary>
public interface ISyncChannel
{
    /// <summary>当前通道是否处于权威端模式。</summary>
    bool IsAuthority { get; }

    /// <summary>最近一次发布或消费的权威逻辑 tick。</summary>
    long CurrentAuthorityTick { get; }

    /// <summary>
    /// 同步标量：权威端发布 <paramref name="authorityValue"/> 并返回 <c>true</c> 与真值；
    /// 镜像端非阻塞消费（队列为空返回 <c>false</c> 让协程 <c>WaitUntil</c>，队头不匹配立即抛 <see cref="SyncStreamMismatchException"/>）。
    /// </summary>
    bool TrySyncValue(SyncTag tag, long authorityValue, out long value);

    /// <summary>
    /// 同步物理牌揭示：权威端按可见性发布 <paramref name="authorityTile"/> 并返回真牌；
    /// 镜像端若该私有揭示对本视角不可见则直接返回 <c>true</c> 与 <see cref="Tile.Unknown"/>，
    /// 可见但未到达返回 <c>false</c>，队头不匹配立即抛 <see cref="SyncStreamMismatchException"/>。
    /// </summary>
    /// <param name="zone">目标牌区。</param>
    /// <param name="seat">目标座位 0–3 或 <see cref="ZoneId.PublicSeat"/>。</param>
    /// <param name="slot">牌区槽位（插入序）。</param>
    /// <param name="authorityTile">权威端物理牌；镜像端忽略此入参。</param>
    /// <param name="reason">揭示原因。</param>
    /// <param name="privateViewerSeat">私有揭示的唯一可见座位 0–3；<c>null</c> 表示全员公开揭示。</param>
    /// <param name="resolvedTile">本视角解析出的物理牌（不可见时为 <see cref="Tile.Unknown"/>）。</param>
    bool TrySyncReveal(
        ZoneKind zone,
        byte seat,
        int slot,
        Tile authorityTile,
        RevealReason reason,
        byte? privateViewerSeat,
        out Tile resolvedTile);

    /// <summary>
    /// 同步槽位由流承载的公开物理牌揭示（如碰/明杠/暗杠副露材料）：
    /// 权威端发布 <paramref name="authoritySlot"/> 与 <paramref name="authorityTile"/> 至全部六条流并返回真值；
    /// 镜像端严格校验队头 <c>Kind == CardReveal &amp;&amp; Zone == zone &amp;&amp; Seat == seat &amp;&amp; Reason == reason</c>，
    /// 消费后带出流内槽位 <paramref name="resolvedSlot"/> 与真牌 <paramref name="resolvedTile"/>（未到达返回 <c>false</c>，不符抛 <see cref="SyncStreamMismatchException"/>）。
    /// </summary>
    bool TrySyncRevealWithSlot(
        ZoneKind zone,
        byte seat,
        int authoritySlot,
        Tile authorityTile,
        RevealReason reason,
        out int resolvedSlot,
        out Tile resolvedTile);

    /// <summary>
    /// 同步决策点权威裁决：权威端发布 <paramref name="authorityAnswer"/> 并返回 <c>true</c>；
    /// 镜像端非阻塞消费匹配 <paramref name="decisionId"/> 的权威答案，未到达返回 <c>false</c>，不匹配抛 <see cref="SyncStreamMismatchException"/>。
    /// </summary>
    bool TrySyncAnswer(long decisionId, in ActionAnswerPayload? authorityAnswer, out ActionAnswerPayload resolvedAnswer);

    /// <summary>发布座位状态变化（权威端写入六条流，镜像端无副作用）。</summary>
    void PublishSeatState(byte seat, SeatState state);

    /// <summary>非阻塞取出一条座位控制记录（托管状态或追帧静默开关）。</summary>
    bool TryDequeueSeatControl(out SeatControlPayload control);
}

/// <summary>
/// 镜像同步通道扩展契约：暴露视角、连续序号进度与待消费队列计数，供 <see cref="MirrorCatchupRunner"/>
/// 与 <see cref="IsomorphicSessionFactory.CreateMirror"/> 统一驱动内存镜像与网络镜像通道。
/// </summary>
public interface IMirrorSyncChannel : ISyncChannel
{
    /// <summary>本镜像的观察视角。</summary>
    SyncStreamViewer Viewer { get; }

    /// <summary>最近入队的流序号（0 表示尚未入队任何带序号记录）。</summary>
    long LastEnqueuedSeq { get; }

    /// <summary>最近消费的流序号。</summary>
    long LastAppliedSeq { get; }

    /// <summary>队列中待消费的逻辑同步记录数（不含 <see cref="SyncKind.SeatControl"/>）。</summary>
    int PendingCount { get; }

    /// <summary>队列中待取出的座位控制记录数。</summary>
    int PendingSeatControlCount { get; }
}

/// <summary>
/// 表现层专用的倒计时估时器：基于最近批次头部的 <see cref="LastBatchAuthorityTick"/> 与外部传入的本地单调时钟增量计算估计 tick。
/// 公式：<c>EstimatedTick = LastBatchAuthorityTick + (NowMono - LastBatchMono) * TickRate</c>。
/// 本类型与 <see cref="ISyncChannel"/> 均不读取任何系统时钟，完全隔离逻辑层与本地时间。
/// </summary>
public sealed class PresentationCountdownEstimator
{
    /// <summary>构造表现层倒计时估时器。</summary>
    /// <param name="tickRate">每秒逻辑 tick 数，必须大于 0。</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="tickRate"/> 小于 1。</exception>
    public PresentationCountdownEstimator(int tickRate)
    {
        if (tickRate < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(tickRate), tickRate, "TickRate 必须至少为 1。");
        }

        TickRate = tickRate;
    }

    /// <summary>每秒逻辑 tick 数。</summary>
    public int TickRate { get; }

    /// <summary>是否已收到至少一个批次锚点。</summary>
    public bool HasAnchor { get; private set; }

    /// <summary>最近一批次头部的权威逻辑 tick。</summary>
    public long LastBatchAuthorityTick { get; private set; }

    /// <summary>收到最近一批次时的本地单调时钟（秒）。</summary>
    public double LastBatchMonoSeconds { get; private set; }

    /// <summary>记录一次批次到达锚点。</summary>
    /// <param name="authorityTick">批次头部的权威逻辑 tick，不得为负。</param>
    /// <param name="monoSeconds">收到该批次时的本地单调时钟（秒），须为有限非负数。</param>
    public void OnBatchReceived(long authorityTick, double monoSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(authorityTick);
        if (!double.IsFinite(monoSeconds) || monoSeconds < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(monoSeconds), monoSeconds, "单调时钟秒数必须为有限非负数。");
        }

        LastBatchAuthorityTick = authorityTick;
        LastBatchMonoSeconds = monoSeconds;
        HasAnchor = true;
    }

    /// <summary>按给定本地单调时钟（秒）估算当前逻辑 tick。</summary>
    /// <param name="nowMonoSeconds">当前本地单调时钟（秒），须为有限非负数。</param>
    /// <returns>尚未收到锚点时返回 0；否则返回 <c>LastBatchAuthorityTick + max(0, nowMonoSeconds - LastBatchMonoSeconds) * TickRate</c>。</returns>
    public double EstimateTick(double nowMonoSeconds)
    {
        if (!double.IsFinite(nowMonoSeconds) || nowMonoSeconds < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(nowMonoSeconds), nowMonoSeconds, "单调时钟秒数必须为有限非负数。");
        }

        if (!HasAnchor)
        {
            return 0.0;
        }

        double elapsedSeconds = nowMonoSeconds - LastBatchMonoSeconds;
        if (elapsedSeconds < 0.0)
        {
            elapsedSeconds = 0.0;
        }

        return LastBatchAuthorityTick + (elapsedSeconds * TickRate);
    }

    /// <summary>估算距离 <paramref name="deadlineTick"/> 的剩余秒数（下限 0）。</summary>
    public double EstimateRemainingSeconds(long deadlineTick, double nowMonoSeconds)
    {
        double remainingTicks = deadlineTick - EstimateTick(nowMonoSeconds);
        return remainingTicks <= 0.0 ? 0.0 : remainingTicks / TickRate;
    }
}
