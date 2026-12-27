using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Text.Json;
using Mahjong.Core.Protocol;
using Mahjong.Session.Network;

namespace Mahjong.Server.Http;

/// <summary>HTTP 服务配置项。</summary>
/// <param name="HttpPort">HTTP 监听端口（0 表示由系统分配）。</param>
/// <param name="TcpPort">默认 TCP 游戏端口（无 <paramref name="PublicTcpPort"/> 时用作兜底）。</param>
/// <param name="PublicHost">对外返回的游戏服务器主机名或 IP；为空时回退 HTTP 请求 Host。</param>
/// <param name="PublicTcpPort">对外返回的游戏服务器 TCP 端口；为空时回退运行中宿主端口。</param>
/// <param name="MaxBodyBytes">请求体最大字节数（默认 8192B）。</param>
/// <param name="CreateRoomRateLimitSeconds">同 IP 建房最小间隔秒数（默认 1s）。</param>
/// <param name="PublicWsUrl">对外返回的游戏 WebSocket 地址；为空时根据请求与反代头自动推导。</param>
public sealed record ServerHttpOptions(
    int HttpPort = 8080,
    int TcpPort = 9000,
    string? PublicHost = null,
    int? PublicTcpPort = null,
    int MaxBodyBytes = 8192,
    int CreateRoomRateLimitSeconds = 1,
    string? PublicWsUrl = null);

