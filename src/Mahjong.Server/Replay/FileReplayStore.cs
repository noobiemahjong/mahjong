using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Mahjong.Core.Content;
using Mahjong.Core.Protocol;
using Mahjong.Core.Rules;
using Mahjong.Server.Http;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Session.Replay;
using Mahjong.Session.Sync;

namespace Mahjong.Server.Replay;

/// <summary><c>replays/manifest.json</c> 单条持久化记录。</summary>
public sealed record ReplayManifestRecord(
    string Id,
    string File,
    DateTimeOffset CreatedAt,
    string RoomCode,
    string[] Players,
    long Size,
    bool Completed,
    string Sha256);

/// <summary>
/// 服务器落盘回放仓库（D8）：维护最近 N 局（默认 30）`.mjr` 与 `manifest.json`，
/// 支持启动校验/孤儿清理、原子清单写入、SHA-256 损坏检测与 <see cref="ISessionReplayHook"/> 录制挂接。
/// </summary>
public sealed class FileReplayStore : IReplayCatalog, ISessionReplayHook
{
    /// <summary>默认保留局数（D8）。</summary>
    public const int DefaultMaxRetention = 30;

    /// <summary>清单文件名。</summary>
    public const string ManifestFileName = "manifest.json";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly string _directory;
    private readonly string _manifestPath;
    private readonly int _maxRetention;
    private readonly TimeProvider _clock;
    private readonly Action<string> _log;
    private readonly Lock _gate = new();
    private readonly List<ReplayManifestRecord> _records = [];

