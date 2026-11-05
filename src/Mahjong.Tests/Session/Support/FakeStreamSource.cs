using Mahjong.Session.Stream;

namespace Mahjong.Tests.Session.Support;

/// <summary>
/// 流层测试替身：实现会话侧的源序列接口，允许测试直接追加未编码源事件并按追加顺序分配 seq。
/// 不编码、不缓存、无副作用；一个实例只被一组流共享，测试进程内不跨用例复用。
/// </summary>
internal sealed class FakeStreamSource : IStreamEventSource
{
    private readonly List<StreamSourceEvent> _events = [];

    /// <inheritdoc />
    public IReadOnlyList<StreamSourceEvent> Events => _events;

    /// <summary>已追加的源事件数。</summary>
    internal int Count => _events.Count;

    /// <summary>追加一条源事件，把 seq 赋为「已有事件数 + 1」并返回该事件。</summary>
    /// <param name="sourceEvent">未编码源事件；其 Seq 会被覆盖。</param>
    /// <returns>同一实例，便于链式断言。</returns>
    internal StreamSourceEvent Append(StreamSourceEvent sourceEvent)
    {
        ArgumentNullException.ThrowIfNull(sourceEvent);
        sourceEvent.Seq = _events.Count + 1;
        _events.Add(sourceEvent);
        return sourceEvent;
    }

    /// <summary>按入参顺序批量追加。</summary>
    /// <param name="sourceEvents">未编码源事件序列。</param>
    /// <returns>追加后的整场源事件数。</returns>
    internal int AppendAll(IEnumerable<StreamSourceEvent> sourceEvents)
    {
        ArgumentNullException.ThrowIfNull(sourceEvents);
        foreach (StreamSourceEvent sourceEvent in sourceEvents)
        {
            Append(sourceEvent);
        }

        return _events.Count;
    }
}
