using Mahjong.Core.Content;
using Mahjong.Session.Stream;

namespace Mahjong.Session.Replay;

/// <summary>
/// 回放数据源：打开时一次读全并完成结构校验，再按 Header 的 contentHash 与内容目录逐字节比对。
/// 打开为只读、不改写文件；打开即校验，播放期间不再变。失败抛 <see cref="ReplayRejectedException"/>，
/// 调用方按 <see cref="ReplayRejectedException.Kind"/> 分类、按 <see cref="ReplayRejectedException.Detail"/> 显示文案。
/// 帧数据取自 <see cref="ReplayReader"/>，payload 为文件字节切片、不复制；不引 Godot。
/// </summary>
public sealed class ReplaySource : IDisposable
{
    private readonly ReplayReader _reader;
    private readonly IReadOnlyList<ReplayFrame> _frames;
    private bool _disposed;

    private ReplaySource(ReplayReader reader)
    {
        _reader = reader;
        _frames = reader.ReadAll();
        LastPlayableFrame = ComputeLastPlayableFrame(reader, _frames);
    }

    /// <summary>
    /// 打开回放文件：结构校验后比对内容摘要；任一失败抛 <see cref="ReplayRejectedException"/> 且不改写文件。
    /// </summary>
    /// <param name="path">.mjr 文件路径。</param>
    /// <param name="content">当前内容目录，提供 32 字节 contentHash 与文件 Header 比对。</param>
    /// <returns>校验通过的数据源；文件句柄归返回值所有，直到 <see cref="Dispose"/>。</returns>
    /// <exception cref="ArgumentException"><paramref name="path"/> 为 null、空或全空白。</exception>
    /// <exception cref="ArgumentNullException"><paramref name="content"/> 为 null。</exception>
    /// <exception cref="ReplayRejectedException">
    /// 读取失败（Unreadable）、结构校验失败（Format，含 formatVersion）、协议版本不符（ProtocolVersion）、
    /// 规则版本不符（RulesVersion）或内容摘要不等（ContentHash）。
    /// </exception>
    public static ReplaySource Open(string path, ContentCatalog content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(content);

        ReplayReader reader;
        try
        {
            reader = ReplayReader.Open(path);
        }
        catch (ReplayFormatException exception)
        {
            throw CreateRejected(exception);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new ReplayRejectedException(
                ReplayRejectionKind.Unreadable,
                "无法读取回放文件：" + path + "；" + exception.Message,
                exception);
        }

        try
        {
            ValidateRoundStartTicks(reader.Rounds);
            VerifyContentHash(reader.Header, content);
        }
        catch
        {
            reader.Dispose();
            throw;
        }

        return new ReplaySource(reader);
    }

    /// <summary>文件头；contentHash 为文件原始 32 字节。</summary>
    public ReplayHeader Header => _reader.Header;

    /// <summary>Index 记录的局元数据，顺序同文件。</summary>
    public IReadOnlyList<ReplayRound> Rounds => _reader.Rounds;

    /// <summary>全部展开帧，顺序同文件；同一 Batch 的子帧共享顶层帧序号。</summary>
    public IReadOnlyList<ReplayFrame> Frames => _frames;

    /// <summary>Body 顶层帧数；Batch 只计一帧，子帧不计。</summary>
    public int FrameCount => _reader.FrameCount;

    /// <summary>每秒逻辑帧数，取 Header 的 tickRate（1–255）。</summary>
    public int TickRate => Header.TickRate;

    /// <summary>Trailer 的 flags.bit0：正常收尾为 true。</summary>
    public bool IsCompleted => _reader.IsCompleted;

    /// <summary>
    /// 可播放的最后一帧：正常收尾时为 <see cref="FrameCount"/> - 1；
    /// 未完成收尾时为最后一个 RoundEnded 帧的顶层帧序号，没有则该值为 0。
    /// 正常收尾且 <see cref="FrameCount"/> 为 0 时该值为 -1：它不是合法帧号，宿主必须特判，
    /// 不要按 0 至该值展开进度条或取帧（U-3 已按此编码）。
    /// </summary>
    public int LastPlayableFrame { get; }

    /// <summary>取第 n 局的局首帧序号；该值是该局 RoundStarted 所在的顶层帧序号。</summary>
    /// <param name="roundIndex">局下标，0 基。</param>
    /// <returns>局首帧序号。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="roundIndex"/> 不在 0 至局数 - 1。</exception>
    public int RoundStartFrame(int roundIndex)
    {
        if (roundIndex < 0 || roundIndex >= Rounds.Count)
        {
            throw new ArgumentOutOfRangeException(
                nameof(roundIndex),
                roundIndex,
                "局下标必须在 0–" + (Rounds.Count - 1) + "。");
        }

        return (int)Rounds[roundIndex].StartTick;
    }

    /// <summary>取顶层帧序号等于给定值的全部帧（同帧子帧全含）。</summary>
    /// <param name="frameIndex">顶层帧序号。</param>
    /// <returns>该帧的展开帧；没有匹配时返回空集合，负值也返回空集合。</returns>
    public IReadOnlyList<ReplayFrame> GetFramesAt(int frameIndex)
    {
        List<ReplayFrame>? matches = null;
        foreach (ReplayFrame frame in _frames)
        {
            if (frame.FrameIndex == frameIndex)
            {
                matches ??= [];
                matches.Add(frame);
            }
        }

        return matches is null ? Array.Empty<ReplayFrame>() : Array.AsReadOnly(matches.ToArray());
    }

