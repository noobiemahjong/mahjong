using System;
using System.Buffers.Binary;
using System.Text;
using Godot;
using Mahjong.Client.Audio;
using Mahjong.Client.Input;
using Mahjong.Client.Settings;
using Mahjong.Client.UI;
using Mahjong.Client.View;
using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Replay;
using Mahjong.Session.Settings;
using Mahjong.Session.Sync;

namespace Mahjong.Client;

/// <summary>
/// 单机对局宿主（D25 同构会话）：加载内容与查表、创建权威模式 <see cref="GameSession"/>
/// （0 号座 <see cref="LocalUiPlayerProxy"/>，1–3 号 <see cref="BotPlayerProxy"/>），
/// 挂接 <see cref="LocalPresentationSink"/> 驱动状态行、马牌、摊牌与单局/终局结算层；
/// 带 <c>--record</c> 启动时挂接全景 <see cref="ReplayRecorder"/>，写入失败隔离不影响对局。
/// </summary>
public partial class LocalGame : Control
{
    private const int SessionTickRate = 10;
    private const double TickSeconds = 1.0 / SessionTickRate;
    private const int MaxStepsPerFrame = 5;
    private const byte HumanSeat = 0;
    private const double SkillPauseSeconds = 0.95;
    private const double RoundRevealPauseSeconds = 1.0;
    private const ulong DoubleClickWindowMsec = 600;

    private static readonly SessionConfig SinglePlayerConfig = new(HumanSeat, 3, SessionTickRate, RoundContinueTimeoutTicks: -1);

    private readonly MousePointerSource _mouse = new();
    private readonly TouchPointerSource _touch = new();
    private readonly ClickRouter _clickRouter = new();

    private ContentCatalog? _content;
    private TableCatalog? _tables;
    private WinChecker? _winChecker;
    private GameSession? _session;
    private LocalUiPlayerProxy? _humanProxy;
    private ReplayRecorder? _recorder;
    private InputRouter? _inputRouter;
    private Table _table = null!;
    private Control _overlay = null!;
    private Label _title = null!;
    private Label _body = null!;
    private Button _continueButton = null!;
    private Button _restartButton = null!;
    private Button _backButton = null!;
    private TableViewState? _view;

    private TenpaiHintBuilder? _tenpaiBuilder;
    private double _accumulator;
    private byte _finishedRoundNo = 1;
    private ushort? _selectedTileId;
    private ushort? _lastClickedTileId;
    private ulong _lastClickTimeMsec;
    private ushort _lastDiscardedCardId;
    private bool _paused;
    private bool _gameOver;
    private bool _localReadyPrinted;
    private string _lastAction = "发牌中";
    private readonly List<(byte HorseSeat, ushort TileId)> _roundHorses = [];
    private readonly List<ushort>[] _revealedIds = [[], [], [], []];
    private readonly ushort?[] _lastDrawnTileIds = new ushort?[4];
    private readonly bool[] _hasDrawnTile = new bool[4];
    private sbyte _roundWinnerSeat = -1;
    private RoundResult? _pendingRoundResult;
    private (IReadOnlyList<short> TotalScores, IReadOnlyList<byte> Ranking)? _pendingGameResult;
    private bool _horseRevealPending;
    private bool _horsesRevealedOnTable;
    private bool _dealAnimating;
    private double _presentationPauseRemaining;

    private bool IsPresentationBusy => _dealAnimating || _presentationPauseRemaining > 0;

    private void RequestPresentationPause(double seconds) =>
        _presentationPauseRemaining = Math.Max(_presentationPauseRemaining, seconds);

