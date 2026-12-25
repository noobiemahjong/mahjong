using Godot;
using Mahjong.Client.Audio;
using Mahjong.Client.View;
using Mahjong.Core.Content;
using Mahjong.Core.Rules;

namespace Mahjong.Client.UI;

/// <summary>
/// 广东麻将可配置玩法选择器（D29）：单机开始弹窗与局域网创建房间面板共用。
/// 采用凹槽分段单选条（Recessed Segmented Radio Control），与底部 3D 动作按钮明确区分层次。
/// 纯 C# 动态构建、AOT 安全。
/// </summary>
public sealed partial class MatchRulesSelector : VBoxContainer
{
    private static readonly int[] HorsePresets = [0, 2, 4, 6, 8];
    private static readonly byte[] RoundPresets = [4, 8, 16];

    private static readonly Color RowLabelColor = new(0.114f, 0.275f, 0.216f, 1f);
    private static readonly Color SummaryColor = new(0.067f, 0.420f, 0.294f, 1f);
    private static readonly Color TrackFill = new(0.922f, 0.957f, 0.941f, 1f);
    private static readonly Color TrackBorder = new(0.812f, 0.890f, 0.855f, 1f);
    private static readonly Color SelectedFill = new(0.106f, 0.478f, 0.345f, 1f);
    private static readonly Color SelectedBorder = new(0.067f, 0.369f, 0.259f, 1f);
    private static readonly Color SelectedHoverFill = new(0.125f, 0.525f, 0.380f, 1f);
    private static readonly Color UnselectedText = new(0.180f, 0.345f, 0.286f, 1f);
    private static readonly Color UnselectedHoverFill = new(0.855f, 0.929f, 0.898f, 1f);
    private static readonly Color UnselectedHoverBorder = new(0.620f, 0.796f, 0.725f, 1f);
    private static readonly Color UnselectedPressedFill = new(0.792f, 0.898f, 0.855f, 1f);
    private static readonly Color SummaryCardFill = new(0.949f, 0.976f, 0.965f, 1f);
    private static readonly Color SummaryCardBorder = new(0.831f, 0.902f, 0.871f, 1f);

    private readonly List<Button> _jokerButtons = [];
    private readonly List<Button> _poolButtons = [];
    private readonly List<Button> _roundButtons = [];
    private readonly List<Button> _horseButtons = [];

    private StyleBoxFlat _trackStyle = null!;
    private StyleBoxFlat _selectedNormal = null!;
    private StyleBoxFlat _selectedHover = null!;
    private StyleBoxFlat _unselectedNormal = null!;
    private StyleBoxFlat _unselectedHover = null!;
    private StyleBoxFlat _unselectedPressed = null!;
    private StyleBoxEmpty _emptyFocus = null!;
    private ImageTexture _selectedDotIcon = null!;

    private Label _summaryLabel = null!;
    private MatchRules _value = MatchRules.Default;

