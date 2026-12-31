using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Godot;
using Mahjong.Client.Audio;
using Mahjong.Client.Network;
using Mahjong.Client.Settings;
using Mahjong.Client.UI;
using Mahjong.Client.View;
using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Protocol;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Replay;
using Mahjong.Session.Settings;
using Mahjong.Session.Sync;

namespace Mahjong.Client;

/// <summary>主界面的局域网去向：产品路径从菜单起步，命令行只作为开发快捷方式（T-2c §4 D5）。</summary>
public enum LanUiMode
{
    /// <summary>未选择局域网去向；主界面或非局域网模式。</summary>
    None,

    /// <summary>房间列表（创建 / 加入 / 观战 / 手动 IP）。</summary>
    Browse,

    /// <summary>按 <see cref="Startup.JoinOptions"/> 直连加入。</summary>
    Join,

    /// <summary>按 <see cref="Startup.JoinOptions"/> 直连观战。</summary>
    Spectate,
}

/// <summary>
/// 客户端入口场景的根节点（<see cref="Control"/>）：普通启动显示主界面 <c>Menu</c>
/// （<c>SingleButton</c>/<c>LanButton</c>/<c>QuitButton</c>），产品路径从菜单起步。
/// 带 <c>--smoke</c> 时加载内容目录与查表、打印 contentHash 与表条目数，固定帧数后以 0 退出。
/// 带 <c>--autoplay</c> 时跳过 UI，用四 Bot 会话同步跑完 8 局，打印终局标记后按结果退出。
/// 带 <c>--record</c> 时按同一套会话事件写回放文件，与 <c>--autoplay</c> 或普通启动组合。
/// 带 <c>--replay &lt;path&gt;</c> 时切到只读回放播放器场景，不建会话、不写盘。
/// 带 <c>--host</c>/(<c>--join</c>|<c>--spectate</c>) 只作为开发快捷方式：设好模式与句柄后直接进对应场景，
/// 与主界面点出来的是同一套场景与同一套 <see cref="LanUiMode"/>。
/// 启动模式按 D-M2-54 的优先级只取首个命中：<c>--autoplay</c>→<c>--smoke</c>→<c>--replay</c>→<c>--host</c>→
/// <c>--join</c>→<c>--spectate</c>→普通；其余命中项打一行 stderr 后忽略。
/// 三种网络模式同给、<c>--replay</c> 与 <c>--record</c> 同给、端口缺值/越界均以 1 退出。
/// 内容或查表加载失败时打印原因并以非 0 退出，供 AOT 冒烟脚本判定导出产物可用。
/// </summary>
public partial class Startup : Control
{
    /// <summary>进程级内容目录：宿主会话、握手哈希与渲染共用；首次读取时加载，此后只读。</summary>
    private static ContentCatalog? s_content;

    /// <summary>本次启动选择的局域网去向；主界面「局域网游玩」写 <see cref="LanUiMode.Browse"/>。</summary>
    public static LanUiMode LanUiMode { get; set; }

    /// <summary>进程级内容目录单例（懒加载）：只加载一次，失败按 <see cref="ContentLoadException"/> 上抛。</summary>
    public static ContentCatalog Content => s_content ??= ContentCatalog.Load(ClientContentPaths.Resolve());

    /// <summary>触发冒烟模式的命令行参数。</summary>
    private const string SmokeArgument = "--smoke";

    /// <summary>触发无 UI 自动对局模式的命令行参数；优先级最高。</summary>
    private const string AutoplayArgument = "--autoplay";

    /// <summary>跳过主界面直接进入本地单机对局场景的命令行参数。</summary>
    internal const string LocalArgument = "--local";

    /// <summary>开启回放录制的命令行参数；紧随其后的 token 是回放目录。</summary>
    private const string RecordArgument = "--record";

    /// <summary>回放播放参数；紧随其后的 token 是 .mjr 文件路径。</summary>
    private const string ReplayArgument = "--replay";

    /// <summary>房主模式参数；房间码与发现端口由 <c>--room</c>/<c>--discovery-port</c> 给出。</summary>
    internal const string HostArgument = "--host";

    /// <summary>加入模式参数；紧随其后的 token 是房主 IPv4 地址。</summary>
    internal const string JoinArgument = "--join";

    /// <summary>观战模式参数；紧随其后的 token 是房主 IPv4 地址。</summary>
    internal const string SpectateArgument = "--spectate";

    /// <summary>房主模式的房间码参数；空串或 6 个可见 ASCII 字符。</summary>
    internal const string RoomArgument = "--room";

    /// <summary>房主模式的 UDP 发现端口参数；缺省 47777。</summary>
    internal const string DiscoveryPortArgument = "--discovery-port";

    /// <summary>三个网络模式共用的 TCP 游戏端口参数；必填。</summary>
    internal const string GamePortArgument = "--game-port";

    /// <summary>没有显式目录时的回放目录，按 user:// 解析后交给回放路径解析。</summary>
    private const string DefaultReplayDirectory = "user://replays";

    /// <summary>冒烟模式退出前保持运行的帧数，用于覆盖首帧初始化。</summary>
    private const int SmokeFrameLimit = 30;

    /// <summary>普通启动进入的本地对局场景。</summary>
    private const string LocalGameScenePath = "res://LocalGame.tscn";

    /// <summary>回放播放场景；由 <c>--replay</c> 分支或本地回放选择器切入。</summary>
    internal const string ReplayScenePath = "res://ReplayPlayer.tscn";

    /// <summary>本地回放选择器场景。</summary>
    internal const string LocalReplayPickerScenePath = "res://UI/LocalReplayPicker.tscn";

    /// <summary>房主占位场景（T-2 §7）。</summary>
    internal const string LanHostScenePath = "res://UI/LanHost.tscn";

    /// <summary>独立公网联机与服务器回放页面。</summary>
    internal const string PublicRoomScenePath = "res://UI/PublicRoom.tscn";

    /// <summary>加入/观战占位场景（T-2 §7）。</summary>
    internal const string NetworkLobbyScenePath = "res://UI/NetworkLobby.tscn";

    /// <summary>自动对局的固定种子；同 seed 同输入序列得到同一场对局。</summary>
    private const ulong AutoplaySeed = 20261031UL;

    /// <summary>自动对局的逻辑 tick 频率；与单机对局一致的 10Hz。</summary>
    private const int AutoplayTickRate = 10;

    /// <summary>自动对局的全局步数上限；超出视为流程未收敛，按失败退出。</summary>
    private const int AutoplayMaxTicks = 1_000_000;

    /// <summary>8 局赛制的总轮数；只用于校验事件计数，不参与输出。</summary>
    private const int AutoplayRoundCount = 8;

    private readonly TileTextureCatalog _textures = new();
    private bool _smokeMode;
    private bool _failed;
    private int _elapsedFrames;
    private bool _menuActive;

    /// <summary>本次启动是否开启回放录制；由 <c>--record</c> 决定。</summary>
    internal static bool RecordEnabled { get; private set; }

    /// <summary>命令行给出的回放目录原值；为空时用默认目录。</summary>
    internal static string ReplayDirectory { get; private set; } = string.Empty;

    /// <summary>命令行或本地回放选择器给出的回放文件路径；播放器场景只读该值。</summary>
    internal static string ReplayFilePath { get; private set; } = string.Empty;

    /// <summary>是否从本地回放选择器进入回放播放器；true 时播放器退出回到选择器而非结束进程。</summary>
    internal static bool ReplayFromPicker { get; set; }

