using System;
using System.Text;
using Godot;
using Mahjong.Client.Audio;
using Mahjong.Client.Input;
using Mahjong.Client.Network;
using Mahjong.Client.Settings;
using Mahjong.Client.UI;
using Mahjong.Client.View;
using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Settings;
using Mahjong.Session.Stream;

namespace Mahjong.Client;

/// <summary>
/// 局域网对局宿主（T-2c §4 D4）：从 <see cref="LanMatch"/> 取已移交的连接，把批/Sync 排空后交给 <see cref="LiveView"/>，
/// 每帧按「Build（仅新批/新 Sync 重建并缓存）→ BeginFrame → Render → RegisterOverlayButtons → DrainPointers → 倒计时」
/// 六步刷新牌桌；点击先过 <see cref="TableViewProjection.IsAllowed"/> 再写成 <c>Command</c> 上行。
/// 不读权威态、不预测/回滚/重发；seq 与 Ack 归 <see cref="LiveView"/>、读循环归 <see cref="LanConnection"/>。
/// 按钮只经 <see cref="ClickRouter.Register"/> 生效，不连 <c>Pressed</c>；失步时关连接回大厅。
/// </summary>
public partial class LanGame : Control
{
    /// <summary>固定四座：只有 0–3 视角进本场景，观战（255）留在大厅。</summary>
    private const int SeatCount = 4;

    /// <summary>返回主菜单场景；结算层的默认去向（不设 Browse，避免房主加入自己的房）。</summary>
    private const string StartupScenePath = "res://Startup.tscn";

    /// <summary>连接丢失后的返回去向：回大厅重新加入。</summary>
    private const string LobbyScenePath = "res://UI/NetworkLobby.tscn";

    /// <summary>失步结算层标题。</summary>
    private const string DesyncTitle = "同步失败";

    /// <summary>连接断开结算层标题。</summary>
    private const string DisconnectedTitle = "连接已断开";

    private readonly MousePointerSource _mouse = new();
    private readonly TouchPointerSource _touch = new();
    private readonly ClickRouter _clickRouter = new();

    private LanMatch? _match;
    private LanConnection? _connection;
    private LiveView? _live;

    private Table _table = null!;
    private Control _overlay = null!;
    private Label _title = null!;
    private Label _body = null!;
    private Button _continueButton = null!;
    private Button _restartButton = null!;
    private Button _backButton = null!;

    private TableViewState? _cached;
    private byte _selfSeat;
    private bool _isSpectator;
    private string? _spectatorModeLabel;
    private double _tickClock;
    private long _answeredRequestId;
    private ushort? _selectedTileId;
    private bool _roundShown;
    private bool _gameOverShown;
    private bool _connectionLost;
    private bool _connectionClosed;
    private bool _returnToLobby;

    /// <summary>
    /// 取节点、取对局上下文并建立实时视图：先排空交接期的批/Sync（大厅已把连接移交过来），再订阅
    /// <see cref="LanConnection.Closed"/>，最后按本座视角或观战视角（255）<see cref="LiveView.Build"/> 一次。
    /// 无对局上下文或座位既不在 0–3 也不是 255 时打一行 stderr 后离开本场景。
    /// </summary>
    public override void _Ready()
    {
        UiFont.Apply(this);
        _table = GetNode<Table>("Table");
        _table.SettingsPressed += OnSettingsPressed;
        _table.MenuPressed += OnBackPressed;
        _overlay = GetNode<Control>("ResultOverlay");
        _title = GetNode<Label>("%Title");
        _body = GetNode<Label>("%Body");
        _continueButton = GetNode<Button>("%ContinueButton");
        _restartButton = GetNode<Button>("%RestartButton");
        _backButton = GetNode<Button>("%BackButton");
        HideOverlay();

        AudioManager.Instance?.PlayBgm(BgmKind.Room);

        LanMatch? match = LanMatch.Current;
        if (match is null)
        {
            GD.PrintErr("LAN GAME FAILED: 没有可用的对局上下文。");
            LeaveTo(StartupScenePath);
            return;
        }

        if (match.SelfSeat >= SeatCount && match.SelfSeat != byte.MaxValue)
        {
            GD.PrintErr("LAN GAME FAILED: 座位 " + match.SelfSeat.ToString() + " 不进入牌桌。");
            LeaveTo(LobbyScenePath);
            return;
        }

        _match = match;
        _selfSeat = match.SelfSeat;
        _isSpectator = _selfSeat == byte.MaxValue;
        _connection = match.Connection;
        _spectatorModeLabel = _isSpectator
            ? (_connection.IsOmniscientSpectator ? Spectator.OmniscientBannerText : Spectator.BlindBannerText)
            : null;
        _live = new LiveView(match.Content, OnAckRequested, _isSpectator ? null : LoadTenpaiBuilder());

        // 交接期不丢帧：先排空大厅阶段已入队的批，再订阅事件；顺序反了会丢掉第一批。
        DrainConnection();
        _connection.Closed += OnConnectionClosed;
        ClientSettings.Changed += OnSettingsChanged;
        _cached = BuildSnapshot();

        GD.Print("LAN GAME READY seat=" + _selfSeat.ToString());
    }

