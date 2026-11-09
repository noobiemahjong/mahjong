using System.Globalization;
using Godot;
using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Protocol;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Replay;

namespace Mahjong.Client;

/// <summary>
/// 客户端入口场景的根节点。普通启动打印就绪标记后延迟切到本地对局场景。
/// 带 <c>--smoke</c> 时加载内容目录与查表、打印 contentHash 与表条目数，固定帧数后以 0 退出。
/// 带 <c>--autoplay</c> 时跳过 UI，用四 Bot 会话同步跑完 8 局，打印终局标记后按结果退出。
/// 带 <c>--record</c> 时按同一套会话事件写回放文件，可与 <c>--autoplay</c> 组合，不能与 <c>--smoke</c> 或 <c>--replay</c> 同给。
/// 带 <c>--replay &lt;path&gt;</c> 时切到只读回放播放器场景，不建会话、不写盘，也不能与 <c>--record</c>/<c>--smoke</c>/<c>--autoplay</c> 同给。
/// 内容或查表加载失败时打印原因并以非 0 退出，供 AOT 冒烟脚本判定导出产物可用。
/// </summary>
public partial class Startup : Node
{
    /// <summary>触发冒烟模式的命令行参数。</summary>
    private const string SmokeArgument = "--smoke";

    /// <summary>触发无 UI 自动对局模式的命令行参数；与 <c>--smoke</c> 同时给出时优先。</summary>
    private const string AutoplayArgument = "--autoplay";

    /// <summary>开启回放录制的命令行参数；紧随其后的 token 是回放目录。</summary>
    private const string RecordArgument = "--record";

    /// <summary>回放播放参数；紧随其后的 token 是 .mjr 文件路径。</summary>
    private const string ReplayArgument = "--replay";

    /// <summary>没有显式目录时的回放目录，按 user:// 解析后交给回放路径解析。</summary>
    private const string DefaultReplayDirectory = "user://replays";

    /// <summary>冒烟模式退出前保持运行的帧数，用于覆盖首帧初始化。</summary>
    private const int SmokeFrameLimit = 30;

    /// <summary>普通启动进入的本地对局场景。</summary>
    private const string LocalGameScenePath = "res://LocalGame.tscn";

    /// <summary>回放播放场景；由 <c>--replay</c> 分支在 <c>_Ready</c> 结束后延迟切入。</summary>
    internal const string ReplayScenePath = "res://ReplayPlayer.tscn";

    /// <summary>自动对局的固定种子；同 seed 同输入序列得到同一场对局。</summary>
    private const ulong AutoplaySeed = 20261031UL;

    /// <summary>自动对局的逻辑 tick 频率；与单机对局一致的 10Hz。</summary>
    private const int AutoplayTickRate = 10;

    /// <summary>自动对局的全局步数上限；超出视为流程未收敛，按失败退出。</summary>
    private const int AutoplayMaxTicks = 1_000_000;

    /// <summary>8 局赛制的总轮数；只用于校验事件计数，不参与输出。</summary>
    private const int AutoplayRoundCount = 8;

    /// <summary>全景观察座位：事件编码不做可见性过滤。</summary>
    private const byte FullViewSeat = 255;

    private bool _smokeMode;
    private bool _autoplayMode;
    private bool _replayMode;
    private bool _failed;
    private int _elapsedFrames;

    /// <summary>本次启动是否开启回放录制；由 <c>--record</c> 决定。</summary>
    internal static bool RecordEnabled { get; private set; }

    /// <summary>命令行给出的回放目录原值；为空时用默认目录。</summary>
    internal static string ReplayDirectory { get; private set; } = string.Empty;

    /// <summary>命令行给出的回放文件路径；由 <c>--replay</c> 决定，播放器场景只读该值。</summary>
    internal static string ReplayFilePath { get; private set; } = string.Empty;