    /// <summary>设置待播放的本地回放文件路径（供本地回放选择器使用）。</summary>
    internal static void SetReplayFilePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ReplayFilePath = path;
    }

    /// <summary>单机开始弹窗选择的玩法规则；为空时按内容目录默认值开局。</summary>
    internal static MatchRules? SinglePlayerRules { get; set; }

    /// <summary>房主模式的启动参数；只由 <c>--host</c> 分支写入，房主场景只读。</summary>
    internal static LanHostOptions? HostOptions { get; private set; }

    /// <summary>已启动的房主模式句柄；只由 <c>--host</c> 分支写入，房主场景只读。</summary>
    internal static LanHostMode? HostMode { get; private set; }

    /// <summary>加入/观战的目标与角色；由 <c>--join</c>/<c>--spectate</c> 分支或房间列表写入。</summary>
    internal static LanJoinOptions? JoinOptions { get; private set; }

    /// <summary>
    /// 记下已启动的房主：<c>--host</c> 分支与房间列表「创建房间」共用，房主场景只读这两个字段。
    /// </summary>
    /// <param name="options">已启动宿主用的参数。</param>
    /// <param name="mode">已启动的宿主句柄。</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> 或 <paramref name="mode"/> 为 null。</exception>
    internal static void SetHost(LanHostOptions options, LanHostMode mode)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(mode);
        HostOptions = options;
        HostMode = mode;
    }

    /// <summary>
    /// 放弃已记下的房主句柄：创建房间后切房主场景失败时回滚用；本方法只清引用，宿主释放归调用方。
    /// </summary>
    internal static void ClearHost()
    {
        HostOptions = null;
        HostMode = null;
    }

    private static Mahjong.Client.Network.NetworkLobby? s_pendingReturnLobby;

    /// <summary>暂存从对局终局返回大厅时接管的活动大厅句柄。</summary>
    internal static void SetPendingReturnLobby(Mahjong.Client.Network.NetworkLobby lobby) =>
        Volatile.Write(ref s_pendingReturnLobby, lobby);

    /// <summary>从「互联网联机」进入大厅或回放播放器时置位，退出时返回公网页。</summary>
    internal static bool ReturnToPublicRoom { get; set; }

    /// <summary>公网等待大厅顶部展示的 6 位房间码；为空时回退 <c>Welcome.RoomCode</c>。</summary>
    internal static string? PublicLobbyRoomCode { get; set; }

    /// <summary>一次性取出并清空暂存的返回大厅句柄。</summary>
    internal static Mahjong.Client.Network.NetworkLobby? TakePendingReturnLobby() =>
        Interlocked.Exchange(ref s_pendingReturnLobby, null);

    public override void _Ready()
    {
        GD.Print("M0.1 START");

        // 引擎把 -- 之后的自定义参数拆进用户参数，导出版直接传参时则落在普通参数里，两处都要认。
        string[] arguments = OS.GetCmdlineArgs();
        string[] userArguments = OS.GetCmdlineUserArgs();
        ParsedArguments parsed = ParseArguments(arguments, userArguments);

        // 三种网络模式互斥：同给时没有「更高优先级」，一律退出 1（D-M2-54）。
        int networkModes = (parsed.Host ? 1 : 0) + (parsed.Join.Present ? 1 : 0) + (parsed.Spectate.Present ? 1 : 0);
        if (networkModes > 1)
        {
            GD.PrintErr($"{HostArgument}/{JoinArgument}/{SpectateArgument} 不能同时使用。");
            GetTree().Quit(1);
            return;
        }

        // 回放与录制互斥：同时给出时退出 1（D-M2-54）。
        if (parsed.Replay.Present && parsed.Record.Present)
        {
            GD.PrintErr($"{ReplayArgument} 不能与 {RecordArgument} 同时使用。");
            GetTree().Quit(1);
            return;
        }

        StartupMode mode = ResolveMode(parsed);
        WarnUnusedOptions(parsed, mode);

        switch (mode)
        {
            case StartupMode.Autoplay:
                if (!TryApplyRecord(parsed.Record))
                {
                    return;
                }

                RunAutoplay();
                return;

            case StartupMode.Smoke:
                _smokeMode = true;
                RunSmoke();
                return;

            case StartupMode.Replay:
                if (!TryApplyReplay(parsed.Replay))
                {
                    return;
                }

                Callable.From(OpenReplay).CallDeferred();
                return;

            case StartupMode.Host:
                if (!TryStartHost(parsed.Room, parsed.DiscoveryPort, parsed.GamePort))
                {
                    return;
                }

                Callable.From(OpenLanHost).CallDeferred();
                return;

            case StartupMode.Join:
            case StartupMode.Spectate:
                if (!TryStartJoin(mode, parsed.Join, parsed.Spectate, parsed.GamePort))
                {
                    return;
                }

                Callable.From(OpenNetworkLobby).CallDeferred();
                return;

            case StartupMode.Local:
                if (!TryApplyRecord(parsed.Record))
                {
                    return;
                }

                Callable.From(OpenLocalGame).CallDeferred();
                return;

            default:
                if (!TryApplyRecord(parsed.Record))
                {
                    return;
                }

                OpenMenu();
                return;
        }
    }

    public override void _Process(double delta)
    {
        if (!_smokeMode || _failed)
        {
            return;
        }

        _elapsedFrames++;
        if (_elapsedFrames >= SmokeFrameLimit)
        {
            // 默认退出码 0；冒烟成功路径的 stderr 只有 Godot 引擎的证书存储错误，由 tools/aot-smoke 的白名单整段匹配。
            GetTree().Quit();
        }
    }

    /// <summary>
    /// 冒烟模式：加载内容目录与查表，打印 <c>CONTENT OK</c>/<c>TABLES OK</c>/<c>M0.1 SMOKE OK</c>；
    /// 失败打印原因、置失败标记并以 1 退出（退出前的帧计数停止）。
    /// </summary>
    private void RunSmoke()
    {
        try
        {
            string contentDirectory = ClientContentPaths.Resolve();
            ContentCatalog content = Content;

            // 内容目录在查表之前打印：启动耗时以这一行为终点，查表耗时单独看 TABLES OK。
            GD.Print($"CONTENT OK {content.ContentHashHex}");

            TableCatalog tables = TableCatalog.Load(Path.Combine(contentDirectory, "tables"));
            PrintTableCounts(tables);
            GD.Print("M0.1 SMOKE OK");
        }
        catch (Exception exception)
        {
            GD.PrintErr($"M0.1 SMOKE FAILED: {exception.GetType().Name}: {exception.Message}");
            _failed = true;
            GetTree().Quit(1);
        }
    }

    /// <summary>
    /// 无 UI 自动对局：装配四 Bot 会话并推进到 8 局结束，校验局数、终局事件、总分零和与名次排列后退出。
    /// 成功打印 <c>GAME OK rounds=&lt;事件计数&gt;</c> 并以 0 退出；任一步失败打印 <c>AUTOPLAY FAILED</c> 并以 1 退出，失败路径不打印成功标记。
    /// 全程同步单线程；未给 <c>--record</c> 时不写盘。
    /// </summary>
    private void RunAutoplay()
    {
        try
        {
            string contentDirectory = ClientContentPaths.Resolve();
            ContentCatalog content = Content;
            TableCatalog tables = TableCatalog.Load(Path.Combine(contentDirectory, "tables"));

            SessionConfig config = new(null, 4, AutoplayTickRate);
            using ReplayRecorder? recorder = CreateRecorder(content, config, AutoplaySeed, out string replayId, out _);
            AutoplayPresentationSink sink = new();
            GameSession session = LocalSessionFactory.CreateFourBots(
                content,
                tables,
                AutoplaySeed,
                AutoplayTickRate,
                presentation: sink,
                replayId: replayId,
                recorder: recorder);
            session.Start();

            // 逻辑就绪终点：会话已装配且已启动，但尚未推进任何 tick。
            GD.Print("AUTOPLAY READY");

            int steps = 0;
            while (!session.IsGameOver)
            {
                if (steps >= AutoplayMaxTicks)
                {
                    throw new InvalidOperationException(
                        $"对局未在 {AutoplayMaxTicks} 步内结束（tick={session.Tick}）。");
                }

                session.Step(session.Tick + 1);
                steps++;
            }

            VerifyAutoplayResult(sink.RoundStarts, sink.RoundEnds, sink.GameEnded, sink.TotalScores, sink.Ranking);
            GD.Print($"GAME OK rounds={sink.RoundEnds}");
            GetTree().Quit(0);
        }
        catch (Exception exception)
        {
            GD.PrintErr($"AUTOPLAY FAILED: {exception.GetType().Name}: {exception.Message}");
            GetTree().Quit(1);
        }
    }

    /// <summary>
    /// 装配回放录制器：目录取 <c>--record</c> 的取值，缺省用 <c>user://replays</c>，再交给回放路径解析（环境变量强制覆盖）。
    /// 回放 id 与文件名同源；打开或写 Header 失败只打印原因并返回 null，不阻断对局。
    /// </summary>
    /// <param name="content">已加载的内容目录，提供 32 字节内容摘要。</param>
    /// <param name="config">会话配置，提供 tick 率、两类超时与真人座位。</param>
    /// <param name="seed">会话随机种子，仅写入 Header 供审计。</param>
    /// <param name="replayId">成功时返回回放 id；失败或未开启录制时为空串。</param>
    /// <param name="recordedFilePath">成功时返回本次落盘的 `.mjr` 绝对路径；失败或未开启录制时为空串。</param>
    /// <param name="forceRecord">为 true 时忽略 <c>--record</c> 开关强制录制（单机对局默认自动保存）。</param>
    /// <returns>已装配的录制器；未开启录制或打开失败时为 null。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="content"/> 或 <paramref name="config"/> 为 null。</exception>
    internal static ReplayRecorder? CreateRecorder(
        ContentCatalog content,
        SessionConfig config,
        ulong seed,
        out string replayId,
        out string recordedFilePath,
        bool forceRecord = false,
        IReadOnlyList<string>? seatVoiceGenders = null,
        IReadOnlyList<string>? seatNames = null,
        IReadOnlyList<ushort>? seatAvatarIds = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(config);
        replayId = string.Empty;
        recordedFilePath = string.Empty;
        if (!RecordEnabled && !forceRecord)
        {
            return null;
        }

        try
        {
            string directory = ReplayPaths.Resolve(
                string.IsNullOrWhiteSpace(ReplayDirectory)
                    ? ProjectSettings.GlobalizePath(DefaultReplayDirectory)
                    : ReplayDirectory);
            string id = ReplayPaths.NewReplayId();
            long createdAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string path = Path.Combine(
                directory,
                ReplayPaths.BuildName(ReplayPaths.SinglePlayerRoomId, id, createdAtUnixMs));
            ReplayRecorder recorder = new(ReplayWriter.Create(path, BuildHeader(content, config, seed, createdAtUnixMs, seatVoiceGenders, seatNames, seatAvatarIds)));
            replayId = id;
            recordedFilePath = path;
            GD.Print($"RECORDING {path}");
            return recorder;
        }
        catch (Exception exception)
        {
            // 打开失败只停录：不装配录制器，对局的 Step/Submit 与结果不受影响。
            GD.PrintErr($"RECORD FAILED: {exception.GetType().Name}: {exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// 组装单机回放头：协议/规则/内容摘要取常量与内容目录，座位优先取传入的名字与头像（缺失时按单机口径回退），
    /// settings 固定写规则版本与两类超时三个键。
    /// </summary>
    /// <param name="content">已加载的内容目录。</param>
    /// <param name="config">会话配置。</param>
    /// <param name="seed">会话随机种子。</param>
    /// <param name="createdAtUnixMs">创建时刻，Unix 毫秒；由宿主取时钟后传入。</param>
    /// <returns>可直接编码的回放头。</returns>
    private static ReplayHeader BuildHeader(
        ContentCatalog content,
        SessionConfig config,
        ulong seed,
        long createdAtUnixMs,
        IReadOnlyList<string>? seatVoiceGenders = null,
        IReadOnlyList<string>? seatNames = null,
        IReadOnlyList<ushort>? seatAvatarIds = null)
    {
        ReplaySeatInfo[] seats = new ReplaySeatInfo[ReplayFormat.SeatCount];
        for (int seat = 0; seat < seats.Length; seat++)
        {
            byte seatId = (byte)seat;
            bool isBot = config.HumanSeat != seatId;
            ClientSettingsData profile = ClientSettings.Current;
            // 优先采用对局实际分配的名字与头像；未传入时 Bot 按座位序回退固定头像 2/3/4 与名称「电脑1/2/3」。
            int botOrdinal = seat - (seat > config.HumanSeat ? 1 : 0) + 1;
            string fallbackName = isBot ? "电脑" + botOrdinal.ToString(CultureInfo.InvariantCulture) : profile.PlayerName;
            ushort fallbackAvatarId = isBot ? (ushort)(botOrdinal + 1) : profile.AvatarId;
            string seatName = seatNames is { Count: ReplayFormat.SeatCount } && !string.IsNullOrWhiteSpace(seatNames[seat])
                ? seatNames[seat]
                : fallbackName;
            ushort seatAvatarId = seatAvatarIds is { Count: ReplayFormat.SeatCount }
                && seatAvatarIds[seat] is >= 1 and <= ClientSettingsData.MaxAvatarId
                ? seatAvatarIds[seat]
                : fallbackAvatarId;
            seats[seat] = new ReplaySeatInfo(
                seatId,
                new byte[ReplayFormat.ContentHashSize],
                seatName,
                seatAvatarId,
                isBot);
        }

        List<ReplaySettingsEntry> settings =
        [
            new(ReplayFormat.RulesKey, RulesVersion.Value.ToString(CultureInfo.InvariantCulture)),
            new(ReplayFormat.TurnTimeoutKey, config.TurnTimeoutTicks.ToString(CultureInfo.InvariantCulture)),
            new(ReplayFormat.ResponseTimeoutKey, config.ResponseTimeoutTicks.ToString(CultureInfo.InvariantCulture)),
        ];
        if (config.RoundContinueTimeoutTicks != 0)
        {
            settings.Add(new(ReplayFormat.RoundContinueTimeoutKey, config.RoundContinueTimeoutTicks.ToString(CultureInfo.InvariantCulture)));
        }

        if (config.Rules is not null)
        {
            settings.AddRange(MatchRulesCodec.ToReplaySettings(config.Rules));
        }

        if (seatVoiceGenders is { Count: ReplayFormat.SeatCount })
        {
            settings.Add(new ReplaySettingsEntry(
                ReplayFormat.SeatVoicesKey,
                ReplayFormat.FormatSeatVoices(seatVoiceGenders)));
        }

        return new ReplayHeader(
            ProtocolVersion.Value,
            RulesVersion.Value,
            content.ContentHash,
            (byte)config.TickRate,
            unchecked((long)seed),
            createdAtUnixMs,
            (byte)ReplayFormat.SeatCount,
            seats,
            settings);
    }

    /// <summary>
    /// 校验并落地 <c>--record</c>：缺失取值时打印原因并以 1 退出；通过后记下目录原值，
    /// 录制装配留给自动对局与本地对局场景。与 <c>--replay</c> 的互斥在 <see cref="_Ready"/> 统一判定。
    /// </summary>
    /// <param name="recordOption">解析出的 <c>--record</c> 结果。</param>
    /// <returns>可以继续启动时为 true；已打印失败并请求退出时为 false。</returns>
    private bool TryApplyRecord(OptionValue recordOption)
    {
        if (!recordOption.Present)
        {
            return true;
        }

        if (recordOption.MissingValue)
        {
            GD.PrintErr($"{RecordArgument} 需要一个回放目录参数。");
            GetTree().Quit(1);
            return false;
        }

        RecordEnabled = true;
        ReplayDirectory = recordOption.Value;
        GD.Print($"RECORD ON {recordOption.Value}");
        return true;
    }

    /// <summary>
    /// 校验并落地 <c>--replay</c>：缺失取值时打印原因并以 1 退出；通过后记下文件路径，
    /// 播放器场景在 <c>_Ready</c> 结束后延迟切入。
    /// </summary>
    /// <param name="replayOption">解析出的 <c>--replay</c> 结果。</param>
    /// <returns>可以继续启动时为 true；已打印失败并请求退出时为 false。</returns>
    private bool TryApplyReplay(OptionValue replayOption)
    {
        if (replayOption.MissingValue)
        {
            GD.PrintErr($"{ReplayArgument} 需要一个回放文件参数。");
            GetTree().Quit(1);
            return false;
        }

        ReplayFilePath = replayOption.Value;
        return true;
    }

    /// <summary>
    /// 校验并启动房主模式：<c>--game-port</c> 必填（缺值/越界退 1）、<c>--discovery-port</c> 缺省 47777、
    /// <c>--room</c> 空串或 6 个可见 ASCII（非法抛 <see cref="ArgumentOutOfRangeException"/>，按 D-M2-49 不上抛为退出码）。
    /// 宿主/发现端口启动失败打印原因并以 1 退出（T-5 §1）。
    /// </summary>
    /// <param name="roomOption">解析出的 <c>--room</c> 结果。</param>
    /// <param name="discoveryOption">解析出的 <c>--discovery-port</c> 结果。</param>
    /// <param name="gamePortOption">解析出的 <c>--game-port</c> 结果。</param>
    /// <returns>房主已启动返回 true；已打印失败并请求退出时为 false。</returns>
    private bool TryStartHost(OptionValue roomOption, OptionValue discoveryOption, OptionValue gamePortOption)
    {
        if (!TryReadRequiredPort(gamePortOption, GamePortArgument, out int gamePort))
        {
            return false;
        }

        int discoveryPort = LanHostOptions.DefaultDiscoveryPort;
        if (discoveryOption.Present && !TryReadPort(discoveryOption, DiscoveryPortArgument, out discoveryPort))
        {
            return false;
        }

        string roomCode = ResolveRoomCode(roomOption);
        try
        {
            var options = new LanHostOptions(roomCode, discoveryPort, gamePort);
            SetHost(options, LanHostMode.Start(options, Content, deferAdvertising: true));
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            // 非法房间码按 D-M2-49 原样上抛，不折算成退出码。
            throw;
        }
        catch (Exception exception)
        {
            GD.PrintErr($"LAN HOST FAILED: {exception.GetType().Name}: {exception.Message}");
            GetTree().Quit(1);
            return false;
        }
    }

    /// <summary>
    /// 校验并落地 <c>--join</c>/<c>--spectate</c>：<c>--game-port</c> 必填（缺值/越界退 1）、
    /// 地址缺值或不是 IPv4 同样退 1；通过后把目标与角色交给加入场景。
    /// </summary>
    /// <param name="mode">当前模式：<c>Join</c> 或 <c>Spectate</c>。</param>
    /// <param name="joinOption">解析出的 <c>--join</c> 结果。</param>
    /// <param name="spectateOption">解析出的 <c>--spectate</c> 结果。</param>
    /// <param name="gamePortOption">解析出的 <c>--game-port</c> 结果。</param>
    /// <returns>参数合法返回 true；已打印失败并请求退出时为 false。</returns>
    private bool TryStartJoin(
        StartupMode mode,
        OptionValue joinOption,
        OptionValue spectateOption,
        OptionValue gamePortOption)
    {
        bool spectator = mode == StartupMode.Spectate;
        string addressArgument = spectator ? SpectateArgument : JoinArgument;
        OptionValue addressOption = spectator ? spectateOption : joinOption;

        if (!TryReadRequiredPort(gamePortOption, GamePortArgument, out int gamePort))
        {
            return false;
        }

        if (!TryReadAddress(addressOption, addressArgument, out IPAddress address))
        {
            return false;
        }

        JoinOptions = new LanJoinOptions(
            address,
            gamePort,
            spectator ? HandshakeRoles.Spectator : HandshakeRoles.Player);
        LanUiMode = spectator ? LanUiMode.Spectate : LanUiMode.Join;
        return true;
    }

    /// <summary>解析一条必填端口选项：缺选项、缺值或越界都打印原因并以 1 退出。</summary>
    /// <param name="option">解析出的选项结果。</param>
    /// <param name="name">选项名，用于错误文案。</param>
    /// <param name="port">成功时的端口值。</param>
    /// <returns>可继续时 true。</returns>
    private bool TryReadRequiredPort(OptionValue option, string name, out int port)
    {
        port = 0;
        if (!option.Present)
        {
            GD.PrintErr($"{name} 是必需的。");
            GetTree().Quit(1);
            return false;
        }

        return TryReadPort(option, name, out port);
    }

    /// <summary>解析端口取值：缺值或不在 1–65535 都打印原因并以 1 退出。</summary>
    /// <param name="option">解析出的选项结果。</param>
    /// <param name="name">选项名，用于错误文案。</param>
    /// <param name="port">成功时的端口值。</param>
    /// <returns>可继续时 true。</returns>
    private bool TryReadPort(OptionValue option, string name, out int port)
    {
        port = 0;
        if (option.MissingValue)
        {
            GD.PrintErr($"{name} 需要一个端口参数。");
            GetTree().Quit(1);
            return false;
        }

        if (!int.TryParse(option.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed)
            || parsed is < 1 or > 65535)
        {
            GD.PrintErr($"{name} 的端口必须是 1-65535：{option.Value}");
            GetTree().Quit(1);
            return false;
        }

        port = parsed;
        return true;
    }

    /// <summary>解析加入地址：缺值或不是 IPv4 都打印原因并以 1 退出。</summary>
    /// <param name="option">解析出的选项结果。</param>
    /// <param name="name">选项名，用于错误文案。</param>
    /// <param name="address">成功时的目标地址。</param>
    /// <returns>可继续时 true。</returns>
    private bool TryReadAddress(OptionValue option, string name, out IPAddress address)
    {
        address = IPAddress.None;
        if (option.MissingValue)
        {
            GD.PrintErr($"{name} 需要一个 IPv4 地址参数。");
            GetTree().Quit(1);
            return false;
        }

        if (!IPAddress.TryParse(option.Value, out IPAddress? parsed)
            || parsed.AddressFamily != AddressFamily.InterNetwork)
        {
            GD.PrintErr($"{name} 需要一个 IPv4 地址：{option.Value}");
            GetTree().Quit(1);
            return false;
        }

        address = parsed;
        return true;
    }

    /// <summary>房间码取值：选项缺失或空串表示单房；非空时按 D-M2-49 校验（非法抛 <see cref="ArgumentOutOfRangeException"/>）。</summary>
    /// <param name="roomOption">解析出的 <c>--room</c> 结果。</param>
    /// <returns>房间码原值；单房为空串。</returns>
    private static string ResolveRoomCode(OptionValue roomOption)
    {
        if (!roomOption.Present || roomOption.MissingValue)
        {
            return LanHostOptions.SingleRoomCode;
        }

        LanHostOptions.ValidateRoomCode(roomOption.Value);
        return roomOption.Value;
    }

    /// <summary>按 D-M2-54 的优先级取首个命中的启动模式。互斥冲突已在调用前判定。</summary>
    /// <param name="parsed">两条参数通道合并后的结果。</param>
    /// <returns>本次启动的唯一模式。</returns>
    private static StartupMode ResolveMode(in ParsedArguments parsed)
    {
        if (parsed.Autoplay)
        {
            return StartupMode.Autoplay;
        }

        if (parsed.Smoke)
        {
            return StartupMode.Smoke;
        }

        if (parsed.Replay.Present)
        {
            return StartupMode.Replay;
        }

        if (parsed.Host)
        {
            return StartupMode.Host;
        }

        if (parsed.Join.Present)
        {
            return StartupMode.Join;
        }

        if (parsed.Spectate.Present)
        {
            return StartupMode.Spectate;
        }

        return parsed.Local ? StartupMode.Local : StartupMode.Normal;
    }

    /// <summary>对未被选中的模式与无效选项各打一行 stderr 警告，不退出（D-M2-54）。</summary>
    /// <param name="parsed">两条参数通道合并后的结果。</param>
    /// <param name="mode">本次启动选中的模式。</param>
    private static void WarnUnusedOptions(in ParsedArguments parsed, StartupMode mode)
    {
        WarnIfUnused(parsed.Autoplay, AutoplayArgument, mode == StartupMode.Autoplay);
        WarnIfUnused(parsed.Smoke, SmokeArgument, mode == StartupMode.Smoke);
        WarnIfUnused(parsed.Replay.Present, ReplayArgument, mode == StartupMode.Replay);
        WarnIfUnused(parsed.Host, HostArgument, mode == StartupMode.Host);
        WarnIfUnused(parsed.Join.Present, JoinArgument, mode == StartupMode.Join);
        WarnIfUnused(parsed.Spectate.Present, SpectateArgument, mode == StartupMode.Spectate);
        WarnIfUnused(parsed.Local, LocalArgument, mode == StartupMode.Local);
        WarnIfUnused(
            parsed.Room.Present,
            RoomArgument,
            mode == StartupMode.Host);
        WarnIfUnused(
            parsed.DiscoveryPort.Present,
            DiscoveryPortArgument,
            mode == StartupMode.Host);

        // --game-port 只服务三个网络模式；其它模式给出时按「无效选项」忽略。
        bool networkMode = mode is StartupMode.Host or StartupMode.Join or StartupMode.Spectate;
        WarnIfUnused(parsed.GamePort.Present, GamePortArgument, networkMode);

        // --record 只服务自动对局与本地对局（冒烟/回放/网络模式不建可录制的会话）。
        bool recordable = mode is StartupMode.Autoplay or StartupMode.Local or StartupMode.Normal;
        WarnIfUnused(parsed.Record.Present, RecordArgument, recordable);
    }

    /// <summary>选项存在但未被采用时打一行 stderr。</summary>
    /// <param name="present">该选项是否出现。</param>
    /// <param name="name">选项名。</param>
    /// <param name="used">本次启动是否采用它。</param>
    private static void WarnIfUnused(bool present, string name, bool used)
    {
        if (present && !used)
        {
            GD.PrintErr($"忽略 {name}：当前启动模式不使用它。");
        }
    }

    /// <summary>在两条参数通道上解析全部选项：普通参数（-- 之前）优先于用户参数。</summary>
    /// <param name="arguments">普通参数通道。</param>
    /// <param name="userArguments">用户参数通道。</param>
    /// <returns>合并后的解析结果。</returns>
    private static ParsedArguments ParseArguments(string[] arguments, string[] userArguments) =>
        new(
            HasAnyArgument(arguments, userArguments, AutoplayArgument),
            HasAnyArgument(arguments, userArguments, SmokeArgument),
            FirstOption(arguments, userArguments, ReplayArgument),
            HasAnyArgument(arguments, userArguments, HostArgument),
            FirstOption(arguments, userArguments, JoinArgument),
            FirstOption(arguments, userArguments, SpectateArgument),
            HasAnyArgument(arguments, userArguments, LocalArgument),
            FirstOption(arguments, userArguments, RecordArgument),
            FirstOption(arguments, userArguments, RoomArgument),
            FirstOption(arguments, userArguments, DiscoveryPortArgument),
            FirstOption(arguments, userArguments, GamePortArgument));

    /// <summary>在一条参数通道里解析选项：命中选项名后取紧随其后的非 <c>--</c> 开头 token 为取值。</summary>
    /// <param name="arguments">参数通道，通常是普通参数或用户参数。</param>
    /// <param name="name">选项名，含前导的两个连字符。</param>
    /// <returns>解析结果；选项未出现时 Present 为 false。</returns>
    internal static OptionValue ParseOptionValue(string[] arguments, string name)
    {
        for (int index = 0; index < arguments.Length; index++)
        {
            if (!string.Equals(arguments[index], name, StringComparison.Ordinal))
            {
                continue;
            }

            if (index + 1 < arguments.Length
                && !arguments[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                return new OptionValue(true, arguments[index + 1]);
            }

            return new OptionValue(true, string.Empty);
        }

        return new OptionValue(false, string.Empty);
    }

    /// <summary>先查普通参数通道，再查用户参数通道；两处都出现时取普通参数。</summary>
    /// <param name="arguments">普通参数通道。</param>
    /// <param name="userArguments">用户参数通道。</param>
    /// <param name="name">选项名。</param>
    /// <returns>首个命中的解析结果。</returns>
    private static OptionValue FirstOption(string[] arguments, string[] userArguments, string name)
    {
        OptionValue value = ParseOptionValue(arguments, name);
        return value.Present ? value : ParseOptionValue(userArguments, name);
    }

    /// <summary>两条通道任一含该开关即为给出。</summary>
    /// <param name="arguments">普通参数通道。</param>
    /// <param name="userArguments">用户参数通道。</param>
    /// <param name="expected">开关名。</param>
    /// <returns>任一通道命中返回 true。</returns>
    private static bool HasAnyArgument(string[] arguments, string[] userArguments, string expected) =>
        HasArgument(arguments, expected) || HasArgument(userArguments, expected);

    /// <summary>
    /// 自动对局的结束校验：8 局开始/结束事件齐全、收到 GameEnded、四家总分和为 0、名次是 0..3 的排列。
    /// 任一不满足抛 <see cref="InvalidOperationException"/>，由 <see cref="RunAutoplay"/> 的失败路径以 1 退出。
    /// </summary>
    /// <param name="roundStarts">RoundStarted 事件计数。</param>
    /// <param name="roundEnds">RoundEnded 事件计数。</param>
    /// <param name="gameEnded">是否收到 GameEnded 事件。</param>
    /// <param name="gameResult">GameEnded 的 payload；仅在 <paramref name="gameEnded"/> 为 true 时有效。</param>
    /// <exception cref="InvalidOperationException">局数、终局事件、总分或名次不满足契约。</exception>
    private static void VerifyAutoplayResult(
        int roundStarts,
        int roundEnds,
        bool gameEnded,
        IReadOnlyList<short> totalScores,
        IReadOnlyList<byte> ranking)
    {
        if (roundStarts != AutoplayRoundCount)
        {
            throw new InvalidOperationException($"RoundStarted 次数={roundStarts}，期望 {AutoplayRoundCount}。");
        }

        if (roundEnds != AutoplayRoundCount)
        {
            throw new InvalidOperationException($"RoundEnded 次数={roundEnds}，期望 {AutoplayRoundCount}。");
        }

        if (!gameEnded)
        {
            throw new InvalidOperationException("会话已结束但没有收到 OnGameEnded 回调。");
        }

        if (totalScores.Count != GameState.PlayerCount)
        {
            throw new InvalidOperationException(
                $"TotalScores 长度={totalScores.Count}，期望 {GameState.PlayerCount}。");
        }

        int total = 0;
        for (int index = 0; index < totalScores.Count; index++)
        {
            total += totalScores[index];
        }

        if (total != 0)
        {
            throw new InvalidOperationException($"TotalScores 四家之和={total}，期望 0。");
        }

        if (ranking.Count != GameState.PlayerCount)
        {
            throw new InvalidOperationException(
                $"Ranking 长度={ranking.Count}，期望 {GameState.PlayerCount}。");
        }

        var rankedSeats = new bool[GameState.PlayerCount];
        for (int index = 0; index < ranking.Count; index++)
        {
            byte seat = ranking[index];
            if (seat >= GameState.PlayerCount || rankedSeats[seat])
            {
                throw new InvalidOperationException("Ranking 不是 0..3 的排列。");
            }

            rankedSeats[seat] = true;
        }
    }

    private sealed class AutoplayPresentationSink : IPresentationSink
    {
        public int RoundStarts { get; private set; }

        public int RoundEnds { get; private set; }

        public bool GameEnded { get; private set; }

        public IReadOnlyList<short> TotalScores { get; private set; } = Array.Empty<short>();

        public IReadOnlyList<byte> Ranking { get; private set; } = Array.Empty<byte>();

        public void OnRoundStarted(byte roundNo, byte bankerSeat, ushort wallCount, byte dealerStreak) => RoundStarts++;

        public void OnDealt(byte seat, IReadOnlyList<Tile> tiles)
        {
        }

        public void OnTurnStarted(byte seat, long deadlineTick)
        {
        }

        public void OnDrew(byte seat, Tile tile, ushort wallCount)
        {
        }

        public void OnDiscarded(byte seat, int slot, Tile tile)
        {
        }

        public void OnMeld(byte seat, MeldKind kind, IReadOnlyList<Tile> tiles, byte targetSeat)
        {
        }

        public void OnHorseRevealed(byte horseSeat, Tile tile)
        {
        }

        public void OnTilesRevealed(byte seat, IReadOnlyList<Tile> tiles)
        {
        }

        public void OnRoundEnded(RoundResult result) => RoundEnds++;

        public void OnGameEnded(IReadOnlyList<short> totalScores, IReadOnlyList<byte> ranking, string replayId)
        {
            GameEnded = true;
            TotalScores = totalScores;
            Ranking = ranking;
        }

        public void OnSeatStateChanged(byte seat, SeatState state)
        {
        }
    }

    /// <summary>打印 6 个查表文件的 key 数量；万/筒/条共用 normal 表，按 Character 取值。</summary>
    private static void PrintTableCounts(TableCatalog tables)
    {
        GD.Print(
            "TABLES OK "
            + $"normalWin={tables.WinRowKeyCount(SuitType.Character)}"
            + $" windWin={tables.WinRowKeyCount(SuitType.Wind)}"
            + $" dragonWin={tables.WinRowKeyCount(SuitType.Dragon)}"
            + $" normalAi={tables.AiRowKeyCount(SuitType.Character)}"
            + $" windAi={tables.AiRowKeyCount(SuitType.Wind)}"
            + $" dragonAi={tables.AiRowKeyCount(SuitType.Dragon)}");
    }

    /// <summary>
    /// 主界面：装字体、接 4 个入口按钮与左上角档案栏，播放主界面 BGM；
    /// 档案栏订阅 <see cref="ClientSettings.Changed"/> 即时刷新头像与昵称。
    /// </summary>
    private void OpenMenu()
    {
        UiFont.Apply(this);
        LanUiMode = LanUiMode.None;
        ReplayFromPicker = false;
        _menuActive = true;

        Button singleButton = GetNode<Button>("%SingleButton");
        Button lanButton = GetNode<Button>("%LanButton");
        Button internetButton = GetNode<Button>("%InternetButton");
        Button replayButton = GetNode<Button>("%ReplayButton");
        Button quitButton = GetNode<Button>("%QuitButton");
        Button profileBar = GetNode<Button>("%ProfileBar");
        Label versionLabel = GetNode<Label>("%VersionLabel");

        singleButton.Text = string.Empty;
        lanButton.Text = string.Empty;
        internetButton.Text = string.Empty;
        replayButton.Text = string.Empty;
        quitButton.Text = string.Empty;
        versionLabel.Text = "v" + ProjectSettings.GetSetting("application/config/version", "0.8.4");

        BindMenuCardEffects(singleButton, new Color(1.06f, 0.96f, 0.78f, 1.0f), new Color(1.25f, 1.15f, 0.90f, 1.0f));
        BindMenuCardEffects(lanButton, new Color(0.88f, 0.98f, 0.90f, 0.96f), new Color(1.06f, 1.18f, 1.08f, 1.0f));
        BindMenuCardEffects(internetButton, new Color(0.86f, 0.95f, 1.04f, 0.96f), new Color(1.04f, 1.14f, 1.24f, 1.0f));
        BindMenuCardEffects(replayButton, new Color(0.94f, 0.92f, 0.84f, 0.94f), new Color(1.14f, 1.10f, 0.98f, 1.0f));

        singleButton.Pressed += OnSinglePressed;
        lanButton.Pressed += OnLanPressed;
        internetButton.Pressed += OnInternetPressed;
        replayButton.Pressed += OnReplayPressed;
        quitButton.Pressed += OnQuitPressed;
        profileBar.Pressed += OnSettingsPressed;

        ReturnToPublicRoom = false;
        PublicLobbyRoomCode = null;
        ClientSettings.Changed += OnSettingsChanged;
        SettingsDialog.Closed += OnSettingsDialogClosed;
        RefreshProfileBar(ClientSettings.Current);
        ProbePublicServer(ClientSettings.Current.PublicServerUrl);
        AudioManager.Instance?.PlayBgm(BgmKind.MainMenu);
    }

    private CancellationTokenSource? _publicProbeCts;
    private string _lastProbedServerUrl = string.Empty;
    private bool _publicServerReachable;
    private bool _publicServerProbing;

    public override void _ExitTree()
    {
        if (_menuActive)
        {
            ClientSettings.Changed -= OnSettingsChanged;
            SettingsDialog.Closed -= OnSettingsDialogClosed;
            _menuActive = false;
        }

        _publicProbeCts?.Cancel();
        _publicProbeCts?.Dispose();
        _publicProbeCts = null;
    }

    private void OnSettingsChanged(ClientSettingsData settings)
    {
        if (!GodotObject.IsInstanceValid(this))
        {
            return;
        }

        RefreshProfileBar(settings);
        if (!string.Equals(settings.PublicServerUrl, _lastProbedServerUrl, StringComparison.Ordinal))
        {
            ProbePublicServer(settings.PublicServerUrl);
        }
    }

    private void OnSettingsDialogClosed()
    {
        if (!GodotObject.IsInstanceValid(this))
        {
            return;
        }

        ProbePublicServer(ClientSettings.Current.PublicServerUrl);
    }

    private void OnInternetPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        if (!_publicServerReachable)
        {
            if (!_publicServerProbing && !string.IsNullOrWhiteSpace(ClientSettings.Current.PublicServerUrl))
            {
                ProbePublicServer(ClientSettings.Current.PublicServerUrl, force: true);
            }

            return;
        }

        ReturnToPublicRoom = true;
        Error error = GetTree().ChangeSceneToFile(PublicRoomScenePath);
        if (error != Error.Ok)
        {
            ReturnToPublicRoom = false;
            GD.PrintErr($"PUBLIC ROOM OPEN FAILED: {error}");
        }
    }

    private void BindMenuCardEffects(Button button, Color normalFrameModulate, Color hoverFrameModulate)
    {
        Control cardVisual = button.GetNode<Control>("CardVisual");
        TextureRect frame = cardVisual.GetNode<TextureRect>("FrameOverlay");
        frame.Modulate = normalFrameModulate;

        void SyncPivot() => cardVisual.PivotOffset = cardVisual.Size * 0.5f;
        SyncPivot();
        cardVisual.Resized += SyncPivot;

        bool hovered = false;
        Tween? activeTween = null;

        void AnimateTo(Vector2 position, Vector2 scale, Color frameModulate, float duration)
        {
            SyncPivot();
            activeTween?.Kill();
            activeTween = CreateTween().SetParallel(true);
            activeTween.TweenProperty(cardVisual, "position", position, duration)
                .SetTrans(Tween.TransitionType.Cubic)
                .SetEase(Tween.EaseType.Out);
            activeTween.TweenProperty(cardVisual, "scale", scale, duration)
                .SetTrans(Tween.TransitionType.Cubic)
                .SetEase(Tween.EaseType.Out);
            activeTween.TweenProperty(frame, "modulate", frameModulate, duration)
                .SetTrans(Tween.TransitionType.Cubic)
                .SetEase(Tween.EaseType.Out);
        }

        button.MouseEntered += () =>
        {
            hovered = true;
            if (!button.Disabled)
            {
                AnimateTo(new Vector2(0f, -8f), new Vector2(1.025f, 1.025f), hoverFrameModulate, 0.14f);
            }
        };

        button.MouseExited += () =>
        {
            hovered = false;
            AnimateTo(Vector2.Zero, Vector2.One, normalFrameModulate, 0.14f);
        };

        button.ButtonDown += () =>
        {
            if (!button.Disabled)
            {
                AnimateTo(new Vector2(0f, -4f), new Vector2(0.97f, 0.97f), hoverFrameModulate, 0.07f);
            }
        };

        button.ButtonUp += () =>
        {
            if (!button.Disabled && hovered)
            {
                AnimateTo(new Vector2(0f, -8f), new Vector2(1.025f, 1.025f), hoverFrameModulate, 0.10f);
            }
            else
            {
                AnimateTo(Vector2.Zero, Vector2.One, normalFrameModulate, 0.10f);
            }
        };
    }

    private void ProbePublicServer(string url, bool force = false)
    {
        _lastProbedServerUrl = url;
        _publicProbeCts?.Cancel();
        _publicProbeCts?.Dispose();
        _publicProbeCts = null;

        if (string.IsNullOrWhiteSpace(url))
        {
            _publicServerReachable = false;
            _publicServerProbing = false;
            UpdateInternetCardState(
                reachable: false,
                clickable: false,
                subtitle: "点击左上角设置配置服务器",
                badgeText: "未配置",
                tooltip: "未配置公网服务器，请点击左上角头像进入设置配置");
            return;
        }

        if (!force && PublicServerClient.TryGetCachedHealth(url, out bool cachedReachable) && cachedReachable)
        {
            _publicServerProbing = false;
            _publicServerReachable = true;
            UpdateInternetCardState(
                reachable: true,
                clickable: true,
                subtitle: "房间码跨网联机",
                badgeText: null,
                tooltip: $"公网服务器已连接：{url}");
            return;
        }

        _publicServerReachable = false;
        _publicServerProbing = true;
        UpdateInternetCardState(
            reachable: false,
            clickable: false,
            subtitle: "正在检测服务器连通性…",
            badgeText: "检测中",
            tooltip: "正在检测公网服务器连通性…");

        var cts = new CancellationTokenSource();
        _publicProbeCts = cts;
        _ = Task.Run(async () =>
        {
            (bool reachable, string message, _) = await PublicServerClient.CheckHealthAsync(url, cts.Token).ConfigureAwait(false);
            if (!reachable && !cts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(500, cts.Token).ConfigureAwait(false);
                    (reachable, message, _) = await PublicServerClient.CheckHealthAsync(url, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            Callable.From(() =>
            {
                if (!GodotObject.IsInstanceValid(this) || cts.IsCancellationRequested)
                {
                    return;
                }

                _publicServerProbing = false;
                _publicServerReachable = reachable;
                UpdateInternetCardState(
                    reachable: reachable,
                    clickable: true,
                    subtitle: reachable ? "房间码跨网联机" : $"{message}，点击重试",
                    badgeText: reachable ? null : "不可达",
                    tooltip: reachable
                        ? $"公网服务器已连接：{url}"
                        : $"公网服务器不可达（{message}），点击重试");
            }).CallDeferred();
        });
    }

    private void UpdateInternetCardState(bool reachable, bool clickable, string subtitle, string? badgeText, string tooltip)
    {
        Button internetButton = GetNode<Button>("%InternetButton");
        Control cardVisual = internetButton.GetNode<Control>("CardVisual");
        Label subtitleLabel = internetButton.GetNode<Label>("CardVisual/ClipPanel/TextBox/SubtitleLabel");
        PanelContainer statusBadge = GetNode<PanelContainer>("%StatusBadge");
        Label statusBadgeLabel = GetNode<Label>("%StatusBadgeLabel");

        internetButton.Disabled = !clickable;
        internetButton.TooltipText = tooltip;
        subtitleLabel.Text = subtitle;
        statusBadge.Visible = !string.IsNullOrEmpty(badgeText);
        statusBadgeLabel.Text = badgeText ?? string.Empty;
        cardVisual.Modulate = reachable ? Colors.White : new Color(0.66f, 0.69f, 0.72f, 0.88f);
        if (!reachable)
        {
            cardVisual.Position = Vector2.Zero;
            cardVisual.Scale = Vector2.One;
        }
    }

    private void RefreshProfileBar(ClientSettingsData settings)
    {
        TextureRect avatar = GetNode<TextureRect>("%AvatarIcon");
        Label nameLabel = GetNode<Label>("%PlayerNameLabel");
        avatar.Texture = _textures.GetAvatar(settings.AvatarId);
        nameLabel.Text = settings.PlayerName;
    }

    private Control? _singleRulesOverlay;

    private void OnSinglePressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        OpenSingleRulesDialog();
    }

    private void OpenSingleRulesDialog()
    {
        if (_singleRulesOverlay is not null && GodotObject.IsInstanceValid(_singleRulesOverlay))
        {
            _singleRulesOverlay.Visible = true;
            return;
        }

        var overlay = new Control
        {
            Name = "SingleRulesDialog",
            ZIndex = 30,
        };
        overlay.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        overlay.Theme = Theme;

        var dimmer = new ColorRect
        {
            Color = new Color(0.025f, 0.11f, 0.085f, 0.62f),
        };
        dimmer.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        overlay.AddChild(dimmer);

        var center = new CenterContainer();
        center.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        overlay.AddChild(center);

        var card = new PanelContainer
        {
            CustomMinimumSize = new Vector2(620, 0),
        };
        center.AddChild(card);

        var shell = new VBoxContainer();
        shell.AddThemeConstantOverride("separation", 0);
        card.AddChild(shell);

        var headerBar = new PanelContainer
        {
            CustomMinimumSize = new Vector2(0, 56),
            ThemeTypeVariation = "EmeraldHeader",
        };
        shell.AddChild(headerBar);

        var title = new Label
        {
            Text = "单机玩法设置",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            ThemeTypeVariation = "TitleLabel",
        };
        title.AddThemeFontSizeOverride("font_size", 26);
        title.AddThemeColorOverride("font_color", Colors.White);
        headerBar.AddChild(title);

        var margin = new MarginContainer();
        margin.AddThemeConstantOverride("margin_left", 24);
        margin.AddThemeConstantOverride("margin_top", 20);
        margin.AddThemeConstantOverride("margin_right", 24);
        margin.AddThemeConstantOverride("margin_bottom", 20);
        shell.AddChild(margin);

        var body = new VBoxContainer();
        body.AddThemeConstantOverride("separation", 16);
        margin.AddChild(body);

        var selector = new MatchRulesSelector
        {
            Value = ClientSettings.Current.ToMatchRules(),
        };
        body.AddChild(selector);

        var buttons = new HBoxContainer
        {
            Alignment = BoxContainer.AlignmentMode.Center,
        };
        buttons.AddThemeConstantOverride("separation", 16);
        body.AddChild(buttons);

        var cancelButton = new Button
        {
            Text = "取消",
            CustomMinimumSize = new Vector2(150, 48),
            FocusMode = FocusModeEnum.None,
            MouseDefaultCursorShape = CursorShape.PointingHand,
            ThemeTypeVariation = "PearlButton",
        };
        cancelButton.AddThemeFontSizeOverride("font_size", 20);
        cancelButton.Pressed += () =>
        {
            AudioManager.Instance?.PlaySfx(SfxKind.Button);
            overlay.QueueFree();
            _singleRulesOverlay = null;
        };
        buttons.AddChild(cancelButton);

        var startButton = new Button
        {
            Text = "开始对局",
            CustomMinimumSize = new Vector2(180, 48),
            FocusMode = FocusModeEnum.None,
            MouseDefaultCursorShape = CursorShape.PointingHand,
            ThemeTypeVariation = "GoldButton",
        };
        startButton.AddThemeFontSizeOverride("font_size", 20);
        startButton.Pressed += () =>
        {
            AudioManager.Instance?.PlaySfx(SfxKind.Button);
            MatchRules selected = selector.Value;
            ClientSettings.Update(current => current.WithMatchRules(selected));
            SinglePlayerRules = selected;
            Error sceneError = GetTree().ChangeSceneToFile(LocalGameScenePath);
            if (sceneError != Error.Ok)
            {
                ReportSceneSwitchFailure(sceneError, LocalGameScenePath);
            }
        };
        buttons.AddChild(startButton);

        UiFont.Apply(overlay);
        AddChild(overlay);
        _singleRulesOverlay = overlay;
    }

    private void OnLanPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        LanUiMode = LanUiMode.Browse;
        Error sceneError = GetTree().ChangeSceneToFile(NetworkLobbyScenePath);
        if (sceneError != Error.Ok)
        {
            ReportSceneSwitchFailure(sceneError, NetworkLobbyScenePath);
        }
    }

    private void OnReplayPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        Error sceneError = GetTree().ChangeSceneToFile(LocalReplayPickerScenePath);
        if (sceneError != Error.Ok)
        {
            ReportSceneSwitchFailure(sceneError, LocalReplayPickerScenePath);
        }
    }

    private void OnSettingsPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        SettingsDialog.Open(this);
    }

    private void OnQuitPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        GetTree().Quit(0);
    }

    /// <summary>单机直进启动：切换到本地对局场景。</summary>
    private void OpenLocalGame()
    {
        Error sceneError = GetTree().ChangeSceneToFile(LocalGameScenePath);
        if (sceneError != Error.Ok)
        {
            ReportSceneSwitchFailure(sceneError, LocalGameScenePath);
        }
    }

    /// <summary>回放启动：切换到只读回放播放器场景。</summary>
    private void OpenReplay()
    {
        Error sceneError = GetTree().ChangeSceneToFile(ReplayScenePath);
        if (sceneError != Error.Ok)
        {
            ReportSceneSwitchFailure(sceneError, ReplayScenePath);
        }
    }

    /// <summary>房主启动：切换到房主占位场景（宿主已在 <c>_Ready</c> 内启动）。</summary>
    private void OpenLanHost()
    {
        Error sceneError = GetTree().ChangeSceneToFile(LanHostScenePath);
        if (sceneError != Error.Ok)
        {
            ReportSceneSwitchFailure(sceneError, LanHostScenePath);
        }
    }

    /// <summary>加入/观战启动：切换到大厅占位场景（连按在该场景内发起）。</summary>
    private void OpenNetworkLobby()
    {
        Error sceneError = GetTree().ChangeSceneToFile(NetworkLobbyScenePath);
        if (sceneError != Error.Ok)
        {
            ReportSceneSwitchFailure(sceneError, NetworkLobbyScenePath);
        }
    }

    /// <summary>切场景失败不静默：一行 stderr 带目标场景与 Godot 错误名，界面留在原地、进程继续。</summary>
    /// <param name="error">ChangeSceneToFile 的返回值。</param>
    /// <param name="scenePath">切换失败的场景路径。</param>
    private static void ReportSceneSwitchFailure(Error error, string scenePath) =>
        GD.PrintErr("STARTUP SCENE FAILED: " + scenePath + "（" + error.ToString() + "）");

    internal static bool HasArgument(string[] arguments, string expected)
    {
        foreach (string argument in arguments)
        {
            if (string.Equals(argument, expected, System.StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>启动模式，按 D-M2-54 的优先级从高到低取值；一次启动只取首个命中。</summary>
    private enum StartupMode
    {
        /// <summary>无参数默认入口：打开主菜单（可带 <c>--record</c>）。</summary>
        Normal = 0,

        /// <summary>跳过主菜单直进本地单机对局（可带 <c>--record</c>）。</summary>
        Local = 1,

        /// <summary>观战直连。</summary>
        Spectate = 2,

        /// <summary>玩家直连。</summary>
        Join = 3,

        /// <summary>房主。</summary>
        Host = 4,

        /// <summary>回放播放。</summary>
        Replay = 5,

        /// <summary>冒烟。</summary>
        Smoke = 6,

        /// <summary>无 UI 自动对局。</summary>
        Autoplay = 7,
    }

    /// <summary>两条参数通道合并后的解析结果；选项出现即 Present，取值缺失时 MissingValue。</summary>
    /// <param name="Autoplay">是否给出 <c>--autoplay</c>。</param>
    /// <param name="Smoke">是否给出 <c>--smoke</c>。</param>
    /// <param name="Replay">回放选项。</param>
    /// <param name="Host">是否给出 <c>--host</c>。</param>
    /// <param name="Join">加入选项。</param>
    /// <param name="Spectate">观战选项。</param>
    /// <param name="Local">是否给出 <c>--local</c>。</param>
    /// <param name="Record">录制选项。</param>
    /// <param name="Room">房间码选项。</param>
    /// <param name="DiscoveryPort">发现端口选项。</param>
    /// <param name="GamePort">游戏端口选项。</param>
    private readonly record struct ParsedArguments(
        bool Autoplay,
        bool Smoke,
        OptionValue Replay,
        bool Host,
        OptionValue Join,
        OptionValue Spectate,
        bool Local,
        OptionValue Record,
        OptionValue Room,
        OptionValue DiscoveryPort,
        OptionValue GamePort);

    /// <summary>命令行选项的解析结果：是否出现，以及紧随其后的取值。</summary>
    /// <param name="Present">选项名是否出现在该参数通道里。</param>
    /// <param name="Value">取值；没有可用的后续 token 时为空串。</param>
    internal readonly record struct OptionValue(bool Present, string Value)
    {
        /// <summary>选项出现但没有非 <c>--</c> 开头的取值。</summary>
        public bool MissingValue => Present && Value.Length == 0;
    }
}