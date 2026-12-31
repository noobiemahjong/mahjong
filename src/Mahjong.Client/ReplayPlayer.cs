using System;
using System.Diagnostics;
using System.Globalization;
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
using Mahjong.Session.Replay;
using Mahjong.Session.Settings;
using Mahjong.Session.Sync;

namespace Mahjong.Client;

/// <summary>
/// 同构回放播放器宿主（D25）：打开 <c>--replay</c> 或回放选择器指向的 v2 `.mjr` 文件，
/// 通过 <see cref="ReplayView"/> 驱动全景（255）镜像 <c>GameSession</c> 与 <see cref="MirrorCatchupRunner"/>，
/// 统一走 <see cref="TableViewProjection"/> 渲染；完播后复算 <c>StateHash.ComputePublicView(mirror.State, 255)</c>
/// 并与 Trailer 逐字节校验。
/// </summary>
public partial class ReplayPlayer : Control
{
    private const int BottomDockInset = 108;
    private const double BaseStepIntervalSeconds = 0.22;
    private const double DrawPauseSeconds = 0.28;
    private const double DiscardPauseSeconds = 0.65;
    private const double SkillPauseSeconds = 1.25;
    private const double WinFxBeforeWinnerRevealSeconds = 0.75;
    private const double WinnerRevealBeforeOthersSeconds = 0.55;
    private const double OthersRevealBeforeSettlementSeconds = 0.90;
    private const double WinRevealTotalPauseSeconds =
        WinFxBeforeWinnerRevealSeconds + WinnerRevealBeforeOthersSeconds + OthersRevealBeforeSettlementSeconds;
    private const double RoundEndDrawPauseSeconds = 1.50;
    private const double SettlementPreDelayDrawSeconds = 0.90;
    private const double RoundDialogAutoCloseSeconds = 4.00;
    private const int SeekJumpFrames = 10;

    private static readonly double[] Speeds = [0.5, 1.0, 2.0, 4.0, 8.0];
    private static readonly Color DimmedColor = new(0.5f, 0.5f, 0.5f);

    private readonly ClickRouter _router = new();

    private Table _table = null!;
    private RoundResultDialog _roundDialog = null!;
    private Label _statusLine = null!;
    private Label _warning = null!;
    private Control _controls = null!;
    private Button _playPause = null!;
    private OptionButton _speed = null!;
    private OptionButton _roundSelect = null!;
    private Button _back5 = null!;
    private Button _forward5 = null!;
    private Button _prevRound = null!;
    private Button _nextRound = null!;
    private Button _exit = null!;
    private HSlider _progress = null!;

    private ReplaySource? _source;
    private ReplayView? _view;
    private ReplayClock? _clock;
    private string[]? _seatVoiceGenders;
    private string _path = string.Empty;
    private int _lastPlayable;
    private int _appliedFrame;
    private bool _rejected;
    private bool _dragging;
    private bool _suppressProgressEvent;
    private bool _suppressRoundEvent;
    private bool _dealAnimating;
    private double _stepDelayRemaining;
    private double _pendingEventDelay;
    private RoundResult? _pendingSettlementResult;
    private double _settlementPreDelayRemaining;
    private bool _horseRevealPending;
    private bool _roundDialogOpen;
    private double _roundDialogRemaining;
    private byte _visibleRevealedMask = 0x0F;
    private byte _revealStage;
    private double _revealStageTimer;
    private byte _revealWinnerSeat;

