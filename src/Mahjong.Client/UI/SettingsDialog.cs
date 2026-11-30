using Godot;
using Mahjong.Client.Audio;
using Mahjong.Client.Settings;
using Mahjong.Client.View;
using Mahjong.Core.Content;
using Mahjong.Session.Settings;

namespace Mahjong.Client.UI;

/// <summary>
/// 设置弹窗：音乐/音效开关、主音量与音效音量、语音性别、昵称与 18 个头像。
/// 任一控件改动立即经 <see cref="ClientSettings.Update"/> 生效并落盘。
/// 由 <see cref="Open"/> 挂到调用方所在树的独立 CanvasLayer 上，作为全屏模态；关闭即释放。
/// </summary>
public partial class SettingsDialog : Control
{
    /// <summary>场景路径。</summary>
    public const string ScenePath = "res://UI/SettingsDialog.tscn";

    private const int DialogLayer = 100;
    private const int AvatarCellSize = 62;

    private static readonly Color StateOnColor = new(0.322f, 0.820f, 0.588f, 1f);
    private static readonly Color StateOffColor = new(0.520f, 0.630f, 0.590f, 1f);
    private static readonly Color ActiveSegText = new(0.140f, 0.095f, 0.030f, 1f);
    private static readonly Color InactiveSegText = new(0.760f, 0.840f, 0.810f, 1f);

    private readonly TileTextureCatalog _textures = new();
    private readonly Dictionary<ushort, AvatarCell> _avatarCells = new();
    private bool _populating;
    private CanvasLayer? _layer;

    private StyleBoxFlat _avatarNormalStyle = null!;
    private StyleBoxFlat _avatarHoverStyle = null!;
    private StyleBoxFlat _avatarSelectedStyle = null!;
    private StyleBoxFlat _segActiveStyle = null!;
    private StyleBoxFlat _segInactiveStyle = null!;
    private StyleBoxFlat _segHoverStyle = null!;

    /// <summary>头像单元节点，下标即头像编号（1–18）；供核验与测试选取。</summary>
    public IReadOnlyDictionary<ushort, Control> AvatarBorders => _avatarCells.ToDictionary(kv => kv.Key, kv => (Control)kv.Value.Root);

    /// <summary>
    /// 在 <paramref name="host"/> 所在场景树顶层打开弹窗；已无法实例化时返回 null。
    /// </summary>
    public static SettingsDialog? Open(Node host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var scene = ResourceLoader.Load<PackedScene>(ScenePath);
        if (scene?.Instantiate() is not SettingsDialog dialog)
        {
            GD.PushError($"cannot instantiate {ScenePath}");
            return null;
        }

        dialog._layer = new CanvasLayer { Layer = DialogLayer, Name = "SettingsDialogLayer" };
        dialog._layer.AddChild(dialog);
        host.GetTree().Root.AddChild(dialog._layer);
        return dialog;
    }

    public override void _Ready()
    {
        UiFont.Apply(this);
        InitControlStyles();
        BuildAvatarGrid();

        GetNode<Label>("%VersionLabel").Text = "版本 " + ProjectSettings.GetSetting("application/config/version", "dev");
        Refresh(ClientSettings.Current, immediate: true);

        GetNode<ToggleSwitch>("%MusicToggle").Toggled += on => Change(s => s with { MusicOn = on }, click: true);
        GetNode<ToggleSwitch>("%SoundToggle").Toggled += on => Change(s => s with { SoundOn = on }, click: true);
        GetNode<HSlider>("%MasterSlider").ValueChanged += v => Change(s => s with { MasterVolume = (float)v / 100f });
        GetNode<HSlider>("%SfxSlider").ValueChanged += v => Change(s => s with { SfxVolume = (float)v / 100f });
        GetNode<Button>("%FemaleButton").Pressed += () => Change(s => s with { VoiceGender = ClientSettingsData.FemaleVoice }, click: true);
        GetNode<Button>("%MaleButton").Pressed += () => Change(s => s with { VoiceGender = ClientSettingsData.MaleVoice }, click: true);

        LineEdit name = GetNode<LineEdit>("%NameInput");
        name.TextSubmitted += _ => CommitName();
        name.FocusExited += CommitName;
        GetNode<Button>("%RandomNameButton").Pressed += OnRandomNamePressed;
        GetNode<Button>("%CloseButton").Pressed += Close;

        PlayOpenAnimation();
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (@event.IsActionPressed("ui_cancel"))
        {
            GetViewport().SetInputAsHandled();
            Close();
        }
    }

