namespace Mahjong.Session.Replay;

/// <summary>
/// 文件出口：以 <see cref="FileMode.CreateNew"/> 打开目标文件，写入经 64 KiB <see cref="BufferedStream"/>。
/// 打开前经 <see cref="ReplayPaths.EnsureDirectory"/> 建父目录；已有同名文件不覆盖，由 <see cref="FileMode.CreateNew"/> 抛出。
/// </summary>
internal sealed class FileSink : IFileSink
{
    /// <summary>缓冲层字节数。</summary>
    private const int BufferSize = 64 * 1024;

    private readonly FileStream _stream;
    private readonly BufferedStream _buffer;
    private bool _disposed;

    /// <summary>创建并打开文件出口。</summary>
    /// <param name="path">目标文件路径；父目录不存在时创建。</param>
    /// <exception cref="ArgumentException"><paramref name="path"/> 为 null、空或全空白。</exception>
    /// <exception cref="IOException">父目录无法创建、路径非法或文件已存在。</exception>
    /// <exception cref="UnauthorizedAccessException">没有写权限。</exception>
    internal FileSink(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string fullPath = Path.GetFullPath(path);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            ReplayPaths.EnsureDirectory(directory);
        }

        _stream = new FileStream(
            fullPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: 4096,
            FileOptions.SequentialScan);
        _buffer = new BufferedStream(_stream, BufferSize);
    }

    /// <summary>追加字节到缓冲层；不主动刷盘。</summary>
    /// <param name="data">要写出的字节。</param>
    /// <exception cref="ObjectDisposedException">出口已释放。</exception>
    /// <exception cref="IOException">底层写入失败。</exception>
    public void Write(ReadOnlySpan<byte> data)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _buffer.Write(data);
    }

    /// <summary>把缓冲层写入文件流。</summary>
    /// <exception cref="ObjectDisposedException">出口已释放。</exception>
    /// <exception cref="IOException">底层写入失败。</exception>
    public void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _buffer.Flush();
    }

    /// <summary>刷出缓冲并关闭文件；重复调用 no-op。</summary>
    /// <exception cref="IOException">关闭时刷盘失败。</exception>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _buffer.Dispose();
    }
}