    public override void _Ready()
    {
        UiFont.Apply(this);

        WireNodes();
        _table.SetActionsVisible(false);
        _table.SetBottomInset(BottomDockInset);
        _table.SettingsPressed += OnSettingsPressed;
        _table.MenuPressed += OnExitPressed;
        AudioManager.Instance?.PlayBgm(BgmKind.Room);

        _path = Startup.ReplayFilePath;

        ContentCatalog content;
        TableCatalog tables;
        try
        {
            string contentDirectory = ClientContentPaths.Resolve();
            content = ContentCatalog.Load(contentDirectory);
            tables = TableCatalog.Load(Path.Combine(contentDirectory, "tables"));
        }
        catch (Exception exception)
        {
            GD.PrintErr($"回放内容加载失败：{exception.GetType().Name}: {exception.Message}");
            GetTree().Quit(1);
            return;
        }

        try
        {
            _source = ReplaySource.Open(_path, content);
        _seatVoiceGenders = ReplayFormat.ResolveSeatVoices(
            _source.Header,
            ClientSettings.Current.VoiceGender,
            ClientSettings.Current.PlayerName);
        }
        catch (ReplayRejectedException exception)
        {
            ShowRejection(exception.Kind, RejectionText(exception));
            return;
        }
        catch (Exception exception)
        {
            ShowRejection(ReplayRejectionKind.Format, "回放文件损坏或格式不支持：" + exception.Message);
            return;
        }

        _view = new ReplayView(content, tables, _source.Header);
        _view.RoundStarted += OnReplayRoundStarted;
        _view.Drew += OnReplayDrew;
        _view.Discarded += OnReplayDiscarded;
        _view.MeldOccurred += OnReplayMeld;
        _view.RoundEnded += OnReplayRoundEnded;
        _view.FirstRoundFollowDiscardOccurred += OnReplayFirstRoundFollowDiscard;
        _view.TwelveCardsContractArmed += OnReplayTwelveCardsContractArmed;
        _clock = new ReplayClock(_source.TickRate);
        _clock.SetSpeed(1.0);
        _table.SetAnimationsSuppressed(_clock.Speed > 1.0);
        _lastPlayable = _source.LastPlayableFrame;

        try
        {
            BuildRoundOptions();
            SilentSeek(0);

            if (_lastPlayable < 0)
            {
                _statusLine.Text = "回放没有可播放的帧";
                UpdateControls();
            }
            else if (!_source.IsCompleted)
            {
                ShowIncompleteWarning();
            }
        }
        catch (Exception exception) when (IsCorruptPayload(exception))
        {
            ShowRejection(ReplayRejectionKind.Format, "回放文件损坏或格式不支持：" + exception.Message);
            return;
        }

        GD.Print($"REPLAY READY frames={_source.FrameCount}");
    }

    public override void _Process(double delta)
    {
        if (_rejected || _source is null || _view is null || _clock is null)
        {
            return;
        }

        if (_dealAnimating && !_dragging)
        {
            _router.BeginFrame();
            _table.Render(_view.Build(), _router, OnTableTileClicked, OnTableActionClicked);
            return;
        }

        if (_dragging || !_clock.IsPlaying)
        {
            return;
        }

        if (_horseRevealPending)
        {
            return;
        }

        if (_roundDialogOpen)
        {
            _roundDialogRemaining = Math.Max(0, _roundDialogRemaining - delta);
            _roundDialog.UpdateCountdown((int)Math.Ceiling(_roundDialogRemaining));
            if (_roundDialogRemaining <= 0)
            {
                DismissRoundDialog();
            }

            return;
        }

        if (_pendingSettlementResult is { } pendingResult)
        {
            if (AdvanceRevealStage(delta, _clock.Speed))
            {
                _router.BeginFrame();
                _table.Render(_view.Build(_visibleRevealedMask), _router, OnTableTileClicked, OnTableActionClicked);
            }

            _settlementPreDelayRemaining = Math.Max(0, _settlementPreDelayRemaining - delta);
            if (_settlementPreDelayRemaining <= 0)
            {
                _pendingSettlementResult = null;
                _visibleRevealedMask = 0x0F;
                _revealStage = 0;
                _revealStageTimer = 0;
                BeginHorseRevealAndSettlement(pendingResult);
            }

            return;
        }

        try
        {
            AdvanceAndRender(delta);
        }
        catch (Exception exception) when (IsCorruptPayload(exception))
        {
            ShowRejection(ReplayRejectionKind.Format, "回放文件损坏或格式不支持：" + exception.Message);
        }
    }

    private void AdvanceAndRender(double delta)
    {
        ReplaySource? source = _source;
        ReplayView? view = _view;
        ReplayClock? clock = _clock;
        if (source is null || view is null || clock is null)
        {
            return;
        }

        if (_stepDelayRemaining > 0)
        {
            _stepDelayRemaining = Math.Max(0, _stepDelayRemaining - delta);
            if (_stepDelayRemaining > 0)
            {
                return;
            }
        }

        int target = _appliedFrame + 1;
        if (target > _lastPlayable)
        {
            target = _lastPlayable;
        }

        _pendingEventDelay = 0;
        if (target > _appliedFrame)
        {
            view.ApplyFrame(source.GetFramesAt(target));
            _appliedFrame = target;
            clock.MoveTo(target);
        }

        double speed = clock.Speed;
        if (!_dealAnimating)
        {
            double nextDelay = _pendingEventDelay > 0 ? _pendingEventDelay : (BaseStepIntervalSeconds / speed);
            _stepDelayRemaining = nextDelay;
        }

        if (_appliedFrame >= _lastPlayable)
        {
            clock.Pause();
            if (source.IsCompleted && !view.VerifyFinalPublicStateHash(source.FinalStateHash.Span))
            {
                ShowRejection(ReplayRejectionKind.Format, "回放终态哈希校验失败：复算全景状态与 Trailer 不一致。");
                return;
            }
        }

        UpdateControls();
        _router.BeginFrame();
        _table.Render(view.Build(_visibleRevealedMask), _router, OnTableTileClicked, OnTableActionClicked);
    }

