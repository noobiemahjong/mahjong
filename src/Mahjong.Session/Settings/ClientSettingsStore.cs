using System.Text.Json;

namespace Mahjong.Session.Settings;

/// <summary>设置文件读写：按绝对路径读取与原子替换写入；所有失败都吞掉并回报，不阻断启动。</summary>
public static class ClientSettingsStore
{
    /// <summary>
    /// 读取并规范化设置。文件缺失、为空、JSON 损坏或字段类型不符时返回默认值。
    /// </summary>
    /// <param name="path">设置文件的绝对路径。</param>
    /// <param name="log">一行日志回调（回退原因）；可为 null。</param>
    public static ClientSettingsData Load(string path, Action<string>? log = null)
    {
        try
        {
            if (!File.Exists(path))
            {
                log?.Invoke($"settings: {path} not found, using defaults");
                return new ClientSettingsData();
            }

            var data = JsonSerializer.Deserialize(File.ReadAllBytes(path), ClientSettingsJsonContext.Default.ClientSettingsData);
            if (data is null)
            {
                log?.Invoke($"settings: {path} is empty, using defaults");
                return new ClientSettingsData();
            }

            return data.Normalize();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            log?.Invoke($"settings: {path} unreadable ({ex.GetType().Name}), using defaults");
            return new ClientSettingsData();
        }
    }

    /// <summary>
    /// 规范化后经临时文件替换写入。
    /// </summary>
    /// <returns>写入成功为 true；磁盘错误返回 false 并记一行日志。</returns>
    public static bool Save(string path, ClientSettingsData data, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        try
        {
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string temp = path + ".tmp";
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(data.Normalize(), ClientSettingsJsonContext.Default.ClientSettingsData));
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            log?.Invoke($"settings: save to {path} failed ({ex.GetType().Name})");
            return false;
        }
    }
}
