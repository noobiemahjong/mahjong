using System;
using System.Diagnostics;
using System.Globalization;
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
using Mahjong.Core.Protocol;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Session.Network.Discovery;
using Mahjong.Session.Replay;
using Mahjong.Session.Settings;
using Mahjong.Session.Sync;

namespace Mahjong.Client;

/// <summary>
/// 局域网对局宿主（M2.6 T-6）：直接运行镜像模式 <see cref="GameSession"/>（<c>IRandomSource == null</c>），
/// 由 <see cref="NetworkSyncChannel"/> 消费 <see cref="LanConnection"/> 解码出的 <c>SyncBatch</c> 同步原语，
/// <c>UiDetached</c> 追帧期复用 <see cref="MirrorCatchupRunner"/> 有界高速追帧至 <c>UiAttached</c>，
/// 常态下与 <see cref="LocalGame"/> 共用同一套 <see cref="TableViewProjection.Project(GameSession, ContentCatalog, byte, ushort?, string, IReadOnlyList{CommandVerb}, IReadOnlyList{ushort}?, IReadOnlyList{string}?, IReadOnlyList{TileView}?, ushort?, int, string?, IReadOnlyList{IReadOnlyList{TileView}}?, IReadOnlyList{ushort?}?, IReadOnlyList{bool}?, TenpaiHintBuilder?, bool)"/>、
/// <see cref="TenpaiHintBuilder"/> 与 <see cref="IPresentationSink"/>。
/// </summary>
public partial class LanGame : Control
{
    private const int SeatCount = GameState.PlayerCount;
    private const int MaxLiveStepsPerFrame = 256;
    private const double SkillPauseSeconds = 1.15;
    private const double RoundRevealPauseSeconds = 1.0;
    private const double DiscardPauseSeconds = 0.55;
    private const double MinOptimisticDiscardPauseSeconds = 0.12;
    private const double ForegroundProbeTimeoutSeconds = 3.0;
    private const ulong DoubleClickWindowMsec = 600;
    private const string StartupScenePath = "res://Startup.tscn";
    private const string LobbyScenePath = "res://UI/NetworkLobby.tscn";
    private const string DesyncTitle = "同步失败";
    private const string DisconnectedTitle = "连接已断开";

    private readonly MousePointerSource _mouse = new();
    private readonly TouchPointerSource _touch = new();
    private readonly ClickRouter _clickRouter = new();
    private readonly List<(byte HorseSeat, ushort TileId)> _roundHorses = [];
    private readonly List<ushort>[] _revealedIds = [[], [], [], []];
    private readonly ushort?[] _lastDrawnTileIds = new ushort?[SeatCount];
    private readonly bool[] _hasDrawnTile = new bool[SeatCount];

    private LanMatch? _match;
    private LanConnection? _connection;
    private Action<string>? _connectionClosedHandler;
    private TableCatalog? _tables;
    private SessionConfig? _sessionConfig;
    private SeatProfileEntry[]? _seatProfiles;
    private NetworkSyncChannel? _channel;
    private LanUiPlayerProxy? _lanProxy;
    private DetachablePresentationSink? _presentation;
    private GameSession? _session;
    private MirrorCatchupRunner? _catchup;
    private TenpaiHintBuilder? _tenpaiBuilder;

    private Table _table = null!;
    private RoundResultDialog _roundDialog = null!;
    private GameResultDialog _gameDialog = null!;
    private Control _disconnectOverlay = null!;
    private Label _disconnectTitle = null!;
    private Label _disconnectBody = null!;
    private Button _disconnectRetryButton = null!;
    private Button _disconnectBackButton = null!;

    private readonly object _reconnectGate = new();
    private readonly ReconnectBackoff _reconnectBackoff = new();
    private CancellationTokenSource? _reconnectCts;
    private CancellationTokenSource? _reconnectDelayCts;
    private bool _reconnecting;
    private bool _reconnectTimedOut;
    private bool _reconnectTerminal;
    private int _reconnectAttempt;
    private long _lastClientSeq;
    private long _lastAppliedSeq;
    private double _foregroundProbeRemaining;
    private long _foregroundProbeBaseline;
    private bool _exiting;
    private bool _voluntaryLeaving;

    private TableViewState? _cached;
    private byte _selfSeat;
    private bool _isSpectator;
    private string? _spectatorModeLabel;
    private ushort? _selectedTileId;
    private ushort? _lastClickedTileId;
    private ulong _lastClickTimeMsec;
    private readonly record struct PendingOptimisticDiscard(
        long DecisionId,
        ushort CardId,
        TileType TileType,
        double SentAtMono);

    private ushort _lastDiscardedCardId;
    private (byte Seat, Tile Tile)? _pendingSupplementKong;
    private PendingOptimisticDiscard? _pendingDiscard;
    private sbyte _roundWinnerSeat = -1;
    private byte _finishedRoundNo = 1;
    private string _lastAction = "同步中";
    private RoundResult? _roundResult;
    private (IReadOnlyList<short> TotalScores, IReadOnlyList<byte> Ranking)? _gameResult;
    private bool _roundShown;
    private bool _roundDismissed;
    private byte _roundContinuePendingMask;
    private byte _roundContinueReadyMask;
    private bool _gameOverShown;
    private bool _finalRoundResultDismissed;
    private bool _returnToRoom;
    private bool _horseRevealPending;
    private bool _horsesRevealedOnTable;
    private bool _dealAnimating;
    private double _presentationPauseRemaining;
    private bool _connectionLost;
    private bool _connectionClosed;
    private bool _returnToLobby;
    private bool _replaySaved;

    private bool IsPresentationBusy => _dealAnimating || _presentationPauseRemaining > 0;

    private void RequestPresentationPause(double seconds) =>
        _presentationPauseRemaining = Math.Max(_presentationPauseRemaining, seconds);

    /// <summary>初始化镜像同构会话、网络同步通道与追帧器，并排空大厅移交期间已到达的批次。</summary>
    public override void _Ready()
    {
        UiFont.Apply(this);
        _table = GetNode<Table>("Table");
        _table.SettingsPressed += OnSettingsPressed;
        _table.MenuPressed += OnTableBackPressed;
        _clickRouter.EmptyClicked += OnEmptyClicked;
        _roundDialog = GetNode<RoundResultDialog>("RoundResultDialog");
        _gameDialog = GetNode<GameResultDialog>("GameResultDialog");
        _roundDialog.ContinuePressed += OnContinuePressed;
        _gameDialog.RestartPressed += OnReturnToRoomPressed;
        _gameDialog.BackPressed += OnBackToMenuPressed;
        _disconnectOverlay = GetNode<Control>("DisconnectOverlay");
        _disconnectTitle = GetNode<Label>("%Title");
        _disconnectBody = GetNode<Label>("%Body");
        _disconnectRetryButton = GetNode<Button>("%RetryButton");
        _disconnectBackButton = GetNode<Button>("%BackButton");
        _disconnectRetryButton.Pressed += OnRetryPressed;
        _disconnectBackButton.Pressed += OnBackPressed;
        HideOverlay();
        DisplayServer.ScreenSetKeepOn(true);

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

        TableCatalog tables;
        try
        {
            string tablesDirectory = Path.Combine(ClientContentPaths.Resolve(), "tables");
            tables = TableCatalog.Load(tablesDirectory);
        }
        catch (Exception exception)
        {
            GD.PrintErr("LAN GAME FAILED: 查表加载失败: " + exception.GetType().Name + ": " + exception.Message);
            LeaveTo(StartupScenePath);
            return;
        }

        _match = match;
        _tables = tables;
        _seatProfiles = match.SeatProfiles;
        _selfSeat = match.SelfSeat;
        _isSpectator = _selfSeat == byte.MaxValue;
        _connection = match.Connection;
        ClientSettings.Changed += OnSettingsChanged;
        InitializeMirrorSession(match.Welcome, match.Connection);

        GD.Print("LAN GAME READY seat=" + _selfSeat.ToString());
    }

    private void InitializeMirrorSession(WelcomeMessage welcome, LanConnection connection)
    {
        if (_match is null || _tables is null)
        {
            return;
        }

        _connection = connection;
        _pendingDiscard = null;
        _spectatorModeLabel = _isSpectator
            ? (connection.IsOmniscientSpectator ? Spectator.OmniscientBannerText : Spectator.BlindBannerText)
            : null;

        WinChecker winChecker = new(_tables);
        _tenpaiBuilder = _isSpectator ? null : new TenpaiHintBuilder(winChecker);

        SyncStreamViewer viewer = _isSpectator
            ? (connection.IsOmniscientSpectator ? SyncStreamViewer.Panorama : SyncStreamViewer.Spectator)
            : SyncStreamViewer.ForSeat(_selfSeat);

        _channel = new NetworkSyncChannel(viewer, welcome.TickRate, OnAckRequested);
        SessionConfig config = BuildSessionConfig(welcome, _isSpectator ? null : _selfSeat);
        _sessionConfig = config;
        MatchRules effectiveRules = config.Rules ?? MatchRules.FromContent(_match.Content);
        TileType initialJoker = effectiveRules.Joker.Mode == JokerMode.FixedType && effectiveRules.Joker.Type.HasValue
            ? effectiveRules.Joker.Type.GetValueOrDefault()
            : default;

        IPlayerProxy[] proxies = new IPlayerProxy[SeatCount];
        _lanProxy = null;
        for (byte seat = 0; seat < SeatCount; seat++)
        {
            if (!_isSpectator && seat == _selfSeat)
            {
                _lanProxy = new LanUiPlayerProxy(
                    seat,
                    winChecker,
                    () => _session is null ? initialJoker : _session.CurrentJoker,
                    OnSendCommand);
                proxies[seat] = _lanProxy;
            }
            else
            {
                proxies[seat] = new SpectatorNullProxy(seat);
            }
        }

        _presentation = new DetachablePresentationSink(new LanPresentationSink(this), initiallyDetached: false);
        _session = LocalSessionFactory.CreateMirror(
            config,
            _match.Content,
            _tables,
            _channel,
            proxies,
            _presentation);
        _session.Start();
        _catchup = new MirrorCatchupRunner(_session, _channel, _presentation);

        // 交接期不丢帧：先排空大厅/重放阶段已入队的 SyncBatch 并推进镜像，再订阅事件。
        DrainAndStep(0);
        Action<string> closedHandler = reason => OnConnectionClosed(connection, reason);
        _connectionClosedHandler = closedHandler;
        connection.Closed += closedHandler;
        _cached = BuildSnapshot();
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        _mouse.Push(@event);
        _touch.Push(@event);
    }

