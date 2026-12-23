using System;
using System.Collections.Generic;
using Godot;
using Mahjong.Client.Audio;
using Mahjong.Core.Content;
using Mahjong.Core.Rules;

namespace Mahjong.Client.View;

/// <summary>技能触发特效种类（纯表现层）。</summary>
public enum SkillFxKind : byte
{
    /// <summary>碰。</summary>
    Pong = 0,

    /// <summary>杠（明杠/暗杠/补杠）。</summary>
    Kong = 1,

    /// <summary>自摸/胡。</summary>
    Win = 2,
}

/// <summary>
/// 对局纯表现层动效队列：驱动技能触发特效（碰/杠/自摸，复刻三层放大残影与斜向流光遮罩）与音效/语音联动。
/// 不引用 <c>GameSession</c> / <c>TcpSessionHost</c>，不阻塞逻辑 tick 与网络收发；
/// 支持快进/追帧 <see cref="FlushImmediate"/> 与跨局/退出 <see cref="KillAllTweens"/> 彻底复位。
/// </summary>
public sealed class TableAnimationQueue
{
    private const float SkillScaleFactor = 1.0f;
    private const float SkillTotalSeconds = 0.767f;
    private const float NormalHoldStartSeconds = 0.133f;
    private const float NormalFadeInSeconds = 0.084f;   // 0.133 → 0.217
    private const float NormalHoldSeconds = 0.416f;     // 0.217 → 0.633
    private const float NormalFadeOutSeconds = 0.134f;  // 0.633 → 0.767
    private const float BigExpandSeconds = 0.217f;      // 0.000 → 0.217
    private const float BigFadeOutSeconds = 0.183f;     // 0.217 → 0.400
    private const float BigEndScale = 1.5f;
    private const float MaskDwellSeconds = 0.250f;      // 0.000 → 0.250
    private const float MaskSweepSeconds = 0.383f;      // 0.250 → 0.633
    private const float PixelsPerUnit = 100f;
    private const float DiscardVoiceDelaySeconds = 0.15f;
    private const string MaskTexturePath = "art/ui/ui_mask.png";

    private const string SkillMaskShaderCode = """
        shader_type canvas_item;
        uniform sampler2D mask_tex;
        uniform vec2 mask_offset = vec2(0.0, 0.0);
        uniform vec2 mask_scale = vec2(1.0, 1.0);
        void fragment() {
            vec4 tex = texture(TEXTURE, UV);
            vec2 mask_uv = (UV - vec2(0.5) - mask_offset) / mask_scale + vec2(0.5);
            float m = 0.0;
            if (mask_uv.x >= 0.0 && mask_uv.x <= 1.0 && mask_uv.y >= 0.0 && mask_uv.y <= 1.0) {
                m = texture(mask_tex, mask_uv).a;
            }
            float mask_alpha = smoothstep(0.15, 0.25, m);
            COLOR = vec4(tex.rgb, tex.a * mask_alpha) * COLOR;
        }
        """;

    private static readonly Vector2 FallbackSkillFxSize = new(150, 150);

    private static readonly Vector2[] SkillAnchorFactors =
    [
        new(0.50f, 0.72f), // 0: 自己（下）
        new(0.78f, 0.48f), // 1: 下家（右）
        new(0.50f, 0.22f), // 2: 对家（上）
        new(0.22f, 0.48f), // 3: 上家（左）
    ];

    private static Shader? s_skillMaskShader;

    private readonly Control _skillLayer;
    private readonly TileTextureCatalog _textures;
    private readonly List<Tween> _activeTweens = [];

    /// <summary>构造纯表现层动效队列。</summary>
    /// <param name="skillLayer">挂在 <c>BoardRoot</c> 下的全屏透明特效层。</param>
    /// <param name="textures">共享贴图缓存。</param>
    public TableAnimationQueue(Control skillLayer, TileTextureCatalog textures)
    {
        ArgumentNullException.ThrowIfNull(skillLayer);
        ArgumentNullException.ThrowIfNull(textures);
        _skillLayer = skillLayer;
        _textures = textures;
    }

    /// <summary>是否处于抑制动效与语音状态（如回放高倍速或追帧）。</summary>
    public bool Suppressed { get; set; }

    /// <summary>播放选牌音效。</summary>
    public void PlaySelectSfx()
    {
        if (!Suppressed)
        {
            AudioManager.Instance?.PlaySfx(SfxKind.SelectTile);
        }
    }

    /// <summary>播放发牌音效。</summary>
    public void PlayDealSfx()
    {
        if (!Suppressed)
        {
            AudioManager.Instance?.PlaySfx(SfxKind.GameDeal);
        }
    }

    /// <summary>播放开局音效。</summary>
    public void PlayOpeningSfx()
    {
        if (!Suppressed)
        {
            AudioManager.Instance?.PlaySfx(SfxKind.Opening);
        }
    }

