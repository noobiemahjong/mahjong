using Godot;
using Mahjong.Client.Audio;
using Mahjong.Client.View;
using Mahjong.Core.Content;
using Mahjong.Core.Rules;

namespace Mahjong.Client.UI;

/// <summary>
/// 广东麻将可配置玩法选择器（D29）：单机开始弹窗与局域网创建房间面板共用。
/// 纯 C# 动态构建、AOT 安全，复用工程主题按钮样式。
/// </summary>
public sealed partial class MatchRulesSelector : VBoxContainer
{
    private static readonly int[] HorsePresets = [0, 2, 4, 6, 8];
    private static readonly byte[] RoundPresets = [4, 8, 16];

    private readonly List<Button> _jokerButtons = [];
    private readonly List<Button> _poolButtons = [];
    private readonly List<Button> _roundButtons = [];
    private readonly List<Button> _horseButtons = [];

    private Label _summaryLabel = null!;
    private MatchRules _value = MatchRules.Default;

    private static readonly Color SummaryColor = new(0.067f, 0.420f, 0.294f, 1f);
    private static readonly Color RowLabelColor = new(0.094f, 0.220f, 0.173f, 1f);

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
        AddThemeConstantOverride("separation", 8);

        BuildJokerRow();
        BuildPoolRow();
        BuildRoundRow();
        BuildHorseRow();

        _summaryLabel = new Label
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        _summaryLabel.AddThemeFontSizeOverride("font_size", 16);
        _summaryLabel.AddThemeColorOverride("font_color", SummaryColor);
        AddChild(_summaryLabel);

        UiFont.Apply(this);
        RefreshUi();
    }

    private void BuildJokerRow()
    {
        HBoxContainer row = CreateRow("鬼牌");
        AddOptionButton(row, _jokerButtons, "红中鬼", () =>
            UpdateValue(_value with { Joker = new JokerRule(JokerMode.FixedType, MatchRules.RedDragonType) }));
        AddOptionButton(row, _jokerButtons, "白板鬼", () =>
            UpdateValue(_value with { Joker = new JokerRule(JokerMode.FixedType, MatchRules.WhiteDragonType) }));
        AddOptionButton(row, _jokerButtons, "翻鬼", () =>
            UpdateValue(_value with { Joker = new JokerRule(JokerMode.FlipIndicator, null) }));
        AddOptionButton(row, _jokerButtons, "无鬼", () =>
            UpdateValue(_value with { Joker = new JokerRule(JokerMode.None, null) }));
    }

    private void BuildPoolRow()
    {
        HBoxContainer row = CreateRow("牌池");
        AddOptionButton(row, _poolButtons, "136张（常规）", () =>
            UpdateValue(_value with { TilePool = TilePoolMode.Standard136 }));
        AddOptionButton(row, _poolButtons, "108张（无风箭）", () =>
            UpdateValue(_value with { TilePool = TilePoolMode.NoHonors108 }));
    }

    private void BuildRoundRow()
    {
        HBoxContainer row = CreateRow("局数");
        foreach (byte rounds in RoundPresets)
        {
            byte captured = rounds;
            AddOptionButton(row, _roundButtons, $"{rounds}局", () =>
                UpdateValue(_value with { TotalRounds = captured }));
        }
    }

    private void BuildHorseRow()
    {
        HBoxContainer row = CreateRow("买马");
        foreach (int horses in HorsePresets)
        {
            int captured = horses;
            AddOptionButton(row, _horseButtons, $"{horses}马", () =>
                UpdateValue(_value with { HorseCount = captured }));
        }
    }

    private HBoxContainer CreateRow(string labelText)
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 8);

        var label = new Label
        {
            Text = labelText,
            CustomMinimumSize = new Vector2(52, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        label.AddThemeFontSizeOverride("font_size", 17);
        label.AddThemeColorOverride("font_color", RowLabelColor);
        row.AddChild(label);

        AddChild(row);
        return row;
    }

    private static void AddOptionButton(HBoxContainer row, List<Button> group, string text, Action onClick)
    {
        var button = new Button
        {
            Text = text,
            FocusMode = FocusModeEnum.None,
            MouseDefaultCursorShape = CursorShape.PointingHand,
            CustomMinimumSize = new Vector2(0, 36),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        button.AddThemeFontSizeOverride("font_size", 15);
        button.Pressed += () =>
        {
            AudioManager.Instance?.PlaySfx(SfxKind.Button);
            onClick();
        };
        row.AddChild(button);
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

    private static void ApplySelection(List<Button> buttons, int selectedIndex)
    {
        for (int index = 0; index < buttons.Count; index++)
        {
            Button button = buttons[index];
            bool selected = index == selectedIndex;
            button.ThemeTypeVariation = selected ? "EmeraldButton" : "PearlButton";
            button.AddThemeColorOverride("font_color", selected ? Colors.White : RowLabelColor);
        }
    }
}
