using Godot;
using Mahjong.Core.Content;
using Mahjong.Core.Crypto;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Protocol;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Session.Network.Discovery;
using Mahjong.Session.Sync;

namespace Mahjong.Client.Network;

/// <summary>
/// 房主模式的启动参数（T-2 §7、D-M2-49）：房间码、发现端口与游戏端口。
/// 参数值在构造时校验：房间码非法抛 <see cref="ArgumentOutOfRangeException"/>，端口越界同抛。
/// </summary>
public sealed class LanHostOptions
{
    /// <summary>发现端口缺省值的唯一来源（T-1 §1）。</summary>
    public const int DefaultDiscoveryPort = LanDiscoveryResponder.DefaultDiscoveryPort;

    /// <summary>单房模式的房间码：空串表示不校验房间码。</summary>
    public const string SingleRoomCode = "";

    /// <summary>缺省房间名：创建面板未填时进发现应答。</summary>
    public const string DefaultRoomName = "局域网房间";

    /// <summary>房主模式的逻辑 tick 率（20Hz，缩短服务端等拍排队延迟）。</summary>
    internal const int TickRate = 20;

    /// <summary>创建房主模式的启动参数。</summary>
    /// <param name="roomCode">房间码：空串（单房）或 6 个 0x20–0x7E 的可见 ASCII 字符。</param>
    /// <param name="discoveryPort">UDP 发现端口，1–65535。</param>
    /// <param name="gamePort">TCP 游戏端口，1–65535。</param>
    /// <param name="roomName">房间名；只进发现应答，不影响握手。</param>
    /// <param name="password">房间密码；空串表示无密码。</param>
    /// <param name="rules">房间玩法规则（null 使用内容默认）。</param>
    /// <exception cref="ArgumentNullException"><paramref name="roomName"/> 或 <paramref name="password"/> 为 null。</exception>
    /// <exception cref="ArgumentOutOfRangeException">房间码不是空串且不是 6 个可见 ASCII 字符，或端口越界。</exception>
    public LanHostOptions(string roomCode, int discoveryPort, int gamePort, string roomName = DefaultRoomName, string password = "", MatchRules? rules = null)
    {
        ArgumentNullException.ThrowIfNull(roomName);
        ArgumentNullException.ThrowIfNull(password);
        ValidateRoomCode(roomCode);
        ArgumentOutOfRangeException.ThrowIfLessThan(discoveryPort, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(discoveryPort, 65535);
        ArgumentOutOfRangeException.ThrowIfLessThan(gamePort, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(gamePort, 65535);
        rules?.Validate();

        RoomCode = roomCode;
        RoomName = roomName;
        DiscoveryPort = discoveryPort;
        GamePort = gamePort;
        Password = password;
        Rules = rules;
    }

    /// <summary>房间码；空串表示单房（应答写 6 个 0）。</summary>
    public string RoomCode { get; }

    /// <summary>房间名；只进发现应答，不参与握手。</summary>
    public string RoomName { get; }

    /// <summary>房间密码；空串表示无密码。</summary>
    public string Password { get; }

    /// <summary>UDP 发现端口。</summary>
    public int DiscoveryPort { get; }

    /// <summary>TCP 游戏端口。</summary>
    public int GamePort { get; }

    /// <summary>本房玩法规则（D29）；为 null 时取内容目录默认规则。</summary>
    public MatchRules? Rules { get; }

    /// <summary>房主缺省会话模板：四 Bot、无真人座位，20Hz 下超时与宽限等比 ×2 保持现实秒数不变；大厅开局时按已加入座位派生最终配置。</summary>
    internal SessionConfig CreateTemplate() => new(
        null,
        4,
        TickRate,
        TurnTimeoutTicks: 1200,
        ResponseTimeoutTicks: 300,
        GraceTicks: 600,
        RoundContinueTimeoutTicks: 500,
        Rules: Rules);

    /// <summary>校验房间码：空串或 6 个 0x20–0x7E 的可见 ASCII 字符。</summary>
    /// <param name="roomCode">待校验的房间码。</param>
    /// <exception cref="ArgumentNullException"><paramref name="roomCode"/> 为 null。</exception>
    /// <exception cref="ArgumentOutOfRangeException">不是空串且不是 6 个可见 ASCII 字符。</exception>
    public static void ValidateRoomCode(string roomCode)
    {
        ArgumentNullException.ThrowIfNull(roomCode);
        if (roomCode.Length == 0)
        {
            return;
        }

        if (roomCode.Length != 6)
        {
            throw new ArgumentOutOfRangeException(
                nameof(roomCode),
                roomCode,
                "房间码必须是空串或 6 个 0x20-0x7E 的可见 ASCII 字符。");
        }

        foreach (char character in roomCode)
        {
            if (character is < (char)0x20 or > (char)0x7E)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(roomCode),
                    roomCode,
                    "房间码只能是 0x20-0x7E 的可见 ASCII 字符。");
            }
        }
    }
}