    /// <summary>取节点、加载内容与查表并启动第一局；内容失败打印原因并以 1 退出。</summary>
    public override void _Ready()
    {
        UiFont.Apply(this);
        _table = GetNode<Table>("Table");
        _table.SettingsPressed += OnSettingsPressed;
        _table.MenuPressed += OnMenuPressed;
        _clickRouter.EmptyClicked += OnEmptyClicked;
        _overlay = GetNode<Control>("ResultOverlay");
        _title = GetNode<Label>("%Title");
        _body = GetNode<Label>("%Body");
        _continueButton = GetNode<Button>("%ContinueButton");
        _restartButton = GetNode<Button>("%RestartButton");
        _backButton = GetNode<Button>("%BackButton");
        HideOverlay();

        AudioManager.Instance?.PlayBgm(BgmKind.Room);

        try
        {
            string contentDirectory = ClientContentPaths.Resolve();
            _content = ContentCatalog.Load(contentDirectory);
            _tables = TableCatalog.Load(Path.Combine(contentDirectory, "tables"));
            _winChecker = new WinChecker(_tables);
            _tenpaiBuilder = new TenpaiHintBuilder(_winChecker);
        }
        catch (Exception exception)
        {
            GD.PrintErr($"local game content load failed: {exception.GetType().Name}: {exception.Message}");
            GetTree().Quit(1);
            return;
        }

        StartSession();
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        _mouse.Push(@event);
        _touch.Push(@event);
    }

    public override void _Process(double delta)
    {
        if (_session is null)
        {
            return;
        }

        PruneSelection();
        IReadOnlyList<CommandVerb> enabledActions = BuildEnabledActions();
        ClientSettingsData profile = ClientSettings.Current;
        ushort[] avatarIds = [profile.AvatarId, 2, 3, 4];
        string[] playerNames = [profile.PlayerName, "电脑1", "电脑2", "电脑3"];
        _view = TableViewProjection.Project(
            _session,
            _content!,
            HumanSeat,
            _selectedTileId,
            BuildStatusLine(enabledActions),
            enabledActions,
            avatarIds,
            playerNames,
            _horsesRevealedOnTable ? BuildHorseViews() : null,
            _lastDiscardedCardId == 0 ? null : _lastDiscardedCardId,
            BuildCountdownSeconds(),
            null,
            BuildRevealedViews(),
            _lastDrawnTileIds,
            _hasDrawnTile,
            _tenpaiBuilder,
            !_paused && !_gameOver);
        _clickRouter.BeginFrame();
        _table.Render(_view, _clickRouter, OnTileClicked, OnActionClicked, OnTileSwipedUp);
        RegisterOverlayButtons();
        DrainPointers();
        AdvanceSession(delta);

        if (!_localReadyPrinted)
        {
            _localReadyPrinted = true;
            GD.Print("LOCAL READY");
        }
    }

    private void PruneSelection()
    {
        if (_selectedTileId is not { } selected || _session is null)
        {
            return;
        }

        foreach (Tile tile in _session.State.Players[HumanSeat].Hand.Items)
        {
            if (tile.Id == selected)
            {
                return;
            }
        }

        _selectedTileId = null;
    }

    private void AdvanceSession(double delta)
    {
        if (_session is null || _paused || _gameOver)
        {
            _accumulator = 0;
            return;
        }

        if (_presentationPauseRemaining > 0)
        {
            _presentationPauseRemaining = Math.Max(0, _presentationPauseRemaining - delta);
        }

        if (_dealAnimating || _presentationPauseRemaining > 0)
        {
            _accumulator = 0;
            return;
        }

        FlushPendingSettlement();
        if (_paused || _gameOver || _session.IsGameOver)
        {
            _accumulator = 0;
            return;
        }

        _accumulator += delta;
        int steps = 0;
        while (_accumulator + 1e-9 >= TickSeconds && steps < MaxStepsPerFrame)
        {
            _accumulator -= TickSeconds;
            _session.Step(_session.Tick + 1);
            steps++;
            if (_dealAnimating || _presentationPauseRemaining > 0)
            {
                _accumulator = 0;
                break;
            }

            FlushPendingSettlement();
            if (_paused || _gameOver)
            {
                _accumulator = 0;
                break;
            }
        }

        if (steps >= MaxStepsPerFrame)
        {
            _accumulator = 0;
        }
    }

