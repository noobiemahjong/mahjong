using Godot;
using Mahjong.Client.Audio;
using Mahjong.Client.View;
using Mahjong.Core.Content;

namespace Mahjong.Client.UI;

/// <summary>
/// 第 8 局终局大结算弹窗（M2.5 T-6）：4 张竖版结果卡片按名次降序并排展示
/// （正分 `ui_end_game_result_positive.png`、负分 `ui_end_game_result_negative.png`），
/// 含名次、头像、昵称、`num.ttf` 总分与第 1 名 `ui_big_winner.png` 大赢家标。
/// 单机显示「再来一局」与「返回主界面」；联机仅显示「返回主界面」。
/// </summary>
public partial class GameResultDialog : Control
{
    private const string PositiveCardPath = "art/ui/ui_end_game_result_positive.png";
    private const string NegativeCardPath = "art/ui/ui_end_game_result_negative.png";
    private const string AvatarBorderPath = "art/ui/ui_avatar_border.png";
    private const string BigWinnerPath = "art/ui/ui_big_winner.png";

    private static readonly Color ScorePositiveColor = new(1.000f, 0.875f, 0.285f, 1f);
    private static readonly Color ScoreNegativeColor = new(0.760f, 0.870f, 0.980f, 1f);
    private static readonly Color NameColor = new(1f, 0.975f, 0.920f, 1f);
    private static readonly Color RankColor = new(0.985f, 0.900f, 0.620f, 1f);

    private readonly TileTextureCatalog _textures = new();

    private Label _summaryTitle = null!;
    private HBoxContainer _rankCards = null!;
    private Button _restartButton = null!;
    private Button _backButton = null!;

    private Texture2D? _positiveTex;
    private Texture2D? _negativeTex;
    private Texture2D? _avatarBorderTex;
    private Texture2D? _bigWinnerTex;

    /// <summary>用户点击「再来一局」时触发（仅单机可见）。</summary>
    public event Action? RestartPressed;

    /// <summary>用户点击「返回主界面」时触发。</summary>
    public event Action? BackPressed;

    public override void _Ready()
    {
        UiFont.Apply(this);
        _summaryTitle = GetNode<Label>("%SummaryTitle");
        _rankCards = GetNode<HBoxContainer>("%RankCards");
        _restartButton = GetNode<Button>("%RestartButton");
        _backButton = GetNode<Button>("%BackButton");

        _positiveTex = _textures.Get(PositiveCardPath);
        _negativeTex = _textures.Get(NegativeCardPath);
        _avatarBorderTex = _textures.Get(AvatarBorderPath);
        _bigWinnerTex = _textures.Get(BigWinnerPath);

        _restartButton.Pressed += OnRestartClicked;
        _backButton.Pressed += OnBackClicked;
        Visible = false;
    }

    /// <summary>展示终局大结算快照。</summary>
    public void ShowResult(GameSettlementData data)
    {
        ArgumentNullException.ThrowIfNull(data);

        _summaryTitle.Text = data.IsPositive ? "牌局结束 · 满载而归" : "牌局结束 · 再接再厉";
        _summaryTitle.AddThemeColorOverride(
            "font_color",
            data.IsPositive ? ScorePositiveColor : ScoreNegativeColor);

        foreach (Node child in _rankCards.GetChildren())
        {
            _rankCards.RemoveChild(child);
            child.QueueFree();
        }

        for (int index = 0; index < data.Rows.Count; index++)
        {
            _rankCards.AddChild(BuildRankCard(data.Rows[index]));
        }

        _restartButton.Visible = data.ShowRestart;
        _backButton.Visible = true;
        Visible = true;
    }

    /// <summary>隐藏终局大结算弹窗。</summary>
    public void HideDialog()
    {
        Visible = false;
    }

    private void OnRestartClicked()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        RestartPressed?.Invoke();
    }

    private void OnBackClicked()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        BackPressed?.Invoke();
    }

    private Control BuildRankCard(GameSettlementRow row)
    {
        bool positive = row.TotalScore >= 0;
        var card = new Control
        {
            CustomMinimumSize = new Vector2(248, 348),
        };

        var bg = new TextureRect
        {
            Texture = positive ? _positiveTex : _negativeTex,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.Scale,
            Position = Vector2.Zero,
            Size = new Vector2(248, 348),
        };
        card.AddChild(bg);

        var content = new VBoxContainer
        {
            Position = new Vector2(18, 22),
            Size = new Vector2(212, 304),
            Alignment = BoxContainer.AlignmentMode.Center,
        };
        content.AddThemeConstantOverride("separation", 10);
        card.AddChild(content);

        var rankLabel = new Label
        {
            Text = row.IsSelf ? $"第 {row.Rank} 名 · 你" : $"第 {row.Rank} 名",
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        rankLabel.AddThemeFontSizeOverride("font_size", 22);
        rankLabel.AddThemeColorOverride("font_color", RankColor);
        rankLabel.AddThemeColorOverride("font_outline_color", new Color(0.16f, 0.10f, 0.04f, 0.9f));
        rankLabel.AddThemeConstantOverride("outline_size", 3);
        content.AddChild(rankLabel);

        var avatarHost = new Control
        {
            CustomMinimumSize = new Vector2(96, 96),
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
        };
        content.AddChild(avatarHost);

        var avatar = new TextureRect
        {
            Texture = _textures.GetAvatar(row.AvatarId),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            Position = new Vector2(7, 7),
            Size = new Vector2(82, 82),
        };
        avatarHost.AddChild(avatar);

        if (_avatarBorderTex is not null)
        {
            var border = new TextureRect
            {
                Texture = _avatarBorderTex,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.Scale,
                Position = Vector2.Zero,
                Size = new Vector2(96, 96),
            };
            avatarHost.AddChild(border);
        }

        var nameLabel = new Label
        {
            Text = row.Name,
            HorizontalAlignment = HorizontalAlignment.Center,
            ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
        };
        nameLabel.AddThemeFontSizeOverride("font_size", 20);
        nameLabel.AddThemeColorOverride("font_color", NameColor);
        nameLabel.AddThemeColorOverride("font_outline_color", new Color(0.12f, 0.10f, 0.08f, 0.85f));
        nameLabel.AddThemeConstantOverride("outline_size", 3);
        content.AddChild(nameLabel);

        var scoreLabel = new Label
        {
            Text = row.TotalScore >= 0 ? $"+{row.TotalScore}" : row.TotalScore.ToString(),
            ThemeTypeVariation = "ScoreLabel",
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        scoreLabel.AddThemeFontSizeOverride("font_size", 44);
        scoreLabel.AddThemeColorOverride("font_color", positive ? ScorePositiveColor : ScoreNegativeColor);
        scoreLabel.AddThemeColorOverride("font_outline_color", new Color(0.14f, 0.09f, 0.03f, 0.9f));
        scoreLabel.AddThemeConstantOverride("outline_size", 4);
        content.AddChild(scoreLabel);

        if (row.Rank == 1 && _bigWinnerTex is not null)
        {
            var crown = new TextureRect
            {
                Texture = _bigWinnerTex,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                Position = new Vector2(188, -16),
                Size = new Vector2(60, 122),
            };
            card.AddChild(crown);
        }

        return card;
    }
}