    /// <summary>提交昵称并关闭弹窗、释放所在层。</summary>
    public void Close()
    {
        CommitName();
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        (_layer as Node ?? this).QueueFree();
    }

    private void InitControlStyles()
    {
        // 关闭按钮：圆形深玉底，悬停暖红。
        Button close = GetNode<Button>("%CloseButton");
        close.AddThemeStyleboxOverride("normal", MakeBox(new Color(0.15f, 0.27f, 0.23f, 1f), new Color(0.32f, 0.48f, 0.43f, 0.8f), 1, 19));
        close.AddThemeStyleboxOverride("hover", MakeBox(new Color(0.76f, 0.28f, 0.28f, 1f), new Color(0.95f, 0.55f, 0.55f, 0.9f), 1, 19));
        close.AddThemeStyleboxOverride("pressed", MakeBox(new Color(0.62f, 0.21f, 0.21f, 1f), new Color(0.85f, 0.45f, 0.45f, 0.9f), 1, 19));
        close.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());

        // 滑条：清晰圆角轨道 + 翡翠填充 + 矢量抗锯齿圆钮。
        StyleBoxFlat sliderTrack = MakeBox(new Color(0.055f, 0.110f, 0.094f, 1f), new Color(0.19f, 0.33f, 0.28f, 0.9f), 1, 6, 0, 6);
        StyleBoxFlat sliderFill = MakeBox(new Color(0.20f, 0.72f, 0.48f, 1f), new Color(0.32f, 0.84f, 0.60f, 0.8f), 1, 6, 0, 6);
        StyleBoxFlat sliderFillHi = MakeBox(new Color(0.28f, 0.81f, 0.56f, 1f), new Color(0.45f, 0.92f, 0.68f, 0.9f), 1, 6, 0, 6);
        ImageTexture grabber = CreateKnobTexture(24, new Color(0.98f, 0.97f, 0.93f, 1f), new Color(0.84f, 0.67f, 0.34f, 1f));
        ImageTexture grabberHi = CreateKnobTexture(26, new Color(1f, 0.99f, 0.96f, 1f), new Color(0.96f, 0.80f, 0.42f, 1f));
        foreach (HSlider slider in new[] { GetNode<HSlider>("%MasterSlider"), GetNode<HSlider>("%SfxSlider") })
        {
            slider.AddThemeStyleboxOverride("slider", sliderTrack);
            slider.AddThemeStyleboxOverride("grabber_area", sliderFill);
            slider.AddThemeStyleboxOverride("grabber_area_highlight", sliderFillHi);
            slider.AddThemeIconOverride("grabber", grabber);
            slider.AddThemeIconOverride("grabber_highlight", grabberHi);
        }

        // 语音分段按钮样式。
        _segActiveStyle = MakeBox(new Color(0.86f, 0.66f, 0.28f, 1f), new Color(0.96f, 0.82f, 0.48f, 0.9f), 1, 7);
        _segInactiveStyle = MakeBox(new Color(0f, 0f, 0f, 0f), Colors.Transparent, 0, 7);
        _segHoverStyle = MakeBox(new Color(0.16f, 0.28f, 0.24f, 0.9f), Colors.Transparent, 0, 7);

        // 昵称输入框样式与右侧随机骰子按钮样式。
        LineEdit name = GetNode<LineEdit>("%NameInput");
        name.AddThemeStyleboxOverride("normal", MakeBox(new Color(0.063f, 0.125f, 0.106f, 1f), new Color(0.22f, 0.37f, 0.32f, 0.9f), 1, 8, 12, 6));
        name.AddThemeStyleboxOverride("focus", MakeBox(new Color(0.075f, 0.145f, 0.122f, 1f), new Color(0.90f, 0.74f, 0.40f, 1f), 2, 8, 12, 6));

