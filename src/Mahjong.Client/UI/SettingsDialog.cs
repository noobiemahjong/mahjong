using Godot;
using Mahjong.Client.Audio;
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

    private const int DialogLayer = 100;
    private const int AvatarCellSize = 72;

    private readonly TileTextureCatalog _textures = new();
    private readonly Dictionary<ushort, Control> _avatarBorders = new();
    private bool _populating;
    private CanvasLayer? _layer;

    /// <summary>头像按钮的节点，下标即头像编号（1–18）；供核验与测试选取。</summary>
    public IReadOnlyDictionary<ushort, Control> AvatarBorders => _avatarBorders;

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
        BuildAvatarGrid();

        GetNode<OptionButton>("%GenderOption").Selected = 0;
        GetNode<Label>("%VersionLabel").Text = "版本 " + ProjectSettings.GetSetting("application/config/version", "dev");
        Refresh(ClientSettings.Current);

        GetNode<CheckButton>("%MusicToggle").Toggled += on => Change(s => s with { MusicOn = on }, click: true);
        GetNode<CheckButton>("%SoundToggle").Toggled += on => Change(s => s with { SoundOn = on }, click: true);
        GetNode<HSlider>("%MasterSlider").ValueChanged += v => Change(s => s with { MasterVolume = (float)v / 100f });
        GetNode<HSlider>("%SfxSlider").ValueChanged += v => Change(s => s with { SfxVolume = (float)v / 100f });
        GetNode<OptionButton>("%GenderOption").ItemSelected += i =>
            Change(s => s with { VoiceGender = i == 1 ? ClientSettingsData.MaleVoice : ClientSettingsData.FemaleVoice }, click: true);

        LineEdit name = GetNode<LineEdit>("%NameInput");
        name.TextSubmitted += _ => CommitName();
        name.FocusExited += CommitName;
        GetNode<TextureButton>("%CloseButton").Pressed += Close;
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (@event.IsActionPressed("ui_cancel"))
        {
            GetViewport().SetInputAsHandled();
            Close();
        }
    }

    /// <summary>提交昵称并关闭弹窗、释放所在层。</summary>
    public void Close()
    {
        CommitName();
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        (_layer as Node ?? this).QueueFree();
    }

    private void BuildAvatarGrid()
    {
        GridContainer grid = GetNode<GridContainer>("%AvatarGrid");
        var border = ResourceLoader.Load<Texture2D>("res://content/art/ui/ui_avatar_border.png");
        var highlight = ResourceLoader.Load<Texture2D>("res://content/art/ui/ui_highlight.png");
        for (ushort id = TileArtPaths.MinAvatarId; id <= TileArtPaths.MaxAvatarId; id++)
        {
            ushort captured = id;
            var button = new TextureButton
            {
                Name = "Avatar" + id.ToString("D2"),
                TextureNormal = _textures.GetAvatar(id),
                IgnoreTextureSize = true,
                StretchMode = TextureButton.StretchModeEnum.KeepAspectCentered,
                CustomMinimumSize = new Vector2(AvatarCellSize, AvatarCellSize),
            };
            var glow = new TextureRect
            {
                Name = "Highlight",
                Texture = highlight,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.Scale,
                MouseFilter = MouseFilterEnum.Ignore,
                Modulate = new Color(1f, 1f, 1f, 0.6f),
                Visible = false,
            };
            glow.SetAnchorsPreset(LayoutPreset.FullRect);
            var frame = new TextureRect
            {
                Name = "Border",
                Texture = border,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.Scale,
                MouseFilter = MouseFilterEnum.Ignore,
                Visible = false,
            };
            frame.SetAnchorsPreset(LayoutPreset.FullRect);
            button.AddChild(glow);
            button.AddChild(frame);
            button.Pressed += () => Change(s => s with { AvatarId = captured }, click: true);
            grid.AddChild(button);
            _avatarBorders[id] = button;
        }
    }

    private void CommitName()
    {
        string text = GetNode<LineEdit>("%NameInput").Text;
        if (text != ClientSettings.Current.PlayerName)
        {
            Change(s => s with { PlayerName = text });
        }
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

        Refresh(ClientSettings.Current);
    }

    private void Refresh(ClientSettingsData settings)
    {
        _populating = true;
        GetNode<CheckButton>("%MusicToggle").SetPressedNoSignal(settings.MusicOn);
        GetNode<CheckButton>("%SoundToggle").SetPressedNoSignal(settings.SoundOn);
        GetNode<HSlider>("%MasterSlider").SetValueNoSignal(Math.Round(settings.MasterVolume * 100f));
        GetNode<HSlider>("%SfxSlider").SetValueNoSignal(Math.Round(settings.SfxVolume * 100f));
        GetNode<OptionButton>("%GenderOption").Selected = settings.VoiceGender == ClientSettingsData.MaleVoice ? 1 : 0;
        LineEdit name = GetNode<LineEdit>("%NameInput");
        if (!name.HasFocus())
        {
            name.Text = settings.PlayerName;
        }

        foreach ((ushort id, Control cell) in _avatarBorders)
        {
            bool selected = id == settings.AvatarId;
            cell.GetNode<CanvasItem>("Border").Visible = selected;
            cell.GetNode<CanvasItem>("Highlight").Visible = selected;
        }

        _populating = false;
    }
}
