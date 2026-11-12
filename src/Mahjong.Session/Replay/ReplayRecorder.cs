using Mahjong.Session.Stream;

namespace Mahjong.Session.Replay;

/// <summary>
/// 会话录制器：把 <see cref="ISessionRecorder"/> 的四次调用映射到 <see cref="ReplayWriter"/>，
/// 并把写入与收尾的字节失败收敛为一次失败收尾，其后所有调用都是无效操作。
/// 不读时钟、不重试、不重建文件；失败后保留已写字节与装配的回放 id。
/// </summary>
public sealed class ReplayRecorder : ISessionRecorder, IDisposable
{
    private readonly ReplayWriter _writer;
    private bool _failed;
    private bool _disposed;

    /// <summary>用已创建的写入器装配录制器。</summary>
    /// <param name="writer">回放写入器；录制器取得所有权，释放时一并释放。</param>
    /// <exception cref="ArgumentNullException"><paramref name="writer"/> 为 null。</exception>
    public ReplayRecorder(ReplayWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        _writer = writer;
    }

    /// <summary>用字节出口与回放头创建写入器并装配录制器。</summary>
    /// <param name="sink">字节出口；测试可注入以模拟写失败。</param>
    /// <param name="header">回放头。</param>
    /// <exception cref="ArgumentNullException">任一参数为 null。</exception>
    /// <exception cref="IOException">写出 Header 失败。</exception>
    public ReplayRecorder(IFileSink sink, ReplayHeader header)
        : this(ReplayWriter.Create(sink, header))
    {
    }

    /// <summary>底层写入器。</summary>
    public ReplayWriter Writer => _writer;

    /// <summary>是否已进入失败收尾；为 true 后四方法都不再触碰文件。</summary>
    public bool IsFailed => _failed;

    /// <summary>追加一帧；Batch 封包、HandSync 与网络专有的 Reveal/HandCount 都不入回放 Body，直接跳过。</summary>
    /// <param name="frame">全景流的新帧。</param>
    public void Write(StreamFrame frame)
    {
        // 0x1B/0x1C 是网络专有事件（回放 type = —）：录制面按种类剔除，回放 Body 保持 13 个事件类型。
        if (frame.Kind == StreamEventKind.Batch
            || frame.Kind == StreamEventKind.HandSync
            || frame.Kind == StreamEventKind.Reveal
            || frame.Kind == StreamEventKind.HandCount)
        {
            return;
        }

        Run(() => _writer.Append(frame));
    }

    /// <summary>把已写入的字节刷到存储；不改变批边界。</summary>
    public void Flush() => Run(_writer.Sink.Flush);

    /// <summary>正常收尾：写 Index 与 Trailer 并关闭文件。</summary>
    /// <param name="finalStateHash">整场终态哈希，64 个十六进制字符。</param>
    public void Complete(string finalStateHash) => Run(() => _writer.Close(finalStateHash));

    /// <summary>失败收尾：置 Trailer flags 为 0 并关闭文件，随后 <see cref="IsFailed"/> 为 true；重复调用是无效操作。</summary>
    /// <param name="reason">可读的失败原因。</param>
    /// <exception cref="ArgumentNullException"><paramref name="reason"/> 为 null。</exception>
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
        if (_failed)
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
