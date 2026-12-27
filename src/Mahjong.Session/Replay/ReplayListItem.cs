using System.Globalization;
using Mahjong.Core.Content;

namespace Mahjong.Session.Replay;

/// <summary>
/// 回放列表行模型：独立于 UI 场景，供本地回放选择器（M2.5 T-3）与公网回放下载列表（M4 T-2）复用同一界面壳。
/// </summary>
/// <param name="FilePath">本地 `.mjr` 绝对路径（远程条目在下载前可为空串）。</param>
/// <param name="FileName">展示用文件名。</param>
/// <param name="ModifiedAtUnixMs">文件修改时间（UTC Unix 毫秒）；用于列表倒序排列与时间展示。</param>
/// <param name="FrameCount">Body 顶层帧数；不兼容/损坏时为 0。</param>
/// <param name="RoundCount">局数；不兼容/损坏时为 0。</param>
/// <param name="IsCompleted">Trailer 是否正常收尾。</param>
/// <param name="IsCompatible">是否与当前协议/规则/内容兼容且可播放。</param>
/// <param name="StatusText">列表摘要文案（帧数/局数或兼容状态）。</param>
/// <param name="IncompatibilityReason">不兼容原因；兼容时为 null。</param>
/// <param name="Mode">回放来源模式（单机 / 局域网 / 公网 / 未知）。</param>
/// <param name="RoomCode">可选房间码（大写）。</param>
/// <param name="PlayerNames">四座玩家昵称；无法读取时为 null。</param>
/// <param name="TotalScores">四座总分净变化（累加各局 scoreDelta）；无法读取时为 null。</param>
/// <param name="CreatedAtUnixMs">创建时间戳（UTC Unix 毫秒）；优先取 Header，缺失时回退文件修改时间。</param>
public sealed record ReplayListItem(
    string FilePath,
    string FileName,
    long ModifiedAtUnixMs,
    int FrameCount,
    int RoundCount,
    bool IsCompleted,
    bool IsCompatible,
    string StatusText,
    string? IncompatibilityReason,
    ReplayMode Mode = ReplayMode.Unknown,
    string? RoomCode = null,
    IReadOnlyList<string>? PlayerNames = null,
    IReadOnlyList<int>? TotalScores = null,
    long CreatedAtUnixMs = 0);

/// <summary>
/// 本地回放目录扫描器：扫描给定目录下的 <c>*.mjr</c>，复用 <see cref="ReplaySource"/>/<see cref="ReplayReader"/>
/// 校验 Header/Trailer 与内容摘要，按修改时间倒序返回 <see cref="ReplayListItem"/>。不引用 Godot。
/// </summary>
public static class LocalReplayScanner
{
    private const string ReplayPattern = "*.mjr";

    /// <summary>
    /// 扫描多个目录中的 <c>*.mjr</c> 文件并按修改时间倒序返回列表；不存在或无法枚举的目录跳过，不抛异常。
    /// 同一文件路径在多个目录重叠时自动去重。
    /// </summary>
    /// <param name="directories">候选目录集合。</param>
    /// <param name="content">当前内容目录，用于比对 32 字节 contentHash。</param>
    /// <returns>按修改时间倒序（同时间按文件名升序）排列的只读列表。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="directories"/> 或 <paramref name="content"/> 为 null。</exception>
    public static IReadOnlyList<ReplayListItem> Scan(IEnumerable<string> directories, ContentCatalog content)
    {
        ArgumentNullException.ThrowIfNull(directories);
        ArgumentNullException.ThrowIfNull(content);

        StringComparer pathComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var seenFiles = new HashSet<string>(pathComparer);
        var items = new List<ReplayListItem>();

        foreach (string rawDir in directories)
        {
            if (string.IsNullOrWhiteSpace(rawDir))
            {
                continue;
            }

            string fullDir;
            try
            {
                fullDir = Path.GetFullPath(rawDir);
            }
            catch (Exception)
            {
                continue;
            }

            if (!Directory.Exists(fullDir))
            {
                continue;
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(fullDir, ReplayPattern, SearchOption.TopDirectoryOnly);
            }
            catch (Exception)
            {
                continue;
            }

            foreach (string file in files)
            {
                string fullFile = Path.GetFullPath(file);
                if (!seenFiles.Add(fullFile))
                {
                    continue;
                }

                items.Add(InspectFile(fullFile, content));
            }
        }

        items.Sort(static (left, right) =>
        {
            int byTime = right.ModifiedAtUnixMs.CompareTo(left.ModifiedAtUnixMs);
            return byTime != 0
                ? byTime
                : StringComparer.OrdinalIgnoreCase.Compare(left.FileName, right.FileName);
        });

        return items;
    }

