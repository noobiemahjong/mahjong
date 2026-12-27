using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Sync;

namespace Mahjong.Client.Network;

/// <summary>
/// 局域网客机网络同步通道（M2.6 T-6）：实现 <see cref="IMirrorSyncChannel"/>，
/// 在主线程接收来自 <see cref="LanConnection"/> 的 <see cref="ReceivedSyncBatch"/>，
/// 基于每流独立连续 <c>Seq</c> 执行严格连续校验（幂等去重、部分重叠裁切、任何 <c>seqBase &gt; LastEnqueuedSeq + 1</c>
/// 立即判定真实失步置位 <see cref="NeedsResync"/>），整批应用后回调 <c>SendAck(lastSeq)</c>，
/// 并通过 <see cref="PresentationCountdownEstimator"/> 记录 <c>(AuthorityTick, LocalMonoSeconds)</c> 供表现层估时。
/// </summary>
public sealed class NetworkSyncChannel : IMirrorSyncChannel
{
    private readonly MirrorSyncChannel _inner;
    private readonly Action<long>? _sendAck;
    private readonly List<ActionAnswerPayload> _recordedAnswers = [];

    /// <summary>构造局域网网络同步通道。</summary>
    /// <param name="viewer">本连接观察视角（0–3 座位、身份盲观战或 255 全景）。</param>
    /// <param name="tickRate">逻辑 tick 率（来自 <c>Welcome.TickRate</c>），供表现层倒计时估时。</param>
    /// <param name="sendAck">整批连续校验通过后触发的 Ack 回调，入参为该批最后一条记录的 <c>seq</c>。</param>
    public NetworkSyncChannel(SyncStreamViewer viewer, int tickRate, Action<long>? sendAck = null)
    {
        _inner = new MirrorSyncChannel(viewer);
        _sendAck = sendAck;
        CountdownEstimator = new PresentationCountdownEstimator(tickRate);
    }

    /// <inheritdoc />
    public bool IsAuthority => false;

    /// <inheritdoc />
    public SyncStreamViewer Viewer => _inner.Viewer;

    /// <inheritdoc />
    public long CurrentAuthorityTick => _inner.CurrentAuthorityTick;

    /// <inheritdoc />
    public long LastEnqueuedSeq => _inner.LastEnqueuedSeq;

    /// <inheritdoc />
    public long LastAppliedSeq => _inner.LastAppliedSeq;

    /// <inheritdoc />
    public int PendingCount => _inner.PendingCount;

    /// <inheritdoc />
    public int PendingSeatControlCount => _inner.PendingSeatControlCount;

    /// <summary>表现层倒计时估时器：仅由表现层读取，逻辑层零时钟依赖。</summary>
    public PresentationCountdownEstimator CountdownEstimator { get; }

    /// <summary>本场对局已按序接收的全部权威 <see cref="ActionAnswerPayload"/>，供终局本地重演全景回放使用。</summary>
    public IReadOnlyList<ActionAnswerPayload> RecordedAnswers => _recordedAnswers;

    /// <summary>是否检测到真实丢帧失步或原语失配；置位后不再接受后续批次。</summary>
    public bool NeedsResync { get; private set; }

    /// <summary>失步诊断说明；未失步时为 <c>null</c>。</summary>
    public string? DesyncDetail { get; private set; }

    /// <summary>是否处于重连/中途观战追帧窗口（收到 <see cref="UiAttachMode.Detached"/> 后直至历史消化完毕且收到 <see cref="UiAttachMode.Attached"/>）。</summary>
    public bool IsCatchupPending { get; private set; }

    /// <summary>本轮追帧是否已收到服务端的 <see cref="UiAttachMode.Attached"/> 结束标记。</summary>
    public bool HasReceivedUiAttached { get; private set; }

    /// <summary>服务端发送 <see cref="UiAttachMode.Attached"/> 时的流序号水位线。</summary>
    public long CatchupTargetSeq { get; private set; }