    private void FlushPendingSettlement()
    {
        if (_horseRevealPending)
        {
            return;
        }

        if (_pendingGameResult is { } gameResult)
        {
            _pendingGameResult = null;
            _pendingRoundResult = null;
            IReadOnlyList<TileView>? finalHorses = _roundWinnerSeat >= 0 ? BuildHorseViews() : null;
            if (finalHorses is { Count: > 0 })
            {
                _horseRevealPending = true;
                _table.ShowHorseReveal(finalHorses, () =>
                {
                    _horseRevealPending = false;
                    _horsesRevealedOnTable = true;
                    ShowGameOver(gameResult.TotalScores, gameResult.Ranking);
                });
                return;
            }

            _horsesRevealedOnTable = true;
            ShowGameOver(gameResult.TotalScores, gameResult.Ranking);
            return;
        }

        if (_pendingRoundResult is { } roundResult)
        {
            _pendingRoundResult = null;
            IReadOnlyList<TileView>? horses = !roundResult.IsDraw ? BuildHorseViews() : null;
            if (horses is { Count: > 0 })
            {
                _horseRevealPending = true;
                _table.ShowHorseReveal(horses, () =>
                {
                    _horseRevealPending = false;
                    _horsesRevealedOnTable = true;
                    ShowRoundResult(roundResult);
                });
                return;
            }

            _horsesRevealedOnTable = true;
            ShowRoundResult(roundResult);
        }
    }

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

