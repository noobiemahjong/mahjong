using System;
using System.Collections.Generic;
using Godot;
using Mahjong.Client.Input;
using Mahjong.Client.UI;
using Mahjong.Client.View;
using Mahjong.Core.Content;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;

namespace Mahjong.Client;

/// <summary>
/// 局间结算弹窗实景测试场景：在真实 <c>Table.tscn</c> 上叠加 <c>RoundResultDialog.tscn</c>，
/// 用于同框对比牌桌大头像与结算大头像，并支持切换场景预设、弹窗显隐与手机小屏视感（快捷键 1-3 / M / Space）。
/// </summary>
public partial class RoundResultTest : Control
{
    private const byte ViewerSeat = 0;
    private const float MobilePreviewScale = 0.58f;
    private static readonly Vector2 DesignSize = new(1280f, 720f);

    private readonly ClickRouter _clickRouter = new();

    private Control _stage = null!;
    private Table _table = null!;
    private RoundResultDialog _dialog = null!;
    private Panel? _phoneBezel;
    private Button[] _presetButtons = [];
    private Button _mobileButton = null!;
    private Button _toggleDialogButton = null!;
    private Label _statusLabel = null!;

    private ContentCatalog? _content;
    private int _presetIndex;
    private bool _mobileScale;
    private bool _dialogVisible = true;
    private ushort _nextTileId = 1;

    private static readonly string[] PresetLabels =
    [
        "[1] 他家胡牌",
        "[2] 自摸胡牌",
        "[3] 本局流局",
    ];

    public override void _Ready()
    {
        UiFont.Apply(this);

        _stage = GetNode<Control>("%Stage");
        _table = GetNode<Table>("Stage/Table");
        _dialog = GetNode<RoundResultDialog>("Stage/RoundResultDialog");
        _dialog.ContinuePressed += OnContinuePressed;

        try
        {
            string contentDirectory = ClientContentPaths.Resolve();
            _content = ContentCatalog.Load(contentDirectory);
        }
        catch (Exception exception)
        {
            GD.PrintErr($"round result test content load failed: {exception.GetType().Name}: {exception.Message}");
            GetTree().Quit(1);
            return;
        }

        BuildBackgroundBackdrop();
        BuildControlBar();
        RenderBackdropTable();
        ShowPreset(0);

        Resized += ApplyStageTransform;
        ApplyStageTransform();
        GD.Print("ROUND RESULT TEST READY (keys 1-3 / M / Space)");
    }

