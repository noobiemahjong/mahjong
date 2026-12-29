using Godot;
using Mahjong.Client.View;

namespace Mahjong.Client;

/// <summary>
/// 机器人角标动画测试场景：放大检视三层拆图与微动效，
/// 并排对比真实 54×54 头像右上角（26×26 / 28×28 + 庄标）及真人「托」/「离线」区分效果（快捷键 1–4）。
/// </summary>
public partial class BotBadgeTest : Control
{
    private readonly TileTextureCatalog _textures = new();
    private readonly List<BotBadgeIcon> _badges = [];
    private bool _autoAnimate = true;
    private Button? _toggleButton;
    private Label? _statusLabel;

    public override void _Ready()
    {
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

        var margin = new MarginContainer();
        margin.AddThemeConstantOverride("margin_left", 36);
        margin.AddThemeConstantOverride("margin_right", 36);
        margin.AddThemeConstantOverride("margin_top", 24);
        margin.AddThemeConstantOverride("margin_bottom", 24);
        AddChild(margin);
        margin.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        var root = new VBoxContainer();
        root.AddThemeConstantOverride("separation", 20);
        margin.AddChild(root);

        root.AddChild(MakeTitle("机器人角标动画测试（BotBadgeIcon）"));

        // 1. 放大精查区
        root.AddChild(BuildZoomSection());

        // 2. 真实牌桌头像对照区
        root.AddChild(BuildAvatarComparisonSection());

        // 3. 控制条
        root.AddChild(BuildControlsBar());

        UiFont.Apply(this);
        GD.Print("BOT BADGE TEST READY (keys 1-4)");
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (@event is not InputEventKey { Pressed: true, Echo: false } key)
        {
            return;
        }

        switch (key.Keycode)
        {
            case Key.Key1:
            case Key.Kp1:
                TriggerAllEyes();
                break;
            case Key.Key2:
            case Key.Kp2:
                TriggerAllBlink();
                break;
            case Key.Key3:
            case Key.Kp3:
                TriggerAllAntenna();
                break;
            case Key.Key4:
            case Key.Kp4:
                ToggleAutoAnimate();
                break;
        }
    }

    private Control BuildZoomSection()
    {
        var panel = MakeCardPanel();
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 28);
        row.Alignment = BoxContainer.AlignmentMode.Center;
        panel.AddChild(row);

        var heroCol = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        heroCol.AddThemeConstantOverride("separation", 6);
        var heroFrame = MakeSlotBox(168, 168);
        var heroBadge = CreateBadge(160);
        heroFrame.AddChild(heroBadge);
        heroBadge.SetAnchorsPreset(LayoutPreset.Center);
        heroBadge.OffsetLeft = -80;
        heroBadge.OffsetTop = -80;
        heroBadge.OffsetRight = 80;
        heroBadge.OffsetBottom = 80;
        heroCol.AddChild(heroFrame);
        heroCol.AddChild(MakeCaption("160×160 实时动画预览"));
        row.AddChild(heroCol);

        var layersCol = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        layersCol.AddThemeConstantOverride("separation", 10);
        layersCol.AddChild(MakeCaption("拆层静图核对（128×128 透明底对齐）"));
        var layersRow = new HBoxContainer();
        layersRow.AddThemeConstantOverride("separation", 16);
        layersRow.AddChild(MakeLayerPreview("head", BotBadgeIcon.HeadTexturePath));
        layersRow.AddChild(MakeLayerPreview("antenna", BotBadgeIcon.AntennaTexturePath));
        layersRow.AddChild(MakeLayerPreview("eyes", BotBadgeIcon.EyesTexturePath));
        layersCol.AddChild(layersRow);
        row.AddChild(layersCol);

