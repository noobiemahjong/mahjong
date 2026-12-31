using System;
using System.Collections.Generic;
using System.IO;
using Godot;
using Mahjong.Client.Audio;
using Mahjong.Client.Input;
using Mahjong.Client.Settings;
using Mahjong.Client.View;
using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Settings;

namespace Mahjong.Client;

/// <summary>
/// 抢杠流程预览场景：基于真实 <c>Table.tscn</c> 还原「己方独听 7筒，上家碰了 7筒并手持第 4 张」局面，
/// 按键 1 或点击按钮触发「先亮出补杠 7筒并播杠特效/语音 → 再弹『抢杠 / 过』按钮 → 点『抢杠』播猩红雷霆截杀与抢杠语音」。
/// </summary>
public partial class RobbingKongTest : Control
{
    private const byte ViewerSeat = 0;
    private const byte KongSeat = 3; // 上家
    private const double SkillPauseSeconds = 1.15;
    private const ushort SevenDotTypeId = 15; // 7筒

    private readonly MousePointerSource _mouse = new();
    private readonly TouchPointerSource _touch = new();
    private readonly ClickRouter _clickRouter = new();
    private readonly ushort?[] _lastDrawnTileIds = new ushort?[GameState.PlayerCount];
    private readonly bool[] _hasDrawnTile = new bool[GameState.PlayerCount];

    private Table _table = null!;
    private ContentCatalog? _content;
    private TableCatalog? _tables;
    private TenpaiHintBuilder? _tenpaiBuilder;
    private GameState _state = new();
    private Tile _fourthSevenDot;
    private int _fourthSevenDotSlot = -1;
    private (byte Seat, Tile Tile)? _pendingSupplementKong;
    private ushort? _lastDiscardedCardId;
    private Phase _phase = Phase.Waiting;
    private double _pauseRemaining;
    private string _selfVoiceGender = ClientSettingsData.FemaleVoice;
    private string _statusText = "就绪：按 1 或点击按钮触发上家补杠 7筒";

    private Label? _statusLabel;
    private Button? _voiceToggleButton;

    private enum Phase : byte
    {
        Waiting = 0,
        KongAnnouncing = 1,
        RobbingPrompt = 2,
        Robbed = 3,
        Passed = 4,
    }

    public override void _Ready()
    {
        UiFont.Apply(this);
        _table = GetNode<Table>("Table");
        _clickRouter.EmptyClicked += () => { };

        AudioManager.Instance?.PlayBgm(BgmKind.Room);

        try
        {
            string contentDirectory = ClientContentPaths.Resolve();
            _content = ContentCatalog.Load(contentDirectory);
            _tables = TableCatalog.Load(Path.Combine(contentDirectory, "tables"));
            _tenpaiBuilder = new TenpaiHintBuilder(new WinChecker(_tables));
        }
        catch (Exception exception)
        {
            GD.PrintErr($"robbing kong test content load failed: {exception.GetType().Name}: {exception.Message}");
            GetTree().Quit(1);
            return;
        }

        BuildControlPanel();
        ResetScenario();
        GD.Print("ROBBING KONG TEST READY (keys 1-3)");
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        _mouse.Push(@event);
        _touch.Push(@event);

        if (@event is not InputEventKey { Pressed: true, Echo: false } key)
        {
            return;
        }

        switch (key.Keycode)
        {
            case Key.Key1:
            case Key.Kp1:
                TriggerSupplementKong();
                break;
            case Key.Key2:
            case Key.Kp2:
                ToggleVoiceGender();
                break;
            case Key.Key3:
            case Key.Kp3:
                ResetScenario();
                break;
        }
    }

