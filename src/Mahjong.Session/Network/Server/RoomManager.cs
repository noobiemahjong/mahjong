using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Crypto;
using Mahjong.Core.Protocol;
using Mahjong.Core.Rules;

namespace Mahjong.Session.Network;

/// <summary>
/// 公网多房间管理器：维护房间码表、建房/查询/加入预检/开局/关房与单泵线程生命周期推进。
/// 房间状态机：<c>Created(60s 宽限) → Waiting(10m 空置回收) → Playing(全真人离线立即销毁 D13) → Closed</c>；
/// 开启 <see cref="RoomManagerOptions.ReturnToLobbyOnGameEnd"/> 时终局复位回 <c>Waiting</c> 支持连开。
/// </summary>
public sealed class RoomManager : IDisposable
{
    private const int HostTokenBytes = 32;
    private const int MaxRoomNameLength = 32;
    private const int MaxPasswordLength = 64;

    private readonly ContentCatalog _content;
    private readonly TableCatalog _tables;
    private readonly ISessionHostFactory _sessions;
    private readonly TimeProvider _clock;
    private readonly Action<string> _log;
    private readonly RoomManagerOptions _options;
    private readonly Func<string> _codeGenerator;
    private readonly ISessionReplayHook? _replayHook;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, ManagedRoom> _rooms = new(StringComparer.Ordinal);
    private readonly List<ManagedRoom> _pumpScratch = [];
    private int _disposed;

    /// <summary>创建多房间管理器。</summary>
    public RoomManager(
        ContentCatalog content,
        TableCatalog tables,
        ISessionHostFactory sessions,
        TimeProvider clock,
        Action<string> log,
        RoomManagerOptions? options = null,
        Func<string>? codeGenerator = null,
        ISessionReplayHook? replayHook = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(log);
        _content = content;
        _tables = tables;
        _sessions = sessions;
        _clock = clock;
        _log = log;
        _options = options ?? new RoomManagerOptions();
        _codeGenerator = codeGenerator ?? RoomCodeGenerator.Generate;
        _replayHook = replayHook;
    }

    /// <summary>内容目录（供多房间路由校验 <c>contentHash</c>）。</summary>
    public ContentCatalog Content => _content;

    /// <summary>管理器配置。</summary>
    public RoomManagerOptions Options => _options;

    /// <summary>当前未关闭的活动房间数。</summary>
    public int ActiveCount
    {
        get
        {
            lock (_gate)
            {
                return _rooms.Count;
            }
        }
    }

    /// <summary>创建房间并分配 6 位房间码与 32B base64url <c>hostToken</c>。</summary>
    public RoomCreateResult Create(RoomCreateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return RoomCreateResult.Fail(RoomCreateError.InvalidRequest, "服务器已关闭。");
        }

        if (request.MaxPlayers is < 1 or > SeatDirectory.SeatCount)
        {
            return RoomCreateResult.Fail(RoomCreateError.InvalidRequest, "maxPlayers 必须在 1–4 之间。");
        }

        string password = request.Password ?? string.Empty;
        if (password.Length > MaxPasswordLength)
        {
            return RoomCreateResult.Fail(RoomCreateError.InvalidRequest, "密码过长。");
        }

        int spectatorLimit = request.SpectatorLimit ?? _options.SpectatorLimit;
        if (spectatorLimit is < 0 or > 254)
        {
            return RoomCreateResult.Fail(RoomCreateError.InvalidRequest, "spectatorLimit 必须在 0–254 之间。");
        }

        MatchRules rules;
        try
        {
            rules = request.Rules ?? MatchRules.FromContent(_content);
            rules.Validate();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return RoomCreateResult.Fail(RoomCreateError.InvalidRequest, $"玩法规则非法：{ex.Message}");
        }

