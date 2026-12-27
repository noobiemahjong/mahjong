using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Godot;
using Mahjong.Core.Bot;
using Mahjong.Core.Rules;
using GodotHttpClient = Godot.HttpClient;
using NetHttpClient = System.Net.Http.HttpClient;

namespace Mahjong.Client.Network;

/// <summary>公网服务器玩法规则 JSON DTO（与 Mahjong.Server 对齐）。</summary>
public sealed record PublicMatchRulesDto(
    string JokerMode,
    int? JokerTileTypeId,
    string TilePool,
    int TotalRounds,
    int HorseCount,
    string? BotDifficulty = null)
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
            rules.HorseCount,
            rules.BotDifficulty.ToString());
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
        string bot = BotDifficulty switch
        {
            "Easy" => "简单AI",
            "Hard" => "困难AI",
            _ => "普通AI",
        };
        return $"{joker} · {pool} · {TotalRounds}局 · {HorseCount}马 · {bot}";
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
/// Android（<c>linux-bionic-arm64</c>）改走 <see cref="GodotHttpClient"/> + mbedTLS，避开 .NET Linux OpenSSL 崩溃。
/// </summary>
public static class PublicServerClient
{
    private const int GodotPollDelayMs = 5;

    private static readonly NetHttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    private static readonly object HealthCacheGate = new();
    private static string _cachedHealthUrl = string.Empty;
    private static bool _cachedHealthReachable;

    /// <summary>查询指定公网地址在当前进程内是否已有探活缓存结果。</summary>
    public static bool TryGetCachedHealth(string url, out bool reachable)
    {
        reachable = false;
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        lock (HealthCacheGate)
        {
            if (string.Equals(_cachedHealthUrl, url, StringComparison.Ordinal))
            {
                reachable = _cachedHealthReachable;
                return true;
            }
        }

        return false;
    }

    /// <summary>写入指定公网地址的探活缓存（空地址清空缓存）。</summary>
    public static void RecordHealthResult(string url, bool reachable)
    {
        lock (HealthCacheGate)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                _cachedHealthUrl = string.Empty;
                _cachedHealthReachable = false;
                return;
            }

