using Mahjong.Session.Stream;

namespace Mahjong.Session.Replay;

/// <summary>
/// 回放文件读取器：打开时一次读全并完成 Header、Body、Index、Trailer 的结构校验，随后按顶层帧序号提供展开后的事件帧。
/// 打开为只读（<see cref="FileAccess.Read"/> 与 <see cref="FileShare.Read"/>），不写回文件；Header 的 contentHash 原样暴露、不比对。
/// 结构失败抛 <see cref="ReplayFormatException"/>，消息含 offset、expected、actual 三个定位项。
/// </summary>
public sealed class ReplayReader : IDisposable
{
    private readonly FileStream _stream;
    private readonly ReplayFrame[] _frames;
    private readonly IReadOnlyList<ReplayFrame> _allFrames;
    private readonly IReadOnlyList<ReplayRound> _roundsView;
    private readonly ReadOnlyMemory<byte> _finalStateHash;
    private bool _disposed;

    /// <summary>用已校验的内容创建读取器；文件句柄归读取器所有。</summary>
    /// <param name="stream">已读全的只读文件流，保留到 <see cref="Dispose"/>。</param>
    /// <param name="contents">校验产物。</param>
    private ReplayReader(FileStream stream, ReplayContents contents)
    {
        _stream = stream;
        Header = contents.Header;
        _frames = contents.Frames;
        _allFrames = Array.AsReadOnly(_frames);
        _roundsView = Array.AsReadOnly(CopyRounds(contents.Rounds));
        _finalStateHash = contents.Trailer.FinalStateHash;
        IsCompleted = contents.Trailer.IsCompleted;
        FrameCount = (int)contents.Trailer.FrameCount;
    }

    /// <summary>打开回放文件并完成全部结构校验；成功后文件句柄保持只读打开直到 <see cref="Dispose"/>。</summary>
    /// <param name="path">.mjr 文件路径。</param>
    /// <returns>校验通过的读取器；帧已按 Batch 展开。</returns>
    /// <exception cref="ArgumentException"><paramref name="path"/> 为 null、空或全空白。</exception>
    /// <exception cref="ReplayFormatException">
    /// 结构校验失败，<see cref="ReplayFormatException.Kind"/> 给出分类（Truncated 至 IndexBounds 的 12 项之一）。
    /// </exception>
    /// <exception cref="FileNotFoundException">文件不存在。</exception>
    /// <exception cref="UnauthorizedAccessException">没有读权限。</exception>
    /// <exception cref="IOException">读取失败，或读取期间文件被截断。</exception>
    public static ReplayReader Open(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            byte[] data = ReadWholeFile(stream);
            ReplayContents contents = ReplayValidation.Validate(data);
            return new ReplayReader(stream, contents);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>文件头；contentHash 为原始 32 字节，相等性由调用方与内容目录比较。</summary>
    public ReplayHeader Header { get; }

    /// <summary>Index 记录的局元数据，顺序同文件。</summary>
    public IReadOnlyList<ReplayRound> Rounds => _roundsView;

    /// <summary>Body 顶层帧数；Batch 封包只计一帧，子帧不计。</summary>
    public int FrameCount { get; }

    /// <summary>Trailer 的 flags.bit0：正常收尾为 true，失败或未完成收尾为 false。</summary>
    public bool IsCompleted { get; }

    /// <summary>Trailer 记录的 32 字节终态哈希；未完成收尾时为全 0。</summary>
    public ReadOnlyMemory<byte> FinalStateHash => _finalStateHash;

    /// <summary>取顶层帧序号不小于给定值的全部展开帧。</summary>
    /// <param name="frameIndexInclusive">起始顶层帧序号（含）；同一 Batch 的子帧共享顶层序号。</param>
    /// <returns>按文件顺序排列的帧；起始序号超过末尾时返回空集合。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="frameIndexInclusive"/> 为负。</exception>
    public IReadOnlyList<ReplayFrame> GetFramesFrom(int frameIndexInclusive)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameIndexInclusive);
        int low = 0;
        int high = _frames.Length;
        while (low < high)
        {
            int middle = low + ((high - low) / 2);
            if (_frames[middle].FrameIndex < frameIndexInclusive)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        if (low == 0)
        {
            return _allFrames;
        }

        if (low >= _frames.Length)
        {
            return Array.Empty<ReplayFrame>();
        }

        ReplayFrame[] slice = new ReplayFrame[_frames.Length - low];
        Array.Copy(_frames, low, slice, 0, slice.Length);
        return Array.AsReadOnly(slice);
    }

    /// <summary>取全部展开帧；子帧按 Batch 内顺序紧排，共享所属顶层帧序号。</summary>
    /// <returns>只读帧集合，顺序同文件。</returns>
    public IReadOnlyList<ReplayFrame> ReadAll() => _allFrames;

    /// <summary>释放只读文件句柄；已取得的帧数据仍在内存中可读，重复调用是无效操作。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stream.Dispose();
    }

    /// <summary>复制 Index 局元数据；ScoreDelta 逐局复制，调用方改写返回值不会影响读取器后续读取。</summary>
    /// <param name="rounds">校验产物中的局元数据。</param>
    /// <returns>局元数据副本，顺序同文件。</returns>
    private static ReplayRound[] CopyRounds(ReplayRound[] rounds)
    {
        ReplayRound[] copy = new ReplayRound[rounds.Length];
        for (int index = 0; index < copy.Length; index++)
        {
            ReplayRound round = rounds[index];
            copy[index] = new ReplayRound(
                round.RoundNo,
                round.StartTick,
                round.WinnerSeat,
                (int[])round.ScoreDelta.Clone());
        }

        return copy;
    }

    /// <summary>把文件全部字节读入内存；长度超过数组上限或读取期间缩短时按 Truncated 拒读。</summary>
    /// <param name="stream">只读文件流。</param>
    /// <returns>文件字节副本。</returns>
    /// <exception cref="ReplayFormatException">分类为 Truncated。</exception>
    /// <exception cref="IOException">读取失败。</exception>
    private static byte[] ReadWholeFile(FileStream stream)
    {
        long length = stream.Length;
        if (length > Array.MaxLength)
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.Truncated,
                0,
                expected: "文件不超过 " + Array.MaxLength + " 字节",
                actual: length + " 字节",
                detail: "回放文件一次性读入内存");
        }

        byte[] data = new byte[(int)length];
        try
        {
            stream.ReadExactly(data);
        }
        catch (EndOfStreamException)
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.Truncated,
                0,
                expected: length + " 字节",
                actual: "读取期间文件缩短");
        }

        return data;
    }
}