    public override void _Notification(int what)
    {
        if (what == (int)MainLoop.NotificationApplicationResumed
            || what == (int)MainLoop.NotificationApplicationFocusIn)
        {
            OnForegroundResumed();
        }
    }

    public override void _Process(double delta)
    {
        if (_match is null || _session is null || _channel is null)
        {
            return;
        }

        if (_foregroundProbeRemaining > 0 && !_connectionLost && !_reconnecting && _connection is { } probeConn)
        {
            if (probeConn.LastInboundTimestamp != _foregroundProbeBaseline)
            {
                _foregroundProbeRemaining = 0;
            }
            else
            {
                _foregroundProbeRemaining -= delta;
                if (_foregroundProbeRemaining <= 0)
                {
                    _foregroundProbeRemaining = 0;
                    probeConn.Close("foreground-probe-timeout");
                }
            }
        }

        TableViewState state = BuildFrame(delta);
        if (_roundDialog.Visible)
        {
            _roundDialog.UpdateCountdown(ComputeCountdownSeconds());
        }

        _clickRouter.BeginFrame();
        _table.Render(state, _clickRouter, OnTile, OnAction, OnTileSwipedUp);
        DrainPointers();
    }

    public override void _ExitTree()
    {
        _exiting = true;
        CancelReconnect();
        DisplayServer.ScreenSetKeepOn(false);
        _table?.CancelHorseReveal();
        ClientSettings.Changed -= OnSettingsChanged;
        DetachConnectionHandler();
        _connection = null;

        LanMatch? match = _match;
        _match = null;
        try
        {
            match?.Dispose();
        }
        finally
        {
            if (!_returnToRoom)
            {
                LanHostMode? hostMode = Startup.HostMode;
                if (hostMode is not null)
                {
                    Startup.ClearHost();
                    _ = hostMode.DisposeAsync();
                }
            }
        }
    }

    private void DetachConnectionHandler()
    {
        if (_connection is { } connection && _connectionClosedHandler is { } handler)
        {
            connection.Closed -= handler;
        }

        _connectionClosedHandler = null;
    }

    private TableViewState BuildFrame(double delta)
    {
        DrainAndStep(delta);
        PruneSelection();
        RefreshResultOverlay();
        _cached = BuildSnapshot();
        return _cached;
    }

    private void DrainAndStep(double delta)
    {
        LanConnection? connection = _connection;
        NetworkSyncChannel? channel = _channel;
        GameSession? session = _session;
        MirrorCatchupRunner? catchup = _catchup;
        DetachablePresentationSink? presentation = _presentation;
        if (connection is null || channel is null || session is null || catchup is null || presentation is null)
        {
            return;
        }

        double nowMono = NowMonoSeconds();

        // 消费大厅/开局/运行期 Sync 快照（kind 4 更新大厅态与发现广告，kind 5 更新四座档案），避免队列积压。
        while (connection.TryDequeueSync(out byte syncKind, out ReadOnlyMemory<byte> syncPayload))
        {
            if (syncKind == SyncKinds.Lobby && LobbyStatePayload.TryRead(syncPayload.Span, out LobbyStatePayload lobby))
            {
                _match?.UpdateLobbyState(lobby);
                Startup.HostMode?.SetAdvertisement(lobby.Players, lobby.State == LobbyStates.Playing);
            }
            else if (syncKind == SyncKinds.RoundContinue
                && RoundContinueStatePayload.TryRead(syncPayload.Span, out RoundContinueStatePayload roundContinue))
            {
                _roundContinuePendingMask = roundContinue.PendingMask;
                _roundContinueReadyMask = roundContinue.ReadyMask;
            }
            else if (syncKind == SyncKinds.SeatProfiles
                && SeatProfilesCodec.TryReadPayload(syncPayload.Span, out SeatProfileEntry[] profiles))
            {
                _match?.UpdateSeatProfiles(profiles);
                if (_gameResult is null
                    && _match?.LatestLobbyState is not { State: not LobbyStates.Playing }
                    && !ClearsOccupiedSeat(_seatProfiles, profiles))
                {
                    _seatProfiles = profiles;
                }
            }
        }

        if (_presentationPauseRemaining > 0 && !channel.IsCatchupPending)
        {
            _presentationPauseRemaining = Math.Max(0, _presentationPauseRemaining - delta);
        }

        // 实时态先放行队头带外控制批（SeqBase == 0，如 UiAttachMode），避免追帧标记被前序动画阻塞。
        if (!channel.IsCatchupPending)
        {
            while (connection.TryPeekBatchSeqBase(out long seqBase) && seqBase == 0)
            {
                if (!connection.TryDequeueBatch(out ReceivedSyncBatch oobBatch))
                {
                    break;
                }

                if (!channel.ApplyBatch(in oobBatch, nowMono))
                {
                    break;
                }
            }
        }

        if (channel.IsCatchupPending)
        {
            while (connection.TryDequeueBatch(out ReceivedSyncBatch batch))
            {
                if (!channel.ApplyBatch(in batch, nowMono))
                {
                    break;
                }
            }
        }

        if (connection.NeedsResync || channel.NeedsResync)
        {
            HandleDesync();
            return;
        }

        try
        {
            if (channel.IsCatchupPending)
            {
                _pendingDiscard = null;
                _dealAnimating = false;
                _presentationPauseRemaining = 0;
                _table.SetAnimationsSuppressed(true);
                if (!catchup.IsCatchingUp)
                {
                    catchup.Begin();
                }

                catchup.StepFrame(out _);
                if (channel.TryCompleteCatchup())
                {
                    presentation.ApplyUiAttachMode(UiAttachMode.Attached);
                    _table.SetAnimationsSuppressed(false);
                    RestoreTableCuesAfterCatchup(session);
                    _lastAction = "已同步";
                }
                else
                {
                    // 历史批次尚未收全或预算耗尽：保持表现层静默直至消费完 UiAttached 水位。
                    presentation.ApplyUiAttachMode(UiAttachMode.Detached);
                }
            }
            else
            {
                _table.SetAnimationsSuppressed(false);
                if (!IsPresentationBusy && (channel.PendingCount > 0 || channel.PendingSeatControlCount > 0))
                {
                    StepLiveMirror(session, channel);
                }

                // 实时态逐批喂入并在每次触发动画/出牌停顿后立即止步，防止发牌与多张 Bot 出牌同帧穿透互掐语音。
                while (!IsPresentationBusy && !channel.IsCatchupPending && connection.TryDequeueBatch(out ReceivedSyncBatch batch))
                {
                    if (!channel.ApplyBatch(in batch, nowMono))
                    {
                        break;
                    }

                    if (channel.IsCatchupPending)
                    {
                        break;
                    }

                    StepLiveMirror(session, channel);
                }

                if (_pendingDiscard is { } pending
                    && session.ActiveDecision is { } active
                    && active.DecisionId != pending.DecisionId)
                {
                    _pendingDiscard = null;
                }

                if (connection.NeedsResync || channel.NeedsResync)
                {
                    HandleDesync();
                }
            }
        }
        catch (SyncStreamMismatchException exception)
        {
            channel.MarkDesync(exception.Message);
            HandleDesync();
        }
    }

    /// <summary>
    /// 静默追帧期表现回调全部被屏蔽；追帧完成后从会话桌面提示态重建弃牌浮标、摸牌位、补杠待定牌与马牌，
    /// 若停在局间结算等待点则补回本局结算层（本座已确认继续时直接进入等待态）。
    /// </summary>
    private void RestoreTableCuesAfterCatchup(GameSession session)
    {
        _lastDiscardedCardId = session.LastDiscard is { } last && !last.Tile.IsUnknown ? last.Tile.Id : (ushort)0;
        _pendingSupplementKong = session.PendingSupplementKong;
        for (byte seat = 0; seat < SeatCount; seat++)
        {
            Tile? drawn = session.GetDrawnTile(seat);
            _hasDrawnTile[seat] = drawn is not null;
            _lastDrawnTileIds[seat] = drawn is { IsUnknown: false } known ? known.Id : null;
        }

        _roundHorses.Clear();
        foreach ((byte horseSeat, Tile horse) in session.RoundHorses)
        {
            if (!horse.IsUnknown)
            {
                _roundHorses.Add((horseSeat, horse.Id));
            }
        }

        if (session.ActiveDecision is not { Kind: DecisionKind.RoundContinue } || session.RoundResults.Count == 0)
        {
            return;
        }

        RoundResult result = session.RoundResults[^1];
        _roundResult = result;
        _finishedRoundNo = session.State.RoundNo;
        _roundWinnerSeat = result.IsDraw ? (sbyte)-1 : (sbyte)result.WinnerSeat;
        _horsesRevealedOnTable = true;
        for (byte seat = 0; seat < SeatCount; seat++)
        {
            List<ushort> revealed = _revealedIds[seat];
            revealed.Clear();
            IReadOnlyList<Tile> hand = session.State.Players[seat].Hand.Items;
            for (int index = 0; index < hand.Count; index++)
            {
                if (!hand[index].IsUnknown)
                {
                    revealed.Add(hand[index].Id);
                }
            }
        }

        if (!_isSpectator && (_roundContinueReadyMask & (1 << _selfSeat)) != 0)
        {
            _roundShown = true;
            _roundDismissed = true;
        }
    }

