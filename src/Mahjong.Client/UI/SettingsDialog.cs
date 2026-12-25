using System.Globalization;
using Godot;
using Mahjong.Client.Audio;
using Mahjong.Client.Network;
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

    /// <summary>设置弹窗关闭时触发（供主界面在关闭设置后重新探活公网服务器）。</summary>
    public static event Action? Closed;

    private const int DialogLayer = 100;
    private const int AvatarCellSize = 62;

    private static readonly Color StateOnColor = new(0.106f, 0.478f, 0.345f, 1f);
    private static readonly Color StateOffColor = new(0.450f, 0.545f, 0.510f, 1f);
    private static readonly Color ActiveSegText = Colors.White;
    private static readonly Color InactiveSegText = new(0.208f, 0.388f, 0.322f, 1f);

    private readonly TileTextureCatalog _textures = new();
    private readonly Dictionary<ushort, AvatarCell> _avatarCells = new();
    private bool _populating;
    private CanvasLayer? _layer;
    private CancellationTokenSource? _probeCts;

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

        LineEdit gamePort = GetNode<LineEdit>("%GamePortInput");
        gamePort.TextSubmitted += _ => CommitPorts();
        gamePort.FocusExited += CommitPorts;

        LineEdit discoveryPort = GetNode<LineEdit>("%DiscoveryPortInput");
        discoveryPort.TextSubmitted += _ => CommitPorts();
        discoveryPort.FocusExited += CommitPorts;

        LineEdit publicServer = GetNode<LineEdit>("%PublicServerInput");
        publicServer.TextSubmitted += _ => CommitPublicServer();
        publicServer.FocusExited += () => CommitPublicServer();

        GetNode<Button>("%TestServerButton").Pressed += OnTestServerPressed;
        GetNode<Button>("%RandomNameButton").Pressed += OnRandomNamePressed;
        GetNode<Button>("%CloseButton").Pressed += Close;

        UpdateServerStatus(
            string.IsNullOrEmpty(ClientSettings.Current.PublicServerUrl) ? "未配置" : "待测试",
            StateOffColor);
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

    public override void _ExitTree()
    {
        _probeCts?.Cancel();
        _probeCts?.Dispose();
        _probeCts = null;
    }

    /// <summary>提交昵称与网络配置并关闭弹窗、释放所在层。</summary>
    public void Close()
    {
        CommitName();
        CommitPorts();
        CommitPublicServer();
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        Closed?.Invoke();
        (_layer as Node ?? this).QueueFree();
    }

    private void InitControlStyles()
    {
        // 关闭按钮：统一风格珊瑚红圆形关闭图标按钮。
        Button close = GetNode<Button>("%CloseButton");
        Texture2D? closeTex = _textures.Get("art/ui/ui_btn_close.png");
        if (closeTex is not null)
        {
            close.Text = string.Empty;
            close.AddThemeStyleboxOverride("normal", new StyleBoxTexture { Texture = closeTex });
            close.AddThemeStyleboxOverride("hover", new StyleBoxTexture { Texture = closeTex, ModulateColor = new Color(1.12f, 1.12f, 1.10f, 1f) });
            close.AddThemeStyleboxOverride("pressed", new StyleBoxTexture { Texture = closeTex, ModulateColor = new Color(0.86f, 0.86f, 0.86f, 1f) });
        }
        else
        {
            close.AddThemeStyleboxOverride("normal", MakeBox(new Color(1f, 1f, 1f, 0.16f), new Color(1f, 1f, 1f, 0.28f), 1, 19));
            close.AddThemeStyleboxOverride("hover", MakeBox(new Color(0.910f, 0.329f, 0.267f, 1f), new Color(1f, 0.85f, 0.82f, 0.9f), 1, 19));
            close.AddThemeStyleboxOverride("pressed", MakeBox(new Color(0.788f, 0.239f, 0.184f, 1f), new Color(1f, 0.85f, 0.82f, 0.9f), 1, 19));
        }
        close.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());

        // 滑条：轨道与填充取自 MahjongTheme.tres，仅挂载抗锯齿圆钮。
        ImageTexture grabber = CreateKnobTexture(24, Colors.White, new Color(0.106f, 0.478f, 0.345f, 1f));
        ImageTexture grabberHi = CreateKnobTexture(26, Colors.White, new Color(0.400f, 0.890f, 0.933f, 1f));
        foreach (HSlider slider in new[] { GetNode<HSlider>("%MasterSlider"), GetNode<HSlider>("%SfxSlider") })
        {
            slider.AddThemeIconOverride("grabber", grabber);
            slider.AddThemeIconOverride("grabber_highlight", grabberHi);
        }

        // 语音分段按钮样式。
        _segActiveStyle = MakeBox(new Color(0.106f, 0.478f, 0.345f, 1f), new Color(0.067f, 0.420f, 0.294f, 1f), 1, 8);
        _segInactiveStyle = MakeBox(new Color(0.937f, 0.969f, 0.953f, 1f), new Color(0.816f, 0.902f, 0.863f, 1f), 1, 8);
        _segHoverStyle = MakeBox(new Color(0.878f, 0.945f, 0.922f, 1f), new Color(0.400f, 0.890f, 0.933f, 0.9f), 1, 8);

        // 随机骰子按钮样式。
        Button randomBtn = GetNode<Button>("%RandomNameButton");
        randomBtn.AddThemeStyleboxOverride("normal", MakeBox(new Color(0.106f, 0.478f, 0.345f, 1f), new Color(0.067f, 0.420f, 0.294f, 1f), 1, 10));
        randomBtn.AddThemeStyleboxOverride("hover", MakeBox(new Color(0.145f, 0.569f, 0.416f, 1f), new Color(0.400f, 0.890f, 0.933f, 0.95f), 1, 10));
        randomBtn.AddThemeStyleboxOverride("pressed", MakeBox(new Color(0.078f, 0.380f, 0.275f, 1f), new Color(0.067f, 0.420f, 0.294f, 1f), 1, 10));
        randomBtn.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());

        // 左侧当前头像预览框：白底圆角卡片 + 冰青边框。
        PanelContainer preview = GetNode<PanelContainer>("%PreviewFrame");
        preview.AddThemeStyleboxOverride("panel", MakeBox(Colors.White, new Color(0.400f, 0.890f, 0.933f, 1f), 3, 12, 4, 4));

        // 头像格子三态样式：瓷白卡 + 冰青选中框。
        _avatarNormalStyle = MakeBox(new Color(0.955f, 0.975f, 0.968f, 1f), new Color(0.831f, 0.902f, 0.871f, 1f), 1, 10, 4, 4);
        _avatarHoverStyle = MakeBox(Colors.White, new Color(0.400f, 0.890f, 0.933f, 0.85f), 2, 10, 4, 4);
        _avatarSelectedStyle = MakeBox(new Color(0.914f, 0.988f, 0.996f, 1f), new Color(0.400f, 0.890f, 0.933f, 1f), 3, 10, 4, 4);
        _avatarSelectedStyle.ShadowColor = new Color(0.400f, 0.890f, 0.933f, 0.38f);
        _avatarSelectedStyle.ShadowSize = 6;
    }

    private void BuildAvatarGrid()
    {
        GridContainer grid = GetNode<GridContainer>("%AvatarGrid");
        StyleBoxFlat badgeStyle = MakeBox(new Color(0.106f, 0.478f, 0.345f, 1f), Colors.White, 2, 10);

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
            check.AddThemeColorOverride("font_color", Colors.White);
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

    private void CommitPorts()
    {
        LineEdit gamePortInput = GetNode<LineEdit>("%GamePortInput");
        LineEdit discoveryPortInput = GetNode<LineEdit>("%DiscoveryPortInput");
        ClientSettingsData current = ClientSettings.Current;

        int nextGamePort = TryParsePort(gamePortInput.Text, out int parsedGame)
            ? parsedGame
            : current.LanGamePort;
        int nextDiscoveryPort = TryParsePort(discoveryPortInput.Text, out int parsedDiscovery)
            ? parsedDiscovery
            : current.LanDiscoveryPort;

        if (nextGamePort != current.LanGamePort || nextDiscoveryPort != current.LanDiscoveryPort)
        {
            Change(s => s with { LanGamePort = nextGamePort, LanDiscoveryPort = nextDiscoveryPort });
            return;
        }

        gamePortInput.Text = current.LanGamePort.ToString(CultureInfo.InvariantCulture);
        discoveryPortInput.Text = current.LanDiscoveryPort.ToString(CultureInfo.InvariantCulture);
    }

    private static bool TryParsePort(string text, out int port) =>
        int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port)
        && port is >= ClientSettingsData.MinPort and <= ClientSettingsData.MaxPort;

    private bool CommitPublicServer()
    {
        LineEdit input = GetNode<LineEdit>("%PublicServerInput");
        if (!ClientSettingsData.TryNormalizePublicServerUrl(input.Text, out string normalized))
        {
            UpdateServerStatus("地址格式无效", new Color(0.78f, 0.24f, 0.20f, 1f));
            return false;
        }

        if (input.Text != normalized)
        {
            input.Text = normalized;
        }

        if (normalized != ClientSettings.Current.PublicServerUrl)
        {
            Change(s => s with { PublicServerUrl = normalized });
        }

        if (string.IsNullOrEmpty(normalized))
        {
            UpdateServerStatus("未配置", StateOffColor);
        }

        return true;
    }

    private void OnTestServerPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        if (!CommitPublicServer())
        {
            return;
        }

        string url = ClientSettings.Current.PublicServerUrl;
        if (string.IsNullOrEmpty(url))
        {
            UpdateServerStatus("未配置", StateOffColor);
            return;
        }

        _probeCts?.Cancel();
        _probeCts?.Dispose();
        var cts = new CancellationTokenSource();
        _probeCts = cts;
        Button testButton = GetNode<Button>("%TestServerButton");
        testButton.Disabled = true;
        UpdateServerStatus("检测中…", StateOffColor);

        _ = Task.Run(async () =>
        {
            (bool reachable, string message, _) = await PublicServerClient.CheckHealthAsync(url, cts.Token).ConfigureAwait(false);
            Callable.From(() =>
            {
                if (!GodotObject.IsInstanceValid(this) || cts.IsCancellationRequested)
                {
                    return;
                }

                testButton.Disabled = false;
                UpdateServerStatus(
                    message,
                    reachable ? StateOnColor : new Color(0.78f, 0.24f, 0.20f, 1f));
            }).CallDeferred();
        });
    }

    private void UpdateServerStatus(string text, Color color)
    {
        Label label = GetNode<Label>("%ServerStatusLabel");
        label.Text = text;
        label.AddThemeColorOverride("font_color", color);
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

        LineEdit gamePort = GetNode<LineEdit>("%GamePortInput");
        if (!gamePort.HasFocus())
        {
            gamePort.Text = settings.LanGamePort.ToString(CultureInfo.InvariantCulture);
        }

        LineEdit discoveryPort = GetNode<LineEdit>("%DiscoveryPortInput");
        if (!discoveryPort.HasFocus())
        {
            discoveryPort.Text = settings.LanDiscoveryPort.ToString(CultureInfo.InvariantCulture);
        }

        LineEdit publicServer = GetNode<LineEdit>("%PublicServerInput");
        if (!publicServer.HasFocus())
        {
            publicServer.Text = settings.PublicServerUrl;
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
        button.AddThemeColorOverride("font_hover_color", active ? ActiveSegText : new Color(0.067f, 0.420f, 0.294f, 1f));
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
