using System;
using System.Collections.Generic;
using Godot;
using Mahjong.Client.View;
using Mahjong.Core.Content;
using Mahjong.Core.Rules;

namespace Mahjong.Client;

/// <summary>
/// 角色头像 UI 布局对比测试场景：
/// 并排对比现状与三种放大叠放方案（全内置渐变 / 分数骑底边 / 一体双段铭牌），
/// 并支持一键切换到 1256×708 四家牌桌实景模拟与手机小屏视感（快捷键 Tab / 1-4 / S / M）。
/// </summary>
public partial class AvatarLayoutTest : Control
{
    private enum Scheme : byte
    {
        Current = 0,
        OverlayGradient = 1,
        RidingScore = 2,
        UnifiedTwoTone = 3,
    }

    private readonly record struct SampleSpec(
        string Name,
        int Score,
        ushort AvatarId,
        bool IsBanker,
        bool IsBot,
        bool IsActiveTurn,
        string? StateText,
        bool IsOffline);

    private readonly record struct SchemeInfo(Scheme Id, string ShortLabel, string Title, string Summary);

    private static readonly Vector2 PlayfieldDesignSize = new(1256f, 708f);
    private static readonly TileType BackPlaceholderType = new(0, SuitType.Character, 1);

    private static readonly Color ActiveGold = new(1.0f, 0.88f, 0.34f, 1.0f);
    private static readonly Color NormalBorderGold = new(0.86f, 0.76f, 0.45f, 0.90f);
    private static readonly Color NormalNameColor = new(0.95f, 0.97f, 0.94f, 1.0f);
    private static readonly Color ActiveNameColor = new(1.0f, 0.94f, 0.62f, 1.0f);
    private static readonly Color ScorePositiveColor = new(1.0f, 0.90f, 0.48f, 1.0f);
    private static readonly Color ScoreNegativeColor = new(1.0f, 0.52f, 0.48f, 1.0f);
    private static readonly Color OutlineDark = new(0.03f, 0.08f, 0.06f, 0.95f);

    private static readonly SchemeInfo[] Schemes =
    [
        new(Scheme.Current, "现状", "现状对照（54×54）", "头像小、上窄下宽三段拼凑"),
        new(Scheme.OverlayGradient, "方案 A", "方案 A · 全内置渐变", "大头像铺满 + 底部渐变叠字"),
        new(Scheme.RidingScore, "方案 B", "方案 B · 分数骑底边", "露脸更多 + 分数胶囊跨边"),
        new(Scheme.UnifiedTwoTone, "方案 C", "方案 C · 一体双段卡", "零遮脸 + 统一金边双色铭牌"),
    ];

    private static readonly SampleSpec[] ComparisonSamples =
    [
        new("电脑2", 12, 2, IsBanker: true, IsBot: true, IsActiveTurn: false, StateText: null, IsOffline: false),
        new("芋头", -8, 1, IsBanker: false, IsBot: false, IsActiveTurn: true, StateText: null, IsOffline: false),
        new("超级无敌麻将王", 0, 3, IsBanker: false, IsBot: false, IsActiveTurn: false, StateText: "托", IsOffline: false),
        new("电脑1", 24, 4, IsBanker: false, IsBot: true, IsActiveTurn: false, StateText: null, IsOffline: true),
    ];

    private readonly TileTextureCatalog _textures = new();
    private Texture2D? _avatarBorderTex;
    private Texture2D? _nameBgTex;
    private Texture2D? _scoreBgTex;
    private Texture2D? _bankerTex;
    private Texture2D? _offlineTex;
    private GradientTexture2D? _scrimFullTex;
    private GradientTexture2D? _scrimCompactTex;
    private Shader? _flowingBorderShader;

    private readonly record struct PalettePreset(string Name, string BaseHex, string HighlightHex);

    private static readonly PalettePreset[] BorderPresets =
    [
        new("鎏金白芒", "#594521", "#FFFDF0"),
        new("玉翠流光", "#1B5740", "#5CFFD2"),
        new("琥珀暖金", "#4A3516", "#FFD24C"),
        new("青瓷冰蓝", "#1B4A5E", "#7CE8FF"),
        new("朱砂绯红", "#5C2222", "#FF9478"),
    ];

    private readonly List<ShaderMaterial> _activeBorderMaterials = [];
    private Color _borderBaseColor = new(0x1B / 255f, 0x57 / 255f, 0x40 / 255f, 0.88f);
    private Color _borderHighlightColor = new(0x5C / 255f, 0xFF / 255f, 0xD2 / 255f, 1.0f);
    private float _borderSpeed = 0.55f;
    private float _borderWidth = 3.2f;
    private float _borderTailLength = 0.38f;
    private bool _paletteOpen = true;

    private Control _contentHost = null!;
    private Control? _tableStage;
    private Control? _tableScaler;
    private Control? _phoneBezel;
    private Button _modeBtn = null!;
    private Button _sizeBtn = null!;
    private Button _mobileBtn = null!;
    private Button _paletteBtn = null!;
    private readonly Button[] _schemeBtns = new Button[4];
    private Label _statusLabel = null!;

    private PanelContainer _palettePanel = null!;
    private ColorPickerButton _basePicker = null!;
    private ColorPickerButton _highlightPicker = null!;
    private HSlider _speedSlider = null!;
    private HSlider _widthSlider = null!;
    private HSlider _tailSlider = null!;
    private Label _speedValLabel = null!;
    private Label _widthValLabel = null!;
    private Label _tailValLabel = null!;
    private Label _hexSummaryLabel = null!;
    private Button _copyBtn = null!;

    private bool _tableMode;
    private bool _largeSize = true;
    private bool _mobileScale;
    private Scheme _selectedScheme = Scheme.RidingScore;

    public override void _Ready()
    {
        LoadTextures();
        UiFont.Apply(this);

        var bg = new TextureRect
        {
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered,
            MouseFilter = MouseFilterEnum.Ignore,
            Texture = _textures.Get("art/ui/ui_game_room_bg.png"),
        };
        AddChild(bg);
        bg.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        var rootVBox = new VBoxContainer
        {
            MouseFilter = MouseFilterEnum.Pass,
        };
        rootVBox.AddThemeConstantOverride("separation", 0);
        AddChild(rootVBox);
        rootVBox.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        _contentHost = new Control
        {
            MouseFilter = MouseFilterEnum.Pass,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        rootVBox.AddChild(_contentHost);

        var barWrap = new MarginContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
        };
        barWrap.AddThemeConstantOverride("margin_left", 16);
        barWrap.AddThemeConstantOverride("margin_right", 16);
        barWrap.AddThemeConstantOverride("margin_top", 4);
        barWrap.AddThemeConstantOverride("margin_bottom", 10);
        rootVBox.AddChild(barWrap);

        var barCenter = new CenterContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
        };
        barWrap.AddChild(barCenter);

        var bar = BuildBottomControlBar();
        barCenter.AddChild(bar);

        _palettePanel = BuildPalettePanel();
        AddChild(_palettePanel);
        _palettePanel.AnchorLeft = 1f;
        _palettePanel.AnchorRight = 1f;
        _palettePanel.AnchorTop = 1f;
        _palettePanel.AnchorBottom = 1f;
        _palettePanel.GrowHorizontal = GrowDirection.Begin;
        _palettePanel.GrowVertical = GrowDirection.Begin;
        _palettePanel.OffsetRight = -16f;
        _palettePanel.OffsetBottom = -96f;
        _palettePanel.Visible = _paletteOpen;

        Resized += OnHostResized;
        RebuildContent();
        UpdateBarVisuals();
        SyncAllActiveBorderMaterials();