    private void StepLiveMirror(GameSession session, NetworkSyncChannel channel)
    {
        for (int step = 0; step < MaxLiveStepsPerFrame; step++)
        {
            if (IsPresentationBusy || session.IsGameOver)
            {
                return;
            }

            if (channel.PendingCount == 0 && channel.PendingSeatControlCount == 0 && session.ActiveDecision is not null)
            {
                return;
            }

            long appliedBefore = channel.LastAppliedSeq;
            int pendingBefore = channel.PendingCount;
            int controlsBefore = channel.PendingSeatControlCount;
            DecisionContext? decisionBefore = session.ActiveDecision;

            session.Step(session.Tick + 1);

            bool progressed = channel.LastAppliedSeq != appliedBefore
                || channel.PendingCount != pendingBefore
                || channel.PendingSeatControlCount != controlsBefore
                || session.ActiveDecision != decisionBefore;
            if (!progressed)
            {
                return;
            }
        }
    }

    private TableViewState BuildSnapshot()
    {
        ushort[] avatars = [1, 2, 3, 4];
        string?[] names = [null, null, null, null];
        ApplySeatProfilesToArrays(avatars, names, useRelativeFallbackForBots: false);

        IReadOnlyList<CommandVerb> enabledActions = BuildEnabledActions();
        bool isRobbingKongPrompt = _lanProxy is { IsPromptOpen: true, ActiveDecision: { Kind: DecisionKind.RobbingKongResponse } };
        int countdownSeconds = ComputeCountdownSeconds();
        string statusLine = ComposeStatusLine(BuildBaseStatusLine(enabledActions, isRobbingKongPrompt), countdownSeconds);
        ushort? pendingCardId = _pendingDiscard?.CardId;
        ushort? effectiveLastDiscard = pendingCardId ?? (_lastDiscardedCardId == 0 ? null : _lastDiscardedCardId);

        return TableViewProjection.Project(
            _session!,
            _match!.Content,
            _selfSeat,
            _selectedTileId,
            statusLine,
            enabledActions,
            avatars,
            names!,
            _horsesRevealedOnTable ? BuildHorseViews() : null,
            effectiveLastDiscard,
            countdownSeconds,
            _spectatorModeLabel,
            BuildRevealedViews(),
            _lastDrawnTileIds,
            _hasDrawnTile,
            _tenpaiBuilder,
            tenpaiInRound: !_isSpectator && !_gameOverShown && !_roundShown && !_roundDismissed && !_connectionLost,
            optimisticDiscardTileId: pendingCardId,
            getRoundContinueBadge: GetRoundContinueBadge,
            isBotBySeat: BuildIsBotBySeat(),
            isRobbingKongPrompt: isRobbingKongPrompt,
            pendingSupplementKong: _pendingSupplementKong);
    }

    private RoundContinueBadge GetRoundContinueBadge(byte seat)
    {
        if (seat >= SeatCount || !_roundDismissed || _gameOverShown)
        {
            return RoundContinueBadge.None;
        }

        bool isWaiting = _session?.ActiveDecision is { Kind: DecisionKind.RoundContinue }
            || _roundContinuePendingMask != 0
            || _roundContinueReadyMask != 0;
        if (!isWaiting)
        {
            return RoundContinueBadge.None;
        }

        int bit = 1 << seat;
        if ((_roundContinueReadyMask & bit) != 0)
        {
            return RoundContinueBadge.Ready;
        }

        if ((_roundContinuePendingMask & bit) != 0)
        {
            return RoundContinueBadge.Settling;
        }

        return RoundContinueBadge.None;
    }

    private IReadOnlyList<CommandVerb> BuildEnabledActions()
    {
        if (!CanSend()
            || _lanProxy is null
            || !_lanProxy.IsPromptOpen
            || _lanProxy.ActiveDecision is { Kind: DecisionKind.RoundContinue })
        {
            return Array.Empty<CommandVerb>();
        }

        return TableViewProjection.MapAllowedActions(_lanProxy.AvailableVerbs);
    }

    private string BuildBaseStatusLine(IReadOnlyList<CommandVerb> enabledActions, bool isRobbingKongPrompt)
    {
        if (_channel is { IsCatchupPending: true })
        {
            return "同步中";
        }

        if (_gameOverShown)
        {
            return "牌局结束 - 返回";
        }

        if (_roundShown)
        {
            return $"第 {_finishedRoundNo} 局结束";
        }

        if (_roundDismissed
            && (_session?.ActiveDecision is { Kind: DecisionKind.RoundContinue }
                || _roundContinuePendingMask != 0))
        {
            int seconds = ComputeCountdownSeconds();
            return seconds >= 0 ? $"等待其他玩家继续 ({seconds}s)" : "等待其他玩家继续";
        }

        if (Contains(enabledActions, CommandVerb.Discard))
        {
            return _selectedTileId is null ? "轮到你 - 请选择一张牌" : "已选牌 - 双击或上滑出牌";
        }

        if (isRobbingKongPrompt && Contains(enabledActions, CommandVerb.Win))
        {
            return _pendingSupplementKong is { } pk
                ? $"{SeatName(pk.Seat)} 补杠 {TileLabel(pk.Tile.Id)} - 抢杠或过"
                : "抢杠可用 - 抢杠或过";
        }

        if (Contains(enabledActions, CommandVerb.Win))
        {
            return Contains(enabledActions, CommandVerb.Kong)
                ? "赢牌可用 - 胡/杠/过"
                : "赢牌可用 - 胡或过";
        }

        if (Contains(enabledActions, CommandVerb.Pong) || Contains(enabledActions, CommandVerb.Kong))
        {
            return "响应窗口 - 碰/杠/过";
        }

        return Contains(enabledActions, CommandVerb.Pass) ? "响应窗口 - 过" : _lastAction;
    }

    private int ComputeCountdownSeconds()
    {
        if (_channel is null || _channel.IsCatchupPending || _session is null || _connectionLost || _gameOverShown)
        {
            return -1;
        }

        DecisionContext? activeDecision = _session.ActiveDecision;
        if (activeDecision is not DecisionContext decision)
        {
            return -1;
        }

        if (!_channel.CountdownEstimator.HasAnchor)
        {
            return -1;
        }

        double remainingSeconds = _channel.CountdownEstimator.EstimateRemainingSeconds(
            decision.DeadlineTick,
            NowMonoSeconds());
        int raw = (int)Math.Ceiling(remainingSeconds);
        int maxSeconds = MaxSecondsForDecision(decision.Kind);
        if (maxSeconds > 0 && raw > maxSeconds)
        {
            raw = maxSeconds;
        }

        return Math.Max(0, raw);
    }

    private int MaxSecondsForDecision(DecisionKind kind)
    {
        if (_sessionConfig is not { } config || config.TickRate < 1)
        {
            return -1;
        }

        int ticks = kind switch
        {
            DecisionKind.TurnAction => config.TurnTimeoutTicks,
            DecisionKind.DiscardResponse => config.ResponseTimeoutTicks,
            DecisionKind.RobbingKongResponse => config.ResponseTimeoutTicks,
            DecisionKind.RoundContinue => config.RoundContinueTimeoutTicks,
            _ => 0,
        };
        if (ticks <= 0)
        {
            return -1;
        }

        return (ticks + config.TickRate - 1) / config.TickRate;
    }

    private string VoiceGenderOf(byte seat)
    {
        if (!_isSpectator && seat == _selfSeat)
        {
            return ClientSettings.Current.VoiceGender;
        }

        if (_seatProfiles is { Length: 4 } && seat < SeatCount && _seatProfiles[seat].Occupied)
        {
            return VoiceGenders.ToSetting(_seatProfiles[seat].VoiceGender);
        }

        return ClientSettings.Current.VoiceGender;
    }

    private bool IsBotSeat(byte seat) =>
        _seatProfiles is { Length: 4 } && seat < SeatCount && _seatProfiles[seat].IsBot;

    private bool[] BuildIsBotBySeat() =>
        [IsBotSeat(0), IsBotSeat(1), IsBotSeat(2), IsBotSeat(3)];

    private static bool ClearsOccupiedSeat(SeatProfileEntry[]? current, SeatProfileEntry[] incoming)
    {
        if (current is not { Length: SeatCount } || incoming.Length != SeatCount)
        {
            return false;
        }

        for (int seat = 0; seat < SeatCount; seat++)
        {
            if (current[seat].Occupied && !incoming[seat].Occupied)
            {
                return true;
            }
        }

        return false;
    }