    private static bool IsCorruptPayload(Exception exception) =>
        exception is SyncStreamMismatchException
            or InvalidDataException
            or InvalidOperationException
            or ArgumentException
            or IndexOutOfRangeException
            or OverflowException;

    public override void _ExitTree()
    {
        if (_view is not null)
        {
            _view.RoundStarted -= OnReplayRoundStarted;
            _view.Drew -= OnReplayDrew;
            _view.Discarded -= OnReplayDiscarded;
            _view.MeldOccurred -= OnReplayMeld;
            _view.RoundEnded -= OnReplayRoundEnded;
            _view.FirstRoundFollowDiscardOccurred -= OnReplayFirstRoundFollowDiscard;
            _view.TwelveCardsContractArmed -= OnReplayTwelveCardsContractArmed;
        }

        DismissRoundSettlementUi();
        _source?.Dispose();
        _source = null;
    }

    private void OnReplayRoundStarted(byte roundNo, byte bankerSeat, byte dealerStreak)
    {
        _visibleRevealedMask = 0;
        _revealStage = 0;
        _revealStageTimer = 0;
        double speed = _clock?.Speed ?? 1.0;
        if (speed <= 1.0)
        {
            if (roundNo == 1)
            {
                _table.PlayOpeningSfx();
            }

            _dealAnimating = true;
            _table.StartRoundIntroAndDeal(roundNo, bankerSeat, dealerStreak, () => _dealAnimating = false);
            return;
        }

        RegisterEventDelay(0.35 / speed);
    }

    private void OnReplayDrew(byte seat, Tile tile)
    {
        double speed = _clock?.Speed ?? 1.0;
        double basePause = speed <= 1.0 ? DrawPauseSeconds : 0.24;
        RegisterEventDelay(basePause / speed);
    }

    private void OnReplayDiscarded(byte seat, Tile tile)
    {
        double speed = _clock?.Speed ?? 1.0;
        if (speed <= 1.0 && !tile.IsUnknown)
        {
            _table.PlayDiscardAudio(tile.Type, VoiceGenderOf(seat));
        }

        RegisterEventDelay(DiscardPauseSeconds / speed);
    }

    private void OnReplayMeld(byte seat, MeldKind kind)
    {
        double speed = _clock?.Speed ?? 1.0;
        if (speed <= 1.0)
        {
            _table.PlaySkillFx(seat, kind == MeldKind.Pong ? SkillFxKind.Pong : SkillFxKind.Kong, VoiceGenderOf(seat));
        }

        double basePause = speed <= 1.0 ? SkillPauseSeconds : 0.90;
        RegisterEventDelay(basePause / speed);
    }

    private void OnReplayFirstRoundFollowDiscard(byte bankerSeat)
    {
        double speed = _clock?.Speed ?? 1.0;
        if (speed <= 1.0)
        {
            string name = _view is not null && bankerSeat < _view.PlayerNames.Count
                ? _view.PlayerNames[bankerSeat]
                : $"玩家{bankerSeat + 1}";
            _table.PlayTableBanner(TableBannerKind.FollowDiscard, $"庄家（{name}）赔三家各 1 分");
            RegisterEventDelay(1.75 / speed);
        }
    }

    private void OnReplayTwelveCardsContractArmed(byte winnerSeat, byte payerSeat)
    {
        double speed = _clock?.Speed ?? 1.0;
        if (speed <= 1.0)
        {
            string name = _view is not null && payerSeat < _view.PlayerNames.Count
                ? _view.PlayerNames[payerSeat]
                : $"玩家{payerSeat + 1}";
            _table.PlayTableBanner(TableBannerKind.TwelveCardsLanded, $"{name} 即将承包三家");
            RegisterEventDelay(2.0 / speed);
        }
    }

