using System;
using System.Diagnostics;
using System.Globalization;
using Godot;
using Mahjong.Client.Input;
using Mahjong.Client.View;
using Mahjong.Core.Content;
using Mahjong.Core.Flow;
using Mahjong.Session;
using Mahjong.Session.Replay;
using Mahjong.Session.Stream;

namespace Mahjong.Client;

/// <summary>
/// 回放播放器宿主：打开 <c>--replay</c> 指向的 .mjr 文件，按帧时钟推进，并把 <see cref="ReplayView"/> 累积的快照
/// 渲染到只读 <see cref="Table"/>。拖动与选局都走「从文件头静默重放」；数据源只读，不写盘、不建会话。
/// 控制条用原生信号，不复用点击路由；牌桌只登记、不喂指针事件，因此点击无后果。
/// </summary>
public partial class ReplayPlayer : Control
{
    /// <summary>局列表按钮数：固定 8 局赛制。</summary>
    private const int RoundButtonCount = 8;

    /// <summary>倍速白名单，与 <see cref="ReplayClock.SetSpeed"/> 的取值同序；下标即 <c>Speed</c> 的选项序号。</summary>
    private static readonly double[] Speeds = [0.5, 1.0, 2.0, 4.0, 8.0];

    /// <summary>拒播时牌桌与控制条的置灰色。</summary>
    private static readonly Color DimmedColor = new(0.5f, 0.5f, 0.5f);

    private readonly ClickRouter _router = new();
    private readonly Button[] _roundButtons = new Button[RoundButtonCount];

    private Table _table = null!;
    private GridContainer _roundList = null!;
    private Label _statusLine = null!;
    private Label _warning = null!;
    private Control _controls = null!;
    private Button _playPause = null!;
    private OptionButton _speed = null!;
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

    /// <summary>
    /// 取节点、隐藏牌桌动作条、加载内容与回放、建 8 行局列表、静默重放到首帧，最后打印一次
    /// <c>REPLAY READY frames=&lt;FrameCount&gt;</c>。内容加载失败以 1 退出；回放被拒播只置灰提示，不退出。
    /// </summary>
    public override void _Ready()
    {
        UiFont.Apply(this);

        WireNodes();
        GetNode<Control>("Table/Actions").Visible = false;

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
            BuildRoundButtons();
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
            // 局列表/首帧重建期间的载荷损坏：按损坏处理置灰提示，不把异常抛给引擎（T-3 §6）。
            ShowRejection(ReplayRejectionKind.Format, "回放文件损坏或格式不支持：" + exception.Message);
            return;
        }

