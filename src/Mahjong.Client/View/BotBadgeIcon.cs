using Godot;

namespace Mahjong.Client.View;

/// <summary>
/// 拆层微动效机器人角标控件（head / antenna / eyes 三层严格对齐的 128×128 透明底 PNG）：
/// 支持三条完全独立节奏的轻量表现层动画（眼睛左右瞄、偶发眨眼、天线阻尼晃动），
/// 零每帧 GC 分配，不影响对局确定性与无头测试。
/// </summary>
public partial class BotBadgeIcon : Control
{
    public const string HeadTexturePath = "art/ui/ui_bot_badge_head.png";
    public const string EyesTexturePath = "art/ui/ui_bot_badge_eyes.png";
    public const string AntennaTexturePath = "art/ui/ui_bot_badge_antenna.png";

    private const float AntennaPivotX = 0.4994f;
    private const float AntennaPivotY = 0.2739f;
    private const float EyesCenterY = 0.5960f;
    private const float EyeShiftRatio = 0.048f;

    private TextureRect _headRect = null!;
    private TextureRect _antennaRect = null!;
    private TextureRect _eyesRect = null!;
    private TileTextureCatalog? _externalTextures;
    private bool _built;

    private bool _animate = true;

    // 眼睛左右瞄状态机
    private enum EyePhase : byte { Idle, MovingOut, Holding, Returning }
    private EyePhase _eyePhase = EyePhase.Idle;
    private float _eyeTimer;
    private float _eyeDuration;
    private float _eyeFromX;
    private float _eyeTargetX;
    private float _eyeCurrentX;
    private bool _eyeSecondGlance;

    // 偶发眨眼状态机
    private enum BlinkPhase : byte { Idle, Closing, Opening }
    private BlinkPhase _blinkPhase = BlinkPhase.Idle;
    private float _blinkTimer;
    private int _blinkRemaining;

    // 天线阻尼摆动状态机
    private bool _antennaActive;
    private float _antennaWaitTimer;
    private float _antennaElapsed;
    private float _antennaDuration;
    private float _antennaPeakRad;
    private float _antennaCycles;
    private float _antennaDirection = 1f;

    /// <summary>是否启用自动微动效；设为 false 时暂停并平滑归位。</summary>
    [Export]
    public bool Animate
    {
        get => _animate;
        set
        {
            if (_animate == value)
            {
                return;
            }

            _animate = value;
            if (!_animate && _built)
            {
                ResetPose();
            }
        }
    }

    /// <summary>注入共享贴图缓存，避免重复加载；可在加入场景树前或之后调用。</summary>
    public void Configure(TileTextureCatalog textures)
    {
        _externalTextures = textures;
        if (_built)
        {
            ApplyTextures();
        }
    }

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        EnsureBuilt();
        ApplyTextures();
        UpdatePivots();

