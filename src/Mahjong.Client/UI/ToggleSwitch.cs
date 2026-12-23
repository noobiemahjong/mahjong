using Godot;

namespace Mahjong.Client.UI;

/// <summary>
/// 胶囊滑块开关：用于替代默认 <see cref="CheckButton"/>，避免按钮背景与焦点框闪烁。
/// 切换时以平滑缓动移动圆钮并过渡轨道底色，支持点击与键盘 Space/Enter。
/// </summary>
[GlobalClass]
public partial class ToggleSwitch : BaseButton
{
    private static readonly Color TrackOn = new(0.106f, 0.478f, 0.345f, 1f);
    private static readonly Color TrackOnHover = new(0.145f, 0.569f, 0.416f, 1f);
    private static readonly Color TrackOff = new(0.769f, 0.839f, 0.808f, 1f);
    private static readonly Color TrackOffHover = new(0.690f, 0.780f, 0.741f, 1f);
    private static readonly Color BorderOn = new(0.067f, 0.420f, 0.294f, 0.95f);
    private static readonly Color BorderOff = new(0.620f, 0.725f, 0.682f, 0.90f);
    private static readonly Color KnobColor = new(1f, 1f, 1f, 1f);
    private static readonly Color KnobShadow = new(0.04f, 0.16f, 0.12f, 0.22f);

    private float _progress;
    private Tween? _tween;

    public ToggleSwitch()
    {
        ToggleMode = true;
        FocusMode = FocusModeEnum.None;
        MouseDefaultCursorShape = CursorShape.PointingHand;
        CustomMinimumSize = new Vector2(58f, 30f);
    }

    public override void _Ready()
    {
        _progress = ButtonPressed ? 1f : 0f;
        Toggled += OnToggled;
        MouseEntered += QueueRedraw;
        MouseExited += QueueRedraw;
    }

    /// <summary>同步显示状态，不触发 <see cref="BaseButton.Toggled"/> 信号，并直接落位。</summary>
    public void SyncPressed(bool pressed)
    {
        SetPressedNoSignal(pressed);
        _tween?.Kill();
        _progress = pressed ? 1f : 0f;
        QueueRedraw();
    }

    public override void _Draw()
    {
        Vector2 size = Size;
        if (size.X <= 0f || size.Y <= 0f)
        {
            return;
        }

        float radius = size.Y * 0.5f;
        bool hovered = IsHovered();
        Color off = hovered ? TrackOffHover : TrackOff;
        Color on = hovered ? TrackOnHover : TrackOn;
        Color trackColor = off.Lerp(on, _progress);
        Color borderColor = BorderOff.Lerp(BorderOn, _progress);

        var trackStyle = new StyleBoxFlat
        {
            BgColor = trackColor,
            BorderColor = borderColor,
            CornerDetail = 10,
        };
        trackStyle.SetCornerRadiusAll((int)MathF.Ceiling(radius));
        trackStyle.SetBorderWidthAll(1);
        trackStyle.Draw(GetCanvasItem(), new Rect2(Vector2.Zero, size));

        float padding = 3.5f;
        float knobRadius = MathF.Max(4f, radius - padding);
        float minX = radius;
        float maxX = size.X - radius;
        float cx = Mathf.Lerp(minX, maxX, _progress);
        float cy = radius;

        DrawCircle(new Vector2(cx, cy + 1.5f), knobRadius, KnobShadow, antialiased: true);
        DrawCircle(new Vector2(cx, cy), knobRadius, KnobColor, antialiased: true);
    }

    private void OnToggled(bool pressed)
    {
        float target = pressed ? 1f : 0f;
        _tween?.Kill();
        _tween = CreateTween();
        _tween.SetEase(Tween.EaseType.Out);
        _tween.SetTrans(Tween.TransitionType.Cubic);
        _tween.TweenMethod(Callable.From<float>(SetProgress), _progress, target, 0.16f);
    }

    private void SetProgress(float value)
    {
        _progress = value;
        QueueRedraw();
    }
}
