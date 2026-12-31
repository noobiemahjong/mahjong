using System;
using System.Collections.Generic;
using Godot;
using Mahjong.Client.Audio;
using Mahjong.Core.Content;
using Mahjong.Core.Rules;

namespace Mahjong.Client.View;

/// <summary>
/// 胡牌翻马面板（T-5 §4 第 5 项）：纯表现层，零外部火焰贴图依赖，AOT 安全。
/// 按实际翻马张数横排牌背，用程序化 Godot <c>canvas_item</c> Shader 从下至上逐张错峰灼烧揭开牌面；
/// 中马牌在完全揭开后启动四周金色光粒；全部动画完成后停留 1.4 秒自动收起并回调进入局间确认画面。
/// </summary>
public partial class HorseRevealPanel : Control
{
    private const float StaggerSeconds = 0.20f;
    private const float BurnDurationSeconds = 0.45f;
    private const float HoldAfterRevealSeconds = 1.4f;
    private const float ParticleBorderPad = 2f;
    private const int PointsPerEdge = 16;

    private static readonly Vector2 CardSize = new(76, 118);
    private static readonly Color BackdropColor = new(0f, 0f, 0f, 0.64f);
    private static readonly Color TitleColor = new(1f, 0.92f, 0.60f, 1f);
    private static readonly TileType BackPlaceholderType = new(0, SuitType.Character, 1);

    private const string BurnShaderCode = """
shader_type canvas_item;
uniform sampler2D face_tex : source_color;
uniform float progress : hint_range(0.0, 1.0) = 0.0;

float hash21(vec2 p) {
    p = fract(p * vec2(123.34, 456.21));
    p += dot(p, p + 45.32);
    return fract(p.x * p.y);
}

void fragment() {
    vec4 back_col = texture(TEXTURE, UV);
    vec4 face_col = texture(face_tex, UV);
    float n = (sin(UV.x * 18.0 + progress * 9.0) * 0.035) + (hash21(floor(UV * vec2(24.0, 24.0)) + floor(progress * 12.0)) - 0.5) * 0.05;
    float edge = 1.0 - UV.y;
    float front = progress * 1.18 - 0.09 + n;
    if (progress >= 0.999) {
        COLOR = face_col;
    } else if (progress <= 0.001) {
        COLOR = back_col;
    } else if (edge < front - 0.05) {
        COLOR = face_col;
    } else if (edge < front + 0.05) {
        float t = clamp((edge - (front - 0.05)) / 0.10, 0.0, 1.0);
        vec3 flame = mix(vec3(1.0, 0.92, 0.35), vec3(0.95, 0.28, 0.05), t);
        float base_a = max(back_col.a, face_col.a);
        COLOR = vec4(mix(face_col.rgb, flame, 0.85), max(base_a, 0.9));
    } else {
        COLOR = back_col;
    }
}
""";

    private TileTextureCatalog _textures = null!;
    private Shader? _burnShader;
    private ImageTexture? _sparkTexture;
    private CanvasItemMaterial? _additiveMaterial;
    private Gradient? _goldGradient;
    private Vector2[] _borderPoints = [];
    private Vector2[] _borderNormals = [];
    private HBoxContainer _cardRow = null!;
    private readonly List<Tween> _tweens = [];
    private Action? _onCompleted;
    private bool _showing;

