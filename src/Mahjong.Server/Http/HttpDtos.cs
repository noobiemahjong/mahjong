using Mahjong.Core.Bot;
using Mahjong.Core.Content;
using Mahjong.Core.Rules;
using Mahjong.Session.Network;

namespace Mahjong.Server.Http;

/// <summary>D29 玩法规则的 HTTP JSON 表示。</summary>
public sealed record MatchRulesDto(
    string JokerMode,
    int? JokerTileTypeId,
    string TilePool,
    int TotalRounds,
    int HorseCount,
    string? BotDifficulty = null)
{
    /// <summary>从领域 <see cref="MatchRules"/> 转换为 DTO。</summary>
    public static MatchRulesDto FromRules(MatchRules rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return new MatchRulesDto(
            rules.Joker.Mode.ToString(),
            rules.Joker.Mode == Core.Rules.JokerMode.FixedType && rules.Joker.Type.HasValue
                ? rules.Joker.Type.Value.Id
                : null,
            rules.TilePool.ToString(),
            rules.TotalRounds,
            rules.HorseCount,
            rules.BotDifficulty.ToString());
    }

    /// <summary>解析并校验为领域 <see cref="MatchRules"/>。</summary>
    public bool TryToRules(out MatchRules? rules, out string? error)
    {
        rules = null;
        error = null;

        if (!Enum.TryParse<JokerMode>(JokerMode, ignoreCase: true, out JokerMode jokerMode)
            || !Enum.IsDefined(jokerMode))
        {
            error = $"不支持的 jokerMode：{JokerMode}";
            return false;
        }

        TileType? jokerType = null;
        if (jokerMode == Core.Rules.JokerMode.FixedType)
        {
            if (JokerTileTypeId is not int id || id is < 0 or >= MatchRules.TotalTileTypeCount)
            {
                error = "FixedType 模式必须提供 0–33 之间的 jokerTileTypeId。";
                return false;
            }

            jokerType = MatchRules.TileTypeFromId((ushort)id);
        }

        if (!Enum.TryParse<TilePoolMode>(TilePool, ignoreCase: true, out TilePoolMode poolMode)
            || !Enum.IsDefined(poolMode))
        {
            error = $"不支持的 tilePool：{TilePool}";
            return false;
        }

        if (TotalRounds is < MatchRules.MinRounds or > MatchRules.MaxRounds)
        {
            error = $"totalRounds 必须在 {MatchRules.MinRounds}–{MatchRules.MaxRounds} 之间。";
            return false;
        }

        if (HorseCount is < MatchRules.MinHorseCount or > MatchRules.MaxHorseCount)
        {
            error = $"horseCount 必须在 {MatchRules.MinHorseCount}–{MatchRules.MaxHorseCount} 之间。";
            return false;
        }

        BotDifficulty botDifficulty = Core.Bot.BotDifficulty.Normal;
        if (!string.IsNullOrWhiteSpace(BotDifficulty))
        {
            if (!Enum.TryParse<BotDifficulty>(BotDifficulty, ignoreCase: true, out botDifficulty)
                || !Enum.IsDefined(botDifficulty))
            {
                error = $"不支持的 botDifficulty：{BotDifficulty}";
                return false;
            }
        }

        try
        {
            var candidate = new MatchRules(
                new JokerRule(jokerMode, jokerType),
                poolMode,
                (byte)TotalRounds,
                HorseCount,
                botDifficulty);
            candidate.Validate();
            rules = candidate;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            error = ex.Message;
            return false;
        }
    }
}

/// <summary><c>POST /rooms</c> 请求体。</summary>
public sealed record CreateRoomHttpRequest(
    string? Name = null,
    string? Password = null,
    int? MaxPlayers = null,
    MatchRulesDto? Rules = null,
    int? SpectatorLimit = null);

/// <summary><c>POST /rooms</c> 响应体。</summary>
public sealed record CreateRoomHttpResponse(
    string RoomCode,
    string Host,
    int Port,
    string HostToken,
    MatchRulesDto Rules,
    ushort ProtocolVersion,
    ushort RulesVersion,
    string ContentHashHex,
    string? WsUrl = null);

/// <summary><c>POST /rooms/{code}/start</c> 请求体。</summary>
public sealed record StartRoomHttpRequest(string? HostToken = null);

/// <summary><c>POST /rooms/{code}/start</c> 响应体。</summary>
public sealed record StartRoomHttpResponse(bool Started);

/// <summary><c>POST /rooms/{code}/join</c> 请求体。</summary>
public sealed record JoinRoomHttpRequest(string? Password = null, byte Role = 0);

/// <summary><c>POST /rooms/{code}/join</c> 响应体。</summary>
public sealed record JoinRoomHttpResponse(string Host, int Port, string RoomCode, string? WsUrl = null);

/// <summary><c>GET /rooms</c> 列表条目。</summary>
public sealed record RoomListItemDto(
    string RoomCode,
    string Name,
    string State,
    int Players,
    int MaxPlayers,
    bool HasPassword,
    MatchRulesDto Rules);

/// <summary><c>GET /rooms/{code}</c> 详情响应。</summary>
public sealed record RoomDetailDto(
    string RoomCode,
    string State,
    string Name,
    int Players,
    int MaxPlayers,
    bool HasPassword,
    MatchRulesDto Rules,
    string Host,
    int Port,
    string? WsUrl = null);

/// <summary><c>GET /replays</c> 列表条目。</summary>
public sealed record ReplayListItemDto(
    string Id,
    DateTimeOffset CreatedAt,
    string RoomCode,
    string[] Players,
    long Size,
    bool Completed);

/// <summary><c>POST /replays/{id}/token</c> 响应体。</summary>
public sealed record ReplayTokenHttpResponse(
    string Token,
    DateTimeOffset ExpiresAt,
    string Url);

/// <summary><c>GET /healthz</c> 响应体。</summary>
public sealed record HealthzHttpResponse(
    bool Ok,
    int Rooms,
    string Version,
    string Protocol);

/// <summary>统一错误响应体。</summary>
public sealed record ErrorHttpResponse(string Error);

internal static class HttpDtoMappers
{
    public static string ToApiState(RoomLifecycleState state) => state switch
    {
        RoomLifecycleState.Created => "created",
        RoomLifecycleState.Waiting => "waiting",
        RoomLifecycleState.Playing => "playing",
        RoomLifecycleState.Closed => "closed",
        _ => state.ToString().ToLowerInvariant(),
    };

    public static bool TryParseApiState(string raw, out RoomLifecycleState state)
    {
        switch (raw.Trim().ToLowerInvariant())
        {
            case "created":
                state = RoomLifecycleState.Created;
                return true;
            case "waiting":
                state = RoomLifecycleState.Waiting;
                return true;
            case "playing":
                state = RoomLifecycleState.Playing;
                return true;
            default:
                state = default;
                return false;
        }
    }

    public static MatchRules ResolveRulesOrDefault(MatchRulesDto? dto, ContentCatalog content, out string? error)
    {
        if (dto is null)
        {
            error = null;
            return MatchRules.FromContent(content);
        }

        if (dto.TryToRules(out MatchRules? parsed, out error) && parsed is not null)
        {
            return parsed;
        }

        return MatchRules.Default;
    }
}