/// <summary>装配 Mahjong.Server HTTP Minimal API（建房/加入/查询/开局/回放列表/token/Range 下载/healthz）。</summary>
public static class ServerWebApp
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly string AppVersion =
        typeof(ServerWebApp).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(ServerWebApp).Assembly.GetName().Version?.ToString(3)
        ?? "0.0.0";

    /// <summary>构建并配置 <see cref="WebApplication"/>；调用方负责 <c>StartAsync</c>/<c>RunAsync</c> 与释放。</summary>
    public static WebApplication Build(
        RoomManager rooms,
        Func<int> tcpPortProvider,
        IReplayCatalog replays,
        ReplayTokenService tokens,
        TimeProvider clock,
        ServerHttpOptions options,
        string[]? args = null,
        Func<IConnection, bool>? acceptWebSocketConnection = null)
    {
        ArgumentNullException.ThrowIfNull(rooms);
        ArgumentNullException.ThrowIfNull(tcpPortProvider);
        ArgumentNullException.ThrowIfNull(replays);
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(options);

        var builder = WebApplication.CreateBuilder(args ?? []);
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Limits.MaxRequestBodySize = null;
            kestrel.ListenAnyIP(options.HttpPort);
        });

        var app = builder.Build();
        bool wsEnabled = acceptWebSocketConnection is not null;
        var createLimiter = new CreateRoomRateLimiter(clock, options.CreateRoomRateLimitSeconds);
        string contentHashHex = Convert.ToHexStringLower(rooms.Content.ContentHash.Span);
        int maxBodyBytes = Math.Max(1, options.MaxBodyBytes);

        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = WebSocketClientTransport.DefaultKeepAliveInterval,
        });

        // 统一限制请求体大小 ≤8KB，超限稳定返回 400 JSON 错误而非 Kestrel 默认异常页。
        app.Use(async (context, next) =>
        {
            if (context.Request.ContentLength is long contentLength && contentLength > maxBodyBytes)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsJsonAsync(
                    new ErrorHttpResponse($"请求体超过上限 {maxBodyBytes} 字节。"),
                    JsonOptions);
                return;
            }

            if (HttpMethods.IsPost(context.Request.Method) || HttpMethods.IsPut(context.Request.Method))
            {
                using var buffer = new MemoryStream();
                byte[] chunk = new byte[Math.Min(4096, maxBodyBytes)];
                int total = 0;
                while (true)
                {
                    int read = await context.Request.Body.ReadAsync(chunk, context.RequestAborted);
                    if (read == 0)
                    {
                        break;
                    }

                    total += read;
                    if (total > maxBodyBytes)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await context.Response.WriteAsJsonAsync(
                            new ErrorHttpResponse($"请求体超过上限 {maxBodyBytes} 字节。"),
                            JsonOptions);
                        return;
                    }

                    buffer.Write(chunk, 0, read);
                }

                buffer.Position = 0;
                context.Request.Body = new MemoryStream(buffer.ToArray(), writable: false);
            }

            await next();
        });

        app.MapPost("/rooms", async (HttpContext ctx) =>
        {
            string clientIp = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            if (!createLimiter.TryAcquire(clientIp))
            {
                return Results.Json(
                    new ErrorHttpResponse("建房请求过于频繁，请稍后重试。"),
                    JsonOptions,
                    statusCode: StatusCodes.Status429TooManyRequests);
            }

            if (!TryReadJson<CreateRoomHttpRequest>(ctx.Request.Body, allowEmpty: true, out CreateRoomHttpRequest? req, out string? jsonError))
            {
                return Results.Json(
                    new ErrorHttpResponse(jsonError ?? "请求 JSON 格式错误。"),
                    JsonOptions,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            req ??= new CreateRoomHttpRequest();
            var rules = HttpDtoMappers.ResolveRulesOrDefault(req.Rules, rooms.Content, out string? rulesError);
            if (rulesError is not null)
            {
                return Results.Json(
                    new ErrorHttpResponse(rulesError),
                    JsonOptions,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var created = rooms.Create(new RoomCreateRequest(
                Name: req.Name ?? string.Empty,
                Password: req.Password,
                MaxPlayers: req.MaxPlayers ?? 4,
                Rules: rules,
                SpectatorLimit: req.SpectatorLimit));

            if (!created.Succeeded || created.Room is null || created.HostToken is null)
            {
                int status = created.Error == RoomCreateError.InvalidRequest
                    ? StatusCodes.Status400BadRequest
                    : StatusCodes.Status409Conflict;
                return Results.Json(
                    new ErrorHttpResponse(created.Message ?? "建房失败。"),
                    JsonOptions,
                    statusCode: status);
            }

            string host = ResolvePublicHost(ctx, options);
            int port = ResolvePublicTcpPort(tcpPortProvider, options);
            string? wsUrl = ResolvePublicWsUrl(ctx, options, wsEnabled);
            return Results.Json(
                new CreateRoomHttpResponse(
                    created.Room.RoomCode,
                    host,
                    port,
                    created.HostToken,
                    MatchRulesDto.FromRules(created.Room.Rules),
                    ProtocolVersion.Value,
                    RulesVersion.Value,
                    contentHashHex,
                    wsUrl),
                JsonOptions);
        });

        app.MapPost("/rooms/{code}/start", (string code, HttpContext ctx) =>
        {
            if (!TryReadJson<StartRoomHttpRequest>(ctx.Request.Body, allowEmpty: false, out StartRoomHttpRequest? req, out string? jsonError)
                || req is null)
            {
                return Results.Json(
                    new ErrorHttpResponse(jsonError ?? "缺少请求体。"),
                    JsonOptions,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            RoomStartResult started = rooms.Start(code, req.HostToken);
            if (!started.Succeeded)
            {
                int status = started.Error switch
                {
                    RoomStartError.NotFound => StatusCodes.Status404NotFound,
                    RoomStartError.Unauthorized => StatusCodes.Status401Unauthorized,
                    _ => StatusCodes.Status409Conflict,
                };
                return Results.Json(
                    new ErrorHttpResponse(started.Message ?? "开局失败。"),
                    JsonOptions,
                    statusCode: status);
            }

            return Results.Json(new StartRoomHttpResponse(true), JsonOptions);
        });

        app.MapPost("/rooms/{code}/join", (string code, HttpContext ctx) =>
        {
            if (!TryReadJson<JoinRoomHttpRequest>(ctx.Request.Body, allowEmpty: true, out JoinRoomHttpRequest? req, out string? jsonError))
            {
                return Results.Json(
                    new ErrorHttpResponse(jsonError ?? "请求 JSON 格式错误。"),
                    JsonOptions,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            req ??= new JoinRoomHttpRequest();
            RoomJoinPreflightResult joined = rooms.Join(code, req.Password, req.Role);
            if (!joined.Succeeded || joined.Room is null)
            {
                int status = joined.Error switch
                {
                    RoomJoinPreflightError.InvalidRequest => StatusCodes.Status400BadRequest,
                    RoomJoinPreflightError.NotFound => StatusCodes.Status404NotFound,
                    RoomJoinPreflightError.WrongPassword => StatusCodes.Status401Unauthorized,
                    _ => StatusCodes.Status409Conflict,
                };
                return Results.Json(
                    new ErrorHttpResponse(joined.Message ?? "加入校验失败。"),
                    JsonOptions,
                    statusCode: status);
            }

            string host = ResolvePublicHost(ctx, options);
            int port = ResolvePublicTcpPort(tcpPortProvider, options);
            string? wsUrl = ResolvePublicWsUrl(ctx, options, wsEnabled);
            return Results.Json(
                new JoinRoomHttpResponse(host, port, joined.Room.RoomCode, wsUrl),
                JsonOptions);
        });

        app.MapDelete("/rooms/{code}", (string code, string? hostToken) =>
        {
            ManagedRoom? room = rooms.Find(code);
            if (room is null)
            {
                return Results.Json(
                    new ErrorHttpResponse("房间不存在或已关闭。"),
                    JsonOptions,
                    statusCode: StatusCodes.Status404NotFound);
            }

            if (!room.MatchesHostToken(hostToken))
            {
                return Results.Json(
                    new ErrorHttpResponse("hostToken 无效。"),
                    JsonOptions,
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            RoomSummary summary = room.ToSummary();
            if (summary.State != RoomLifecycleState.Created || summary.Players > 0)
            {
                return Results.Json(
                    new ErrorHttpResponse("仅允许取消尚未入座的房间。"),
                    JsonOptions,
                    statusCode: StatusCodes.Status409Conflict);
            }

            rooms.Close(code, "create-aborted");
            return Results.Json(new { closed = true }, JsonOptions);
        });

        app.MapGet("/rooms", (string? state) =>
        {
            RoomLifecycleState? filter = null;
            if (!string.IsNullOrWhiteSpace(state))
            {
                if (!HttpDtoMappers.TryParseApiState(state, out RoomLifecycleState parsed))
                {
                    return Results.Json(
                        new ErrorHttpResponse($"不支持的 state 参数：{state}"),
                        JsonOptions,
                        statusCode: StatusCodes.Status400BadRequest);
                }

                filter = parsed;
            }

            RoomListItemDto[] items = rooms.List(filter)
                .Select(s => new RoomListItemDto(
                    s.RoomCode,
                    s.Name,
                    HttpDtoMappers.ToApiState(s.State),
                    s.Players,
                    s.MaxPlayers,
                    s.HasPassword,
                    MatchRulesDto.FromRules(s.Rules)))
                .ToArray();
            return Results.Json(items, JsonOptions);
        });

        app.MapGet("/rooms/{code}", (string code, HttpContext ctx) =>
        {
            ManagedRoom? room = rooms.Find(code);
            if (room is null)
            {
                return Results.Json(
                    new ErrorHttpResponse("房间不存在或已关闭。"),
                    JsonOptions,
                    statusCode: StatusCodes.Status404NotFound);
            }

            RoomSummary s = room.ToSummary();
            string host = ResolvePublicHost(ctx, options);
            int port = ResolvePublicTcpPort(tcpPortProvider, options);
            string? wsUrl = ResolvePublicWsUrl(ctx, options, wsEnabled);
            return Results.Json(
                new RoomDetailDto(
                    s.RoomCode,
                    HttpDtoMappers.ToApiState(s.State),
                    s.Name,
                    s.Players,
                    s.MaxPlayers,
                    s.HasPassword,
                    MatchRulesDto.FromRules(s.Rules),
                    host,
                    port,
                    wsUrl),
                JsonOptions);
        });

        app.MapGet("/replays", (int? limit, string? roomCode) =>
        {
            int effectiveLimit = limit ?? 30;
            if (effectiveLimit is < 1 or > 100)
            {
                return Results.Json(
                    new ErrorHttpResponse("limit 必须在 1–100 之间。"),
                    JsonOptions,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            string? normalizedRoom = string.IsNullOrWhiteSpace(roomCode)
                ? null
                : RoomCodeGenerator.Normalize(roomCode);

            ReplayListItemDto[] items = replays.List(effectiveLimit, normalizedRoom)
                .Select(r => new ReplayListItemDto(
                    r.Id,
                    r.CreatedAtUtc,
                    r.RoomCode,
                    r.Players,
                    r.Size,
                    r.Completed))
                .ToArray();
            return Results.Json(items, JsonOptions);
        });

        app.MapPost("/replays/{id}/token", (string id) =>
        {
            if (!replays.TryGet(id, out _))
            {
                return Results.Json(
                    new ErrorHttpResponse("回放不存在。"),
                    JsonOptions,
                    statusCode: StatusCodes.Status404NotFound);
            }

            (string token, DateTimeOffset expiresAt) = tokens.Issue(id);
            string url = $"/replays/{Uri.EscapeDataString(id)}?token={Uri.EscapeDataString(token)}";
            return Results.Json(new ReplayTokenHttpResponse(token, expiresAt, url), JsonOptions);
        });

        app.MapGet("/replays/{id}", (string id, string? token, HttpContext ctx) =>
        {
            bool isRange = ctx.Request.Headers.ContainsKey("Range");
            if (!tokens.TryValidate(id, token, isRange))
            {
                return Results.Json(
                    new ErrorHttpResponse("回放下载 token 无效、已过期或已使用。"),
                    JsonOptions,
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            ReplayOpenStatus openStatus = replays.OpenRead(id, out Stream? stream, out _);
            if (openStatus == ReplayOpenStatus.NotFound)
            {
                return Results.Json(
                    new ErrorHttpResponse("回放文件不存在。"),
                    JsonOptions,
                    statusCode: StatusCodes.Status404NotFound);
            }

            if (openStatus == ReplayOpenStatus.Corrupted || stream is null)
            {
                stream?.Dispose();
                return Results.Json(
                    new ErrorHttpResponse("回放文件已损坏。"),
                    JsonOptions,
                    statusCode: StatusCodes.Status500InternalServerError);
            }

            return Results.File(
                stream,
                contentType: "application/octet-stream",
                fileDownloadName: $"{id}.mjr",
                enableRangeProcessing: true);
        });

        app.MapGet("/ws", async (HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsJsonAsync(
                    new ErrorHttpResponse("需要 WebSocket 升级请求。"),
                    JsonOptions);
                return;
            }

            if (acceptWebSocketConnection is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                await ctx.Response.WriteAsJsonAsync(
                    new ErrorHttpResponse("当前服务未启用 WebSocket 传输。"),
                    JsonOptions);
                return;
            }

            WebSocket ws = await ctx.WebSockets.AcceptWebSocketAsync();
            EndPoint remote = ctx.Connection.RemoteIpAddress is { } ip
                ? new IPEndPoint(ip, ctx.Connection.RemotePort)
                : new IPEndPoint(IPAddress.None, 0);
            var conn = new WebSocketConnection(ws, remote);
            try
            {
                using CancellationTokenRegistration abortReg = ctx.RequestAborted.Register(() => conn.Close("request-aborted"));
                if (!acceptWebSocketConnection(conn))
                {
                    conn.Close("host-stopped");
                    return;
                }

                await conn.ClosedTask.ConfigureAwait(false);
            }
            finally
            {
                conn.Close("ws-endpoint-exit");
            }
        });

        app.MapGet("/healthz", () =>
            Results.Json(
                new HealthzHttpResponse(
                    Ok: true,
                    Rooms: rooms.ActiveCount,
                    Version: AppVersion,
                    Protocol: $"p{ProtocolVersion.Value}-r{RulesVersion.Value}"),
                JsonOptions));

        return app;
    }

    private static string ResolvePublicHost(HttpContext ctx, ServerHttpOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.PublicHost))
        {
            return options.PublicHost.Trim();
        }

        string host = ctx.Request.Host.Host;
        return string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host;
    }

    private static int ResolvePublicTcpPort(Func<int> tcpPortProvider, ServerHttpOptions options)
    {
        if (options.PublicTcpPort is > 0 and <= 65535)
        {
            return options.PublicTcpPort.Value;
        }

        int bound = tcpPortProvider();
        return bound > 0 ? bound : options.TcpPort;
    }

    private static string? ResolvePublicWsUrl(HttpContext ctx, ServerHttpOptions options, bool wsEnabled)
    {
        if (!string.IsNullOrWhiteSpace(options.PublicWsUrl))
        {
            return options.PublicWsUrl.Trim();
        }

        if (!wsEnabled)
        {
            return null;
        }

        string? forwardedProto = ctx.Request.Headers["X-Forwarded-Proto"].FirstOrDefault();
        string? proto = null;
        if (!string.IsNullOrWhiteSpace(forwardedProto))
        {
            int comma = forwardedProto.IndexOf(',');
            proto = (comma >= 0 ? forwardedProto[..comma] : forwardedProto).Trim();
        }

        string scheme = string.Equals(proto, "https", StringComparison.OrdinalIgnoreCase)
            ? "wss"
            : string.Equals(proto, "http", StringComparison.OrdinalIgnoreCase)
                ? "ws"
                : ctx.Request.IsHttps ? "wss" : "ws";

        string authority;
        if (!string.IsNullOrWhiteSpace(options.PublicHost))
        {
            string configuredHost = options.PublicHost.Trim();
            bool hasPort = configuredHost.StartsWith('[')
                ? configuredHost.Contains("]:", StringComparison.Ordinal)
                : configuredHost.Contains(':', StringComparison.Ordinal);
            if (!hasPort
                && string.Equals(scheme, "ws", StringComparison.Ordinal)
                && ctx.Request.Host.Port is int reqPort and not 80)
            {
                authority = $"{configuredHost}:{reqPort}";
            }
            else
            {
                authority = configuredHost;
            }
        }
        else
        {
            authority = ctx.Request.Host.HasValue ? ctx.Request.Host.ToUriComponent() : "127.0.0.1";
        }

        return $"{scheme}://{authority}/ws";
    }

    private static bool TryReadJson<T>(Stream body, bool allowEmpty, out T? value, out string? error)
    {
        value = default;
        error = null;
        if (!body.CanSeek || body.Length == 0)
        {
            if (allowEmpty)
            {
                return true;
            }

            error = "请求体不能为空。";
            return false;
        }

        body.Position = 0;
        try
        {
            value = JsonSerializer.Deserialize<T>(body, JsonOptions);
            return true;
        }
        catch (JsonException ex)
        {
            error = $"JSON 解析失败：{ex.Message}";
            return false;
        }
    }
}