        Button randomBtn = GetNode<Button>("%RandomNameButton");
        randomBtn.AddThemeStyleboxOverride("normal", MakeBox(new Color(0.11f, 0.22f, 0.185f, 1f), new Color(0.28f, 0.45f, 0.39f, 0.9f), 1, 8));
        randomBtn.AddThemeStyleboxOverride("hover", MakeBox(new Color(0.16f, 0.30f, 0.25f, 1f), new Color(0.90f, 0.74f, 0.40f, 0.95f), 1, 8));
        randomBtn.AddThemeStyleboxOverride("pressed", MakeBox(new Color(0.08f, 0.17f, 0.14f, 1f), new Color(0.96f, 0.80f, 0.42f, 1f), 1, 8));
        randomBtn.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());

        // 左侧当前头像预览框：白底圆角卡片 + 金边。
        PanelContainer preview = GetNode<PanelContainer>("%PreviewFrame");
        preview.AddThemeStyleboxOverride("panel", MakeBox(new Color(0.99f, 0.985f, 0.965f, 1f), new Color(0.90f, 0.74f, 0.40f, 1f), 2, 12, 4, 4));

        // 头像格子三态样式：白底圆角贴纸卡，避免白底方图生硬浮在背景上。
        _avatarNormalStyle = MakeBox(new Color(0.985f, 0.985f, 0.980f, 1f), new Color(0.18f, 0.31f, 0.27f, 0.9f), 2, 10, 4, 4);
        _avatarHoverStyle = MakeBox(new Color(1f, 1f, 1f, 1f), new Color(0.40f, 0.84f, 0.63f, 1f), 2, 10, 4, 4);
        _avatarSelectedStyle = MakeBox(new Color(1f, 0.992f, 0.960f, 1f), new Color(0.96f, 0.78f, 0.32f, 1f), 3, 10, 4, 4);
        _avatarSelectedStyle.ShadowColor = new Color(0.96f, 0.78f, 0.32f, 0.35f);
        _avatarSelectedStyle.ShadowSize = 6;
    }

    private void BuildAvatarGrid()
    {
        GridContainer grid = GetNode<GridContainer>("%AvatarGrid");
        StyleBoxFlat badgeStyle = MakeBox(new Color(0.94f, 0.75f, 0.28f, 1f), new Color(0.10f, 0.19f, 0.16f, 1f), 2, 10);

        for (ushort id = TileArtPaths.MinAvatarId; id <= TileArtPaths.MaxAvatarId; id++)
        {
            ushort captured = id;
            var card = new PanelContainer
            {
                Name = "Avatar" + id.ToString("D2"),
                CustomMinimumSize = new Vector2(AvatarCellSize, AvatarCellSize),
                MouseDefaultCursorShape = CursorShape.PointingHand,
            };
            card.AddThemeStyleboxOverride("panel", _avatarNormalStyle);

            var art = new TextureRect
            {
                Name = "Art",
                Texture = _textures.GetAvatar(id),
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            card.AddChild(art);

            // 右下角选中对勾徽章，替代旧版黑灰高光贴图。
            var badgeAnchor = new Control { Name = "BadgeAnchor", MouseFilter = MouseFilterEnum.Ignore };
            var badge = new PanelContainer
            {
                Name = "CheckBadge",
                CustomMinimumSize = new Vector2(20, 20),
                MouseFilter = MouseFilterEnum.Ignore,
                Visible = false,
            };
            badge.AddThemeStyleboxOverride("panel", badgeStyle);
            badge.SetAnchorsAndOffsetsPreset(LayoutPreset.BottomRight);
            badge.OffsetLeft = -18;
            badge.OffsetTop = -18;
            badge.OffsetRight = 2;
            badge.OffsetBottom = 2;

            var check = new Label
            {
                Text = "✓",
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            check.AddThemeColorOverride("font_color", new Color(0.12f, 0.08f, 0.02f, 1f));
            check.AddThemeFontSizeOverride("font_size", 13);
            badge.AddChild(check);
            badgeAnchor.AddChild(badge);
            card.AddChild(badgeAnchor);

            var hit = new Button
            {
                Name = "Hit",
                Flat = true,
                FocusMode = FocusModeEnum.None,
                MouseDefaultCursorShape = CursorShape.PointingHand,
            };
            hit.AddThemeStyleboxOverride("normal", new StyleBoxEmpty());
            hit.AddThemeStyleboxOverride("hover", new StyleBoxEmpty());
            hit.AddThemeStyleboxOverride("pressed", new StyleBoxEmpty());
            hit.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());
            hit.Pressed += () => Change(s => s with { AvatarId = captured }, click: true);
            hit.MouseEntered += () => UpdateCellVisual(captured, hovered: true);
            hit.MouseExited += () => UpdateCellVisual(captured, hovered: false);
            card.AddChild(hit);

            grid.AddChild(card);
            _avatarCells[id] = new AvatarCell(card, badge);
        }
    }

    private void OnRandomNamePressed()
    {
        string next = PlayerNamePool.PickRandom(exclude: ClientSettings.Current.PlayerName);
        GetNode<LineEdit>("%NameInput").Text = next;
        ClientSettings.Update(s => s with { PlayerName = next });
        AudioManager.Instance?.PlaySfx(SfxKind.Dice);

        TextureRect dice = GetNode<TextureRect>("%DiceIcon");
        dice.RotationDegrees = 0f;
        Tween spin = CreateTween();
        spin.SetEase(Tween.EaseType.Out);
        spin.SetTrans(Tween.TransitionType.Back);
        spin.TweenProperty(dice, "rotation_degrees", 360f, 0.28f);
    }

    private void CommitName()
    {
        string text = GetNode<LineEdit>("%NameInput").Text;
        if (text != ClientSettings.Current.PlayerName)
        {
            Change(s => s with { PlayerName = text });
        }
    }

    private void Change(Func<ClientSettingsData, ClientSettingsData> change, bool click = false)
    {
        if (_populating)
        {
            return;
        }

        ClientSettings.Update(change);
        if (click)
        {
            AudioManager.Instance?.PlaySfx(SfxKind.Button);
        }

        Refresh(ClientSettings.Current, immediate: false);
    }

    private void Refresh(ClientSettingsData settings, bool immediate)
    {
        _populating = true;

        ToggleSwitch musicToggle = GetNode<ToggleSwitch>("%MusicToggle");
        ToggleSwitch soundToggle = GetNode<ToggleSwitch>("%SoundToggle");
        if (immediate)
        {
            musicToggle.SyncPressed(settings.MusicOn);
            soundToggle.SyncPressed(settings.SoundOn);
        }
        else
        {
            musicToggle.SetPressedNoSignal(settings.MusicOn);
            soundToggle.SetPressedNoSignal(settings.SoundOn);
        }

        UpdateToggleStateLabel("%MusicState", settings.MusicOn);
        UpdateToggleStateLabel("%SoundState", settings.SoundOn);

        int masterPercent = (int)Math.Round(settings.MasterVolume * 100f);
        int sfxPercent = (int)Math.Round(settings.SfxVolume * 100f);
        GetNode<HSlider>("%MasterSlider").SetValueNoSignal(masterPercent);
        GetNode<HSlider>("%SfxSlider").SetValueNoSignal(sfxPercent);
        GetNode<Label>("%MasterValue").Text = masterPercent + "%";
        GetNode<Label>("%SfxValue").Text = sfxPercent + "%";
        GetNode<Control>("%SfxBlock").Modulate = settings.SoundOn ? Colors.White : new Color(1f, 1f, 1f, 0.52f);

        bool isMale = settings.VoiceGender == ClientSettingsData.MaleVoice;
        StyleSegment(GetNode<Button>("%FemaleButton"), !isMale);
        StyleSegment(GetNode<Button>("%MaleButton"), isMale);

        LineEdit name = GetNode<LineEdit>("%NameInput");
        if (!name.HasFocus())
        {
            name.Text = settings.PlayerName;
        }

        GetNode<TextureRect>("%PreviewAvatar").Texture = _textures.GetAvatar(settings.AvatarId);
        foreach (ushort id in _avatarCells.Keys)
        {
            UpdateCellVisual(id, hovered: false);
        }

        _populating = false;
    }

    private void UpdateToggleStateLabel(string path, bool on)
    {
        Label label = GetNode<Label>(path);
        label.Text = on ? "开启" : "关闭";
        label.AddThemeColorOverride("font_color", on ? StateOnColor : StateOffColor);
    }

    private void StyleSegment(Button button, bool active)
    {
        button.AddThemeStyleboxOverride("normal", active ? _segActiveStyle : _segInactiveStyle);
        button.AddThemeStyleboxOverride("hover", active ? _segActiveStyle : _segHoverStyle);
        button.AddThemeStyleboxOverride("pressed", active ? _segActiveStyle : _segHoverStyle);
        button.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());
        Color text = active ? ActiveSegText : InactiveSegText;
        button.AddThemeColorOverride("font_color", text);
        button.AddThemeColorOverride("font_hover_color", active ? ActiveSegText : Colors.White);
        button.AddThemeColorOverride("font_pressed_color", text);
    }

    private void UpdateCellVisual(ushort id, bool hovered)
    {
        if (!_avatarCells.TryGetValue(id, out AvatarCell? cell))
        {
            return;
        }

        bool selected = id == ClientSettings.Current.AvatarId;
        cell.Root.AddThemeStyleboxOverride("panel", selected ? _avatarSelectedStyle : hovered ? _avatarHoverStyle : _avatarNormalStyle);
        cell.Badge.Visible = selected;
    }

    private void PlayOpenAnimation()
    {
        PanelContainer panel = GetNode<PanelContainer>("%Panel");
        ColorRect dimmer = GetNode<ColorRect>("%Dimmer");
        panel.Modulate = new Color(1f, 1f, 1f, 0f);
        dimmer.Modulate = new Color(1f, 1f, 1f, 0f);
        Tween tween = CreateTween();
        tween.SetParallel(true);
        tween.SetEase(Tween.EaseType.Out);
        tween.SetTrans(Tween.TransitionType.Cubic);
        tween.TweenProperty(dimmer, "modulate:a", 1f, 0.14f);
        tween.TweenProperty(panel, "modulate:a", 1f, 0.16f);
    }

    private static StyleBoxFlat MakeBox(
        Color bg,
        Color border,
        int borderWidth,
        int radius,
        int padH = 0,
        int padV = 0)
    {
        var style = new StyleBoxFlat
        {
            BgColor = bg,
            BorderColor = border,
            ContentMarginLeft = padH,
            ContentMarginRight = padH,
            ContentMarginTop = padV,
            ContentMarginBottom = padV,
            CornerDetail = 8,
        };
        style.SetBorderWidthAll(borderWidth);
        style.SetCornerRadiusAll(radius);
        return style;
    }

    /// <summary>生成抗锯齿圆形滑条手柄贴图，高分屏下保持边缘锐利。</summary>
    private static ImageTexture CreateKnobTexture(int size, Color fill, Color ring)
    {
        var image = Image.CreateEmpty(size, size, false, Image.Format.Rgba8);
        float center = (size - 1) * 0.5f;
        float outer = size * 0.5f - 1f;
        float inner = outer - 2.4f;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = x - center;
                float dy = y - center;
                float dist = MathF.Sqrt(dx * dx + dy * dy);
                if (dist > outer + 1f)
                {
                    image.SetPixel(x, y, Colors.Transparent);
                }
                else if (dist > inner)
                {
                    float alpha = Math.Clamp(outer + 0.5f - dist, 0f, 1f);
                    image.SetPixel(x, y, new Color(ring.R, ring.G, ring.B, ring.A * alpha));
                }
                else
                {
                    float blend = Math.Clamp(dist - (inner - 1f), 0f, 1f);
                    image.SetPixel(x, y, fill.Lerp(ring, blend));
                }
            }
        }

        return ImageTexture.CreateFromImage(image);
    }

    private sealed record AvatarCell(PanelContainer Root, Control Badge);
}
