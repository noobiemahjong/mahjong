using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mahjong.Server.Logging;

/// <summary>服务端结构化日志级别。</summary>
public enum ServerLogLevel : byte
{
    Debug = 0,
    Info = 1,
    Warn = 2,
    Error = 3,
}

/// <summary>
/// 线程安全的 JSON Lines 结构化日志输出器：每条记录单行 JSON 写入目标 <see cref="TextWriter"/>（默认 stderr）。
/// 支持 <c>MAHJONG_LOG_LEVEL</c> 级别过滤与 <c>room=</c>/<c>sessionId=</c> 字段提取；绝不记录手牌内容。
/// </summary>
public sealed class JsonLineLogger
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly TextWriter _writer;
    private readonly TimeProvider _clock;
    private readonly ServerLogLevel _minLevel;
    private readonly Lock _gate = new();

    /// <summary>创建 JSON Lines 日志输出器。</summary>
    public JsonLineLogger(
        ServerLogLevel minLevel = ServerLogLevel.Info,
        TextWriter? writer = null,
        TimeProvider? clock = null)
    {
        _minLevel = minLevel;
        _writer = writer ?? Console.Error;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>解析环境变量日志级别；未知值回退为 <see cref="ServerLogLevel.Info"/>。</summary>
    public static ServerLogLevel ParseLevel(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "debug" or "trace" => ServerLogLevel.Debug,
        "info" or "information" => ServerLogLevel.Info,
        "warn" or "warning" => ServerLogLevel.Warn,
        "error" or "critical" => ServerLogLevel.Error,
        _ => ServerLogLevel.Info,
    };

    /// <summary>写入一条结构化 JSON 行。</summary>
    public void Log(
        ServerLogLevel level,
        string eventName,
        string message,
        string? room = null,
        string? sessionId = null)
    {
        if (level < _minLevel)
        {
            return;
        }

        var entry = new LogEntry(
            Ts: _clock.GetUtcNow().ToString("O"),
            Level: level.ToString().ToLowerInvariant(),
            Event: eventName,
            Room: string.IsNullOrWhiteSpace(room) ? null : room,
            SessionId: string.IsNullOrWhiteSpace(sessionId) ? null : sessionId,
            Msg: message);

        string line = JsonSerializer.Serialize(entry, JsonOptions);
        lock (_gate)
        {
            _writer.WriteLine(line);
        }
    }

    /// <summary>适配既有 <c>Action&lt;string&gt;</c> 日志回调，自动提取 <c>room=</c> 并按关键词分级。</summary>
    public Action<string> AsCallback() => line =>
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        ServerLogLevel level = Classify(line);
        string? room = ExtractToken(line, "room=");
        string? sessionId = ExtractToken(line, "sessionId=");
        Log(level, "host", line, room, sessionId);
    };

    private static ServerLogLevel Classify(string line)
    {
        if (line.Contains("error", StringComparison.OrdinalIgnoreCase)
            || line.Contains("fail", StringComparison.OrdinalIgnoreCase)
            || line.Contains("corrupt", StringComparison.OrdinalIgnoreCase)
            || line.Contains("mismatch", StringComparison.OrdinalIgnoreCase))
        {
            return ServerLogLevel.Error;
        }

        if (line.Contains("warn", StringComparison.OrdinalIgnoreCase)
            || line.Contains("timeout", StringComparison.OrdinalIgnoreCase)
            || line.Contains("orphan", StringComparison.OrdinalIgnoreCase)
            || line.Contains("evict", StringComparison.OrdinalIgnoreCase)
            || line.Contains("violation", StringComparison.OrdinalIgnoreCase))
        {
            return ServerLogLevel.Warn;
        }

        return ServerLogLevel.Info;
    }

    private static string? ExtractToken(string line, string prefix)
    {
        int start = line.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return null;
        }

        start += prefix.Length;
        int end = start;
        while (end < line.Length && line[end] is not (' ' or ',' or ';' or ')' or ']'))
        {
            end++;
        }

        return end > start ? line[start..end] : null;
    }

    private sealed record LogEntry(
        string Ts,
        string Level,
        string Event,
        string? Room,
        string? SessionId,
        string Msg);
}