    /// <summary>当前选择的玩法规则；赋值时同步刷新按钮选中态与摘要文案。</summary>
    public MatchRules Value
    {
        get => _value;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            value.Validate();
            _value = value;
            if (_summaryLabel is not null)
            {
                RefreshUi();
            }
        }
    }

    /// <summary>任一玩法选项变更时触发。</summary>
    public event Action<MatchRules>? RulesChanged;

    public override void _Ready()
    {
        AddThemeConstantOverride("separation", 10);
        InitStyles();

        BuildJokerRow();
        BuildPoolRow();
        BuildRoundRow();
        BuildHorseRow();

        var summaryCard = new PanelContainer();
        summaryCard.AddThemeStyleboxOverride("panel", MakeBox(SummaryCardFill, SummaryCardBorder, 1, 8, 12, 7));

        _summaryLabel = new Label
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        _summaryLabel.AddThemeFontSizeOverride("font_size", 15);
        _summaryLabel.AddThemeColorOverride("font_color", SummaryColor);
        summaryCard.AddChild(_summaryLabel);
        AddChild(summaryCard);

        UiFont.Apply(this);
        RefreshUi();
    }

    private void InitStyles()
    {
        _trackStyle = MakeBox(TrackFill, TrackBorder, 1, 10, 4, 4);
        _selectedNormal = MakeBox(SelectedFill, SelectedBorder, 1, 7, 10, 4);
        _selectedHover = MakeBox(SelectedHoverFill, SelectedBorder, 1, 7, 10, 4);
        _unselectedNormal = MakeBox(Colors.Transparent, Colors.Transparent, 0, 7, 10, 4);
        _unselectedHover = MakeBox(UnselectedHoverFill, UnselectedHoverBorder, 1, 7, 10, 4);
        _unselectedPressed = MakeBox(UnselectedPressedFill, UnselectedHoverBorder, 1, 7, 10, 4);
        _emptyFocus = new StyleBoxEmpty();
        _selectedDotIcon = CreateDotIcon(10, new Color(1.0f, 0.93f, 0.68f, 1f));
    }

    private void BuildJokerRow()
    {
        HBoxContainer track = CreateRow("鬼牌");
        AddOptionButton(track, _jokerButtons, "红中鬼", () =>
            UpdateValue(_value with { Joker = new JokerRule(JokerMode.FixedType, MatchRules.RedDragonType) }));
        AddOptionButton(track, _jokerButtons, "白板鬼", () =>
            UpdateValue(_value with { Joker = new JokerRule(JokerMode.FixedType, MatchRules.WhiteDragonType) }));
        AddOptionButton(track, _jokerButtons, "翻鬼", () =>
            UpdateValue(_value with { Joker = new JokerRule(JokerMode.FlipIndicator, null) }));
        AddOptionButton(track, _jokerButtons, "无鬼", () =>
            UpdateValue(_value with { Joker = new JokerRule(JokerMode.None, null) }));
    }

    private void BuildPoolRow()
    {
        HBoxContainer track = CreateRow("牌池");
        AddOptionButton(track, _poolButtons, "136张（常规）", () =>
            UpdateValue(_value with { TilePool = TilePoolMode.Standard136 }));
        AddOptionButton(track, _poolButtons, "108张（无风箭）", () =>
            UpdateValue(_value with { TilePool = TilePoolMode.NoHonors108 }));
    }

    private void BuildRoundRow()
    {
        HBoxContainer track = CreateRow("局数");
        foreach (byte rounds in RoundPresets)
        {
            byte captured = rounds;
            AddOptionButton(track, _roundButtons, $"{rounds}局", () =>
                UpdateValue(_value with { TotalRounds = captured }));
        }
    }

    private void BuildHorseRow()
    {
        HBoxContainer track = CreateRow("买马");
        foreach (int horses in HorsePresets)
        {
            int captured = horses;
            AddOptionButton(track, _horseButtons, $"{horses}马", () =>
                UpdateValue(_value with { HorseCount = captured }));
        }
    }

    private HBoxContainer CreateRow(string labelText)
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 10);

        var label = new Label
        {
            Text = labelText,
            CustomMinimumSize = new Vector2(56, 0),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        label.AddThemeFontSizeOverride("font_size", 17);
        label.AddThemeColorOverride("font_color", RowLabelColor);
        row.AddChild(label);

        var trackPanel = new PanelContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        trackPanel.AddThemeStyleboxOverride("panel", _trackStyle);
        row.AddChild(trackPanel);

        var trackRow = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        trackRow.AddThemeConstantOverride("separation", 4);
        trackPanel.AddChild(trackRow);

        AddChild(row);
        return trackRow;
    }

    private void AddOptionButton(HBoxContainer trackRow, List<Button> group, string text, Action onClick)
    {
        var button = new Button
        {
            Text = text,
            FocusMode = FocusModeEnum.None,
            MouseDefaultCursorShape = CursorShape.PointingHand,
            CustomMinimumSize = new Vector2(0, 34),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        button.AddThemeFontSizeOverride("font_size", 15);
        button.AddThemeConstantOverride("h_separation", 6);
        button.AddThemeStyleboxOverride("focus", _emptyFocus);
        button.Pressed += () =>
        {
            AudioManager.Instance?.PlaySfx(SfxKind.Button);
            onClick();
        };
        trackRow.AddChild(button);
        group.Add(button);
    }

    private void UpdateValue(MatchRules next)
    {
        if (next == _value)
        {
            return;
        }

        _value = next;
        RefreshUi();
        RulesChanged?.Invoke(_value);
    }

    private void RefreshUi()
    {
        int jokerIndex = _value.Joker.Mode switch
        {
            JokerMode.FixedType when _value.Joker.Type?.Id == MatchRules.RedDragonTypeId => 0,
            JokerMode.FixedType when _value.Joker.Type?.Id == MatchRules.WhiteDragonTypeId => 1,
            JokerMode.FlipIndicator => 2,
            _ => 3,
        };
        ApplySelection(_jokerButtons, jokerIndex);
        ApplySelection(_poolButtons, _value.TilePool == TilePoolMode.Standard136 ? 0 : 1);

        int roundIndex = Array.IndexOf(RoundPresets, _value.TotalRounds);
        ApplySelection(_roundButtons, roundIndex < 0 ? 1 : roundIndex);

        int horseIndex = Array.IndexOf(HorsePresets, _value.HorseCount);
        ApplySelection(_horseButtons, horseIndex < 0 ? 2 : horseIndex);

        string note = _value.TilePool == TilePoolMode.NoHonors108 && _value.Joker.Mode == JokerMode.FixedType
            ? "（已加回 4 张鬼牌）"
            : string.Empty;
        _summaryLabel.Text = "当前玩法：" + _value.FormatSummary() + note;
    }

    private void ApplySelection(List<Button> buttons, int selectedIndex)
    {
        for (int index = 0; index < buttons.Count; index++)
        {
            Button button = buttons[index];
            bool selected = index == selectedIndex;
            button.ThemeTypeVariation = string.Empty;
            button.Icon = selected ? _selectedDotIcon : null;
            button.AddThemeStyleboxOverride("normal", selected ? _selectedNormal : _unselectedNormal);
            button.AddThemeStyleboxOverride("hover", selected ? _selectedHover : _unselectedHover);
            button.AddThemeStyleboxOverride("pressed", selected ? _selectedNormal : _unselectedPressed);
            button.AddThemeStyleboxOverride("focus", _emptyFocus);
            Color textColor = selected ? Colors.White : UnselectedText;
            button.AddThemeColorOverride("font_color", textColor);
            button.AddThemeColorOverride("font_hover_color", textColor);
            button.AddThemeColorOverride("font_pressed_color", textColor);
            button.AddThemeColorOverride("font_focus_color", textColor);
        }
    }

    private static StyleBoxFlat MakeBox(Color bg, Color border, int borderWidth, int radius, int padX, int padY) =>
        new()
        {
            BgColor = bg,
            BorderColor = border,
            BorderWidthLeft = borderWidth,
            BorderWidthTop = borderWidth,
            BorderWidthRight = borderWidth,
            BorderWidthBottom = borderWidth,
            CornerRadiusTopLeft = radius,
            CornerRadiusTopRight = radius,
            CornerRadiusBottomRight = radius,
            CornerRadiusBottomLeft = radius,
            ContentMarginLeft = padX,
            ContentMarginTop = padY,
            ContentMarginRight = padX,
            ContentMarginBottom = padY,
        };

    private static ImageTexture CreateDotIcon(int size, Color color)
    {
        Image image = Image.CreateEmpty(size, size, false, Image.Format.Rgba8);
        float center = (size - 1) * 0.5f;
        float radius = (size * 0.5f) - 1.0f;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = x - center;
                float dy = y - center;
                float dist = MathF.Sqrt((dx * dx) + (dy * dy));
                float alpha = Math.Clamp(radius - dist + 0.5f, 0f, 1f);
                if (alpha > 0f)
                {
                    image.SetPixel(x, y, new Color(color.R, color.G, color.B, color.A * alpha));
                }
            }
        }

        return ImageTexture.CreateFromImage(image);
    }
}