    public override void _Process(double delta)
    {
        if (_content is null)
        {
            return;
        }

        if (_phase == Phase.KongAnnouncing)
        {
            _pauseRemaining = Math.Max(0.0, _pauseRemaining - delta);
            if (_pauseRemaining <= 0.0)
            {
                _phase = Phase.RobbingPrompt;
                _statusText = "抢杠窗口已开：点击牌桌右下角「抢杠」或「过」";
                UpdateStatusLabel();
            }
        }

        RenderCurrentState();

        while (_mouse.TryRead(out PointerEvent mouseEvent))
        {
            _clickRouter.Feed(mouseEvent);
        }

        while (_touch.TryRead(out PointerEvent touchEvent))
        {
            _clickRouter.Feed(touchEvent);
        }
    }

    private void ResetScenario()
    {
        if (_content is null)
        {
            return;
        }

        _table.ResetAnimations();
        _pendingSupplementKong = null;
        _pauseRemaining = 0.0;
        Array.Clear(_lastDrawnTileIds);
        Array.Clear(_hasDrawnTile);

        _state = new GameState { RoundNo = 1, CurrentSeat = KongSeat };
        var usedIds = new HashSet<ushort>();
        Tile Take(ushort cardId)
        {
            if (!usedIds.Add(cardId))
            {
                throw new InvalidOperationException($"Duplicate tile id {cardId} in RobbingKongTest.");
            }

            return new Tile(cardId, _content.GetTileType((ushort)((cardId - 1) / 4)));
        }

        _state.Players[0].IsBanker = true;

        // 0 座（你）：13 张，独听 7筒（123万 + 456万 + 123条 + 68筒 + 99筒）
        ushort[] selfHandIds =
        [
            1, 5, 9,       // 1万 2万 3万
            13, 17, 21,    // 4万 5万 6万
            73, 77, 81,    // 1条 2条 3条
            57, 65,        // 6筒 8筒（卡 7筒）
            69, 70,        // 9筒 9筒
        ];
        foreach (ushort id in selfHandIds)
        {
            _state.Players[0].Hand.Append(Take(id));
        }

        // 3 座（上家）：碰了 7筒（来自对家 2 座），手握 10 张杂牌 + 第 4 张 7筒（64）
        _state.Players[KongSeat].Hand.Append(Take(61));
        _state.Players[KongSeat].Hand.Append(Take(62));
        _state.Players[2].Discards.Append(Take(63));
        _state.Players[KongSeat].Melds.Clear();
        _state.DeclareMeld(KongSeat, MeldKind.Pong, [0, 1], targetSeat: 2, targetDiscardSlot: 0);

        ushort[] kongHandIds = [2, 6, 10, 14, 18, 22, 26, 30, 34, 38];
        foreach (ushort id in kongHandIds)
        {
            _state.Players[KongSeat].Hand.Append(Take(id));
        }

        _fourthSevenDot = Take(64);
        _fourthSevenDotSlot = _state.Players[KongSeat].Hand.Count;
        _state.Players[KongSeat].Hand.Append(_fourthSevenDot);
        _lastDrawnTileIds[KongSeat] = _fourthSevenDot.Id;
        _hasDrawnTile[KongSeat] = true;

        // 1 座（下家）与 2 座（对家）：各 13 张普通暗牌
        ushort[] rightHandIds = [3, 7, 11, 15, 19, 23, 27, 31, 35, 39, 43, 47, 51];
        foreach (ushort id in rightHandIds)
        {
            _state.Players[1].Hand.Append(Take(id));
        }

        ushort[] acrossHandIds = [4, 8, 12, 16, 20, 24, 28, 32, 36, 40, 44, 48, 52];
        foreach (ushort id in acrossHandIds)
        {
            _state.Players[2].Hand.Append(Take(id));
        }

        // 弃牌区：对家最新打出 7条（复刻你刚遇到的画面）
        _state.Players[0].Discards.Append(Take(109));
        _state.Players[1].Discards.Append(Take(113));
        _state.Players[2].Discards.Append(Take(117));
        Tile sevenBamboo = Take(97); // 7条
        _state.Players[2].Discards.Append(sevenBamboo);
        _lastDiscardedCardId = sevenBamboo.Id;
        _state.Players[KongSeat].Discards.Append(Take(121));

        // 补齐牌墙（剩余 36 张未用物理牌）
        for (ushort id = 1; id <= 136 && _state.Wall.Count < 36; id++)
        {
            if (!usedIds.Contains(id))
            {
                _state.Wall.Append(Take(id));
            }
        }

        _phase = Phase.Waiting;
        _statusText = "就绪：你听 7筒，按 1 或点击按钮触发上家补杠 7筒";
        UpdateStatusLabel();
        RenderCurrentState();
    }