/// <summary>
/// 房主模式（T-2 §7、T-2c §4 D5）：装配 <see cref="TcpSessionHost"/> 与 <see cref="LanDiscoveryResponder"/>，
/// 先 <c>Bind</c> 再 <c>Start</c>（监听成功即打印一次 `LAN HOST READY port=&lt;p&gt;`），发现应答可延后到
/// <see cref="BeginAdvertising"/> 再起——房主客户端 <c>Joined</c> 之后才广播，避免列表把自己算成可加入的远端。
/// 宿主线程、会话与连接生命周期全在 <see cref="TcpSessionHost"/> 内；本类只管组装、标记与释放。
/// </summary>
public sealed class LanHostMode : IAsyncDisposable
{
    /// <summary>房主就绪标记前缀；端口为游戏监听端口（T-5 §1）。</summary>
    public const string ReadyMarkerPrefix = "LAN HOST READY port=";

    /// <summary>房主名，只进发现应答；房间名来自 <see cref="LanHostOptions.RoomName"/>。</summary>
    private const string HostNameText = "房主";

    /// <summary>就绪标记的进程级守卫：无论 Start 被调用几次，标记只打印一次（C13）。</summary>
    private static int _readyPrinted;

    private readonly LanHostOptions _options;
    private readonly ClientRoomAdvertisement _advertisement;
    private LanDiscoveryResponder? _responder;
    private int _advertising;

    private LanHostMode(
        TcpSessionHost host,
        LanHostOptions options,
        ContentCatalog content,
        ClientRoomAdvertisement advertisement)
    {
        Host = host;
        _options = options;
        Content = content;
        _advertisement = advertisement;
    }

    /// <summary>已启动的 TCP 会话宿主；后续档位（T-3/T-5）经它接线大厅与观战。</summary>
    public TcpSessionHost Host { get; }

    /// <summary>实际监听的游戏端口；<c>Bind(0)</c> 时是系统分配的端口。</summary>
    public int GamePort => Host.Port;

    /// <summary>本进程唯一的内容目录：宿主会话、握手哈希与房主客户端渲染共用同一份。</summary>
    public ContentCatalog Content { get; }

    /// <summary>
    /// 以本进程内新加载的内容目录启动房主，等价于 <c>Start(options, ContentCatalog.Load(ContentPaths.Resolve()))</c>。
    /// </summary>
    /// <param name="options">已校验的房间码与两个端口。</param>
    /// <returns>已启动的房主模式句柄；调用方负责释放。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> 为 null。</exception>
    /// <exception cref="ContentLoadException">内容目录或查表加载失败。</exception>
    /// <exception cref="System.Net.Sockets.SocketException">游戏端口绑定失败。</exception>
    public static LanHostMode Start(LanHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return Start(options, ContentCatalog.Load(ClientContentPaths.Resolve()));
    }

    /// <summary>
    /// 组装并启动房主：查表加载 → 宿主 <c>Bind</c>+<c>Start</c> → 打印一次 `LAN HOST READY port=&lt;p&gt;` →
    /// （未延后时）起发现应答。监听失败抛异常，由调用方决定退出码（T-5：Bind 失败退 1）。
    /// </summary>
    /// <param name="options">已校验的房间码与两个端口。</param>
    /// <param name="content">进程级内容目录；宿主会话与握手哈希共用，本方法不重新加载。</param>
    /// <param name="deferAdvertising">为 true 时不在这里起发现应答，等 <see cref="BeginAdvertising"/>。</param>
    /// <returns>已启动的房主模式句柄；调用方负责释放。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> 或 <paramref name="content"/> 为 null。</exception>
    /// <exception cref="InvalidOperationException">发现端口启动失败（未延后时，端口占用/地址不可用/权限不足）。</exception>
    /// <exception cref="ContentLoadException">查表加载失败。</exception>
    /// <exception cref="System.Net.Sockets.SocketException">游戏端口绑定失败。</exception>
    public static LanHostMode Start(LanHostOptions options, ContentCatalog content, bool deferAdvertising = false)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(content);

