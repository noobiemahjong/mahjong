using Godot;
using Mahjong.Client.Settings;
using Mahjong.Core.Content;
using Mahjong.Core.Rules;
using Mahjong.Session.Settings;

namespace Mahjong.Client.Audio;

/// <summary>
/// 音频入口（Autoload，跨场景不断 BGM）：独立管控 <c>Master</c>/<c>Music</c>/<c>SFX</c> 三条总线，
/// 订阅 <see cref="ClientSettings.Changed"/> 即时同步静音与音量。
/// 路径映射见 <see cref="AudioPaths"/>；资源缺失只打一行日志，不抛出。
/// </summary>
public partial class AudioManager : Node
{
    /// <summary>主总线名。</summary>
    public const string MasterBus = "Master";

    /// <summary>音乐总线名。</summary>
    public const string MusicBus = "Music";

    /// <summary>音效总线名（含语音）。</summary>
    public const string SfxBus = "SFX";

    private const string ContentRoot = "res://content/";
    private const int SfxVoices = 6;
    private const int VoiceChannels = 2;
    private const float FadeSeconds = 0.35f;
    private const float SilentDb = -80f;

    private readonly Dictionary<string, AudioStream?> _streams = new(StringComparer.Ordinal);
    private readonly List<AudioStreamPlayer> _sfxPlayers = new();
    private readonly List<AudioStreamPlayer> _voicePlayers = new();
    private AudioStreamPlayer _bgm = null!;
    private Tween? _fade;
    private BgmKind? _currentBgm;
    private int _nextSfx;
    private int _nextVoice;

    /// <summary>进程内唯一实例；Autoload 进入树时赋值，退出时清空。</summary>
    public static AudioManager? Instance { get; private set; }

    /// <summary>当前 BGM；未播放为 null。</summary>
    public BgmKind? CurrentBgm => _currentBgm;

    /// <summary>把线性音量 0–1 转为 dB；0 对应静音下限。</summary>
    public static float LinearToDb(float linear) => linear <= 0.0001f ? SilentDb : Mathf.LinearToDb(linear);

    public override void _EnterTree()
    {
        Instance = this;
    }

    public override void _ExitTree()
    {
        ClientSettings.Changed -= ApplySettings;
        if (ReferenceEquals(Instance, this))
        {
            Instance = null;
        }
    }

    public override void _Ready()
    {
        _bgm = new AudioStreamPlayer { Name = "Bgm", Bus = MusicBus };
        AddChild(_bgm);
        for (int i = 0; i < VoiceChannels; i++)
        {
            var voicePlayer = new AudioStreamPlayer { Name = "Voice" + i, Bus = SfxBus };
            AddChild(voicePlayer);
            _voicePlayers.Add(voicePlayer);
        }

        for (int i = 0; i < SfxVoices; i++)
        {
            var player = new AudioStreamPlayer { Name = "Sfx" + i, Bus = SfxBus };
            AddChild(player);
            _sfxPlayers.Add(player);
        }

        ClientSettings.Changed += ApplySettings;
        ApplySettings(ClientSettings.Current);
    }

    /// <summary>
    /// 把设置同步到三条总线：主音量 → Master，音效音量 → SFX，
    /// <c>MusicOn=false</c> 静音 Music，<c>SoundOn=false</c> 静音 SFX。
    /// </summary>
    public void ApplySettings(ClientSettingsData settings)
    {
        SetBus(MasterBus, LinearToDb(settings.MasterVolume), mute: false);
        SetBus(MusicBus, 0f, mute: !settings.MusicOn);
        SetBus(SfxBus, LinearToDb(settings.SfxVolume), mute: !settings.SoundOn);
    }

    /// <summary>切换 BGM：同曲目不重启；不同曲目淡出旧曲后淡入新曲。</summary>
    public void PlayBgm(BgmKind kind)
    {
        if (_currentBgm == kind && _bgm.Playing)
        {
            return;
        }

        AudioStream? stream = Load(AudioPaths.Bgm(kind));
        if (stream is null)
        {
            return;
        }

        if (stream is AudioStreamMP3 mp3)
        {
            mp3.Loop = true;
        }

        _currentBgm = kind;
        _fade?.Kill();
        _fade = CreateTween();
        if (_bgm.Playing)
        {
            _fade.TweenProperty(_bgm, "volume_db", SilentDb, FadeSeconds);
        }

        _fade.TweenCallback(Callable.From(() =>
        {
            _bgm.Stream = stream;
            _bgm.VolumeDb = SilentDb;
            _bgm.Play();
        }));
        _fade.TweenProperty(_bgm, "volume_db", 0f, FadeSeconds);
    }

    /// <summary>停止 BGM（淡出）。</summary>
    public void StopBgm()
    {
        _currentBgm = null;
        _fade?.Kill();
        _fade = CreateTween();
        _fade.TweenProperty(_bgm, "volume_db", SilentDb, FadeSeconds);
        _fade.TweenCallback(Callable.From(() => _bgm.Stop()));
    }

    /// <summary>播放一次音效；多路轮转，快速连点不互相截断。</summary>
    public void PlaySfx(SfxKind kind)
    {
        AudioStream? stream = Load(AudioPaths.Sfx(kind));
        if (stream is null)
        {
            return;
        }

        AudioStreamPlayer player = _sfxPlayers[_nextSfx];
        _nextSfx = (_nextSfx + 1) % _sfxPlayers.Count;
        player.Stream = stream;
        player.Play();
    }

    /// <summary>按指定语音性别（未指定则取本机设置）播放牌名。</summary>
    public void PlayTileVoice(TileType type, string? voiceGender = null) =>
        PlayVoice(AudioPaths.TileVoice(ResolveVoiceGender(voiceGender), type));

    /// <summary>按指定语音性别（未指定则取本机设置）播放技能语音。</summary>
    public void PlaySkillVoice(SkillVoiceKind kind, string? voiceGender = null) =>
        PlayVoice(AudioPaths.SkillVoice(ResolveVoiceGender(voiceGender), kind));

    private static string ResolveVoiceGender(string? voiceGender) =>
        string.IsNullOrWhiteSpace(voiceGender) ? ClientSettings.Current.VoiceGender : voiceGender;

    private void PlayVoice(string path)
    {
        AudioStream? stream = Load(path);
        if (stream is null)
        {
            return;
        }

        AudioStreamPlayer player = _voicePlayers[_nextVoice];
        _nextVoice = (_nextVoice + 1) % _voicePlayers.Count;
        player.Stream = stream;
        player.Play();
    }

    private AudioStream? Load(string relativePath)
    {
        if (_streams.TryGetValue(relativePath, out AudioStream? cached))
        {
            return cached;
        }

        string resPath = ContentRoot + relativePath;
        AudioStream? stream = ResourceLoader.Exists(resPath) ? ResourceLoader.Load<AudioStream>(resPath) : null;
        if (stream is null)
        {
            GD.PushWarning($"audio: cannot load {resPath}");
        }

        _streams[relativePath] = stream;
        return stream;
    }

    private static void SetBus(string name, float volumeDb, bool mute)
    {
        int index = AudioServer.GetBusIndex(name);
        if (index < 0)
        {
            return;
        }

        AudioServer.SetBusVolumeDb(index, volumeDb);
        AudioServer.SetBusMute(index, mute);
    }
}
