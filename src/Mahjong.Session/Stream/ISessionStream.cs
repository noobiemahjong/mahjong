namespace Mahjong.Session.Stream;

/// <summary>
/// 一条事件流：按自身可见性把会话源事件编码成帧并整场缓存，提供带起始 seq 的增量读取与无破坏性的历史读取。
/// 实例非线程安全，只在会话线程使用；缓存随会话丢弃，不落到外部存储。
/// </summary>
public interface ISessionStream
{
    /// <summary>本流的可见性策略。</summary>
    VisibilityPolicy Visibility { get; }

    /// <summary>本流可读到的最大 seq；没有事件时为 0，存活期内只增不减。</summary>
    long LastSeq { get; }

    /// <summary>读取 seq 大于 <paramref name="fromSeqExclusive"/> 的帧，按 seq 升序。</summary>
    /// <param name="fromSeqExclusive">已消费到的 seq；0 表示从头读。</param>
    /// <returns>只读快照；没有新帧时为空列表，不返回 null。调用不移动流内游标，重复调用结果一致。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="fromSeqExclusive"/> 为负。</exception>
    IReadOnlyList<StreamFrame> Drain(long fromSeqExclusive);

    /// <summary>读取 seq 不小于 <paramref name="seqInclusive"/> 的帧，用于整场重放。</summary>
    /// <param name="seqInclusive">起始 seq（含入参）；1 或更小表示整场。</param>
    /// <returns>只读快照；大于 <see cref="LastSeq"/> 时为空列表。无破坏性，不影响 <see cref="Drain"/>。</returns>
    IReadOnlyList<StreamFrame> GetFramesFrom(long seqInclusive);
}