    public override void _ExitTree()
    {
        Resized -= ApplyStageTransform;
        if (_dialog is not null && GodotObject.IsInstanceValid(_dialog))
        {
            _dialog.ContinuePressed -= OnContinuePressed;
        }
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
                ShowPreset(0);
                break;
            case Key.Key2:
            case Key.Kp2:
                ShowPreset(1);
                break;
            case Key.Key3:
            case Key.Kp3:
                ShowPreset(2);
                break;
            case Key.M:
                ToggleMobileScale();
                break;
            case Key.Space:
                ToggleDialogVisibility();
                break;
        }
    }

    private void OnContinuePressed()
    {
        ShowPreset((_presetIndex + 1) % PresetLabels.Length);
    }

    private void ShowPreset(int index)
    {
        _presetIndex = index;
        _dialogVisible = true;

        RoundSettlementData data = index switch
        {
            0 => BuildOtherWinPreset(),
            1 => BuildSelfWinPreset(),
            _ => BuildDrawPreset(),
        };

        _dialog.ShowResult(data);
        UpdateBarVisuals();
    }

    private void ToggleMobileScale()
    {
        _mobileScale = !_mobileScale;
        ApplyStageTransform();
        UpdateBarVisuals();
    }

    private void ToggleDialogVisibility()
    {
        _dialogVisible = !_dialogVisible;
        if (_dialogVisible)
        {
            ShowPreset(_presetIndex);
        }
        else
        {
            _dialog.HideDialog();
            UpdateBarVisuals();
        }
    }

    private void BuildBackgroundBackdrop()
    {
        var backdrop = new ColorRect
        {
            Color = new Color(0.02f, 0.05f, 0.04f, 1f),
            MouseFilter = MouseFilterEnum.Ignore,
            ZIndex = -10,
        };
        AddChild(backdrop);
        MoveChild(backdrop, 0);
        backdrop.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        _phoneBezel = new Panel
        {
            Visible = false,
            MouseFilter = MouseFilterEnum.Ignore,
            ZIndex = -5,
        };
        _phoneBezel.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.05f, 0.06f, 0.07f, 0.96f),
            BorderColor = new Color(0.45f, 0.50f, 0.52f, 0.85f),
            BorderWidthLeft = 3,
            BorderWidthTop = 3,
            BorderWidthRight = 3,
            BorderWidthBottom = 3,
            CornerRadiusTopLeft = 24,
            CornerRadiusTopRight = 24,
            CornerRadiusBottomLeft = 24,
            CornerRadiusBottomRight = 24,
            ShadowColor = new Color(0f, 0f, 0f, 0.6f),
            ShadowSize = 18,
        });
        AddChild(_phoneBezel);
        MoveChild(_phoneBezel, 1);
    }

    private void ApplyStageTransform()
    {
        if (_stage is null || !GodotObject.IsInstanceValid(_stage))
        {
            return;
        }

        if (!_mobileScale)
        {
            _stage.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            _stage.Scale = Vector2.One;
            if (_phoneBezel is not null)
            {
                _phoneBezel.Visible = false;
            }

            return;
        }

        Vector2 avail = Size;
        if (avail.X <= 1f || avail.Y <= 1f)
        {
            avail = DesignSize;
        }

        float fit = MathF.Min(avail.X / DesignSize.X, avail.Y / DesignSize.Y);
        float scale = fit * MobilePreviewScale;

        _stage.SetAnchorsPreset(LayoutPreset.TopLeft);
        _stage.Size = DesignSize;
        _stage.Scale = new Vector2(scale, scale);
        Vector2 scaledSize = DesignSize * scale;
        Vector2 pos = new((avail.X - scaledSize.X) * 0.5f, (avail.Y - scaledSize.Y) * 0.5f - 24f);
        _stage.Position = pos;

        if (_phoneBezel is not null)
        {
            Vector2 pad = new(44f, 24f);
            _phoneBezel.Visible = true;
            _phoneBezel.Size = DesignSize + pad;
            _phoneBezel.Scale = new Vector2(scale, scale);
            _phoneBezel.Position = pos - pad * 0.5f * scale;
        }
    }

    private void BuildControlBar()
    {
        var anchor = new Control
        {
            ZIndex = 100,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        anchor.SetAnchorsPreset(LayoutPreset.BottomWide);
        anchor.OffsetTop = -84f;
        anchor.OffsetBottom = -10f;
        AddChild(anchor);

        var center = new CenterContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
        };
        anchor.AddChild(center);
        center.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        var panel = new PanelContainer
        {
            MouseFilter = MouseFilterEnum.Stop,
        };
        panel.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.03f, 0.13f, 0.10f, 0.90f),
            BorderColor = new Color(0.84f, 0.72f, 0.38f, 0.75f),
            BorderWidthLeft = 1,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = 12,
            CornerRadiusTopRight = 12,
            CornerRadiusBottomLeft = 12,
            CornerRadiusBottomRight = 12,
            ContentMarginLeft = 12,
            ContentMarginRight = 12,
            ContentMarginTop = 6,
            ContentMarginBottom = 6,
        });
        center.AddChild(panel);

        var vbox = new VBoxContainer();
        vbox.AddThemeConstantOverride("separation", 4);
        panel.AddChild(vbox);

        var row = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        row.AddThemeConstantOverride("separation", 6);
        vbox.AddChild(row);

        _presetButtons = new Button[PresetLabels.Length];
        for (int i = 0; i < PresetLabels.Length; i++)
        {
            int captured = i;
            var btn = MakeBarButton(PresetLabels[i], 124, () => ShowPreset(captured));
            _presetButtons[i] = btn;
            row.AddChild(btn);
        }

        row.AddChild(new VSeparator());

        _mobileButton = MakeBarButton("[M] 手机视感: 关", 136, ToggleMobileScale);
        row.AddChild(_mobileButton);

        _toggleDialogButton = MakeBarButton("[Space] 隐藏弹窗", 142, ToggleDialogVisibility);
        row.AddChild(_toggleDialogButton);

        _statusLabel = new Label
        {
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _statusLabel.AddThemeFontSizeOverride("font_size", 12);
        _statusLabel.AddThemeColorOverride("font_color", new Color(0.86f, 0.94f, 0.89f, 0.92f));
        vbox.AddChild(_statusLabel);

        UiFont.Apply(panel);
    }

    private void UpdateBarVisuals()
    {
        for (int i = 0; i < _presetButtons.Length; i++)
        {
            bool active = i == _presetIndex;
            _presetButtons[i].Modulate = active ? new Color(1.0f, 0.95f, 0.65f, 1f) : Colors.White;
            _presetButtons[i].Text = active ? $"● {PresetLabels[i]}" : PresetLabels[i];
        }

        _mobileButton.Text = _mobileScale ? "[M] 手机视感: 开" : "[M] 手机视感: 关";
        _mobileButton.Modulate = _mobileScale ? new Color(1.0f, 0.95f, 0.65f, 1f) : Colors.White;
        _toggleDialogButton.Text = _dialogVisible ? "[Space] 隐藏弹窗" : "[Space] 显示弹窗";

        string scaleText = _mobileScale ? "手机视感（58%）" : "满屏实景";
        _statusLabel.Text = $"{scaleText} · 当前预设：{PresetLabels[_presetIndex]} · 大头像 84×86（无分数胶囊） · 点击「继续」可切换";
    }

    private static Button MakeBarButton(string text, float minWidth, Action onPressed)
    {
        var btn = new Button
        {
            Text = text,
            CustomMinimumSize = new Vector2(minWidth, 30f),
            FocusMode = FocusModeEnum.None,
        };
        btn.AddThemeFontSizeOverride("font_size", 13);
        btn.Pressed += onPressed;
        return btn;
    }

    private void RenderBackdropTable()
    {
        if (_content is null)
        {
            return;
        }

        var state = new GameState { RoundNo = 4, CurrentSeat = 3 };
        var usedIds = new HashSet<ushort>();
        Tile Take(ushort cardId)
        {
            usedIds.Add(cardId);
            return new Tile(cardId, _content.GetTileType((ushort)((cardId - 1) / 4)));
        }

        state.Players[0].IsBanker = true;
        state.Players[0].Score = 5;
        state.Players[1].Score = 4;
        state.Players[2].Score = -10;
        state.Players[3].Score = 1;

        ushort[] selfHand = [1, 5, 6, 9, 10, 73, 74, 49, 53, 57, 61, 65, 69];
        foreach (ushort id in selfHand)
        {
            state.Players[0].Hand.Append(Take(id));
        }

        ushort[] seat1Hand = [2, 7, 11, 13, 17, 21, 25, 29, 33, 37, 41, 45, 50];
        foreach (ushort id in seat1Hand)
        {
            state.Players[1].Hand.Append(Take(id));
        }

        ushort[] seat2Hand = [3, 8, 12, 14, 18, 22, 26, 30, 34, 38, 42, 46, 51];
        foreach (ushort id in seat2Hand)
        {
            state.Players[2].Hand.Append(Take(id));
        }

        ushort[] seat3Hand = [4, 15, 19, 23, 27, 31, 35, 39, 43, 47, 52, 54, 58];
        foreach (ushort id in seat3Hand)
        {
            state.Players[3].Hand.Append(Take(id));
        }

        state.Players[0].Discards.Append(Take(89));
        state.Players[0].Discards.Append(Take(93));
        state.Players[1].Discards.Append(Take(97));
        state.Players[2].Discards.Append(Take(101));
        state.Players[3].Discards.Append(Take(105));

        for (ushort id = 1; id <= 136 && state.Wall.Count < 32; id++)
        {
            if (!usedIds.Contains(id))
            {
                state.Wall.Append(Take(id));
            }
        }

        TableViewState view = TableViewProjection.Project(
            state,
            _ => SeatState.Online,
            _content,
            ViewerSeat,
            selectedTileId: null,
            statusLine: string.Empty,
            enabledActions: Array.Empty<CommandVerb>(),
            avatarIds: [1, 2, 3, 4],
            playerNames: ["芋头", "阿玲", "大侠风", "阿梨"],
            horseTiles: null,
            lastDiscardTileId: null,
            countdownSeconds: -1,
            spectatorModeLabel: null,
            revealedBySeat: null,
            lastDrawnBySeat: new ushort?[GameState.PlayerCount],
            hasDrawnBySeat: new bool[GameState.PlayerCount],
            tenpaiBuilder: null,
            tenpaiInRound: false,
            isBotBySeat: [false, true, true, true]);

        _clickRouter.BeginFrame();
        _table.Render(view, _clickRouter, _ => { }, _ => { });
    }

    private RoundSettlementData BuildOtherWinPreset()
    {
        _nextTileId = 1;

        var rows = new List<RoundSettlementRow>(4)
        {
            new(
                Seat: 0,
                RelativeSeat: 0,
                Name: "芋头",
                AvatarId: 1,
                IsBanker: true,
                IsWinner: false,
                ScoreDelta: -2,
                TotalScore: 5,
                ActionTags: Array.Empty<SettlementActionTag>(),
                MeldGroups:
                [
                    Meld(MeldKind.Pong, 20, 20, 20),
                    Meld(MeldKind.Pong, 19, 19, 19),
                ],
                HandTiles: Tiles(0, 1, 1, 2, 2, 18, 18),
                WinningTile: null,
                IsBot: false),
            new(
                Seat: 1,
                RelativeSeat: 1,
                Name: "阿玲",
                AvatarId: 2,
                IsBanker: false,
                IsWinner: false,
                ScoreDelta: -4,
                TotalScore: 4,
                ActionTags:
                [
                    new("明杠", SettlementTagTone.Kong),
                    new("抢杠包三家", SettlementTagTone.Penalty),
                ],
                MeldGroups:
                [
                    Meld(MeldKind.KongExposed, 27, 27, 27, 27),
                    Meld(MeldKind.Pong, 11, 11, 11),
                ],
                HandTiles: Tiles(3, 4, 9, 12, 13, 18, 18),
                WinningTile: null,
                IsBot: true),
            new(
                Seat: 2,
                RelativeSeat: 2,
                Name: "大侠风",
                AvatarId: 3,
                IsBanker: false,
                IsWinner: false,
                ScoreDelta: -4,
                TotalScore: -10,
                ActionTags: Array.Empty<SettlementActionTag>(),
                MeldGroups:
                [
                    Meld(MeldKind.Pong, 5, 5, 5),
                ],
                HandTiles: TilesWithJoker([31, 1, 3, 6, 7, 10, 10, 23, 18, 25], jokerTypeId: 31),
                WinningTile: null,
                IsBot: true),
            new(
                Seat: 3,
                RelativeSeat: 3,
                Name: "阿梨",
                AvatarId: 4,
                IsBanker: false,
                IsWinner: true,
                ScoreDelta: 10,
                TotalScore: 1,
                ActionTags:
                [
                    new("抢杠胡", SettlementTagTone.Win),
                    new("破庄", SettlementTagTone.Bonus),
                    new("中马", SettlementTagTone.Bonus),
                ],
                MeldGroups:
                [
                    Meld(MeldKind.Pong, 8, 8, 8),
                    Meld(MeldKind.Pong, 17, 17, 17),
                ],
                HandTiles: TilesWithJoker([31, 9, 12, 13, 21, 24, 26], jokerTypeId: 31),
                WinningTile: MakeTile(15, isWinning: true),
                IsBot: true),
        };

        TileView[] horses =
        [
            MakeTile(18, isWinning: true),
            MakeTile(26),
            MakeTile(33),
            MakeTile(28),
        ];

        return new RoundSettlementData(
            RoundNo: 4,
            BannerKind: RoundResultBannerKind.Lose,
            Rows: rows,
            Horses: horses,
            IsLan: false,
            IsSpectator: false,
            CountdownSeconds: -1);
    }

    private RoundSettlementData BuildSelfWinPreset()
    {
        _nextTileId = 1;

        var rows = new List<RoundSettlementRow>(4)
        {
            new(
                Seat: 0,
                RelativeSeat: 0,
                Name: "芋头",
                AvatarId: 1,
                IsBanker: true,
                IsWinner: true,
                ScoreDelta: 18,
                TotalScore: 23,
                ActionTags:
                [
                    new("自摸", SettlementTagTone.Win),
                    new("无鬼", SettlementTagTone.Bonus),
                    new("中马×2", SettlementTagTone.Bonus),
                ],
                MeldGroups:
                [
                    Meld(MeldKind.KongConcealed, true, 21, 21, 21, 21),
                ],
                HandTiles: Tiles(0, 1, 2, 10, 11, 12, 14, 15, 16, 27),
                WinningTile: MakeTile(27, isWinning: true),
                IsBot: false),
            new(
                Seat: 1,
                RelativeSeat: 1,
                Name: "阿玲",
                AvatarId: 2,
                IsBanker: false,
                IsWinner: false,
                ScoreDelta: -6,
                TotalScore: -2,
                ActionTags: Array.Empty<SettlementActionTag>(),
                MeldGroups: Array.Empty<MeldGroupView>(),
                HandTiles: Tiles(0, 3, 4, 7, 8, 9, 13, 14, 17, 19, 22, 24, 29),
                WinningTile: null,
                IsBot: true),
            new(
                Seat: 2,
                RelativeSeat: 2,
                Name: "超级无敌麻将王",
                AvatarId: 3,
                IsBanker: false,
                IsWinner: false,
                ScoreDelta: -6,
                TotalScore: -16,
                ActionTags: Array.Empty<SettlementActionTag>(),
                MeldGroups: [Meld(MeldKind.Pong, 32, 32, 32)],
                HandTiles: Tiles(1, 2, 5, 6, 11, 12, 18, 19, 25, 26),
                WinningTile: null,
                IsBot: false),
            new(
                Seat: 3,
                RelativeSeat: 3,
                Name: "阿梨",
                AvatarId: 4,
                IsBanker: false,
                IsWinner: false,
                ScoreDelta: -6,
                TotalScore: -5,
                ActionTags: Array.Empty<SettlementActionTag>(),
                MeldGroups: Array.Empty<MeldGroupView>(),
                HandTiles: Tiles(2, 3, 4, 9, 10, 11, 15, 15, 20, 21, 22, 30, 30),
                WinningTile: null,
                IsBot: true),
        };

        TileView[] horses =
        [
            MakeTile(0, isWinning: true),
            MakeTile(4),
            MakeTile(18, isWinning: true),
            MakeTile(31),
        ];

        return new RoundSettlementData(
            RoundNo: 5,
            BannerKind: RoundResultBannerKind.Win,
            Rows: rows,
            Horses: horses,
            IsLan: true,
            IsSpectator: false,
            CountdownSeconds: 22);
    }

    private RoundSettlementData BuildDrawPreset()
    {
        _nextTileId = 1;

        var rows = new List<RoundSettlementRow>(4)
        {
            new(
                Seat: 0,
                RelativeSeat: 0,
                Name: "芋头",
                AvatarId: 1,
                IsBanker: true,
                IsWinner: false,
                ScoreDelta: 0,
                TotalScore: 23,
                ActionTags: Array.Empty<SettlementActionTag>(),
                MeldGroups: Array.Empty<MeldGroupView>(),
                HandTiles: Tiles(0, 1, 2, 4, 5, 6, 11, 12, 13, 22, 23, 24, 33),
                WinningTile: null,
                IsBot: false),
            new(
                Seat: 1,
                RelativeSeat: 1,
                Name: "阿玲",
                AvatarId: 2,
                IsBanker: false,
                IsWinner: false,
                ScoreDelta: 0,
                TotalScore: -2,
                ActionTags: Array.Empty<SettlementActionTag>(),
                MeldGroups: [Meld(MeldKind.Pong, 28, 28, 28)],
                HandTiles: Tiles(2, 3, 7, 8, 9, 14, 15, 18, 25, 26),
                WinningTile: null,
                IsBot: true),
            new(
                Seat: 2,
                RelativeSeat: 2,
                Name: "大侠风",
                AvatarId: 3,
                IsBanker: false,
                IsWinner: false,
                ScoreDelta: 0,
                TotalScore: -16,
                ActionTags: Array.Empty<SettlementActionTag>(),
                MeldGroups: Array.Empty<MeldGroupView>(),
                HandTiles: Tiles(1, 4, 6, 8, 10, 13, 15, 17, 19, 21, 24, 29, 32),
                WinningTile: null,
                IsBot: true),
            new(
                Seat: 3,
                RelativeSeat: 3,
                Name: "阿梨",
                AvatarId: 4,
                IsBanker: false,
                IsWinner: false,
                ScoreDelta: 0,
                TotalScore: -5,
                ActionTags: Array.Empty<SettlementActionTag>(),
                MeldGroups: [Meld(MeldKind.Pong, 16, 16, 16)],
                HandTiles: Tiles(0, 3, 5, 7, 12, 14, 20, 22, 27, 30),
                WinningTile: null,
                IsBot: true),
        };

        return new RoundSettlementData(
            RoundNo: 6,
            BannerKind: RoundResultBannerKind.Draw,
            Rows: rows,
            Horses: Array.Empty<TileView>(),
            IsLan: false,
            IsSpectator: false,
            CountdownSeconds: -1);
    }

    private MeldGroupView Meld(MeldKind kind, params int[] typeIds) =>
        Meld(kind, isConcealed: false, typeIds);

    private MeldGroupView Meld(MeldKind kind, bool isConcealed, params int[] typeIds)
    {
        var tiles = new TileView[typeIds.Length];
        for (int i = 0; i < typeIds.Length; i++)
        {
            bool back = isConcealed && i < 3;
            tiles[i] = MakeTile(typeIds[i], isBack: back);
        }

        return new MeldGroupView(kind, tiles);
    }

    private TileView[] Tiles(params int[] typeIds)
    {
        var tiles = new TileView[typeIds.Length];
        for (int i = 0; i < typeIds.Length; i++)
        {
            tiles[i] = MakeTile(typeIds[i]);
        }

        return tiles;
    }

    private TileView[] TilesWithJoker(int[] typeIds, int jokerTypeId)
    {
        var tiles = new TileView[typeIds.Length];
        for (int i = 0; i < typeIds.Length; i++)
        {
            tiles[i] = MakeTile(typeIds[i], isJoker: typeIds[i] == jokerTypeId);
        }

        return tiles;
    }

    private TileView MakeTile(int typeId, bool isJoker = false, bool isBack = false, bool isWinning = false)
    {
        TileType type = _content!.GetTileType((ushort)typeId);
        return new TileView(_nextTileId++, type.Id.ToString(), isJoker, type, isBack, isWinning);
    }
}