    /// <summary>把鼠标/触摸事件喂给两条指针源；由 <see cref="_Process"/> 每帧排空。</summary>
    /// <param name="event">引擎原始输入事件。</param>
    public override void _UnhandledInput(InputEvent @event)
    {
        _mouse.Push(@event);
        _touch.Push(@event);
    }

    /// <summary>
    /// 每帧六步：<see cref="BuildFrame"/>（排空批/Sync，仅新批/新 Sync 才重建并缓存 <see cref="TableViewState"/>）→
    /// <see cref="ClickRouter.BeginFrame"/> → <see cref="Table.Render"/> → 登记结算层按钮 → 排空指针 →
    /// 推进倒计时时钟（下一帧的 <see cref="TableViewState.StatusLine"/> 由它给出剩余秒数）。
    /// </summary>
    /// <param name="delta">上一帧真实耗时（秒）。</param>
    public override void _Process(double delta)
    {
        if (_match is null || _live is null)
        {
            return;
        }

        TableViewState state = BuildFrame();
        _clickRouter.BeginFrame();
        _table.Render(state, _clickRouter, OnTile, OnAction);
        RegisterOverlayButtons();
        DrainPointers();
        UpdateCountdown(delta);
    }

    /// <summary>场景退出：停订阅并释放对局（关闭连接）；连接已释放时是空操作。</summary>
    public override void _ExitTree()
    {
        ClientSettings.Changed -= OnSettingsChanged;
        if (_connection is not null)
        {
            _connection.Closed -= OnConnectionClosed;
            _connection = null;
        }

        LanMatch? match = _match;
        _match = null;
        match?.Dispose();
    }

    /// <summary>
    /// 第一步：排空连接队列并投影。只有出现新批/新 Sync 才重建（<see cref="LiveView.Build"/> 会按视角旋转并读本座请求），
    /// 其余帧复用缓存；重建后把倒计时写进返回快照的 <see cref="TableViewState.StatusLine"/> 与 <see cref="TableViewState.CountdownSeconds"/>。
    /// </summary>
    /// <returns>本帧要渲染的快照。</returns>
    private TableViewState BuildFrame()
    {
        bool drained = DrainConnection();
        LiveView live = _live!;
        if (live.NeedsResync)
        {
            HandleDesync();
        }

        if (drained || _cached is null)
        {
            _cached = BuildSnapshot();
        }

        ApplyAnswerGate();
        PruneSelection();
        RefreshResultOverlay();
        return _cached with
        {
            SelectedTileId = _selectedTileId,
            StatusLine = ComposeStatusLine(_cached.StatusLine),
            CountdownSeconds = ComputeCountdownSeconds(),
        };
    }

    private void PruneSelection()
    {
        if (_selectedTileId is not { } selected)
        {
            return;
        }

        if (_isSpectator
            || _live?.OpenRequest is not { } request
            || !TableViewProjection.IsAllowed(request.Allowed, CommandVerb.Discard))
        {
            _selectedTileId = null;
            return;
        }

        IReadOnlyList<HandTileView> hand = _live.SelfHand;
        for (int index = 0; index < hand.Count; index++)
        {
            if (hand[index].Id == selected)
            {
                return;
            }
        }

        _selectedTileId = null;
    }

