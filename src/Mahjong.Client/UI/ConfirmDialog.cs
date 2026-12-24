using Godot;
using Mahjong.Client.Audio;
using Mahjong.Client.View;
using Mahjong.Core.Content;

namespace Mahjong.Client.UI;

/// <summary>
/// 通用模态确认弹窗（NativeAOT 安全）：采用与 <see cref="SettingsDialog"/> 一致的
/// 翡翠标题栏 + 珍珠卡片样式，挂到顶层 <see cref="CanvasLayer"/>；同一时刻只打开一个实例。
/// </summary>
public partial class ConfirmDialog : Control
{
    private const string ThemePath = "res://Theme/MahjongTheme.tres";
    private const string LayerName = "ConfirmDialogLayer";
    private const int DialogLayer = 110;

    private static readonly Color DimmerColor = new(0.025f, 0.11f, 0.085f, 0.62f);
    private static readonly Color MessageColor = new(0.094f, 0.220f, 0.173f, 1f);

    private CanvasLayer? _layer;
    private ColorRect _dimmer = null!;
    private PanelContainer _panel = null!;
    private Action? _onConfirm;

    /// <summary>
    /// 在 <paramref name="host"/> 所在场景树顶层打开确认弹窗；若已存在则不重复创建。
    /// </summary>
    public static void Open(
        Node host,
        string title,
        string message,
        string confirmText,
        string cancelText,
        Action onConfirm)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(onConfirm);

        Window root = host.GetTree().Root;
        if (root.GetNodeOrNull<CanvasLayer>(LayerName) is not null)
        {
            return;
        }

        var dialog = new ConfirmDialog();
        dialog._onConfirm = onConfirm;
        dialog.BuildUi(title, message, confirmText, cancelText);

        var layer = new CanvasLayer { Layer = DialogLayer, Name = LayerName };
        dialog._layer = layer;
        layer.AddChild(dialog);
        root.AddChild(layer);
    }

    public override void _Ready()
    {
        UiFont.Apply(this);
        PlayOpenAnimation();
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (@event.IsActionPressed("ui_cancel"))
        {
            GetViewport().SetInputAsHandled();
            OnCancelPressed();
        }
    }

    private void BuildUi(string title, string message, string confirmText, string cancelText)
    {
        SetAnchorsPreset(LayoutPreset.FullRect);
        Theme = ResourceLoader.Load<Theme>(ThemePath);

        _dimmer = new ColorRect
        {
            Color = DimmerColor,
        };
        _dimmer.SetAnchorsPreset(LayoutPreset.FullRect);
        AddChild(_dimmer);

        var center = new CenterContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
        };
        center.SetAnchorsPreset(LayoutPreset.FullRect);
        AddChild(center);

        _panel = new PanelContainer
        {
            CustomMinimumSize = new Vector2(460, 0),
        };
        center.AddChild(_panel);

        var rootVBox = new VBoxContainer();
        rootVBox.AddThemeConstantOverride("separation", 0);
        _panel.AddChild(rootVBox);

        var headerBar = new PanelContainer
        {
            CustomMinimumSize = new Vector2(0, 56),
            ThemeTypeVariation = "EmeraldHeader",
        };
        rootVBox.AddChild(headerBar);

        var titleLabel = new Label
        {
            Text = title,
            ThemeTypeVariation = "TitleLabel",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        titleLabel.AddThemeColorOverride("font_color", Colors.White);
        titleLabel.AddThemeFontSizeOverride("font_size", 26);
        headerBar.AddChild(titleLabel);

        var bodyMargin = new MarginContainer();
        bodyMargin.AddThemeConstantOverride("margin_left", 28);
        bodyMargin.AddThemeConstantOverride("margin_top", 24);
        bodyMargin.AddThemeConstantOverride("margin_right", 28);
        bodyMargin.AddThemeConstantOverride("margin_bottom", 22);
        rootVBox.AddChild(bodyMargin);

        var bodyVBox = new VBoxContainer();
        bodyVBox.AddThemeConstantOverride("separation", 22);
        bodyMargin.AddChild(bodyVBox);

        var messageLabel = new Label
        {
            Text = message,
            HorizontalAlignment = HorizontalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        messageLabel.AddThemeColorOverride("font_color", MessageColor);
        messageLabel.AddThemeFontSizeOverride("font_size", 20);
        bodyVBox.AddChild(messageLabel);

        var buttons = new HBoxContainer
        {
            Alignment = BoxContainer.AlignmentMode.Center,
        };
        buttons.AddThemeConstantOverride("separation", 16);
        bodyVBox.AddChild(buttons);

        var cancelButton = new Button
        {
            Text = cancelText,
            CustomMinimumSize = new Vector2(148, 46),
            ThemeTypeVariation = "PearlButton",
            FocusMode = FocusModeEnum.None,
            MouseDefaultCursorShape = CursorShape.PointingHand,
        };
        cancelButton.AddThemeFontSizeOverride("font_size", 20);
        cancelButton.Pressed += OnCancelPressed;
        buttons.AddChild(cancelButton);

        var confirmButton = new Button
        {
            Text = confirmText,
            CustomMinimumSize = new Vector2(148, 46),
            ThemeTypeVariation = "CoralButton",
            FocusMode = FocusModeEnum.None,
            MouseDefaultCursorShape = CursorShape.PointingHand,
        };
        confirmButton.AddThemeFontSizeOverride("font_size", 20);
        confirmButton.Pressed += OnConfirmPressed;
        buttons.AddChild(confirmButton);
    }

    private void OnCancelPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        CloseLayer();
    }

    private void OnConfirmPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        Action? callback = _onConfirm;
        _onConfirm = null;
        CloseLayer();
        callback?.Invoke();
    }

    private void CloseLayer() => (_layer as Node ?? this).QueueFree();

    private void PlayOpenAnimation()
    {
        _panel.Modulate = new Color(1f, 1f, 1f, 0f);
        _dimmer.Modulate = new Color(1f, 1f, 1f, 0f);
        Tween tween = CreateTween();
        tween.SetParallel(true);
        tween.SetEase(Tween.EaseType.Out);
        tween.SetTrans(Tween.TransitionType.Cubic);
        tween.TweenProperty(_dimmer, "modulate:a", 1f, 0.14f);
        tween.TweenProperty(_panel, "modulate:a", 1f, 0.16f);
    }
}
