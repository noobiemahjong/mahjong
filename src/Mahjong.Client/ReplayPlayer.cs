using System;
using System.Diagnostics;
using System.Globalization;
using Godot;
using Mahjong.Client.Audio;
using Mahjong.Client.Input;
using Mahjong.Client.UI;
using Mahjong.Client.View;
using Mahjong.Core.Content;
using Mahjong.Core.Flow;
using Mahjong.Session;
using Mahjong.Session.Replay;
using Mahjong.Session.Stream;

namespace Mahjong.Client;

/// <summary>
/// 回放播放器宿主：打开 <c>--replay</c> 或回放选择器指向的 .mjr 文件，按帧时钟推进，并把 <see cref="ReplayView"/>
/// 累积的快照渲染到成品牌桌 <see cref="Table"/>。拖动与选局都走「从文件头静默重放」；数据源只读，不写盘、不建会话。
/// 控制条用原生信号；牌桌只读，点击不产生上行命令。
/// </summary>
public partial class ReplayPlayer : Control
{
    /// <summary>局列表最大数：固定 8 局赛制。</summary>
    private const int RoundButtonCount = 8;

    /// <summary>牌桌底部预留给回放控制条的高度。</summary>
    private const int BottomDockInset = 108;

    /// <summary>倍速白名单，与 <see cref="ReplayClock.SetSpeed"/> 的取值同序；下标即 <c>Speed</c> 的选项序号。</summary>
    private static readonly double[] Speeds = [0.5, 1.0, 2.0, 4.0, 8.0];

    /// <summary>拒播时牌桌与控制条的置灰色。</summary>
    private static readonly Color DimmedColor = new(0.5f, 0.5f, 0.5f);

    private readonly ClickRouter _router = new();

    private Table _table = null!;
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
    private string _path = string.Empty;
    private int _lastPlayable;
    private int _appliedFrame;
    private bool _rejected;
    private bool _dragging;
    private bool _suppressProgressEvent;
    private bool _suppressRoundEvent;

    /// <summary>
    /// 取节点、隐藏牌桌动作条、切房间 BGM、加载内容与回放、建 8 局下拉、静默重放到首帧，最后打印一次
    /// <c>REPLAY READY frames=&lt;FrameCount&gt;</c>。内容加载失败以 1 退出；回放被拒播只置灰提示，不退出。
    /// </summary>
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
        try
        {
            string contentDirectory = ClientContentPaths.Resolve();
            content = ContentCatalog.Load(contentDirectory);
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

        _view = new ReplayView(content);
        _clock = new ReplayClock(_source.TickRate);
        _clock.SetSpeed(1.0);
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
            // 局列表/首帧重建期间的载荷损坏：按损坏处理置灰提示，不把异常抛给引擎。
            ShowRejection(ReplayRejectionKind.Format, "回放文件损坏或格式不支持：" + exception.Message);
            return;
        }

        GD.Print($"REPLAY READY frames={_source.FrameCount}");
    }

    /// <summary>
    /// 每帧推进帧时钟：按 <see cref="ReplayClock.Advance"/> 的步数逐帧累积到视图，到
    /// <see cref="ReplaySource.LastPlayableFrame"/> 转暂停；暂停、拒播与拖动中直接返回。
    /// </summary>
    public override void _Process(double delta)
    {
        if (_rejected || _dragging || _source is null || _view is null || _clock is null || !_clock.IsPlaying)
        {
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

        int steps = clock.Advance(delta);
        if (steps <= 0)
        {
            return;
        }

        int target = clock.FrameIndex;
        if (target > _lastPlayable)
        {
            target = _lastPlayable;
            clock.MoveTo(target);
        }

        for (int frame = _appliedFrame + 1; frame <= target; frame++)
        {
            view.ApplyRange(source.GetFramesAt(frame));
        }

        _appliedFrame = target;
        if (clock.FrameIndex >= _lastPlayable)
        {
            clock.Pause();
        }

        UpdateControls();
        _router.BeginFrame();
        _table.Render(view.Build(), _router, OnTableTileClicked, OnTableActionClicked);
    }

    private static bool IsCorruptPayload(Exception exception) =>
        exception is InvalidDataException or ArgumentException or IndexOutOfRangeException or OverflowException;

    public override void _ExitTree()
    {
        _source?.Dispose();
        _source = null;
    }

    private void WireNodes()
    {
        _table = GetNode<Table>("Table");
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

    /// <summary>按 Index 建 8 局下拉：文案 <c>第{n}局 庄{庄家+1} {赢家名/流局} {±delta}</c>。</summary>
    private void BuildRoundOptions()
    {
        if (_source is null)
        {
            return;
        }

        _roundSelect.Clear();
        for (int index = 0; index < RoundButtonCount; index++)
        {
            if (index >= _source.Rounds.Count)
            {
                _roundSelect.AddItem($"第{index + 1}局（无记录）", index);
                _roundSelect.SetItemDisabled(index, true);
                continue;
            }

            ReplayRound round = _source.Rounds[index];
            int bankerSeat = ReadBankerSeat((int)round.StartTick);
            string winner = round.WinnerSeat >= 0
                ? "玩家" + (round.WinnerSeat + 1).ToString(CultureInfo.InvariantCulture)
                : "流局";
            int delta = round.WinnerSeat >= 0 && round.WinnerSeat < round.ScoreDelta.Length
                ? round.ScoreDelta[round.WinnerSeat]
                : 0;
            _roundSelect.AddItem($"第{round.RoundNo}局 庄{bankerSeat + 1} {winner} {FormatSigned(delta)}", index);
        }
    }

    private int ReadBankerSeat(int frameIndex)
    {
        if (_source is null)
        {
            return 0;
        }

        foreach (ReplayFrame frame in _source.GetFramesAt(frameIndex))
        {
            if (frame.Kind != StreamEventKind.RoundStarted)
            {
                continue;
            }

            var sessionEvent = new SessionEvent(
                frame.FrameIndex,
                frame.FrameIndex,
                SessionEventKind.RoundStarted,
                frame.Payload);
            try
            {
                return SessionEventPayloadReader.ReadRoundStarted(sessionEvent).BankerSeat;
            }
            catch (Exception exception) when (IsCorruptPayload(exception))
            {
                return 0;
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
            _view.Reset();
            _view.ApplyRange(_source.SeekToFrame(target));
            _clock.MoveTo(target);
            _appliedFrame = target;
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
        if (_view.SkippedFrameCount > 0)
        {
            GD.Print("REPLAY SKIPPED frames=" + _view.SkippedFrameCount.ToString(CultureInfo.InvariantCulture));
        }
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
        _clock.SetSpeed(Speeds[index]);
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

        SilentSeek(_clock.FrameIndex - (5 * _clock.TickRate));
    }

    private void OnForward5Pressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        if (_rejected || _clock is null)
        {
            return;
        }

        SilentSeek(_clock.FrameIndex + (5 * _clock.TickRate));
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
        if (_source is null)
        {
            return 0;
        }

        bool ended = false;
        foreach (ReplayFrame frame in _source.Frames)
        {
            if (frame.FrameIndex > _lastPlayable)
            {
                break;
            }

            if (frame.Kind == StreamEventKind.RoundEnded)
            {
                ended = true;
                break;
            }
        }

        if (!ended)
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
