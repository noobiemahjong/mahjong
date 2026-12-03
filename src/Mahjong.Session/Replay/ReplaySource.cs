using Mahjong.Core.Content;

namespace Mahjong.Session.Replay;

/// <summary>
/// 回放 v2 数据源：打开时一次读全并完成结构、版本与内容摘要校验，暴露全景同步记录帧与 Trailer 全景终态哈希。
/// 打开为只读、不改写文件；失败抛 <see cref="ReplayRejectedException"/>；不引 Godot。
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
        LastPlayableFrame = ComputeLastPlayableFrame(reader);
    }

    /// <summary>打开回放文件：结构校验后比对内容摘要；任一失败抛 <see cref="ReplayRejectedException"/> 且不改写文件。</summary>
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

    /// <summary>全部展开后的全景同步记录，顺序同文件；同一 tick 批的记录共享顶层帧序号。</summary>
    public IReadOnlyList<ReplayFrame> Frames => _frames;

    /// <summary>Body 顶层批帧数。</summary>
    public int FrameCount => _reader.FrameCount;

    /// <summary>每秒逻辑帧数，取 Header 的 tickRate（1–255）。</summary>
    public int TickRate => Header.TickRate;

    /// <summary>Trailer 的 flags.bit0：正常收尾为 true。</summary>
    public bool IsCompleted => _reader.IsCompleted;

    /// <summary>Trailer 记录的 32 字节全景终态哈希（<c>StateHash.ComputePublicView(state, 255)</c>）。</summary>
    public ReadOnlyMemory<byte> FinalStateHash => _reader.FinalStateHash;

    /// <summary>
    /// 可播放的最后一帧：正常收尾时为 <see cref="FrameCount"/> - 1；
    /// 未完成收尾时为最后完整局的末帧（无完整局时为 0，空文件为 -1）。
    /// </summary>
    public int LastPlayableFrame { get; }

    /// <summary>取第 n 局的局首帧序号（0 基）。</summary>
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

    /// <summary>取顶层帧序号等于给定值的全部同步记录。</summary>
    public IReadOnlyList<ReplayFrame> GetFramesAt(int frameIndex)
    {
        if (frameIndex < 0 || _frames.Count == 0)
        {
            return Array.Empty<ReplayFrame>();
        }

        int low = LowerBound(frameIndex);
        if (low >= _frames.Count || _frames[low].FrameIndex != frameIndex)
        {
            return Array.Empty<ReplayFrame>();
        }

        int high = low + 1;
        while (high < _frames.Count && _frames[high].FrameIndex == frameIndex)
        {
            high++;
        }

        ReplayFrame[] slice = new ReplayFrame[high - low];
        for (int index = 0; index < slice.Length; index++)
        {
            slice[index] = _frames[low + index];
        }

        return Array.AsReadOnly(slice);
    }

    /// <summary>取顶层帧序号不小于给定值的全部展开记录；负值夹到 0。</summary>
    public IReadOnlyList<ReplayFrame> GetFramesFrom(int frameIndexInclusive) =>
        _reader.GetFramesFrom(frameIndexInclusive < 0 ? 0 : frameIndexInclusive);

    /// <summary>取从文件头重放到目标帧所需的全部同步记录；目标夹到 [0, <see cref="LastPlayableFrame"/>]。</summary>
    public IReadOnlyList<ReplayFrame> SeekToFrame(int frameIndex)
    {
        int limit = LastPlayableFrame;
        if (limit < 0)
        {
            return Array.Empty<ReplayFrame>();
        }

        int target = frameIndex < 0 ? 0 : frameIndex > limit ? limit : frameIndex;
        int end = UpperBound(target);
        if (end == 0)
        {
            return Array.Empty<ReplayFrame>();
        }

        if (end == _frames.Count)
        {
            return _frames;
        }

        ReplayFrame[] slice = new ReplayFrame[end];
        for (int index = 0; index < slice.Length; index++)
        {
            slice[index] = _frames[index];
        }

        return Array.AsReadOnly(slice);
    }

    /// <summary>释放底层只读文件句柄。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _reader.Dispose();
    }

    private int LowerBound(int frameIndex)
    {
        int low = 0;
        int high = _frames.Count;
        while (low < high)
        {
            int middle = low + ((high - low) / 2);
            if (_frames[middle].FrameIndex < frameIndex)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    private int UpperBound(int frameIndex)
    {
        int low = 0;
        int high = _frames.Count;
        while (low < high)
        {
            int middle = low + ((high - low) / 2);
            if (_frames[middle].FrameIndex <= frameIndex)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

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

    private static int ComputeLastPlayableFrame(ReplayReader reader)
    {
        if (reader.IsCompleted)
        {
            return reader.FrameCount - 1;
        }

        if (reader.FrameCount == 0)
        {
            return -1;
        }

        if (reader.Rounds.Count > 1)
        {
            return Math.Max(0, (int)reader.Rounds[^1].StartTick - 1);
        }

        if (reader.Rounds.Count == 1 && reader.Rounds[0].WinnerSeat >= 0)
        {
            return reader.FrameCount - 1;
        }

        return 0;
    }
}
