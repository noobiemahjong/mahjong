using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Mahjong.Core.Crypto;

namespace Mahjong.Server.Http;

/// <summary>服务器侧回放元数据条目。</summary>
public sealed record ServerReplayEntry(
    string Id,
    DateTimeOffset CreatedAtUtc,
    string RoomCode,
    string[] Players,
    long Size,
    bool Completed);

/// <summary>回放文件打开结果状态。</summary>
public enum ReplayOpenStatus : byte
{
    /// <summary>找到且校验通过，返回可读可定位流。</summary>
    Found = 0,

    /// <summary>不存在该回放记录。</summary>
    NotFound = 1,

    /// <summary>文件缺失或 SHA-256 校验失败。</summary>
    Corrupted = 2,
}

/// <summary>服务器回放目录接缝；T-4 实现 30 局落盘与 manifest 管理。</summary>
public interface IReplayCatalog
{
    /// <summary>按时间倒序返回最近 <paramref name="limit"/> 条回放，可选按房间码过滤。</summary>
    IReadOnlyList<ServerReplayEntry> List(int limit, string? roomCode = null);

    /// <summary>按 id 查询回放元数据。</summary>
    bool TryGet(string id, out ServerReplayEntry entry);

    /// <summary>按 id 打开只读可定位流（支持 Range 续传）并区分不存在与文件损坏。</summary>
    ReplayOpenStatus OpenRead(string id, out Stream? stream, out ServerReplayEntry entry);
}

/// <summary>默认空回放目录，供 T-4 接入前或未启用录制时使用。</summary>
public sealed class EmptyReplayCatalog : IReplayCatalog
{
    /// <summary>单例实例。</summary>
    public static EmptyReplayCatalog Instance { get; } = new();

    public IReadOnlyList<ServerReplayEntry> List(int limit, string? roomCode = null) => [];

    public bool TryGet(string id, out ServerReplayEntry entry)
    {
        entry = default!;
        return false;
    }

    public ReplayOpenStatus OpenRead(string id, out Stream? stream, out ServerReplayEntry entry)
    {
        stream = null;
        entry = default!;
        return ReplayOpenStatus.NotFound;
    }
}

/// <summary>
/// 回放下载一次性 token 服务（D14）：32B 随机 base64url，默认 10 分钟有效。
/// 全量下载成功验证后立即失效；Range 续传在过期前允许复用同一 token。
/// </summary>
public sealed class ReplayTokenService
{
    private const int TokenBytes = 32;

    private readonly TimeProvider _clock;
    private readonly TimeSpan _ttl;
    private readonly ConcurrentDictionary<string, TokenRecord> _tokens = new(StringComparer.Ordinal);
    private readonly Lock _validateGate = new();

    /// <summary>创建 token 服务。</summary>
    public ReplayTokenService(TimeProvider clock, TimeSpan? ttl = null)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
        _ttl = ttl ?? TimeSpan.FromMinutes(10);
    }

    /// <summary>为指定 <paramref name="replayId"/> 签发新 token。</summary>
    public (string Token, DateTimeOffset ExpiresAtUtc) Issue(string replayId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(replayId);
        PurgeExpired();

        string token = Base64Url.EncodeToString(EntropySource.GetBytes(TokenBytes));
        DateTimeOffset expiresAt = _clock.GetUtcNow() + _ttl;
        _tokens[token] = new TokenRecord(replayId, expiresAt, used: false);
        return (token, expiresAt);
    }

    /// <summary>
    /// 校验 token 是否对 <paramref name="replayId"/> 有效。
    /// 非 Range 请求会一次性消费该 token；Range 请求在未消费且未过期时允许复用。
    /// </summary>
    public bool TryValidate(string replayId, string? token, bool isRangeRequest)
    {
        if (string.IsNullOrWhiteSpace(replayId) || string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        lock (_validateGate)
        {
            if (!_tokens.TryGetValue(token, out TokenRecord? record))
            {
                return false;
            }

            if (_clock.GetUtcNow() >= record.ExpiresAtUtc)
            {
                _tokens.TryRemove(token, out _);
                return false;
            }

            if (record.Used || !FixedEquals(record.ReplayId, replayId))
            {
                return false;
            }

            if (!isRangeRequest)
            {
                record.Used = true;
            }

            return true;
        }
    }

    private void PurgeExpired()
    {
        DateTimeOffset now = _clock.GetUtcNow();
        foreach (KeyValuePair<string, TokenRecord> kv in _tokens)
        {
            if (now >= kv.Value.ExpiresAtUtc)
            {
                _tokens.TryRemove(kv.Key, out _);
            }
        }
    }

    private static bool FixedEquals(string a, string b)
    {
        byte[] ba = Encoding.UTF8.GetBytes(a);
        byte[] bb = Encoding.UTF8.GetBytes(b);
        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
    }

    private sealed class TokenRecord(string replayId, DateTimeOffset expiresAtUtc, bool used)
    {
        public string ReplayId { get; } = replayId;

        public DateTimeOffset ExpiresAtUtc { get; } = expiresAtUtc;

        public bool Used { get; set; } = used;
    }
}