    /// <summary>加载查表并创建听牌构建器；失败只打印原因，牌桌照常运行但不显示听牌提示。</summary>
    private static TenpaiHintBuilder? LoadTenpaiBuilder()
    {
        try
        {
            string tablesDirectory = Path.Combine(ClientContentPaths.Resolve(), "tables");
            return new TenpaiHintBuilder(new WinChecker(TableCatalog.Load(tablesDirectory)));
        }
        catch (Exception exception)
        {
            GD.PrintErr("LAN GAME: 听牌提示不可用: " + exception.GetType().Name + ": " + exception.Message);
            return null;
        }
    }

    private TableViewState BuildSnapshot()
    {
        ushort[] avatars = [1, 2, 3, 4];
        string?[] names = [null, null, null, null];
        if (!_isSpectator && _selfSeat < SeatCount)
        {
            ClientSettingsData profile = ClientSettings.Current;
            avatars[_selfSeat] = profile.AvatarId;
            names[_selfSeat] = profile.PlayerName;
        }

        return _live!.Build(
            _selfSeat,
            _spectatorModeLabel,
            ComputeCountdownSeconds(),
            avatars,
            names!);
    }

    private void OnSettingsChanged(ClientSettingsData _) => _cached = null;

    private void OnSettingsPressed() => SettingsDialog.Open(this);

    /// <summary>排空连接的两个队列：批交给 <see cref="LiveView.ApplyBatch"/>（Ack 由它在应用成功后发出），Sync 交给 <see cref="LiveView.ApplySync"/>。</summary>
    /// <returns>取到过至少一批/一帧返回 true（据此决定是否重建快照）。</returns>
    private bool DrainConnection()
    {
        LanConnection? connection = _connection;
        LiveView? live = _live;
        if (connection is null || live is null)
        {
            return false;
        }

        bool drained = false;
        while (connection.TryDequeueBatch(out BatchFrame batch))
        {
            live.ApplyBatch(batch.Tick, batch.SeqBase, batch.Frames);

            // 倒计时以服务端批 tick 为锚，帧间只做显示用的线性推进。
            _tickClock = batch.Tick;

            drained = true;
        }

        while (connection.TryDequeueSync(out byte kind, out ReadOnlyMemory<byte> payload))
        {
            live.ApplySync(kind, payload);
            drained = true;
        }

        return drained;
    }

    /// <summary>把剩余响应时间写进状态行：剩余 tick = <c>DeadlineTick −</c> 本帧 tick 估计，向上取整到秒。</summary>
    /// <param name="baseLine">视图给出的状态行（同步中时是「同步中」）。</param>
    /// <returns>带剩余秒数的状态行；无本座请求时原样返回。</returns>
    private int ComputeCountdownSeconds()
    {
        if (_live?.OpenRequest is not { } request)
        {
            return -1;
        }

        int tickRate = _match?.TickRate ?? 0;
        if (tickRate <= 0)
        {
            return -1;
        }

        long remainingTicks = request.DeadlineTick - (long)_tickClock;
        if (remainingTicks < 0)
        {
            remainingTicks = 0;
        }

        return (int)((remainingTicks + tickRate - 1) / tickRate);
    }

    private string ComposeStatusLine(string baseLine)
    {
        int seconds = ComputeCountdownSeconds();
        if (seconds < 0)
        {
            return baseLine;
        }

        string suffix = "  剩余 " + seconds.ToString() + "s";
        return baseLine.Length == 0 ? suffix.TrimStart() : baseLine + suffix;
    }

    /// <summary>第六步：按真实时间推进显示用 tick 时钟；服务端批到达时由 <see cref="DrainConnection"/> 重新对齐。</summary>
    /// <param name="delta">上一帧真实耗时（秒）。</param>
    private void UpdateCountdown(double delta)
    {
        int tickRate = _match?.TickRate ?? 0;
        if (tickRate <= 0)
        {
            return;
        }

        _tickClock += delta * tickRate;
    }

    /// <summary>结算层可见时登记继续/返回；重开在局域网由宿主开新局，客户端不提供，故不登记也保持隐藏。</summary>
    private void RegisterOverlayButtons()
    {
        if (!_overlay.Visible)
        {
            return;
        }

        _clickRouter.Register(_backButton, OnBackPressed);
        if (_continueButton.Visible)
        {
            _clickRouter.Register(_continueButton, OnContinuePressed);
        }
    }