    private void OnReplayRoundEnded(RoundResult result)
    {
        double speed = _clock?.Speed ?? 1.0;
        if (speed <= 1.0)
        {
            if (!result.IsDraw && result.WinnerSeat < GameState.PlayerCount)
            {
                SkillFxKind fx = (result.ActionType & ScoreActionType.RobbingTheKong) != 0
                    ? SkillFxKind.RobKong
                    : SkillFxKind.Win;
                _table.PlaySkillFx(result.WinnerSeat, fx, VoiceGenderOf(result.WinnerSeat));
                _visibleRevealedMask = 0;
                _revealWinnerSeat = result.WinnerSeat;
                _revealStage = 1;
                _revealStageTimer = WinFxBeforeWinnerRevealSeconds / speed;
                _pendingSettlementResult = result;
                _settlementPreDelayRemaining = WinRevealTotalPauseSeconds / speed;
                RegisterEventDelay(WinRevealTotalPauseSeconds / speed);
            }
            else
            {
                _visibleRevealedMask = 0x0F;
                _revealStage = 0;
                _revealStageTimer = 0;
                _table.PlayRevealHandSfx(0f);
                _pendingSettlementResult = result;
                _settlementPreDelayRemaining = SettlementPreDelayDrawSeconds / speed;
                RegisterEventDelay(RoundEndDrawPauseSeconds / speed);
            }

            return;
        }

        _visibleRevealedMask = 0x0F;
        _revealStage = 0;
        _revealStageTimer = 0;
        RegisterEventDelay(1.0 / speed);
    }

    private void BeginHorseRevealAndSettlement(RoundResult result)
    {
        if (_view is null || _rejected)
        {
            return;
        }

        IReadOnlyList<TileView>? horses = !result.IsDraw ? _view.BuildHorseViews() : null;
        if (horses is { Count: > 0 })
        {
            _horseRevealPending = true;
            _table.ShowHorseReveal(horses, () =>
            {
                _horseRevealPending = false;
                ShowReplayRoundResult(result);
            });
            return;
        }

        ShowReplayRoundResult(result);
    }

    private void ShowReplayRoundResult(RoundResult result)
    {
        if (_view is null || _clock is null || _rejected)
        {
            return;
        }

        IReadOnlyList<TileView> horses = _view.BuildHorseViews() ?? Array.Empty<TileView>();
        IReadOnlyList<IReadOnlyList<TileView>> revealedBySeat = _view.BuildRevealedViews();
        GameState state = _view.State;
        TileType currentJoker = _view.Session.CurrentJoker;
        TileType? activeJoker = currentJoker.Id < MatchRules.TotalTileTypeCount
            && (byte)currentJoker.Suit is >= (byte)SuitType.Character and <= (byte)SuitType.Dragon
            ? currentJoker
            : null;

        var rows = new RoundSettlementRow[GameState.PlayerCount];
        for (int seat = 0; seat < GameState.PlayerCount; seat++)
        {
            bool isWinner = !result.IsDraw && result.WinnerSeat == seat;
            int horseHits = isWinner ? _view.CountHorseHits((byte)seat) : 0;
            IReadOnlyList<SettlementActionTag> tags = result.IsDraw
                ? Array.Empty<SettlementActionTag>()
                : SettlementTagBuilder.Build(result.SeatActionTypes[seat], horseHits);
            (IReadOnlyList<TileView> handTiles, TileView? winningTile) =
                SettlementTagBuilder.SplitWinningTile(revealedBySeat[seat], isWinner);
            IReadOnlyList<MeldGroupView> meldGroups = TableViewProjection.ProjectMeldGroups(state.Players[seat], activeJoker);

            rows[seat] = new RoundSettlementRow(
                (byte)seat,
                (byte)seat,
                _view.PlayerNames[seat],
                _view.AvatarIds[seat],
                seat == result.BankerSeat,
                isWinner,
                result.ScoreDelta[seat],
                state.Players[seat].Score,
                tags,
                meldGroups,
                handTiles,
                winningTile,
                IsBot: _view.IsBotBySeat[seat]);
        }

        RoundResultBannerKind banner = result.IsDraw ? RoundResultBannerKind.Draw : RoundResultBannerKind.Win;
        double duration = RoundDialogAutoCloseSeconds / _clock.Speed;
        _roundDialogRemaining = duration;
        _roundDialogOpen = true;
        _roundDialog.ShowResult(new RoundSettlementData(
            result.RoundNo,
            banner,
            rows,
            result.IsDraw ? Array.Empty<TileView>() : horses,
            IsLan: false,
            IsSpectator: false,
            CountdownSeconds: (int)Math.Ceiling(duration),
            IsFinalRound: false));
    }

