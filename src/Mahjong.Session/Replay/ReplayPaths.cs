using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Mahjong.Core.Crypto;

namespace Mahjong.Session.Replay;

/// <summary>回放来源模式（由文件名推断，不改 `.mjr` v2 二进制格式）。</summary>
public enum ReplayMode : byte
{
    /// <summary>无法从文件名推断来源模式。</summary>
    Unknown = 0,

    /// <summary>单机对局（`local`）。</summary>
    SinglePlayer = 1,

    /// <summary>局域网对局（`lan` 或 `lan{roomCode}`）。</summary>
    Lan = 2,

    /// <summary>公网联机对局（`online`、`online{roomCode}`、`server-*` 或 6 位公网房码）。</summary>
    Online = 3,
}

/// <summary>
/// 回放目录与文件名规则：四级目录解析、目录创建、文件名拼装、来源模式推断与随机回放 id。
/// 解析只把相对值按当前工作目录转成绝对路径，不创建目录；创建由 <see cref="EnsureDirectory"/> 负责。
/// </summary>
public static partial class ReplayPaths
{
    /// <summary>强制覆盖回放目录的环境变量；非空白值优先于显式目录。</summary>
    public const string EnvironmentVariable = "MAHJONG_REPLAY_DIR";

    /// <summary>默认目录名。</summary>
    public const string DirectoryName = "replays";

    /// <summary>回放文件扩展名。</summary>
    public const string Extension = ".mjr";

    /// <summary>单机房间 id。</summary>
    public const string SinglePlayerRoomId = "local";

    /// <summary>局域网房间 id 前缀；单房用 `"lan"`，带房码用 `"lan" + 小写字母数字房码`。</summary>
    public const string LanRoomIdPrefix = "lan";

    /// <summary>公网房间 id 前缀；无房码用 `"online"`，带房码用 `"online" + 小写字母数字房码`。</summary>
    public const string OnlineRoomIdPrefix = "online";

    /// <summary>回放 id 的十六进制字符数。</summary>
    public const int ReplayIdLength = 16;

    /// <summary>解析回放目录。</summary>
    /// <param name="explicitDirectory">显式目录，通常是命令行 --record 的取值；可为 null。</param>
    /// <returns>绝对目录路径，顺序为环境变量、显式目录、程序基目录下的 replays、当前工作目录下的 replays。</returns>
    /// <remarks>环境变量或显式目录为相对值时，按当前工作目录解析为绝对路径；本方法不创建目录。</remarks>
    public static string Resolve(string? explicitDirectory = null)
    {
        string? environment = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(environment))
        {
            return ToAbsolutePath(environment);
        }

        if (!string.IsNullOrWhiteSpace(explicitDirectory))
        {
            return ToAbsolutePath(explicitDirectory);
        }

        string baseDirectory = AppContext.BaseDirectory;
        if (!string.IsNullOrWhiteSpace(baseDirectory))
        {
            return Path.Combine(ToAbsolutePath(baseDirectory), DirectoryName);
        }