    /// <summary>第五步：排空两条指针源后逐条喂给点击路由。</summary>
    private void DrainPointers()
    {
        while (_mouse.TryRead(out PointerEvent mouseEvent))
        {
            _clickRouter.Feed(mouseEvent);
        }

        while (_touch.TryRead(out PointerEvent touchEvent))
        {
            _clickRouter.Feed(touchEvent);
        }
    }

    /// <summary>
    /// 手牌点击：只有本座请求允许 <see cref="CommandVerb.Discard"/> 且本请求未应答时才发出，
    /// <c>slot</c> 取手牌域真实槽位、<c>cardId</c> 取物理牌 id。
    /// </summary>
    /// <param name="tile">被点的展示项。</param>
    private void OnTile(HandTileView tile)
    {
        if (!CanSend() || _live?.OpenRequest is not { } request)
        {
            return;
        }

        if (_answeredRequestId == request.RequestId)
        {
            return;
        }

        if (!TableViewProjection.IsAllowed(request.Allowed, CommandVerb.Discard))
        {
            return;
        }

        if (_selectedTileId == tile.Id)
        {
            // 二次点击同一张牌 = 出牌。
            _selectedTileId = null;
            SendCommand(request, CommandVerb.Discard, (ushort)tile.HandSlot, tile.Id);
            return;
        }

        _selectedTileId = tile.Id;
    }

    /// <summary>动作按钮：先过 <see cref="TableViewProjection.IsAllowed"/> 门禁，通过后按动词取值发出（响应类动词 slot/cardId 为 0）。</summary>
    /// <param name="verb">被点的动词。</param>
    private void OnAction(CommandVerb verb)
    {
        if (!CanSend() || _live?.OpenRequest is not { } request)
        {
            return;
        }

        if (_answeredRequestId == request.RequestId)
        {
            return;
        }

        if (!TableViewProjection.IsAllowed(request.Allowed, verb))
        {
            return;
        }

        _selectedTileId = null;
        SendCommand(request, verb, 0, 0);
    }

    /// <summary>写出一条命令并锁定本请求：同一 <c>requestId</c> 禁点至 <c>RequestClosed</c> 到达（以 <see cref="LiveView.OpenRequest"/> 清空为准）。</summary>
    /// <param name="request">本座当前开放请求（提供 requestId 与被收窄的 Allowed）。</param>
    /// <param name="verb">命令动词。</param>
    /// <param name="slot">手牌槽位；响应类动词为 0。</param>
    /// <param name="cardId">物理牌 id；响应类动词为 0。</param>
    private void SendCommand(RequestOpenedPayload request, CommandVerb verb, ushort slot, ushort cardId)
    {
        LanConnection? connection = _connection;
        if (connection is null)
        {
            return;
        }

        _answeredRequestId = request.RequestId;
        _ = connection.SendCommandAsync(
            request.RequestId,
            connection.NextClientSeq(),
            verb,
            slot,
            cardId,
            CancellationToken.None);
    }

    /// <summary>请求已关闭或被新请求替换时解除禁点；服务端拒绝同样以 RequestClosed 到达为准，不会锁死。</summary>
    private void ApplyAnswerGate()
    {
        if (_answeredRequestId == 0)
        {
            return;
        }

        if (_live?.OpenRequest is not { } open || open.RequestId != _answeredRequestId)
        {
            _answeredRequestId = 0;
        }
    }

    /// <summary>可发命令：非观战、连接在、没有失步、结算层未挡在前面。</summary>
    /// <returns>可发送返回 true。</returns>
    private bool CanSend() =>
        !_isSpectator
        && !_connectionLost
        && !_overlay.Visible
        && _match is not null
        && _live is { NeedsResync: false };

    /// <summary>按标量字段刷新结算层：<see cref="LiveView.GameResult"/> 优先于 <see cref="LiveView.RoundResult"/>，新局开始（两个都为 null）时收起。</summary>
    private void RefreshResultOverlay()
    {
        LiveView? live = _live;
        if (live is null || _connectionLost)
        {
            return;
        }

        if (live.GameResult is { } game)
        {
            if (!_gameOverShown)
            {
                _gameOverShown = true;
                ShowGameOver(game);
            }

            return;
        }

        _gameOverShown = false;
        if (live.RoundResult is { } round)
        {
            if (!_roundShown)
            {
                _roundShown = true;
                ShowRoundResult(round);
            }

            return;
        }

        _roundShown = false;
        if (_overlay.Visible)
        {
            HideOverlay();
        }
    }

