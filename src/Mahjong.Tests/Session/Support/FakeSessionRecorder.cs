using Mahjong.Session.Stream;

namespace Mahjong.Tests.Session.Support;

/// <summary>
/// 录制器测试替身：记录收到的帧、调用轨迹与终态哈希，并可在指定帧号的 <see cref="Write"/>、
/// 首次 <see cref="Flush"/> 或 <see cref="Complete"/> 上注入异常，用于验证会话侧的失败隔离。
/// 注入的异常类型取 <see cref="InvalidOperationException"/>（会话按 <see cref="Exception"/> 捕获，与真实录制器的 IO 异常同一路径）。
/// </summary>
internal sealed class FakeSessionRecorder : ISessionRecorder
{
    private readonly List<StreamFrame> _frames = [];
    private readonly List<string> _calls = [];

    /// <summary>注入到 <see cref="Write"/> 的异常；为 null 时不注入。</summary>
    internal Exception? WriteFailure { get; init; }

    /// <summary>仅在 Write 的第 N 帧（1 起）注入异常；为 null 时每次 Write 都注入。</summary>
    internal int? WriteFailureAtFrame { get; init; }

    /// <summary>注入到首次 <see cref="Flush"/> 的异常；为 null 时不注入。</summary>
    internal Exception? FlushFailure { get; init; }

    /// <summary>注入到 <see cref="Complete"/> 的异常；为 null 时不注入。</summary>
    internal Exception? CompleteFailure { get; init; }

    /// <summary>为 true 时 <see cref="Fail"/> 记录调用后照样抛异常，验证「Fail 再抛也要吞掉」。</summary>
    internal bool ThrowOnFail { get; init; }

    /// <summary>成功写入的帧，按写入顺序。</summary>
    internal IReadOnlyList<StreamFrame> Frames => _frames;

    /// <summary>调用轨迹：<c>Write:seq:kind</c> / <c>Flush</c> / <c>Complete:hash</c> / <c>Fail:reason</c>。</summary>
    internal IReadOnlyList<string> Calls => _calls;

    /// <summary>Write 被调用次数（含失败的那次）。</summary>
    internal int WriteCalls { get; private set; }

    /// <summary>Flush 被调用次数（含失败的那次）。</summary>
    internal int FlushCalls { get; private set; }

    /// <summary>Complete 被调用次数（含失败的那次）。</summary>
    internal int CompleteCalls { get; private set; }

    /// <summary>Fail 被调用次数。</summary>
    internal int FailCalls { get; private set; }

    /// <summary>最近一次 Fail 的原因；未调用为 null。</summary>
    internal string? FailReason { get; private set; }

    /// <summary>传给 Complete 的终态哈希；未调用为 null。</summary>
    internal string? CompletedHash { get; private set; }

    /// <inheritdoc />
    public void Write(StreamFrame frame)
    {
        WriteCalls++;
        _calls.Add($"Write:{frame.Seq}:{(byte)frame.Kind:X2}");
        if (WriteFailure is Exception failure && (WriteFailureAtFrame is not int at || WriteCalls == at))
        {
            throw failure;
        }

        _frames.Add(frame);
    }

    /// <inheritdoc />
    public void Flush()
    {
        FlushCalls++;
        _calls.Add("Flush");
        if (FlushFailure is Exception failure)
        {
            throw failure;
        }
    }

    /// <inheritdoc />
    public void Complete(string finalStateHash)
    {
        CompleteCalls++;
        CompletedHash = finalStateHash;
        _calls.Add($"Complete:{finalStateHash}");
        if (CompleteFailure is Exception failure)
        {
            throw failure;
        }
    }

    /// <inheritdoc />
    public void Fail(string reason)
    {
        FailCalls++;
        FailReason = reason;
        _calls.Add($"Fail:{reason}");
        if (ThrowOnFail)
        {
            throw new InvalidOperationException("注入的 Fail 二次失败。", new InvalidOperationException(reason));
        }
    }
}
