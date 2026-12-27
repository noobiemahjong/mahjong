using Mahjong.Core.Content;
using Mahjong.Core.Protocol;
using Mahjong.Session.Network;
using Mahjong.Session.Network.Discovery;
using Mahjong.Session.Replay;

namespace Mahjong.Client.Network;

/// <summary>
/// 对局期连接与渲染上下文的单口（T-2c §4 D5）：大厅在 <c>LobbyChanged(Playing)</c> 时用
/// <see cref="Take"/> 把已握手连接移交过来，<c>LanGame</c> 只经 <see cref="Current"/> 取它。
/// 五个字段都是对局侧的只读输入：连接、座位、tick 率、内容目录与握手结果；
/// 移交后大厅不再订阅事件、不再 Ack，连接的生命周期归本类，<see cref="Dispose"/> 关闭它。
/// </summary>
public sealed class LanMatch : IDisposable
{
    private static LanMatch? s_current;

    private int _disposed;
    private LanConnection _connection;
    private SeatProfileEntry[]? _seatProfiles;
    private LobbyStatePayload? _latestLobbyState;

    /// <summary>由 <see cref="Take"/> 创建；外部不直接构造。</summary>
    /// <param name="connection">已从大厅移交的连接。</param>
    /// <param name="selfSeat">本连接座位 0–3。</param>
    /// <param name="tickRate">逻辑 tick 频率。</param>
    /// <param name="content">进程级内容目录。</param>
    /// <param name="welcome">握手结果。</param>
    /// <param name="candidate">加入时使用的房间候选（供断线重连）。</param>
    /// <param name="password">加入时使用的房间密码（供断线重连）。</param>
    /// <param name="role">本连接角色（0 玩家 / 1 观战）。</param>
    private LanMatch(
        LanConnection connection,
        byte selfSeat,
        int tickRate,
        ContentCatalog content,
        WelcomeMessage welcome,
        RoomCandidate? candidate,
        string password,
        byte role,
        SeatProfileEntry[]? seatProfiles,
        ReplayMode mode,
        string roomCode)
    {
        _connection = connection;
        SelfSeat = selfSeat;
        TickRate = tickRate;
        Content = content;
        Welcome = welcome;
        Candidate = candidate;
        Password = password;
        Role = role;
        _seatProfiles = seatProfiles;
        Mode = mode;
        RoomCode = roomCode;
    }

    /// <summary>对局连接；读循环已在大厅阶段启动，移交后继续。</summary>
    public LanConnection Connection => Volatile.Read(ref _connection);

    /// <summary>本连接座位 0–3；观战（255）不进对局场景。</summary>
    public byte SelfSeat { get; }

    /// <summary>逻辑 tick 频率（Welcome 的 tickRate）。</summary>
    public int TickRate { get; }

    /// <summary>进程级内容目录：渲染与握手哈希共用同一份。</summary>
    public ContentCatalog Content { get; }

    /// <summary>握手结果；<c>playerToken</c> 供 T-3 重连，不落盘。</summary>
    public WelcomeMessage Welcome { get; }

    /// <summary>加入时使用的房间候选；为空时不支持断线重连。</summary>
    public RoomCandidate? Candidate { get; }

    /// <summary>加入时使用的房间密码；仅驻留内存。</summary>
    public string Password { get; }

    /// <summary>连接角色：0 玩家 / 1 观战。</summary>
    public byte Role { get; }

    /// <summary>对局模式（局域网或公网），用于终局回放命名与列表区分。</summary>
    public ReplayMode Mode { get; }

    /// <summary>房间码；局域网单房可能为空串。</summary>
    public string RoomCode { get; }

    /// <summary>最近一次同步的四座档案快照；未收到时为 null。</summary>
    public SeatProfileEntry[]? SeatProfiles => Volatile.Read(ref _seatProfiles);

    /// <summary>更新四座档案快照。</summary>
    public void UpdateSeatProfiles(SeatProfileEntry[] profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        Volatile.Write(ref _seatProfiles, profiles);
    }

    /// <summary>最近一次同步的大厅态快照。</summary>
    public LobbyStatePayload? LatestLobbyState => _latestLobbyState;

    /// <summary>更新大厅态快照。</summary>
    public void UpdateLobbyState(LobbyStatePayload state) => _latestLobbyState = state;

    /// <summary>把活动连接移交回大厅而不关闭它，并结束本对局句柄。</summary>
    public LanConnection DetachConnectionForLobby()
    {
        Interlocked.Exchange(ref _disposed, 1);
        Interlocked.CompareExchange(ref s_current, null, this);
        return Volatile.Read(ref _connection);
    }

    /// <summary>用重连后的新连接替换当前连接，并异步释放旧连接。</summary>
    /// <param name="next">已完成握手并启动的新连接。</param>
    public void ReplaceConnection(LanConnection next)
    {
        ArgumentNullException.ThrowIfNull(next);
        LanConnection previous = Interlocked.Exchange(ref _connection, next);
        if (!ReferenceEquals(previous, next))
        {
            _ = DisposeConnectionAsync(previous);
        }
    }

    /// <summary>当前对局；未开局或已释放时为 null。</summary>
    public static LanMatch? Current => Volatile.Read(ref s_current);

    /// <summary>
    /// 从大厅移交连接并设为 <see cref="Current"/>；上一场对局（若有）随即释放。
    /// 大厅必须已完成握手且带内容目录，否则抛异常且不移交。
    /// </summary>
    /// <param name="lobby">已完成 <c>Welcome</c> 的大厅实例；移交后其 <c>Detach</c> 停订阅、不关连接。</param>
    /// <returns>新的对局上下文。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="lobby"/> 为 null。</exception>
    /// <exception cref="InvalidOperationException">大厅未带内容目录或尚未完成握手。</exception>
    public static LanMatch Take(NetworkLobby lobby)
    {
        ArgumentNullException.ThrowIfNull(lobby);

        ContentCatalog content = lobby.Content
            ?? throw new InvalidOperationException("大厅未携带内容目录，无法移交对局。");
        WelcomeMessage welcome = lobby.Welcome
            ?? throw new InvalidOperationException("大厅尚未完成握手，无法移交对局。");
        LanConnection connection = lobby.Detach();

        ReplayMode mode = Startup.ReturnToPublicRoom || lobby.JoinedCandidate?.WebSocketUri is not null
            ? ReplayMode.Online
            : ReplayMode.Lan;
        string roomCode = !string.IsNullOrWhiteSpace(Startup.PublicLobbyRoomCode)
            ? Startup.PublicLobbyRoomCode
            : (welcome.RoomCode ?? string.Empty);

        var match = new LanMatch(
            connection,
            welcome.SelfSeat,
            welcome.TickRate,
            content,
            welcome,
            lobby.JoinedCandidate,
            lobby.JoinedPassword,
            lobby.Role,
            lobby.SeatProfiles,
            mode,
            roomCode);
        LanMatch? previous = Interlocked.Exchange(ref s_current, match);
        previous?.Dispose();
        return match;
    }

    /// <summary>释放对局：清空 <see cref="Current"/>（仍是本实例时）并关闭连接；可重复调用。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Interlocked.CompareExchange(ref s_current, null, this);
        _ = DisposeConnectionAsync(Volatile.Read(ref _connection));
    }

    /// <summary>异步收尾连接：Godot 主线程不阻塞等网络任务。</summary>
    /// <returns>收尾任务。</returns>
    private static async Task DisposeConnectionAsync(LanConnection connection)
    {
        try
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (OperationCanceledException)
        {
        }
    }
}
