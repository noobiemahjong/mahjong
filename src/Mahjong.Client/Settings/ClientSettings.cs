using Godot;
using Mahjong.Session.Settings;

namespace Mahjong.Client.Settings;

/// <summary>
/// 进程级玩家设置：首次访问时从 <c>user://settings.json</c> 加载，之后在内存里持有；
/// <see cref="Update"/> 规范化、落盘并通知订阅方（音频总线、昵称显示）。
/// 所有访问都在主线程；联机线程读取 <see cref="Current"/> 只得到不可变快照。
/// </summary>
public static class ClientSettings
{
    /// <summary>设置文件的 Godot 虚拟路径。</summary>
    public const string UserPath = "user://settings.json";

    /// <summary>构建期注入的默认公网服务器地址在 <c>project.godot</c> 中的键名。</summary>
    public const string DefaultPublicServerUrlSettingKey = "application/config/default_public_server_url";

    private static ClientSettingsData? s_current;

    /// <summary>设置变更后触发，参数为规范化后的新值。</summary>
    public static event Action<ClientSettingsData>? Changed;

    /// <summary>
    /// 当前设置快照；首次加载时若未自定义公网地址则注入构建期默认值，
    /// 若文件缺失或仍为缺省占位名则自动随机分配一个玩家昵称并落盘。
    /// 读取失败时回退默认值，绝不抛出。
    /// </summary>
    public static ClientSettingsData Current => s_current ??= LoadInitial();

    private static ClientSettingsData LoadInitial()
    {
        string path = DiskPath();
        ClientSettingsData loaded = ClientSettingsStore.Load(path, Log);
        bool dirty = false;

        string defaultPublicServerUrl = ProjectSettings.GetSetting(DefaultPublicServerUrlSettingKey, string.Empty).AsString();
        ClientSettingsData withDefault = loaded.WithDefaultPublicServerUrl(defaultPublicServerUrl);
        if (withDefault != loaded)
        {
            loaded = withDefault;
            dirty = true;
        }

        if (string.Equals(loaded.PlayerName, ClientSettingsData.DefaultPlayerName, StringComparison.Ordinal))
        {
            loaded = (loaded with { PlayerName = PlayerNamePool.PickRandom() }).Normalize();
            dirty = true;
        }

        if (dirty)
        {
            ClientSettingsStore.Save(path, loaded, Log);
        }

        return loaded;
    }

    /// <summary>
    /// 应用一次修改：规范化、立即写盘、触发 <see cref="Changed"/>。写盘失败只记日志，内存值仍生效。
    /// </summary>
    /// <param name="change">基于当前值产生新值。</param>
    public static void Update(Func<ClientSettingsData, ClientSettingsData> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        ClientSettingsData next = change(Current).Normalize();
        s_current = next;
        ClientSettingsStore.Save(DiskPath(), next, Log);
        Changed?.Invoke(next);
    }

    private static string DiskPath() => ProjectSettings.GlobalizePath(UserPath);

    private static void Log(string line) => GD.Print(line);
}
