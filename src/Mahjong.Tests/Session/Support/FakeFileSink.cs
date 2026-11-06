using Mahjong.Session.Replay;

namespace Mahjong.Tests.Session.Support;

/// <summary>
/// 文件字节出口替身：直接写真实文件（不缓冲），并按写入序号或段类型注入 <see cref="IOException"/>。
/// 用于回放失败三场景：<see cref="FailAtWrite"/> 模拟第 N 次写出失败（一次后恢复）、
/// <see cref="FailFromWrite"/> 模拟出口永久失效、<see cref="FailOnIndexWrite"/> 模拟写 Index 段时失败
/// （即 <c>ReplayWriter.Close</c> 段抛，文件缺 Trailer）。
/// </summary>
internal sealed class FakeFileSink : IFileSink
{
    private readonly FileStream _stream;
    private readonly Exception _failure;
    private int _writeCalls;
    private int _flushCalls;
    private bool _disposed;

    /// <summary>在给定路径创建出口；父目录不存在时创建，已有同名文件按 <see cref="FileMode.CreateNew"/> 抛出。</summary>
    /// <param name="path">目标文件路径。</param>
    /// <param name="failure">注入的异常；null 时用默认 <see cref="IOException"/>。</param>
    internal FakeFileSink(string path, Exception? failure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        FullPath = Path.GetFullPath(path);
        string? directory = Path.GetDirectoryName(FullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _failure = failure ?? new IOException("注入的写入失败。");
        _stream = new FileStream(FullPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.SequentialScan);
    }

    /// <summary>目标文件绝对路径。</summary>
    internal string FullPath { get; }

    /// <summary>Write 调用次数（含注入失败的那次）。</summary>
    internal int WriteCalls => _writeCalls;

    /// <summary>Flush 调用次数。</summary>
    internal int FlushCalls => _flushCalls;

    /// <summary>第 N 次 Write（1 起）抛一次注入异常；其余写入正常。</summary>
    internal int? FailAtWrite { get; init; }

    /// <summary>从第 N 次 Write（1 起）起每次 Write 都抛注入异常。</summary>
    internal int? FailFromWrite { get; init; }

    /// <summary>
    /// 写 Index 段时抛注入异常，模拟 <c>ReplayWriter.Close</c> 段失败。
    /// 识别式：段长等于 3 + 34 × 首字节且首字节不超过 8（局数上限）——Batch 帧的前四字节是长度字段，
    /// 首字节即帧长低八位，段长恒为 4 + 帧长，不满足该等式。
    /// </summary>
    internal bool FailOnIndexWrite { get; init; }

    /// <inheritdoc />
    public void Write(ReadOnlySpan<byte> data)
    {
        _writeCalls++;
        if (ShouldFail(data))
        {
            throw _failure;
        }

        _stream.Write(data);
        _stream.Flush();
    }

    /// <inheritdoc />
    public void Flush()
    {
        _flushCalls++;
        _stream.Flush();
    }

    /// <summary>关闭文件句柄；重复调用是无效操作。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stream.Dispose();
    }

    private bool ShouldFail(ReadOnlySpan<byte> data)
    {
        if (FailAtWrite is int at && _writeCalls == at)
        {
            return true;
        }

        if (FailFromWrite is int from && _writeCalls >= from)
        {
            return true;
        }

        return FailOnIndexWrite
            && data.Length >= ReplayFormat.IndexFixedSize
            && data[0] <= ReplayFormat.MaxRounds
            && data.Length == ReplayFormat.IndexFixedSize + (ReplayFormat.IndexEntrySize * data[0]);
    }
}