    private void ApplySeatProfilesToArrays(ushort[] avatars, string?[] names, bool useRelativeFallbackForBots)
    {
        for (int seat = 0; seat < SeatCount; seat++)
        {
            if (!_isSpectator && seat == _selfSeat)
            {
                ClientSettingsData selfProfile = ClientSettings.Current;
                avatars[seat] = selfProfile.AvatarId;
                names[seat] = selfProfile.PlayerName;
                continue;
            }

            if (_seatProfiles is { Length: 4 } && _seatProfiles[seat].Occupied)
            {
                SeatProfileEntry entry = _seatProfiles[seat];
                if (entry.AvatarId is >= 1 and <= 18)
                {
                    avatars[seat] = entry.AvatarId;
                }

                if (!string.IsNullOrWhiteSpace(entry.Name))
                {
                    names[seat] = entry.Name;
                    continue;
                }
            }

            if (useRelativeFallbackForBots)
            {
                int rel = _isSpectator ? seat : (seat - _selfSeat + SeatCount) % SeatCount;
                names[seat] = _isSpectator ? $"{seat + 1}号位" : TableViewProjection.RelativeName(rel);
            }
        }
    }

    private static string ComposeStatusLine(string baseLine, int countdownSeconds)
    {
        if (countdownSeconds < 0)
        {
            return baseLine;
        }

        string suffix = "  剩余 " + countdownSeconds.ToString() + "s";
        return baseLine.Length == 0 ? suffix.TrimStart() : baseLine + suffix;
    }

    private void PruneSelection()
    {
        if (_selectedTileId is not { } selected)
        {
            return;
        }

        if (_isSpectator
            || _session is null
            || _lanProxy is null
            || !_lanProxy.IsPromptOpen
            || !TableViewProjection.IsAllowed(_lanProxy.AvailableVerbs, CommandVerb.Discard))
        {
            _selectedTileId = null;
            return;
        }

        foreach (Tile tile in _session.State.Players[_selfSeat].Hand.Items)
        {
            if (!tile.IsUnknown && tile.Id == selected)
            {
                return;
            }
        }

        _selectedTileId = null;
    }

    private void OnSettingsChanged(ClientSettingsData _) => _cached = null;