        lock (_gate)
        {
            if (_rooms.Count >= _options.MaxRooms)
            {
                return RoomCreateResult.Fail(RoomCreateError.RoomLimitReached, "房间数量已达上限。");
            }

            string? roomCode = AllocateRoomCodeLocked();
            if (roomCode is null)
            {
                return RoomCreateResult.Fail(RoomCreateError.CodeConflict, "房间码生成冲突，请重试。");
            }

            string name = NormalizeRoomName(request.Name, roomCode);
            string hostToken = GenerateHostToken();
            var template = new SessionConfig(
                HumanSeat: null,
                BotCount: SeatDirectory.SeatCount,
                TickRate: Math.Max(1, _options.TickRate),
                TurnTimeoutTicks: _options.TurnTimeoutTicks,
                ResponseTimeoutTicks: _options.ResponseTimeoutTicks,
                GraceTicks: _options.GraceTicks,
                RoundContinueTimeoutTicks: _options.RoundContinueTimeoutTicks,
                Rules: rules);

            var hostOptions = new TcpSessionHostOptions(
                RoomCode: roomCode,
                Password: password,
                Template: template,
                Content: _content,
                Tables: _tables,
                SpectatorLimit: spectatorLimit,
                OmniscientSpectator: false,
                HandshakeTimeoutSeconds: _options.HandshakeTimeoutSeconds,
                ReturnToLobbyOnGameEnd: _options.ReturnToLobbyOnGameEnd,
                ReassignHostOnLeave: true,
                ReplayHook: _replayHook,
                EnablePresentationPacing: _options.EnablePresentationPacing);

            var host = new TcpSessionHost(hostOptions, _sessions, _clock, _log);
            var room = new ManagedRoom(
                roomCode,
                name,
                password,
                request.MaxPlayers,
                spectatorLimit,
                rules,
                hostToken,
                host,
                _clock.GetTimestamp(),
                _clock.GetUtcNow());

            _rooms.Add(roomCode, room);
            _log($"room-manager: created room={roomCode} maxPlayers={request.MaxPlayers} hasPassword={password.Length > 0}");
            return RoomCreateResult.Ok(room, hostToken);
        }
    }

    /// <summary>按房间码查找活动房间（大小写不敏感）。</summary>
    public ManagedRoom? Find(string? code)
    {
        string normalized = RoomCodeGenerator.Normalize(code);
        if (normalized.Length == 0)
        {
            return null;
        }

        lock (_gate)
        {
            return _rooms.TryGetValue(normalized, out ManagedRoom? room) && room.State != RoomLifecycleState.Closed
                ? room
                : null;
        }
    }

    /// <summary>HTTP 加入预检：校验房间存在、密码与容量；实际入座与 token 分配发生在 TCP 握手。</summary>
    public RoomJoinPreflightResult Join(string? code, string? password, byte role)
    {
        if (role is not (HandshakeRoles.Player or HandshakeRoles.Spectator))
        {
            return RoomJoinPreflightResult.Fail(RoomJoinPreflightError.InvalidRequest, "role 必须是 0（玩家）或 1（观战）。");
        }

        ManagedRoom? room = Find(code);
        if (room is null)
        {
            return RoomJoinPreflightResult.Fail(RoomJoinPreflightError.NotFound, "房间不存在或已关闭。");
        }

        if (room.Password.Length > 0 && !PasswordEquals(room.Password, password ?? string.Empty))
        {
            return RoomJoinPreflightResult.Fail(RoomJoinPreflightError.WrongPassword, "房间密码错误。");
        }

        RoomSummary summary = room.ToSummary();
        if (role == HandshakeRoles.Player)
        {
            if (summary.State == RoomLifecycleState.Playing)
            {
                return RoomJoinPreflightResult.Fail(RoomJoinPreflightError.AlreadyPlaying, "房间已开局。");
            }

            if (summary.Players >= room.MaxPlayers)
            {
                return RoomJoinPreflightResult.Fail(RoomJoinPreflightError.RoomFull, "房间已满。");
            }
        }
        else if (summary.Spectators >= room.SpectatorLimit)
        {
            return RoomJoinPreflightResult.Fail(RoomJoinPreflightError.SpectatorFull, "观战人数已满。");
        }

        return RoomJoinPreflightResult.Ok(summary);
    }

    /// <summary>HTTP 房主开局：校验 <paramref name="hostToken"/> 与大厅态，向房间宿主投递开局请求。</summary>
    public RoomStartResult Start(string? code, string? hostToken)
    {
        ManagedRoom? room = Find(code);
        if (room is null)
        {
            return RoomStartResult.Fail(RoomStartError.NotFound, "房间不存在或已关闭。");
        }

        if (!room.MatchesHostToken(hostToken))
        {
            return RoomStartResult.Fail(RoomStartError.Unauthorized, "hostToken 无效。");
        }

        RoomSummary summary = room.ToSummary();
        if (summary.State is not (RoomLifecycleState.Created or RoomLifecycleState.Waiting) || !room.Host.IsWaiting)
        {
            return RoomStartResult.Fail(RoomStartError.InvalidState, "房间当前状态不允许开局。");
        }

        if (summary.Players < 1)
        {
            return RoomStartResult.Fail(RoomStartError.InvalidState, "至少需要 1 名真人入座才能开局。");
        }

        room.Host.RequestStart();
        return RoomStartResult.Ok();
    }

    /// <summary>关闭指定房间并立即释放房间码；不存在或已关闭时返回 false。</summary>
    public bool Close(string? code, string reason = "closed")
    {
        string normalized = RoomCodeGenerator.Normalize(code);
        ManagedRoom? removed;
        lock (_gate)
        {
            if (!_rooms.Remove(normalized, out removed))
            {
                return false;
            }

            removed.State = RoomLifecycleState.Closed;
        }

        CloseRoomHost(removed, reason);
        return true;
    }

    /// <summary>列出房间摘要快照；可选按生命周期状态过滤。</summary>
    public IReadOnlyList<RoomSummary> List(RoomLifecycleState? stateFilter = null)
    {
        List<ManagedRoom> snapshot;
        lock (_gate)
        {
            snapshot = [.. _rooms.Values];
        }

        List<RoomSummary> result = [];
        foreach (ManagedRoom room in snapshot)
        {
            RoomSummary summary = room.ToSummary();
            if (summary.State == RoomLifecycleState.Closed)
            {
                continue;
            }

            if (stateFilter.HasValue && summary.State != stateFilter.Value)
            {
                continue;
            }

            result.Add(summary);
        }

        return result;
    }

    /// <summary>
    /// 推进所有活动房间一拍并执行生命周期迁移与超时回收；只在单泵线程或单测线程调用。
    /// </summary>
    public void PumpAll()
    {
        _pumpScratch.Clear();
        lock (_gate)
        {
            foreach (ManagedRoom room in _rooms.Values)
            {
                _pumpScratch.Add(room);
            }
        }

        long now = _clock.GetTimestamp();
        long frequency = _clock.TimestampFrequency;
        foreach (ManagedRoom room in _pumpScratch)
        {
            if (room.State == RoomLifecycleState.Closed)
            {
                continue;
            }

            room.Host.Pump();
            UpdateLifecycle(room, now, frequency);
        }
    }

    /// <summary>关闭全部房间并释放资源。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        List<ManagedRoom> remaining;
        lock (_gate)
        {
            remaining = [.. _rooms.Values];
            _rooms.Clear();
            foreach (ManagedRoom room in remaining)
            {
                room.State = RoomLifecycleState.Closed;
            }
        }

        foreach (ManagedRoom room in remaining)
        {
            CloseRoomHost(room, "server-shutdown");
        }
    }

    private void UpdateLifecycle(ManagedRoom room, long now, long frequency)
    {
        if (room.Host.IsClosed)
        {
            Close(room.RoomCode, "host-closed");
            return;
        }

        int humans = room.Host.ConnectedHumanCount;
        int lobbyPlayers = room.Host.LobbySnapshot.Players;
        switch (room.State)
        {
            case RoomLifecycleState.Created:
                if (humans > 0 || lobbyPlayers > 0)
                {
                    room.State = RoomLifecycleState.Waiting;
                    room.WaitingEmptySinceTimestamp = -1;
                    if (room.Host.IsPlaying)
                    {
                        room.State = RoomLifecycleState.Playing;
                    }
                }
                else if (ElapsedSeconds(room.CreatedTimestamp, now, frequency) >= _options.CreatedGraceSeconds)
                {
                    Close(room.RoomCode, "created-timeout");
                }

                break;

            case RoomLifecycleState.Waiting:
                if (room.Host.IsPlaying)
                {
                    room.State = RoomLifecycleState.Playing;
                    room.WaitingEmptySinceTimestamp = -1;
                    break;
                }

                if (humans == 0 && lobbyPlayers == 0)
                {
                    if (_options.WaitingIdleSeconds <= 0)
                    {
                        Close(room.RoomCode, "waiting-empty");
                        break;
                    }

                    long emptySince = room.WaitingEmptySinceTimestamp;
                    if (emptySince < 0)
                    {
                        room.WaitingEmptySinceTimestamp = now;
                    }
                    else if (ElapsedSeconds(emptySince, now, frequency) >= _options.WaitingIdleSeconds)
                    {
                        Close(room.RoomCode, "waiting-idle-timeout");
                    }
                }
                else
                {
                    room.WaitingEmptySinceTimestamp = -1;
                }

                break;

            case RoomLifecycleState.Playing:
                if (room.Host.IsWaiting)
                {
                    room.State = RoomLifecycleState.Waiting;
                    room.WaitingEmptySinceTimestamp = humans == 0 ? now : -1;
                    break;
                }

                // D13：开局后全部真人离线（含 3 真人 + 1 Bot）立即销毁房间并释放房间码与观战者。
                if (humans == 0)
                {
                    Close(room.RoomCode, "all-humans-offline");
                }

                break;
        }
    }

    private void CloseRoomHost(ManagedRoom room, string reason)
    {
        room.Host.RequestClose(reason);
        room.Host.Stop();
        _log($"room-manager: closed room={room.RoomCode} reason={reason}");
    }

    private string? AllocateRoomCodeLocked()
    {
        int attempts = Math.Max(1, _options.MaxCodeGenerationAttempts);
        for (int i = 0; i < attempts; i++)
        {
            string candidate = RoomCodeGenerator.Normalize(_codeGenerator());
            if (candidate.Length == RoomCodeGenerator.Length && !_rooms.ContainsKey(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static string NormalizeRoomName(string? name, string fallback)
    {
        string trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return fallback;
        }

        if (trimmed.Length > MaxRoomNameLength)
        {
            trimmed = trimmed[..MaxRoomNameLength];
            if (char.IsHighSurrogate(trimmed[^1]))
            {
                trimmed = trimmed[..^1];
            }
        }

        return trimmed;
    }

    private static string GenerateHostToken()
    {
        byte[] bytes = EntropySource.GetBytes(HostTokenBytes);
        return Base64Url.EncodeToString(bytes);
    }

    private static bool PasswordEquals(string expected, string actual)
    {
        byte[] expectedBytes = Encoding.UTF8.GetBytes(expected);
        byte[] actualBytes = Encoding.UTF8.GetBytes(actual);
        return expectedBytes.Length == actualBytes.Length
            && CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    private static double ElapsedSeconds(long startTimestamp, long nowTimestamp, long frequency) =>
        frequency <= 0 ? 0 : (double)(nowTimestamp - startTimestamp) / frequency;
}
