using System.Collections.Concurrent;

namespace Mahjong.Server.Http;

/// <summary>
/// 按客户端标识（IP）限流的建房节流器：默认同 IP 每 <c>intervalSeconds</c> 秒最多 1 次。
/// 使用注入的 <see cref="TimeProvider"/> 以便测试精确推进时钟。
/// </summary>
public sealed class CreateRoomRateLimiter
{
    private readonly TimeProvider _clock;
    private readonly long _intervalTicks;
    private readonly ConcurrentDictionary<string, long> _lastAccepted = new(StringComparer.Ordinal);

    /// <summary>创建限流器；<paramref name="intervalSeconds"/> ≤ 0 表示不限流。</summary>
    public CreateRoomRateLimiter(TimeProvider clock, int intervalSeconds = 1)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
        _intervalTicks = intervalSeconds > 0
            ? intervalSeconds * clock.TimestampFrequency
            : 0;
    }

    /// <summary>尝试为 <paramref name="clientKey"/> 放行一次建房请求。</summary>
    public bool TryAcquire(string clientKey)
    {
        if (_intervalTicks <= 0)
        {
            return true;
        }

        string key = string.IsNullOrWhiteSpace(clientKey) ? "unknown" : clientKey;
        long now = _clock.GetTimestamp();

        while (true)
        {
            if (!_lastAccepted.TryGetValue(key, out long last))
            {
                if (_lastAccepted.TryAdd(key, now))
                {
                    return true;
                }

                continue;
            }

            if (now - last < _intervalTicks)
            {
                return false;
            }

            if (_lastAccepted.TryUpdate(key, now, last))
            {
                return true;
            }
        }
    }
}