    private void TrySaveReconstructedReplay(string replayId)
    {
        if (_replaySaved
            || _match is null
            || _tables is null
            || _sessionConfig is null
            || _channel is null
            || _session is null)
        {
            return;
        }

        ulong seed = _session.ResolvedReplaySeed;
        if (seed == 0)
        {
            GD.PrintErr("REPLAY RECONSTRUCT SKIPPED: 终局未收到回放种子。");
            return;
        }

        _replaySaved = true;

        ContentCatalog content = _match.Content;
        TableCatalog tables = _tables;
        SessionConfig config = _sessionConfig;
        ActionAnswerPayload[] answers = _channel.RecordedAnswers.ToArray();
        ReplayMode mode = _match.Mode;
        string roomCode = _match.RoomCode;
        string roomId = mode == ReplayMode.Online
            ? ReplayPaths.BuildOnlineRoomId(roomCode)
            : ReplayPaths.BuildLanRoomId(roomCode);
        string effectiveReplayId = !string.IsNullOrWhiteSpace(replayId) && replayId.Length == ReplayPaths.ReplayIdLength
            ? replayId
            : ReplayPaths.DeriveReplayId(seed, roomCode);
        long createdAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string directory = ReplayPaths.Resolve(ProjectSettings.GlobalizePath("user://replays"));
        string fileName = ReplayPaths.BuildName(roomId, effectiveReplayId, createdAtUnixMs);
        string outputPath = Path.Combine(directory, fileName);

        ushort[] avatars = [1, 2, 3, 4];
        string?[] names = [null, null, null, null];
        ApplySeatProfilesToArrays(avatars, names, useRelativeFallbackForBots: false);

        ReplaySeatInfo[] seats = new ReplaySeatInfo[ReplayFormat.SeatCount];
        for (int seat = 0; seat < seats.Length; seat++)
        {
            string name = string.IsNullOrWhiteSpace(names[seat]) ? $"玩家{seat + 1}" : names[seat]!;
            bool isBot = _seatProfiles is not null && seat < _seatProfiles.Length && _seatProfiles[seat].IsBot;
            seats[seat] = new ReplaySeatInfo(
                (byte)seat,
                new byte[ReplayFormat.ContentHashSize],
                name,
                avatars[seat],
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

        string[] seatVoices = [VoiceGenderOf(0), VoiceGenderOf(1), VoiceGenderOf(2), VoiceGenderOf(3)];
        settings.Add(new ReplaySettingsEntry(
            ReplayFormat.SeatVoicesKey,
            ReplayFormat.FormatSeatVoices(seatVoices)));

        var header = new ReplayHeader(
            ProtocolVersion.Value,
            RulesVersion.Value,
            content.ContentHash,
            (byte)Math.Clamp(config.TickRate, 1, byte.MaxValue),
            unchecked((long)seed),
            createdAtUnixMs,
            (byte)ReplayFormat.SeatCount,
            seats,
            settings);

        string? expectedHash = null;
        byte expectedViewerSeat = SyncStreamViewer.PanoramaSeat;
        if (_isSpectator && _connection is { IsOmniscientSpectator: true })
        {
            expectedHash = StateHash.ComputePublicView(_session.State, SyncStreamViewer.PanoramaSeat);
            expectedViewerSeat = SyncStreamViewer.PanoramaSeat;
        }
        else if (!_isSpectator)
        {
            expectedHash = StateHash.ComputePublicView(_session.State, _selfSeat);
            expectedViewerSeat = _selfSeat;
        }

        _ = Task.Run(() =>
        {
            ReplayReconstructResult result = ReplayReconstructor.ReconstructToFile(
                config,
                content,
                tables,
                seed,
                answers,
                header,
                outputPath,
                effectiveReplayId,
                expectedPublicStateHash: expectedHash,
                expectedHashViewerSeat: expectedViewerSeat);
            if (result.Succeeded)
            {
                GD.Print($"REPLAY SAVED {result.OutputPath} mode={mode}");
            }
            else
            {
                GD.PrintErr($"REPLAY RECONSTRUCT FAILED: {result.Error}");
            }
        });
    }

    private void OnSettingsPressed() => SettingsDialog.Open(this);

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

    private void OnEmptyClicked()
    {
        if (_selectedTileId is not null)
        {
            _selectedTileId = null;
            _lastClickedTileId = null;
            _lastClickTimeMsec = 0;
        }
    }

    private void BeginOptimisticDiscard(long decisionId, ushort cardId)
    {
        TileType tileType = TileTypeOf(cardId);
        _pendingDiscard = new PendingOptimisticDiscard(decisionId, cardId, tileType, NowMonoSeconds());
        _table.PlayDiscardAudio(tileType, VoiceGenderOf(_selfSeat));
        _lastAction = $"{SeatName(_selfSeat)} 打出 {TileLabel(cardId)}";
    }

    private void OnTile(HandTileView tile)
    {
        if (!CanSend() || _session is null || _lanProxy is null || !_lanProxy.IsPromptOpen)
        {
            return;
        }

        ulong now = Time.GetTicksMsec();
        bool isDoubleClick = _lastClickedTileId == tile.Id && (now - _lastClickTimeMsec) <= DoubleClickWindowMsec;
        if (isDoubleClick && TableViewProjection.IsAllowed(_lanProxy.AvailableVerbs, CommandVerb.Discard))
        {
            long decisionId = _lanProxy.ActiveDecision?.DecisionId ?? 0;
            if (_lanProxy.TrySubmitAction(
                    _session.State,
                    _session.Verifier,
                    CommandVerb.Discard,
                    (ushort)tile.HandSlot,
                    tile.Id))
            {
                BeginOptimisticDiscard(decisionId, tile.Id);
                _selectedTileId = null;
                _lastClickedTileId = null;
                _lastClickTimeMsec = 0;
            }

            return;
        }

        _lastClickedTileId = tile.Id;
        _lastClickTimeMsec = now;
        _selectedTileId = _selectedTileId == tile.Id ? null : tile.Id;
        _table.PlaySelectSfx();
    }

    private void OnTileSwipedUp(HandTileView tile)
    {
        if (!CanSend() || _session is null || _lanProxy is null || !_lanProxy.IsPromptOpen)
        {
            return;
        }

        if (!TableViewProjection.IsAllowed(_lanProxy.AvailableVerbs, CommandVerb.Discard))
        {
            return;
        }

        long decisionId = _lanProxy.ActiveDecision?.DecisionId ?? 0;
        if (_lanProxy.TrySubmitAction(
                _session.State,
                _session.Verifier,
                CommandVerb.Discard,
                (ushort)tile.HandSlot,
                tile.Id))
        {
            BeginOptimisticDiscard(decisionId, tile.Id);
            _selectedTileId = null;
            _lastClickedTileId = null;
            _lastClickTimeMsec = 0;
        }
    }

    private void OnAction(CommandVerb verb)
    {
        if (!CanSend() || _session is null || _lanProxy is null || !_lanProxy.IsPromptOpen)
        {
            return;
        }

        if (!TableViewProjection.IsAllowed(_lanProxy.AvailableVerbs, verb))
        {
            return;
        }

        if (verb == CommandVerb.Discard)
        {
            if (_selectedTileId is not { } selected || !TryFindHandSlot(selected, out int handSlot))
            {
                return;
            }

            long decisionId = _lanProxy.ActiveDecision?.DecisionId ?? 0;
            if (_lanProxy.TrySubmitAction(
                    _session.State,
                    _session.Verifier,
                    CommandVerb.Discard,
                    (ushort)handSlot,
                    selected))
            {
                BeginOptimisticDiscard(decisionId, selected);
                _selectedTileId = null;
            }

            return;
        }

        if (_lanProxy.TrySubmitAction(_session.State, _session.Verifier, verb, 0, 0))
        {
            _table.PlaySelectSfx();
            _selectedTileId = null;
        }
    }

    private void OnSendCommand(long decisionId, CommandVerb verb, ushort slot, ushort cardId)
    {
        LanConnection? connection = _connection;
        if (connection is null)
        {
            return;
        }

        _ = connection.SendCommandAsync(
            decisionId,
            connection.NextClientSeq(),
            verb,
            slot,
            cardId,
            CancellationToken.None);
    }

    private bool CanSend() =>
        !_isSpectator
        && !_connectionLost
        && !_roundDialog.Visible
        && !_gameDialog.Visible
        && !_disconnectOverlay.Visible
        && !IsPresentationBusy
        && _match is not null
        && _channel is { NeedsResync: false, IsCatchupPending: false };

    private bool TryFindHandSlot(ushort tileId, out int handSlot)
    {
        if (_cached is not null)
        {
            for (int index = 0; index < _cached.Hand.Count; index++)
            {
                if (_cached.Hand[index].Id == tileId)
                {
                    handSlot = _cached.Hand[index].HandSlot;
                    return true;
                }
            }
        }

        handSlot = -1;
        return false;
    }

    private void RefreshResultOverlay()
    {
        if ((_connectionLost && _gameResult is null) || _presentationPauseRemaining > 0)
        {
            return;
        }

        if (_roundResult is { } round && !_finalRoundResultDismissed)
        {
            if (_roundDismissed)
            {
                return;
            }

            if (!_roundShown && !_horseRevealPending)
            {
                IReadOnlyList<TileView>? horses = !round.IsDraw && !_horsesRevealedOnTable && _channel is { IsCatchupPending: false } ? BuildHorseViews() : null;
                if (horses is { Count: > 0 })
                {
                    _horseRevealPending = true;
                    _table.ShowHorseReveal(horses, () =>
                    {
                        _horseRevealPending = false;
                        _horsesRevealedOnTable = true;
                        _roundShown = true;
                        ShowRoundResult(round);
                    });
                    return;
                }

                _horsesRevealedOnTable = true;
                _roundShown = true;
                ShowRoundResult(round);
            }

            return;
        }

        if (_gameResult is { } game)
        {
            if (!_gameOverShown && !_horseRevealPending)
            {
                IReadOnlyList<TileView>? finalHorses = _roundWinnerSeat >= 0 && !_horsesRevealedOnTable && _channel is { IsCatchupPending: false } ? BuildHorseViews() : null;
                if (finalHorses is { Count: > 0 })
                {
                    _horseRevealPending = true;
                    _table.ShowHorseReveal(finalHorses, () =>
                    {
                        _horseRevealPending = false;
                        _horsesRevealedOnTable = true;
                        _gameOverShown = true;
                        ShowGameOver(game.TotalScores, game.Ranking);
                    });
                    return;
                }

                _horsesRevealedOnTable = true;
                _gameOverShown = true;
                ShowGameOver(game.TotalScores, game.Ranking);
            }

            return;
        }

        _gameOverShown = false;
        _roundShown = false;
        _roundDismissed = false;
        _horseRevealPending = false;
        _table.CancelHorseReveal();
        if (_roundDialog.Visible || _gameDialog.Visible)
        {
            HideOverlay();
        }
    }

    private void ShowRoundResult(RoundResult result)
    {
        if (_session is null || _match is null)
        {
            return;
        }

        ushort[] avatars = [1, 2, 3, 4];
        string?[] names = [null, null, null, null];
        ApplySeatProfilesToArrays(avatars, names, useRelativeFallbackForBots: true);

        IReadOnlyList<TileView> horses = BuildHorseViews() ?? Array.Empty<TileView>();
        IReadOnlyList<IReadOnlyList<TileView>> revealedBySeat = BuildRevealedViews();
        GameState state = _session.State;

        var rows = new RoundSettlementRow[SeatCount];
        for (int relativeSeat = 0; relativeSeat < SeatCount; relativeSeat++)
        {
            byte seat = SeatOfRelative(relativeSeat);
            bool isWinner = !result.IsDraw && result.WinnerSeat == seat;
            int horseHits = isWinner ? CountHorseHits(seat) : 0;
            IReadOnlyList<SettlementActionTag> tags = result.IsDraw
                ? Array.Empty<SettlementActionTag>()
                : SettlementTagBuilder.Build(result.SeatActionTypes[seat], horseHits);
            (IReadOnlyList<TileView> handTiles, TileView? winningTile) =
                SettlementTagBuilder.SplitWinningTile(revealedBySeat[seat], isWinner);
            TileType? activeJoker = _session.CurrentJoker.Id < MatchRules.TotalTileTypeCount
                && (byte)_session.CurrentJoker.Suit is >= (byte)SuitType.Character and <= (byte)SuitType.Dragon
                ? _session.CurrentJoker
                : null;
            IReadOnlyList<MeldGroupView> meldGroups = TableViewProjection.ProjectMeldGroups(state.Players[seat], activeJoker);

            rows[relativeSeat] = new RoundSettlementRow(
                seat,
                (byte)relativeSeat,
                names[seat] ?? TableViewProjection.RelativeName(relativeSeat),
                avatars[seat],
                seat == result.BankerSeat,
                isWinner,
                result.ScoreDelta[seat],
                state.Players[seat].Score,
                tags,
                meldGroups,
                handTiles,
                winningTile,
                IsBot: IsBotSeat(seat));
        }

        RoundResultBannerKind banner = result.IsDraw
            ? RoundResultBannerKind.Draw
            : ((_isSpectator || result.WinnerSeat == _selfSeat) ? RoundResultBannerKind.Win : RoundResultBannerKind.Lose);

        _gameDialog.HideDialog();
        bool isFinalRound = _gameResult is not null;
        _roundDialog.ShowResult(new RoundSettlementData(
            _finishedRoundNo,
            banner,
            rows,
            result.IsDraw ? Array.Empty<TileView>() : horses,
            IsLan: true,
            IsSpectator: _isSpectator,
            CountdownSeconds: isFinalRound ? -1 : ComputeCountdownSeconds(),
            IsFinalRound: isFinalRound));
        _table.Modulate = new Color(0.45f, 0.45f, 0.5f);
    }

    private void ShowGameOver(IReadOnlyList<short> totalScores, IReadOnlyList<byte> ranking)
    {
        ushort[] avatars = [1, 2, 3, 4];
        string?[] names = [null, null, null, null];
        ApplySeatProfilesToArrays(avatars, names, useRelativeFallbackForBots: true);

        var rows = new GameSettlementRow[ranking.Count];
        for (int index = 0; index < ranking.Count; index++)
        {
            byte seat = ranking[index];
            rows[index] = new GameSettlementRow(
                index + 1,
                seat,
                names[seat] ?? $"{seat + 1}号位",
                avatars[seat],
                totalScores[seat],
                !_isSpectator && seat == _selfSeat,
                IsBot: IsBotSeat(seat));
        }

        bool isPositive = _isSpectator || _selfSeat >= SeatCount || totalScores[_selfSeat] >= 0;
        bool canReturnToRoom = _match is not null && _connection is { IsOpen: true } && !_connectionLost;
        _roundDialog.HideDialog();
        _gameDialog.ShowResult(new GameSettlementData(
            isPositive,
            rows,
            ShowRestart: canReturnToRoom,
            RestartButtonText: "返回房间",
            ShowBack: !canReturnToRoom));
        _table.Modulate = new Color(0.4f, 0.4f, 0.45f);
    }

    private void HandleDesync()
    {
        if (_exiting || _connectionLost || _reconnecting || _reconnectTerminal)
        {
            return;
        }

        CaptureSequenceProgress();
        _pendingDiscard = null;
        _connectionLost = true;
        _returnToLobby = true;
        _connection?.Close(LanConnection.DesyncReason);
        GD.Print("LAN DESYNC seat=" + _selfSeat.ToString());

        if (!_gameOverShown && _match?.Candidate is not null)
        {
            BeginAutoReconnect(immediateFirstAttempt: true);
            return;
        }

        ShowConnectionLost(DesyncTitle, "与宿主的同步中断，连接已关闭。", showRetry: false);
    }

    private void OnConnectionClosed(LanConnection source, string reason)
    {
        try
        {
            Callable.From(() => HandleConnectionClosed(source, reason)).CallDeferred();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void HandleConnectionClosed(LanConnection source, string reason)
    {
        if (_exiting || !ReferenceEquals(source, _connection))
        {
            return;
        }

        if (_connectionClosed)
        {
            return;
        }

        _connectionClosed = true;
        _pendingDiscard = null;
        CaptureSequenceProgress();
        if (_connectionLost || _reconnecting || _reconnectTerminal)
        {
            return;
        }

        _connectionLost = true;
        if (_gameOverShown || _gameResult is not null)
        {
            return;
        }

        if (_match?.Candidate is not null)
        {
            bool immediate = reason is "foreground-probe-timeout" or LanConnection.DesyncReason;
            BeginAutoReconnect(immediateFirstAttempt: immediate);
            return;
        }

        ShowConnectionLost(DisconnectedTitle, "原因：" + reason + "。", showRetry: false);
    }

    private void CaptureSequenceProgress()
    {
        _lastClientSeq = Math.Max(_lastClientSeq, _connection?.LastClientSeq ?? 0);
        _lastAppliedSeq = Math.Max(_lastAppliedSeq, _channel?.LastAppliedSeq ?? 0);
    }

    private void OnForegroundResumed()
    {
        if (_exiting || _gameOverShown || _reconnectTerminal || _match is null)
        {
            return;
        }

        if (_reconnecting)
        {
            lock (_reconnectGate)
            {
                _reconnectDelayCts?.Cancel();
            }

            return;
        }

        if (_reconnectTimedOut)
        {
            BeginAutoReconnect(immediateFirstAttempt: true);
            return;
        }

        if (_connection is { IsOpen: true } conn && !_connectionLost)
        {
            _foregroundProbeBaseline = conn.LastInboundTimestamp;
            _foregroundProbeRemaining = ForegroundProbeTimeoutSeconds;
            _ = conn.SendPingAsync();
        }
    }

    private void BeginAutoReconnect(bool immediateFirstAttempt)
    {
        if (_exiting || _reconnectTerminal || _match?.Candidate is null)
        {
            return;
        }

        CancelReconnect();
        _reconnectBackoff.Reset();
        _connectionLost = true;
        _reconnecting = true;
        _reconnectTimedOut = false;
        _reconnectAttempt = 0;
        _foregroundProbeRemaining = 0;

        ShowConnectionLost(DisconnectedTitle, "正在尝试重新连接…", showRetry: false, appendReturnHint: false);

        CancellationTokenSource cts = new();
        _reconnectCts = cts;
        _ = RunReconnectLoopAsync(immediateFirstAttempt, cts.Token);
    }

    private void CancelReconnect()
    {
        CancellationTokenSource? cts = _reconnectCts;
        _reconnectCts = null;
        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }

        lock (_reconnectGate)
        {
            _reconnectDelayCts?.Cancel();
            _reconnectDelayCts = null;
        }

        _reconnecting = false;
    }

    private async Task RunReconnectLoopAsync(bool immediateFirstAttempt, CancellationToken cancellationToken)
    {
        LanMatch? match = _match;
        RoomCandidate? candidate = match?.Candidate;
        if (match is null || candidate is null)
        {
            PostToMainThread(() => OnReconnectTerminal("缺少重连目标信息。"));
            return;
        }

        bool skipNextDelay = immediateFirstAttempt;
        while (!cancellationToken.IsCancellationRequested)
        {
            if (skipNextDelay)
            {
                skipNextDelay = false;
            }
            else
            {
                if (!_reconnectBackoff.TryNextDelay(out TimeSpan delay))
                {
                    PostToMainThread(OnReconnectTimedOut);
                    return;
                }

                CancellationTokenSource delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                lock (_reconnectGate)
                {
                    _reconnectDelayCts = delayCts;
                }

                try
                {
                    await Task.Delay(delay, delayCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (OperationCanceledException)
                {
                    // 切回前台唤醒：跳过剩余退避立刻发起下一轮重试。
                }
                finally
                {
                    lock (_reconnectGate)
                    {
                        if (ReferenceEquals(_reconnectDelayCts, delayCts))
                        {
                            _reconnectDelayCts = null;
                        }
                    }

                    delayCts.Dispose();
                }
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            int attempt = Interlocked.Increment(ref _reconnectAttempt);
            PostToMainThread(() =>
            {
                if (_reconnecting && !_exiting)
                {
                    _disconnectBody.Text = $"正在尝试重新连接（第 {attempt} 次）…";
                }
            });

            ClientSettingsData profile = ClientSettings.Current;
            ReadOnlyMemory<byte>? token = _isSpectator ? null : match.Welcome.PlayerToken;
            RoomJoinRequest request = new(
                profile.PlayerName,
                match.Password,
                profile.AvatarId,
                match.Role,
                token,
                VoiceGenders.FromSetting(profile.VoiceGender));
            RoomJoinClient joiner = new(new TcpTransport(), TimeProvider.System, match.Content.ContentHash, ClientWebSocketConnector.ConnectAsync);

            RoomJoinResult result;
            try
            {
                result = await joiner.JoinAsync(candidate, request, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                continue;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                if (result.Connection is { } cancelledConn)
                {
                    await cancelledConn.DisposeAsync().ConfigureAwait(false);
                }

                return;
            }

            if (result.Status == RoomJoinStatus.Joined
                && result.Welcome is { } welcome
                && result.Connection is { } rawConn)
            {
                var newConn = new LanConnection(rawConn, welcome, initialClientSeq: Math.Max(1, _lastClientSeq));
                newConn.Start();
                if (!_isSpectator)
                {
                    try
                    {
                        await newConn.SendResumeAsync(welcome.PlayerToken, _lastAppliedSeq, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        await newConn.DisposeAsync().ConfigureAwait(false);
                        return;
                    }
                }

                PostToMainThread(() => CompleteReconnect(welcome, newConn));
                return;
            }

            if (result.Status == RoomJoinStatus.Rejected)
            {
                string reason = DescribeRejectReason(result.RejectReason);
                PostToMainThread(() => OnReconnectTerminal(reason));
                return;
            }

            if (result.Status == RoomJoinStatus.Failed
                && string.Equals(result.FailureReason, RoomJoinClient.RoomClosedReason, StringComparison.Ordinal))
            {
                PostToMainThread(() => OnReconnectTerminal("对局已结束或房间已关闭。"));
                return;
            }
        }
    }

    private void CompleteReconnect(WelcomeMessage welcome, LanConnection newConn)
    {
        if (_exiting || _match is null)
        {
            _ = newConn.DisposeAsync();
            return;
        }

        CancelReconnect();
        DetachConnectionHandler();
        _match.ReplaceConnection(newConn);
        _connection = newConn;
        _reconnecting = false;
        _reconnectTimedOut = false;
        _reconnectTerminal = false;
        _connectionLost = false;
        _connectionClosed = false;
        _foregroundProbeRemaining = 0;

        _gameResult = null;
        _roundShown = false;
        _roundDismissed = false;
        _roundContinuePendingMask = 0;
        _roundContinueReadyMask = 0;
        _gameOverShown = false;
        _finalRoundResultDismissed = false;
        _horseRevealPending = false;
        _dealAnimating = false;
        _presentationPauseRemaining = 0;
        _selectedTileId = null;
        _lastAction = "同步中";
        _table.CancelHorseReveal();
        _table.ResetAnimations();
        ClearRoundVisuals();
        HideOverlay();

        InitializeMirrorSession(welcome, newConn);
        if (!newConn.IsOpen)
        {
            HandleConnectionClosed(newConn, newConn.CloseReason ?? "closed");
        }
    }

    private void OnReconnectTimedOut()
    {
        if (_exiting || !_reconnecting)
        {
            return;
        }

        CancelReconnect();
        _reconnectTimedOut = true;
        ShowConnectionLost(DisconnectedTitle, "重连超时，未能恢复连接。", showRetry: true);
    }

    private void OnReconnectTerminal(string detail)
    {
        if (_exiting)
        {
            return;
        }

        CancelReconnect();
        _reconnectTimedOut = false;
        _reconnectTerminal = true;
        ShowConnectionLost(DisconnectedTitle, detail, showRetry: false);
    }

    private void OnRetryPressed()
    {
        if (_exiting || _reconnectTerminal)
        {
            return;
        }

        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        BeginAutoReconnect(immediateFirstAttempt: true);
    }

    private void PostToMainThread(Action action)
    {
        try
        {
            Callable.From(action).CallDeferred();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static string DescribeRejectReason(byte reason) => RejectReasonTexts.Describe(reason);

    private void ShowConnectionLost(string title, string detail, bool showRetry = false, bool appendReturnHint = true)
    {
        _returnToLobby = true;
        _roundDialog.HideDialog();
        _gameDialog.HideDialog();
        _disconnectTitle.Text = title;
        _disconnectBody.Text = appendReturnHint ? detail + "\n返回大厅重新加入。" : detail;
        _disconnectRetryButton.Visible = showRetry;
        _disconnectOverlay.Visible = true;
        _table.Modulate = new Color(0.4f, 0.4f, 0.45f);
    }

    private void OnContinuePressed()
    {
        if (!_roundDialog.Visible)
        {
            return;
        }

        if (_gameResult is not null && !_finalRoundResultDismissed)
        {
            _finalRoundResultDismissed = true;
            _roundShown = false;
            _roundDialog.HideDialog();
            RefreshResultOverlay();
            return;
        }

        if (_connectionLost)
        {
            return;
        }

        if (_isSpectator)
        {
            _roundDismissed = true;
            _roundShown = false;
            HideOverlay();
            return;
        }

        if (_session is not null
            && _lanProxy is { ActiveDecision: { Kind: DecisionKind.RoundContinue } })
        {
            if (_lanProxy.TrySubmitAction(_session.State, _session.Verifier, CommandVerb.Pass, 0, 0))
            {
                if (_selfSeat < SeatCount)
                {
                    byte bit = (byte)(1 << _selfSeat);
                    _roundContinuePendingMask = (byte)(_roundContinuePendingMask & ~bit);
                    _roundContinueReadyMask |= bit;
                }

                _roundDismissed = true;
                _roundShown = false;
                HideOverlay();
            }

            return;
        }

        HideOverlay();
    }

    private void OnReturnToRoomPressed()
    {
        if (_match is null || _connection is not { IsOpen: true })
        {
            OnBackToMenuPressed();
            return;
        }

        _returnToRoom = true;
        CancelReconnect();
        DetachConnectionHandler();
        Mahjong.Client.Network.NetworkLobby returned = Mahjong.Client.Network.NetworkLobby.Adopt(_match);
        Startup.SetPendingReturnLobby(returned);
        _match = null;
        _connection = null;

        string targetScene = Startup.HostMode is not null ? "res://UI/LanHost.tscn" : LobbyScenePath;
        GetTree().ChangeSceneToFile(targetScene);
    }

    private void OnTableBackPressed()
    {
        if (_gameOverShown || _connectionLost)
        {
            OnBackToMenuPressed();
            return;
        }

        string body = _isSpectator
            ? "确定要退出观战并返回主菜单吗？"
            : Startup.HostMode is not null
                ? "你是房主，退出对局将关闭房间并返回主菜单，确定退出吗？"
                : "确定要退出当前对局并返回主菜单吗？";
        ConfirmDialog.Open(
            this,
            _isSpectator ? "退出观战" : "退出对局",
            body,
            "退出",
            "取消",
            OnBackToMenuPressed);
    }

    private void OnBackToMenuPressed()
    {
        if (!_isSpectator
            && !_gameOverShown
            && !_connectionLost
            && !_voluntaryLeaving
            && _connection is { IsOpen: true } conn)
        {
            _voluntaryLeaving = true;
            _exiting = true;
            CancelReconnect();
            _ = Task.Run(async () =>
            {
                try
                {
                    using var cts = new CancellationTokenSource(300);
                    await conn.SendLobbyCommandAsync(LobbyVerbs.Ready, cts.Token, LobbyVerbs.ReadySlotVoluntaryLeave)
                        .ConfigureAwait(false);
                }
                catch
                {
                    // 尽力通知立即托管；发送失败时服务端仍会在宽限到期后自动托管。
                }
                finally
                {
                    Callable.From(() =>
                    {
                        if (GodotObject.IsInstanceValid(this))
                        {
                            GetTree().ChangeSceneToFile(StartupScenePath);
                        }
                    }).CallDeferred();
                }
            });
            return;
        }

        GetTree().ChangeSceneToFile(StartupScenePath);
    }

    private void OnBackPressed()
    {
        GetTree().ChangeSceneToFile(_returnToLobby ? LobbyScenePath : StartupScenePath);
    }

    private void OnAckRequested(long ackSeq)
    {
        LanConnection? connection = _connection;
        if (connection is null)
        {
            return;
        }

        _ = connection.SendAck(ackSeq);
    }

    private void LeaveTo(string scenePath)
    {
        Callable.From(() => GetTree().ChangeSceneToFile(scenePath)).CallDeferred();
    }

    private void ClearRoundVisuals()
    {
        _lastClickedTileId = null;
        _lastClickTimeMsec = 0;
        _lastDiscardedCardId = 0;
        _pendingSupplementKong = null;
        _pendingDiscard = null;
        _horsesRevealedOnTable = false;
        _roundHorses.Clear();
        _roundWinnerSeat = -1;
        _roundResult = null;
        _roundDismissed = false;
        _roundContinuePendingMask = 0;
        _roundContinueReadyMask = 0;
        foreach (List<ushort> revealed in _revealedIds)
        {
            revealed.Clear();
        }

        Array.Clear(_lastDrawnTileIds);
        Array.Clear(_hasDrawnTile);
    }

    private void HideOverlay()
    {
        _roundDialog.HideDialog();
        _gameDialog.HideDialog();
        _disconnectRetryButton.Visible = false;
        _disconnectOverlay.Visible = false;
        _table.Modulate = Colors.White;
    }

    private int CountHorseHits(byte winnerSeat)
    {
        int count = 0;
        for (int index = 0; index < _roundHorses.Count; index++)
        {
            if (_roundHorses[index].HorseSeat == winnerSeat)
            {
                count++;
            }
        }

        return count;
    }

    private byte SeatOfRelative(int relativeSeat) =>
        _isSpectator ? (byte)relativeSeat : (byte)((_selfSeat + relativeSeat) % SeatCount);

    private string SeatName(byte seat) =>
        _isSpectator ? $"{seat + 1}号位" : TableViewProjection.RelativeName((seat - _selfSeat + SeatCount) % SeatCount);

    private string TileLabel(ushort cardId) => TableViewProjection.LabelOfCardId(_match!.Content, cardId);

    private TileType TileTypeOf(ushort cardId) => _match!.Content.GetTileType((ushort)((cardId - 1) / 4));

    private bool IsJokerTile(ushort cardId)
    {
        if (_session is null)
        {
            return false;
        }

        TileType joker = _session.CurrentJoker;
        bool active = joker.Id < MatchRules.TotalTileTypeCount
            && (byte)joker.Suit is >= (byte)SuitType.Character and <= (byte)SuitType.Dragon;
        return active && (ushort)((cardId - 1) / 4) == joker.Id;
    }

    private IReadOnlyList<TileView>? BuildHorseViews()
    {
        if (_roundHorses.Count == 0 || _match is null)
        {
            return null;
        }

        var list = new TileView[_roundHorses.Count];
        for (int index = 0; index < _roundHorses.Count; index++)
        {
            (byte horseSeat, ushort tileId) = _roundHorses[index];
            bool isWinning = _roundWinnerSeat >= 0 && horseSeat == _roundWinnerSeat;
            list[index] = new TileView(
                tileId,
                TileLabel(tileId),
                IsJokerTile(tileId),
                TileTypeOf(tileId),
                IsWinning: isWinning);
        }

        return list;
    }

    private IReadOnlyList<IReadOnlyList<TileView>> BuildRevealedViews()
    {
        var result = new IReadOnlyList<TileView>[SeatCount];
        for (int seat = 0; seat < SeatCount; seat++)
        {
            List<ushort> ids = _revealedIds[seat];
            if (ids.Count == 0 || _match is null)
            {
                result[seat] = Array.Empty<TileView>();
                continue;
            }

            bool isWinner = _roundWinnerSeat >= 0 && seat == _roundWinnerSeat;
            int sortableCount = isWinner ? ids.Count - 1 : ids.Count;
            var toSort = new Tile[sortableCount];
            for (int index = 0; index < sortableCount; index++)
            {
                ushort id = ids[index];
                toSort[index] = new Tile(id, TileTypeOf(id));
            }

            IReadOnlyList<Tile> sorted = TableViewProjection.OrderForTableDisplay(toSort, _match.Content.Joker, lastDrawnTileId: null);
            var views = new TileView[ids.Count];
            for (int index = 0; index < sortableCount; index++)
            {
                Tile tile = sorted[index];
                views[index] = new TileView(
                    tile.Id,
                    TileLabel(tile.Id),
                    IsJokerTile(tile.Id),
                    tile.Type,
                    IsWinning: false);
            }

            if (isWinner)
            {
                ushort winningId = ids[ids.Count - 1];
                views[ids.Count - 1] = new TileView(
                    winningId,
                    TileLabel(winningId),
                    IsJokerTile(winningId),
                    TileTypeOf(winningId),
                    IsWinning: true);
            }

            result[seat] = views;
        }

        return result;
    }

    private SessionConfig BuildSessionConfig(WelcomeMessage welcome, byte? humanSeat)
    {
        int tickRate = Math.Max(1, (int)welcome.TickRate);
        SessionConfig defaults = new(
            HumanSeat: humanSeat,
            BotCount: (byte)(humanSeat is null ? SeatCount : SeatCount - 1),
            TickRate: tickRate);
        int turnTimeout = defaults.TurnTimeoutTicks;
        int responseTimeout = defaults.ResponseTimeoutTicks;
        int roundContinueTimeout = defaults.RoundContinueTimeoutTicks;
        if (welcome.Settings is not null)
        {
            for (int index = 0; index < welcome.Settings.Count; index++)
            {
                WelcomeSetting entry = welcome.Settings[index];
                if (string.Equals(entry.Key, "turnTimeoutTicks", StringComparison.Ordinal)
                    && int.TryParse(entry.Value, out int parsedTurn)
                    && parsedTurn > 0)
                {
                    turnTimeout = parsedTurn;
                }
                else if (string.Equals(entry.Key, "responseTimeoutTicks", StringComparison.Ordinal)
                    && int.TryParse(entry.Value, out int parsedResponse)
                    && parsedResponse > 0)
                {
                    responseTimeout = parsedResponse;
                }
                else if (string.Equals(entry.Key, "roundContinueTimeoutTicks", StringComparison.Ordinal)
                    && int.TryParse(entry.Value, out int parsedContinue))
                {
                    roundContinueTimeout = parsedContinue;
                }
            }
        }

        MatchRules? rules = _match is null
            ? null
            : MatchRulesCodec.ParseOrDefault(welcome.Settings, _match.Content);
        return defaults with
        {
            TurnTimeoutTicks = turnTimeout,
            ResponseTimeoutTicks = responseTimeout,
            RoundContinueTimeoutTicks = roundContinueTimeout,
            Rules = rules,
        };
    }

    private static double NowMonoSeconds() =>
        Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    private static bool Contains(IReadOnlyList<CommandVerb> verbs, CommandVerb verb)
    {
        for (int index = 0; index < verbs.Count; index++)
        {
            if (verbs[index] == verb)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>局域网表现接收器：与单机共口径，驱动状态行、摸牌提示、马牌、摊牌与单局/终局结算层。</summary>
    private sealed class LanPresentationSink : IPresentationSink
    {
        private readonly LanGame _host;

        internal LanPresentationSink(LanGame host) => _host = host;

        public void OnRoundStarted(byte roundNo, byte bankerSeat, ushort wallCount, byte dealerStreak)
        {
            _host._pendingSupplementKong = null;
            _host._horseRevealPending = false;
            _host._presentationPauseRemaining = 0;
            _host._table.ResetAnimations();
            _host._roundResult = null;
            _host._roundShown = false;
            _host._roundDismissed = false;
            _host._roundContinuePendingMask = 0;
            _host._roundContinueReadyMask = 0;
            if ((_host._roundDialog.Visible || _host._gameDialog.Visible) && !_host._connectionLost && !_host._gameOverShown)
            {
                _host.HideOverlay();
            }

            _host.ClearRoundVisuals();
            _host._lastAction = $"第 {roundNo} 局开始";
            if (_host._channel is not { IsCatchupPending: true })
            {
                if (roundNo == 1)
                {
                    _host._table.PlayOpeningSfx();
                }

                byte viewer = _host._isSpectator ? (byte)0 : _host._selfSeat;
                byte bankerRelativeSeat = (byte)((bankerSeat - viewer + SeatCount) % SeatCount);
                _host._dealAnimating = true;
                _host._table.StartRoundIntroAndDeal(roundNo, bankerRelativeSeat, dealerStreak, () => _host._dealAnimating = false);
            }
            else
            {
                _host._dealAnimating = false;
            }
        }

        public void OnDealt(byte seat, IReadOnlyList<Tile> tiles)
        {
        }

        public void OnTurnStarted(byte seat, long deadlineTick)
        {
            _host._lastAction = !_host._isSpectator && seat == _host._selfSeat
                ? "轮到你"
                : $"{_host.SeatName(seat)}的回合";
        }

        public void OnDrew(byte seat, Tile tile, ushort wallCount)
        {
            if (seat < SeatCount)
            {
                _host._lastDrawnTileIds[seat] = tile.IsUnknown ? null : tile.Id;
                _host._hasDrawnTile[seat] = true;
            }

            _host._lastAction = !_host._isSpectator && seat == _host._selfSeat
                ? "你摸牌"
                : $"{_host.SeatName(seat)} 摸牌";
        }

        public void OnDiscarded(byte seat, int slot, Tile tile)
        {
            if (seat < SeatCount)
            {
                _host._lastDrawnTileIds[seat] = null;
                _host._hasDrawnTile[seat] = false;
            }

            if (!_host._isSpectator && seat == _host._selfSeat && _host._pendingDiscard is { } pending)
            {
                _host._pendingDiscard = null;
                if (!tile.IsUnknown && tile.Id == pending.CardId)
                {
                    _host._lastDiscardedCardId = tile.Id;
                    if (_host._channel is not { IsCatchupPending: true })
                    {
                        double elapsed = Math.Max(0.0, NowMonoSeconds() - pending.SentAtMono);
                        double remaining = Math.Max(MinOptimisticDiscardPauseSeconds, DiscardPauseSeconds - elapsed);
                        _host.RequestPresentationPause(remaining);
                    }

                    _host._lastAction = $"{_host.SeatName(seat)} 打出 {_host.TileLabel(tile.Id)}";
                    return;
                }
            }

            _host._lastDiscardedCardId = tile.IsUnknown ? (ushort)0 : tile.Id;
            if (!tile.IsUnknown)
            {
                _host._table.PlayDiscardAudio(tile.Type, _host.VoiceGenderOf(seat));
                if (_host._channel is not { IsCatchupPending: true })
                {
                    _host.RequestPresentationPause(DiscardPauseSeconds);
                }
            }

            _host._lastAction = $"{_host.SeatName(seat)} 打出 {_host.TileLabel(tile.Id)}";
        }

        public void OnSupplementKongDeclared(byte seat, Tile tile)
        {
            if (seat < SeatCount)
            {
                _host._lastDrawnTileIds[seat] = null;
                _host._hasDrawnTile[seat] = false;
            }

            _host._pendingSupplementKong = (seat, tile);
            byte viewer = _host._isSpectator ? (byte)0 : _host._selfSeat;
            byte relativeSeat = (byte)((seat - viewer + SeatCount) % SeatCount);
            _host._table.PlaySkillFx(relativeSeat, SkillFxKind.Kong, _host.VoiceGenderOf(seat));
            if (_host._channel is not { IsCatchupPending: true })
            {
                _host.RequestPresentationPause(SkillPauseSeconds);
            }

            _host._lastAction = $"{_host.SeatName(seat)} 补杠 {_host.TileLabel(tile.Id)}";
        }

        public void OnMeld(byte seat, MeldKind kind, IReadOnlyList<Tile> tiles, byte targetSeat)
        {
            if (seat < SeatCount)
            {
                _host._lastDrawnTileIds[seat] = null;
                _host._hasDrawnTile[seat] = false;
            }

            bool alreadyAnnounced = kind == MeldKind.KongSupplement
                && _host._pendingSupplementKong is { } pending
                && pending.Seat == seat;
            if (alreadyAnnounced)
            {
                _host._pendingSupplementKong = null;
            }

            if (targetSeat != Meld.NoTargetSeat)
            {
                for (int index = 0; index < tiles.Count; index++)
                {
                    if (tiles[index].Id == _host._lastDiscardedCardId)
                    {
                        _host._lastDiscardedCardId = 0;
                        break;
                    }
                }
            }

            if (!alreadyAnnounced)
            {
                byte viewer = _host._isSpectator ? (byte)0 : _host._selfSeat;
                byte relativeSeat = (byte)((seat - viewer + SeatCount) % SeatCount);
                _host._table.PlaySkillFx(relativeSeat, kind == MeldKind.Pong ? SkillFxKind.Pong : SkillFxKind.Kong, _host.VoiceGenderOf(seat));
                if (_host._channel is not { IsCatchupPending: true })
                {
                    _host.RequestPresentationPause(SkillPauseSeconds);
                }
            }

            _host._lastAction = $"{_host.SeatName(seat)} {TableViewProjection.MeldAbbreviation(kind)}";
        }

        public void OnHorseRevealed(byte horseSeat, Tile tile)
        {
            if (!tile.IsUnknown)
            {
                _host._roundHorses.Add((horseSeat, tile.Id));
            }
        }

        public void OnTilesRevealed(byte seat, IReadOnlyList<Tile> tiles)
        {
            if (seat >= SeatCount)
            {
                return;
            }

            List<ushort> list = _host._revealedIds[seat];
            list.Clear();
            for (int index = 0; index < tiles.Count; index++)
            {
                if (!tiles[index].IsUnknown)
                {
                    list.Add(tiles[index].Id);
                }
            }
        }

        public void OnRoundEnded(RoundResult result)
        {
            _host._pendingSupplementKong = null;
            bool isCatchup = _host._channel is { IsCatchupPending: true };
            if (!result.IsDraw && result.WinnerSeat < SeatCount)
            {
                byte viewer = _host._isSpectator ? (byte)0 : _host._selfSeat;
                byte relativeSeat = (byte)((result.WinnerSeat - viewer + SeatCount) % SeatCount);
                SkillFxKind winFx = (result.ActionType & ScoreActionType.RobbingTheKong) != 0
                    ? SkillFxKind.RobKong
                    : SkillFxKind.Win;
                _host._table.PlaySkillFx(relativeSeat, winFx, _host.VoiceGenderOf(result.WinnerSeat));
                if (!isCatchup)
                {
                    _host._table.PlayRevealHandSfx(0.75f);
                    _host.RequestPresentationPause(RoundRevealPauseSeconds + 1.25);
                }
            }
            else if (!isCatchup)
            {
                _host._table.PlayRevealHandSfx(0f);
                _host.RequestPresentationPause(RoundRevealPauseSeconds);
            }

            _host._finishedRoundNo = _host._session?.State.RoundNo ?? _host._finishedRoundNo;
            _host._roundWinnerSeat = result.IsDraw ? (sbyte)-1 : (sbyte)result.WinnerSeat;
            _host._roundResult = result;
            _host._lastAction = result.IsDraw ? "流局" : $"{_host.SeatName(result.WinnerSeat)} 胡牌";
        }

        public void OnGameEnded(IReadOnlyList<short> totalScores, IReadOnlyList<byte> ranking, string replayId)
        {
            _host._gameResult = (totalScores, ranking);
            _host._lastAction = "牌局结束";
            _host.TrySaveReconstructedReplay(replayId);
        }

        public void OnSeatStateChanged(byte seat, SeatState state)
        {
            if (state == SeatState.Bot)
            {
                _host._lastAction = $"{_host.SeatName(seat)} 托管中";
            }
        }

        public void OnFirstRoundFollowDiscard(byte bankerSeat)
        {
            _host._table.PlayTableBanner(TableBannerKind.FollowDiscard, $"庄家（{_host.SeatName(bankerSeat)}）赔三家各 1 分");
            if (_host._channel is not { IsCatchupPending: true })
            {
                _host.RequestPresentationPause(1.75);
            }

            _host._lastAction = $"首轮跟庄：{_host.SeatName(bankerSeat)} 赔三家";
        }

        public void OnTwelveCardsContractArmed(byte winnerSeat, byte payerSeat)
        {
            _host._table.PlayTableBanner(TableBannerKind.TwelveCardsLanded, $"{_host.SeatName(payerSeat)} 即将承包三家");
            if (_host._channel is not { IsCatchupPending: true })
            {
                _host.RequestPresentationPause(2.0);
            }

            _host._lastAction = $"十二张落地：{_host.SeatName(payerSeat)} 即将承包三家";
        }
    }
}
