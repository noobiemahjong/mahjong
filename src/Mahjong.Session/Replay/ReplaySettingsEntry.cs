namespace Mahjong.Session.Replay;

/// <summary>回放头部的一条 settings：UTF-8 键与 UTF-8 值。键只取 rules、turnTimeoutTicks、responseTimeoutTicks。</summary>
/// <param name="Key">键；写入时不能为空、不能重复且须按固定序出现。</param>
/// <param name="Value">值，十进制字符串或规则版本串；UTF-8 编码后不超过 65535 字节。</param>
public readonly record struct ReplaySettingsEntry(string Key, string Value);