    /// <summary>读取单个 `.mjr` 文件的元信息与兼容状态；不兼容或损坏时返回置灰条目，不抛出。</summary>
    /// <param name="filePath">`.mjr` 文件路径。</param>
    /// <param name="content">当前内容目录。</param>
    /// <returns>回放列表条目。</returns>
    public static ReplayListItem InspectFile(string filePath, ContentCatalog content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(content);

        string fileName = Path.GetFileName(filePath);
        long modifiedAtUnixMs;
        try
        {
            modifiedAtUnixMs = (long)(File.GetLastWriteTimeUtc(filePath) - DateTime.UnixEpoch).TotalMilliseconds;
        }
        catch (Exception)
        {
            modifiedAtUnixMs = 0;
        }

        ReplayMode mode = ReplayPaths.InferMode(fileName, out string? roomCode);
        try
        {
            using ReplaySource source = ReplaySource.Open(filePath, content);
            string completion = source.IsCompleted ? string.Empty : " · 未完成";
            string status = string.Create(
                CultureInfo.InvariantCulture,
                $"{source.FrameCount} 帧 · {source.Rounds.Count} 局{completion}");
            string[] playerNames = ExtractPlayerNames(source.Header);
            int[] totalScores = SumRoundDeltas(source.Rounds);
            if (mode == ReplayMode.Unknown && CountBots(source.Header) >= 3)
            {
                mode = ReplayMode.SinglePlayer;
            }

            long createdAt = source.Header.CreatedAtUnixMs > 0 ? source.Header.CreatedAtUnixMs : modifiedAtUnixMs;
            return new ReplayListItem(
                filePath,
                fileName,
                modifiedAtUnixMs,
                source.FrameCount,
                source.Rounds.Count,
                source.IsCompleted,
                IsCompatible: true,
                status,
                IncompatibilityReason: null,
                Mode: mode,
                RoomCode: roomCode,
                PlayerNames: playerNames,
                TotalScores: totalScores,
                CreatedAtUnixMs: createdAt);
        }
        catch (ReplayRejectedException exception)
        {
            string reason = FormatReason(exception.Kind, exception.Detail);
            (string[]? names, long headerCreatedAt, int botCount) = TryReadHeaderMetadata(filePath);
            if (mode == ReplayMode.Unknown && botCount >= 3)
            {
                mode = ReplayMode.SinglePlayer;
            }

            long createdAt = headerCreatedAt > 0 ? headerCreatedAt : modifiedAtUnixMs;
            return new ReplayListItem(
                filePath,
                fileName,
                modifiedAtUnixMs,
                FrameCount: 0,
                RoundCount: 0,
                IsCompleted: false,
                IsCompatible: false,
                StatusText: "不兼容",
                IncompatibilityReason: reason,
                Mode: mode,
                RoomCode: roomCode,
                PlayerNames: names,
                TotalScores: null,
                CreatedAtUnixMs: createdAt);
        }
        catch (Exception exception)
        {
            (string[]? names, long headerCreatedAt, int botCount) = TryReadHeaderMetadata(filePath);
            if (mode == ReplayMode.Unknown && botCount >= 3)
            {
                mode = ReplayMode.SinglePlayer;
            }

            long createdAt = headerCreatedAt > 0 ? headerCreatedAt : modifiedAtUnixMs;
            return new ReplayListItem(
                filePath,
                fileName,
                modifiedAtUnixMs,
                FrameCount: 0,
                RoundCount: 0,
                IsCompleted: false,
                IsCompatible: false,
                StatusText: "无法读取",
                IncompatibilityReason: exception.Message,
                Mode: mode,
                RoomCode: roomCode,
                PlayerNames: names,
                TotalScores: null,
                CreatedAtUnixMs: createdAt);
        }
    }

    private static string[] ExtractPlayerNames(ReplayHeader header)
    {
        string[] names = new string[header.Seats.Count];
        for (int index = 0; index < header.Seats.Count; index++)
        {
            string raw = header.Seats[index].Name;
            names[index] = string.IsNullOrWhiteSpace(raw) ? $"玩家{index + 1}" : raw;
        }

        return names;
    }

    private static int CountBots(ReplayHeader header)
    {
        int count = 0;
        for (int index = 0; index < header.Seats.Count; index++)
        {
            if (header.Seats[index].IsBot)
            {
                count++;
            }
        }

        return count;
    }

    private static int[] SumRoundDeltas(IReadOnlyList<ReplayRound> rounds)
    {
        int[] totals = new int[ReplayFormat.SeatCount];
        for (int roundIndex = 0; roundIndex < rounds.Count; roundIndex++)
        {
            int[] deltas = rounds[roundIndex].ScoreDelta;
            for (int seat = 0; seat < ReplayFormat.SeatCount && seat < deltas.Length; seat++)
            {
                totals[seat] += deltas[seat];
            }
        }

        return totals;
    }

    private static (string[]? Names, long CreatedAtUnixMs, int BotCount) TryReadHeaderMetadata(string filePath)
    {
        try
        {
            using FileStream stream = new(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            int toRead = (int)Math.Min(stream.Length, 4096);
            if (toRead < ReplayFormat.HeaderFixedSize)
            {
                return (null, 0, 0);
            }

            byte[] buffer = new byte[toRead];
            int read = stream.ReadAtLeast(buffer, toRead, throwOnEndOfStream: false);
            ReplayHeader header = ReplayHeader.Decode(buffer.AsMemory(0, read), out _);
            return (ExtractPlayerNames(header), header.CreatedAtUnixMs, CountBots(header));
        }
        catch (Exception)
        {
            return (null, 0, 0);
        }
    }

    private static string FormatReason(ReplayRejectionKind kind, string detail) => kind switch
    {
        ReplayRejectionKind.ProtocolVersion => "协议版本不匹配",
        ReplayRejectionKind.RulesVersion => "规则版本不匹配",
        ReplayRejectionKind.ContentHash => "内容版本不一致",
        ReplayRejectionKind.Format => "文件损坏或格式不支持",
        ReplayRejectionKind.Unreadable => "无法读取回放文件",
        _ => string.IsNullOrWhiteSpace(detail) ? "不兼容" : detail,
    };
}