    /// <summary>取顶层帧序号不小于给定值的全部展开帧；负值按 0 处理。</summary>
    /// <param name="frameIndexInclusive">起始顶层帧序号（含）；负值夹到 0，与 <see cref="SeekToFrame"/> 的夹取语义一致。</param>
    /// <returns>按文件顺序排列的帧；起始序号超过末尾时返回空集合。</returns>
    public IReadOnlyList<ReplayFrame> GetFramesFrom(int frameIndexInclusive) =>
        _reader.GetFramesFrom(frameIndexInclusive < 0 ? 0 : frameIndexInclusive);

    /// <summary>
    /// 取从文件头重放到目标帧所需的全部帧：目标夹到 [0, <see cref="LastPlayableFrame"/>]，
    /// 返回顶层帧序号不大于目标的展开帧（同帧子帧全含）。
    /// </summary>
    /// <param name="frameIndex">目标顶层帧序号；越界按可播放范围夹取。</param>
    /// <returns>按文件顺序排列的帧；没有可播放帧时返回空集合。</returns>
    public IReadOnlyList<ReplayFrame> SeekToFrame(int frameIndex)
    {
        int limit = LastPlayableFrame;
        if (limit < 0)
        {
            return Array.Empty<ReplayFrame>();
        }

        int target = frameIndex < 0 ? 0 : frameIndex > limit ? limit : frameIndex;

        int low = 0;
        int high = _frames.Count;
        while (low < high)
        {
            int middle = low + ((high - low) / 2);
            if (_frames[middle].FrameIndex <= target)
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
            return Array.Empty<ReplayFrame>();
        }

        if (low == _frames.Count)
        {
            return _frames;
        }

        ReplayFrame[] slice = new ReplayFrame[low];
        for (int index = 0; index < slice.Length; index++)
        {
            slice[index] = _frames[index];
        }

        return Array.AsReadOnly(slice);
    }

    /// <summary>释放底层只读文件句柄；已取得的帧数据仍在内存中可读，重复调用是无效操作。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _reader.Dispose();
    }

    /// <summary>把结构校验失败映射为拒播分类：版本两项单列，其余（含 FormatVersion）一律 Format。</summary>
    /// <param name="exception">读取器抛出的结构失败。</param>
    /// <returns>带分类与可读明细的拒播异常。</returns>
    private static ReplayRejectedException CreateRejected(ReplayFormatException exception) =>
        exception.Kind switch
        {
            ReplayErrorKind.ProtocolVersion => new ReplayRejectedException(
                ReplayRejectionKind.ProtocolVersion,
                "协议版本不匹配：" + exception.Message,
                exception),
            ReplayErrorKind.RulesVersion => new ReplayRejectedException(
                ReplayRejectionKind.RulesVersion,
                "规则版本不匹配：" + exception.Message,
                exception),
            _ => new ReplayRejectedException(
                ReplayRejectionKind.Format,
                "回放文件损坏或格式不支持：" + exception.Message,
                exception),
        };

    /// <summary>逐字节比较 Header 的 contentHash 与内容目录的 contentHash；只比前 8 字节不算相等。</summary>
    /// <param name="header">文件头。</param>
    /// <param name="content">当前内容目录。</param>
    /// <exception cref="ReplayRejectedException">分类为 ContentHash，明细含两侧摘要的前 8 位。</exception>
    private static void VerifyContentHash(ReplayHeader header, ContentCatalog content)
    {
        ReadOnlySpan<byte> fileHash = header.ContentHash.Span;
        ReadOnlySpan<byte> contentHash = content.ContentHash.Span;
        if (fileHash.SequenceEqual(contentHash))
        {
            return;
        }

        string expected = Convert.ToHexStringLower(contentHash)[..8];
        string actual = Convert.ToHexStringLower(fileHash)[..8];
        throw new ReplayRejectedException(
            ReplayRejectionKind.ContentHash,
            "内容不一致：需要 " + expected + "…，文件 " + actual + "…");
    }

    /// <summary>
    /// 校验 Index 的局首帧号落在帧号域 [0, int.MaxValue]：帧号与 Index.startTick 同域，
    /// 超出该域时 <see cref="RoundStartFrame"/> 的 long 转 int 会截断成错误帧号。
    /// </summary>
    /// <param name="rounds">Index 记录的局元数据。</param>
    /// <exception cref="ReplayRejectedException">分类为 Format，明细给出首个越界局的局号与实际值。</exception>
    private static void ValidateRoundStartTicks(IReadOnlyList<ReplayRound> rounds)
    {
        for (int index = 0; index < rounds.Count; index++)
        {
            long startTick = rounds[index].StartTick;
            if (startTick < 0 || startTick > int.MaxValue)
            {
                throw new ReplayRejectedException(
                    ReplayRejectionKind.Format,
                    "Index 第 " + (index + 1) + " 局的局首帧号 " + startTick
                    + " 超出帧号范围 [0, " + int.MaxValue + "]：帧号与 Index.startTick 同域。");
            }
        }
    }

    /// <summary>按收尾标志计算可播放末帧：完成取末帧，未完成取最后一个 RoundEnded 的顶层帧序号。</summary>
    /// <param name="reader">已校验的读取器。</param>
    /// <param name="frames">全部展开帧，按帧序号升序。</param>
    /// <returns>可播放的最后顶层帧序号。</returns>
    private static int ComputeLastPlayableFrame(ReplayReader reader, IReadOnlyList<ReplayFrame> frames)
    {
        if (reader.IsCompleted)
        {
            return reader.FrameCount - 1;
        }

        for (int index = frames.Count - 1; index >= 0; index--)
        {
            if (frames[index].Kind == StreamEventKind.RoundEnded)
            {
                return frames[index].FrameIndex;
            }
        }

        return 0;
    }
}
