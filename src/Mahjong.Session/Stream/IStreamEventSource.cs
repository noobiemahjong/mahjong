namespace Mahjong.Session.Stream;

/// <summary>
/// 会话源事件提供者：由会话事件缓冲实现，向六条流提供整场只读源序列。
/// 序列只追加、不删除，追加顺序即 seq 顺序。
/// </summary>
internal interface IStreamEventSource
{
    /// <summary>按产出顺序排列的整场源事件；只读，追加由实现方负责。</summary>
    IReadOnlyList<StreamSourceEvent> Events { get; }
}