        string contentDirectory = ClientContentPaths.Resolve();
        TableCatalog tables = TableCatalog.Load(Path.Combine(contentDirectory, "tables"));

        var hostOptions = new TcpSessionHostOptions(
            options.RoomCode,
            options.Password,
            options.CreateTemplate(),
            content,
            tables,
            ReturnToLobbyOnGameEnd: true,
            EnablePresentationPacing: true);
        var host = new TcpSessionHost(hostOptions, new HostSessionFactory(), TimeProvider.System, LogLine);
        try
        {
            host.Bind(options.GamePort);
            host.Start();
        }
        catch
        {
            host.Stop();
            throw;
        }

        var advertisement = new ClientRoomAdvertisement(
            options.RoomCode,
            options.RoomName,
            HostNameText,
            content,
            options.Password.Length > 0);
        advertisement.SetGamePort(host.Port);

        // READY 以「监听成功」为终点：发现端口冲突要到 BeginAdvertising 才暴露，届时调用方打 LAN HOST FAILED 退 1。
        if (Interlocked.Exchange(ref _readyPrinted, 1) == 0)
        {
            GD.Print(ReadyMarkerPrefix + host.Port.ToString());
        }

        var mode = new LanHostMode(host, options, content, advertisement);
        if (!deferAdvertising)
        {
            try
            {
                mode.BeginAdvertising();
            }
            catch
            {
                host.Stop();
                throw;
            }
        }

        return mode;
    }

    /// <summary>
    /// 起 UDP 发现应答：延后启动的唯一出口，重复调用幂等；失败抛 <see cref="InvalidOperationException"/>，
    /// 由调用方打一行 stderr 并退 1（T-5 §1 的 LAN HOST FAILED 契约）。
    /// </summary>
    /// <exception cref="InvalidOperationException">发现端口启动失败（端口占用/地址不可用/权限不足）。</exception>
    public void BeginAdvertising()
    {
        if (Interlocked.Exchange(ref _advertising, 1) != 0)
        {
            return;
        }

        var responder = new LanDiscoveryResponder(_options.DiscoveryPort, _advertisement);
        DiscoveryStartResult started = responder.Start();
        if (!started.Started)
        {
            responder.Dispose();
            Volatile.Write(ref _advertising, 0);
            throw new InvalidOperationException(
                $"发现端口 {_options.DiscoveryPort} 启动失败：{started.Error}。");
        }

        _responder = responder;
    }

    /// <summary>
    /// 同步发现应答里的房间人数与对局状态（T-1 §1 的 <c>Players</c>/<c>IsPlaying</c>）。
    /// 宿主未公开大厅快照，故房主客户端在自己的大厅事件里调用：<c>LobbyChanged</c> 时传
    /// <c>(payload.Players, payload.State == LobbyStates.Playing)</c>，否则发现列表的这两列为恒 0。
    /// </summary>
    /// <param name="players">已加入的玩家数 0–4。</param>
    /// <param name="isPlaying">房间是否在对局中。</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="players"/> 大于 4。</exception>
    public void SetAdvertisement(byte players, bool isPlaying) =>
        _advertisement.Update(players, isPlaying);

    /// <summary>大厅设置透传（T-2 §3、D-M2-45）：仅 Waiting 期生效，改后由宿主在下一拍重发大厅态。</summary>
    /// <param name="spectatorLimit">新观战上限 0–254；null 表示不改。</param>
    /// <param name="omniscientSpectator">是否全知观战；null 表示不改。</param>
    /// <returns>当前处于 Waiting 且参数合法返回 true。</returns>
    public bool TryUpdateLobbySettings(int? spectatorLimit, bool? omniscientSpectator) =>
        Host.TryUpdateLobbySettings(spectatorLimit, omniscientSpectator);

    /// <summary>停止 UDP 发现应答，可重复调用。</summary>
    public void StopAdvertising()
    {
        Interlocked.Exchange(ref _responder, null)?.Dispose();
        Volatile.Write(ref _advertising, 0);
    }

    /// <summary>先停发现应答再停宿主；可重复调用。</summary>
    public async ValueTask DisposeAsync()
    {
        StopAdvertising();
        await Host.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>宿主日志走 stderr：stdout 只留标记行与界面文本（T-5 §1）。</summary>
    private static void LogLine(string line) => GD.PrintErr(line);

    /// <summary>会话工厂适配：宿主只经 <see cref="ISessionHostFactory"/> 建同构权威会话。</summary>
    private sealed class HostSessionFactory : ISessionHostFactory
    {
        /// <summary>建会话但不启动，交给大厅 Start 路径启动。</summary>
        public GameSession Create(
            SessionConfig config,
            ContentCatalog content,
            TableCatalog tables,
            ulong seed,
            ISyncRecorder? recorder,
            string replayId) =>
            NetworkSessionFactory.Create(config, content, tables, seed, recorder, replayId);

        /// <summary>建会话并可选挂接服务端表现节奏接收器。</summary>
        public GameSession Create(
            SessionConfig config,
            ContentCatalog content,
            TableCatalog tables,
            ulong seed,
            ISyncRecorder? recorder,
            string replayId,
            IPresentationSink? presentation) =>
            NetworkSessionFactory.Create(config, content, tables, seed, recorder, replayId, presentation: presentation);
    }
}