    private void OnRoundDialogContinuePressed()
    {
        if (_roundDialogOpen)
        {
            DismissRoundDialog();
        }
    }

    private void DismissRoundDialog()
    {
        _roundDialogOpen = false;
        _roundDialogRemaining = 0;
        _roundDialog.HideDialog();
        _stepDelayRemaining = 0;
    }

    private bool AdvanceRevealStage(double delta, double speed)
    {
        if (_revealStage == 0)
        {
            return false;
        }

        _revealStageTimer -= delta;
        if (_revealStageTimer > 0)
        {
            return false;
        }

        if (_revealStage == 1)
        {
            _visibleRevealedMask |= (byte)(1 << _revealWinnerSeat);
            _table.PlayRevealHandSfx(0f);
            _revealStage = 2;
            _revealStageTimer = WinnerRevealBeforeOthersSeconds / speed;
            return true;
        }

        if (_revealStage == 2)
        {
            _visibleRevealedMask = 0x0F;
            _table.PlayRevealHandSfx(0f);
            _revealStage = 0;
            _revealStageTimer = 0;
            return true;
        }

        return false;
    }

    private void DismissRoundSettlementUi()
    {
        _pendingSettlementResult = null;
        _settlementPreDelayRemaining = 0;
        _visibleRevealedMask = 0x0F;
        _revealStage = 0;
        _revealStageTimer = 0;
        _horseRevealPending = false;
        _roundDialogOpen = false;
        _roundDialogRemaining = 0;
        _table?.CancelHorseReveal();
        _roundDialog?.HideDialog();
    }

    private void RegisterEventDelay(double seconds)
    {
        if (seconds > _pendingEventDelay)
        {
            _pendingEventDelay = seconds;
        }
    }

    private string VoiceGenderOf(byte seat) =>
        _seatVoiceGenders is not null && seat < _seatVoiceGenders.Length
            ? _seatVoiceGenders[seat]
            : ((seat % 2 == 0) ? ClientSettingsData.FemaleVoice : ClientSettingsData.MaleVoice);

    private void WireNodes()
    {
        _table = GetNode<Table>("Table");
        _roundDialog = GetNode<RoundResultDialog>("RoundResultDialog");
        _roundDialog.ContinuePressed += OnRoundDialogContinuePressed;
        _roundDialog.HideDialog();
        _statusLine = GetNode<Label>("%StatusLine");
        _warning = GetNode<Label>("%Warning");
        _controls = GetNode<Control>("%Controls");
        _playPause = GetNode<Button>("%PlayPause");
        _speed = GetNode<OptionButton>("%Speed");
        _roundSelect = GetNode<OptionButton>("%RoundSelect");
        _back5 = GetNode<Button>("%Back5");
        _forward5 = GetNode<Button>("%Forward5");
        _prevRound = GetNode<Button>("%PrevRound");
        _nextRound = GetNode<Button>("%NextRound");
        _exit = GetNode<Button>("%Exit");
        _progress = GetNode<HSlider>("%Progress");

        _warning.Visible = false;
        _warning.Text = string.Empty;

        _progress.MinValue = 0;
        _progress.MaxValue = 0;
        _progress.Step = 1;
        _progress.SetValueNoSignal(0);

        _speed.Clear();
        for (int index = 0; index < Speeds.Length; index++)
        {
            _speed.AddItem(FormatSpeed(Speeds[index]), index);
        }

        _speed.Select(1);

        _playPause.Pressed += OnPlayPausePressed;
        _speed.ItemSelected += OnSpeedSelected;
        _roundSelect.ItemSelected += OnRoundSelected;
        _back5.Pressed += OnBack5Pressed;
        _forward5.Pressed += OnForward5Pressed;
        _prevRound.Pressed += OnPrevRoundPressed;
        _nextRound.Pressed += OnNextRoundPressed;
        _exit.Pressed += OnExitPressed;
        _progress.DragStarted += OnProgressDragStarted;
        _progress.DragEnded += OnProgressDragEnded;
        _progress.ValueChanged += OnProgressValueChanged;
    }