    private void RegisterOverlayButtons()
    {
        if (!_overlay.Visible)
        {
            return;
        }

        _clickRouter.Register(_restartButton, OnRestartPressed);
        _clickRouter.Register(_backButton, OnBackPressed);
        if (!_gameOver)
        {
            _clickRouter.Register(_continueButton, OnContinuePressed);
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

    private void OnTileClicked(HandTileView tile)
    {
        if (!CanAct())
        {
            return;
        }

        ulong now = Time.GetTicksMsec();
        bool isDoubleClick = _lastClickedTileId == tile.Id && (now - _lastClickTimeMsec) <= DoubleClickWindowMsec;
        if (isDoubleClick && HasEnabled(CommandVerb.Discard))
        {
            if (_inputRouter is not null && _inputRouter.SubmitDiscard(tile.HandSlot))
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
        if (!CanAct() || !HasEnabled(CommandVerb.Discard))
        {
            return;
        }

        if (_inputRouter is not null && _inputRouter.SubmitDiscard(tile.HandSlot))
        {
            _selectedTileId = null;
            _lastClickedTileId = null;
            _lastClickTimeMsec = 0;
        }
    }

    private void OnActionClicked(CommandVerb verb)
    {
        if (!CanAct() || _inputRouter is null || !HasEnabled(verb))
        {
            return;
        }

        if (verb == CommandVerb.Discard)
        {
            if (_selectedTileId is not { } selected)
            {
                return;
            }

            if (TryFindHandSlot(selected, out int handSlot) && _inputRouter.SubmitDiscard(handSlot))
            {
                _selectedTileId = null;
            }

            return;
        }

        if (_inputRouter.SubmitVerb(verb, 0))
        {
            _selectedTileId = null;
        }
    }

    private void OnContinuePressed()
    {
        if (_gameOver || !_overlay.Visible)
        {
            return;
        }

        if (_humanProxy is { ActiveDecision: { Kind: DecisionKind.RoundContinue } decision })
        {
            _humanProxy.SubmitFromUi(decision.DecisionId, CommandVerb.Pass);
        }

        HideOverlay();
        ClearRoundVisuals();
        _dealAnimating = false;
        _presentationPauseRemaining = 0;
        _paused = false;
        _accumulator = 0;
    }

    private void OnRestartPressed() => StartSession();

    private void OnBackPressed()
    {
        ReleaseRecorder();
        GetTree().Quit();
    }

    private void OnSettingsPressed() => SettingsDialog.Open(this);

    private void OnMenuPressed()
    {
        ReleaseRecorder();
        GetTree().ChangeSceneToFile("res://Startup.tscn");
    }

    public override void _ExitTree()
    {
        _table?.CancelHorseReveal();
        ReleaseRecorder();
    }

    private void ReleaseRecorder()
    {
        _recorder?.Dispose();
        _recorder = null;
    }

    private void StartSession()
    {
        if (_content is null || _tables is null || _winChecker is null)
        {
            return;
        }

        ReleaseRecorder();

        ulong seed = GenerateSessionSeed();
        ReplayRecorder? recorder = Startup.CreateRecorder(_content, SinglePlayerConfig, seed, out string replayId);
        _recorder = recorder;
        _humanProxy = new LocalUiPlayerProxy(HumanSeat, _winChecker, _content.Joker.Type ?? default);
        _session = LocalSessionFactory.CreateSinglePlayer(
            _content,
            _tables,
            seed,
            SessionTickRate,
            humanProxy: _humanProxy,
            presentation: new LocalPresentationSink(this),
            replayId: replayId,
            recorder: recorder,
            roundContinueTimeoutTicks: SinglePlayerConfig.RoundContinueTimeoutTicks);
        _inputRouter = new InputRouter(_humanProxy, _session.State);

        _accumulator = 0;
        _selectedTileId = null;
        _lastClickedTileId = null;
        _lastClickTimeMsec = 0;
        _paused = false;
        _gameOver = false;
        _pendingRoundResult = null;
        _pendingGameResult = null;
        _horseRevealPending = false;
        _horsesRevealedOnTable = false;
        _dealAnimating = false;
        _presentationPauseRemaining = 0;
        _table.CancelHorseReveal();
        ClearRoundVisuals();
        _finishedRoundNo = 1;
        _lastAction = "发牌中";
        HideOverlay();

        _session.Start();
    }

    private void ClearRoundVisuals()
    {
        _lastClickedTileId = null;
        _lastClickTimeMsec = 0;
        _lastDiscardedCardId = 0;
        _horsesRevealedOnTable = false;
        _roundHorses.Clear();
        _roundWinnerSeat = -1;
        foreach (List<ushort> revealed in _revealedIds)
        {
            revealed.Clear();
        }

        Array.Clear(_lastDrawnTileIds);
        Array.Clear(_hasDrawnTile);
    }

    private static ulong GenerateSessionSeed()
    {
        Span<byte> buffer = stackalloc byte[sizeof(ulong)];
        Mahjong.Core.Crypto.EntropySource.Fill(buffer);
        ulong seed = BinaryPrimitives.ReadUInt64LittleEndian(buffer);
        return seed == 0 ? 1UL : seed;
    }

    private void ShowRoundResult(RoundResult result)
    {
        if (_session is null)
        {
            return;
        }

        _paused = true;
        _selectedTileId = null;
        _title.Text = $"第 {_finishedRoundNo} 局结束";

        var body = new StringBuilder();
        body.Append(result.IsDraw ? "流局" : $"赢家 {SeatName(result.WinnerSeat)}");
        body.Append('\n').Append("动作 ").Append(ActionName(result.ActionType));
        GameState state = _session.State;
        for (int relativeSeat = 0; relativeSeat < GameState.PlayerCount; relativeSeat++)
        {
            byte seat = SeatOfRelative(relativeSeat);
            body.Append('\n')
                .Append(TableViewProjection.RelativeName(relativeSeat))
                .Append(' ')
                .Append(FormatSigned(result.ScoreDelta[seat]))
                .Append("  总分 ")
                .Append(FormatSigned(state.Players[seat].Score));
        }

        _body.Text = body.ToString();
        _continueButton.Visible = true;
        ShowOverlay();
    }

    private void ShowGameOver(IReadOnlyList<short> totalScores, IReadOnlyList<byte> ranking)
    {
        if (_session is null)
        {
            return;
        }

        _gameOver = true;
        _paused = false;
        _selectedTileId = null;
        _title.Text = "牌局结束";

        var body = new StringBuilder();
        for (int relativeSeat = 0; relativeSeat < GameState.PlayerCount; relativeSeat++)
        {
            byte seat = SeatOfRelative(relativeSeat);
            body.Append(TableViewProjection.RelativeName(relativeSeat))
                .Append(' ')
                .Append(FormatSigned(totalScores[seat]))
                .Append('\n');
        }

        for (int rank = 0; rank < ranking.Count; rank++)
        {
            body.Append("第")
                .Append(rank + 1)
                .Append("名 ")
                .Append(SeatName(ranking[rank]))
                .Append('\n');
        }

        _body.Text = body.ToString();
        _continueButton.Visible = false;
        ShowOverlay();
    }

    private void ShowOverlay()
    {
        _overlay.Visible = true;
        _restartButton.Visible = true;
        _backButton.Visible = true;
        _table.Modulate = new Color(0.4f, 0.4f, 0.45f);
    }

    private void HideOverlay()
    {
        _overlay.Visible = false;
        _continueButton.Visible = false;
        _restartButton.Visible = true;
        _backButton.Visible = true;
        _table.Modulate = Colors.White;
    }

    private IReadOnlyList<CommandVerb> BuildEnabledActions()
    {
        if (_humanProxy is null
            || !_humanProxy.IsPromptOpen
            || _humanProxy.ActiveDecision is { Kind: DecisionKind.RoundContinue }
            || _paused
            || _gameOver
            || IsPresentationBusy)
        {
            return Array.Empty<CommandVerb>();
        }

        return TableViewProjection.MapAllowedActions(_humanProxy.AvailableVerbs);
    }

    private string BuildStatusLine(IReadOnlyList<CommandVerb> enabledActions)
    {
        if (_gameOver)
        {
            return "牌局结束 - 重开或返回";
        }

        if (_paused)
        {
            return $"第 {_finishedRoundNo} 局结束 - 继续或重开";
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

    private bool HasEnabled(CommandVerb verb) =>
        _view is not null && Contains(_view.EnabledActions, verb);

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

    private bool TryFindHandSlot(ushort tileId, out int handSlot)
    {
        if (_view is not null)
        {
            for (int index = 0; index < _view.Hand.Count; index++)
            {
                if (_view.Hand[index].Id == tileId)
                {
                    handSlot = _view.Hand[index].HandSlot;
                    return true;
                }
            }
        }

        handSlot = -1;
        return false;
    }

    private bool CanAct() => _session is not null && !_paused && !_gameOver && !_session.IsGameOver && !IsPresentationBusy;

    private byte SeatOfRelative(int relativeSeat) => (byte)((HumanSeat + relativeSeat) % GameState.PlayerCount);

    private string RelativeName(byte seat) =>
        TableViewProjection.RelativeName((seat - HumanSeat + GameState.PlayerCount) % GameState.PlayerCount);

    private string SeatName(byte seat) => RelativeName(seat);

    private string TileLabel(ushort cardId) => TableViewProjection.LabelOfCardId(_content!, cardId);

    private TileType TileTypeOf(ushort cardId) => _content!.GetTileType((ushort)((cardId - 1) / 4));

    private bool IsJokerTile(ushort cardId) =>
        _content?.Joker.Type is { } jokerType && (ushort)((cardId - 1) / 4) == jokerType.Id;

    private IReadOnlyList<TileView>? BuildHorseViews()
    {
        if (_roundHorses.Count == 0 || _content is null)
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
        var result = new IReadOnlyList<TileView>[GameState.PlayerCount];
        for (int seat = 0; seat < GameState.PlayerCount; seat++)
        {
            List<ushort> ids = _revealedIds[seat];
            if (ids.Count == 0 || _content is null)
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

            IReadOnlyList<Tile> sorted = TableViewProjection.OrderForTableDisplay(toSort, _content.Joker, lastDrawnTileId: null);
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

    private int BuildCountdownSeconds()
    {
        if (_session is null || _paused || _gameOver || _session.ActiveDecision is not DecisionContext decision)
        {
            return -1;
        }

        long remaining = Math.Max(0, decision.DeadlineTick - _session.Tick);
        return (int)((remaining + SessionTickRate - 1) / SessionTickRate);
    }

    private static string FormatSigned(int value) => value >= 0 ? $"+{value}" : value.ToString();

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

    /// <summary>单机表现接收器：接收同构会话回调，驱动状态行、马牌、摊牌与局间暂停结算层。</summary>
    private sealed class LocalPresentationSink : IPresentationSink
    {
        private readonly LocalGame _host;

        internal LocalPresentationSink(LocalGame host)
        {
            _host = host;
        }

        public void OnRoundStarted(byte roundNo, byte bankerSeat, ushort wallCount, byte dealerStreak)
        {
            _host._horseRevealPending = false;
            _host._presentationPauseRemaining = 0;
            _host._table.ResetAnimations();
            if (!_host._paused && _host._pendingRoundResult is null)
            {
                _host.ClearRoundVisuals();
            }

            _host._lastAction = $"第 {roundNo} 局开始";
            byte bankerRelativeSeat = (byte)((bankerSeat - HumanSeat + GameState.PlayerCount) % GameState.PlayerCount);
            _host._dealAnimating = true;
            _host._table.StartDealSequence(bankerRelativeSeat, () => _host._dealAnimating = false);
        }

        public void OnDealt(byte seat, IReadOnlyList<Tile> tiles)
        {
        }

        public void OnTurnStarted(byte seat, long deadlineTick)
        {
            if (_host._paused || _host._pendingRoundResult is not null)
            {
                return;
            }

            _host._lastAction = seat == HumanSeat
                ? "轮到你"
                : $"{_host.RelativeName(seat)}的回合";
        }

        public void OnDrew(byte seat, Tile tile, ushort wallCount)
        {
            if (seat < GameState.PlayerCount)
            {
                _host._lastDrawnTileIds[seat] = tile.IsUnknown ? null : tile.Id;
                _host._hasDrawnTile[seat] = true;
            }

            if (!_host._paused && _host._pendingRoundResult is null)
            {
                if (!_host._dealAnimating)
                {
                    _host._table.PlayDrawSfx();
                }

                _host._lastAction = seat == HumanSeat ? "你摸牌" : $"{_host.RelativeName(seat)} 摸牌";
            }
        }

        public void OnDiscarded(byte seat, int slot, Tile tile)
        {
            if (seat < GameState.PlayerCount)
            {
                _host._lastDrawnTileIds[seat] = null;
                _host._hasDrawnTile[seat] = false;
            }

            _host._lastDiscardedCardId = tile.IsUnknown ? (ushort)0 : tile.Id;
            if (!tile.IsUnknown)
            {
                _host._table.PlayDiscardAudio(tile.Type);
            }

            _host._lastAction = $"{_host.RelativeName(seat)} 打出 {_host.TileLabel(tile.Id)}";
        }

        public void OnMeld(byte seat, MeldKind kind, IReadOnlyList<Tile> tiles, byte targetSeat)
        {
            if (seat < GameState.PlayerCount)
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

            byte relativeSeat = (byte)((seat - HumanSeat + GameState.PlayerCount) % GameState.PlayerCount);
            _host._table.PlaySkillFx(relativeSeat, kind == MeldKind.Pong ? SkillFxKind.Pong : SkillFxKind.Kong);
            _host.RequestPresentationPause(SkillPauseSeconds);
            _host._lastAction = $"{_host.RelativeName(seat)} {TableViewProjection.MeldAbbreviation(kind)}";
        }

        public void OnHorseRevealed(byte horseSeat, Tile tile)
        {
            if (!tile.IsUnknown)
            {
                _host._roundHorses.Add((horseSeat, tile.Id));
                _host._lastAction = $"翻马：{_host.RelativeName(horseSeat)} {_host.TileLabel(tile.Id)}";
            }
        }

        public void OnTilesRevealed(byte seat, IReadOnlyList<Tile> tiles)
        {
            if (seat >= GameState.PlayerCount)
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
            AudioManager.Instance?.PlaySfx(SfxKind.CardDown);
            _host.RequestPresentationPause(RoundRevealPauseSeconds);

            if (!result.IsDraw && result.WinnerSeat < GameState.PlayerCount)
            {
                byte relativeSeat = (byte)((result.WinnerSeat - HumanSeat + GameState.PlayerCount) % GameState.PlayerCount);
                _host._table.PlaySkillFx(relativeSeat, SkillFxKind.Win);
            }

            _host._roundWinnerSeat = result.IsDraw ? (sbyte)-1 : (sbyte)result.WinnerSeat;
            _host._finishedRoundNo = result.RoundNo;
            _host._pendingRoundResult = result;
        }

        public void OnGameEnded(IReadOnlyList<short> totalScores, IReadOnlyList<byte> ranking, string replayId)
        {
            _host._pendingGameResult = (totalScores, ranking);
        }

        public void OnSeatStateChanged(byte seat, SeatState state)
        {
        }
    }
}