        // 各实例使用独立随机初始延迟，确保同桌多个 Bot 错峰动作、不齐步。
        _eyeTimer = RandRange(0.6f, 3.6f);
        _blinkTimer = RandRange(1.0f, 4.8f);
        _antennaWaitTimer = RandRange(0.4f, 2.8f);
    }

    public override void _Notification(int what)
    {
        if (what == NotificationResized && _built)
        {
            UpdatePivots();
        }
    }

    public override void _Process(double delta)
    {
        if (!_built || !_animate || !IsVisibleInTree())
        {
            return;
        }

        float dt = (float)Math.Min(delta, 0.1);
        StepEyes(dt);
        StepBlink(dt);
        StepAntenna(dt);
    }

    /// <summary>立即触发一次眼睛左右瞄动作。</summary>
    public void TriggerEyeLook()
    {
        if (!_built)
        {
            return;
        }

        float dir = _eyeCurrentX > 0.005f ? -1f : (_eyeCurrentX < -0.005f ? 1f : (Random.Shared.Next(2) == 0 ? -1f : 1f));
        _eyePhase = EyePhase.MovingOut;
        _eyeFromX = _eyeCurrentX;
        _eyeTargetX = dir * EyeShiftRatio;
        _eyeDuration = RandRange(0.16f, 0.24f);
        _eyeTimer = 0f;
        _eyeSecondGlance = Random.Shared.NextSingle() < 0.30f;
    }

    /// <summary>立即触发一次眨眼动作。</summary>
    public void TriggerBlink()
    {
        if (!_built)
        {
            return;
        }

        _blinkPhase = BlinkPhase.Closing;
        _blinkTimer = 0f;
        _blinkRemaining = Random.Shared.NextSingle() < 0.20f ? 2 : 1;
    }

    /// <summary>立即触发一次天线阻尼左右晃动。</summary>
    public void TriggerAntennaSway()
    {
        if (!_built)
        {
            return;
        }

        _antennaActive = true;
        _antennaElapsed = 0f;
        _antennaDuration = RandRange(0.75f, 1.15f);
        _antennaPeakRad = Mathf.DegToRad(RandRange(11f, 14f));
        _antennaCycles = RandRange(2.0f, 3.0f);
        _antennaDirection = Random.Shared.Next(2) == 0 ? -1f : 1f;
    }

    /// <summary>立即复位三层到默认静止姿态。</summary>
    public void ResetPose()
    {
        _eyePhase = EyePhase.Idle;
        _eyeCurrentX = 0f;
        _eyeFromX = 0f;
        _eyeTargetX = 0f;
        _eyeTimer = RandRange(2.2f, 5.8f);

        _blinkPhase = BlinkPhase.Idle;
        _blinkRemaining = 0;
        _blinkTimer = RandRange(3.0f, 7.5f);

        _antennaActive = false;
        _antennaElapsed = 0f;
        _antennaWaitTimer = RandRange(1.6f, 4.2f);

        if (_built)
        {
            _eyesRect.Position = Vector2.Zero;
            _eyesRect.Scale = Vector2.One;
            _antennaRect.Rotation = 0f;
        }
    }

    private void EnsureBuilt()
    {
        if (_built)
        {
            return;
        }

        _headRect = CreateLayer("Head");
        _antennaRect = CreateLayer("Antenna");
        _eyesRect = CreateLayer("Eyes");

        AddChild(_headRect);
        AddChild(_antennaRect);
        AddChild(_eyesRect);
        _built = true;
    }

    private static TextureRect CreateLayer(string name)
    {
        var rect = new TextureRect
        {
            Name = name,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        rect.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        return rect;
    }

    private void ApplyTextures()
    {
        _headRect.Texture = LoadTexture(HeadTexturePath);
        _antennaRect.Texture = LoadTexture(AntennaTexturePath);
        _eyesRect.Texture = LoadTexture(EyesTexturePath);
    }

    private Texture2D? LoadTexture(string relativePath)
    {
        if (_externalTextures is not null)
        {
            return _externalTextures.Get(relativePath);
        }

        string resourcePath = TileTextureCatalog.ResourcePrefix + relativePath;
        return ResourceLoader.Exists(resourcePath) ? ResourceLoader.Load<Texture2D>(resourcePath) : null;
    }

    private void UpdatePivots()
    {
        Vector2 sz = Size;
        _antennaRect.PivotOffset = new Vector2(sz.X * AntennaPivotX, sz.Y * AntennaPivotY);
        _eyesRect.PivotOffset = new Vector2(sz.X * 0.5f, sz.Y * EyesCenterY);
        _eyesRect.Position = new Vector2(_eyeCurrentX * sz.X, 0f);
    }

    private void StepEyes(float dt)
    {
        switch (_eyePhase)
        {
            case EyePhase.Idle:
                _eyeTimer -= dt;
                if (_eyeTimer <= 0f)
                {
                    TriggerEyeLook();
                }

                break;

            case EyePhase.MovingOut:
                _eyeTimer += dt;
                float tOut = _eyeDuration > 0f ? Math.Min(1f, _eyeTimer / _eyeDuration) : 1f;
                _eyeCurrentX = Mathf.Lerp(_eyeFromX, _eyeTargetX, SmoothStep(tOut));
                _eyesRect.Position = new Vector2(_eyeCurrentX * Size.X, 0f);
                if (tOut >= 1f)
                {
                    _eyePhase = EyePhase.Holding;
                    _eyeTimer = RandRange(0.6f, 1.4f);
                }

                break;

            case EyePhase.Holding:
                _eyeTimer -= dt;
                if (_eyeTimer <= 0f)
                {
                    if (_eyeSecondGlance)
                    {
                        _eyeSecondGlance = false;
                        _eyePhase = EyePhase.MovingOut;
                        _eyeFromX = _eyeCurrentX;
                        _eyeTargetX = -Math.Sign(_eyeCurrentX) * EyeShiftRatio;
                        _eyeDuration = RandRange(0.20f, 0.30f);
                        _eyeTimer = 0f;
                    }
                    else
                    {
                        _eyePhase = EyePhase.Returning;
                        _eyeFromX = _eyeCurrentX;
                        _eyeTargetX = 0f;
                        _eyeDuration = RandRange(0.16f, 0.24f);
                        _eyeTimer = 0f;
                    }
                }

                break;

            case EyePhase.Returning:
                _eyeTimer += dt;
                float tBack = _eyeDuration > 0f ? Math.Min(1f, _eyeTimer / _eyeDuration) : 1f;
                _eyeCurrentX = Mathf.Lerp(_eyeFromX, _eyeTargetX, SmoothStep(tBack));
                _eyesRect.Position = new Vector2(_eyeCurrentX * Size.X, 0f);
                if (tBack >= 1f)
                {
                    _eyeCurrentX = 0f;
                    _eyesRect.Position = Vector2.Zero;
                    _eyePhase = EyePhase.Idle;
                    _eyeTimer = RandRange(2.2f, 5.8f);
                }

                break;
        }
    }

    private void StepBlink(float dt)
    {
        const float closeDuration = 0.06f;
        const float openDuration = 0.09f;

        switch (_blinkPhase)
        {
            case BlinkPhase.Idle:
                _blinkTimer -= dt;
                if (_blinkTimer <= 0f)
                {
                    TriggerBlink();
                }

                break;

            case BlinkPhase.Closing:
                _blinkTimer += dt;
                float tc = Math.Min(1f, _blinkTimer / closeDuration);
                _eyesRect.Scale = new Vector2(1f, Mathf.Lerp(1f, 0.08f, tc));
                if (tc >= 1f)
                {
                    _blinkPhase = BlinkPhase.Opening;
                    _blinkTimer = 0f;
                }

                break;

            case BlinkPhase.Opening:
                _blinkTimer += dt;
                float to = Math.Min(1f, _blinkTimer / openDuration);
                _eyesRect.Scale = new Vector2(1f, Mathf.Lerp(0.08f, 1f, to));
                if (to >= 1f)
                {
                    _eyesRect.Scale = Vector2.One;
                    _blinkRemaining--;
                    if (_blinkRemaining > 0)
                    {
                        _blinkPhase = BlinkPhase.Closing;
                        _blinkTimer = -0.05f;
                    }
                    else
                    {
                        _blinkPhase = BlinkPhase.Idle;
                        _blinkTimer = RandRange(3.0f, 7.5f);
                    }
                }

                break;
        }
    }

    private void StepAntenna(float dt)
    {
        if (!_antennaActive)
        {
            _antennaWaitTimer -= dt;
            if (_antennaWaitTimer <= 0f)
            {
                TriggerAntennaSway();
            }

            return;
        }

        _antennaElapsed += dt;
        float progress = _antennaDuration > 0f ? Math.Min(1f, _antennaElapsed / _antennaDuration) : 1f;
        float damping = (1f - progress) * (1f - progress);
        float angle = _antennaDirection * _antennaPeakRad * damping * MathF.Sin(progress * _antennaCycles * MathF.Tau);
        _antennaRect.Rotation = angle;

        if (progress >= 1f)
        {
            _antennaActive = false;
            _antennaRect.Rotation = 0f;
            _antennaWaitTimer = RandRange(1.6f, 4.2f);
        }
    }

    private static float SmoothStep(float t) => t * t * (3f - 2f * t);

    private static float RandRange(float min, float max) =>
        min + Random.Shared.NextSingle() * (max - min);
}
