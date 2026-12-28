using System.Net;
using Godot;
using Mahjong.Core.Content;
using Mahjong.Core.Crypto;
using Mahjong.Core.Protocol;
using Mahjong.Client.Settings;
using Mahjong.Session.Network;
using Mahjong.Session.Network.Discovery;
using Mahjong.Session.Settings;

namespace Mahjong.Client.Network;

/// <summary>
/// 加入/观战模式的启动参数（T-2 §7）：目标 IPv4、游戏端口与角色。参数值在构造时校验。
/// </summary>
public sealed class LanJoinOptions
{
    /// <summary>缺省玩家名；协议 v1 没有改名界面。</summary>
    public const string DefaultPlayerName = "玩家";

    /// <summary>创建直连参数。</summary>
    /// <param name="address">房主 IPv4 地址。</param>
    /// <param name="gamePort">房主 TCP 游戏端口，1–65535。</param>
    /// <param name="role">0 玩家 / 1 观战。</param>
    /// <exception cref="ArgumentNullException"><paramref name="address"/> 为 null。</exception>
    /// <exception cref="ArgumentOutOfRangeException">端口越界或角色不是 0/1。</exception>
    public LanJoinOptions(IPAddress address, int gamePort, byte role)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentOutOfRangeException.ThrowIfLessThan(gamePort, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(gamePort, 65535);
        if (role != HandshakeRoles.Player && role != HandshakeRoles.Spectator)
        {
            throw new ArgumentOutOfRangeException(nameof(role), role, "角色必须是 0（玩家）或 1（观战）。");
        }

        Address = address;
        GamePort = gamePort;
        Role = role;
    }

    /// <summary>房主地址。</summary>
    public IPAddress Address { get; }

    /// <summary>房主 TCP 游戏端口。</summary>
    public int GamePort { get; }

    /// <summary>0 玩家 / 1 观战。</summary>
    public byte Role { get; }

    /// <summary>是否观战角色；观战的 <c>Welcome.selfSeat</c> 恒 255。</summary>
    public bool IsSpectator => Role == HandshakeRoles.Spectator;

    /// <summary>直连端点；单端点候选由此合成。</summary>
    public IPEndPoint EndPoint => new(Address, GamePort);
}

/// <summary>
/// 客户端大厅（T-2 §7、T-2c §3、D-M2-21）：经 <see cref="RoomJoinClient"/> 加入（三态），
/// <c>Welcome</c> 后打印一次 `LAN JOINED seat=&lt;n&gt;`，并把已握手连接交给 <see cref="LanConnection"/>
/// 独占读循环——本类只订阅它的事件、转发大厅命令，不再自己读帧。
/// <see cref="Detach"/> 把连接移交对局（<see cref="LanMatch"/>），此后本类不再订阅、不 Ack、不关连接；
/// <see cref="DisposeAsync"/> 只在未移交时释放连接。
/// 事件在网络线程触发；订阅方（UI）自己 <c>Callable.From(...).CallDeferred()</c> 回主线程。
/// </summary>
public sealed class NetworkLobby : IAsyncDisposable
{
    /// <summary>加入成功标记前缀；座位取 <c>Welcome.selfSeat</c>（观战 255，T-5 §1）。</summary>
    public const string JoinedMarkerPrefix = "LAN JOINED seat=";

    /// <summary>加入被本端取消时回给调用方的失败原因，不上界面。</summary>
    private const string CancelledReason = "cancelled";

    /// <summary>缺省 tick 率，与房主模板一致；直连候选没有发现应答可读。</summary>
    private const byte DefaultTickRate = 10;

    /// <summary>直连候选的房间名与房主名：没有发现应答，只用于列表文案。</summary>
    private const string DirectRoomName = "直连房间";

    private readonly TimeProvider _clock = TimeProvider.System;
    private readonly RoomJoinClient _joiner;
    private readonly CancellationTokenSource _cts = new();
    private readonly CancellationToken _token;
    private readonly object _lifecycleGate = new();
    private int _disposed;

    private LanConnection? _connection;
    private RoomList? _roomList;
    private string? _closeReason;