    /// <summary>初始化翻马面板节点树与共享贴图目录。</summary>
    public void Initialize(TileTextureCatalog textures)
    {
        ArgumentNullException.ThrowIfNull(textures);
        _textures = textures;
        _burnShader = new Shader { Code = BurnShaderCode };
        _sparkTexture = CreateSparkTexture();
        _additiveMaterial = new CanvasItemMaterial { BlendMode = CanvasItemMaterial.BlendModeEnum.Add };
        _goldGradient = CreateGoldGradient();
        BuildPerimeterEmission(CardSize, ParticleBorderPad, PointsPerEdge, out _borderPoints, out _borderNormals);

        Visible = false;
        MouseFilter = MouseFilterEnum.Stop;
        ZIndex = 20;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        var backdrop = new ColorRect
        {
            Color = BackdropColor,
            MouseFilter = MouseFilterEnum.Stop,
        };
        AddChild(backdrop);
        backdrop.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        var center = new CenterContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
        };
        AddChild(center);
        center.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        var box = new VBoxContainer
        {
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        box.AddThemeConstantOverride("separation", 20);
        center.AddChild(box);

        var title = new Label
        {
            Text = "翻马",
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        title.AddThemeFontSizeOverride("font_size", 34);
        title.AddThemeColorOverride("font_color", TitleColor);
        title.AddThemeColorOverride("font_outline_color", new Color(0.12f, 0.06f, 0.02f, 0.95f));
        title.AddThemeConstantOverride("outline_size", 5);
        box.AddChild(title);

        _cardRow = new HBoxContainer
        {
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _cardRow.AddThemeConstantOverride("separation", 18);
        box.AddChild(_cardRow);
    }

    /// <summary>展示翻马面板并逐张从下至上火焰灼烧揭开；全部结束停留 1 秒后自动关闭并调用 <paramref name="onCompleted"/>。</summary>
    public void ShowHorses(IReadOnlyList<TileView> horses, Action onCompleted)
    {
        ArgumentNullException.ThrowIfNull(onCompleted);
        Cancel();

        if (horses is null || horses.Count == 0)
        {
            onCompleted();
            return;
        }

        _showing = true;
        _onCompleted = onCompleted;
        Visible = true;

        Texture2D? backTex = _textures.GetTile(0, TileSpritePose.BackStanding, BackPlaceholderType);
        double maxEndTime = 0.0;

        for (int index = 0; index < horses.Count; index++)
        {
            TileView horse = horses[index];
            Control card = CreateHorseCard(horse, backTex, out ShaderMaterial? material, out CpuParticles2D? winParticles);
            _cardRow.AddChild(card);

            double delay = index * StaggerSeconds;
            double endTime = delay + BurnDurationSeconds;
            if (endTime > maxEndTime)
            {
                maxEndTime = endTime;
            }

            Tween cardTween = CreateTween();
            _tweens.Add(cardTween);
            if (delay > 0.0)
            {
                cardTween.TweenInterval(delay);
            }

            cardTween.TweenCallback(Callable.From(() => AudioManager.Instance?.PlaySfx(SfxKind.CardDown)));
            if (material is not null)
            {
                ShaderMaterial capturedMat = material;
                cardTween.TweenMethod(
                        Callable.From<float>(value => capturedMat.SetShaderParameter("progress", value)),
                        0f,
                        1f,
                        BurnDurationSeconds)
                    .SetTrans(Tween.TransitionType.Sine)
                    .SetEase(Tween.EaseType.InOut);
            }
            else
            {
                cardTween.TweenInterval(BurnDurationSeconds);
            }

            if (horse.IsWinning && winParticles is not null)
            {
                CpuParticles2D capturedParticles = winParticles;
                cardTween.TweenCallback(Callable.From(() => StartWinParticles(capturedParticles)));
            }
        }

        Tween finishTween = CreateTween();
        _tweens.Add(finishTween);
        finishTween.TweenInterval(maxEndTime + HoldAfterRevealSeconds);
        finishTween.TweenCallback(Callable.From(CompleteAndClose));
    }

    /// <summary>立即终止在途翻马动画与等待并触发完成回调（用于追帧 / 回放倍速 &gt; 1.0x）。</summary>
    public void FlushImmediate()
    {
        if (!_showing)
        {
            return;
        }

        Action? callback = _onCompleted;
        Cancel();
        callback?.Invoke();
    }

    /// <summary>彻底清理在途动画并隐藏面板，不触发回调（用于 <c>OnRoundStarted</c> / <c>_ExitTree</c>）。</summary>
    public void Cancel()
    {
        _showing = false;
        _onCompleted = null;
        for (int index = _tweens.Count - 1; index >= 0; index--)
        {
            Tween tween = _tweens[index];
            if (GodotObject.IsInstanceValid(tween))
            {
                tween.Kill();
            }
        }

        _tweens.Clear();
        if (GodotObject.IsInstanceValid(_cardRow))
        {
            foreach (Node child in _cardRow.GetChildren())
            {
                _cardRow.RemoveChild(child);
                child.QueueFree();
            }
        }

        Visible = false;
    }

    public override void _ExitTree() => Cancel();

    private Control CreateHorseCard(
        TileView horse,
        Texture2D? backTex,
        out ShaderMaterial? material,
        out CpuParticles2D? winParticles)
    {
        var holder = new Control
        {
            CustomMinimumSize = CardSize,
            MouseFilter = MouseFilterEnum.Ignore,
        };

        Texture2D? faceTex = _textures.GetTile(0, TileSpritePose.Flat, horse.Type);
        var cardSprite = new TextureRect
        {
            Texture = backTex ?? faceTex,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            TextureFilter = TextureFilterEnum.LinearWithMipmaps,
            MouseFilter = MouseFilterEnum.Ignore,
        };

        if (_burnShader is not null && backTex is not null && faceTex is not null)
        {
            material = new ShaderMaterial { Shader = _burnShader };
            material.SetShaderParameter("face_tex", faceTex);
            material.SetShaderParameter("progress", 0f);
            cardSprite.Material = material;
        }
        else
        {
            material = null;
            cardSprite.Texture = faceTex ?? backTex;
        }

        holder.AddChild(cardSprite);
        cardSprite.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        if (horse.IsWinning)
        {
            winParticles = new CpuParticles2D
            {
                Visible = false,
                Emitting = false,
                ZIndex = 2,
                Position = CardSize * 0.5f,
                Texture = _sparkTexture,
                Material = _additiveMaterial,
                Amount = 48,
                Lifetime = 0.65,
                EmissionShape = CpuParticles2D.EmissionShapeEnum.DirectedPoints,
                EmissionPoints = _borderPoints,
                EmissionNormals = _borderNormals,
                Spread = 35f,
                InitialVelocityMin = 8f,
                InitialVelocityMax = 24f,
                Gravity = new Vector2(0f, -18f),
                ScaleAmountMin = 0.35f,
                ScaleAmountMax = 0.85f,
                ColorRamp = _goldGradient,
            };
            holder.AddChild(winParticles);
        }
        else
        {
            winParticles = null;
        }

        return holder;
    }

    private static void StartWinParticles(CpuParticles2D particles)
    {
        if (!GodotObject.IsInstanceValid(particles))
        {
            return;
        }

        particles.Visible = true;
        particles.Emitting = true;
    }

    private static ImageTexture CreateSparkTexture()
    {
        const int size = 16;
        Image img = Image.CreateEmpty(size, size, useMipmaps: false, Image.Format.Rgba8);
        float half = (size - 1) * 0.5f;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = (x - half) / half;
                float dy = (y - half) / half;
                float dist = MathF.Sqrt((dx * dx) + (dy * dy));
                float alpha = MathF.Max(0f, 1f - dist);
                alpha *= alpha;
                img.SetPixel(x, y, new Color(1f, 1f, 1f, alpha));
            }
        }

        return ImageTexture.CreateFromImage(img);
    }

