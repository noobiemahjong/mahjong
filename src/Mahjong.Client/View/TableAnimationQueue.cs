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

    /// <summary>抢杠胡。</summary>
    RobKong = 3,
}

/// <summary>
/// 对局纯表现层动效队列：驱动狂放国风飞白书法技能特效与音效/语音联动。
/// 四种技能拥有完全独立的动作签名并全部锚定在触发者/赢家座位偏内侧：
/// 碰=左右双弧夹击对撞；杠=天降雷霆重砸；自摸=祥瑞鎏金庆典；抢杠=猩红雷霆截杀。
/// 不引用 <c>GameSession</c> / <c>TcpSessionHost</c>，支持快进 <see cref="FlushImmediate"/> 与 <see cref="KillAllTweens"/> 彻底复位。
/// </summary>
public sealed class TableAnimationQueue
{
    private const float DiscardVoiceDelaySeconds = 0.15f;
    private const string RingTexturePath = "art/skills/fx_ring.png";
    private const string GlowTexturePath = "art/skills/fx_glow.png";
    private const string SparkTexturePath = "art/skills/fx_spark.png";
    private const string SunburstTexturePath = "art/skills/fx_sunburst.png";
    private const string SlashTexturePath = "art/skills/fx_slash.png";
    private const string LightningTexturePath = "art/skills/fx_lightning.png";
    private const string PillarTexturePath = "art/skills/fx_pillar.png";

    private static readonly Vector2 FallbackSkillFxSize = new(180, 180);

    // 略微内收的四座锚点，确保大尺寸特效在任一座位上都不被裁边，且一眼看清归属。
    private static readonly Vector2[] SkillAnchorFactors =
    [
        new(0.50f, 0.68f), // 0: 自己（下）
        new(0.74f, 0.48f), // 1: 下家（右）
        new(0.50f, 0.26f), // 2: 对家（上）
        new(0.26f, 0.48f), // 3: 上家（左）
    ];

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
    public void PlayDiscardAudio(TileType type, string? voiceGender = null)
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
                AudioManager.Instance?.PlayTileVoice(type, voiceGender);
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

    /// <summary>在触发者/赢家座位锚点上播放对应技能的独立动作签名特效，并联动语音。</summary>
    public void PlaySkillFx(byte relativeSeat, SkillFxKind kind, string? voiceGender = null)
    {
        if (Suppressed || relativeSeat >= SkillAnchorFactors.Length)
        {
            return;
        }

        (string mainPath, SkillVoiceKind voice, float targetHeight, float totalSeconds) = kind switch
        {
            SkillFxKind.Pong => ("art/skills/ui_Pong.png", SkillVoiceKind.Pong, 188f, 1.35f),
            SkillFxKind.Kong => ("art/skills/ui_Kong.png", SkillVoiceKind.Kong, 208f, 1.55f),
            SkillFxKind.RobKong => ("art/skills/ui_Rob_Kong.png", SkillVoiceKind.Win, 220f, 2.20f),
            _ => ("art/skills/ui_Self_Drawn.png", SkillVoiceKind.Win, 220f, 2.15f),
        };

        AudioManager.Instance?.PlaySkillVoice(voice, voiceGender);

        Texture2D? mainTex = _textures.Get(mainPath);
        if (mainTex is null)
        {
            return;
        }

        float texH = Math.Max(1f, mainTex.GetHeight());
        float aspect = Math.Max(0.2f, mainTex.GetWidth() / texH);
        Vector2 fxSize = new(targetHeight * aspect, targetHeight);
        if (fxSize.X <= 1f || fxSize.Y <= 1f)
        {
            fxSize = FallbackSkillFxSize;
        }

        Vector2 layerSize = _skillLayer.Size;
        if (layerSize.X <= 1f || layerSize.Y <= 1f)
        {
            layerSize = new Vector2(1280f, 720f);
        }

        Vector2 anchor = SkillAnchorFactors[relativeSeat];
        Vector2 center = new(layerSize.X * anchor.X, layerSize.Y * anchor.Y);

        var fxRoot = new Control
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Position = Vector2.Zero,
            Size = layerSize,
        };
        _skillLayer.AddChild(fxRoot);