    /// <summary>创建大厅客户端；加入前不建立任何连接。</summary>
    /// <param name="role">0 玩家 / 1 观战；决定 Hello 的 role 与 <c>LAN JOINED</c> 的座位值。</param>
    /// <param name="content">内容目录：同时提供进程级单例给对局渲染与握手哈希；null 时 Hello 懒加载。</param>
    /// <param name="contentHash">内容哈希 32 字节；省略时取 <paramref name="content"/> 的哈希，再省略则懒加载。</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="role"/> 不是 0/1。</exception>
    public NetworkLobby(
        byte role = HandshakeRoles.Player,
        ContentCatalog? content = null,
        ReadOnlyMemory<byte>? contentHash = null)
    {
        if (role != HandshakeRoles.Player && role != HandshakeRoles.Spectator)
        {
            throw new ArgumentOutOfRangeException(nameof(role), role, "角色必须是 0（玩家）或 1（观战）。");
        }

        Role = role;
        Content = content;
        _token = _cts.Token;
        ReadOnlyMemory<byte>? hash = contentHash ?? content?.ContentHash;
        _joiner = new RoomJoinClient(new TcpTransport(), _clock, hash, ClientWebSocketConnector.ConnectAsync);
    }

    /// <summary>收到 Welcome：加入成功，参数是服务端回写的座位与 token。</summary>
    public event Action<WelcomeMessage>? Joined;

    /// <summary>被服务端 Reject：参数是 0–7 的 reason。</summary>
    public event Action<byte>? Rejected;

    /// <summary>连接/握手失败：参数是人类可读原因，不上线。</summary>
    public event Action<string>? Failed;

    /// <summary>收到 <c>Sync kind 4</c> 大厅态（五字段，T-2 §3）。</summary>
    public event Action<LobbyStatePayload>? LobbyChanged;

    /// <summary>收到 <c>Sync kind 5</c> 四座档案快照。</summary>
    public event Action<SeatProfileEntry[]>? SeatProfilesChanged;

    /// <summary>读循环结束（对端关闭、坏帧、失步或本端释放）；关闭原因见 <see cref="CloseReason"/>。</summary>
    public event Action? Closed;

    /// <summary>本连接的角色：0 玩家 / 1 观战。</summary>
    public byte Role { get; }

    /// <summary>构造时传入的内容目录；未传为 null（对局移交要求非 null）。</summary>
    public ContentCatalog? Content { get; }

    /// <summary>本连接座位 0–3；观战或未加入时为 255。</summary>
    public byte SelfSeat { get; private set; } = byte.MaxValue;

    /// <summary>握手结果；未加入时为 null。</summary>
    public WelcomeMessage? Welcome { get; private set; }

    /// <summary>最近一次 <c>Sync kind 4</c> 大厅态；未收到时为 null。</summary>
    public LobbyStatePayload? Lobby { get; private set; }

    /// <summary>最近一次 <c>Sync kind 5</c> 四座档案；未收到时为 null。</summary>
    public SeatProfileEntry[]? SeatProfiles { get; private set; }

    /// <summary>加入成功时使用的房间候选（供局域网对局断线重连）。</summary>
    public RoomCandidate? JoinedCandidate { get; private set; }

    /// <summary>加入成功时使用的房间密码（供局域网对局断线重连）。</summary>
    public string JoinedPassword { get; private set; } = string.Empty;

    /// <summary>加入成功后的活动连接；未加入、已移交或已释放时为 null。</summary>
    public LanConnection? Connection => _connection;

    /// <summary>关闭原因；未关闭时为 null（<c>desync</c>/<c>protocol-error</c>/<c>heartbeat-timeout</c> 等）。</summary>
    public string? CloseReason => _closeReason ?? _connection?.CloseReason;