    public override void _Ready()
    {
        GD.Print("M0.1 START");

        // 引擎把 -- 之后的自定义参数拆进用户参数，导出版直接传参时则落在普通参数里，两处都要认。
        string[] arguments = OS.GetCmdlineArgs();
        string[] userArguments = OS.GetCmdlineUserArgs();
        _smokeMode = HasArgument(arguments, SmokeArgument)
            || HasArgument(userArguments, SmokeArgument);
        _autoplayMode = HasArgument(arguments, AutoplayArgument)
            || HasArgument(userArguments, AutoplayArgument);

        // 选项解析也走双通道，普通参数（-- 之前）优先于用户参数。
        OptionValue recordOption = ParseOptionValue(arguments, RecordArgument);
        if (!recordOption.Present)
        {
            recordOption = ParseOptionValue(userArguments, RecordArgument);
        }

        OptionValue replayOption = ParseOptionValue(arguments, ReplayArgument);
        if (!replayOption.Present)
        {
            replayOption = ParseOptionValue(userArguments, ReplayArgument);
        }

        if (!TryApplyRecord(recordOption, arguments, userArguments))
        {
            return;
        }

        if (!TryApplyReplay(replayOption))
        {
            return;
        }

        if (_autoplayMode)
        {
            // --autoplay 优先于 --smoke：两者同时给出时不切 UI，也不跑冒烟模式。
            RunAutoplay();
            return;
        }

        if (_smokeMode)
        {
            try
            {
                string contentDirectory = ContentPaths.Resolve();
                ContentCatalog content = ContentCatalog.Load(contentDirectory);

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

            return;
        }

        // 延迟到本帧 _Ready 之后切场景：同步 ChangeSceneToFile 会切断当前场景的初始化。
        if (_replayMode)
        {
            Callable.From(OpenReplay).CallDeferred();
            return;
        }

        Callable.From(OpenLocalGame).CallDeferred();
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
    /// 无 UI 自动对局：装配四 Bot 会话并推进到 8 局结束，校验局数、终局事件、总分零和与名次排列后退出。
    /// 成功打印 <c>GAME OK rounds=&lt;事件计数&gt;</c> 并以 0 退出；任一步失败打印 <c>AUTOPLAY FAILED</c> 并以 1 退出，失败路径不打印成功标记。
    /// 全程同步单线程；未给 <c>--record</c> 时不写盘。
    /// </summary>
    private void RunAutoplay()
    {
        try
        {
            string contentDirectory = ContentPaths.Resolve();
            ContentCatalog content = ContentCatalog.Load(contentDirectory);
            TableCatalog tables = TableCatalog.Load(Path.Combine(contentDirectory, "tables"));

            SessionConfig config = new(null, 4, AutoplayTickRate);
            ReplayRecorder? recorder = CreateRecorder(content, config, AutoplaySeed, out string replayId);
            GameSession session = LocalSessionFactory.CreateFourBots(
                content,
                tables,
                AutoplaySeed,
                AutoplayTickRate,
                recorder,
                replayId);
            session.Start();

            // 逻辑就绪终点：会话已装配且已启动，但尚未推进任何 tick。
            GD.Print("AUTOPLAY READY");

            int roundStarts = 0;
            int roundEnds = 0;
            bool gameEnded = false;
            GameEndedPayload gameResult = default;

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

                // 每步立即排空事件缓冲，计数器只累计本次推进产出的结算事件。
                foreach (SessionEvent sessionEvent in session.DrainEvents(FullViewSeat))
                {
                    switch (sessionEvent.Kind)
                    {
                        case SessionEventKind.RoundStarted:
                            roundStarts++;
                            break;
                        case SessionEventKind.RoundEnded:
                            roundEnds++;
                            break;
                        case SessionEventKind.GameEnded:
                            gameEnded = true;
                            gameResult = SessionEventPayloadReader.ReadGameEnded(sessionEvent);
                            break;
                    }
                }
            }

            VerifyAutoplayResult(roundStarts, roundEnds, gameEnded, gameResult);
            GD.Print($"GAME OK rounds={roundEnds}");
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
    /// <returns>已装配的录制器；未开启录制或打开失败时为 null。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="content"/> 或 <paramref name="config"/> 为 null。</exception>
    internal static ReplayRecorder? CreateRecorder(
        ContentCatalog content,
        SessionConfig config,
        ulong seed,
        out string replayId)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(config);
        replayId = string.Empty;
        if (!RecordEnabled)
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
            ReplayRecorder recorder = new(ReplayWriter.Create(path, BuildHeader(content, config, seed, createdAtUnixMs)));
            replayId = id;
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
    /// 组装单机回放头：协议/规则/内容摘要取常量与内容目录，座位按单机口径填零令牌、零头像与固定名，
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
        long createdAtUnixMs)
    {
        ReplaySeatInfo[] seats = new ReplaySeatInfo[ReplayFormat.SeatCount];
        for (int seat = 0; seat < seats.Length; seat++)
        {
            byte seatId = (byte)seat;
            seats[seat] = new ReplaySeatInfo(
                seatId,
                new byte[ReplayFormat.ContentHashSize],
                "玩家" + (seat + 1).ToString(CultureInfo.InvariantCulture),
                0,
                config.HumanSeat != seatId);
        }

        ReplaySettingsEntry[] settings =
        [
            new(ReplayFormat.RulesKey, RulesVersion.Value.ToString(CultureInfo.InvariantCulture)),
            new(ReplayFormat.TurnTimeoutKey, config.TurnTimeoutTicks.ToString(CultureInfo.InvariantCulture)),
            new(ReplayFormat.ResponseTimeoutKey, config.ResponseTimeoutTicks.ToString(CultureInfo.InvariantCulture)),
        ];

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
    /// 校验并落地 <c>--record</c>：缺失取值、与 <c>--replay</c> 或 <c>--smoke</c> 同给时打印原因并以 1 退出；
    /// 通过后记下目录原值，录制装配留给自动对局与本地对局场景。
    /// </summary>
    /// <param name="recordOption">解析出的 <c>--record</c> 结果。</param>
    /// <param name="arguments">普通参数通道。</param>
    /// <param name="userArguments">用户参数通道。</param>
    /// <returns>可以继续启动时为 true；已打印失败并请求退出时为 false。</returns>
    private bool TryApplyRecord(OptionValue recordOption, string[] arguments, string[] userArguments)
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

        if (HasArgument(arguments, ReplayArgument) || HasArgument(userArguments, ReplayArgument))
        {
            GD.PrintErr($"{RecordArgument} 不能与 {ReplayArgument} 同时使用。");
            GetTree().Quit(1);
            return false;
        }

        if (_smokeMode)
        {
            GD.PrintErr($"{RecordArgument} 不能与 {SmokeArgument} 同时使用。");
            GetTree().Quit(1);
            return false;
        }

        RecordEnabled = true;
        ReplayDirectory = recordOption.Value;
        GD.Print($"RECORD ON {recordOption.Value}");
        return true;
    }

    /// <summary>
    /// 校验并落地 <c>--replay</c>：缺失取值、与 <c>--record</c>/<c>--smoke</c>/<c>--autoplay</c> 同给时打印原因并以 1 退出；
    /// 通过后记下文件路径，播放器场景在 <c>_Ready</c> 结束后延迟切入。
    /// </summary>
    /// <param name="replayOption">解析出的 <c>--replay</c> 结果。</param>
    /// <returns>可以继续启动时为 true；已打印失败并请求退出时为 false。</returns>
    private bool TryApplyReplay(OptionValue replayOption)
    {
        if (!replayOption.Present)
        {
            return true;
        }

        if (replayOption.MissingValue)
        {
            GD.PrintErr($"{ReplayArgument} 需要一个回放文件参数。");
            GetTree().Quit(1);
            return false;
        }

        if (RecordEnabled)
        {
            GD.PrintErr($"{ReplayArgument} 不能与 {RecordArgument} 同时使用。");
            GetTree().Quit(1);
            return false;
        }

        if (_smokeMode)
        {
            GD.PrintErr($"{ReplayArgument} 不能与 {SmokeArgument} 同时使用。");
            GetTree().Quit(1);
            return false;
        }

        if (_autoplayMode)
        {
            GD.PrintErr($"{ReplayArgument} 不能与 {AutoplayArgument} 同时使用。");
            GetTree().Quit(1);
            return false;
        }

        _replayMode = true;
        ReplayFilePath = replayOption.Value;
        return true;
    }

    /// <summary>在一条参数通道里解析选项：命中选项名后取紧随其后的非 <c>--</c> 开头 token 为取值。</summary>
    /// <param name="arguments">参数通道，通常是普通参数或用户参数。</param>
    /// <param name="name">选项名，含前导的两个连字符。</param>
    /// <returns>解析结果；选项未出现时 Present 为 false。</returns>
    private static OptionValue ParseOptionValue(string[] arguments, string name)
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

    /// <summary>
    /// 自动对局的结束校验：8 局开始/结束事件齐全、收到 GameEnded、四家总分和为 0、名次是 0..3 的排列。
    /// 任一不满足抛 <see cref="InvalidOperationException"/>，由 <see cref="RunAutoplay"/> 的失败路径以 1 退出。
    /// </summary>
    /// <param name="roundStarts">RoundStarted 事件计数。</param>
    /// <param name="roundEnds">RoundEnded 事件计数。</param>
    /// <param name="gameEnded">是否收到 GameEnded 事件。</param>
    /// <param name="gameResult">GameEnded 的 payload；仅在 <paramref name="gameEnded"/> 为 true 时有效。</param>
    /// <exception cref="InvalidOperationException">局数、终局事件、总分或名次不满足契约。</exception>
    private static void VerifyAutoplayResult(int roundStarts, int roundEnds, bool gameEnded, GameEndedPayload gameResult)
    {
        if (roundStarts != AutoplayRoundCount)
        {
            throw new InvalidOperationException($"RoundStarted 事件数={roundStarts}，期望 {AutoplayRoundCount}。");
        }

        if (roundEnds != AutoplayRoundCount)
        {
            throw new InvalidOperationException($"RoundEnded 事件数={roundEnds}，期望 {AutoplayRoundCount}。");
        }

        if (!gameEnded)
        {
            throw new InvalidOperationException("会话已结束但没有收到 GameEnded 事件。");
        }

        if (gameResult.TotalScores.Length != GameState.PlayerCount)
        {
            throw new InvalidOperationException(
                $"TotalScores 长度={gameResult.TotalScores.Length}，期望 {GameState.PlayerCount}。");
        }

        int total = 0;
        foreach (int score in gameResult.TotalScores)
        {
            total += score;
        }

        if (total != 0)
        {
            throw new InvalidOperationException($"TotalScores 四家之和={total}，期望 0。");
        }

        if (gameResult.Ranking.Length != GameState.PlayerCount)
        {
            throw new InvalidOperationException(
                $"Ranking 长度={gameResult.Ranking.Length}，期望 {GameState.PlayerCount}。");
        }

        var rankedSeats = new bool[GameState.PlayerCount];
        foreach (byte seat in gameResult.Ranking)
        {
            if (seat >= GameState.PlayerCount || rankedSeats[seat])
            {
                throw new InvalidOperationException("Ranking 不是 0..3 的排列。");
            }

            rankedSeats[seat] = true;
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

    /// <summary>普通启动：切换到本地对局场景。</summary>
    private void OpenLocalGame() => GetTree().ChangeSceneToFile(LocalGameScenePath);

    /// <summary>回放启动：切换到只读回放播放器场景。</summary>
    private void OpenReplay() => GetTree().ChangeSceneToFile(ReplayScenePath);

    private static bool HasArgument(string[] arguments, string expected)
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

    /// <summary>命令行选项的解析结果：是否出现，以及紧随其后的取值。</summary>
    /// <param name="Present">选项名是否出现在该参数通道里。</param>
    /// <param name="Value">取值；没有可用的后续 token 时为空串。</param>
    private readonly record struct OptionValue(bool Present, string Value)
    {
        /// <summary>选项出现但没有非 <c>--</c> 开头的取值。</summary>
        public bool MissingValue => Present && Value.Length == 0;
    }
}
