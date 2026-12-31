using System;
using System.Buffers.Binary;
using Godot;
using Mahjong.Client.Audio;
using Mahjong.Client.Input;
using Mahjong.Client.Settings;
using Mahjong.Client.UI;
using Mahjong.Client.View;
using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Flow;
using Mahjong.Core.Protocol;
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
    private static readonly bool[] SinglePlayerBots = [false, true, true, true];
    private const double SkillPauseSeconds = 1.15;
    private const double RoundRevealPauseSeconds = 1.0;
    private const ulong DoubleClickWindowMsec = 600;

    private SessionConfig _sessionConfig = new(HumanSeat, 3, SessionTickRate, RoundContinueTimeoutTicks: -1);

    private readonly MousePointerSource _mouse = new();
    private readonly TouchPointerSource _touch = new();
    private readonly ClickRouter _clickRouter = new();

    private ContentCatalog? _content;
    private TableCatalog? _tables;
    private WinChecker? _winChecker;
    private GameSession? _session;
    private LocalUiPlayerProxy? _humanProxy;
    private ReplayRecorder? _recorder;
    private string _recordedFilePath = string.Empty;
    private InputRouter? _inputRouter;
    private Table _table = null!;
    private RoundResultDialog _roundDialog = null!;
    private GameResultDialog _gameDialog = null!;
    private TableViewState? _view;

    private TenpaiHintBuilder? _tenpaiBuilder;
    private double _accumulator;
    private byte _finishedRoundNo = 1;
    private ushort? _selectedTileId;
    private ushort? _lastClickedTileId;
    private ulong _lastClickTimeMsec;
    private ushort _lastDiscardedCardId;
    private (byte Seat, Tile Tile)? _pendingSupplementKong;
    private bool _paused;
    private bool _gameOver;
    private bool _localReadyPrinted;
    private string _lastAction = "发牌中";
    private readonly List<(byte HorseSeat, ushort TileId)> _roundHorses = [];
    private readonly List<ushort>[] _revealedIds = [[], [], [], []];
    private readonly ushort?[] _lastDrawnTileIds = new ushort?[4];
    private readonly bool[] _hasDrawnTile = new bool[4];
    private readonly ushort[] _botAvatarIds = [2, 3, 4];
    private readonly string[] _botNames = ["阿芳", "阿强", "辉哥"];
    private readonly string[] _botVoiceGenders = [ClientSettingsData.FemaleVoice, ClientSettingsData.MaleVoice, ClientSettingsData.MaleVoice];
    private sbyte _roundWinnerSeat = -1;
    private RoundResult? _pendingRoundResult;
    private (IReadOnlyList<short> TotalScores, IReadOnlyList<byte> Ranking)? _pendingGameResult;
    private bool _horseRevealPending;
    private bool _horsesRevealedOnTable;
    private bool _finalRoundResultDismissed;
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
        _table.MenuPressed += OnTableBackPressed;
        _clickRouter.EmptyClicked += OnEmptyClicked;
        _roundDialog = GetNode<RoundResultDialog>("RoundResultDialog");
        _gameDialog = GetNode<GameResultDialog>("GameResultDialog");
        _roundDialog.ContinuePressed += OnContinuePressed;
        _gameDialog.RestartPressed += OnRestartPressed;
        _gameDialog.BackPressed += OnMenuPressed;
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
        bool isRobbingKongPrompt = _humanProxy is { IsPromptOpen: true, ActiveDecision: { Kind: DecisionKind.RobbingKongResponse } };
        ClientSettingsData profile = ClientSettings.Current;
        ushort[] avatarIds = BuildAvatarIds(profile);
        string[] playerNames = BuildPlayerNames(profile);
        _view = TableViewProjection.Project(
            _session,
            _content!,
            HumanSeat,
            _selectedTileId,
            BuildStatusLine(enabledActions, isRobbingKongPrompt),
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
            !_paused && !_gameOver,
            isBotBySeat: SinglePlayerBots,
            isRobbingKongPrompt: isRobbingKongPrompt,
            pendingSupplementKong: _pendingSupplementKong);
        _clickRouter.BeginFrame();
        _table.Render(_view, _clickRouter, OnTileClicked, OnActionClicked, OnTileSwipedUp);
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

        if (_pendingRoundResult is { } roundResult && !_finalRoundResultDismissed)
        {
            IReadOnlyList<TileView>? horses = !roundResult.IsDraw && !_horsesRevealedOnTable ? BuildHorseViews() : null;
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
            return;
        }

        if (_pendingGameResult is { } gameResult)
        {
            _pendingGameResult = null;
            _pendingRoundResult = null;
            IReadOnlyList<TileView>? finalHorses = _roundWinnerSeat >= 0 && !_horsesRevealedOnTable ? BuildHorseViews() : null;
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
        if (_gameOver || !_roundDialog.Visible)
        {
            return;
        }

        if (_pendingGameResult is not null && !_finalRoundResultDismissed)
        {
            _finalRoundResultDismissed = true;
            _pendingRoundResult = null;
            _roundDialog.HideDialog();
            FlushPendingSettlement();
            return;
        }

        _pendingRoundResult = null;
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

    private void OnSettingsPressed() => SettingsDialog.Open(this);

    private void OnTableBackPressed()
    {
        if (_gameOver)
        {
            OnMenuPressed();
            return;
        }

        ConfirmDialog.Open(
            this,
            "退出对局",
            "确定要退出当前对局并返回主菜单吗？",
            "退出",
            "取消",
            OnMenuPressed);
    }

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
        bool keepFile = _gameOver || _pendingGameResult is not null || Startup.RecordEnabled;
        string path = _recordedFilePath;
        _recordedFilePath = string.Empty;

        _recorder?.Dispose();
        _recorder = null;

        if (!keepFile && !string.IsNullOrEmpty(path))
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception)
            {
                // 清理未完成回放失败不影响主流程。
            }
        }
    }

    private void StartSession()
    {
        if (_content is null || _tables is null || _winChecker is null)
        {
            return;
        }

        ReleaseRecorder();

        ulong seed = GenerateSessionSeed();
        MatchRules rules = Startup.SinglePlayerRules ?? MatchRules.FromContent(_content);
        _sessionConfig = new SessionConfig(HumanSeat, 3, SessionTickRate, RoundContinueTimeoutTicks: -1, Rules: rules);
        ClientSettingsData profile = ClientSettings.Current;
        AssignBotProfiles(profile.AvatarId, profile.PlayerName);
        ushort[] seatAvatarIds = BuildAvatarIds(profile);
        string[] seatNames = BuildPlayerNames(profile);
        string[] seatVoices = [VoiceGenderOf(0), VoiceGenderOf(1), VoiceGenderOf(2), VoiceGenderOf(3)];
        ReplayRecorder? recorder = Startup.CreateRecorder(
            _content,
            _sessionConfig,
            seed,
            out string replayId,
            out string recordedFilePath,
            forceRecord: true,
            seatVoiceGenders: seatVoices,
            seatNames: seatNames,
            seatAvatarIds: seatAvatarIds);
        _recorder = recorder;
        _recordedFilePath = recordedFilePath;
        TileType initialJoker = rules.Joker.Mode == JokerMode.FixedType && rules.Joker.Type.HasValue
            ? rules.Joker.Type.GetValueOrDefault()
            : default;
        _humanProxy = new LocalUiPlayerProxy(
            HumanSeat,
            LocalUiPlayerProxy.CreateRobbingKongPredicate(_winChecker, () => _session is null ? initialJoker : _session.CurrentJoker));
        _session = LocalSessionFactory.CreateSinglePlayer(
            _content,
            _tables,
            seed,
            SessionTickRate,
            humanProxy: _humanProxy,
            presentation: new LocalPresentationSink(this),
            replayId: replayId,
            recorder: recorder,
            roundContinueTimeoutTicks: _sessionConfig.RoundContinueTimeoutTicks,
            rules: rules);
        _inputRouter = new InputRouter(_humanProxy, _session.State);

        _accumulator = 0;
        _selectedTileId = null;
        _lastClickedTileId = null;
        _lastClickTimeMsec = 0;
        _paused = false;
        _gameOver = false;
        _pendingRoundResult = null;
        _pendingGameResult = null;
        _finalRoundResultDismissed = false;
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

    private ushort[] BuildAvatarIds(ClientSettingsData profile) =>
        [profile.AvatarId, _botAvatarIds[0], _botAvatarIds[1], _botAvatarIds[2]];

    private string[] BuildPlayerNames(ClientSettingsData profile) =>
        [profile.PlayerName, _botNames[0], _botNames[1], _botNames[2]];

    private void AssignBotProfiles(ushort humanAvatarId, string? humanPlayerName)
    {
        HashSet<ushort> usedAvatars = [humanAvatarId];
        HashSet<string> usedNames = new(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(humanPlayerName))
        {
            usedNames.Add(humanPlayerName);
        }

        for (int index = 0; index < 3; index++)
        {
            ushort avatar = (ushort)(Random.Shared.Next(ClientSettingsData.MaxAvatarId) + 1);
            for (int tries = 0; tries < ClientSettingsData.MaxAvatarId && usedAvatars.Contains(avatar); tries++)
            {
                avatar = (ushort)((avatar % ClientSettingsData.MaxAvatarId) + 1);
            }

            usedAvatars.Add(avatar);
            byte voiceGender = VoiceGenders.ForAvatar(avatar);
            string botName = BotNamePool.PickRandom(voiceGender, usedNames);
            usedNames.Add(botName);
            _botAvatarIds[index] = avatar;
            _botNames[index] = botName;
            _botVoiceGenders[index] = VoiceGenders.ToSetting(voiceGender);
        }
    }

    private string VoiceGenderOf(byte seat) =>
        seat == HumanSeat
            ? ClientSettings.Current.VoiceGender
            : (seat is >= 1 and <= 3 ? _botVoiceGenders[seat - 1] : ClientSettings.Current.VoiceGender);

    private void ClearRoundVisuals()
    {
        _lastClickedTileId = null;
        _lastClickTimeMsec = 0;
        _lastDiscardedCardId = 0;
        _pendingSupplementKong = null;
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
        if (_session is null || _content is null)
        {
            return;
        }

        _paused = true;
        _selectedTileId = null;

        ClientSettingsData profile = ClientSettings.Current;
        ushort[] avatarIds = BuildAvatarIds(profile);
        string[] playerNames = BuildPlayerNames(profile);
        IReadOnlyList<TileView> horses = BuildHorseViews() ?? Array.Empty<TileView>();
        IReadOnlyList<IReadOnlyList<TileView>> revealedBySeat = BuildRevealedViews();
        GameState state = _session.State;

        var rows = new RoundSettlementRow[GameState.PlayerCount];
        for (int relativeSeat = 0; relativeSeat < GameState.PlayerCount; relativeSeat++)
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
                playerNames[seat],
                avatarIds[seat],
                seat == result.BankerSeat,
                isWinner,
                result.ScoreDelta[seat],
                state.Players[seat].Score,
                tags,
                meldGroups,
                handTiles,
                winningTile,
                IsBot: seat != HumanSeat);
        }

        RoundResultBannerKind banner = result.IsDraw
            ? RoundResultBannerKind.Draw
            : (result.WinnerSeat == HumanSeat ? RoundResultBannerKind.Win : RoundResultBannerKind.Lose);

        _gameDialog.HideDialog();
        _roundDialog.ShowResult(new RoundSettlementData(
            _finishedRoundNo,
            banner,
            rows,
            result.IsDraw ? Array.Empty<TileView>() : horses,
            IsLan: false,
            IsSpectator: false,
            CountdownSeconds: -1,
            IsFinalRound: _pendingGameResult is not null));
        _table.Modulate = new Color(0.45f, 0.45f, 0.5f);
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

        ClientSettingsData profile = ClientSettings.Current;
        ushort[] avatarIds = BuildAvatarIds(profile);
        string[] playerNames = BuildPlayerNames(profile);
        var rows = new GameSettlementRow[ranking.Count];
        for (int index = 0; index < ranking.Count; index++)
        {
            byte seat = ranking[index];
            rows[index] = new GameSettlementRow(
                index + 1,
                seat,
                playerNames[seat],
                avatarIds[seat],
                totalScores[seat],
                seat == HumanSeat,
                IsBot: seat != HumanSeat);
        }

        _roundDialog.HideDialog();
        _gameDialog.ShowResult(new GameSettlementData(
            IsPositive: totalScores[HumanSeat] >= 0,
            rows,
            ShowRestart: true));
        _table.Modulate = new Color(0.4f, 0.4f, 0.45f);
    }

    private void HideOverlay()
    {
        _roundDialog.HideDialog();
        _gameDialog.HideDialog();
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

    private string BuildStatusLine(IReadOnlyList<CommandVerb> enabledActions, bool isRobbingKongPrompt)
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

        if (isRobbingKongPrompt && Contains(enabledActions, CommandVerb.Win))
        {
            return _pendingSupplementKong is { } pk
                ? $"{RelativeName(pk.Seat)} 补杠 {TileLabel(pk.Tile.Id)} - 抢杠或过"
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

    private bool CanAct() =>
        _session is not null
        && !_paused
        && !_gameOver
        && !_session.IsGameOver
        && !_roundDialog.Visible
        && !_gameDialog.Visible
        && !IsPresentationBusy;

    private byte SeatOfRelative(int relativeSeat) => (byte)((HumanSeat + relativeSeat) % GameState.PlayerCount);

    private string RelativeName(byte seat) =>
        TableViewProjection.RelativeName((seat - HumanSeat + GameState.PlayerCount) % GameState.PlayerCount);

    private string SeatName(byte seat) => RelativeName(seat);

    private string TileLabel(ushort cardId) => TableViewProjection.LabelOfCardId(_content!, cardId);

    private TileType TileTypeOf(ushort cardId) => _content!.GetTileType((ushort)((cardId - 1) / 4));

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
            _host._pendingSupplementKong = null;
            _host._horseRevealPending = false;
            _host._presentationPauseRemaining = 0;
            _host._table.ResetAnimations();
            if (!_host._paused && _host._pendingRoundResult is null)
            {
                _host.ClearRoundVisuals();
            }

            _host._lastAction = $"第 {roundNo} 局开始";
            if (roundNo == 1)
            {
                _host._table.PlayOpeningSfx();
            }

            byte bankerRelativeSeat = (byte)((bankerSeat - HumanSeat + GameState.PlayerCount) % GameState.PlayerCount);
            _host._dealAnimating = true;
            _host._table.StartRoundIntroAndDeal(roundNo, bankerRelativeSeat, dealerStreak, () => _host._dealAnimating = false);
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
                _host._table.PlayDiscardAudio(tile.Type, _host.VoiceGenderOf(seat));
            }

            _host._lastAction = $"{_host.RelativeName(seat)} 打出 {_host.TileLabel(tile.Id)}";
        }

        public void OnSupplementKongDeclared(byte seat, Tile tile)
        {
            if (seat < GameState.PlayerCount)
            {
                _host._lastDrawnTileIds[seat] = null;
                _host._hasDrawnTile[seat] = false;
            }

            _host._pendingSupplementKong = (seat, tile);
            byte relativeSeat = (byte)((seat - HumanSeat + GameState.PlayerCount) % GameState.PlayerCount);
            _host._table.PlaySkillFx(relativeSeat, SkillFxKind.Kong, _host.VoiceGenderOf(seat));
            _host.RequestPresentationPause(SkillPauseSeconds);
            _host._lastAction = $"{_host.RelativeName(seat)} 补杠 {_host.TileLabel(tile.Id)}";
        }

        public void OnMeld(byte seat, MeldKind kind, IReadOnlyList<Tile> tiles, byte targetSeat)
        {
            if (seat < GameState.PlayerCount)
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
                byte relativeSeat = (byte)((seat - HumanSeat + GameState.PlayerCount) % GameState.PlayerCount);
                _host._table.PlaySkillFx(relativeSeat, kind == MeldKind.Pong ? SkillFxKind.Pong : SkillFxKind.Kong, _host.VoiceGenderOf(seat));
                _host.RequestPresentationPause(SkillPauseSeconds);
            }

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
            _host._pendingSupplementKong = null;
            if (!result.IsDraw && result.WinnerSeat < GameState.PlayerCount)
            {
                byte relativeSeat = (byte)((result.WinnerSeat - HumanSeat + GameState.PlayerCount) % GameState.PlayerCount);
                SkillFxKind winFx = (result.ActionType & ScoreActionType.RobbingTheKong) != 0
                    ? SkillFxKind.RobKong
                    : SkillFxKind.Win;
                _host._table.PlaySkillFx(relativeSeat, winFx, _host.VoiceGenderOf(result.WinnerSeat));
                _host._table.PlayRevealHandSfx(0.75f);
                _host.RequestPresentationPause(RoundRevealPauseSeconds + 1.25);
            }
            else
            {
                _host._table.PlayRevealHandSfx(0f);
                _host.RequestPresentationPause(RoundRevealPauseSeconds);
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

        public void OnFirstRoundFollowDiscard(byte bankerSeat)
        {
            _host._table.PlayTableBanner(TableBannerKind.FollowDiscard, $"庄家（{_host.RelativeName(bankerSeat)}）赔三家各 1 分");
            _host.RequestPresentationPause(1.75);
            _host._lastAction = $"首轮跟庄：{_host.RelativeName(bankerSeat)} 赔三家";
        }

        public void OnTwelveCardsContractArmed(byte winnerSeat, byte payerSeat)
        {
            _host._table.PlayTableBanner(TableBannerKind.TwelveCardsLanded, $"{_host.RelativeName(payerSeat)} 即将承包三家");
            _host.RequestPresentationPause(2.0);
            _host._lastAction = $"十二张落地：{_host.RelativeName(payerSeat)} 即将承包三家";
        }
    }
}