        GD.Print($"REPLAY READY frames={_source.FrameCount}");
    }

    /// <summary>
    /// 每帧推进帧时钟：按 <see cref="ReplayClock.Advance"/> 的步数逐帧累积到视图，到
    /// <see cref="ReplaySource.LastPlayableFrame"/> 转暂停；暂停、拒播与拖动中直接返回。
    /// </summary>
    /// <param name="delta">上一帧真实耗时（秒）。</param>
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

    /// <summary>按 delta 推进时钟并把新帧累积进视图，随后重建一次牌桌；到可播放末帧转暂停。</summary>
    /// <param name="delta">上一帧真实耗时（秒）。</param>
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

    /// <summary>载荷/语义非法导致的损坏类异常：宿主据此按损坏处理，不把异常抛给引擎。</summary>
    /// <param name="exception">待分类异常。</param>
    /// <returns>属于损坏类返回 true。</returns>
    private static bool IsCorruptPayload(Exception exception) =>
        exception is InvalidDataException or ArgumentException or IndexOutOfRangeException or OverflowException;

    /// <summary>释放回放文件句柄；帧数据仍在内存中，场景销毁后不再使用。</summary>
    public override void _ExitTree()
    {
        _source?.Dispose();
        _source = null;
    }

    /// <summary>解析固定节点并接原生信号；节点路径与场景一一对应，缺失即场景损坏。</summary>
    private void WireNodes()
    {
        _table = GetNode<Table>("Table");
        _roundList = GetNode<GridContainer>("RoundList");
        for (int index = 0; index < _roundButtons.Length; index++)
        {
            _roundButtons[index] = _roundList.GetNode<Button>($"Round{index}");
        }

        _statusLine = GetNode<Label>("StatusLine");
        _warning = GetNode<Label>("Warning");
        _controls = GetNode<Control>("Controls");
        _playPause = GetNode<Button>("Controls/PlayPause");
        _speed = GetNode<OptionButton>("Controls/Speed");
        _back5 = GetNode<Button>("Controls/Back5");
        _forward5 = GetNode<Button>("Controls/Forward5");
        _prevRound = GetNode<Button>("Controls/PrevRound");
        _nextRound = GetNode<Button>("Controls/NextRound");
        _exit = GetNode<Button>("Controls/Exit");
        _progress = GetNode<HSlider>("Progress");

        _warning.Visible = false;
        _warning.Text = string.Empty;

        // 帧总数未知时不把进度条设成 0..-1：先收敛到单点，ReplaySource 打开后再给上限。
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
        _back5.Pressed += OnBack5Pressed;
        _forward5.Pressed += OnForward5Pressed;
        _prevRound.Pressed += OnPrevRoundPressed;
        _nextRound.Pressed += OnNextRoundPressed;
        _exit.Pressed += OnExitPressed;
        _progress.DragStarted += OnProgressDragStarted;
        _progress.DragEnded += OnProgressDragEnded;
        _progress.ValueChanged += OnProgressValueChanged;
    }

    /// <summary>
    /// 按 Index 建 8 行局列表：行文案 <c>第{n}局 庄{庄家+1} {赢家名/流局} {±delta}</c>，
    /// 庄家取局首帧 <c>RoundStarted.bankerSeat</c>；点击行静默重放到该局起点并播放。
    /// </summary>
    private void BuildRoundButtons()
    {
        if (_source is null)
        {
            return;
        }

        for (int index = 0; index < _roundButtons.Length; index++)
        {
            Button button = _roundButtons[index];
            button.ToggleMode = true;
            button.Disabled = true;
            if (index >= _source.Rounds.Count)
            {
                button.Text = $"第{index + 1}局";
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
            button.Text = $"第{round.RoundNo}局 庄{bankerSeat + 1} {winner} {FormatSigned(delta)}";

            int captured = index;
            button.Pressed += () => OnRoundButtonPressed(captured);
        }
    }

    /// <summary>从局首帧的 <c>RoundStarted</c> 取庄家座位；解码失败按 0 显示，不影响播放。</summary>
    /// <param name="frameIndex">该局局首顶层帧序号。</param>
    /// <returns>庄家座位 0–3。</returns>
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

    /// <summary>
    /// 静默重放（唯一状态源）：<c>Reset</c> → <c>ApplyRange(SeekToFrame(target))</c> → <c>MoveTo</c> 并重算
    /// 局高亮/进度/禁用 → 单次 <c>Table.Render</c>；不建节点、不从增量回退。结束后打印 <c>REPLAY SEEK MS</c>。
    /// </summary>
    /// <param name="frameIndex">目标顶层帧序号；越界按可播放范围夹取。</param>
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

    /// <summary>重算局高亮、进度条与按钮禁用；边界规则逐条取 T-3 §4（首末帧、首末局、行越界）。</summary>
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

        for (int index = 0; index < _roundButtons.Length; index++)
        {
            bool usable = playable
                && _source is not null
                && index < roundCount
                && _source.RoundStartFrame(index) <= _lastPlayable;
            _roundButtons[index].Disabled = !usable;
            _roundButtons[index].ButtonPressed = usable && index == roundIndex;
        }
    }

    /// <summary>所处局：<c>startTick ≤ FrameIndex</c> 的最大下标；无局或早于首局时为 0。</summary>
    /// <returns>局下标 0 基。</returns>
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

    /// <summary>把帧序号夹到 <c>[0, LastPlayableFrame]</c>；无可播放帧时返回 0。</summary>
    /// <param name="frameIndex">目标帧序号。</param>
    /// <returns>夹取后的帧序号。</returns>
    private int ClampFrame(int frameIndex)
    {
        int limit = _lastPlayable < 0 ? 0 : _lastPlayable;
        if (frameIndex < 0)
        {
            return 0;
        }

        return frameIndex > limit ? limit : frameIndex;
    }

    /// <summary>播放/暂停切换；末帧按播放先静默重放回第 0 帧（CR-M1SPEC-8 的宿主侧落法）。</summary>
    private void OnPlayPausePressed()
    {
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

    /// <summary>倍速选项：下标对应 0.5/1/2/4/8，只缩放帧率。</summary>
    /// <param name="index">选中项下标。</param>
    private void OnSpeedSelected(long index)
    {
        if (_clock is null || index < 0 || index >= Speeds.Length)
        {
            return;
        }

        _clock.SetSpeed(Speeds[index]);
    }

    /// <summary>后退 5 × TickRate 帧；暂停中保持暂停，越界夹到 0。</summary>
    private void OnBack5Pressed()
    {
        if (_rejected || _clock is null)
        {
            return;
        }

        SilentSeek(_clock.FrameIndex - (5 * _clock.TickRate));
    }

    /// <summary>前进 5 × TickRate 帧；越界夹到 <c>LastPlayableFrame</c>。</summary>
    private void OnForward5Pressed()
    {
        if (_rejected || _clock is null)
        {
            return;
        }

        SilentSeek(_clock.FrameIndex + (5 * _clock.TickRate));
    }

    /// <summary>上一局：所处局下标 - 1 夹到首局，目标为该局 <c>startTick</c>。</summary>
    private void OnPrevRoundPressed()
    {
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

    /// <summary>下一局：所处局下标 + 1 夹到末局，目标为该局 <c>startTick</c>。</summary>
    private void OnNextRoundPressed()
    {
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

    /// <summary>点局列表第 n 行：静默重放到该局起点并开始播放。</summary>
    /// <param name="index">局下标 0 基。</param>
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

    /// <summary>开始拖动进度条：拖动期间 <see cref="_Process"/> 不推进也不刷新牌桌。</summary>
    private void OnProgressDragStarted()
    {
        _dragging = true;
    }

    /// <summary>拖动中只改状态行预览（<c>跳至第 {t} 帧</c>），不重放、不推进时钟。</summary>
    /// <param name="value">滑块当前取值。</param>
    private void OnProgressValueChanged(double value)
    {
        if (!_dragging || _suppressProgressEvent || _rejected || _view is null)
        {
            return;
        }

        int frame = ClampFrame((int)Math.Round(value));
        _view.SetStatusLine($"跳至第 {frame} 帧");
        _router.BeginFrame();
        _table.Render(_view.Build(), _router, OnTableTileClicked, OnTableActionClicked);
    }

    /// <summary>松手：静默重放到拖动落点；暂停中保持暂停。</summary>
    /// <param name="valueChanged">本次拖动是否改变过取值。</param>
    private void OnProgressDragEnded(bool valueChanged)
    {
        _dragging = false;
        if (!valueChanged)
        {
            return;
        }

        SilentSeek((int)Math.Round(_progress.Value));
    }

    /// <summary>退出按钮：从本地回放选择器进入时返回选择器，命令行 <c>--replay</c> 时结束进程（退出码 0）。</summary>
    private void OnExitPressed()
    {
        if (Startup.ReplayFromPicker)
        {
            Startup.ReplayFromPicker = false;
            GetTree().ChangeSceneToFile(Startup.LocalReplayPickerScenePath);
            return;
        }

        GetTree().Quit();
    }

    /// <summary>
    /// 拒播落法：状态行给文案，牌桌与控制条置灰，除 <c>Exit</c> 外全部禁用；不退出进程。
    /// </summary>
    /// <param name="kind">拒播分类。</param>
    /// <param name="message">已映射的文案。</param>
    private void ShowRejection(ReplayRejectionKind kind, string message)
    {
        _rejected = true;
        _statusLine.Text = message;
        _warning.Visible = false;
        _table.Modulate = DimmedColor;
        _controls.Modulate = DimmedColor;

        _playPause.Disabled = true;
        _speed.Disabled = true;
        _back5.Disabled = true;
        _forward5.Disabled = true;
        _prevRound.Disabled = true;
        _nextRound.Disabled = true;
        _progress.Editable = false;
        _progress.SetValueNoSignal(0);
        foreach (Button button in _roundButtons)
        {
            button.Disabled = true;
            button.ButtonPressed = false;
        }

        GD.Print($"REPLAY REJECTED kind={kind} message={message}");
    }

    /// <summary>未完成收尾时显示 <c>未完成回放：仅播放到第 {n} 局</c>；<c>n</c> 取最后一个已结束局。</summary>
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

    /// <summary>可播放范围内最后一个 <c>RoundEnded</c> 所属局号；一个都没有时为 0。</summary>
    /// <returns>局号 1–8，或 0。</returns>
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

    /// <summary>按 <see cref="ReplayRejectedException.Kind"/> 映射 T-3 §6 的五条文案。</summary>
    /// <param name="exception">打开期拒播异常。</param>
    /// <returns>显示文案。</returns>
    private string RejectionText(ReplayRejectedException exception) => exception.Kind switch
    {
        ReplayRejectionKind.Unreadable => "无法读取回放文件：" + _path,
        ReplayRejectionKind.Format => Prefixed("回放文件损坏或格式不支持：", exception.Detail),
        ReplayRejectionKind.ProtocolVersion => VersionMismatchText("协议版本不匹配", exception.Detail),
        ReplayRejectionKind.RulesVersion => VersionMismatchText("规则版本不匹配", exception.Detail),
        ReplayRejectionKind.ContentHash => Prefixed("内容不一致：", exception.Detail),
        _ => exception.Detail,
    };

    /// <summary>保证文案带规定前缀：读取器明细已含同前缀时原样返回，否则补前缀。</summary>
    /// <param name="prefix">规定前缀。</param>
    /// <param name="detail">读取器明细。</param>
    /// <returns>带前缀的文案。</returns>
    private static string Prefixed(string prefix, string detail) =>
        detail.StartsWith(prefix, StringComparison.Ordinal) ? detail : prefix + detail;

    /// <summary>
    /// 版本文案取读取器消息里统一的 <c>expected=</c>/<c>actual=</c> 定位项，拼成
    /// <c>需要 {n}，文件 {m}</c>；定位项缺失时退回完整明细，不吞掉原因。
    /// </summary>
    /// <param name="label">文案前缀。</param>
    /// <param name="detail">读取器给出的明细。</param>
    /// <returns>版本不匹配文案。</returns>
    private static string VersionMismatchText(string label, string detail)
    {
        if (TryReadDecimal(detail, "expected=", out string expected)
            && TryReadDecimal(detail, "actual=", out string actual))
        {
            return label + "：需要 " + expected + "，文件 " + actual;
        }

        return label + "：" + detail;
    }

    /// <summary>在文本中取 <paramref name="key"/> 之后连续的一段十进制数字。</summary>
    /// <param name="text">被检索的文本。</param>
    /// <param name="key">定位键，含等号。</param>
    /// <param name="value">取到的数字串；失败时为空串。</param>
    /// <returns>取到至少一位数字时为 true。</returns>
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

    /// <summary>倍速显示文案：<c>0.5x</c>、<c>1x</c> … <c>8x</c>。</summary>
    /// <param name="speed">倍速。</param>
    /// <returns>选项文案。</returns>
    private static string FormatSpeed(double speed) =>
        speed.ToString("0.#", CultureInfo.InvariantCulture) + "x";

    private static string FormatSigned(int value) =>
        value >= 0 ? "+" + value.ToString(CultureInfo.InvariantCulture) : value.ToString(CultureInfo.InvariantCulture);

    /// <summary>牌桌手牌点击回调：回放只读，点击无后果。</summary>
    /// <param name="tile">被点击的手牌。</param>
    private static void OnTableTileClicked(HandTileView tile)
    {
    }

    /// <summary>牌桌动作回调：回放不给可用动作，点击无后果。</summary>
    /// <param name="verb">被点击的动作。</param>
    private static void OnTableActionClicked(CommandVerb verb)
    {
    }
}
