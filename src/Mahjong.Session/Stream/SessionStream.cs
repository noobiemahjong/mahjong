namespace Mahjong.Session.Stream;

/// <summary>
/// 事件流实现：按自身可见性把源事件编码成帧并整场缓存，读取时补齐尚未编码的源事件。
/// 可见性在本层决定两件事：请求打开事件对本流不可见时整帧跳过（不占帧、不改 seq 语义）；
/// 其余事件一律产帧，手牌类由编码侧按策略降级。
/// 编码后的 payload 归本流所有，六条流之间不共享；实例非线程安全，只在会话线程使用。
/// </summary>
internal sealed class SessionStream : ISessionStream
{
    private readonly IStreamEventSource _source;
    private readonly List<StreamFrame> _frames = [];
    private int _encodedCount;

    /// <summary>创建一条流。</summary>
    /// <param name="source">整场源事件序列的提供者。</param>
    /// <param name="visibility">本流的可见性策略，决定手牌类事件的降级。</param>
    /// <exception cref="ArgumentNullException">任一参数为 null。</exception>
    internal SessionStream(IStreamEventSource source, VisibilityPolicy visibility)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(visibility);

        _source = source;
        Visibility = visibility;
    }

    /// <inheritdoc />
    public VisibilityPolicy Visibility { get; }

    /// <inheritdoc />
    public long LastSeq
    {
        get
        {
            IReadOnlyList<StreamSourceEvent> events = _source.Events;
            return events.Count == 0 ? 0 : events[events.Count - 1].Seq;
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<StreamFrame> Drain(long fromSeqExclusive)
    {
        if (fromSeqExclusive < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(fromSeqExclusive), fromSeqExclusive, "起始 seq 不得为负。");
        }

        EnsureEncoded();
        int start = 0;
        while (start < _frames.Count && _frames[start].Seq <= fromSeqExclusive)
        {
            start++;
        }

        return Snapshot(start);
    }

    /// <inheritdoc />
    public IReadOnlyList<StreamFrame> GetFramesFrom(long seqInclusive)
    {
        EnsureEncoded();
        int start = 0;
        while (start < _frames.Count && _frames[start].Seq < seqInclusive)
        {
            start++;
        }

        return Snapshot(start);
    }

    /// <summary>把源序列中尚未缓存的事件按本流可见性编码并追加到帧缓存；不可见的事件整帧跳过。</summary>
    private void EnsureEncoded()
    {
        IReadOnlyList<StreamSourceEvent> events = _source.Events;
        for (int index = _encodedCount; index < events.Count; index++)
        {
            StreamSourceEvent sourceEvent = events[index];
            if (!IsVisible(sourceEvent))
            {
                continue;
            }

            _frames.Add(new StreamFrame(
                sourceEvent.Seq,
                sourceEvent.Tick,
                StreamKindMap.ToStream(sourceEvent.Kind),
                StreamPayloadEncoder.Encode(sourceEvent, Visibility)));
        }

        _encodedCount = events.Count;
    }

    /// <summary>事件级可见性：请求打开只投目标座与全景；其余种类恒可见（不可见部分由编码侧降级表达）。</summary>
    private bool IsVisible(StreamSourceEvent sourceEvent) => sourceEvent.Kind switch
    {
        SessionEventKind.RequestOpened => Visibility.CanSeeRequestOpened(sourceEvent.Request.Seat),
        _ => true,
    };

    /// <summary>从帧缓存的 <paramref name="start"/> 起复制只读快照；不改动缓存。</summary>
    private IReadOnlyList<StreamFrame> Snapshot(int start)
    {
        if (start >= _frames.Count)
        {
            return Array.Empty<StreamFrame>();
        }

        StreamFrame[] snapshot = new StreamFrame[_frames.Count - start];
        _frames.CopyTo(start, snapshot, 0, snapshot.Length);
        return Array.AsReadOnly(snapshot);
    }
}