    /// <summary>打开或创建回放仓库，并在构造时执行清单校验、孤儿清理与保留上限裁剪。</summary>
    public FileReplayStore(
        string directory,
        TimeProvider clock,
        Action<string> log,
        int maxRetention = DefaultMaxRetention)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(log);
        if (maxRetention < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRetention), maxRetention, "保留局数必须 ≥ 1。");
        }

        _directory = ReplayPaths.EnsureDirectory(directory);
        _manifestPath = Path.Combine(_directory, ManifestFileName);
        _maxRetention = maxRetention;
        _clock = clock;
        _log = log;

        LoadAndRepair();
    }

    /// <summary>回放目录绝对路径。</summary>
    public string DirectoryPath => _directory;

    /// <summary>当前保留上限。</summary>
    public int MaxRetention => _maxRetention;

    /// <inheritdoc />
    public ISyncRecorder? BeginRecording(
        string roomCode,
        SessionConfig config,
        ContentCatalog content,
        ulong seed,
        IReadOnlyList<string> seatNames,
        out string replayId,
        out Action<bool> onSessionClosed,
        IReadOnlyList<string>? seatVoiceGenders = null)
    {
        DateTimeOffset createdAtUtc = _clock.GetUtcNow();
        long createdAtUnixMs = createdAtUtc.ToUnixTimeMilliseconds();
        string normalizedRoom = NormalizeRoomFilePart(roomCode);
        replayId = ReplayPaths.DeriveReplayId(seed, roomCode);
        string fileName = ReplayPaths.BuildName(normalizedRoom, replayId, createdAtUnixMs);
        string fullPath = Path.Combine(_directory, fileName);

        string[] players = new string[ReplayFormat.SeatCount];
        ReplaySeatInfo[] seats = new ReplaySeatInfo[ReplayFormat.SeatCount];
        for (int seat = 0; seat < ReplayFormat.SeatCount; seat++)
        {
            string name = seat < seatNames.Count && !string.IsNullOrWhiteSpace(seatNames[seat])
                ? seatNames[seat]
                : $"玩家{seat + 1}";
            players[seat] = name;
            seats[seat] = new ReplaySeatInfo(
                (byte)seat,
                new byte[ReplayFormat.ContentHashSize],
                name,
                (ushort)(seat + 1),
                IsBot: false);
        }

        List<ReplaySettingsEntry> settings =
        [
            new(ReplayFormat.RulesKey, RulesVersion.Value.ToString(CultureInfo.InvariantCulture)),
            new(ReplayFormat.TurnTimeoutKey, config.TurnTimeoutTicks.ToString(CultureInfo.InvariantCulture)),
            new(ReplayFormat.ResponseTimeoutKey, config.ResponseTimeoutTicks.ToString(CultureInfo.InvariantCulture)),
        ];
        if (config.RoundContinueTimeoutTicks != 0)
        {
            settings.Add(new(ReplayFormat.RoundContinueTimeoutKey, config.RoundContinueTimeoutTicks.ToString(CultureInfo.InvariantCulture)));
        }

        if (config.Rules is not null)
        {
            settings.AddRange(MatchRulesCodec.ToReplaySettings(config.Rules));
        }

        if (seatVoiceGenders is { Count: ReplayFormat.SeatCount })
        {
            settings.Add(new ReplaySettingsEntry(
                ReplayFormat.SeatVoicesKey,
                ReplayFormat.FormatSeatVoices(seatVoiceGenders)));
        }

        var header = new ReplayHeader(
            ProtocolVersion.Value,
            RulesVersion.Value,
            content.ContentHash,
            (byte)Math.Clamp(config.TickRate, 1, byte.MaxValue),
            unchecked((long)seed),
            createdAtUnixMs,
            (byte)ReplayFormat.SeatCount,
            seats,
            settings);

        ReplayWriter writer = ReplayWriter.Create(fullPath, header);
        var recorder = new ReplayRecorder(writer);

        string capturedId = replayId;
        string capturedRoom = RoomCodeGenerator.Normalize(roomCode);
        if (capturedRoom.Length == 0)
        {
            capturedRoom = normalizedRoom.ToUpperInvariant();
        }

        onSessionClosed = completed => RegisterCompletedFile(
            capturedId,
            fileName,
            createdAtUtc,
            capturedRoom,
            players,
            completed);

        return recorder;
    }

    /// <summary>直接登记一个已落盘的 `.mjr` 文件（用于测试或离线修复）。</summary>
    public void RegisterCompletedFile(
        string replayId,
        string fileName,
        DateTimeOffset createdAtUtc,
        string roomCode,
        string[] players,
        bool completed)
    {
        string fullPath = Path.Combine(_directory, fileName);
        if (!completed)
        {
            TryDeleteFile(fullPath);
            _log($"replay-store: discarded incomplete replay id={replayId} file={fileName}");
            return;
        }

        if (!File.Exists(fullPath))
        {
            _log($"replay-store: file missing on register id={replayId} file={fileName}");
            return;
        }

        long size;
        string sha256;
        try
        {
            using FileStream fs = new(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            size = fs.Length;
            sha256 = Convert.ToHexStringLower(SHA256.HashData(fs));
        }
        catch (IOException ex)
        {
            _log($"replay-store: failed reading {fileName}: {ex.Message}");
            return;
        }

        lock (_gate)
        {
            _records.RemoveAll(r => string.Equals(r.Id, replayId, StringComparison.Ordinal));
            _records.Add(new ReplayManifestRecord(
                replayId,
                fileName,
                createdAtUtc,
                RoomCodeGenerator.Normalize(roomCode),
                players,
                size,
                completed,
                sha256));
            EnforceRetentionLocked();
            SaveManifestLocked();
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<ServerReplayEntry> List(int limit, string? roomCode = null)
    {
        string? normalized = string.IsNullOrWhiteSpace(roomCode)
            ? null
            : RoomCodeGenerator.Normalize(roomCode);

        lock (_gate)
        {
            return _records
                .Where(r => normalized is null || string.Equals(r.RoomCode, normalized, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(r => r.CreatedAt)
                .Take(Math.Max(0, limit))
                .Select(ToEntry)
                .ToArray();
        }
    }

    /// <inheritdoc />
    public bool TryGet(string id, out ServerReplayEntry entry)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            entry = default!;
            return false;
        }

        lock (_gate)
        {
            ReplayManifestRecord? record = _records.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));
            if (record is null)
            {
                entry = default!;
                return false;
            }

            entry = ToEntry(record);
            return true;
        }
    }

    /// <inheritdoc />
    public ReplayOpenStatus OpenRead(string id, out Stream? stream, out ServerReplayEntry entry)
    {
        stream = null;
        entry = default!;
        ReplayManifestRecord? record;
        lock (_gate)
        {
            record = _records.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));
        }

        if (record is null)
        {
            return ReplayOpenStatus.NotFound;
        }

        entry = ToEntry(record);
        string fullPath = Path.Combine(_directory, record.File);
        if (!File.Exists(fullPath))
        {
            _log($"replay-store: missing file id={record.Id} file={record.File}");
            return ReplayOpenStatus.Corrupted;
        }

        try
        {
            using (FileStream check = new(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                string actualHash = Convert.ToHexStringLower(SHA256.HashData(check));
                if (!string.Equals(actualHash, record.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    _log($"replay-store: sha256 mismatch id={record.Id} expected={record.Sha256} actual={actualHash}");
                    return ReplayOpenStatus.Corrupted;
                }
            }

            stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 16 * 1024, useAsync: true);
            return ReplayOpenStatus.Found;
        }
        catch (IOException ex)
        {
            _log($"replay-store: open failed id={record.Id}: {ex.Message}");
            return ReplayOpenStatus.Corrupted;
        }
    }

    private void LoadAndRepair()
    {
        lock (_gate)
        {
            bool dirty = false;
            _records.Clear();

            if (File.Exists(_manifestPath))
            {
                try
                {
                    string json = File.ReadAllText(_manifestPath);
                    List<ReplayManifestRecord>? loaded = JsonSerializer.Deserialize<List<ReplayManifestRecord>>(json, JsonOptions);
                    if (loaded is not null)
                    {
                        foreach (ReplayManifestRecord item in loaded)
                        {
                            if (string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.File))
                            {
                                dirty = true;
                                continue;
                            }

                            if (!item.Completed)
                            {
                                _log($"replay-store: dropping incomplete manifest entry id={item.Id} file={item.File}");
                                dirty = true;
                                continue;
                            }

                            string fullPath = Path.Combine(_directory, Path.GetFileName(item.File));
                            if (!File.Exists(fullPath))
                            {
                                _log($"replay-store: removing dangling manifest entry id={item.Id} file={item.File}");
                                dirty = true;
                                continue;
                            }

                            _records.Add(item with { File = Path.GetFileName(item.File) });
                        }
                    }
                }
                catch (Exception ex) when (ex is JsonException or IOException)
                {
                    _log($"replay-store: manifest corrupted, rebuilding empty: {ex.Message}");
                    _records.Clear();
                    dirty = true;
                }
            }
            else
            {
                dirty = true;
            }

            HashSet<string> trackedFiles = new(_records.Select(r => r.File), StringComparer.OrdinalIgnoreCase);
            foreach (string filePath in Directory.EnumerateFiles(_directory))
            {
                string name = Path.GetFileName(filePath);
                if (string.Equals(name, ManifestFileName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                    || (name.EndsWith(ReplayPaths.Extension, StringComparison.OrdinalIgnoreCase) && !trackedFiles.Contains(name)))
                {
                    TryDeleteFile(filePath);
                    _log($"replay-store: deleted orphan file={name}");
                }
            }

            if (EnforceRetentionLocked())
            {
                dirty = true;
            }

            if (dirty || !File.Exists(_manifestPath))
            {
                SaveManifestLocked();
            }
        }
    }

    private bool EnforceRetentionLocked()
    {
        if (_records.Count <= _maxRetention)
        {
            return false;
        }

        _records.Sort(static (a, b) => a.CreatedAt.CompareTo(b.CreatedAt));
        int removeCount = _records.Count - _maxRetention;
        for (int i = 0; i < removeCount; i++)
        {
            ReplayManifestRecord oldest = _records[i];
            TryDeleteFile(Path.Combine(_directory, oldest.File));
            _log($"replay-store: evicted oldest replay id={oldest.Id} file={oldest.File}");
        }

        _records.RemoveRange(0, removeCount);
        return true;
    }

    private void SaveManifestLocked()
    {
        string tempPath = _manifestPath + ".tmp";
        string json = JsonSerializer.Serialize(_records, JsonOptions);
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, _manifestPath, overwrite: true);
    }

    private void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException ex)
        {
            _log($"replay-store: delete failed {path}: {ex.Message}");
        }
    }

    private static ServerReplayEntry ToEntry(ReplayManifestRecord record) =>
        new(record.Id, record.CreatedAt, record.RoomCode, record.Players, record.Size, record.Completed);

    private static string NormalizeRoomFilePart(string roomCode)
    {
        string normalized = RoomCodeGenerator.Normalize(roomCode).ToLowerInvariant();
        if (normalized.Length == 0)
        {
            return "server";
        }

        char[] chars = normalized.Where(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'z')).Take(32).ToArray();
        return chars.Length > 0 ? new string(chars) : "server";
    }
}