    /// <summary>一局结算：赢家、计分动作与四座本局净变化/总分（分数取本帧快照，不读权威态）。</summary>
    /// <param name="payload">局结束载荷。</param>
    private void ShowRoundResult(RoundEndedPayload payload)
    {
        int roundNo = _cached?.RoundNo ?? 0;
        _title.Text = "第 " + roundNo.ToString() + " 局结束";

        var body = new StringBuilder();
        body.Append(payload.WinnerSeat < 0 ? "流局" : "赢家 " + SeatName((byte)payload.WinnerSeat));
        body.Append('\n').Append("动作 ").Append(ActionName(payload.ActionType));
        for (int relativeSeat = 0; relativeSeat < SeatCount; relativeSeat++)
        {
            byte seat = SeatOfRelative(relativeSeat);
            body.Append('\n')
                .Append(PlayerDisplayName(relativeSeat))
                .Append(' ')
                .Append(FormatSigned(payload.ScoreDelta[seat]))
                .Append("  总分 ")
                .Append(FormatSigned(ScoreOfRelative(relativeSeat)));
        }

        _body.Text = body.ToString();
        _continueButton.Visible = true;
        ShowOverlay();
    }

    /// <summary>整场结算：四座总分与名次；没有「继续」，只能返回。</summary>
    /// <param name="payload">局终载荷。</param>
    private void ShowGameOver(GameEndedPayload payload)
    {
        _title.Text = "牌局结束";

        var body = new StringBuilder();
        for (int relativeSeat = 0; relativeSeat < SeatCount; relativeSeat++)
        {
            byte seat = SeatOfRelative(relativeSeat);
            body.Append(PlayerDisplayName(relativeSeat))
                .Append(' ')
                .Append(FormatSigned(payload.TotalScores[seat]))
                .Append('\n');
        }

        for (int rank = 0; rank < payload.Ranking.Length; rank++)
        {
            body.Append("第")
                .Append((rank + 1).ToString())
                .Append("名 ")
                .Append(SeatName(payload.Ranking[rank]))
                .Append('\n');
        }

        _body.Text = body.ToString();
        _continueButton.Visible = false;
        ShowOverlay();
    }

    /// <summary>失步出口：关连接（原因 <see cref="LanConnection.DesyncReason"/>）并显示「同步失败」，返回按钮回大厅。</summary>
    private void HandleDesync()
    {
        if (_connectionLost)
        {
            return;
        }

        _connectionLost = true;
        _returnToLobby = true;
        _connection?.Close(LanConnection.DesyncReason);
        GD.Print("LAN DESYNC seat=" + _selfSeat.ToString());
        ShowConnectionLost(DesyncTitle, "与宿主的同步中断，连接已关闭。");
    }