/// <summary>
/// 房主进程侧的发现应答快照（T-1 §1）：字段由承载进程提供，发现层只读。
/// 房间身份 16 字节在构造时随机生成、整个房间生命周期不变；人数与对局状态可变，由大厅层同步。
/// </summary>
internal sealed class ClientRoomAdvertisement : IRoomAdvertisement
{
    private const byte SeatCount = 4;
    private int _players;
    private int _isPlaying;
    private int _gamePort;

    /// <summary>创建应答快照。</summary>
    /// <param name="roomCode">房间码；空串表示单房。</param>
    /// <param name="roomName">房间名。</param>
    /// <param name="hostName">房主名。</param>
    /// <param name="content">内容目录，提供 32 字节内容哈希。</param>
    /// <param name="hasPassword">房间是否设置了密码。</param>
    internal ClientRoomAdvertisement(
        string roomCode,
        string roomName,
        string hostName,
        ContentCatalog content,
        bool hasPassword = false)
    {
        RoomCode = roomCode;
        RoomName = roomName;
        HostName = hostName;
        ContentHash = content.ContentHash;
        RoomId = EntropySource.GetBytes(16);
        HasPassword = hasPassword;
    }

    /// <summary>房间身份的 16 字节原始值；不透明、不展示。</summary>
    public ReadOnlyMemory<byte> RoomId { get; }

    /// <summary>房间码；空串表示单房。</summary>
    public string RoomCode { get; }

    /// <summary>房间名。</summary>
    public string RoomName { get; }

    /// <summary>房主名。</summary>
    public string HostName { get; }

    /// <summary>已加入的玩家数；默认 0，由大厅层同步。</summary>
    public byte Players => (byte)Volatile.Read(ref _players);

    /// <summary>座位数上限，固定 4。</summary>
    public byte MaxPlayers => SeatCount;

    /// <summary>对局 TCP 端口。</summary>
    public ushort GamePort => (ushort)Volatile.Read(ref _gamePort);

    /// <summary>协议版本，取本机常量。</summary>
    public ushort ProtocolVersion => Mahjong.Core.Protocol.ProtocolVersion.Value;

    /// <summary>规则版本，取本机常量。</summary>
    public ushort RulesVersion => Mahjong.Core.Protocol.RulesVersion.Value;

    /// <summary>内容哈希的 32 字节原文。</summary>
    public ReadOnlyMemory<byte> ContentHash { get; }

    /// <summary>逻辑 tick 率；与房主会话模板一致。</summary>
    public byte TickRate => (byte)LanHostOptions.TickRate;

    /// <summary>房间是否设置了密码。</summary>
    public bool HasPassword { get; }

    /// <summary>房间是否在对局中；默认 false，由大厅层同步。</summary>
    public bool IsPlaying => Volatile.Read(ref _isPlaying) != 0;

    /// <summary>写入实际监听端口；<c>Bind(0)</c> 后由宿主端口回填。</summary>
    /// <param name="gamePort">已绑定的 TCP 端口。</param>
    internal void SetGamePort(int gamePort) => Volatile.Write(ref _gamePort, gamePort);

    /// <summary>同步人数与对局状态。</summary>
    /// <param name="players">已加入玩家数 0–4。</param>
    /// <param name="isPlaying">是否在对局中。</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="players"/> 大于 4。</exception>
    internal void Update(byte players, bool isPlaying)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(players, SeatCount);
        Volatile.Write(ref _players, players);
        Volatile.Write(ref _isPlaying, isPlaying ? 1 : 0);
    }
}