    private void TriggerSupplementKong()
    {
        if (_phase != Phase.Waiting)
        {
            ResetScenario();
        }

        _lastDrawnTileIds[KongSeat] = null;
        _hasDrawnTile[KongSeat] = false;
        _pendingSupplementKong = (KongSeat, _fourthSevenDot);
        _phase = Phase.KongAnnouncing;
        _pauseRemaining = SkillPauseSeconds;

        // 1. 先播上家「杠」特效与语音，副露上立刻显示第 4 张 7筒（高亮）
        _table.PlaySkillFx(KongSeat, SkillFxKind.Kong, "male");
        _statusText = "步骤 1/2：上家补杠 7筒已亮牌，等待杠演出结束弹出「抢杠」";
        UpdateStatusLabel();
        RenderCurrentState();
    }

    private void OnActionClicked(CommandVerb verb)
    {
        if (_phase != Phase.RobbingPrompt)
        {
            return;
        }

        if (verb == CommandVerb.Win)
        {
            _pendingSupplementKong = null;
            Tile moved = _state.Players[KongSeat].Hand.RemoveAt(_fourthSevenDotSlot);
            _state.Players[ViewerSeat].Hand.Append(moved);
            _lastDrawnTileIds[ViewerSeat] = moved.Id;
            _hasDrawnTile[ViewerSeat] = true;
            _phase = Phase.Robbed;

            // 播「抢杠」猩红雷霆截杀特效 + 新生成的 RobKong.mp3
            _table.PlaySkillFx(ViewerSeat, SkillFxKind.RobKong, _selfVoiceGender);
            _statusText = $"已抢杠胡 7筒！（语音：{_selfVoiceGender} RobKong.mp3）按 3 重置";
            UpdateStatusLabel();
            RenderCurrentState();
            return;
        }

        if (verb == CommandVerb.Pass)
        {
            // 无人抢杠：正式落地补杠并从墙尾补摸 1 张（不重复播杠特效/语音）
            _pendingSupplementKong = null;
            new KongSkill().CommitSupplementAt(_state, _state.Players[KongSeat], _fourthSevenDotSlot);
            Tile drawn = _state.Players[KongSeat].Hand[_state.Players[KongSeat].Hand.Count - 1];
            _lastDrawnTileIds[KongSeat] = drawn.IsUnknown ? null : drawn.Id;
            _hasDrawnTile[KongSeat] = true;
            _phase = Phase.Passed;

            _statusText = "已点「过」：上家正式补杠并补摸 1 张（未重复播杠动画）。按 3 重置";
            UpdateStatusLabel();
            RenderCurrentState();
        }
    }

    private void ToggleVoiceGender()
    {
        _selfVoiceGender = _selfVoiceGender == ClientSettingsData.FemaleVoice
            ? ClientSettingsData.MaleVoice
            : ClientSettingsData.FemaleVoice;
        UpdateVoiceButtonText();
        _statusText = $"已切换抢杠语音为：{(_selfVoiceGender == ClientSettingsData.FemaleVoice ? "女声" : "男声")}（RobKong.mp3）";
        UpdateStatusLabel();
    }