        var container = new Control
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Size = fxSize,
            PivotOffset = fxSize * 0.5f,
            Position = center - (fxSize * 0.5f),
        };
        fxRoot.AddChild(container);

        var ownedTweens = new List<Tween>(32);
        var addMat = new CanvasItemMaterial { BlendMode = CanvasItemMaterial.BlendModeEnum.Add };

        switch (kind)
        {
            case SkillFxKind.Pong:
                PlayPongTwinClash(container, mainTex, fxSize, addMat, totalSeconds, ownedTweens);
                break;
            case SkillFxKind.Kong:
                PlayKongThunderSlam(fxRoot, container, mainTex, fxSize, addMat, totalSeconds, ownedTweens);
                break;
            case SkillFxKind.RobKong:
                PlayRobKongAmbush(fxRoot, container, mainTex, fxSize, addMat, totalSeconds, ownedTweens);
                break;
            default:
                PlayWinCelebration(container, mainTex, fxSize, addMat, totalSeconds, ownedTweens);
                break;
        }

        // 总生命周期收尾：清理所有关联 tween 与根节点。
        Tween cleanupTween = fxRoot.CreateTween();
        cleanupTween.TweenInterval(totalSeconds + 0.40f);
        cleanupTween.TweenCallback(Callable.From(() =>
        {
            for (int index = 0; index < ownedTweens.Count; index++)
            {
                _activeTweens.Remove(ownedTweens[index]);
            }

            ownedTweens.Clear();
            if (GodotObject.IsInstanceValid(fxRoot))
            {
                fxRoot.QueueFree();
            }
        }));
        TrackTween(cleanupTween, ownedTweens);

        fxRoot.TreeExiting += () =>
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

    /// <summary>碰（1.35s）— 左右双弧夹击对撞 + 翠玉碎星 + 弹开驻留。</summary>
    private void PlayPongTwinClash(
        Control container,
        Texture2D mainTex,
        Vector2 fxSize,
        CanvasItemMaterial addMat,
        float totalSeconds,
        List<Tween> ownedTweens)
    {
        Color emerald = new(0.28f, 0.96f, 0.70f, 1f);
        Color jadeGold = new(1.00f, 0.90f, 0.42f, 1f);
        const float ClashTime = 0.14f;
        const float ExitSeconds = 0.28f;
        float exitStart = totalSeconds - ExitSeconds;
        float maxDim = Math.Max(fxSize.X, fxSize.Y);

        // 左右两道飞弧从 ±260px 高速向中心夹击对撞
        if (_textures.Get(SlashTexturePath) is { } slashTex)
        {
            for (int side = -1; side <= 1; side += 2)
            {
                var arcSize = new Vector2(210f, 96f);
                var arc = CreateSkillSprite(slashTex, arcSize);
                arc.Material = addMat;
                arc.PivotOffset = arcSize * 0.5f;
                Vector2 startPos = (fxSize - arcSize) * 0.5f + new Vector2(side * 260f, 0f);
                Vector2 endPos = (fxSize - arcSize) * 0.5f;
                arc.Position = startPos;
                arc.Scale = new Vector2(0.85f, 1.35f);
                arc.Modulate = new Color(emerald.R, emerald.G, emerald.B, 0.95f);
                container.AddChild(arc);

                Tween t = arc.CreateTween();
                t.SetParallel(true);
                t.TweenProperty(arc, "position:x", endPos.X, ClashTime)
                    .SetTrans(Tween.TransitionType.Cubic)
                    .SetEase(Tween.EaseType.In);
                t.TweenProperty(arc, "scale:x", 1.8f, ClashTime)
                    .SetTrans(Tween.TransitionType.Cubic)
                    .SetEase(Tween.EaseType.In);
                t.Chain().SetParallel(false);
                t.TweenProperty(arc, "modulate:a", 0f, 0.16f)
                    .SetTrans(Tween.TransitionType.Sine)
                    .SetEase(Tween.EaseType.Out);
                TrackTween(t, ownedTweens);
            }

            // 撞击瞬间爆开的脆爽横向震波
            SpawnSlashBurst(container, slashTex, fxSize, addMat, maxDim * 1.45f, 110f, 0f, jadeGold, ClashTime, 0.34f, ownedTweens);
        }

        SpawnGlow(container, fxSize, addMat, maxDim * 1.45f, emerald, ClashTime, exitStart, ExitSeconds, ownedTweens);
        SpawnRings(container, fxSize, addMat, maxDim * 0.98f, emerald, jadeGold, count: 2, startDelay: ClashTime, stagger: 0.08f, endScale: 2.25f, ownedTweens);
        SpawnBurstSparks(container, fxSize, addMat, count: 20, startDelay: ClashTime, primary: jadeGold, secondary: emerald, minVel: 140f, maxVel: 310f, lifetime: 0.85f, ownedTweens);

        // 狂草「碰」于对撞瞬间从 0.4x 弹开到 1.15x 再稳落 1.0x
        var hero = CreateSkillSprite(mainTex, fxSize);
        hero.PivotOffset = fxSize * 0.5f;
        hero.Scale = new Vector2(0.40f, 0.40f);
        hero.Modulate = new Color(2.1f, 2.2f, 1.9f, 0f);
        container.AddChild(hero);
        hero.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

        Tween scaleTween = hero.CreateTween();
        scaleTween.TweenInterval(ClashTime);
        scaleTween.TweenProperty(hero, "scale", new Vector2(1.15f, 1.15f), 0.12f)
            .SetTrans(Tween.TransitionType.Back)
            .SetEase(Tween.EaseType.Out);
        scaleTween.TweenProperty(hero, "scale", Vector2.One, 0.10f)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.Out);
        scaleTween.TweenProperty(hero, "scale", new Vector2(1.05f, 1.05f), 0.35f)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.InOut);
        scaleTween.TweenProperty(hero, "scale", Vector2.One, 0.35f)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.InOut);
        scaleTween.TweenProperty(hero, "scale", new Vector2(1.10f, 1.10f), ExitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(scaleTween, ownedTweens);

        Tween modTween = hero.CreateTween();
        modTween.TweenInterval(ClashTime);
        modTween.TweenProperty(hero, "modulate", new Color(1.9f, 2.0f, 1.7f, 1f), 0.06f);
        modTween.TweenProperty(hero, "modulate", Colors.White, 0.16f);
        modTween.TweenInterval(Math.Max(0.25f, exitStart - ClashTime - 0.22f));
        modTween.TweenProperty(hero, "modulate:a", 0f, ExitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(modTween, ownedTweens);

        Tween posTween = hero.CreateTween();
        posTween.TweenInterval(exitStart);
        posTween.TweenProperty(hero, "position:y", -18f, ExitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(posTween, ownedTweens);
    }

    /// <summary>杠（1.55s）— 天降金色雷霆 + 高空重砸挤压 + 冲天金柱 + 3px 震屏。</summary>
    private void PlayKongThunderSlam(
        Control fxRoot,
        Control container,
        Texture2D mainTex,
        Vector2 fxSize,
        CanvasItemMaterial addMat,
        float totalSeconds,
        List<Tween> ownedTweens)
    {
        Color gold = new(1.00f, 0.78f, 0.18f, 1f);
        Color amber = new(1.00f, 0.45f, 0.14f, 1f);
        const float ImpactTime = 0.14f;
        const float ExitSeconds = 0.28f;
        float exitStart = totalSeconds - ExitSeconds;
        float maxDim = Math.Max(fxSize.X, fxSize.Y);

        // 垂直金色闪电劈下
        SpawnLightning(container, fxSize, addMat, new Vector2(180f, 540f), 0f, gold, new Vector2(0f, -110f), 0.00f, 0.28f, ownedTweens);

        // 冲天金柱
        SpawnPillar(container, fxSize, addMat, new Vector2(210f, 520f), gold, ImpactTime, exitStart, ExitSeconds, ownedTweens);
        SpawnGlow(container, fxSize, addMat, maxDim * 1.65f, gold, ImpactTime, exitStart, ExitSeconds, ownedTweens);
        SpawnRings(container, fxSize, addMat, maxDim * 1.05f, gold, amber, count: 3, startDelay: ImpactTime, stagger: 0.08f, endScale: 2.55f, ownedTweens);
        SpawnBurstSparks(container, fxSize, addMat, count: 28, startDelay: ImpactTime, primary: gold, secondary: amber, minVel: 160f, maxVel: 340f, lifetime: 0.92f, ownedTweens);
        SpawnDriftParticles(container, fxSize, addMat, count: 12, startDelay: ImpactTime, color: gold, gravityY: -55f, radius: 95f, lifetime: 1.35f, ownedTweens);
        SpawnShake(fxRoot, startDelay: ImpactTime, amplitude: 3f, duration: 0.16f, ownedTweens);

        // 狂草「杠」从 y-220 垂直重砸落地并做挤压回弹
        var hero = CreateSkillSprite(mainTex, fxSize);
        hero.PivotOffset = fxSize * 0.5f;
        hero.Position = new Vector2(0f, -220f);
        hero.Scale = new Vector2(1.60f, 1.60f);
        hero.Modulate = new Color(2.1f, 2.0f, 1.5f, 0f);
        container.AddChild(hero);
        hero.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

        Tween posTween = hero.CreateTween();
        posTween.TweenProperty(hero, "position:y", 0f, ImpactTime)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.In);
        posTween.TweenInterval(Math.Max(0.25f, exitStart - ImpactTime));
        posTween.TweenProperty(hero, "position:y", -18f, ExitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(posTween, ownedTweens);

        Tween scaleTween = hero.CreateTween();
        scaleTween.TweenProperty(hero, "scale", new Vector2(1.22f, 0.82f), ImpactTime)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.In);
        scaleTween.TweenProperty(hero, "scale", Vector2.One, 0.14f)
            .SetTrans(Tween.TransitionType.Back)
            .SetEase(Tween.EaseType.Out);
        scaleTween.TweenProperty(hero, "scale", new Vector2(1.06f, 1.06f), 0.42f)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.InOut);
        scaleTween.TweenProperty(hero, "scale", Vector2.One, 0.42f)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.InOut);
        scaleTween.TweenProperty(hero, "scale", new Vector2(1.12f, 1.12f), ExitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(scaleTween, ownedTweens);

        Tween modTween = hero.CreateTween();
        modTween.TweenProperty(hero, "modulate", new Color(2.2f, 2.0f, 1.5f, 1f), 0.08f);
        modTween.TweenInterval(ImpactTime - 0.08f);
        modTween.TweenProperty(hero, "modulate", Colors.White, 0.18f);
        modTween.TweenInterval(Math.Max(0.25f, exitStart - ImpactTime - 0.18f));
        modTween.TweenProperty(hero, "modulate:a", 0f, ExitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(modTween, ownedTweens);
    }

    /// <summary>自摸（2.15s，赢家座位原地爆发）— 冲天金柱 + 旋转金阳 + 金红双色烟花 + 飘落星雨。</summary>
    private void PlayWinCelebration(
        Control container,
        Texture2D mainTex,
        Vector2 fxSize,
        CanvasItemMaterial addMat,
        float totalSeconds,
        List<Tween> ownedTweens)
    {
        Color gold = new(1.00f, 0.78f, 0.22f, 1f);
        Color vermilion = new(1.00f, 0.34f, 0.22f, 1f);
        const float SlamTime = 0.22f;
        const float ExitSeconds = 0.28f;
        float exitStart = totalSeconds - ExitSeconds;
        float maxDim = Math.Max(fxSize.X, fxSize.Y);

        SpawnPillar(container, fxSize, addMat, new Vector2(240f, 540f), gold, 0.04f, exitStart, ExitSeconds, ownedTweens);
        SpawnSunburst(container, fxSize, addMat, maxDim * 1.95f, gold, totalSeconds, exitStart, ExitSeconds, rotRad: 0.96f, ownedTweens);
        SpawnGlow(container, fxSize, addMat, maxDim * 1.60f, gold, 0.02f, exitStart, ExitSeconds, ownedTweens);
        SpawnRings(container, fxSize, addMat, maxDim * 0.95f, gold, vermilion, count: 3, startDelay: 0.04f, stagger: 0.10f, endScale: 2.35f, ownedTweens);
        SpawnEchoes(container, mainTex, fxSize, count: 2, startDelay: 0.08f, ownedTweens);
        SpawnBurstSparks(container, fxSize, addMat, count: 40, startDelay: 0.06f, primary: gold, secondary: vermilion, minVel: 150f, maxVel: 340f, lifetime: 1.00f, ownedTweens);
        SpawnDriftParticles(container, fxSize, addMat, count: 28, startDelay: 0.12f, color: gold, gravityY: 35f, radius: 140f, lifetime: 1.65f, ownedTweens);

        // 狂草「自摸」白热砸入 + 呼吸驻留
        var hero = CreateSkillSprite(mainTex, fxSize);
        hero.PivotOffset = fxSize * 0.5f;
        hero.Scale = new Vector2(2.30f, 2.30f);
        hero.Modulate = new Color(2.2f, 2.1f, 1.8f, 0f);
        container.AddChild(hero);
        hero.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

        float breathHalf = Math.Max(0.25f, (exitStart - SlamTime) * 0.5f);
        Tween scaleTween = hero.CreateTween();
        scaleTween.TweenProperty(hero, "scale", Vector2.One, SlamTime)
            .SetTrans(Tween.TransitionType.Back)
            .SetEase(Tween.EaseType.Out);
        scaleTween.TweenProperty(hero, "scale", new Vector2(1.06f, 1.06f), breathHalf)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.InOut);
        scaleTween.TweenProperty(hero, "scale", Vector2.One, breathHalf)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.InOut);
        scaleTween.TweenProperty(hero, "scale", new Vector2(1.12f, 1.12f), ExitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(scaleTween, ownedTweens);

        Tween modTween = hero.CreateTween();
        modTween.TweenProperty(hero, "modulate", new Color(2.0f, 1.9f, 1.5f, 1f), 0.08f);
        modTween.TweenProperty(hero, "modulate", Colors.White, 0.18f);
        modTween.TweenInterval(Math.Max(0.30f, exitStart - 0.26f));
        modTween.TweenProperty(hero, "modulate:a", 0f, ExitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(modTween, ownedTweens);

        Tween posTween = hero.CreateTween();
        posTween.TweenInterval(exitStart);
        posTween.TweenProperty(hero, "position:y", -18f, ExitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(posTween, ownedTweens);
    }

    /// <summary>抢杠（2.20s，赢家座位原地爆发）— 斜向猩红雷霆截杀 + 倾斜重砸 + 5px 震屏。</summary>
    private void PlayRobKongAmbush(
        Control fxRoot,
        Control container,
        Texture2D mainTex,
        Vector2 fxSize,
        CanvasItemMaterial addMat,
        float totalSeconds,
        List<Tween> ownedTweens)
    {
        Color crimson = new(1.00f, 0.28f, 0.22f, 1f);
        Color gold = new(1.00f, 0.82f, 0.24f, 1f);
        const float SlamTime = 0.20f;
        const float ExitSeconds = 0.28f;
        float exitStart = totalSeconds - ExitSeconds;
        float maxDim = Math.Max(fxSize.X, fxSize.Y);

        // 斜向猩红雷霆劈裂（-26°）
        SpawnLightning(container, fxSize, addMat, new Vector2(210f, 580f), -0.45f, crimson, new Vector2(-10f, -20f), 0.00f, 0.34f, ownedTweens);
        if (_textures.Get(SlashTexturePath) is { } slashTex)
        {
            SpawnSlashBurst(container, slashTex, fxSize, addMat, maxDim * 1.85f, 130f, -0.32f, crimson, 0.02f, 0.42f, ownedTweens);
            SpawnSlashBurst(container, slashTex, fxSize, addMat, maxDim * 1.55f, 95f, -0.32f, gold, 0.07f, 0.36f, ownedTweens);
        }

        SpawnSunburst(container, fxSize, addMat, maxDim * 1.95f, crimson, totalSeconds, exitStart, ExitSeconds, rotRad: -0.96f, ownedTweens);
        SpawnGlow(container, fxSize, addMat, maxDim * 1.65f, crimson, 0.02f, exitStart, ExitSeconds, ownedTweens);
        SpawnRings(container, fxSize, addMat, maxDim * 0.98f, crimson, gold, count: 3, startDelay: 0.04f, stagger: 0.09f, endScale: 2.50f, ownedTweens);
        SpawnEchoes(container, mainTex, fxSize, count: 2, startDelay: 0.08f, ownedTweens);
        SpawnBurstSparks(container, fxSize, addMat, count: 44, startDelay: 0.05f, primary: crimson, secondary: gold, minVel: 180f, maxVel: 380f, lifetime: 1.00f, ownedTweens);
        SpawnShake(fxRoot, startDelay: 0.05f, amplitude: 5f, duration: 0.22f, ownedTweens);

        // 狂草「抢杠」倾斜 -8° 凌厉重砸，回正至 -1.7° 驻留
        var hero = CreateSkillSprite(mainTex, fxSize);
        hero.PivotOffset = fxSize * 0.5f;
        hero.Scale = new Vector2(2.50f, 2.50f);
        hero.Rotation = -0.14f;
        hero.Modulate = new Color(2.4f, 1.8f, 1.5f, 0f);
        container.AddChild(hero);
        hero.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

        float breathHalf = Math.Max(0.25f, (exitStart - SlamTime) * 0.5f);
        Tween scaleTween = hero.CreateTween();
        scaleTween.TweenProperty(hero, "scale", Vector2.One, SlamTime)
            .SetTrans(Tween.TransitionType.Back)
            .SetEase(Tween.EaseType.Out);
        scaleTween.TweenProperty(hero, "scale", new Vector2(1.06f, 1.06f), breathHalf)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.InOut);
        scaleTween.TweenProperty(hero, "scale", Vector2.One, breathHalf)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.InOut);
        scaleTween.TweenProperty(hero, "scale", new Vector2(1.14f, 1.14f), ExitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(scaleTween, ownedTweens);

        Tween rotTween = hero.CreateTween();
        rotTween.TweenProperty(hero, "rotation", -0.03f, SlamTime + 0.06f)
            .SetTrans(Tween.TransitionType.Back)
            .SetEase(Tween.EaseType.Out);
        TrackTween(rotTween, ownedTweens);

        Tween modTween = hero.CreateTween();
        modTween.TweenProperty(hero, "modulate", new Color(2.2f, 1.7f, 1.4f, 1f), 0.07f);
        modTween.TweenProperty(hero, "modulate", Colors.White, 0.17f);
        modTween.TweenInterval(Math.Max(0.30f, exitStart - 0.24f));
        modTween.TweenProperty(hero, "modulate:a", 0f, ExitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(modTween, ownedTweens);

        Tween posTween = hero.CreateTween();
        posTween.TweenInterval(exitStart);
        posTween.TweenProperty(hero, "position:y", -18f, ExitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(posTween, ownedTweens);
    }

    private void SpawnSunburst(
        Control container,
        Vector2 fxSize,
        CanvasItemMaterial addMat,
        float sunDim,
        Color color,
        float totalSeconds,
        float exitStart,
        float exitSeconds,
        float rotRad,
        List<Tween> ownedTweens)
    {
        if (_textures.Get(SunburstTexturePath) is not { } sunTex)
        {
            return;
        }

        var sunSize = new Vector2(sunDim, sunDim);
        var sun = CreateSkillSprite(sunTex, sunSize);
        sun.Material = addMat;
        sun.PivotOffset = sunSize * 0.5f;
        sun.Position = (fxSize - sunSize) * 0.5f;
        sun.Scale = new Vector2(0.30f, 0.30f);
        sun.Modulate = new Color(color.R, color.G, color.B, 0f);
        container.AddChild(sun);

        Tween s = sun.CreateTween();
        s.TweenProperty(sun, "scale", Vector2.One, 0.22f)
            .SetTrans(Tween.TransitionType.Back)
            .SetEase(Tween.EaseType.Out);
        s.TweenProperty(sun, "scale", new Vector2(1.08f, 1.08f), totalSeconds - 0.22f)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.Out);
        TrackTween(s, ownedTweens);

        Tween r = sun.CreateTween();
        r.TweenProperty(sun, "rotation", rotRad, totalSeconds)
            .SetTrans(Tween.TransitionType.Linear);
        TrackTween(r, ownedTweens);

        Tween a = sun.CreateTween();
        a.TweenProperty(sun, "modulate:a", 0.78f, 0.16f);
        a.TweenInterval(Math.Max(0.20f, exitStart - 0.16f));
        a.TweenProperty(sun, "modulate:a", 0f, exitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(a, ownedTweens);
    }

    private void SpawnGlow(
        Control container,
        Vector2 fxSize,
        CanvasItemMaterial addMat,
        float glowDim,
        Color color,
        float startDelay,
        float exitStart,
        float exitSeconds,
        List<Tween> ownedTweens)
    {
        if (_textures.Get(GlowTexturePath) is not { } glowTex)
        {
            return;
        }

        var glowSize = new Vector2(glowDim, glowDim);
        var glow = CreateSkillSprite(glowTex, glowSize);
        glow.Material = addMat;
        glow.PivotOffset = glowSize * 0.5f;
        glow.Position = (fxSize - glowSize) * 0.5f;
        glow.Scale = new Vector2(0.40f, 0.40f);
        glow.Modulate = new Color(color.R, color.G, color.B, 0f);
        container.AddChild(glow);

        Tween s = glow.CreateTween();
        if (startDelay > 0f)
        {
            s.TweenInterval(startDelay);
        }

        s.TweenProperty(glow, "scale", new Vector2(1.50f, 1.50f), 0.28f)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.Out);
        s.TweenProperty(glow, "scale", new Vector2(1.22f, 1.22f), 0.42f)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.InOut);
        TrackTween(s, ownedTweens);

        Tween a = glow.CreateTween();
        if (startDelay > 0f)
        {
            a.TweenInterval(startDelay);
        }

        a.TweenProperty(glow, "modulate:a", 0.90f, 0.14f);
        a.TweenProperty(glow, "modulate:a", 0.45f, Math.Max(0.20f, exitStart - startDelay - 0.14f));
        a.TweenProperty(glow, "modulate:a", 0f, exitSeconds)
            .SetTrans(Tween.TransitionType.Sine)
            .SetEase(Tween.EaseType.In);
        TrackTween(a, ownedTweens);
    }

    private void SpawnLightning(
        Control container,
        Vector2 fxSize,
        CanvasItemMaterial addMat,
        Vector2 boltSize,
        float rotationRad,
        Color color,
        Vector2 offset,
        float startDelay,
        float duration,
        List<Tween> ownedTweens)
    {
        if (_textures.Get(LightningTexturePath) is not { } boltTex)
        {
            return;
        }

        var bolt = CreateSkillSprite(boltTex, boltSize);
        bolt.Material = addMat;
        bolt.PivotOffset = boltSize * 0.5f;
        bolt.Position = (fxSize - boltSize) * 0.5f + offset;
        bolt.Rotation = rotationRad;
        bolt.Modulate = new Color(2.0f, 1.9f, 1.6f, 0f);
        container.AddChild(bolt);

        Tween t = bolt.CreateTween();
        if (startDelay > 0f)
        {
            t.TweenInterval(startDelay);
        }

        t.TweenCallback(Callable.From(() =>
        {
            if (GodotObject.IsInstanceValid(bolt))
            {
                bolt.Modulate = new Color(2.0f, 1.9f, 1.7f, 1f);
            }
        }));
        t.TweenProperty(bolt, "modulate", new Color(color.R * 1.4f, color.G * 1.4f, color.B * 1.4f, 0.95f), duration * 0.28f);
        t.TweenProperty(bolt, "modulate:a", 0.35f, duration * 0.18f);
        t.TweenProperty(bolt, "modulate:a", 0.90f, duration * 0.14f);
        t.TweenProperty(bolt, "modulate:a", 0f, duration * 0.40f);
        TrackTween(t, ownedTweens);
    }

    private void SpawnPillar(
        Control container,
        Vector2 fxSize,
        CanvasItemMaterial addMat,
        Vector2 pillarSize,
        Color color,
        float startDelay,
        float exitStart,
        float exitSeconds,
        List<Tween> ownedTweens)
    {
        if (_textures.Get(PillarTexturePath) is not { } pillarTex)
        {
            return;
        }

        var pillar = CreateSkillSprite(pillarTex, pillarSize);
        pillar.Material = addMat;
        pillar.PivotOffset = new Vector2(pillarSize.X * 0.5f, pillarSize.Y * 0.78f);
        pillar.Position = (fxSize - pillarSize) * 0.5f + new Vector2(0f, -110f);
        pillar.Scale = new Vector2(1.40f, 0.10f);
        pillar.Modulate = new Color(color.R, color.G, color.B, 0f);
        container.AddChild(pillar);

        Tween s = pillar.CreateTween();
        if (startDelay > 0f)
        {
            s.TweenInterval(startDelay);
        }

        s.Chain().SetParallel(true);
        s.TweenProperty(pillar, "scale:y", 1.55f, 0.24f)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.Out);
        s.TweenProperty(pillar, "scale:x", 0.42f, 0.55f)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.Out);
        TrackTween(s, ownedTweens);

        Tween a = pillar.CreateTween();
        if (startDelay > 0f)
        {
            a.TweenInterval(startDelay);
        }

        a.TweenProperty(pillar, "modulate:a", 0.85f, 0.10f);
        a.TweenProperty(pillar, "modulate:a", 0.35f, Math.Max(0.20f, exitStart - startDelay - 0.10f));
        a.TweenProperty(pillar, "modulate:a", 0f, exitSeconds);
        TrackTween(a, ownedTweens);
    }

    private void SpawnSlashBurst(
        Control container,
        Texture2D slashTex,
        Vector2 fxSize,
        CanvasItemMaterial addMat,
        float width,
        float height,
        float rotationRad,
        Color color,
        float startDelay,
        float duration,
        List<Tween> ownedTweens)
    {
        var slashSize = new Vector2(width, height);
        var slash = CreateSkillSprite(slashTex, slashSize);
        slash.Material = addMat;
        slash.PivotOffset = slashSize * 0.5f;
        slash.Position = (fxSize - slashSize) * 0.5f;
        slash.Rotation = rotationRad;
        slash.Scale = new Vector2(0.25f, 1.35f);
        slash.Modulate = new Color(color.R, color.G, color.B, 0f);
        container.AddChild(slash);

        Tween t = slash.CreateTween();
        if (startDelay > 0f)
        {
            t.TweenInterval(startDelay);
        }

        t.TweenCallback(Callable.From(() =>
        {
            if (GodotObject.IsInstanceValid(slash))
            {
                slash.Modulate = new Color(color.R, color.G, color.B, 0.95f);
            }
        }));
        t.Chain().SetParallel(true);
        t.TweenProperty(slash, "scale:x", 2.9f, duration)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.Out);
        t.TweenProperty(slash, "scale:y", 0.22f, duration)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.Out);
        t.TweenProperty(slash, "modulate:a", 0f, duration)
            .SetTrans(Tween.TransitionType.Quad)
            .SetEase(Tween.EaseType.In);
        TrackTween(t, ownedTweens);
    }

    private void SpawnRings(
        Control container,
        Vector2 fxSize,
        CanvasItemMaterial addMat,
        float ringBase,
        Color primary,
        Color secondary,
        int count,
        float startDelay,
        float stagger,
        float endScale,
        List<Tween> ownedTweens)
    {
        if (_textures.Get(RingTexturePath) is not { } ringTex)
        {
            return;
        }

        var ringSize = new Vector2(ringBase, ringBase);
        for (int i = 0; i < count; i++)
        {
            var ring = CreateSkillSprite(ringTex, ringSize);
            ring.Material = addMat;
            ring.PivotOffset = ringSize * 0.5f;
            ring.Position = (fxSize - ringSize) * 0.5f;
            ring.Scale = new Vector2(0.30f, 0.30f);
            Color rc = i % 2 == 0 ? primary : secondary;
            ring.Modulate = new Color(rc.R, rc.G, rc.B, 0f);
            container.AddChild(ring);

            float delay = startDelay + (i * stagger);
            Tween t = ring.CreateTween();
            if (delay > 0f)
            {
                t.TweenInterval(delay);
            }

            t.TweenCallback(Callable.From(() =>
            {
                if (GodotObject.IsInstanceValid(ring))
                {
                    ring.Modulate = new Color(rc.R, rc.G, rc.B, 0.95f);
                }
            }));
            t.Chain().SetParallel(true);
            t.TweenProperty(ring, "scale", new Vector2(endScale, endScale), 0.52f)
                .SetTrans(Tween.TransitionType.Cubic)
                .SetEase(Tween.EaseType.Out);
            t.TweenProperty(ring, "modulate:a", 0f, 0.52f)
                .SetTrans(Tween.TransitionType.Quad)
                .SetEase(Tween.EaseType.In);
            TrackTween(t, ownedTweens);
        }
    }

    private void SpawnEchoes(
        Control container,
        Texture2D mainTex,
        Vector2 fxSize,
        int count,
        float startDelay,
        List<Tween> ownedTweens)
    {
        for (int i = 0; i < count; i++)
        {
            var echo = CreateSkillSprite(mainTex, fxSize);
            echo.PivotOffset = fxSize * 0.5f;
            echo.Scale = Vector2.One;
            echo.Modulate = new Color(1f, 1f, 1f, 0f);
            container.AddChild(echo);
            echo.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

            float delay = startDelay + (i * 0.11f);
            Tween t = echo.CreateTween();
            t.TweenInterval(delay);
            t.TweenCallback(Callable.From(() =>
            {
                if (GodotObject.IsInstanceValid(echo))
                {
                    echo.Modulate = new Color(1f, 1f, 1f, 0.70f - (i * 0.18f));
                }
            }));
            t.Chain().SetParallel(true);
            t.TweenProperty(echo, "scale", new Vector2(1.70f + (i * 0.25f), 1.70f + (i * 0.25f)), 0.42f)
                .SetTrans(Tween.TransitionType.Cubic)
                .SetEase(Tween.EaseType.Out);
            t.TweenProperty(echo, "modulate:a", 0f, 0.42f)
                .SetTrans(Tween.TransitionType.Sine)
                .SetEase(Tween.EaseType.In);
            TrackTween(t, ownedTweens);
        }
    }

    private void SpawnBurstSparks(
        Control container,
        Vector2 fxSize,
        CanvasItemMaterial addMat,
        int count,
        float startDelay,
        Color primary,
        Color secondary,
        float minVel,
        float maxVel,
        float lifetime,
        List<Tween> ownedTweens)
    {
        if (count <= 0 || _textures.Get(SparkTexturePath) is not { } sparkTex)
        {
            return;
        }

        var ramp = new Gradient();
        ramp.SetColor(0, new Color(1f, 0.98f, 0.85f, 1f));
        ramp.AddPoint(0.45f, new Color(primary.R, primary.G, primary.B, 0.98f));
        ramp.SetColor(ramp.GetPointCount() - 1, new Color(secondary.R, secondary.G, secondary.B, 0f));

        var sparks = new CpuParticles2D
        {
            Texture = sparkTex,
            Material = addMat,
            Position = fxSize * 0.5f,
            Amount = count,
            Lifetime = lifetime,
            OneShot = true,
            Explosiveness = 0.90f,
            Spread = 180f,
            Direction = Vector2.Up,
            Gravity = new Vector2(0f, 80f),
            InitialVelocityMin = minVel,
            InitialVelocityMax = maxVel,
            ScaleAmountMin = 0.45f,
            ScaleAmountMax = 1.12f,
            ColorRamp = ramp,
            Emitting = false,
        };
        container.AddChild(sparks);

        if (startDelay <= 0f)
        {
            sparks.Emitting = true;
            return;
        }

        Tween t = sparks.CreateTween();
        t.TweenInterval(startDelay);
        t.TweenCallback(Callable.From(() =>
        {
            if (GodotObject.IsInstanceValid(sparks))
            {
                sparks.Emitting = true;
            }
        }));
        TrackTween(t, ownedTweens);
    }

    private void SpawnDriftParticles(
        Control container,
        Vector2 fxSize,
        CanvasItemMaterial addMat,
        int count,
        float startDelay,
        Color color,
        float gravityY,
        float radius,
        float lifetime,
        List<Tween> ownedTweens)
    {
        if (count <= 0 || _textures.Get(SparkTexturePath) is not { } sparkTex)
        {
            return;
        }

        var ramp = new Gradient();
        ramp.SetColor(0, new Color(1f, 0.96f, 0.72f, 0f));
        ramp.AddPoint(0.25f, new Color(1f, 0.92f, 0.55f, 0.95f));
        ramp.AddPoint(0.70f, new Color(color.R, color.G, color.B, 0.82f));
        ramp.SetColor(ramp.GetPointCount() - 1, new Color(color.R, color.G, color.B, 0f));

        var drift = new CpuParticles2D
        {
            Texture = sparkTex,
            Material = addMat,
            Position = fxSize * 0.5f,
            Amount = count,
            Lifetime = lifetime,
            OneShot = true,
            Explosiveness = 0.35f,
            EmissionShape = CpuParticles2D.EmissionShapeEnum.Sphere,
            EmissionSphereRadius = radius,
            Spread = 180f,
            Direction = Vector2.Up,
            Gravity = new Vector2(0f, gravityY),
            InitialVelocityMin = 20f,
            InitialVelocityMax = 75f,
            ScaleAmountMin = 0.32f,
            ScaleAmountMax = 0.78f,
            ColorRamp = ramp,
            Emitting = false,
        };
        container.AddChild(drift);

        if (startDelay <= 0f)
        {
            drift.Emitting = true;
            return;
        }

        Tween t = drift.CreateTween();
        t.TweenInterval(startDelay);
        t.TweenCallback(Callable.From(() =>
        {
            if (GodotObject.IsInstanceValid(drift))
            {
                drift.Emitting = true;
            }
        }));
        TrackTween(t, ownedTweens);
    }

    private void SpawnShake(Control target, float startDelay, float amplitude, float duration, List<Tween> ownedTweens)
    {
        int steps = Math.Max(4, (int)(duration / 0.035f));
        float stepSec = duration / steps;
        Tween t = target.CreateTween();
        if (startDelay > 0f)
        {
            t.TweenInterval(startDelay);
        }

        for (int i = 0; i < steps; i++)
        {
            float decay = 1f - ((float)i / steps);
            float ox = ((i % 2 == 0) ? 1f : -1f) * amplitude * decay;
            float oy = ((i % 3 == 0) ? 1f : -1f) * amplitude * 0.7f * decay;
            t.TweenProperty(target, "position", new Vector2(ox, oy), stepSec);
        }

        t.TweenProperty(target, "position", Vector2.Zero, 0.04f);
        TrackTween(t, ownedTweens);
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
}