            _cachedHealthUrl = url;
            _cachedHealthReachable = reachable;
        }
    }

    /// <summary>若指定地址与当前缓存一致，将其标记为不可用以便返回主界面时重新探活。</summary>
    public static void MarkUnreachable(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        lock (HealthCacheGate)
        {
            if (string.Equals(_cachedHealthUrl, url, StringComparison.Ordinal))
            {
                _cachedHealthReachable = false;
            }
        }
    }

    /// <summary>主界面探活 <c>GET /healthz</c>（默认 6s 超时），结果写入进程级缓存。</summary>
    public static async Task<(bool Reachable, string Message, PublicHealthzDto? Data)> CheckHealthAsync(
        string baseUrl,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return (false, "未配置服务器地址", null);
        }

        try
        {
            (int statusCode, byte[] body) = await SendAsync(
                HttpMethod.Get,
                baseUrl + "/healthz",
                jsonBody: null,
                cancellationToken,
                timeout ?? TimeSpan.FromSeconds(6)).ConfigureAwait(false);
            if (statusCode is < 200 or >= 300)
            {
                RecordHealthResult(baseUrl, false);
                return (false, $"HTTP {statusCode}", null);
            }

            string json = Encoding.UTF8.GetString(body);
            PublicHealthzDto? data = JsonSerializer.Deserialize(json, PublicServerJsonContext.Default.PublicHealthzDto);
            if (data is not { Ok: true })
            {
                RecordHealthResult(baseUrl, false);
                return (false, "服务响应异常", null);
            }

            RecordHealthResult(baseUrl, true);
            return (true, $"已连接（{data.Version}，{data.Rooms} 房）", data);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            RecordHealthResult(baseUrl, false);
            return (false, "连接超时", null);
        }
        catch (OperationCanceledException)
        {
            return (false, "已取消", null);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or UriFormatException)
        {
            RecordHealthResult(baseUrl, false);
            return (false, "无法连接服务器", null);
        }
        catch (Exception ex)
        {
            GD.PrintErr($"PublicServerClient.CheckHealthAsync 异常：{ex.GetType().Name}: {ex.Message}");
            RecordHealthResult(baseUrl, false);
            return (false, "无法连接服务器", null);
        }
    }

    public static async Task<PublicApiResult<PublicRoomListItemDto[]>> ListRoomsAsync(
        string baseUrl,
        CancellationToken cancellationToken)
    {
        try
        {
            (int statusCode, byte[] bodyBytes) = await SendAsync(
                HttpMethod.Get,
                baseUrl + "/rooms",
                jsonBody: null,
                cancellationToken).ConfigureAwait(false);
            string body = Encoding.UTF8.GetString(bodyBytes);
            if (statusCode is < 200 or >= 300)
            {
                return PublicApiResult<PublicRoomListItemDto[]>.Fail(ExtractError(body, (HttpStatusCode)statusCode), statusCode);
            }

            PublicRoomListItemDto[] items = JsonSerializer.Deserialize(body, PublicServerJsonContext.Default.PublicRoomListItemDtoArray) ?? [];
            return PublicApiResult<PublicRoomListItemDto[]>.Ok(items, statusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or UriFormatException)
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
            (int statusCode, byte[] bodyBytes) = await SendAsync(
                HttpMethod.Post,
                baseUrl + "/rooms",
                json,
                cancellationToken).ConfigureAwait(false);
            string body = Encoding.UTF8.GetString(bodyBytes);
            if (statusCode is < 200 or >= 300)
            {
                return PublicApiResult<PublicCreateRoomResponseDto>.Fail(ExtractError(body, (HttpStatusCode)statusCode), statusCode);
            }

            PublicCreateRoomResponseDto? created = JsonSerializer.Deserialize(body, PublicServerJsonContext.Default.PublicCreateRoomResponseDto);
            return created is null
                ? PublicApiResult<PublicCreateRoomResponseDto>.Fail("建房响应为空。")
                : PublicApiResult<PublicCreateRoomResponseDto>.Ok(created, statusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or UriFormatException)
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
            string url = $"{baseUrl}/rooms/{Uri.EscapeDataString(roomCode.Trim().ToUpperInvariant())}/join";
            (int statusCode, byte[] bodyBytes) = await SendAsync(
                HttpMethod.Post,
                url,
                json,
                cancellationToken).ConfigureAwait(false);
            string body = Encoding.UTF8.GetString(bodyBytes);
            if (statusCode is < 200 or >= 300)
            {
                return PublicApiResult<PublicJoinRoomResponseDto>.Fail(ExtractError(body, (HttpStatusCode)statusCode), statusCode);
            }

            PublicJoinRoomResponseDto? data = JsonSerializer.Deserialize(body, PublicServerJsonContext.Default.PublicJoinRoomResponseDto);
            return data is null
                ? PublicApiResult<PublicJoinRoomResponseDto>.Fail("加入响应为空。")
                : PublicApiResult<PublicJoinRoomResponseDto>.Ok(data, statusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or UriFormatException)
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

            (int statusCode, byte[] bodyBytes) = await SendAsync(
                HttpMethod.Get,
                url,
                jsonBody: null,
                cancellationToken).ConfigureAwait(false);
            string body = Encoding.UTF8.GetString(bodyBytes);
            if (statusCode is < 200 or >= 300)
            {
                return PublicApiResult<PublicReplayListItemDto[]>.Fail(ExtractError(body, (HttpStatusCode)statusCode), statusCode);
            }

            PublicReplayListItemDto[] items = JsonSerializer.Deserialize(body, PublicServerJsonContext.Default.PublicReplayListItemDtoArray) ?? [];
            return PublicApiResult<PublicReplayListItemDto[]>.Ok(items, statusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or UriFormatException)
        {
            return PublicApiResult<PublicReplayListItemDto[]>.Fail("获取回放列表失败：" + ex.Message);
        }
    }

    /// <summary>在本地缓存目录中查找包含指定 <paramref name="replayId"/> 的 `.mjr` 文件。</summary>
    public static string? TryFindCachedReplay(string targetDirectory, string replayId)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory) || string.IsNullOrWhiteSpace(replayId) || !Directory.Exists(targetDirectory))
        {
            return null;
        }

        try
        {
            return Directory.EnumerateFiles(targetDirectory, $"*{replayId}.mjr").FirstOrDefault();
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>删除本地回放文件及可能残留的同名 `.part` 断点临时文件。</summary>
    public static bool DeleteLocalReplay(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }

            string partPath = filePath + ".part";
            if (File.Exists(partPath))
            {
                File.Delete(partPath);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>下载回放到 <paramref name="targetDirectory"/>；支持 `.part` + `Range: bytes=N-` 断点续传，已存在同 id `.mjr` 则直接复用。</summary>
    public static async Task<PublicApiResult<string>> DownloadReplayAsync(
        string baseUrl,
        string replayId,
        string targetDirectory,
        CancellationToken cancellationToken,
        string? roomCode = null)
    {
        try
        {
            Directory.CreateDirectory(targetDirectory);
            string? cached = TryFindCachedReplay(targetDirectory, replayId);
            if (cached is not null)
            {
                return PublicApiResult<string>.Ok(cached);
            }

            (int tokenStatus, byte[] tokenBytes) = await SendAsync(
                HttpMethod.Post,
                $"{baseUrl}/replays/{Uri.EscapeDataString(replayId)}/token",
                jsonBody: null,
                cancellationToken).ConfigureAwait(false);
            string tokenBody = Encoding.UTF8.GetString(tokenBytes);
            if (tokenStatus is < 200 or >= 300)
            {
                return PublicApiResult<string>.Fail(ExtractError(tokenBody, (HttpStatusCode)tokenStatus), tokenStatus);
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

            string safeRoom = NormalizeRoomFileTag(roomCode);
            string targetFileName = string.IsNullOrEmpty(safeRoom)
                ? $"server-{replayId}.mjr"
                : $"server-{safeRoom}-{replayId}.mjr";
            string targetPath = Path.Combine(targetDirectory, targetFileName);
            string partPath = targetPath + ".part";

            long existingBytes = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
            (int fileStatus, byte[] bytes) = await SendAsync(
                HttpMethod.Get,
                downloadUrl,
                jsonBody: null,
                cancellationToken,
                rangeStartBytes: existingBytes > 0 ? existingBytes : null).ConfigureAwait(false);

            // 若本地 .part 长度已越界，删除临时文件并回退一次全量下载（Range 请求不会消费 token）。
            if (fileStatus == (int)HttpStatusCode.RequestedRangeNotSatisfiable && existingBytes > 0)
            {
                TryDeleteFile(partPath);
                existingBytes = 0;
                (fileStatus, bytes) = await SendAsync(
                    HttpMethod.Get,
                    downloadUrl,
                    jsonBody: null,
                    cancellationToken,
                    rangeStartBytes: null).ConfigureAwait(false);
            }

            if (fileStatus is < 200 or >= 300)
            {
                string errBody = Encoding.UTF8.GetString(bytes);
                return PublicApiResult<string>.Fail(ExtractError(errBody, (HttpStatusCode)fileStatus), fileStatus);
            }

            if (fileStatus == (int)HttpStatusCode.PartialContent && existingBytes > 0)
            {
                using FileStream stream = new(partPath, FileMode.Append, System.IO.FileAccess.Write, FileShare.None);
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await File.WriteAllBytesAsync(partPath, bytes, cancellationToken).ConfigureAwait(false);
            }

            File.Move(partPath, targetPath, overwrite: true);
            return PublicApiResult<string>.Ok(targetPath);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException or UriFormatException)
        {
            return PublicApiResult<string>.Fail("下载回放失败：" + ex.Message);
        }
    }

    private static string NormalizeRoomFileTag(string? roomCode)
    {
        if (string.IsNullOrWhiteSpace(roomCode))
        {
            return string.Empty;
        }

        char[] chars = roomCode
            .Trim()
            .ToLowerInvariant()
            .Where(static c => c is (>= '0' and <= '9') or (>= 'a' and <= 'z'))
            .Take(16)
            .ToArray();
        return chars.Length > 0 ? new string(chars) : string.Empty;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>建房后首连失败时尽力取消尚未入座的房间，避免残留 0/4 幽灵房。</summary>
    public static async Task CancelCreatedRoomAsync(
        string baseUrl,
        string roomCode,
        string hostToken,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)
            || string.IsNullOrWhiteSpace(roomCode)
            || string.IsNullOrWhiteSpace(hostToken))
        {
            return;
        }

        try
        {
            string url = $"{baseUrl}/rooms/{Uri.EscapeDataString(roomCode.Trim().ToUpperInvariant())}?hostToken={Uri.EscapeDataString(hostToken)}";
            _ = await SendAsync(
                HttpMethod.Delete,
                url,
                jsonBody: null,
                cancellationToken,
                TimeSpan.FromSeconds(4)).ConfigureAwait(false);
        }
        catch
        {
            // 尽力清理，失败时由服务端 60s 宽限期自动回收。
        }
    }

    private static async Task<(int StatusCode, byte[] Body)> SendAsync(
        HttpMethod method,
        string url,
        string? jsonBody,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null,
        long? rangeStartBytes = null)
    {
        using var timeoutCts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        if (ClientWebSocketConnector.UseGodotTls)
        {
            return await SendViaGodotAsync(method, url, jsonBody, linked.Token, rangeStartBytes).ConfigureAwait(false);
        }

        using var request = new HttpRequestMessage(method, url);
        if (rangeStartBytes is > 0)
        {
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(rangeStartBytes.Value, null);
        }

        if (jsonBody is not null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        using HttpResponseMessage resp = await Http.SendAsync(request, linked.Token).ConfigureAwait(false);
        byte[] bytes = await resp.Content.ReadAsByteArrayAsync(linked.Token).ConfigureAwait(false);
        return ((int)resp.StatusCode, bytes);
    }

    private static async Task<(int StatusCode, byte[] Body)> SendViaGodotAsync(
        HttpMethod method,
        string url,
        string? jsonBody,
        CancellationToken cancellationToken,
        long? rangeStartBytes = null)
    {
        var uri = new Uri(url, UriKind.Absolute);
        bool isHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        if (!isHttps && !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            throw new UriFormatException($"不支持的协议：{uri.Scheme}");
        }

        int port = uri.IsDefaultPort ? (isHttps ? 443 : 80) : uri.Port;
        GodotHttpClient.Method godotMethod = method == HttpMethod.Post
            ? GodotHttpClient.Method.Post
            : method == HttpMethod.Delete
                ? GodotHttpClient.Method.Delete
                : GodotHttpClient.Method.Get;

        string connectHost = await ClientWebSocketConnector
            .ResolveIpv4OrOriginalAsync(uri.Host, cancellationToken)
            .ConfigureAwait(false);
        string hostHeader = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";

        using var client = new GodotHttpClient();
        using TlsOptions? tls = isHttps ? TlsOptions.Client(null, uri.Host) : null;
        try
        {
            Error connectErr = client.ConnectToHost(connectHost, port, tls);
            if (connectErr != Error.Ok)
            {
                throw new HttpRequestException($"Godot HttpClient.ConnectToHost 失败：{connectErr}");
            }

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                client.Poll();
                GodotHttpClient.Status status = client.GetStatus();
                if (status == GodotHttpClient.Status.Connected)
                {
                    break;
                }

                if (status is GodotHttpClient.Status.CantResolve
                    or GodotHttpClient.Status.CantConnect
                    or GodotHttpClient.Status.TlsHandshakeError
                    or GodotHttpClient.Status.ConnectionError
                    or GodotHttpClient.Status.Disconnected)
                {
                    throw new HttpRequestException($"连接服务器失败：{status}");
                }

                await Task.Delay(GodotPollDelayMs, cancellationToken).ConfigureAwait(false);
            }

            var headerList = new List<string> { $"Host: {hostHeader}", "Connection: close" };
            if (rangeStartBytes is > 0)
            {
                headerList.Add($"Range: bytes={rangeStartBytes.Value}-");
            }

            if (jsonBody is not null)
            {
                headerList.Add("Content-Type: application/json");
            }

            string[] headers = [.. headerList];
            Error reqErr = client.Request(godotMethod, uri.PathAndQuery, headers, jsonBody ?? string.Empty);
            if (reqErr != Error.Ok)
            {
                throw new HttpRequestException($"Godot HttpClient.Request 失败：{reqErr}");
            }

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                client.Poll();
                if (client.GetStatus() != GodotHttpClient.Status.Requesting)
                {
                    break;
                }

                await Task.Delay(GodotPollDelayMs, cancellationToken).ConfigureAwait(false);
            }

            int statusCode = client.GetResponseCode();
            if (statusCode <= 0)
            {
                throw new HttpRequestException($"未收到有效 HTTP 响应（status={client.GetStatus()}）");
            }

            using var buffer = new MemoryStream();
            while (client.GetStatus() == GodotHttpClient.Status.Body)
            {
                cancellationToken.ThrowIfCancellationRequested();
                client.Poll();
                byte[] chunk = client.ReadResponseBodyChunk();
                if (chunk.Length > 0)
                {
                    buffer.Write(chunk, 0, chunk.Length);
                }
                else
                {
                    await Task.Delay(GodotPollDelayMs, cancellationToken).ConfigureAwait(false);
                }
            }

            return (statusCode, buffer.ToArray());
        }
        finally
        {
            client.Close();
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