    private void BuildRoundOptions()
    {
        if (_source is null)
        {
            return;
        }

        int bankerSeat = ReadInitialBankerSeat();
        int roundOptionCount = Math.Max(1, _source.Rounds.Count);
        _roundSelect.Clear();
        for (int index = 0; index < roundOptionCount; index++)
        {
            if (index >= _source.Rounds.Count)
            {
                _roundSelect.AddItem($"第{index + 1}局（无记录）", index);
                _roundSelect.SetItemDisabled(index, true);
                continue;
            }

            ReplayRound round = _source.Rounds[index];
            string winner = round.WinnerSeat >= 0
                ? "玩家" + (round.WinnerSeat + 1).ToString(CultureInfo.InvariantCulture)
                : "流局";
            int delta = round.WinnerSeat >= 0 && round.WinnerSeat < round.ScoreDelta.Length
                ? round.ScoreDelta[round.WinnerSeat]
                : 0;
            _roundSelect.AddItem($"第{round.RoundNo}局 庄{bankerSeat + 1} {winner} {FormatSigned(delta)}", index);

            // D20 轮庄：非庄胡牌由赢家坐庄，庄家胡或流局连庄。
            if (round.WinnerSeat >= 0 && round.WinnerSeat != bankerSeat)
            {
                bankerSeat = round.WinnerSeat;
            }
        }
    }

    private int ReadInitialBankerSeat()
    {
        if (_source is null)
        {
            return 0;
        }

        foreach (ReplayFrame frame in _source.Frames)
        {
            if (frame.Record.Kind == SyncKind.SyncValue && frame.Record.SyncValue.Tag == SyncTag.Banker)
            {
                long value = frame.Record.SyncValue.Value;
                return value is >= 0 and <= 3 ? (int)value : 0;
            }
        }

        return 0;
    }

    private void SilentSeek(int frameIndex)
    {
        if (_source is null || _view is null || _clock is null || _lastPlayable < 0)
        {
            return;
        }

        int from = _clock.FrameIndex;
        int target = ClampFrame(frameIndex);
        Stopwatch stopwatch = Stopwatch.StartNew();

        try
        {
            DismissRoundSettlementUi();
            _dealAnimating = false;
            _stepDelayRemaining = 0;
            _pendingEventDelay = 0;
            _table.ResetAnimations();
            _view.SeekSilent(_source.SeekToFrame(target));
            _clock.MoveTo(target);
            _appliedFrame = target;
            if (target >= _lastPlayable && _source.IsCompleted
                && !_view.VerifyFinalPublicStateHash(_source.FinalStateHash.Span))
            {
                ShowRejection(ReplayRejectionKind.Format, "回放终态哈希校验失败：复算全景状态与 Trailer 不一致。");
                return;
            }

            UpdateControls();

            _router.BeginFrame();
            _table.Render(_view.Build(), _router, OnTableTileClicked, OnTableActionClicked);
        }
        catch (Exception exception) when (IsCorruptPayload(exception))
        {
            ShowRejection(ReplayRejectionKind.Format, "回放文件损坏或格式不支持：" + exception.Message);
            return;
        }

        stopwatch.Stop();
        GD.Print(
            "REPLAY SEEK MS from=" + from.ToString(CultureInfo.InvariantCulture)
            + " to=" + target.ToString(CultureInfo.InvariantCulture)
            + " value=" + stopwatch.Elapsed.TotalMilliseconds.ToString("F3", CultureInfo.InvariantCulture));
    }

    private void UpdateControls()
    {
        bool playable = !_rejected && _source is not null && _lastPlayable >= 0;
        int frame = _clock?.FrameIndex ?? 0;
        bool atStart = frame <= 0;
        bool atEnd = !playable || frame >= _lastPlayable;
        int roundIndex = CurrentRoundIndex();
        int roundCount = _source?.Rounds.Count ?? 0;

        _playPause.Disabled = !playable;
        _playPause.Text = _clock?.IsPlaying == true ? "暂停" : "播放";
        _speed.Disabled = !playable;
        _roundSelect.Disabled = !playable;
        _back5.Disabled = !playable || atStart;
        _forward5.Disabled = atEnd;
        _prevRound.Disabled = !playable || atStart || roundIndex <= 0;
        _nextRound.Disabled = atEnd || roundIndex >= roundCount - 1;
        _progress.Editable = playable;

        int maxFrame = _source is null ? 0 : Math.Max(0, _source.FrameCount - 1);
        _suppressProgressEvent = true;
        _progress.MaxValue = maxFrame;
        _progress.Value = playable ? Math.Min(frame, maxFrame) : 0;
        _suppressProgressEvent = false;

        if (!_rejected)
        {
            _statusLine.Text = playable
                ? $"第 {roundIndex + 1}/{Math.Max(1, roundCount)} 局  帧 {frame}/{maxFrame}"
                : "回放没有可播放的帧";
        }

        _suppressRoundEvent = true;
        for (int index = 0; index < _roundSelect.ItemCount; index++)
        {
            bool usable = playable
                && _source is not null
                && index < roundCount
                && _source.RoundStartFrame(index) <= _lastPlayable;
            _roundSelect.SetItemDisabled(index, !usable);
        }

        if (playable && roundIndex >= 0 && roundIndex < _roundSelect.ItemCount)
        {
            _roundSelect.Select(roundIndex);
        }

        _suppressRoundEvent = false;
    }