    /// <summary>
    /// 直连加入（<c>--join</c>/<c>--spectate</c>）：用单端点候选走 <see cref="RoomJoinClient"/>，
    /// 因此端点预算 2s、总预算 5s、房间码为空（单房）。
    /// </summary>
    /// <param name="options">目标地址、端口与角色；角色与本实例的角色一致。</param>
    /// <param name="password">房间密码；无密码为空串。</param>
    /// <param name="cancellationToken">外部取消令牌。</param>
    /// <returns>加入三态结果。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> 或 <paramref name="password"/> 为 null。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> 的角色与本实例不同。</exception>
    public Task<RoomJoinResult> JoinAsync(
        LanJoinOptions options,
        string password,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(password);
        if (options.Role != Role)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.Role, "角色必须与本实例一致。");
        }

        return JoinCandidateAsync(CreateDirectCandidate(options), password, cancellationToken);
    }

    /// <summary>
    /// 按候选加入（发现或手输的 <see cref="RoomCandidate"/>）：三态结果照原样返回，
    /// 成功时建 <see cref="LanConnection"/> 并由它接手读循环，同时打印一次 <c>LAN JOINED</c>。
    /// </summary>
    /// <param name="candidate">房间候选；<c>RoomCode</c> 回填 Hello。</param>
    /// <param name="password">房间密码；无密码为空串。</param>
    /// <param name="cancellationToken">外部取消令牌。</param>
    /// <returns>加入三态结果。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="candidate"/> 或 <paramref name="password"/> 为 null。</exception>
    public async Task<RoomJoinResult> JoinCandidateAsync(
        RoomCandidate candidate,
        string password,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(password);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        // 在途加入随本实例释放一起取消：场景退出后不再打印 LAN JOINED、也不再起读循环。
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _token);
        ClientSettingsData profile = ClientSettings.Current;
        RoomJoinResult result = await _joiner
            .JoinAsync(
                candidate,
                new RoomJoinRequest(
                    profile.PlayerName,
                    password,
                    profile.AvatarId,
                    Role,
                    PlayerToken: null,
                    VoiceGender: VoiceGenders.FromSetting(profile.VoiceGender)),
                linked.Token)
            .ConfigureAwait(false);

        // 加入与释放竞争时以本端取消为准：交还连接所有权，不进入已释放的读循环。
        if (_token.IsCancellationRequested)
        {
            if (result.Connection is { } cancelledConnection)
            {
                await cancelledConnection.DisposeAsync().ConfigureAwait(false);
            }

            return RoomJoinResult.Failed(CancelledReason, 0);
        }

        IConnection? abandoned = null;
        switch (result.Status)
        {
            case RoomJoinStatus.Joined when result.Welcome is { } welcome && result.Connection is { } connection:
                // 发布连接都在生命周期锁内完成；释放流程持同一把锁取连接，
                // 因此取消后不会再把连接挂到已释放实例上（U6-r2-2）。
                lock (_lifecycleGate)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        abandoned = connection;
                    }
                    else
                    {
                        var lan = new LanConnection(connection, welcome);
                        lan.Closed += OnConnectionClosed;
                        lan.SyncReceived += OnSyncReceived;
                        _connection = lan;
                        SelfSeat = welcome.SelfSeat;
                        Welcome = welcome;
                        JoinedCandidate = candidate;
                        JoinedPassword = password;
                        lan.Start();
                        GD.Print(JoinedMarkerPrefix + welcome.SelfSeat.ToString());
                    }
                }

                if (abandoned is not null)
                {
                    await abandoned.DisposeAsync().ConfigureAwait(false);
                    return RoomJoinResult.Failed(CancelledReason, 0);
                }

                Joined?.Invoke(welcome);
                break;

            case RoomJoinStatus.Rejected:
                Rejected?.Invoke(result.RejectReason);
                break;

            default:
                Failed?.Invoke(result.FailureReason ?? "connect-failed");
                break;
        }

        return result;
    }
    /// <summary>
    /// 接 T-1 的 <see cref="RoomList"/> 接缝：订阅 <c>JoinRequested</c>，加入结果回写
    /// <c>RoomList.OnConnectResult</c>（经 <c>CallDeferred</c> 回主线程）。重复调用会先解绑旧列表。
    /// </summary>
    /// <param name="roomList">房间列表控制；传 null 只解绑。</param>
    public void AttachRoomList(RoomList? roomList)
    {
        RoomList? previous = Interlocked.Exchange(ref _roomList, roomList);
        if (ReferenceEquals(previous, roomList))
        {
            return;
        }

        if (previous is not null)
        {
            previous.JoinRequested -= OnJoinRequested;
        }

        if (roomList is not null)
        {
            roomList.JoinRequested += OnJoinRequested;
        }
    }

    /// <summary>发送返回房间通知（verb 7, slot 3）：大结算后切回大厅时清除自身结算中状态。</summary>
    public void SendReturnToLobby()
    {
        if (Role != HandshakeRoles.Player)
        {
            return;
        }

        SendLobbyCommand(LobbyVerbs.Ready, LobbyVerbs.ReadySlotReturnToLobby);
    }

    /// <summary>发送大厅 Ready（verb 7）：观战不发按钮命令；经 <see cref="LanConnection"/> 直写 Command 帧，重复发送幂等。</summary>
    /// <param name="ready">true 设为准备，false 取消准备。</param>
    public void SendReady(bool ready = true)
    {
        // 观战的 selfSeat 恒 255，宿主侧一律按 seat-not-bound 断开；角色早退让任何调用方都发不出这条命令。
        if (Role != HandshakeRoles.Player)
        {
            return;
        }

        SendLobbyCommand(LobbyVerbs.Ready, ready ? LobbyVerbs.ReadySlotSet : LobbyVerbs.ReadySlotCancel);
    }

    /// <summary>发送大厅 Start（verb 6）：观战不发按钮命令；仅房主座有效，非房主发送被服务端忽略。</summary>
    public void SendStart()
    {
        if (Role != HandshakeRoles.Player)
        {
            return;
        }

        SendLobbyCommand(LobbyVerbs.Start);
    }

    /// <summary>从已结束对局的 <see cref="LanMatch"/> 接管活动连接返回房间大厅，不关闭、不重启读循环。</summary>
    /// <param name="match">当前对局上下文。</param>
    /// <returns>接管后的大厅实例。</returns>
    public static NetworkLobby Adopt(LanMatch match)
    {
        ArgumentNullException.ThrowIfNull(match);
        LanConnection connection = match.DetachConnectionForLobby();
        var lobby = new NetworkLobby(match.Role, match.Content)
        {
            _connection = connection,
            SelfSeat = match.SelfSeat,
            Welcome = match.Welcome,
            Lobby = match.LatestLobbyState,
            SeatProfiles = match.SeatProfiles,
            JoinedCandidate = match.Candidate,
            JoinedPassword = match.Password,
        };
        connection.Closed += lobby.OnConnectionClosed;
        connection.SyncReceived += lobby.OnSyncReceived;
        return lobby;
    }

    /// <summary>
    /// 把已握手连接移交对局：返回同一个 <see cref="LanConnection"/>，本类此后不再订阅它的事件、
    /// 也不再转发大厅命令；<b>不关闭连接</b>，<see cref="DisposeAsync"/> 因此在移交后不再释放它。
    /// </summary>
    /// <returns>交出的连接；读循环与心跳仍在运行。</returns>
    /// <exception cref="ObjectDisposedException">本实例已释放。</exception>
    /// <exception cref="InvalidOperationException">尚未加入房间，没有可移交的连接。</exception>
    public LanConnection Detach()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        LanConnection connection;
        lock (_lifecycleGate)
        {
            connection = _connection ?? throw new InvalidOperationException("尚未加入房间，没有可移交的连接。");
            connection.Closed -= OnConnectionClosed;
            connection.SyncReceived -= OnSyncReceived;
            _connection = null;
        }

        AttachRoomList(null);
        return connection;
    }

    /// <summary>停止列表订阅并释放连接；已移交时只释放本对象（连接归对局）。可重复调用。</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        AttachRoomList(null);
        _cts.Cancel();

        // 与发布共用同一把锁：连接要么被本对象取走释放，要么已在 Detach 时移交。
        LanConnection? connection;
        lock (_lifecycleGate)
        {
            connection = _connection;
            _connection = null;
        }

        if (connection is not null)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }

        _cts.Dispose();
    }

    /// <summary>直连候选：单端点、本机版本常量、空房间码、16 字节房间身份。</summary>
    private static RoomCandidate CreateDirectCandidate(LanJoinOptions options)
    {
        IPEndPoint endPoint = options.EndPoint;
        return new RoomCandidate(
            endPoint,
            LanHostOptions.SingleRoomCode,
            DirectRoomName,
            string.Empty,
            0,
            4,
            (ushort)options.GamePort,
            ProtocolVersion.Value,
            RulesVersion.Value,
            ReadOnlyMemory<byte>.Empty,
            DefaultTickRate,
            false,
            false,
            true,
            string.Empty,
            TimeProvider.System.GetTimestamp())
        {
            RoomId = EntropySource.GetBytes(16),
            EndPoints = new[] { endPoint },
        };
    }

    /// <summary>房间列表的加入意图：转成一次异步加入，结果回写列表。</summary>
    private void OnJoinRequested(RoomCandidate candidate, string password) =>
        _ = JoinFromRoomListAsync(candidate, password);

    private async Task JoinFromRoomListAsync(RoomCandidate candidate, string password)
    {
        RoomJoinResult result;
        try
        {
            result = await JoinCandidateAsync(candidate, password, _token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception)
        {
            GD.PrintErr("加入失败：" + exception.Message);
            result = new RoomJoinResult(RoomJoinStatus.Failed, null, 0, exception.Message, 0, null);
        }

        RoomList? roomList = _roomList;
        if (roomList is null)
        {
            return;
        }

        bool welcome = result.Status == RoomJoinStatus.Joined;
        string? reason = welcome ? null : Describe(result);
        Callable.From(() => roomList.OnConnectResult(welcome, reason)).CallDeferred();
    }

    /// <summary>三态结果的中文文案，只上界面不上线。</summary>
    private static string Describe(RoomJoinResult result) => result.Status switch
    {
        RoomJoinStatus.Rejected => RejectReasonTexts.Describe(result.RejectReason),
        RoomJoinStatus.Failed => string.IsNullOrWhiteSpace(result.FailureReason)
            ? "连接失败"
            : "连接失败：" + result.FailureReason,
        _ => "已加入房间",
    };

    /// <summary>直写一条大厅命令帧；未加入或连接已关时只打一行错误、不抛。</summary>
    /// <param name="verb">大厅动词 6/7。</param>
    /// <param name="slot">Ready 命令的目标标志（0 准备 / 1 取消准备）。</param>
    private void SendLobbyCommand(byte verb, ushort slot = 0)
    {
        LanConnection? connection = _connection;
        if (connection is null || !connection.IsOpen)
        {
            GD.PrintErr("尚未加入房间，大厅命令未发送。");
            return;
        }

        _ = connection.SendLobbyCommandAsync(verb, _token, slot);
    }

    /// <summary>连接层关闭：记下原因，再向 UI 抛 <see cref="Closed"/>。</summary>
    /// <param name="reason">连接层关闭原因，经 <see cref="CloseReason"/> 暴露。</param>
    private void OnConnectionClosed(string reason)
    {
        _closeReason = reason;
        Closed?.Invoke();
    }

    /// <summary>Sync：解析 kind 4（大厅态）与 kind 5（四座档案）。</summary>
    /// <param name="kind">kind 字节。</param>
    /// <param name="payload">kind 之后的载荷。</param>
    private void OnSyncReceived(byte kind, ReadOnlyMemory<byte> payload)
    {
        if (kind == SyncKinds.Lobby && LobbyStatePayload.TryRead(payload.Span, out LobbyStatePayload lobby))
        {
            Lobby = lobby;
            LobbyChanged?.Invoke(lobby);
            return;
        }

        if (kind == SyncKinds.SeatProfiles && SeatProfilesCodec.TryReadPayload(payload.Span, out SeatProfileEntry[] profiles))
        {
            SeatProfiles = profiles;
            SeatProfilesChanged?.Invoke(profiles);
        }
    }
}