    /// <summary>连接事件回主线程：读循环在网络线程触发，容器原地只做 <c>CallDeferred</c>。</summary>
    /// <param name="reason">关闭原因。</param>
    private void OnConnectionClosed(string reason)
    {
        try
        {
            Callable.From(() => HandleConnectionClosed(reason)).CallDeferred();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>连接断开（失步已先行展示时不再覆盖）：显示原因并等待返回。</summary>
    /// <param name="reason">关闭原因。</param>
    private void HandleConnectionClosed(string reason)
    {
        if (_connectionClosed)
        {
            return;
        }

        _connectionClosed = true;
        if (_connectionLost)
        {
            return;
        }

        _connectionLost = true;
        if (_gameOverShown)
        {
            // 终局结算已经展示：保留它，只把输入关掉；返回仍回主菜单。
            return;
        }

        ShowConnectionLost(DisconnectedTitle, "原因：" + reason + "。");
    }

    /// <summary>连续/终局外的连接丢失层：无继续、有返回。</summary>
    /// <param name="title">标题。</param>
    /// <param name="detail">一行原因说明。</param>
    private void ShowConnectionLost(string title, string detail)
    {
        _returnToLobby = true;
        _title.Text = title;
        _body.Text = detail + "\n返回大厅重新加入。";
        _continueButton.Visible = false;
        ShowOverlay();
    }

    /// <summary>继续：收起结算层看牌桌；下一局由服务端 <c>RoundStarted</c> 驱动。</summary>
    private void OnContinuePressed()
    {
        if (_connectionLost || !_overlay.Visible)
        {
            return;
        }

        HideOverlay();
    }

    /// <summary>返回：正常结束回主菜单；只有连接丢失层回大厅重新加入（对局已经开过的房主不回 Browse）。</summary>
    private void OnBackPressed()
    {
        GetTree().ChangeSceneToFile(_returnToLobby ? LobbyScenePath : StartupScenePath);
    }

    /// <summary>Ack 出口：<see cref="LiveView"/> 整批应用成功后回调，只转交连接写出。</summary>
    /// <param name="ackSeq">最后应用的 seq。</param>
    private void OnAckRequested(long ackSeq)
    {
        LanConnection? connection = _connection;
        if (connection is null)
        {
            return;
        }

        _ = connection.SendAck(ackSeq);
    }

    /// <summary>延迟离开本场景（无对局上下文/座位非法时）。</summary>
    /// <param name="scenePath">目标场景。</param>
    private void LeaveTo(string scenePath)
    {
        Callable.From(() => GetTree().ChangeSceneToFile(scenePath)).CallDeferred();
    }

    private void ShowOverlay()
    {
        _overlay.Visible = true;
        _restartButton.Visible = false;
        _backButton.Visible = true;
        _table.Modulate = new Color(0.4f, 0.4f, 0.45f);
    }

    private void HideOverlay()
    {
        _overlay.Visible = false;
        _continueButton.Visible = false;
        _restartButton.Visible = false;
        _backButton.Visible = true;
        _table.Modulate = Colors.White;
    }

    private byte SeatOfRelative(int relativeSeat) =>
        _isSpectator ? (byte)relativeSeat : (byte)((_selfSeat + relativeSeat) % SeatCount);

    private string SeatName(byte seat) =>
        _isSpectator ? $"{seat + 1}号位" : TableViewProjection.RelativeName((seat - _selfSeat + SeatCount) % SeatCount);

    private string PlayerDisplayName(int relativeSeat) =>
        _isSpectator ? $"{relativeSeat + 1}号位" : TableViewProjection.RelativeName(relativeSeat);

    private int ScoreOfRelative(int relativeSeat) => _cached is null ? 0 : _cached.Players[relativeSeat].Score;

    private static string FormatSigned(int value) => value >= 0 ? "+" + value.ToString() : value.ToString();

    /// <summary>计分动作位集转中文说明；与单机结算层同一套措辞，双进程牌桌文案一致。</summary>
    /// <param name="type">计分动作位集。</param>
    /// <returns>用「、」连接的说明；无动作时为「无」。</returns>
    private static string ActionName(ScoreActionType type)
    {
        if (type == ScoreActionType.None)
        {
            return "无";
        }

        var parts = new List<string>(8);
        if ((type & ScoreActionType.SelfDrawn) != 0) parts.Add("自摸");
        if ((type & ScoreActionType.SevenPairs) != 0) parts.Add("七对");
        if ((type & ScoreActionType.ConcealedKong) != 0) parts.Add("暗杠");
        if ((type & ScoreActionType.ExposedKong) != 0) parts.Add("明杠");
        if ((type & ScoreActionType.KongSupplement) != 0) parts.Add("补杠");
        if ((type & ScoreActionType.KongUpFlower) != 0) parts.Add("杠上开花");
        if ((type & ScoreActionType.NoJoker) != 0) parts.Add("无鬼");
        if ((type & ScoreActionType.DealerStreak) != 0) parts.Add("连庄");
        if ((type & ScoreActionType.FollowingTheBanker) != 0) parts.Add("跟庄");
        if ((type & ScoreActionType.HorseWinner) != 0) parts.Add("中马");
        if ((type & ScoreActionType.RobbingTheKong) != 0) parts.Add("抢杠");
        if ((type & ScoreActionType.RobbingTheKongPayForEveryone) != 0) parts.Add("抢杠包三家");
        if ((type & ScoreActionType.KongUpFlowerPayForEveryone) != 0) parts.Add("杠上开花包三家");
        if ((type & ScoreActionType.TwelveCardsConceded) != 0) parts.Add("12 张包三家");
        return string.Join("、", parts);
    }
}