    /// <summary>播放局末摊牌/揭示手牌音效，支持延迟以错开胡牌语音。</summary>
    public void PlayRevealHandSfx(float delaySeconds = 0f)
    {
        if (Suppressed)
        {
            return;
        }

        if (delaySeconds <= 0f)
        {
            AudioManager.Instance?.PlaySfx(SfxKind.CardDown);
            return;
        }

        ScheduleDelayedAction(delaySeconds, () =>
        {
            if (!Suppressed)
            {
                AudioManager.Instance?.PlaySfx(SfxKind.CardDown);
            }
        });
    }

    /// <summary>播放弃牌音效并在 0.15s 后播报牌名语音。</summary>
    public void PlayDiscardAudio(TileType type)
    {
        if (Suppressed || type.Id == TileType.UnknownId)
        {
            return;
        }

        AudioManager.Instance?.PlaySfx(SfxKind.Discard);
        ScheduleDelayedAction(DiscardVoiceDelaySeconds, () =>
        {
            if (!Suppressed)
            {
                AudioManager.Instance?.PlayTileVoice(type);
            }
        });
    }

    private void ScheduleDelayedAction(float delaySeconds, Action callback)
    {
        if (!GodotObject.IsInstanceValid(_skillLayer))
        {
            return;
        }

        Tween tween = _skillLayer.CreateTween();
        _activeTweens.Add(tween);
        tween.TweenInterval(delaySeconds);
        tween.TweenCallback(Callable.From(() =>
        {
            _activeTweens.Remove(tween);
            callback();
        }));
    }

    /// <summary>在指定相对座位上方播放碰/杠/自摸三层技能特效，并联动对应技能语音。</summary>
    public void PlaySkillFx(byte relativeSeat, SkillFxKind kind)
    {
        if (Suppressed || relativeSeat >= SkillAnchorFactors.Length)
        {
            return;
        }

        (string mainPath, string fadePath, SkillVoiceKind voice) = kind switch
        {
            SkillFxKind.Pong => ("art/skills/ui_Pong.png", "art/skills/ui_pong_fade.png", SkillVoiceKind.Pong),
            SkillFxKind.Kong => ("art/skills/ui_Kong.png", "art/skills/ui_kong_fade.png", SkillVoiceKind.Kong),
            _ => ("art/skills/ui_Self_Drawn.png", "art/skills/ui_self_drawn_fade.png", SkillVoiceKind.Win),
        };

        AudioManager.Instance?.PlaySkillVoice(voice);

        Texture2D? mainTex = _textures.Get(mainPath);
        Texture2D? fadeTex = _textures.Get(fadePath);
        if (mainTex is null && fadeTex is null)
        {
            return;
        }

        Texture2D? refTex = mainTex ?? fadeTex;
        Vector2 fxSize = refTex is not null
            ? new Vector2(refTex.GetWidth() * SkillScaleFactor, refTex.GetHeight() * SkillScaleFactor)
            : FallbackSkillFxSize;

        var container = new Control
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Size = fxSize,
            PivotOffset = fxSize * 0.5f,
        };

        Vector2 anchor = SkillAnchorFactors[relativeSeat];
        Vector2 layerSize = _skillLayer.Size;
        if (layerSize.X <= 1f || layerSize.Y <= 1f)
        {
            layerSize = new Vector2(1280f, 720f);
        }

        container.Position = new Vector2(
            (layerSize.X * anchor.X) - (fxSize.X * 0.5f),
            (layerSize.Y * anchor.Y) - (fxSize.Y * 0.5f));
        _skillLayer.AddChild(container);

        var ownedTweens = new List<Tween>(4);

        // 1. Normal 层：0.133→0.217 淡入，保持至 0.633，0.633→0.767 淡出。
        if (mainTex is not null)
        {
            var normalSprite = CreateSkillSprite(mainTex, fxSize);
            normalSprite.Modulate = new Color(1f, 1f, 1f, 0f);
            container.AddChild(normalSprite);
            normalSprite.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

            Tween normalTween = normalSprite.CreateTween();
            normalTween.TweenInterval(NormalHoldStartSeconds);
            normalTween.TweenProperty(normalSprite, "modulate:a", 1f, NormalFadeInSeconds)
                .SetTrans(Tween.TransitionType.Sine)
                .SetEase(Tween.EaseType.InOut);
            normalTween.TweenInterval(NormalHoldSeconds);
            normalTween.TweenProperty(normalSprite, "modulate:a", 0f, NormalFadeOutSeconds)
                .SetTrans(Tween.TransitionType.Sine)
                .SetEase(Tween.EaseType.InOut);
            TrackTween(normalTween, ownedTweens);
        }

        // 2. Big 残影层：0→0.217 放大至 1.5x 并淡入，0.217→0.400 淡出。
        if (mainTex is not null)
        {
            var bigSprite = CreateSkillSprite(mainTex, fxSize);
            bigSprite.PivotOffset = fxSize * 0.5f;
            bigSprite.Scale = Vector2.One;
            bigSprite.Modulate = new Color(1f, 1f, 1f, 0f);
            container.AddChild(bigSprite);
            bigSprite.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

            Tween bigTween = bigSprite.CreateTween();
            bigTween.SetParallel(true);
            bigTween.TweenProperty(bigSprite, "scale", new Vector2(BigEndScale, BigEndScale), BigExpandSeconds)
                .SetTrans(Tween.TransitionType.Sine)
                .SetEase(Tween.EaseType.InOut);
            bigTween.TweenProperty(bigSprite, "modulate:a", 1f, BigExpandSeconds)
                .SetTrans(Tween.TransitionType.Sine)
                .SetEase(Tween.EaseType.InOut);
            bigTween.Chain().SetParallel(false);
            bigTween.TweenProperty(bigSprite, "modulate:a", 0f, BigFadeOutSeconds)
                .SetTrans(Tween.TransitionType.Sine)
                .SetEase(Tween.EaseType.InOut);
            TrackTween(bigTween, ownedTweens);
        }