    private static Gradient CreateGoldGradient()
    {
        var gradient = new Gradient();
        gradient.SetColor(0, new Color(1f, 0.96f, 0.65f, 0.95f));
        gradient.SetColor(1, new Color(1f, 0.48f, 0.05f, 0f));
        gradient.AddPoint(0.45f, new Color(1f, 0.78f, 0.16f, 0.90f));
        return gradient;
    }

    private static void BuildPerimeterEmission(
        Vector2 cardSize,
        float pad,
        int pointsPerEdge,
        out Vector2[] points,
        out Vector2[] normals)
    {
        int total = pointsPerEdge * 4;
        points = new Vector2[total];
        normals = new Vector2[total];

        float hw = (cardSize.X * 0.5f) + pad;
        float hh = (cardSize.Y * 0.5f) + pad;
        int cursor = 0;
        for (int i = 0; i < pointsPerEdge; i++)
        {
            float t = i / (float)pointsPerEdge;
            points[cursor] = new Vector2(Mathf.Lerp(-hw, hw, t), -hh);
            normals[cursor++] = new Vector2(0f, -1f);
        }

        for (int i = 0; i < pointsPerEdge; i++)
        {
            float t = i / (float)pointsPerEdge;
            points[cursor] = new Vector2(hw, Mathf.Lerp(-hh, hh, t));
            normals[cursor++] = new Vector2(1f, 0f);
        }

        for (int i = 0; i < pointsPerEdge; i++)
        {
            float t = i / (float)pointsPerEdge;
            points[cursor] = new Vector2(Mathf.Lerp(hw, -hw, t), hh);
            normals[cursor++] = new Vector2(0f, 1f);
        }

        for (int i = 0; i < pointsPerEdge; i++)
        {
            float t = i / (float)pointsPerEdge;
            points[cursor] = new Vector2(-hw, Mathf.Lerp(hh, -hh, t));
            normals[cursor++] = new Vector2(-1f, 0f);
        }
    }

    private void CompleteAndClose()
    {
        if (!_showing)
        {
            return;
        }

        Action? callback = _onCompleted;
        Cancel();
        callback?.Invoke();
    }
}