        UiFont.Apply(this);
        GD.Print("AVATAR LAYOUT TEST READY (Tab / 1-4 / S / M / C)");
    }

    public override void _ExitTree()
    {
        Resized -= OnHostResized;
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (@event is not InputEventKey { Pressed: true, Echo: false } key)
        {
            return;
        }

        switch (key.Keycode)
        {
            case Key.Tab:
                ToggleViewMode();
                break;
            case Key.Key1:
            case Key.Kp1:
                SelectScheme(Scheme.Current);
                break;
            case Key.Key2:
            case Key.Kp2:
                SelectScheme(Scheme.OverlayGradient);
                break;
            case Key.Key3:
            case Key.Kp3:
                SelectScheme(Scheme.RidingScore);
                break;
            case Key.Key4:
            case Key.Kp4:
                SelectScheme(Scheme.UnifiedTwoTone);
                break;
            case Key.S:
                ToggleSizePreset();
                break;
            case Key.M:
                ToggleMobileScale();
                break;
            case Key.C:
                TogglePalette();
                break;
        }
    }

    private void LoadTextures()
    {
        _avatarBorderTex = _textures.Get("art/ui/ui_avatar_border.png");
        _nameBgTex = _textures.Get("art/ui/ui_avatar_name_bg.png");
        _scoreBgTex = _textures.Get("art/ui/ui_score.png");
        _bankerTex = _textures.Get("art/ui/ui_blanker.png");
        _offlineTex = _textures.Get("art/ui/ui_offline_flag.png");

        _scrimFullTex = BuildGradientTexture(
            [0.0f, 0.45f, 1.0f],
            [
                new Color(0.02f, 0.08f, 0.06f, 0.0f),
                new Color(0.03f, 0.10f, 0.07f, 0.72f),
                new Color(0.02f, 0.08f, 0.06f, 0.94f),
            ]);

        _scrimCompactTex = BuildGradientTexture(
            [0.0f, 0.50f, 1.0f],
            [
                new Color(0.02f, 0.08f, 0.06f, 0.0f),
                new Color(0.03f, 0.10f, 0.07f, 0.65f),
                new Color(0.02f, 0.08f, 0.06f, 0.90f),
            ]);

        _flowingBorderShader = new Shader
        {
            Code = """
                shader_type canvas_item;

                uniform vec2 rect_size = vec2(96.0, 100.0);
                uniform float corner_radius = 12.0;
                uniform float border_width = 3.2;
                uniform float speed = 0.55;
                uniform float tail_length = 0.38;
                uniform vec4 base_color : source_color = vec4(0.1059, 0.3412, 0.2510, 0.88);
                uniform vec4 highlight_color : source_color = vec4(0.3608, 1.0, 0.8235, 1.0);

                float streak(float ph, float len) {
                    float head = 0.96;
                    float start = max(0.0, head - len);
                    return smoothstep(start, head, ph) * (1.0 - smoothstep(head, 1.0, ph));
                }

                void fragment() {
                    vec2 half_size = rect_size * 0.5;
                    vec2 p = (UV - 0.5) * rect_size;
                    float r = max(0.0, corner_radius - 0.75);
                    vec2 q = abs(p) - (half_size - vec2(0.75 + r));
                    float sdf = length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - r;

                    float outer = 1.0 - smoothstep(-0.75, 0.75, sdf);
                    float inner = smoothstep(-border_width - 0.75, -border_width + 0.75, sdf);
                    float ring = outer * inner;

                    float t = (atan(p.y, p.x) + 3.14159265) / 6.2831853;
                    float phase1 = fract(t - TIME * speed);
                    float phase2 = fract(phase1 + 0.5);
                    float flow = clamp(streak(phase1, tail_length) + 0.72 * streak(phase2, tail_length), 0.0, 1.0);

                    vec4 col = mix(base_color, highlight_color, pow(flow, 0.85));
                    COLOR = vec4(col.rgb, col.a * ring);
                }
                """,
        };
    }

    private void ToggleViewMode()
    {
        _tableMode = !_tableMode;
        RebuildContent();
        UpdateBarVisuals();
    }

    private void SelectScheme(Scheme scheme)
    {
        _selectedScheme = scheme;
        RebuildContent();
        UpdateBarVisuals();
    }

    private void ToggleSizePreset()
    {
        _largeSize = !_largeSize;
        RebuildContent();
        UpdateBarVisuals();
    }

    private void ToggleMobileScale()
    {
        if (!_tableMode)
        {
            _tableMode = true;
            _mobileScale = true;
        }
        else
        {
            _mobileScale = !_mobileScale;
        }

        RebuildContent();
        UpdateBarVisuals();
    }

    private void TogglePalette()
    {
        _paletteOpen = !_paletteOpen;
        _palettePanel.Visible = _paletteOpen;
        UpdateBarVisuals();
    }

    private void ApplyPreset(PalettePreset preset)
    {
        _borderBaseColor = new Color(preset.BaseHex) with { A = _borderBaseColor.A };
        _borderHighlightColor = new Color(preset.HighlightHex);
        _basePicker.Color = _borderBaseColor;
        _highlightPicker.Color = _borderHighlightColor;
        ResetCopyButtonText();
        SyncAllActiveBorderMaterials();
    }

    private void ApplyBorderShaderParams(ShaderMaterial mat)
    {
        mat.SetShaderParameter("border_width", _borderWidth);
        mat.SetShaderParameter("speed", _borderSpeed);
        mat.SetShaderParameter("tail_length", _borderTailLength);
        mat.SetShaderParameter("base_color", _borderBaseColor);
        mat.SetShaderParameter("highlight_color", _borderHighlightColor);
    }

    private void SyncAllActiveBorderMaterials()
    {
        for (int i = _activeBorderMaterials.Count - 1; i >= 0; i--)
        {
            ShaderMaterial mat = _activeBorderMaterials[i];
            if (!GodotObject.IsInstanceValid(mat))
            {
                _activeBorderMaterials.RemoveAt(i);
                continue;
            }

            ApplyBorderShaderParams(mat);
        }

        if (_speedValLabel is not null)
        {
            _speedValLabel.Text = $"{_borderSpeed:0.00}";
        }

        if (_widthValLabel is not null)
        {
            _widthValLabel.Text = $"{_borderWidth:0.0}";
        }

        if (_tailValLabel is not null)
        {
            _tailValLabel.Text = $"{_borderTailLength:0.00}";
        }

        if (_hexSummaryLabel is not null)
        {
            _hexSummaryLabel.Text = BuildBorderSummaryText();
        }
    }

    private string BuildBorderSummaryText() =>
        $"底 #{_borderBaseColor.ToHtml(false).ToUpperInvariant()} · 光 #{_borderHighlightColor.ToHtml(false).ToUpperInvariant()} · 速 {_borderSpeed:0.00} · 宽 {_borderWidth:0.0} · 长 {_borderTailLength:0.00}";

    private void CopyBorderParams()
    {
        DisplayServer.ClipboardSet(BuildBorderSummaryText());
        _copyBtn.Text = "已复制!";
    }

    private void ResetCopyButtonText()
    {
        if (_copyBtn is not null && _copyBtn.Text != "复制参数")
        {
            _copyBtn.Text = "复制参数";
        }
    }

    private void OnHostResized()
    {
        UpdateTableStageScale();
    }

    private void RebuildContent()
    {
        _activeBorderMaterials.Clear();

        foreach (Node child in _contentHost.GetChildren())
        {
            child.QueueFree();
        }

        _tableStage = null;
        _tableScaler = null;
        _phoneBezel = null;

        if (_tableMode)
        {
            BuildTableSimulationView();
            UpdateTableStageScale();
        }
        else
        {
            BuildSideBySideView();
        }
    }

    private void UpdateBarVisuals()
    {
        _modeBtn.Text = _tableMode ? "[Tab] 并排对比" : "[Tab] 牌桌实景";
        _sizeBtn.Text = _largeSize ? "[S] 放大 96×112" : "[S] 紧凑 84×104";
        _mobileBtn.Text = _mobileScale ? "[M] 手机视感: 开" : "[M] 手机视感: 关";
        _paletteBtn.Text = _paletteOpen ? "● [C] 调色板" : "[C] 调色板";
        _paletteBtn.Modulate = _paletteOpen ? new Color(1.0f, 0.95f, 0.65f, 1f) : Colors.White;

        for (int i = 0; i < Schemes.Length; i++)
        {
            bool selected = Schemes[i].Id == _selectedScheme;
            _schemeBtns[i].Modulate = selected ? new Color(1.0f, 0.95f, 0.65f, 1f) : Colors.White;
            _schemeBtns[i].Disabled = false;
            _schemeBtns[i].Text = selected ? $"● [{i + 1}] {Schemes[i].ShortLabel}" : $"[{i + 1}] {Schemes[i].ShortLabel}";
        }

        string modeText = _tableMode
            ? (_mobileScale ? "实景模拟（58% 手机视感）" : "实景模拟（满屏）")
            : "并排精查对比";
        string sizeText = _largeSize ? "96×112（红框推荐）" : "84×104（现 InfoSlot）";
        _statusLabel.Text = $"{modeText} · 当前选中：{Schemes[(int)_selectedScheme].Title} · 尺寸：{sizeText}";
    }

    private Control BuildBottomControlBar()
    {
        var panel = new PanelContainer
        {
            MouseFilter = MouseFilterEnum.Stop,
        };
        panel.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.03f, 0.13f, 0.10f, 0.90f),
            BorderColor = new Color(0.84f, 0.72f, 0.38f, 0.72f),
            BorderWidthLeft = 1,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = 12,
            CornerRadiusTopRight = 12,
            CornerRadiusBottomLeft = 12,
            CornerRadiusBottomRight = 12,
            ContentMarginLeft = 12,
            ContentMarginRight = 12,
            ContentMarginTop = 6,
            ContentMarginBottom = 6,
        });

        var vbox = new VBoxContainer();
        vbox.AddThemeConstantOverride("separation", 4);
        panel.AddChild(vbox);

        var row = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        row.AddThemeConstantOverride("separation", 6);
        vbox.AddChild(row);

        _modeBtn = MakeBarButton("[Tab] 牌桌实景", 136, ToggleViewMode);
        row.AddChild(_modeBtn);

        row.AddChild(new VSeparator());

        for (int i = 0; i < Schemes.Length; i++)
        {
            Scheme captured = Schemes[i].Id;
            var btn = MakeBarButton($"[{i + 1}] {Schemes[i].ShortLabel}", 104, () => SelectScheme(captured));
            _schemeBtns[i] = btn;
            row.AddChild(btn);
        }

        row.AddChild(new VSeparator());

        _sizeBtn = MakeBarButton("[S] 放大 96×112", 142, ToggleSizePreset);
        row.AddChild(_sizeBtn);

        _mobileBtn = MakeBarButton("[M] 手机视感: 关", 124, ToggleMobileScale);
        row.AddChild(_mobileBtn);

        _paletteBtn = MakeBarButton("[C] 调色板", 104, TogglePalette);
        row.AddChild(_paletteBtn);

        _statusLabel = new Label
        {
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _statusLabel.AddThemeFontSizeOverride("font_size", 13);
        _statusLabel.AddThemeColorOverride("font_color", new Color(0.86f, 0.94f, 0.89f, 0.92f));
        vbox.AddChild(_statusLabel);

        return panel;
    }

    private PanelContainer BuildPalettePanel()
    {
        var panel = new PanelContainer
        {
            CustomMinimumSize = new Vector2(296, 0),
            MouseFilter = MouseFilterEnum.Stop,
        };
        panel.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.03f, 0.13f, 0.10f, 0.93f),
            BorderColor = new Color(0.86f, 0.75f, 0.42f, 0.80f),
            BorderWidthLeft = 1,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = 12,
            CornerRadiusTopRight = 12,
            CornerRadiusBottomLeft = 12,
            CornerRadiusBottomRight = 12,
            ContentMarginLeft = 12,
            ContentMarginRight = 12,
            ContentMarginTop = 10,
            ContentMarginBottom = 10,
            ShadowColor = new Color(0f, 0f, 0f, 0.45f),
            ShadowSize = 8,
        });

        var vbox = new VBoxContainer();
        vbox.AddThemeConstantOverride("separation", 8);
        panel.AddChild(vbox);

        // 标题栏
        var header = new HBoxContainer();
        var title = new Label
        {
            Text = "流动边框调色板",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        title.AddThemeFontSizeOverride("font_size", 15);
        title.AddThemeColorOverride("font_color", ActiveNameColor);
        header.AddChild(title);

        var closeBtn = new Button
        {
            Text = "×",
            CustomMinimumSize = new Vector2(26, 24),
            FocusMode = FocusModeEnum.None,
        };
        closeBtn.AddThemeFontSizeOverride("font_size", 14);
        closeBtn.Pressed += TogglePalette;
        header.AddChild(closeBtn);
        vbox.AddChild(header);

        // 预设配色
        var presetGrid = new GridContainer { Columns = 3 };
        presetGrid.AddThemeConstantOverride("h_separation", 6);
        presetGrid.AddThemeConstantOverride("v_separation", 6);
        foreach (PalettePreset preset in BorderPresets)
        {
            PalettePreset captured = preset;
            var btn = new Button
            {
                Text = preset.Name,
                CustomMinimumSize = new Vector2(84, 26),
                FocusMode = FocusModeEnum.None,
            };
            btn.AddThemeFontSizeOverride("font_size", 12);
            btn.Pressed += () => ApplyPreset(captured);
            presetGrid.AddChild(btn);
        }

        vbox.AddChild(presetGrid);

        vbox.AddChild(new HSeparator());

        // 两个拾色器
        _basePicker = AddColorRow(vbox, "底边颜色", _borderBaseColor, color =>
        {
            _borderBaseColor = color;
            ResetCopyButtonText();
            SyncAllActiveBorderMaterials();
        });

        _highlightPicker = AddColorRow(vbox, "流光颜色", _borderHighlightColor, color =>
        {
            _borderHighlightColor = color;
            ResetCopyButtonText();
            SyncAllActiveBorderMaterials();
        });

        // 三个滑条
        (_speedSlider, _speedValLabel) = AddSliderRow(vbox, "流速", 0.15, 1.50, 0.05, _borderSpeed, v =>
        {
            _borderSpeed = (float)v;
            ResetCopyButtonText();
            SyncAllActiveBorderMaterials();
        });

        (_widthSlider, _widthValLabel) = AddSliderRow(vbox, "线宽", 2.0, 5.0, 0.1, _borderWidth, v =>
        {
            _borderWidth = (float)v;
            ResetCopyButtonText();
            SyncAllActiveBorderMaterials();
        });

        (_tailSlider, _tailValLabel) = AddSliderRow(vbox, "光带长", 0.15, 0.65, 0.02, _borderTailLength, v =>
        {
            _borderTailLength = (float)v;
            ResetCopyButtonText();
            SyncAllActiveBorderMaterials();
        });

        vbox.AddChild(new HSeparator());

        // 参数摘要 + 复制按钮
        _hexSummaryLabel = new Label
        {
            Text = BuildBorderSummaryText(),
            HorizontalAlignment = HorizontalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.Off,
        };
        _hexSummaryLabel.AddThemeFontSizeOverride("font_size", 11);
        _hexSummaryLabel.AddThemeColorOverride("font_color", new Color(0.84f, 0.94f, 0.88f, 0.95f));
        vbox.AddChild(_hexSummaryLabel);

        _copyBtn = new Button
        {
            Text = "复制参数",
            CustomMinimumSize = new Vector2(0, 28),
            FocusMode = FocusModeEnum.None,
        };
        _copyBtn.AddThemeFontSizeOverride("font_size", 12);
        _copyBtn.Pressed += CopyBorderParams;
        vbox.AddChild(_copyBtn);

        return panel;
    }

    private static ColorPickerButton AddColorRow(VBoxContainer parent, string labelText, Color initial, Action<Color> onChanged)
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 8);

        var label = new Label
        {
            Text = labelText,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        label.AddThemeFontSizeOverride("font_size", 13);
        label.AddThemeColorOverride("font_color", NormalNameColor);
        row.AddChild(label);

        var picker = new ColorPickerButton
        {
            Color = initial,
            EditAlpha = true,
            CustomMinimumSize = new Vector2(88, 26),
            FocusMode = FocusModeEnum.None,
        };
        picker.ColorChanged += c => onChanged(c);
        row.AddChild(picker);

        parent.AddChild(row);
        return picker;
    }

    private static (HSlider Slider, Label ValueLabel) AddSliderRow(
        VBoxContainer parent,
        string labelText,
        double min,
        double max,
        double step,
        double initial,
        Action<double> onChanged)
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 8);

        var label = new Label
        {
            Text = labelText,
            CustomMinimumSize = new Vector2(46, 0),
        };
        label.AddThemeFontSizeOverride("font_size", 12);
        label.AddThemeColorOverride("font_color", NormalNameColor);
        row.AddChild(label);

        var slider = new HSlider
        {
            MinValue = min,
            MaxValue = max,
            Step = step,
            Value = initial,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            FocusMode = FocusModeEnum.None,
        };
        slider.ValueChanged += v => onChanged(v);
        row.AddChild(slider);

        var valLabel = new Label
        {
            CustomMinimumSize = new Vector2(36, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        valLabel.AddThemeFontSizeOverride("font_size", 12);
        valLabel.AddThemeColorOverride("font_color", ActiveNameColor);
        row.AddChild(valLabel);

        parent.AddChild(row);
        return (slider, valLabel);
    }

    private void BuildSideBySideView()
    {
        var margin = new MarginContainer();
        margin.AddThemeConstantOverride("margin_left", 20);
        margin.AddThemeConstantOverride("margin_right", 20);
        margin.AddThemeConstantOverride("margin_top", 22);
        margin.AddThemeConstantOverride("margin_bottom", 12);
        _contentHost.AddChild(margin);
        margin.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        var root = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        root.AddThemeConstantOverride("separation", 18);
        margin.AddChild(root);

        var title = new Label
        {
            Text = "角色头像 UI 布局对比（点击卡片或按 1-4 高亮 · Tab 进牌桌实景）",
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        title.AddThemeFontSizeOverride("font_size", 24);
        title.AddThemeColorOverride("font_color", new Color(0.99f, 0.94f, 0.72f, 1f));
        title.AddThemeColorOverride("font_outline_color", OutlineDark);
        title.AddThemeConstantOverride("outline_size", 4);
        root.AddChild(title);

        var cols = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        cols.AddThemeConstantOverride("separation", 14);
        cols.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        root.AddChild(cols);

        foreach (SchemeInfo info in Schemes)
        {
            bool selected = info.Id == _selectedScheme;
            cols.AddChild(BuildComparisonColumn(info, selected));
        }

        UiFont.Apply(_contentHost);
    }

    private Control BuildComparisonColumn(SchemeInfo info, bool selected)
    {
        var panel = new PanelContainer
        {
            CustomMinimumSize = new Vector2(0, 0),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseDefaultCursorShape = CursorShape.PointingHand,
        };
        panel.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = selected ? new Color(0.05f, 0.19f, 0.14f, 0.84f) : new Color(0.04f, 0.14f, 0.11f, 0.70f),
            BorderColor = selected ? ActiveGold : new Color(0.75f, 0.66f, 0.38f, 0.44f),
            BorderWidthLeft = selected ? 2 : 1,
            BorderWidthTop = selected ? 2 : 1,
            BorderWidthRight = selected ? 2 : 1,
            BorderWidthBottom = selected ? 2 : 1,
            CornerRadiusTopLeft = 14,
            CornerRadiusTopRight = 14,
            CornerRadiusBottomLeft = 14,
            CornerRadiusBottomRight = 14,
            ContentMarginLeft = 14,
            ContentMarginRight = 14,
            ContentMarginTop = 16,
            ContentMarginBottom = 16,
            ShadowColor = selected ? new Color(1.0f, 0.85f, 0.30f, 0.28f) : new Color(0f, 0f, 0f, 0.22f),
            ShadowSize = selected ? 10 : 4,
        });

        Scheme captured = info.Id;
        panel.GuiInput += @event =>
        {
            if (@event is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left })
            {
                SelectScheme(captured);
            }
        };

        var vbox = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center, MouseFilter = MouseFilterEnum.Ignore };
        vbox.AddThemeConstantOverride("separation", 10);
        panel.AddChild(vbox);

        var title = new Label
        {
            Text = info.Title,
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        title.AddThemeFontSizeOverride("font_size", 18);
        title.AddThemeColorOverride("font_color", selected ? ActiveNameColor : NormalNameColor);
        vbox.AddChild(title);

        var desc = new Label
        {
            Text = info.Summary,
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        desc.AddThemeFontSizeOverride("font_size", 12);
        desc.AddThemeColorOverride("font_color", new Color(0.80f, 0.90f, 0.84f, 0.88f));
        vbox.AddChild(desc);

        var grid = new GridContainer
        {
            Columns = 2,
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        grid.AddThemeConstantOverride("h_separation", 22);
        grid.AddThemeConstantOverride("v_separation", 20);
        vbox.AddChild(grid);

        var captions = new[]
        {
            "庄 + Bot",
            "当前回合",
            "托管 · 长名",
            "离线",
        };

        for (int i = 0; i < ComparisonSamples.Length; i++)
        {
            var cell = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center, MouseFilter = MouseFilterEnum.Ignore };
            cell.AddThemeConstantOverride("separation", 8);

            var slotCenter = new Control
            {
                CustomMinimumSize = new Vector2(106, 124),
                SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
                SizeFlagsVertical = SizeFlags.ShrinkCenter,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            Control widget = BuildAvatarWidget(info.Id, ComparisonSamples[i], _largeSize);
            slotCenter.AddChild(widget);
            CenterControlInRect(widget, new Vector2(106, 124));
            cell.AddChild(slotCenter);

            var cap = new Label
            {
                Text = captions[i],
                HorizontalAlignment = HorizontalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            cap.AddThemeFontSizeOverride("font_size", 12);
            cap.AddThemeColorOverride("font_color", new Color(0.76f, 0.88f, 0.81f, 0.85f));
            cell.AddChild(cap);

            grid.AddChild(cell);
        }

        return panel;
    }

    private void BuildTableSimulationView()
    {
        _tableStage = new Control { MouseFilter = MouseFilterEnum.Ignore };
        _contentHost.AddChild(_tableStage);
        _tableStage.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        _tableScaler = new Control
        {
            Size = PlayfieldDesignSize,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _tableStage.AddChild(_tableScaler);

        if (_mobileScale)
        {
            _phoneBezel = new Panel
            {
                MouseFilter = MouseFilterEnum.Ignore,
                Size = PlayfieldDesignSize + new Vector2(44, 24),
            };
            _phoneBezel.AddThemeStyleboxOverride("panel", new StyleBoxFlat
            {
                BgColor = new Color(0.05f, 0.06f, 0.07f, 0.92f),
                BorderColor = new Color(0.45f, 0.50f, 0.52f, 0.85f),
                BorderWidthLeft = 3,
                BorderWidthTop = 3,
                BorderWidthRight = 3,
                BorderWidthBottom = 3,
                CornerRadiusTopLeft = 28,
                CornerRadiusTopRight = 28,
                CornerRadiusBottomLeft = 28,
                CornerRadiusBottomRight = 28,
                ShadowColor = new Color(0f, 0f, 0f, 0.55f),
                ShadowSize = 24,
            });
            _tableStage.AddChild(_phoneBezel);
            _tableStage.MoveChild(_phoneBezel, 0);

            var bezelBg = new TextureRect
            {
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered,
                MouseFilter = MouseFilterEnum.Ignore,
                Texture = _textures.Get("art/ui/ui_game_room_bg.png"),
            };
            _tableScaler.AddChild(bezelBg);
            bezelBg.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        }

        // 牌桌中央龙纹与罗盘
        var emblem = new TextureRect
        {
            Texture = _textures.Get("art/ui/ui_dragon.png"),
            Modulate = new Color(0.03f, 0.16f, 0.09f, 0.40f),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _tableScaler.AddChild(emblem);
        PlaceRect(emblem, PlayfieldDesignSize.X * 0.5f - 170f, PlayfieldDesignSize.Y * 0.5f - 196f, 340f, 340f);

        BuildMockCompass();
        BuildMockTopRightButtons();
        BuildMockHands();

        // 四家 InfoSlot（按 Table.tscn 的中心点放置，顶部对家保证 top >= 6）
        var seatSpecs = new (Rect2 Slot, SampleSpec Spec, string SeatLabel)[]
        {
            (new Rect2(24, 400, 84, 104), new SampleSpec("芋头", 0, 1, IsBanker: false, IsBot: false, IsActiveTurn: true, StateText: null, IsOffline: false), "自家"),
            (new Rect2(1148, 264, 84, 104), new SampleSpec("电脑1", 12, 4, IsBanker: false, IsBot: true, IsActiveTurn: false, StateText: null, IsOffline: false), "下家"),
            (new Rect2(946, 4, 84, 104), new SampleSpec("电脑2", -4, 2, IsBanker: true, IsBot: true, IsActiveTurn: false, StateText: null, IsOffline: false), "对家"),
            (new Rect2(24, 180, 84, 104), new SampleSpec("电脑3", 0, 3, IsBanker: false, IsBot: false, IsActiveTurn: false, StateText: "托", IsOffline: false), "上家"),
        };

        foreach (var (slot, spec, _) in seatSpecs)
        {
            Control widget = BuildAvatarWidget(_selectedScheme, spec, _largeSize);
            _tableScaler.AddChild(widget);
            Vector2 sz = widget.CustomMinimumSize;
            float left = slot.GetCenter().X - sz.X * 0.5f;
            float top = slot.GetCenter().Y - sz.Y * 0.5f;
            // 对家顶部留出呼吸边距，避免紧贴顶边
            if (top < 6f)
            {
                top = 6f;
            }

            PlaceRect(widget, left, top, sz.X, sz.Y);
        }

        // 左上角鬼牌徽章占位
        var jokerBadge = new PanelContainer { MouseFilter = MouseFilterEnum.Ignore };
        jokerBadge.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.05f, 0.16f, 0.12f, 0.85f),
            BorderColor = new Color(0.84f, 0.72f, 0.38f, 0.75f),
            BorderWidthLeft = 1,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = 8,
            CornerRadiusTopRight = 8,
            CornerRadiusBottomLeft = 8,
            CornerRadiusBottomRight = 8,
            ContentMarginLeft = 8,
            ContentMarginRight = 8,
            ContentMarginTop = 4,
            ContentMarginBottom = 4,
        });
        var jokerRow = new HBoxContainer();
        jokerRow.AddThemeConstantOverride("separation", 6);
        var jokerTxt = new Label { Text = "鬼" };
        jokerTxt.AddThemeFontSizeOverride("font_size", 16);
        jokerTxt.AddThemeColorOverride("font_color", ActiveNameColor);
        jokerRow.AddChild(jokerTxt);
        var jokerTile = new TextureRect
        {
            CustomMinimumSize = new Vector2(28, 42),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            Texture = _textures.GetTile(0, TileSpritePose.Flat, new TileType(0, SuitType.Dragon, 1)),
        };
        jokerRow.AddChild(jokerTile);
        jokerBadge.AddChild(jokerRow);
        _tableScaler.AddChild(jokerBadge);
        PlaceRect(jokerBadge, 14, 10, 74, 50);

        UiFont.Apply(_contentHost);
    }

    private void BuildMockCompass()
    {
        if (_tableScaler is null)
        {
            return;
        }

        Vector2 center = new(PlayfieldDesignSize.X * 0.5f, PlayfieldDesignSize.Y * 0.5f - 26f);

        var compassBg = new TextureRect
        {
            Texture = _textures.Get("art/ui/ui_indicator_background.png"),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _tableScaler.AddChild(compassBg);
        PlaceRect(compassBg, center.X - 63f, center.Y - 63f, 126f, 126f);

        var timer = new Label
        {
            Text = "60",
            ThemeTypeVariation = "TimerLabel",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        timer.AddThemeFontSizeOverride("font_size", 28);
        timer.AddThemeColorOverride("font_color", new Color(0.95f, 0.92f, 0.65f, 1f));
        _tableScaler.AddChild(timer);
        PlaceRect(timer, center.X - 31f, center.Y - 31f, 62f, 62f);

        var roundBadge = new TextureRect
        {
            Texture = _textures.Get("art/ui/ui_num_round.png"),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _tableScaler.AddChild(roundBadge);
        PlaceRect(roundBadge, center.X + 74f, center.Y - 38f, 134f, 34f);

        var roundNum = new Label
        {
            Text = "8",
            ThemeTypeVariation = "ScoreLabel",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        roundNum.AddThemeFontSizeOverride("font_size", 16);
        roundNum.AddThemeColorOverride("font_color", new Color(1f, 0.94f, 0.68f, 1f));
        roundBadge.AddChild(roundNum);
        roundNum.SetAnchorsPreset(LayoutPreset.FullRect);
        roundNum.AnchorLeft = 0.47f;
        roundNum.AnchorRight = 0.71f;
        roundNum.OffsetTop = 2f;
        roundNum.OffsetBottom = 0f;

        var wallBadge = new TextureRect
        {
            Texture = _textures.Get("art/ui/ui_num_deck_card.png"),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _tableScaler.AddChild(wallBadge);
        PlaceRect(wallBadge, center.X + 74f, center.Y + 4f, 134f, 34f);

        var wallNum = new Label
        {
            Text = "96",
            ThemeTypeVariation = "ScoreLabel",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        wallNum.AddThemeFontSizeOverride("font_size", 16);
        wallNum.AddThemeColorOverride("font_color", new Color(0.84f, 0.98f, 0.88f, 1f));
        wallBadge.AddChild(wallNum);
        wallNum.SetAnchorsPreset(LayoutPreset.FullRect);
        wallNum.AnchorLeft = 0.47f;
        wallNum.AnchorRight = 0.71f;
        wallNum.OffsetTop = 2f;
        wallNum.OffsetBottom = 0f;
    }

    private void BuildMockTopRightButtons()
    {
        if (_tableScaler is null)
        {
            return;
        }

        var row = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.End };
        row.AddThemeConstantOverride("separation", 8);
        foreach (string path in new[] { "art/ui/ui_btn_settings.png", "art/ui/ui_btn_back.png" })
        {
            var icon = new TextureRect
            {
                CustomMinimumSize = new Vector2(38, 38),
                Texture = _textures.Get(path),
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            row.AddChild(icon);
        }

        _tableScaler.AddChild(row);
        PlaceRect(row, PlayfieldDesignSize.X - 96f, 6f, 86f, 38f);
    }

    private void BuildMockHands()
    {
        if (_tableScaler is null)
        {
            return;
        }

        // 自家手牌（底）
        var selfHand = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        selfHand.AddThemeConstantOverride("separation", -1);
        TileType[] sampleTiles =
        [
            new(0, SuitType.Character, 4),
            new(0, SuitType.Character, 8),
            new(0, SuitType.Character, 9),
            new(0, SuitType.Dot, 1),
            new(0, SuitType.Dot, 4),
            new(0, SuitType.Dot, 4),
            new(0, SuitType.Bamboo, 4),
            new(0, SuitType.Bamboo, 9),
        ];
        foreach (TileType t in sampleTiles)
        {
            selfHand.AddChild(CreateMockTile(0, TileSpritePose.Standing, t, new Vector2(74, 114)));
        }

        _tableScaler.AddChild(selfHand);
        PlaceRect(selfHand, 8, 584, 1240, 118);

        // 对家手牌（顶）
        var topHand = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        topHand.AddThemeConstantOverride("separation", -1);
        for (int i = 0; i < 13; i++)
        {
            topHand.AddChild(CreateMockTile(2, TileSpritePose.BackStanding, BackPlaceholderType, new Vector2(44, 66)));
        }

        _tableScaler.AddChild(topHand);
        PlaceRect(topHand, 260, 4, 670, 68);

        // 右家手牌
        var rightHand = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        rightHand.AddThemeConstantOverride("separation", -36);
        for (int i = 0; i < 13; i++)
        {
            rightHand.AddChild(CreateMockTile(1, TileSpritePose.BackStanding, BackPlaceholderType, new Vector2(30, 64)));
        }

        _tableScaler.AddChild(rightHand);
        PlaceRect(rightHand, 1046, 56, 54, 484);

        // 左家手牌
        var leftHand = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        leftHand.AddThemeConstantOverride("separation", -36);
        for (int i = 0; i < 13; i++)
        {
            leftHand.AddChild(CreateMockTile(3, TileSpritePose.BackStanding, BackPlaceholderType, new Vector2(30, 64)));
        }

        _tableScaler.AddChild(leftHand);
        PlaceRect(leftHand, 156, 56, 54, 484);
    }

    private TextureRect CreateMockTile(byte relSeat, TileSpritePose pose, TileType type, Vector2 size) => new()
    {
        CustomMinimumSize = size,
        Texture = _textures.GetTile(relSeat, pose, type),
        ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
        StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
        MouseFilter = MouseFilterEnum.Ignore,
    };

    private void UpdateTableStageScale()
    {
        if (_tableStage is null || _tableScaler is null || !GodotObject.IsInstanceValid(_tableStage))
        {
            return;
        }

        Vector2 avail = _contentHost.Size;
        if (avail.X <= 1f || avail.Y <= 1f)
        {
            avail = PlayfieldDesignSize;
        }

        float fitScale = MathF.Min(avail.X / PlayfieldDesignSize.X, avail.Y / PlayfieldDesignSize.Y);
        float scale = _mobileScale ? fitScale * 0.58f : fitScale;

        _tableScaler.Size = PlayfieldDesignSize;
        _tableScaler.Scale = new Vector2(scale, scale);
        Vector2 scaledSize = PlayfieldDesignSize * scale;
        Vector2 pos = new((avail.X - scaledSize.X) * 0.5f, (avail.Y - scaledSize.Y) * 0.5f);
        _tableScaler.Position = pos;

        if (_phoneBezel is not null && GodotObject.IsInstanceValid(_phoneBezel))
        {
            Vector2 pad = new(44f, 24f);
            Vector2 bezelSize = PlayfieldDesignSize + pad;
            _phoneBezel.Size = bezelSize;
            _phoneBezel.Scale = new Vector2(scale, scale);
            _phoneBezel.Position = pos - pad * 0.5f * scale;
        }
    }

    private Control BuildAvatarWidget(Scheme scheme, SampleSpec spec, bool large) => scheme switch
    {
        Scheme.Current => BuildCurrentAvatar(spec),
        Scheme.OverlayGradient => BuildSchemeAOverlayGradient(spec, large),
        Scheme.RidingScore => BuildSchemeBRidingScore(spec, large),
        Scheme.UnifiedTwoTone => BuildSchemeCUnifiedTwoTone(spec, large),
        _ => BuildCurrentAvatar(spec),
    };

    /// <summary>现状对照：完整复刻 Table.cs BuildPlayerWidgets。</summary>
    private Control BuildCurrentAvatar(SampleSpec spec)
    {
        var outer = new Control
        {
            CustomMinimumSize = new Vector2(84, 104),
            Size = new Vector2(84, 104),
            MouseFilter = MouseFilterEnum.Ignore,
        };

        var card = new VBoxContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
            Alignment = BoxContainer.AlignmentMode.Center,
        };
        card.AddThemeConstantOverride("separation", 2);
        outer.AddChild(card);
        card.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        var avatarFrame = new Control
        {
            CustomMinimumSize = new Vector2(54, 54),
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        card.AddChild(avatarFrame);

        var avatar = new TextureRect
        {
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = MouseFilterEnum.Ignore,
            Texture = _textures.GetAvatar(spec.AvatarId),
        };
        avatarFrame.AddChild(avatar);
        avatar.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        var border = new TextureRect
        {
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = MouseFilterEnum.Ignore,
            Texture = _avatarBorderTex,
        };
        avatarFrame.AddChild(border);
        border.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        if (spec.IsBanker)
        {
            var banker = new TextureRect
            {
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                Texture = _bankerTex,
            };
            avatarFrame.AddChild(banker);
            banker.SetAnchorsPreset(LayoutPreset.TopLeft);
            banker.OffsetLeft = -4;
            banker.OffsetTop = -4;
            banker.OffsetRight = 18;
            banker.OffsetBottom = 18;
        }

        if (spec.IsBot)
        {
            var bot = new BotBadgeIcon();
            bot.Configure(_textures);
            avatarFrame.AddChild(bot);
            bot.SetAnchorsPreset(LayoutPreset.TopRight);
            bot.OffsetLeft = -21;
            bot.OffsetTop = -9;
            bot.OffsetRight = 7;
            bot.OffsetBottom = 19;
        }

        if (spec.IsOffline || spec.StateText is not null)
        {
            Control badge = BuildStatusMark(spec.StateText, spec.IsOffline, 34, 20);
            avatarFrame.AddChild(badge);
            badge.SetAnchorsPreset(LayoutPreset.BottomRight);
            badge.OffsetLeft = -34;
            badge.OffsetTop = -20;
            badge.OffsetRight = 4;
            badge.OffsetBottom = 2;
        }

        var nameBg = new TextureRect
        {
            CustomMinimumSize = new Vector2(82, 22),
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.Scale,
            Texture = _nameBgTex,
        };
        card.AddChild(nameBg);

        var nameLabel = MakeNameLabel(spec.Name, 13, spec.IsActiveTurn);
        nameBg.AddChild(nameLabel);
        nameLabel.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        nameLabel.OffsetLeft = 4;
        nameLabel.OffsetRight = -4;

        var scoreBg = new TextureRect
        {
            CustomMinimumSize = new Vector2(82, 20),
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.Scale,
            Texture = _scoreBgTex,
        };
        card.AddChild(scoreBg);

        var scoreLabel = MakeScoreLabel(spec.Score, 14);
        scoreBg.AddChild(scoreLabel);
        scoreLabel.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        scoreLabel.OffsetLeft = 4;
        scoreLabel.OffsetRight = -4;

        return outer;
    }

    /// <summary>方案 A：全内置渐变底栏。</summary>
    private Control BuildSchemeAOverlayGradient(SampleSpec spec, bool large)
    {
        float w = large ? 96f : 84f;
        float h = large ? 112f : 104f;
        int radius = 12;

        var outer = MakeOuterWrapper(w, h);
        AddDropShadowBehind(outer, new Rect2(0, 0, w, h), radius);

        var clip = MakeRoundedClipPanel(new Rect2(0, 0, w, h), radius);
        outer.AddChild(clip);

        // 头像铺满并略微上移，避免脸部压进底部渐变文字区
        var avatar = new TextureRect
        {
            Texture = _textures.GetAvatar(spec.AvatarId),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        clip.AddChild(avatar);
        avatar.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        avatar.OffsetTop = -6f;
        avatar.OffsetBottom = -14f;

        var scrim = new TextureRect
        {
            Texture = _scrimFullTex,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.Scale,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        clip.AddChild(scrim);
        scrim.AnchorLeft = 0f;
        scrim.AnchorRight = 1f;
        scrim.AnchorTop = 0.48f;
        scrim.AnchorBottom = 1f;

        var info = new VBoxContainer
        {
            Alignment = BoxContainer.AlignmentMode.End,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        info.AddThemeConstantOverride("separation", -1);
        clip.AddChild(info);
        info.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        info.OffsetLeft = 4f;
        info.OffsetRight = -4f;
        info.OffsetBottom = -4f;

        info.AddChild(MakeNameLabel(spec.Name, large ? 13 : 12, spec.IsActiveTurn));
        info.AddChild(MakeScoreLabel(spec.Score, large ? 16 : 14));

        outer.AddChild(MakeBorderOverlay(new Rect2(0, 0, w, h), radius, spec.IsActiveTurn));
        AddUnclippedCornerBadges(outer, spec, large, statusAnchorTop: 0.38f, statusRightInset: 4f);
        return outer;
    }

    /// <summary>方案 B：名字内置 + 分数骑底边胶囊。</summary>
    private Control BuildSchemeBRidingScore(SampleSpec spec, bool large)
    {
        float w = large ? 96f : 84f;
        float h = large ? 112f : 104f;
        float cardH = large ? 100f : 92f;
        int radius = 12;

        var outer = MakeOuterWrapper(w, h);
        AddDropShadowBehind(outer, new Rect2(0, 0, w, cardH), radius);

        var clip = MakeRoundedClipPanel(new Rect2(0, 0, w, cardH), radius);
        outer.AddChild(clip);

        var avatar = new TextureRect
        {
            Texture = _textures.GetAvatar(spec.AvatarId),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        clip.AddChild(avatar);
        avatar.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        avatar.OffsetTop = -4f;
        avatar.OffsetBottom = -4f;

        var scrim = new TextureRect
        {
            Texture = _scrimCompactTex,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.Scale,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        clip.AddChild(scrim);
        scrim.AnchorLeft = 0f;
        scrim.AnchorRight = 1f;
        scrim.AnchorTop = 0.62f;
        scrim.AnchorBottom = 1f;

        var nameLabel = MakeNameLabel(spec.Name, large ? 13 : 12, spec.IsActiveTurn);
        clip.AddChild(nameLabel);
        nameLabel.AnchorLeft = 0f;
        nameLabel.AnchorRight = 1f;
        nameLabel.AnchorTop = 0.72f;
        nameLabel.AnchorBottom = 0.91f;
        nameLabel.OffsetLeft = 4f;
        nameLabel.OffsetRight = -4f;

        outer.AddChild(MakeBorderOverlay(new Rect2(0, 0, w, cardH), radius, spec.IsActiveTurn));

        // 骑底边分数胶囊（固定高度 Panel，避免受主题默认 margin 撑高）
        float pillW = w - 10f;
        float pillH = 22f;
        var pill = new Panel
        {
            MouseFilter = MouseFilterEnum.Ignore,
        };
        pill.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.05f, 0.17f, 0.13f, 0.96f),
            BorderColor = spec.IsActiveTurn ? new Color(0.96f, 0.86f, 0.50f, 0.95f) : NormalBorderGold,
            BorderWidthLeft = 1,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = 11,
            CornerRadiusTopRight = 11,
            CornerRadiusBottomLeft = 11,
            CornerRadiusBottomRight = 11,
            ShadowColor = new Color(0f, 0f, 0f, 0.45f),
            ShadowSize = 3,
        });
        var scoreLabel = MakeScoreLabel(spec.Score, large ? 15 : 14);
        pill.AddChild(scoreLabel);
        scoreLabel.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        outer.AddChild(pill);
        PlaceRect(pill, (w - pillW) * 0.5f, cardH - 11f, pillW, pillH);

        AddUnclippedCornerBadges(outer, spec, large, statusAnchorTop: 0.46f, statusRightInset: 4f);
        return outer;
    }

    /// <summary>方案 C：一体化双段铭牌（上半净头像 + 下半半透明深墨绿信息栏）。</summary>
    private Control BuildSchemeCUnifiedTwoTone(SampleSpec spec, bool large)
    {
        float w = large ? 96f : 84f;
        float h = large ? 112f : 104f;
        float trayH = large ? 42f : 38f;
        int radius = 12;

        var outer = MakeOuterWrapper(w, h);
        AddDropShadowBehind(outer, new Rect2(0, 0, w, h), radius);

        var clip = MakeRoundedClipPanel(new Rect2(0, 0, w, h), radius);
        outer.AddChild(clip);

        var split = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        split.AddThemeConstantOverride("separation", 0);
        clip.AddChild(split);
        split.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        var portraitSlot = new Control
        {
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        split.AddChild(portraitSlot);

        var avatar = new TextureRect
        {
            Texture = _textures.GetAvatar(spec.AvatarId),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        portraitSlot.AddChild(avatar);
        avatar.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        var tray = new PanelContainer
        {
            CustomMinimumSize = new Vector2(0, trayH),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        tray.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.05f, 0.16f, 0.12f, 0.96f),
            BorderColor = new Color(0.85f, 0.74f, 0.42f, 0.58f),
            BorderWidthTop = 1,
            ContentMarginLeft = 4,
            ContentMarginRight = 4,
            ContentMarginTop = 2,
            ContentMarginBottom = 3,
        });
        split.AddChild(tray);

        var info = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        info.AddThemeConstantOverride("separation", -1);
        tray.AddChild(info);
        info.AddChild(MakeNameLabel(spec.Name, large ? 13 : 12, spec.IsActiveTurn));
        info.AddChild(MakeScoreLabel(spec.Score, large ? 15 : 14));

        outer.AddChild(MakeBorderOverlay(new Rect2(0, 0, w, h), radius, spec.IsActiveTurn));

        float statusTopRatio = (h - trayH - 22f) / h;
        AddUnclippedCornerBadges(outer, spec, large, statusAnchorTop: statusTopRatio, statusRightInset: 4f);
        return outer;
    }

    private void AddUnclippedCornerBadges(
        Control outer,
        SampleSpec spec,
        bool large,
        float statusAnchorTop,
        float statusRightInset)
    {
        if (spec.IsBanker)
        {
            float sz = large ? 26f : 24f;
            var banker = new TextureRect
            {
                Texture = _bankerTex,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            outer.AddChild(banker);
            PlaceRect(banker, -6f, -6f, sz, sz);
        }

        if (spec.IsBot)
        {
            float sz = large ? 32f : 28f;
            var bot = new BotBadgeIcon();
            bot.Configure(_textures);
            outer.AddChild(bot);
            PlaceRect(bot, outer.CustomMinimumSize.X - sz + 8f, -10f, sz, sz);
        }

        if (spec.IsOffline || spec.StateText is not null)
        {
            float bw = spec.IsOffline ? 34f : 26f;
            float bh = 20f;
            Control badge = BuildStatusMark(spec.StateText, spec.IsOffline, bw, bh);
            outer.AddChild(badge);
            float top = outer.CustomMinimumSize.Y * statusAnchorTop;
            PlaceRect(badge, outer.CustomMinimumSize.X - bw + statusRightInset, top, bw, bh);
        }
    }

    private Control BuildStatusMark(string? stateText, bool isOffline, float w, float h)
    {
        var holder = new Control { MouseFilter = MouseFilterEnum.Ignore };
        if (isOffline)
        {
            var icon = new TextureRect
            {
                Texture = _offlineTex,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            holder.AddChild(icon);
            icon.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            return holder;
        }

        var pill = new PanelContainer { MouseFilter = MouseFilterEnum.Ignore };
        pill.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.08f, 0.16f, 0.12f, 0.90f),
            BorderColor = new Color(0.85f, 0.72f, 0.35f, 0.90f),
            BorderWidthLeft = 1,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = 6,
            CornerRadiusTopRight = 6,
            CornerRadiusBottomLeft = 6,
            CornerRadiusBottomRight = 6,
        });
        var label = new Label
        {
            Text = stateText ?? string.Empty,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        label.AddThemeFontSizeOverride("font_size", 12);
        label.AddThemeColorOverride("font_color", ActiveNameColor);
        label.AddThemeColorOverride("font_outline_color", Colors.Black);
        label.AddThemeConstantOverride("outline_size", 3);
        pill.AddChild(label);
        holder.AddChild(pill);
        pill.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        holder.CustomMinimumSize = new Vector2(w, h);
        return holder;
    }

    private static Control MakeOuterWrapper(float w, float h) => new()
    {
        CustomMinimumSize = new Vector2(w, h),
        Size = new Vector2(w, h),
        MouseFilter = MouseFilterEnum.Ignore,
    };

    private static void AddDropShadowBehind(Control outer, Rect2 rect, int radius)
    {
        var shadow = new Panel { MouseFilter = MouseFilterEnum.Ignore };
        shadow.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0f, 0f, 0f, 0.25f),
            CornerRadiusTopLeft = radius,
            CornerRadiusTopRight = radius,
            CornerRadiusBottomLeft = radius,
            CornerRadiusBottomRight = radius,
            ShadowColor = new Color(0f, 0f, 0f, 0.42f),
            ShadowSize = 4,
            ShadowOffset = new Vector2(0, 2),
        });
        outer.AddChild(shadow);
        PlaceRect(shadow, rect.Position.X, rect.Position.Y, rect.Size.X, rect.Size.Y);
    }

    private static Panel MakeRoundedClipPanel(Rect2 rect, int radius)
    {
        var panel = new Panel
        {
            ClipChildren = CanvasItem.ClipChildrenMode.AndDraw,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        panel.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.95f, 0.91f, 0.82f, 1.0f),
            CornerRadiusTopLeft = radius,
            CornerRadiusTopRight = radius,
            CornerRadiusBottomLeft = radius,
            CornerRadiusBottomRight = radius,
        });
        PlaceRect(panel, rect.Position.X, rect.Position.Y, rect.Size.X, rect.Size.Y);
        return panel;
    }

    private Control MakeBorderOverlay(Rect2 rect, int radius, bool isActiveTurn)
    {
        if (isActiveTurn && _flowingBorderShader is not null)
        {
            var mat = new ShaderMaterial { Shader = _flowingBorderShader };
            mat.SetShaderParameter("rect_size", rect.Size);
            mat.SetShaderParameter("corner_radius", (float)radius);
            ApplyBorderShaderParams(mat);
            _activeBorderMaterials.Add(mat);

            var flowBorder = new ColorRect
            {
                Color = Colors.White,
                Material = mat,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            PlaceRect(flowBorder, rect.Position.X, rect.Position.Y, rect.Size.X, rect.Size.Y);
            return flowBorder;
        }

        var border = new Panel { MouseFilter = MouseFilterEnum.Ignore };
        border.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            DrawCenter = false,
            BorderColor = NormalBorderGold,
            BorderWidthLeft = 2,
            BorderWidthTop = 2,
            BorderWidthRight = 2,
            BorderWidthBottom = 2,
            CornerRadiusTopLeft = radius,
            CornerRadiusTopRight = radius,
            CornerRadiusBottomLeft = radius,
            CornerRadiusBottomRight = radius,
        });
        PlaceRect(border, rect.Position.X, rect.Position.Y, rect.Size.X, rect.Size.Y);
        return border;
    }

    private static Label MakeNameLabel(string name, int fontSize, bool active)
    {
        var label = new Label
        {
            Text = name,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        label.AddThemeFontSizeOverride("font_size", fontSize);
        label.AddThemeColorOverride("font_color", active ? ActiveNameColor : NormalNameColor);
        label.AddThemeColorOverride("font_outline_color", OutlineDark);
        label.AddThemeConstantOverride("outline_size", 2);
        return label;
    }

    private static Label MakeScoreLabel(int score, int fontSize)
    {
        var label = new Label
        {
            Text = score >= 0 ? $"+{score}" : score.ToString(),
            ThemeTypeVariation = "ScoreLabel",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        label.AddThemeFontSizeOverride("font_size", fontSize);
        label.AddThemeColorOverride("font_color", score >= 0 ? ScorePositiveColor : ScoreNegativeColor);
        label.AddThemeColorOverride("font_outline_color", OutlineDark);
        label.AddThemeConstantOverride("outline_size", 3);
        return label;
    }

    private static GradientTexture2D BuildGradientTexture(float[] offsets, Color[] colors)
    {
        var gradient = new Gradient();
        gradient.Offsets = offsets;
        gradient.Colors = colors;
        return new GradientTexture2D
        {
            Width = 1,
            Height = 64,
            Fill = GradientTexture2D.FillEnum.Linear,
            FillFrom = new Vector2(0, 0),
            FillTo = new Vector2(0, 1),
            Gradient = gradient,
        };
    }

    private static Button MakeBarButton(string text, float minWidth, Action onPressed)
    {
        var btn = new Button
        {
            Text = text,
            CustomMinimumSize = new Vector2(minWidth, 30),
            FocusMode = FocusModeEnum.None,
        };
        btn.AddThemeFontSizeOverride("font_size", 13);
        btn.Pressed += onPressed;
        return btn;
    }

    private static void PlaceRect(Control control, float left, float top, float width, float height)
    {
        control.Position = new Vector2(left, top);
        control.Size = new Vector2(width, height);
    }

    private static void CenterControlInRect(Control control, Vector2 containerSize)
    {
        Vector2 sz = control.CustomMinimumSize;
        control.Position = (containerSize - sz) * 0.5f;
        control.Size = sz;
    }
}
