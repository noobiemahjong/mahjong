using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mahjong.Core.Rules;

namespace Mahjong.Client.Network;

/// <summary>公网服务器玩法规则 JSON DTO（与 Mahjong.Server 对齐）。</summary>
public sealed record PublicMatchRulesDto(
    string JokerMode,
    int? JokerTileTypeId,
    string TilePool,
    int TotalRounds,
    int HorseCount)
{
    public static PublicMatchRulesDto FromRules(MatchRules rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return new PublicMatchRulesDto(
            rules.Joker.Mode.ToString(),
            rules.Joker.Mode == Core.Rules.JokerMode.FixedType && rules.Joker.Type.HasValue
                ? rules.Joker.Type.Value.Id
                : null,
            rules.TilePool.ToString(),
            rules.TotalRounds,
            rules.HorseCount);
    }

    public string ToSummary()
    {
        string joker = JokerMode switch
        {
            "None" => "无鬼",
            "FlipIndicator" => "翻鬼",
            "FixedType" when JokerTileTypeId == MatchRules.WhiteDragonTypeId => "白板鬼",
            "FixedType" => "红中鬼",
            _ => JokerMode,
        };
        string pool = TilePool == "NoHonors108" ? "无风箭" : "136张";
        return $"{joker} · {pool} · {TotalRounds}局 · {HorseCount}马";
    }
}

public sealed record PublicHealthzDto(bool Ok, int Rooms, string Version);

public sealed record PublicCreateRoomRequestDto(
    string Name,
    string? Password,
    int MaxPlayers,
    PublicMatchRulesDto Rules);

public sealed record PublicCreateRoomResponseDto(
    string RoomCode,
    string Host,
    int Port,
    string HostToken,
    PublicMatchRulesDto Rules,
    ushort ProtocolVersion,
    ushort RulesVersion,
    string ContentHashHex,
    string? WsUrl = null);

public sealed record PublicJoinRoomRequestDto(string? Password, byte Role);

public sealed record PublicJoinRoomResponseDto(string Host, int Port, string RoomCode, string? WsUrl = null);

public sealed record PublicRoomListItemDto(
    string RoomCode,
    string Name,
    string State,
    int Players,
    int MaxPlayers,
    bool HasPassword,
    PublicMatchRulesDto Rules);

public sealed record PublicReplayListItemDto(
    string Id,
    DateTimeOffset CreatedAt,
    string RoomCode,
    string[] Players,
    long Size,
    bool Completed);

public sealed record PublicReplayTokenResponseDto(
    string Token,
    DateTimeOffset ExpiresAt,
    string Url);

public sealed record PublicErrorDto(string Error);

/// <summary>公网 HTTP 客户端源生成 JSON 上下文（NativeAOT 安全，零反射）。</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(PublicMatchRulesDto))]
[JsonSerializable(typeof(PublicHealthzDto))]
[JsonSerializable(typeof(PublicCreateRoomRequestDto))]
[JsonSerializable(typeof(PublicCreateRoomResponseDto))]
[JsonSerializable(typeof(PublicJoinRoomRequestDto))]
[JsonSerializable(typeof(PublicJoinRoomResponseDto))]
[JsonSerializable(typeof(PublicRoomListItemDto[]))]
[JsonSerializable(typeof(PublicReplayListItemDto[]))]
[JsonSerializable(typeof(PublicReplayTokenResponseDto))]
[JsonSerializable(typeof(PublicErrorDto))]
internal sealed partial class PublicServerJsonContext : JsonSerializerContext
{
}

/// <summary>公网 HTTP 调用结果。</summary>
public readonly record struct PublicApiResult<T>(bool Succeeded, T? Data, string? Error, int StatusCode)
{
    public static PublicApiResult<T> Ok(T data, int statusCode = 200) => new(true, data, null, statusCode);

    public static PublicApiResult<T> Fail(string error, int statusCode = 0) => new(false, default, error, statusCode);
}

