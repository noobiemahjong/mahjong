using System;
using System.Diagnostics;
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
    private Button _disconnectBackButton = null!;

    private TableViewState? _cached;
    private byte _selfSeat;
    private bool _isSpectator;
    private string? _spectatorModeLabel;
    private ushort? _selectedTileId;
    private ushort? _lastClickedTileId;
    private ulong _lastClickTimeMsec;
    private ushort _lastDiscardedCardId;
    private sbyte _roundWinnerSeat = -1;
    private byte _finishedRoundNo = 1;
    private string _lastAction = "同步中";
    private RoundResult? _roundResult;
    private (IReadOnlyList<short> TotalScores, IReadOnlyList<byte> Ranking)? _gameResult;
    private bool _roundShown;
    private bool _gameOverShown;
    private bool _horseRevealPending;
    private bool _horsesRevealedOnTable;
    private bool _dealAnimating;
    private double _presentationPauseRemaining;
    private bool _connectionLost;
    private bool _connectionClosed;
    private bool _returnToLobby;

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
        _gameDialog.BackPressed += OnBackToMenuPressed;
        _disconnectOverlay = GetNode<Control>("DisconnectOverlay");
        _disconnectTitle = GetNode<Label>("%Title");
        _disconnectBody = GetNode<Label>("%Body");
        _disconnectBackButton = GetNode<Button>("%BackButton");
        _disconnectBackButton.Pressed += OnBackPressed;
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
        _selfSeat = match.SelfSeat;
        _isSpectator = _selfSeat == byte.MaxValue;
        _connection = match.Connection;
        _spectatorModeLabel = _isSpectator
            ? (_connection.IsOmniscientSpectator ? Spectator.OmniscientBannerText : Spectator.BlindBannerText)
            : null;

        WinChecker winChecker = new(tables);
        _tenpaiBuilder = _isSpectator ? null : new TenpaiHintBuilder(winChecker);

        SyncStreamViewer viewer = _isSpectator
            ? (_connection.IsOmniscientSpectator ? SyncStreamViewer.Panorama : SyncStreamViewer.Spectator)
            : SyncStreamViewer.ForSeat(_selfSeat);

        _channel = new NetworkSyncChannel(viewer, match.TickRate, OnAckRequested);
        TileType joker = match.Content.Joker.Mode == JokerMode.FixedType && match.Content.Joker.Type.HasValue
            ? match.Content.Joker.Type.GetValueOrDefault()
            : default;

        IPlayerProxy[] proxies = new IPlayerProxy[SeatCount];
        for (byte seat = 0; seat < SeatCount; seat++)
        {
            if (!_isSpectator && seat == _selfSeat)
            {
                _lanProxy = new LanUiPlayerProxy(seat, winChecker, joker, OnSendCommand);
                proxies[seat] = _lanProxy;
            }
            else
            {
                proxies[seat] = new SpectatorNullProxy(seat);
            }
        }

        _presentation = new DetachablePresentationSink(new LanPresentationSink(this), initiallyDetached: false);
        SessionConfig config = BuildSessionConfig(match.Welcome, _isSpectator ? null : _selfSeat);
        _session = LocalSessionFactory.CreateMirror(
            config,
            match.Content,
            tables,
            _channel,
            proxies,
            _presentation);
        _session.Start();
        _catchup = new MirrorCatchupRunner(_session, _channel, _presentation);

        // 交接期不丢帧：先排空大厅阶段已入队的 SyncBatch 并推进镜像，再订阅事件。
        DrainAndStep(0);
        _connection.Closed += OnConnectionClosed;
        ClientSettings.Changed += OnSettingsChanged;
        _cached = BuildSnapshot();

        GD.Print("LAN GAME READY seat=" + _selfSeat.ToString());
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        _mouse.Push(@event);
        _touch.Push(@event);
    }

    public override void _Process(double delta)
    {
        if (_match is null || _session is null || _channel is null)
        {
            return;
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
        _table?.CancelHorseReveal();
        ClientSettings.Changed -= OnSettingsChanged;
        if (_connection is not null)
        {
            _connection.Closed -= OnConnectionClosed;
            _connection = null;
        }

        LanMatch? match = _match;
        _match = null;
        try
        {
            match?.Dispose();
        }
        finally
        {
            LanHostMode? hostMode = Startup.HostMode;
            if (hostMode is not null)
            {
                Startup.ClearHost();
                _ = hostMode.DisposeAsync();
            }
        }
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
        while (connection.TryDequeueBatch(out ReceivedSyncBatch batch))
        {
            if (!channel.ApplyBatch(in batch, nowMono))
            {
                break;
            }
        }

        // 排空遗留大厅 Sync 快照，避免队列积压。
        while (connection.TryDequeueSync(out _, out _))
        {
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
                if (_presentationPauseRemaining > 0)
                {
                    _presentationPauseRemaining = Math.Max(0, _presentationPauseRemaining - delta);
                }

                if (!IsPresentationBusy)
                {
                    StepLiveMirror(session, channel);
                }
            }
        }
        catch (SyncStreamMismatchException exception)
        {
            channel.MarkDesync(exception.Message);
            HandleDesync();
        }
    }

    private void StepLiveMirror(GameSession session, NetworkSyncChannel channel)
    {
        for (int step = 0; step < MaxLiveStepsPerFrame; step++)
        {
            if (IsPresentationBusy || session.IsGameOver || (channel.PendingCount == 0 && channel.PendingSeatControlCount == 0))
            {
                return;
            }

            long appliedBefore = channel.LastAppliedSeq;
            int pendingBefore = channel.PendingCount;
            int controlsBefore = channel.PendingSeatControlCount;

            session.Step(session.Tick + 1);

            bool progressed = channel.LastAppliedSeq != appliedBefore
                || channel.PendingCount != pendingBefore
                || channel.PendingSeatControlCount != controlsBefore;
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
        if (!_isSpectator && _selfSeat < SeatCount)
        {
            ClientSettingsData profile = ClientSettings.Current;
            avatars[_selfSeat] = profile.AvatarId;
            names[_selfSeat] = profile.PlayerName;
        }

        IReadOnlyList<CommandVerb> enabledActions = BuildEnabledActions();
        int countdownSeconds = ComputeCountdownSeconds();
        string statusLine = ComposeStatusLine(BuildBaseStatusLine(enabledActions), countdownSeconds);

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
            _lastDiscardedCardId == 0 ? null : _lastDiscardedCardId,
            countdownSeconds,
            _spectatorModeLabel,
            BuildRevealedViews(),
            _lastDrawnTileIds,
            _hasDrawnTile,
            _tenpaiBuilder,
            tenpaiInRound: !_isSpectator && !_gameOverShown && !_roundShown && !_connectionLost);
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

    private string BuildBaseStatusLine(IReadOnlyList<CommandVerb> enabledActions)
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

        if (Contains(enabledActions, CommandVerb.Discard))
        {
            return _selectedTileId is null ? "轮到你 - 请选择一张牌" : "已选牌 - 双击或上滑出牌";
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
        return (int)Math.Ceiling(remainingSeconds);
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
            if (_lanProxy.TrySubmitAction(
                    _session.State,
                    _session.Verifier,
                    CommandVerb.Discard,
                    (ushort)tile.HandSlot,
                    tile.Id))
            {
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

        if (_lanProxy.TrySubmitAction(
                _session.State,
                _session.Verifier,
                CommandVerb.Discard,
                (ushort)tile.HandSlot,
                tile.Id))
        {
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

            if (_lanProxy.TrySubmitAction(
                    _session.State,
                    _session.Verifier,
                    CommandVerb.Discard,
                    (ushort)handSlot,
                    selected))
            {
                _selectedTileId = null;
            }

            return;
        }

        if (_lanProxy.TrySubmitAction(_session.State, _session.Verifier, verb, 0, 0))
        {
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
        if (_connectionLost || _presentationPauseRemaining > 0)
        {
            return;
        }

        if (_gameResult is { } game)
        {
            if (!_gameOverShown && !_horseRevealPending)
            {
                IReadOnlyList<TileView>? finalHorses = _roundWinnerSeat >= 0 && _channel is { IsCatchupPending: false } ? BuildHorseViews() : null;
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
        if (_roundResult is { } round)
        {
            if (!_roundShown && !_horseRevealPending)
            {
                IReadOnlyList<TileView>? horses = !round.IsDraw && _channel is { IsCatchupPending: false } ? BuildHorseViews() : null;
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

        _roundShown = false;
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
        string[] names = new string[SeatCount];
        for (int seat = 0; seat < SeatCount; seat++)
        {
            int rel = _isSpectator ? seat : (seat - _selfSeat + SeatCount) % SeatCount;
            names[seat] = _isSpectator ? $"{seat + 1}号位" : TableViewProjection.RelativeName(rel);
        }

        if (!_isSpectator && _selfSeat < SeatCount)
        {
            ClientSettingsData profile = ClientSettings.Current;
            avatars[_selfSeat] = profile.AvatarId;
            names[_selfSeat] = profile.PlayerName;
        }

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
            IReadOnlyList<MeldGroupView> meldGroups = TableViewProjection.ProjectMeldGroups(state.Players[seat], _match.Content);

            rows[relativeSeat] = new RoundSettlementRow(
                seat,
                (byte)relativeSeat,
                names[seat],
                avatars[seat],
                seat == result.BankerSeat,
                isWinner,
                result.ScoreDelta[seat],
                state.Players[seat].Score,
                tags,
                meldGroups,
                handTiles,
                winningTile);
        }

        RoundResultBannerKind banner = result.IsDraw
            ? RoundResultBannerKind.Draw
            : ((_isSpectator || result.WinnerSeat == _selfSeat) ? RoundResultBannerKind.Win : RoundResultBannerKind.Lose);

        _gameDialog.HideDialog();
        _roundDialog.ShowResult(new RoundSettlementData(
            _finishedRoundNo,
            banner,
            rows,
            result.IsDraw ? Array.Empty<TileView>() : horses,
            IsLan: true,
            IsSpectator: _isSpectator,
            CountdownSeconds: ComputeCountdownSeconds()));
        _table.Modulate = new Color(0.45f, 0.45f, 0.5f);
    }

    private void ShowGameOver(IReadOnlyList<short> totalScores, IReadOnlyList<byte> ranking)
    {
        ushort[] avatars = [1, 2, 3, 4];
        string[] names = new string[SeatCount];
        for (int seat = 0; seat < SeatCount; seat++)
        {
            int rel = _isSpectator ? seat : (seat - _selfSeat + SeatCount) % SeatCount;
            names[seat] = _isSpectator ? $"{seat + 1}号位" : TableViewProjection.RelativeName(rel);
        }

        if (!_isSpectator && _selfSeat < SeatCount)
        {
            ClientSettingsData profile = ClientSettings.Current;
            avatars[_selfSeat] = profile.AvatarId;
            names[_selfSeat] = profile.PlayerName;
        }

        var rows = new GameSettlementRow[ranking.Count];
        for (int index = 0; index < ranking.Count; index++)
        {
            byte seat = ranking[index];
            rows[index] = new GameSettlementRow(
                index + 1,
                seat,
                names[seat],
                avatars[seat],
                totalScores[seat],
                !_isSpectator && seat == _selfSeat);
        }

        bool isPositive = _isSpectator || _selfSeat >= SeatCount || totalScores[_selfSeat] >= 0;
        _roundDialog.HideDialog();
        _gameDialog.ShowResult(new GameSettlementData(isPositive, rows, ShowRestart: false));
        _table.Modulate = new Color(0.4f, 0.4f, 0.45f);
    }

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
            return;
        }

        ShowConnectionLost(DisconnectedTitle, "原因：" + reason + "。");
    }

    private void ShowConnectionLost(string title, string detail)
    {
        _returnToLobby = true;
        _roundDialog.HideDialog();
        _gameDialog.HideDialog();
        _disconnectTitle.Text = title;
        _disconnectBody.Text = detail + "\n返回大厅重新加入。";
        _disconnectOverlay.Visible = true;
        _table.Modulate = new Color(0.4f, 0.4f, 0.45f);
    }

    private void OnContinuePressed()
    {
        if (_connectionLost || !_roundDialog.Visible)
        {
            return;
        }

        if (!_isSpectator
            && _session is not null
            && _lanProxy is { ActiveDecision: { Kind: DecisionKind.RoundContinue } })
        {
            if (_lanProxy.TrySubmitAction(_session.State, _session.Verifier, CommandVerb.Pass, 0, 0))
            {
                _roundDialog.SetWaitingForOthers();
            }

            return;
        }

        HideOverlay();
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

    private void OnBackToMenuPressed() => GetTree().ChangeSceneToFile(StartupScenePath);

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
        _horsesRevealedOnTable = false;
        _roundHorses.Clear();
        _roundWinnerSeat = -1;
        _roundResult = null;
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

    private bool IsJokerTile(ushort cardId) =>
        _match?.Content.Joker.Type is { } jokerType && (ushort)((cardId - 1) / 4) == jokerType.Id;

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

    private static SessionConfig BuildSessionConfig(WelcomeMessage welcome, byte? humanSeat)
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

        return defaults with
        {
            TurnTimeoutTicks = turnTimeout,
            ResponseTimeoutTicks = responseTimeout,
            RoundContinueTimeoutTicks = roundContinueTimeout,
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
            _host._horseRevealPending = false;
            _host._presentationPauseRemaining = 0;
            _host._table.ResetAnimations();
            _host._roundResult = null;
            _host._roundShown = false;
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
                _host._table.StartDealSequence(bankerRelativeSeat, () => _host._dealAnimating = false);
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

            _host._lastDiscardedCardId = tile.IsUnknown ? (ushort)0 : tile.Id;
            if (!tile.IsUnknown)
            {
                _host._table.PlayDiscardAudio(tile.Type);
            }

            _host._lastAction = $"{_host.SeatName(seat)} 打出 {_host.TileLabel(tile.Id)}";
        }

        public void OnMeld(byte seat, MeldKind kind, IReadOnlyList<Tile> tiles, byte targetSeat)
        {
            if (seat < SeatCount)
            {
                _host._lastDrawnTileIds[seat] = null;
                _host._hasDrawnTile[seat] = false;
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

            byte viewer = _host._isSpectator ? (byte)0 : _host._selfSeat;
            byte relativeSeat = (byte)((seat - viewer + SeatCount) % SeatCount);
            _host._table.PlaySkillFx(relativeSeat, kind == MeldKind.Pong ? SkillFxKind.Pong : SkillFxKind.Kong);
            if (_host._channel is not { IsCatchupPending: true })
            {
                _host.RequestPresentationPause(SkillPauseSeconds);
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
            bool isCatchup = _host._channel is { IsCatchupPending: true };
            if (!result.IsDraw && result.WinnerSeat < SeatCount)
            {
                byte viewer = _host._isSpectator ? (byte)0 : _host._selfSeat;
                byte relativeSeat = (byte)((result.WinnerSeat - viewer + SeatCount) % SeatCount);
                SkillFxKind winFx = (result.ActionType & ScoreActionType.RobbingTheKong) != 0
                    ? SkillFxKind.RobKong
                    : SkillFxKind.Win;
                _host._table.PlaySkillFx(relativeSeat, winFx);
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
            Startup.HostMode?.StopAdvertising();
            _host._gameResult = (totalScores, ranking);
            _host._lastAction = "牌局结束";
        }

        public void OnSeatStateChanged(byte seat, SeatState state)
        {
            if (state == SeatState.Bot)
            {
                _host._lastAction = $"{_host.SeatName(seat)} 托管中";
            }
        }
    }
}
