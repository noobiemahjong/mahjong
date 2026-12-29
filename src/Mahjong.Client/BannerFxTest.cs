using System;
using System.IO;
using Godot;
using Mahjong.Client.Input;
using Mahjong.Client.View;
using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;

namespace Mahjong.Client;

/// <summary>
/// 真实牌桌横幅特效测试场景：基于真实 <c>Table.tscn</c> 与固定种子对局状态，
/// 便于在 Godot 中直接预览「跟庄」「十二张落地」及 FIFO 串行动画队列效果（快捷键 1–6）。
/// </summary>
public partial class BannerFxTest : Control
{
    private const byte ViewerSeat = 0;
    private const ulong PreviewSeed = 20261228UL;
    private const int PreviewAdvanceTicks = 120;

    private readonly ClickRouter _clickRouter = new();
    private Table _table = null!;
    private ContentCatalog? _content;
    private TableCatalog? _tables;
    private GameSession? _session;
    private Label? _statusLabel;

    /// <summary>加载真实内容与固定种子局面，并构建左上角触发面板。</summary>
    public override void _Ready()
    {
        UiFont.Apply(this);
        _table = GetNode<Table>("Table");

        try
        {
            string contentDirectory = ClientContentPaths.Resolve();
            _content = ContentCatalog.Load(contentDirectory);
            _tables = TableCatalog.Load(Path.Combine(contentDirectory, "tables"));
        }
        catch (Exception exception)
        {
            GD.PrintErr($"banner fx test content load failed: {exception.GetType().Name}: {exception.Message}");
            GetTree().Quit(1);
            return;
        }

        _session = LocalSessionFactory.CreateFourBots(_content, _tables, PreviewSeed);
        _session.Start();
        for (int i = 0; i < PreviewAdvanceTicks; i++)
        {
            if (_session.IsGameOver || _session.State.RoundNo > 1)
            {
                break;
            }

            _session.Step(_session.Tick + 1);
            if (CountTotalDiscards(_session.State) >= 14)
            {
                break;
            }
        }

        RenderSnapshot();
        BuildControlPanel();
        GD.Print("BANNER FX TEST READY (keys 1-6)");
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
                TriggerFollowDiscard();
                break;
            case Key.Key2:
            case Key.Kp2:
                TriggerTwelveCards();
                break;
            case Key.Key3:
            case Key.Kp3:
                TriggerPongThenTwelveCards();
                break;
            case Key.Key4:
            case Key.Kp4:
                TriggerKongThenTwelveCards();
                break;
            case Key.Key5:
            case Key.Kp5:
                TriggerFullChain();
                break;
            case Key.Key6:
            case Key.Kp6:
                TriggerReset();
                break;
        }
    }

    private void RenderSnapshot()
    {
        if (_session is null || _content is null)
        {
            return;
        }

        string[] playerNames = ["玩家", "电脑1", "电脑2", "电脑3"];
        ushort[] avatarIds = [1, 2, 3, 4];
        TableViewState view = TableViewProjection.Project(
            _session,
            _content,
            ViewerSeat,
            selectedTileId: null,
            statusLine: "特效测试场景（按 1–6 或点击左上角按钮触发）",
            enabledActions: Array.Empty<CommandVerb>(),
            avatarIds: avatarIds,
            playerNames: playerNames,
            horseTiles: null,
            lastDiscardTileId: null,
            countdownSeconds: 15,
            spectatorModeLabel: null,
            revealedBySeat: null,
            lastDrawnBySeat: null,
            hasDrawnBySeat: null,
            tenpaiBuilder: null,
            tenpaiInRound: false,
            isBotBySeat: [false, true, true, true]);
        _clickRouter.BeginFrame();
        _table.Render(view, _clickRouter, _ => { }, _ => { });
    }

    private void BuildControlPanel()
    {
        var panel = new PanelContainer
        {
            Name = "FxTestPanel",
            Position = new Vector2(18f, 18f),
            ZIndex = 50,
            MouseFilter = MouseFilterEnum.Stop,
        };

        var style = new StyleBoxFlat
        {
            BgColor = new Color(0.05f, 0.08f, 0.07f, 0.84f),
            BorderColor = new Color(0.84f, 0.67f, 0.34f, 0.85f),
            BorderWidthLeft = 1,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = 8,
            CornerRadiusTopRight = 8,
            CornerRadiusBottomLeft = 8,
            CornerRadiusBottomRight = 8,
            ContentMarginLeft = 12,
            ContentMarginTop = 10,
            ContentMarginRight = 12,
            ContentMarginBottom = 10,
        };
        panel.AddThemeStyleboxOverride("panel", style);
        AddChild(panel);

        var vbox = new VBoxContainer();
        vbox.AddThemeConstantOverride("separation", 6);
        panel.AddChild(vbox);

        var title = new Label
        {
            Text = "横幅特效预览（1–6 快捷键）",
            Modulate = new Color(0.98f, 0.89f, 0.64f, 1f),
        };
        title.AddThemeFontSizeOverride("font_size", 15);
        vbox.AddChild(title);

        AddButton(vbox, "[1] 跟庄", TriggerFollowDiscard);
        AddButton(vbox, "[2] 十二张落地", TriggerTwelveCards);
        AddButton(vbox, "[3] 碰 → 十二张落地（队列）", TriggerPongThenTwelveCards);
        AddButton(vbox, "[4] 杠 → 十二张落地（队列）", TriggerKongThenTwelveCards);
        AddButton(vbox, "[5] 跟庄 → 杠 → 十二张落地", TriggerFullChain);
        AddButton(vbox, "[6] 清空动效", TriggerReset);

        _statusLabel = new Label
        {
            Text = "就绪",
            Modulate = new Color(0.84f, 0.90f, 0.86f, 0.95f),
        };
        _statusLabel.AddThemeFontSizeOverride("font_size", 13);
        vbox.AddChild(_statusLabel);

        UiFont.Apply(panel);
    }

    private static void AddButton(VBoxContainer parent, string text, Action handler)
    {
        var button = new Button
        {
            Text = text,
            Alignment = HorizontalAlignment.Left,
            CustomMinimumSize = new Vector2(236f, 30f),
            FocusMode = FocusModeEnum.None,
        };
        button.AddThemeFontSizeOverride("font_size", 14);
        button.Pressed += handler;
        parent.AddChild(button);
    }

    private void TriggerFollowDiscard()
    {
        _table.PlayTableBanner(TableBannerKind.FollowDiscard, "庄家（玩家）赔三家各 1 分");
        SetStatus("已入队：跟庄");
    }

    private void TriggerTwelveCards()
    {
        _table.PlayTableBanner(TableBannerKind.TwelveCardsLanded, "电脑1 即将承包三家");
        SetStatus("已入队：十二张落地");
    }

    private void TriggerPongThenTwelveCards()
    {
        _table.PlaySkillFx(0, SkillFxKind.Pong, "male");
        _table.PlayTableBanner(TableBannerKind.TwelveCardsLanded, "电脑2 即将承包三家");
        SetStatus("已入队：碰 → 十二张落地");
    }

    private void TriggerKongThenTwelveCards()
    {
        _table.PlaySkillFx(1, SkillFxKind.Kong, "male");
        _table.PlayTableBanner(TableBannerKind.TwelveCardsLanded, "电脑1 即将承包三家");
        SetStatus("已入队：杠 → 十二张落地");
    }

    private void TriggerFullChain()
    {
        _table.PlayTableBanner(TableBannerKind.FollowDiscard, "庄家（玩家）赔三家各 1 分");
        _table.PlaySkillFx(1, SkillFxKind.Kong, "male");
        _table.PlayTableBanner(TableBannerKind.TwelveCardsLanded, "电脑3 即将承包三家");
        SetStatus("已入队：跟庄 → 杠 → 十二张落地");
    }

    private void TriggerReset()
    {
        _table.ResetAnimations();
        SetStatus("已清空动效与队列");
    }

    private void SetStatus(string text)
    {
        if (_statusLabel is not null)
        {
            _statusLabel.Text = text;
        }
    }

    private static int CountTotalDiscards(GameState state)
    {
        int total = 0;
        for (int seat = 0; seat < GameState.PlayerCount; seat++)
        {
            total += state.Players[seat].Discards.Count;
        }

        return total;
    }
}