        return panel;
    }

    private Control BuildAvatarComparisonSection()
    {
        var panel = MakeCardPanel();
        var outer = new VBoxContainer();
        outer.AddThemeConstantOverride("separation", 12);
        panel.AddChild(outer);

        outer.AddChild(MakeSectionLabel("真实牌桌 54×54 头像对照（Bot 错峰微动 vs 真人「托」/「离线」）"));

        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 34);
        row.Alignment = BoxContainer.AlignmentMode.Center;
        outer.AddChild(row);

        // 3 个 Bot 头像（26x26 / 28x28 / 28x28+庄标）
        row.AddChild(MakeAvatarSample("Bot · 26×26", avatarId: 2, isBanker: false, botSize: 26, stateText: null, showOffline: false));
        row.AddChild(MakeAvatarSample("Bot · 28×28", avatarId: 3, isBanker: false, botSize: 28, stateText: null, showOffline: false));
        row.AddChild(MakeAvatarSample("Bot · 28×28 + 庄", avatarId: 4, isBanker: true, botSize: 28, stateText: null, showOffline: false));

        // 2 个真人头像对照
        row.AddChild(MakeAvatarSample("真人 · 托管(托)", avatarId: 1, isBanker: false, botSize: 0, stateText: "托", showOffline: false));
        row.AddChild(MakeAvatarSample("真人 · 离线", avatarId: 5, isBanker: false, botSize: 0, stateText: null, showOffline: true));

        return panel;
    }

    private Control BuildControlsBar()
    {
        var panel = MakeCardPanel();
        var vbox = new VBoxContainer();
        vbox.AddThemeConstantOverride("separation", 8);
        panel.AddChild(vbox);

        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 14);
        row.Alignment = BoxContainer.AlignmentMode.Center;
        vbox.AddChild(row);

        row.AddChild(MakeActionButton("[1] 触发眼睛左右看", TriggerAllEyes));
        row.AddChild(MakeActionButton("[2] 触发眨眼", TriggerAllBlink));
        row.AddChild(MakeActionButton("[3] 触发天线晃动", TriggerAllAntenna));
        _toggleButton = MakeActionButton("[4] 暂停自动动画", ToggleAutoAnimate);
        row.AddChild(_toggleButton);

        _statusLabel = new Label
        {
            Text = "状态：自动微动运行中（各角标独立随机错峰）",
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _statusLabel.AddThemeFontSizeOverride("font_size", 14);
        _statusLabel.AddThemeColorOverride("font_color", new Color(0.86f, 0.94f, 0.89f, 0.92f));
        vbox.AddChild(_statusLabel);

        return panel;
    }

    private BotBadgeIcon CreateBadge(float size)
    {
        var badge = new BotBadgeIcon
        {
            CustomMinimumSize = new Vector2(size, size),
            Animate = _autoAnimate,
        };
        badge.Configure(_textures);
        _badges.Add(badge);
        return badge;
    }

    private Control MakeLayerPreview(string title, string texturePath)
    {
        var col = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        col.AddThemeConstantOverride("separation", 4);
        var box = MakeSlotBox(96, 96);
        var rect = new TextureRect
        {
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            Texture = _textures.Get(texturePath),
        };
        box.AddChild(rect);
        rect.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        col.AddChild(box);
        col.AddChild(MakeCaption(title));
        return col;
    }

    private Control MakeAvatarSample(
        string caption,
        ushort avatarId,
        bool isBanker,
        float botSize,
        string? stateText,
        bool showOffline)
    {
        var col = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        col.AddThemeConstantOverride("separation", 8);

        var avatarFrame = new Control
        {
            CustomMinimumSize = new Vector2(54, 54),
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        col.AddChild(avatarFrame);

        var avatar = new TextureRect
        {
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            Texture = _textures.GetAvatar(avatarId),
        };
        avatarFrame.AddChild(avatar);
        avatar.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        var border = new TextureRect
        {
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            Texture = _textures.Get("art/ui/ui_avatar_border.png"),
        };
        avatarFrame.AddChild(border);
        border.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        if (isBanker)
        {
            var banker = new TextureRect
            {
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                Texture = _textures.Get("art/ui/ui_blanker.png"),
            };
            avatarFrame.AddChild(banker);
            banker.SetAnchorsPreset(LayoutPreset.TopLeft);
            banker.OffsetLeft = -4;
            banker.OffsetTop = -4;
            banker.OffsetRight = 18;
            banker.OffsetBottom = 18;
        }

        if (botSize > 0f)
        {
            var bot = CreateBadge(botSize);
            avatarFrame.AddChild(bot);
            bot.SetAnchorsPreset(LayoutPreset.TopRight);
            bot.OffsetLeft = -botSize + 7f;
            bot.OffsetTop = -9f;
            bot.OffsetRight = 7f;
            bot.OffsetBottom = botSize - 9f;
        }

        if (stateText is not null)
        {
            var pill = new PanelContainer();
            pill.AddThemeStyleboxOverride("panel", new StyleBoxFlat
            {
                BgColor = new Color(0.08f, 0.16f, 0.12f, 0.88f),
                BorderColor = new Color(0.85f, 0.72f, 0.35f, 0.85f),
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
                Text = stateText,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            label.AddThemeFontSizeOverride("font_size", 13);
            label.AddThemeColorOverride("font_color", new Color(1.0f, 0.90f, 0.45f, 1f));
            label.AddThemeColorOverride("font_outline_color", Colors.Black);
            label.AddThemeConstantOverride("outline_size", 3);
            pill.AddChild(label);
            avatarFrame.AddChild(pill);
            pill.SetAnchorsPreset(LayoutPreset.BottomRight);
            pill.OffsetLeft = -34;
            pill.OffsetTop = -20;
            pill.OffsetRight = 4;
            pill.OffsetBottom = 2;
        }

        if (showOffline)
        {
            var offline = new TextureRect
            {
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                Texture = _textures.Get("art/ui/ui_offline_flag.png"),
            };
            avatarFrame.AddChild(offline);
            offline.SetAnchorsPreset(LayoutPreset.BottomRight);
            offline.OffsetLeft = -34;
            offline.OffsetTop = -20;
            offline.OffsetRight = 4;
            offline.OffsetBottom = 2;
        }

        var nameBg = new TextureRect
        {
            CustomMinimumSize = new Vector2(82, 22),
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.Scale,
            Texture = _textures.Get("art/ui/ui_avatar_name_bg.png"),
        };
        col.AddChild(nameBg);

        var nameLabel = new Label
        {
            Text = caption,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        nameLabel.AddThemeFontSizeOverride("font_size", 11);
        nameLabel.AddThemeColorOverride("font_color", new Color(0.95f, 0.96f, 0.92f, 1f));
        nameBg.AddChild(nameLabel);
        nameLabel.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        return col;
    }

    private void TriggerAllEyes()
    {
        foreach (BotBadgeIcon badge in _badges)
        {
            badge.TriggerEyeLook();
        }

        SetStatus("状态：已触发眼睛左右看");
    }

    private void TriggerAllBlink()
    {
        foreach (BotBadgeIcon badge in _badges)
        {
            badge.TriggerBlink();
        }

        SetStatus("状态：已触发眨眼");
    }

    private void TriggerAllAntenna()
    {
        foreach (BotBadgeIcon badge in _badges)
        {
            badge.TriggerAntennaSway();
        }

        SetStatus("状态：已触发天线阻尼晃动");
    }

    private void ToggleAutoAnimate()
    {
        _autoAnimate = !_autoAnimate;
        foreach (BotBadgeIcon badge in _badges)
        {
            badge.Animate = _autoAnimate;
        }

        if (_toggleButton is not null)
        {
            _toggleButton.Text = _autoAnimate ? "[4] 暂停自动动画" : "[4] 恢复自动动画";
        }

        SetStatus(_autoAnimate ? "状态：自动微动运行中（各角标独立随机错峰）" : "状态：已暂停并复位");
    }

    private void SetStatus(string text)
    {
        if (_statusLabel is not null)
        {
            _statusLabel.Text = text;
        }
    }

    private static Label MakeTitle(string text)
    {
        var label = new Label
        {
            Text = text,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        label.AddThemeFontSizeOverride("font_size", 24);
        label.AddThemeColorOverride("font_color", new Color(0.99f, 0.94f, 0.72f, 1f));
        label.AddThemeColorOverride("font_outline_color", new Color(0.03f, 0.10f, 0.07f, 0.95f));
        label.AddThemeConstantOverride("outline_size", 4);
        return label;
    }

    private static Label MakeSectionLabel(string text)
    {
        var label = new Label
        {
            Text = text,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        label.AddThemeFontSizeOverride("font_size", 16);
        label.AddThemeColorOverride("font_color", new Color(0.95f, 0.96f, 0.90f, 1f));
        return label;
    }

    private static Label MakeCaption(string text)
    {
        var label = new Label
        {
            Text = text,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        label.AddThemeFontSizeOverride("font_size", 13);
        label.AddThemeColorOverride("font_color", new Color(0.84f, 0.92f, 0.87f, 0.92f));
        return label;
    }

    private static PanelContainer MakeCardPanel()
    {
        var panel = new PanelContainer();
        panel.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.04f, 0.16f, 0.12f, 0.68f),
            BorderColor = new Color(0.75f, 0.66f, 0.38f, 0.48f),
            BorderWidthLeft = 1,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = 12,
            CornerRadiusTopRight = 12,
            CornerRadiusBottomLeft = 12,
            CornerRadiusBottomRight = 12,
            ContentMarginLeft = 24,
            ContentMarginRight = 24,
            ContentMarginTop = 16,
            ContentMarginBottom = 16,
        });
        return panel;
    }

    private static Panel MakeSlotBox(float w, float h)
    {
        var box = new Panel
        {
            CustomMinimumSize = new Vector2(w, h),
        };
        box.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.06f, 0.25f, 0.18f, 0.85f),
            BorderColor = new Color(0.85f, 0.78f, 0.52f, 0.32f),
            BorderWidthLeft = 1,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = 10,
            CornerRadiusTopRight = 10,
            CornerRadiusBottomLeft = 10,
            CornerRadiusBottomRight = 10,
        });
        return box;
    }

    private static Button MakeActionButton(string text, Action onPressed)
    {
        var btn = new Button
        {
            Text = text,
            CustomMinimumSize = new Vector2(150, 38),
        };
        btn.Pressed += onPressed;
        return btn;
    }
}