    private void RenderCurrentState()
    {
        if (_content is null)
        {
            return;
        }

        bool isRobbingPrompt = _phase == Phase.RobbingPrompt;
        IReadOnlyList<CommandVerb> enabledActions = isRobbingPrompt
            ? [CommandVerb.Win, CommandVerb.Pass]
            : Array.Empty<CommandVerb>();

        string[] playerNames = ["你", "下家", "对家", "上家"];
        ushort[] avatarIds = [1, 2, 3, 4];

        TableViewState view = TableViewProjection.Project(
            _state,
            _ => SeatState.Online,
            _content,
            ViewerSeat,
            selectedTileId: null,
            statusLine: _statusText,
            enabledActions: enabledActions,
            avatarIds: avatarIds,
            playerNames: playerNames,
            horseTiles: null,
            lastDiscardTileId: _lastDiscardedCardId,
            countdownSeconds: isRobbingPrompt ? 15 : -1,
            spectatorModeLabel: null,
            revealedBySeat: null,
            lastDrawnBySeat: _lastDrawnTileIds,
            hasDrawnBySeat: _hasDrawnTile,
            tenpaiBuilder: _tenpaiBuilder,
            tenpaiInRound: _phase is Phase.Waiting or Phase.KongAnnouncing or Phase.RobbingPrompt,
            isBotBySeat: [false, true, true, true],
            isRobbingKongPrompt: isRobbingPrompt,
            pendingSupplementKong: _pendingSupplementKong);

        _clickRouter.BeginFrame();
        _table.Render(view, _clickRouter, _ => { }, OnActionClicked);
    }

    private void BuildControlPanel()
    {
        var panel = new PanelContainer
        {
            Name = "RobbingKongTestPanel",
            Position = new Vector2(18f, 18f),
            ZIndex = 50,
            MouseFilter = MouseFilterEnum.Stop,
        };

        var style = new StyleBoxFlat
        {
            BgColor = new Color(0.05f, 0.08f, 0.07f, 0.86f),
            BorderColor = new Color(0.84f, 0.67f, 0.34f, 0.88f),
            BorderWidthLeft = 1,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = 8,
            CornerRadiusTopRight = 8,
            CornerRadiusBottomLeft = 8,
            CornerRadiusBottomRight = 8,
            ContentMarginLeft = 12,
            ContentMarginTop = 10,
            ContentMarginRight = 12,
            ContentMarginBottom = 10,
        };
        panel.AddThemeStyleboxOverride("panel", style);
        AddChild(panel);

        var vbox = new VBoxContainer();
        vbox.AddThemeConstantOverride("separation", 6);
        panel.AddChild(vbox);

        var title = new Label
        {
            Text = "抢杠流程测试（1–3 快捷键）",
            Modulate = new Color(0.98f, 0.89f, 0.64f, 1f),
        };
        title.AddThemeFontSizeOverride("font_size", 15);
        vbox.AddChild(title);

        AddButton(vbox, "[1] 触发上家补杠 7筒", TriggerSupplementKong);
        _voiceToggleButton = AddButton(vbox, "", ToggleVoiceGender);
        UpdateVoiceButtonText();
        AddButton(vbox, "[3] 重置局面", ResetScenario);

        _statusLabel = new Label
        {
            Text = _statusText,
            CustomMinimumSize = new Vector2(280f, 0f),
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            Modulate = new Color(0.84f, 0.90f, 0.86f, 0.95f),
        };
        _statusLabel.AddThemeFontSizeOverride("font_size", 13);
        vbox.AddChild(_statusLabel);

        UiFont.Apply(panel);
    }

    private static Button AddButton(VBoxContainer parent, string text, Action handler)
    {
        var button = new Button
        {
            Text = text,
            Alignment = HorizontalAlignment.Left,
            CustomMinimumSize = new Vector2(260f, 32f),
            FocusMode = FocusModeEnum.None,
        };
        button.AddThemeFontSizeOverride("font_size", 14);
        button.Pressed += handler;
        parent.AddChild(button);
        return button;
    }

    private void UpdateVoiceButtonText()
    {
        if (_voiceToggleButton is not null)
        {
            string label = _selfVoiceGender == ClientSettingsData.FemaleVoice ? "女声" : "男声";
            _voiceToggleButton.Text = $"[2] 切换抢杠语音：当前 {label}";
        }
    }

    private void UpdateStatusLabel()
    {
        if (_statusLabel is not null)
        {
            _statusLabel.Text = _statusText;
        }
    }
}