        // 3. Fade 斜向流光遮罩层：0→0.250 微移蓄势，0.250→0.633 沿对角线扫过。
        Texture2D? maskTex = _textures.Get(MaskTexturePath);
        if (fadeTex is not null && maskTex is not null && refTex is not null)
        {
            float texW = Math.Max(1f, refTex.GetWidth());
            float texH = Math.Max(1f, refTex.GetHeight());
            float unitW = texW / PixelsPerUnit;
            float unitH = texH / PixelsPerUnit;
            var maskScale = new Vector2(maskTex.GetWidth() / texW, maskTex.GetHeight() / texH);
            var offsetStart = new Vector2(-0.924f / unitW, -0.817f / unitH);
            var offsetMid = new Vector2(-0.897f / unitW, -0.799f / unitH);
            var offsetEnd = new Vector2(0.753f / unitW, 0.887f / unitH);

            var material = new ShaderMaterial { Shader = GetOrCreateMaskShader() };
            material.SetShaderParameter("mask_tex", maskTex);
            material.SetShaderParameter("mask_scale", maskScale);
            material.SetShaderParameter("mask_offset", offsetStart);

            var fadeSprite = CreateSkillSprite(fadeTex, fxSize);
            fadeSprite.Material = material;
            container.AddChild(fadeSprite);
            fadeSprite.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

            Tween fadeTween = fadeSprite.CreateTween();
            fadeTween.TweenProperty(material, "shader_parameter/mask_offset", offsetMid, MaskDwellSeconds)
                .SetTrans(Tween.TransitionType.Sine)
                .SetEase(Tween.EaseType.InOut);
            fadeTween.TweenProperty(material, "shader_parameter/mask_offset", offsetEnd, MaskSweepSeconds)
                .SetTrans(Tween.TransitionType.Sine)
                .SetEase(Tween.EaseType.InOut);
            TrackTween(fadeTween, ownedTweens);
        }

        // 总生命周期收尾：0.767s 后清理所有关联 tween 与容器节点。
        Tween cleanupTween = container.CreateTween();
        cleanupTween.TweenInterval(SkillTotalSeconds);
        cleanupTween.TweenCallback(Callable.From(() =>
        {
            for (int index = 0; index < ownedTweens.Count; index++)
            {
                _activeTweens.Remove(ownedTweens[index]);
            }

            ownedTweens.Clear();
            if (GodotObject.IsInstanceValid(container))
            {
                container.QueueFree();
            }
        }));
        TrackTween(cleanupTween, ownedTweens);

        container.TreeExiting += () =>
        {
            for (int index = 0; index < ownedTweens.Count; index++)
            {
                Tween tween = ownedTweens[index];
                _activeTweens.Remove(tween);
                if (GodotObject.IsInstanceValid(tween) && tween.IsRunning())
                {
                    tween.Kill();
                }
            }

            ownedTweens.Clear();
        };
    }

    /// <summary>瞬间完成并清理全部在途特效（回放高倍速 / 追帧保护）。</summary>
    public void FlushImmediate() => KillAllTweens();

    /// <summary>彻底终止全部在途 <see cref="Tween"/> 并清空特效节点（跨局复位 / 退出场景）。</summary>
    public void KillAllTweens()
    {
        for (int index = _activeTweens.Count - 1; index >= 0; index--)
        {
            Tween tween = _activeTweens[index];
            if (GodotObject.IsInstanceValid(tween))
            {
                tween.Kill();
            }
        }

        _activeTweens.Clear();
        if (!GodotObject.IsInstanceValid(_skillLayer))
        {
            return;
        }

        foreach (Node child in _skillLayer.GetChildren())
        {
            _skillLayer.RemoveChild(child);
            child.QueueFree();
        }
    }

    private void TrackTween(Tween tween, List<Tween> ownedTweens)
    {
        _activeTweens.Add(tween);
        ownedTweens.Add(tween);
    }

    private static TextureRect CreateSkillSprite(Texture2D texture, Vector2 size) => new()
    {
        Texture = texture,
        Size = size,
        ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
        StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
        MouseFilter = Control.MouseFilterEnum.Ignore,
    };

    private static Shader GetOrCreateMaskShader()
    {
        if (s_skillMaskShader is not null && GodotObject.IsInstanceValid(s_skillMaskShader))
        {
            return s_skillMaskShader;
        }

        s_skillMaskShader = new Shader { Code = SkillMaskShaderCode };
        return s_skillMaskShader;
    }
}
