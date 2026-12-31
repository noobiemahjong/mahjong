using System.Globalization;
using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Protocol;
using Mahjong.Server.Http;
using Mahjong.Server.Logging;
using Mahjong.Server.Replay;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Session.Network.Discovery;
using Mahjong.Session.Replay;

namespace Mahjong.Server;

/// <summary>
/// 无头宿主入口：默认（无参数或不带 <c>--host</c>）只打印 <c>M0.1 SERVER OK</c> 并返回 0。
/// 带 <c>--host</c> 时复用 <see cref="TcpSessionHost"/> 与 <see cref="LanDiscoveryResponder"/> 起一个房间：
/// <c>--room</c> 空串或 6 个可见 ASCII、<c>--discovery-port</c> 缺省 47777、<c>--game-port</c> 必填；
/// <c>Bind</c>+<c>Start</c> 后打印一次 `LAN HOST READY port=&lt;p&gt;`，Ctrl+C 停止。
/// 参数缺值/越界、端口占用或内容加载失败时以 1 退出（T-5 §1）。
/// </summary>
internal static class Program
{
    /// <summary>进入公网多房间 + HTTP Minimal API 模式的开关。</summary>
    private const string ServeArgument = "--serve";

    /// <summary>进入房主模式的开关。</summary>
    private const string HostArgument = "--host";

    /// <summary>房间码参数；空串表示单房。</summary>
    private const string RoomArgument = "--room";

    /// <summary>UDP 发现端口参数。</summary>
    private const string DiscoveryPortArgument = "--discovery-port";

    /// <summary>TCP 游戏端口参数；房主模式必填。</summary>
    private const string GamePortArgument = "--game-port";

    /// <summary>房主就绪标记前缀（T-5 §1）。</summary>
    private const string ReadyMarkerPrefix = "LAN HOST READY port=";

    /// <summary>房间会话的逻辑 tick 率（20Hz，与客户端房主一致）。</summary>
    private const int TickRate = 20;

    /// <summary>20Hz 下的回合超时 tick（60s）。</summary>
    private const int TurnTimeoutTicks = 1200;

    /// <summary>20Hz 下的响应窗口超时 tick（15s）。</summary>
    private const int ResponseTimeoutTicks = 300;

    /// <summary>20Hz 下的断线宽限 tick（30s）。</summary>
    private const int GraceTicks = 600;

    private static int Main(string[] args)
    {
        if (args.Length > 0 && HasArgument(args, ServeArgument))
        {
            return RunServer(args);
        }

        if (args.Length == 0 || !HasArgument(args, HostArgument))
        {
            Console.WriteLine("M0.1 SERVER OK");
            return 0;
        }

        return RunHost(args);
    }