    /// <summary>
    /// 在主线程应用一批来自 <see cref="LanConnection"/> 的 <see cref="ReceivedSyncBatch"/>：
    /// 1. 刷新倒计时锚点；
    /// 2. 带外 <c>SeqBase == 0</c> 的 <see cref="SeatControlKind.UiAttachMode"/> 切换追帧状态机；
    /// 3. 常规批次（<c>SeqBase &gt; 0</c>）严格校验连续性：整批已应用幂等丢弃，部分重叠仅入队后半段，
    ///    <c>seqBase &gt; LastEnqueuedSeq + 1</c> 立即判定真实失步置位 <see cref="NeedsResync"/>；
    /// 4. 校验通过且含新记录后回调 <c>SendAck(lastSeq)</c>。
    /// </summary>
    /// <param name="batch">已解码的同步批。</param>
    /// <param name="nowMonoSeconds">主线程当前本地单调时钟（秒），用于更新表现层倒计时估时锚点。</param>
    /// <returns>应用成功或幂等跳过返回 <c>true</c>；检测到失步返回 <c>false</c>。</returns>
    public bool ApplyBatch(in ReceivedSyncBatch batch, double nowMonoSeconds)
    {
        if (NeedsResync)
        {
            return false;
        }

        CountdownEstimator.OnBatchReceived(batch.Tick, nowMonoSeconds);

        SyncRecord[] records = batch.Records;
        if (records is null || records.Length == 0)
        {
            return true;
        }

        if (batch.SeqBase == 0)
        {
            ApplyOutOfBandUiAttachBatch(records, batch.Tick);
            return !NeedsResync;
        }

        long seqBase = batch.SeqBase;
        long lastSeq = seqBase + records.Length - 1;
        long watermark = _inner.LastEnqueuedSeq;

        // 整批已入队/已应用：幂等丢弃。
        if (lastSeq <= watermark)
        {
            return true;
        }

        // 严格连续 Seq 校验：任何 seqBase > watermark + 1 均判定真实丢帧失步，不再靠跳号猜过滤。
        if (seqBase > watermark + 1)
        {
            MarkDesync($"批序号缺口：期望 seqBase <= {watermark + 1}，实际 seqBase = {seqBase}（count={records.Length}）。");
            return false;
        }

        // 精确衔接或部分重叠：仅应用尚未入队的后半段。
        int startIndex = (int)(watermark + 1 - seqBase);
        try
        {
            for (int index = startIndex; index < records.Length; index++)
            {
                SyncRecord record = records[index];
                _inner.Enqueue(record);
                if (record.Kind == SyncKind.ActionAnswer)
                {
                    _recordedAnswers.Add(record.ActionAnswer);
                }
            }

            _inner.EnqueueBatch(Array.Empty<SyncRecord>(), batch.Tick);
        }
        catch (SyncStreamMismatchException exception)
        {
            MarkDesync(exception.Message);
            return false;
        }

        _sendAck?.Invoke(lastSeq);
        return true;
    }

    /// <summary>在追帧已消化到 <see cref="CatchupTargetSeq"/> 且已收到 <see cref="UiAttachMode.Attached"/> 时退出追帧态。</summary>
    public bool TryCompleteCatchup()
    {
        if (!IsCatchupPending || !HasReceivedUiAttached)
        {
            return false;
        }

        if (PendingCount > 0 || PendingSeatControlCount > 0)
        {
            return false;
        }

        if (LastAppliedSeq < CatchupTargetSeq && CatchupTargetSeq > 0)
        {
            // 队列已空但仍可能有末尾控制帧无逻辑消耗；只要队列空且已越过追帧水位即可收口。
            if (LastEnqueuedSeq < CatchupTargetSeq)
            {
                return false;
            }
        }

        IsCatchupPending = false;
        HasReceivedUiAttached = false;
        CatchupTargetSeq = 0;
        return true;
    }

    /// <summary>由宿主在消费原语遇到 <see cref="SyncStreamMismatchException"/> 时标记失步。</summary>
    public void MarkDesync(string detail)
    {
        if (!NeedsResync)
        {
            NeedsResync = true;
            DesyncDetail = detail;
        }
    }

    /// <inheritdoc />
    public bool TrySyncValue(SyncTag tag, long authorityValue, out long value) =>
        _inner.TrySyncValue(tag, authorityValue, out value);

    /// <inheritdoc />
    public bool TrySyncReveal(
        ZoneKind zone,
        byte seat,
        int slot,
        Tile authorityTile,
        RevealReason reason,
        byte? privateViewerSeat,
        out Tile resolvedTile) =>
        _inner.TrySyncReveal(zone, seat, slot, authorityTile, reason, privateViewerSeat, out resolvedTile);

    /// <inheritdoc />
    public bool TrySyncRevealWithSlot(
        ZoneKind zone,
        byte seat,
        int authoritySlot,
        Tile authorityTile,
        RevealReason reason,
        out int resolvedSlot,
        out Tile resolvedTile) =>
        _inner.TrySyncRevealWithSlot(zone, seat, authoritySlot, authorityTile, reason, out resolvedSlot, out resolvedTile);

    /// <inheritdoc />
    public bool TrySyncAnswer(long decisionId, in ActionAnswerPayload? authorityAnswer, out ActionAnswerPayload resolvedAnswer) =>
        _inner.TrySyncAnswer(decisionId, in authorityAnswer, out resolvedAnswer);

    /// <inheritdoc />
    public void PublishSeatState(byte seat, SeatState state) =>
        _inner.PublishSeatState(seat, state);

    /// <inheritdoc />
    public bool TryDequeueSeatControl(out SeatControlPayload control) =>
        _inner.TryDequeueSeatControl(out control);

    private void ApplyOutOfBandUiAttachBatch(SyncRecord[] records, long tick)
    {
        for (int index = 0; index < records.Length; index++)
        {
            SyncRecord record = records[index];
            if (record.Kind != SyncKind.SeatControl || record.SeatControl.ControlKind != SeatControlKind.UiAttachMode)
            {
                MarkDesync($"带外批次携带非法记录类型：{record.Kind}。");
                return;
            }

            UiAttachMode mode = (UiAttachMode)record.SeatControl.Value;
            if (mode == UiAttachMode.Detached)
            {
                IsCatchupPending = true;
                HasReceivedUiAttached = false;
                CatchupTargetSeq = 0;
            }
            else if (mode == UiAttachMode.Attached)
            {
                if (IsCatchupPending)
                {
                    HasReceivedUiAttached = true;
                    CatchupTargetSeq = _inner.LastEnqueuedSeq;
                }
            }
            else
            {
                MarkDesync($"未知 UiAttachMode 值：{record.SeatControl.Value}。");
                return;
            }
        }

        _inner.EnqueueBatch(Array.Empty<SyncRecord>(), tick);
    }
}