        return Path.Combine(ToAbsolutePath(Environment.CurrentDirectory), DirectoryName);
    }

    /// <summary>确保目录存在。</summary>
    /// <param name="directory">目录路径；相对值按当前工作目录解析。</param>
    /// <returns>创建后目录的绝对路径。</returns>
    /// <exception cref="ArgumentException"><paramref name="directory"/> 为 null、空或全空白。</exception>
    /// <exception cref="IOException">目录无法创建。</exception>
    /// <exception cref="UnauthorizedAccessException">没有创建权限。</exception>
    public static string EnsureDirectory(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        string fullPath = ToAbsolutePath(directory);
        Directory.CreateDirectory(fullPath);
        return fullPath;
    }

    /// <summary>拼装回放文件名。</summary>
    /// <param name="roomId">房间 id：1–32 个小写字母或数字；单机取 <see cref="SinglePlayerRoomId"/>。</param>
    /// <param name="replayId">回放 id：16 位小写十六进制。</param>
    /// <param name="createdAtUnixMs">创建时刻，Unix 毫秒；按 UTC 截到秒，由调用方提供。</param>
    /// <returns>形如 yyyyMMdd-HHmmss-roomId-replayId.mjr 的文件名，不含目录。</returns>
    /// <exception cref="ArgumentException"><paramref name="roomId"/> 或 <paramref name="replayId"/> 不匹配约定格式。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="createdAtUnixMs"/> 超出 <see cref="DateTime"/> 可表示范围。</exception>
    public static string BuildName(string roomId, string replayId, long createdAtUnixMs)
    {
        if (roomId is null || !RoomIdPattern().IsMatch(roomId))
        {
            throw new ArgumentException("房间 id 必须是 1–32 个小写字母或数字。", nameof(roomId));
        }

        if (replayId is null || !ReplayIdPattern().IsMatch(replayId))
        {
            throw new ArgumentException("回放 id 必须是 16 位小写十六进制。", nameof(replayId));
        }

        string stamp = DateTime.UnixEpoch
            .AddMilliseconds(createdAtUnixMs)
            .ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        return stamp + "-" + roomId + "-" + replayId + Extension;
    }

    /// <summary>生成新的回放 id。</summary>
    /// <returns>16 位小写十六进制字符串；随机生成，不读时钟。</returns>
    public static string NewReplayId() => EntropySource.GetHexString(ReplayIdLength, lowercase: true);

    /// <summary>
    /// 由随机种子与可选房间码确定性派生 16 位小写十六进制回放 id（SHA-256 前 8 字节，不泄露种子）。
    /// 供服务端落盘与客户端终局本地重演对齐同一文件名标识，无需额外协议字段。
    /// </summary>
    public static string DeriveReplayId(ulong seed, string? roomCode)
    {
        string normalized = string.IsNullOrWhiteSpace(roomCode)
            ? string.Empty
            : new string(roomCode
                .Trim()
                .ToLowerInvariant()
                .Where(static c => c is (>= '0' and <= '9') or (>= 'a' and <= 'z'))
                .ToArray());
        byte[] input = Encoding.UTF8.GetBytes($"mjr-id:{seed:x16}:{normalized}");
        byte[] hash = SHA256.HashData(input);
        return Convert.ToHexStringLower(hash.AsSpan(0, ReplayIdLength / 2));
    }

    /// <summary>拼装局域网回放的文件名 roomId 段：空房码返回 `"lan"`，非空返回 `"lan" + 小写字母数字房码`。</summary>
    public static string BuildLanRoomId(string? roomCode) =>
        BuildPrefixedRoomId(LanRoomIdPrefix, roomCode);

    /// <summary>拼装公网回放的文件名 roomId 段：空房码返回 `"online"`，非空返回 `"online" + 小写字母数字房码`。</summary>
    public static string BuildOnlineRoomId(string? roomCode) =>
        BuildPrefixedRoomId(OnlineRoomIdPrefix, roomCode);

    /// <summary>从回放文件名推断来源模式与可选房间码（大写）。</summary>
    public static ReplayMode InferMode(string? fileName, out string? roomCode)
    {
        roomCode = null;
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return ReplayMode.Unknown;
        }

        string name = Path.GetFileName(fileName);
        if (!name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
        {
            return ReplayMode.Unknown;
        }

        string stem = name[..^Extension.Length];

        // 兼容公网客户端下载的旧命名 server-{id}.mjr 与新命名 server-{roomCode}-{id}.mjr。
        if (stem.StartsWith("server-", StringComparison.OrdinalIgnoreCase))
        {
            string rest = stem[7..];
            int dash = rest.IndexOf('-');
            if (dash > 0)
            {
                roomCode = rest[..dash].ToUpperInvariant();
            }

            return ReplayMode.Online;
        }

        // 标准命名：{yyyyMMdd-HHmmss}-{roomId}-{16hex}
        if (stem.Length > 16 && stem[8] == '-' && stem[15] == '-')
        {
            string remainder = stem[16..];
            int sep = remainder.IndexOf('-');
            if (sep > 0)
            {
                string roomId = remainder[..sep].ToLowerInvariant();
                if (string.Equals(roomId, SinglePlayerRoomId, StringComparison.Ordinal))
                {
                    return ReplayMode.SinglePlayer;
                }

                if (string.Equals(roomId, LanRoomIdPrefix, StringComparison.Ordinal))
                {
                    return ReplayMode.Lan;
                }

                if (roomId.StartsWith(LanRoomIdPrefix, StringComparison.Ordinal) && roomId.Length > LanRoomIdPrefix.Length)
                {
                    roomCode = roomId[LanRoomIdPrefix.Length..].ToUpperInvariant();
                    return ReplayMode.Lan;
                }

                if (string.Equals(roomId, OnlineRoomIdPrefix, StringComparison.Ordinal)
                    || string.Equals(roomId, "server", StringComparison.Ordinal))
                {
                    return ReplayMode.Online;
                }

                if (roomId.StartsWith(OnlineRoomIdPrefix, StringComparison.Ordinal) && roomId.Length > OnlineRoomIdPrefix.Length)
                {
                    roomCode = roomId[OnlineRoomIdPrefix.Length..].ToUpperInvariant();
                    return ReplayMode.Online;
                }

                if (roomId.Length == 6)
                {
                    roomCode = roomId.ToUpperInvariant();
                    return ReplayMode.Online;
                }
            }
        }

        return ReplayMode.Unknown;
    }

    private static string BuildPrefixedRoomId(string prefix, string? roomCode)
    {
        if (string.IsNullOrWhiteSpace(roomCode))
        {
            return prefix;
        }

        int maxSuffix = 32 - prefix.Length;
        char[] chars = roomCode
            .Trim()
            .ToLowerInvariant()
            .Where(static c => c is (>= '0' and <= '9') or (>= 'a' and <= 'z'))
            .Take(maxSuffix)
            .ToArray();
        return chars.Length > 0 ? prefix + new string(chars) : prefix;
    }

    private static string ToAbsolutePath(string path) => Path.GetFullPath(path);

    /// <summary>房间 id 格式。</summary>
    [GeneratedRegex(@"^[0-9a-z]{1,32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex RoomIdPattern();

    /// <summary>回放 id 格式。</summary>
    [GeneratedRegex(@"^[0-9a-f]{16}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ReplayIdPattern();
}