    /// <summary>装配并运行公网多房间 TCP 宿主与 HTTP Minimal API，直到 Ctrl+C。</summary>
    private static int RunServer(string[] args)
    {
        int defaultHttpPort = ReadEnvInt("PORT", 8080, 1, 65535);
        int httpPort = ReadEnvInt("MAHJONG_HTTP_PORT", defaultHttpPort, 1, 65535);
        int tcpPort = ReadEnvInt("MAHJONG_TCP_PORT", 9000, 0, 65535);
        int maxRooms = ReadEnvInt("MAHJONG_MAX_ROOMS", 64, 1, 1024);
        int replayRetention = ReadEnvInt("MAHJONG_REPLAY_RETENTION", FileReplayStore.DefaultMaxRetention, 1, 500);
        string replayDir = Environment.GetEnvironmentVariable(ReplayPaths.EnvironmentVariable) is { Length: > 0 } envDir
            ? envDir
            : ReplayPaths.DirectoryName;
        string? publicHost = Environment.GetEnvironmentVariable("MAHJONG_PUBLIC_HOST");
        string? publicWsUrl = Environment.GetEnvironmentVariable("MAHJONG_PUBLIC_WS_URL");
        ServerLogLevel logLevel = JsonLineLogger.ParseLevel(Environment.GetEnvironmentVariable("MAHJONG_LOG_LEVEL"));
        var logger = new JsonLineLogger(logLevel);
        Action<string> log = logger.AsCallback();
        int? publicTcpPort = int.TryParse(
            Environment.GetEnvironmentVariable("MAHJONG_PUBLIC_TCP_PORT"),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out int parsedPublicPort) && parsedPublicPort is >= 1 and <= 65535
            ? parsedPublicPort
            : null;

        RoomManager? rooms = null;
        MultiRoomTcpHost? tcpHost = null;
        WebApplication? webApp = null;
        try
        {
            string contentDirectory = ContentPaths.Resolve();
            ContentCatalog content = ContentCatalog.Load(contentDirectory);
            TableCatalog tables = TableCatalog.Load(Path.Combine(contentDirectory, "tables"));

            var replayStore = new FileReplayStore(replayDir, TimeProvider.System, log, replayRetention);
            rooms = new RoomManager(
                content,
                tables,
                new ServerSessionFactory(),
                TimeProvider.System,
                log,
                new RoomManagerOptions(MaxRooms: maxRooms, EnablePresentationPacing: true),
                replayHook: replayStore);
            tcpHost = new MultiRoomTcpHost(rooms, TimeProvider.System, log);
            if (tcpPort > 0)
            {
                tcpHost.Bind(tcpPort);
                tcpHost.Start();
            }
            else
            {
                tcpHost.StartWithoutTcp();
            }

            var httpOptions = new ServerHttpOptions(
                HttpPort: httpPort,
                TcpPort: tcpPort,
                PublicHost: publicHost,
                PublicTcpPort: publicTcpPort,
                PublicWsUrl: publicWsUrl);
            webApp = ServerWebApp.Build(
                rooms,
                () => tcpHost.Port,
                replayStore,
                new ReplayTokenService(TimeProvider.System),
                TimeProvider.System,
                httpOptions,
                args,
                acceptWebSocketConnection: tcpHost.AcceptExternalConnection);
            webApp.StartAsync().GetAwaiter().GetResult();

            logger.Log(ServerLogLevel.Info, "server_ready", $"http={httpPort} tcp={tcpHost.Port} ws=/ws maxRooms={maxRooms} retention={replayRetention}");
            Console.WriteLine($"SERVER READY http={httpPort} tcp={tcpHost.Port} ws=/ws");

            using var exit = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (_, eventArgs) =>
            {
                eventArgs.Cancel = true;
                exit.Set();
            };
            exit.Wait();
            logger.Log(ServerLogLevel.Info, "server_stopping", "received shutdown signal");
            return 0;
        }
        catch (Exception exception)
        {
            logger.Log(ServerLogLevel.Error, "server_failed", $"{exception.GetType().Name}: {exception.Message}");
            return 1;
        }
        finally
        {
            if (webApp is not null)
            {
                webApp.StopAsync().GetAwaiter().GetResult();
                webApp.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            if (tcpHost is not null)
            {
                tcpHost.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            rooms?.Dispose();
        }
    }

    private static int ReadEnvInt(string name, int fallback, int min, int max)
    {
        string? raw = Environment.GetEnvironmentVariable(name);
        if (int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int value)
            && value >= min && value <= max)
        {
            return value;
        }

        return fallback;
    }

    /// <summary>装配并运行一个房间，直到 Ctrl+C；成功返回 0，任何装配失败返回 1。</summary>
    /// <param name="args">完整命令行参数。</param>
    /// <returns>进程退出码。</returns>
    private static int RunHost(string[] args)
    {
        if (!TryReadPort(ParseOption(args, GamePortArgument), GamePortArgument, required: true, 0, out int gamePort))
        {
            return 1;
        }

        if (!TryReadPort(
                ParseOption(args, DiscoveryPortArgument),
                DiscoveryPortArgument,
                required: false,
                LanDiscoveryResponder.DefaultDiscoveryPort,
                out int discoveryPort))
        {
            return 1;
        }

        string roomCode = ParseOption(args, RoomArgument) is { Present: true, MissingValue: false } room
            ? room.Value
            : string.Empty;

        TcpSessionHost? host = null;
        LanDiscoveryResponder? responder = null;
        try
        {
            string contentDirectory = ContentPaths.Resolve();
            ContentCatalog content = ContentCatalog.Load(contentDirectory);
            TableCatalog tables = TableCatalog.Load(Path.Combine(contentDirectory, "tables"));

            var options = new TcpSessionHostOptions(
                roomCode,
                string.Empty,
                new SessionConfig(
                    null,
                    4,
                    TickRate,
                    TurnTimeoutTicks: TurnTimeoutTicks,
                    ResponseTimeoutTicks: ResponseTimeoutTicks,
                    GraceTicks: GraceTicks),
                content,
                tables,
                EnablePresentationPacing: true);
            host = new TcpSessionHost(options, new ServerSessionFactory(), TimeProvider.System, LogLine);
            host.Bind(gamePort);
            host.Start();

            responder = new LanDiscoveryResponder(
                discoveryPort,
                new ServerAdvertisement(roomCode, content, host.Port));
            DiscoveryStartResult started = responder.Start();
            if (!started.Started)
            {
                Console.Error.WriteLine($"发现端口 {discoveryPort} 启动失败：{started.Error}。");
                return 1;
            }

            Console.WriteLine(ReadyMarkerPrefix + host.Port.ToString(CultureInfo.InvariantCulture));
            Console.Error.WriteLine("房间已启动，按 Ctrl+C 停止。");

            using var exit = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (_, eventArgs) =>
            {
                eventArgs.Cancel = true;
                exit.Set();
            };
            exit.Wait();
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"LAN HOST FAILED: {exception.GetType().Name}: {exception.Message}");
            return 1;
        }
        finally
        {
            responder?.Dispose();
            if (host is not null)
            {
                host.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
    }

    /// <summary>解析一条选项：命中选项名后取紧随其后的非 <c>--</c> 开头 token 为取值。</summary>
    /// <param name="args">完整命令行参数。</param>
    /// <param name="name">选项名，含前导的两个连字符。</param>
    /// <returns>解析结果；未出现时 Present 为 false。</returns>
    private static OptionValue ParseOption(string[] args, string name)
    {
        for (int index = 0; index < args.Length; index++)
        {
            if (!string.Equals(args[index], name, StringComparison.Ordinal))
            {
                continue;
            }

            if (index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                return new OptionValue(true, args[index + 1]);
            }

            return new OptionValue(true, string.Empty);
        }

        return new OptionValue(false, string.Empty);
    }

    /// <summary>解析端口：必填项缺失、缺值或不在 1–65535 时写 stderr 并返回 false。</summary>
    /// <param name="option">解析出的选项。</param>
    /// <param name="name">选项名，用于错误文案。</param>
    /// <param name="required">是否必填。</param>
    /// <param name="fallback">非必填且未给出时的取值。</param>
    /// <param name="port">成功时的端口。</param>
    /// <returns>可继续时 true。</returns>
    private static bool TryReadPort(
        OptionValue option,
        string name,
        bool required,
        int fallback,
        out int port)
    {
        port = fallback;
        if (!option.Present)
        {
            if (required)
            {
                Console.Error.WriteLine($"{name} 是必需的。");
                return false;
            }

            return true;
        }

        if (option.MissingValue)
        {
            Console.Error.WriteLine($"{name} 需要一个端口参数。");
            return false;
        }

        if (!int.TryParse(option.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed)
            || parsed is < 1 or > 65535)
        {
            Console.Error.WriteLine($"{name} 的端口必须是 1-65535：{option.Value}");
            return false;
        }

        port = parsed;
        return true;
    }

    /// <summary>参数里是否出现该开关。</summary>
    /// <param name="args">完整命令行参数。</param>
    /// <param name="expected">开关名。</param>
    /// <returns>出现返回 true。</returns>
    private static bool HasArgument(string[] args, string expected)
    {
        foreach (string argument in args)
        {
            if (string.Equals(argument, expected, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>宿主日志走 stderr，stdout 只留标记行。</summary>
    private static void LogLine(string line) => Console.Error.WriteLine(line);

    /// <summary>命令行选项的解析结果。</summary>
    /// <param name="Present">选项名是否出现。</param>
    /// <param name="Value">取值；没有可用 token 时为空串。</param>
    private readonly record struct OptionValue(bool Present, string Value)
    {
        /// <summary>选项出现但没有取值。</summary>
        public bool MissingValue => Present && Value.Length == 0;
    }

    /// <summary>会话工厂适配：宿主只经 <see cref="ISessionHostFactory"/> 建同构权威会话。</summary>
    private sealed class ServerSessionFactory : ISessionHostFactory
    {
        /// <summary>建会话但不启动，交给大厅 Start 路径启动。</summary>
        public GameSession Create(
            SessionConfig config,
            ContentCatalog content,
            TableCatalog tables,
            ulong seed,
            Mahjong.Session.Sync.ISyncRecorder? recorder,
            string replayId) =>
            NetworkSessionFactory.Create(config, content, tables, seed, recorder, replayId);

        /// <summary>建会话并可选挂接服务端表现节奏接收器。</summary>
        public GameSession Create(
            SessionConfig config,
            ContentCatalog content,
            TableCatalog tables,
            ulong seed,
            Mahjong.Session.Sync.ISyncRecorder? recorder,
            string replayId,
            Mahjong.Session.Sync.IPresentationSink? presentation) =>
            NetworkSessionFactory.Create(config, content, tables, seed, recorder, replayId, presentation: presentation);
    }

    /// <summary>无头宿主的发现应答快照：房间身份随机 16 字节，人数/对局状态本批固定为 0/false。</summary>
    private sealed class ServerAdvertisement : IRoomAdvertisement
    {
        private readonly ushort _gamePort;

        internal ServerAdvertisement(string roomCode, ContentCatalog content, int gamePort)
        {
            RoomCode = roomCode;
            ContentHash = content.ContentHash;
            _gamePort = (ushort)gamePort;
            RoomId = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
        }

        /// <summary>房间身份的 16 字节原始值。</summary>
        public ReadOnlyMemory<byte> RoomId { get; }

        /// <summary>房间码；空串表示单房。</summary>
        public string RoomCode { get; }

        /// <summary>房间名。</summary>
        public string RoomName => "无头房间";

        /// <summary>房主名。</summary>
        public string HostName => "服务器";

        /// <summary>已加入玩家数；本批不由宿主公开大厅快照，固定 0。</summary>
        public byte Players => 0;

        /// <summary>座位数上限。</summary>
        public byte MaxPlayers => 4;

        /// <summary>对局 TCP 端口。</summary>
        public ushort GamePort => _gamePort;

        /// <summary>协议版本。</summary>
        public ushort ProtocolVersion => Mahjong.Core.Protocol.ProtocolVersion.Value;

        /// <summary>规则版本。</summary>
        public ushort RulesVersion => Mahjong.Core.Protocol.RulesVersion.Value;

        /// <summary>内容哈希 32 字节原文。</summary>
        public ReadOnlyMemory<byte> ContentHash { get; }

        /// <summary>逻辑 tick 率。</summary>
        public byte TickRate => TickRateConstant;

        /// <summary>房间未设密码。</summary>
        public bool HasPassword => false;

        /// <summary>是否在对局中；本批固定 false。</summary>
        public bool IsPlaying => false;

        /// <summary>tick 率的字节形式，与 <see cref="TickRate"/> 常量同源。</summary>
        private const byte TickRateConstant = (byte)Program.TickRate;
    }
}
