using Mahjong.Core.Rules;
using Mahjong.Session.Stream;
using Mahjong.Session.Sync;

namespace Mahjong.Session.Replay;

/// <summary>
/// 同构回放录制器：实现 <see cref="ISyncRecorder"/> 挂接 <see cref="SyncStreamHub"/> 全景流（255），
/// 跳过 <see cref="SeatControlKind.UiAttachMode"/> 控制帧、保留托管 <see cref="SeatControlKind.SeatState"/> 变更，
/// 并将写入与收尾异常收敛为一次失败收尾，绝不中断对局。
/// 同时保留旧 <see cref="ISessionRecorder"/> 过渡签名供冻结中的 <c>LocalSessionFactory</c> 编译通过（T-7 清理）。
/// </summary>
public sealed class ReplayRecorder : ISyncRecorder, ISessionRecorder, IDisposable
{
    private readonly ReplayWriter _writer;
    private bool _completed;
    private bool _failed;
    private bool _disposed;

    /// <summary>用已创建的写入器装配录制器。</summary>
    public ReplayRecorder(ReplayWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        _writer = writer;
    }

    /// <summary>用字节出口与回放头创建写入器并装配录制器。</summary>
    public ReplayRecorder(IFileSink sink, ReplayHeader header)
        : this(ReplayWriter.Create(sink, header))
    {
    }

    /// <summary>底层写入器。</summary>
    public ReplayWriter Writer => _writer;

    /// <summary>是否已进入失败收尾；为 true 后全部方法均为空操作。</summary>
    public bool IsFailed => _failed;

    /// <inheritdoc />
    public void Write(long authorityTick, in SyncRecord record)
    {
        if (record.Kind == SyncKind.SeatControl
            && record.SeatControl.ControlKind == SeatControlKind.UiAttachMode)
        {
            return;
        }

        SyncRecord copy = record;
        Run(() => _writer.Append(authorityTick, in copy));
    }

    /// <inheritdoc />
    public void OnRoundStarted(byte roundNo, long authorityTick) =>
        Run(() => _writer.MarkRoundStarted(roundNo, authorityTick));

    /// <inheritdoc />
    public void OnRoundEnded(RoundResult result) =>
        Run(() => _writer.MarkRoundEnded(result));

    /// <inheritdoc />
    public void Flush() => Run(_writer.Sink.Flush);

    /// <inheritdoc />
    public void Complete(string finalPublicStateHash) => Run(() =>
    {
        _writer.Close(finalPublicStateHash);
        _completed = true;
    });

    /// <inheritdoc />
    public void Fail(string reason)
    {
        if (_failed)
        {
            return;
        }

        ArgumentNullException.ThrowIfNull(reason);
        _failed = true;
        AbortQuietly(reason);
    }

    /// <summary>旧事件流过渡接口（T-7 移除）：v2 录制器仅接收同构 <see cref="ISyncRecorder"/>。</summary>
    void ISessionRecorder.Write(StreamFrame frame)
    {
    }

    /// <summary>释放录制器与底层写入器；未收尾时由写入器按失败收尾。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _writer.Dispose();
    }

    private void Run(Action action)
    {
        if (_failed || _completed || _disposed)
        {
            return;
        }

        try
        {
            action();
        }
        catch (IOException)
        {
            FailOnce();
        }
        catch (InvalidOperationException)
        {
            FailOnce();
        }
    }

    private void FailOnce()
    {
        _failed = true;
        AbortQuietly("录制写入失败。");
    }

    private void AbortQuietly(string reason)
    {
        try
        {
            _writer.Abort(reason);
        }
        catch (IOException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }
}