/// <summary>
/// 客户端公网服务器 HTTP API 访问器：全部 JSON 经 <see cref="PublicServerJsonContext"/> 源生成编解码，NativeAOT 安全。
/// </summary>
public static class PublicServerClient
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    /// <summary>主界面探活 <c>GET /healthz</c>（默认 2.5s 超时）。</summary>
    public static async Task<(bool Reachable, string Message, PublicHealthzDto? Data)> CheckHealthAsync(
        string baseUrl,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return (false, "未配置服务器地址", null);
        }

        using var timeoutCts = new CancellationTokenSource(timeout ?? TimeSpan.FromMilliseconds(2500));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            using HttpResponseMessage resp = await Http.GetAsync(baseUrl + "/healthz", linked.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return (false, $"HTTP {(int)resp.StatusCode}", null);
            }

            string json = await resp.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false);
            PublicHealthzDto? data = JsonSerializer.Deserialize(json, PublicServerJsonContext.Default.PublicHealthzDto);
            if (data is not { Ok: true })
            {
                return (false, "服务响应异常", null);
            }

            return (true, $"已连接（{data.Version}，{data.Rooms} 房）", data);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (false, "连接超时", null);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or UriFormatException)
        {
            return (false, "无法连接服务器", null);
        }
    }

    public static async Task<PublicApiResult<PublicRoomListItemDto[]>> ListRoomsAsync(
        string baseUrl,
        CancellationToken cancellationToken)
    {
        try
        {
            using HttpResponseMessage resp = await Http.GetAsync(baseUrl + "/rooms", cancellationToken).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return PublicApiResult<PublicRoomListItemDto[]>.Fail(ExtractError(body, resp.StatusCode), (int)resp.StatusCode);
            }

            PublicRoomListItemDto[] items = JsonSerializer.Deserialize(body, PublicServerJsonContext.Default.PublicRoomListItemDtoArray) ?? [];
            return PublicApiResult<PublicRoomListItemDto[]>.Ok(items, (int)resp.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return PublicApiResult<PublicRoomListItemDto[]>.Fail("获取房间列表失败：" + ex.Message);
        }
    }

    public static async Task<PublicApiResult<PublicCreateRoomResponseDto>> CreateRoomAsync(
        string baseUrl,
        string name,
        string? password,
        MatchRules rules,
        CancellationToken cancellationToken)
    {
        try
        {
            var req = new PublicCreateRoomRequestDto(name, string.IsNullOrEmpty(password) ? null : password, 4, PublicMatchRulesDto.FromRules(rules));
            string json = JsonSerializer.Serialize(req, PublicServerJsonContext.Default.PublicCreateRoomRequestDto);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using HttpResponseMessage resp = await Http.PostAsync(baseUrl + "/rooms", content, cancellationToken).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return PublicApiResult<PublicCreateRoomResponseDto>.Fail(ExtractError(body, resp.StatusCode), (int)resp.StatusCode);
            }

            PublicCreateRoomResponseDto? created = JsonSerializer.Deserialize(body, PublicServerJsonContext.Default.PublicCreateRoomResponseDto);
            return created is null
                ? PublicApiResult<PublicCreateRoomResponseDto>.Fail("建房响应为空。")
                : PublicApiResult<PublicCreateRoomResponseDto>.Ok(created, (int)resp.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return PublicApiResult<PublicCreateRoomResponseDto>.Fail("创建房间失败：" + ex.Message);
        }
    }

    public static async Task<PublicApiResult<PublicJoinRoomResponseDto>> JoinRoomPreflightAsync(
        string baseUrl,
        string roomCode,
        string? password,
        byte role,
        CancellationToken cancellationToken)
    {
        try
        {
            var req = new PublicJoinRoomRequestDto(string.IsNullOrEmpty(password) ? null : password, role);
            string json = JsonSerializer.Serialize(req, PublicServerJsonContext.Default.PublicJoinRoomRequestDto);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            string url = $"{baseUrl}/rooms/{Uri.EscapeDataString(roomCode.Trim().ToUpperInvariant())}/join";
            using HttpResponseMessage resp = await Http.PostAsync(url, content, cancellationToken).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return PublicApiResult<PublicJoinRoomResponseDto>.Fail(ExtractError(body, resp.StatusCode), (int)resp.StatusCode);
            }

            PublicJoinRoomResponseDto? data = JsonSerializer.Deserialize(body, PublicServerJsonContext.Default.PublicJoinRoomResponseDto);
            return data is null
                ? PublicApiResult<PublicJoinRoomResponseDto>.Fail("加入响应为空。")
                : PublicApiResult<PublicJoinRoomResponseDto>.Ok(data, (int)resp.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return PublicApiResult<PublicJoinRoomResponseDto>.Fail("加入房间失败：" + ex.Message);
        }
    }

    public static async Task<PublicApiResult<PublicReplayListItemDto[]>> ListReplaysAsync(
        string baseUrl,
        string? roomCode,
        int limit,
        CancellationToken cancellationToken)
    {
        try
        {
            string url = $"{baseUrl}/replays?limit={Math.Clamp(limit, 1, 100)}";
            if (!string.IsNullOrWhiteSpace(roomCode))
            {
                url += "&roomCode=" + Uri.EscapeDataString(roomCode.Trim().ToUpperInvariant());
            }

            using HttpResponseMessage resp = await Http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return PublicApiResult<PublicReplayListItemDto[]>.Fail(ExtractError(body, resp.StatusCode), (int)resp.StatusCode);
            }

            PublicReplayListItemDto[] items = JsonSerializer.Deserialize(body, PublicServerJsonContext.Default.PublicReplayListItemDtoArray) ?? [];
            return PublicApiResult<PublicReplayListItemDto[]>.Ok(items, (int)resp.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return PublicApiResult<PublicReplayListItemDto[]>.Fail("获取回放列表失败：" + ex.Message);
        }
    }

    /// <summary>下载回放到 <paramref name="targetDirectory"/>；若本地已存在同 id 的 <c>.mjr</c> 则直接复用。</summary>
    public static async Task<PublicApiResult<string>> DownloadReplayAsync(
        string baseUrl,
        string replayId,
        string targetDirectory,
        CancellationToken cancellationToken)
    {
        try
        {
            Directory.CreateDirectory(targetDirectory);
            string? cached = Directory.EnumerateFiles(targetDirectory, $"*{replayId}.mjr").FirstOrDefault();
            if (cached is not null)
            {
                return PublicApiResult<string>.Ok(cached);
            }

            using HttpResponseMessage tokenResp = await Http.PostAsync(
                $"{baseUrl}/replays/{Uri.EscapeDataString(replayId)}/token",
                content: null,
                cancellationToken).ConfigureAwait(false);
            string tokenBody = await tokenResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!tokenResp.IsSuccessStatusCode)
            {
                return PublicApiResult<string>.Fail(ExtractError(tokenBody, tokenResp.StatusCode), (int)tokenResp.StatusCode);
            }

            PublicReplayTokenResponseDto? tokenData = JsonSerializer.Deserialize(
                tokenBody,
                PublicServerJsonContext.Default.PublicReplayTokenResponseDto);
            if (tokenData is null || string.IsNullOrWhiteSpace(tokenData.Url))
            {
                return PublicApiResult<string>.Fail("获取下载令牌失败。");
            }

            string downloadUrl = tokenData.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? tokenData.Url
                : baseUrl + tokenData.Url;
            using HttpResponseMessage fileResp = await Http.GetAsync(downloadUrl, cancellationToken).ConfigureAwait(false);
            if (!fileResp.IsSuccessStatusCode)
            {
                string errBody = await fileResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                return PublicApiResult<string>.Fail(ExtractError(errBody, fileResp.StatusCode), (int)fileResp.StatusCode);
            }

            string targetPath = Path.Combine(targetDirectory, $"server-{replayId}.mjr");
            string tempPath = targetPath + ".tmp";
            byte[] bytes = await fileResp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            await File.WriteAllBytesAsync(tempPath, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, targetPath, overwrite: true);
            return PublicApiResult<string>.Ok(targetPath);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            return PublicApiResult<string>.Fail("下载回放失败：" + ex.Message);
        }
    }

    /// <summary>解析主机名或 IP 字符串（优先 IPv4）。</summary>
    public static async Task<IPAddress?> ResolveHostAddressAsync(string host, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return null;
        }

        string trimmed = host.Trim();
        if (IPAddress.TryParse(trimmed, out IPAddress? literal))
        {
            return literal;
        }

        try
        {
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(trimmed, cancellationToken).ConfigureAwait(false);
            return addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                ?? addresses.FirstOrDefault();
        }
        catch (SocketException)
        {
            return null;
        }
    }

    private static string ExtractError(string body, HttpStatusCode status)
    {
        try
        {
            PublicErrorDto? err = JsonSerializer.Deserialize(body, PublicServerJsonContext.Default.PublicErrorDto);
            if (!string.IsNullOrWhiteSpace(err?.Error))
            {
                return err.Error;
            }
        }
        catch (JsonException)
        {
        }

        return $"请求失败（HTTP {(int)status}）";
    }
}