    private int CurrentRoundIndex()
    {
        if (_source is null || _clock is null || _source.Rounds.Count == 0)
        {
            return 0;
        }

        int current = 0;
        for (int index = 0; index < _source.Rounds.Count; index++)
        {
            if (_source.RoundStartFrame(index) <= _clock.FrameIndex)
            {
                current = index;
            }
        }

        return current;
    }

    private int ClampFrame(int frameIndex)
    {
        int limit = _lastPlayable < 0 ? 0 : _lastPlayable;
        if (frameIndex < 0)
        {
            return 0;
        }

        return frameIndex > limit ? limit : frameIndex;
    }

    private void OnSettingsPressed() => SettingsDialog.Open(this);

    private void OnPlayPausePressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        if (_rejected || _source is null || _clock is null)
        {
            return;
        }

        if (_clock.IsPlaying)
        {
            _clock.Pause();
        }
        else
        {
            if (_clock.FrameIndex >= _lastPlayable)
            {
                SilentSeek(0);
            }

            _clock.Play();
        }

        UpdateControls();
    }

    private void OnSpeedSelected(long index)
    {
        if (_clock is null || index < 0 || index >= Speeds.Length)
        {
            return;
        }

        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        double speed = Speeds[index];
        _clock.SetSpeed(speed);
        _table.SetAnimationsSuppressed(speed > 1.0);
        if (speed > 1.0)
        {
            DismissRoundSettlementUi();
            _dealAnimating = false;
            _stepDelayRemaining = Math.Min(_stepDelayRemaining, 0.25);
        }
    }

    private void OnRoundSelected(long index)
    {
        if (_suppressRoundEvent)
        {
            return;
        }

        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        OnRoundButtonPressed((int)index);
    }

    private void OnBack5Pressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        if (_rejected || _clock is null)
        {
            return;
        }

        SilentSeek(_clock.FrameIndex - SeekJumpFrames);
    }

    private void OnForward5Pressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        if (_rejected || _clock is null)
        {
            return;
        }

        SilentSeek(_clock.FrameIndex + SeekJumpFrames);
    }

    private void OnPrevRoundPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        if (_rejected || _source is null || _clock is null)
        {
            return;
        }

        int index = CurrentRoundIndex() - 1;
        if (index < 0)
        {
            index = 0;
        }

        if (index >= _source.Rounds.Count)
        {
            return;
        }

        SilentSeek(_source.RoundStartFrame(index));
    }

    private void OnNextRoundPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        if (_rejected || _source is null || _clock is null)
        {
            return;
        }

        int index = CurrentRoundIndex() + 1;
        int last = _source.Rounds.Count - 1;
        if (index > last)
        {
            index = last;
        }

        if (index < 0 || index >= _source.Rounds.Count)
        {
            return;
        }

        SilentSeek(_source.RoundStartFrame(index));
    }

    private void OnRoundButtonPressed(int index)
    {
        if (_rejected || _source is null || _clock is null)
        {
            return;
        }

        if (index < 0 || index >= _source.Rounds.Count)
        {
            return;
        }

        int start = _source.RoundStartFrame(index);
        if (start > _lastPlayable)
        {
            return;
        }

        SilentSeek(start);
        _clock.Play();
        UpdateControls();
    }

    private void OnProgressDragStarted() => _dragging = true;

    private void OnProgressValueChanged(double value)
    {
        if (!_dragging || _suppressProgressEvent || _rejected || _view is null)
        {
            return;
        }

        int frame = ClampFrame((int)Math.Round(value));
        _view.SetStatusLine($"跳至第 {frame} 帧");
        _statusLine.Text = $"跳至第 {frame} 帧";
        _router.BeginFrame();
        _table.Render(_view.Build(), _router, OnTableTileClicked, OnTableActionClicked);
    }

    private void OnProgressDragEnded(bool valueChanged)
    {
        _dragging = false;
        if (!valueChanged)
        {
            return;
        }

        SilentSeek((int)Math.Round(_progress.Value));
    }

    private void OnExitPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        if (Startup.ReplayFromPicker)
        {
            Startup.ReplayFromPicker = false;
            if (Startup.ReturnToPublicRoom)
            {
                GetTree().ChangeSceneToFile(Startup.PublicRoomScenePath);
                return;
            }

            GetTree().ChangeSceneToFile(Startup.LocalReplayPickerScenePath);
            return;
        }

        GetTree().Quit();
    }

    private void ShowRejection(ReplayRejectionKind kind, string message)
    {
        _rejected = true;
        _statusLine.Text = message;
        _warning.Visible = false;
        _table.Modulate = DimmedColor;
        _controls.Modulate = DimmedColor;

        _playPause.Disabled = true;
        _speed.Disabled = true;
        _roundSelect.Disabled = true;
        _back5.Disabled = true;
        _forward5.Disabled = true;
        _prevRound.Disabled = true;
        _nextRound.Disabled = true;
        _progress.Editable = false;
        _progress.SetValueNoSignal(0);

        GD.Print($"REPLAY REJECTED kind={kind} message={message}");
    }

    private void ShowIncompleteWarning()
    {
        if (_source is null)
        {
            return;
        }

        int completedRounds = CompletedRoundNumber();
        _warning.Text = $"未完成回放：仅播放到第 {completedRounds} 局";
        _warning.Visible = true;
        GD.Print($"REPLAY INCOMPLETE lastPlayable={_lastPlayable} rounds={completedRounds}");
    }

    private int CompletedRoundNumber()
    {
        if (_source is null || _lastPlayable <= 0)
        {
            return 0;
        }

        int roundNumber = 0;
        for (int index = 0; index < _source.Rounds.Count; index++)
        {
            if (_source.RoundStartFrame(index) <= _lastPlayable)
            {
                roundNumber = _source.Rounds[index].RoundNo;
            }
        }

        return roundNumber;
    }

    private string RejectionText(ReplayRejectedException exception) => exception.Kind switch
    {
        ReplayRejectionKind.Unreadable => "无法读取回放文件：" + _path,
        ReplayRejectionKind.Format => Prefixed("回放文件损坏或格式不支持：", exception.Detail),
        ReplayRejectionKind.ProtocolVersion => VersionMismatchText("协议版本不匹配", exception.Detail),
        ReplayRejectionKind.RulesVersion => VersionMismatchText("规则版本不匹配", exception.Detail),
        ReplayRejectionKind.ContentHash => Prefixed("内容不一致：", exception.Detail),
        _ => exception.Detail,
    };

    private static string Prefixed(string prefix, string detail) =>
        detail.StartsWith(prefix, StringComparison.Ordinal) ? detail : prefix + detail;

    private static string VersionMismatchText(string label, string detail)
    {
        if (TryReadDecimal(detail, "expected=", out string expected)
            && TryReadDecimal(detail, "actual=", out string actual))
        {
            return label + "：需要 " + expected + "，文件 " + actual;
        }

        return label + "：" + detail;
    }

    private static bool TryReadDecimal(string text, string key, out string value)
    {
        value = string.Empty;
        int start = text.IndexOf(key, StringComparison.Ordinal);
        if (start < 0)
        {
            return false;
        }

        start += key.Length;
        int end = start;
        while (end < text.Length && text[end] >= '0' && text[end] <= '9')
        {
            end++;
        }

        if (end == start)
        {
            return false;
        }

        value = text[start..end];
        return true;
    }

    private static string FormatSpeed(double speed) =>
        speed.ToString("0.#", CultureInfo.InvariantCulture) + "×";

    private static string FormatSigned(int value) =>
        value >= 0 ? "+" + value.ToString(CultureInfo.InvariantCulture) : value.ToString(CultureInfo.InvariantCulture);

    private static void OnTableTileClicked(HandTileView tile)
    {
    }

    private static void OnTableActionClicked(CommandVerb verb)
    {
    }
}
