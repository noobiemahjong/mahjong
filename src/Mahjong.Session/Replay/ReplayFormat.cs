using System.Text;
using Mahjong.Core.Protocol;

namespace Mahjong.Session.Replay;

/// <summary>
/// 回放文件（.mjr）的字节布局常量：Header 固定段、座位与 settings 变长段、Index/Trailer 与单机样例尺寸。
/// 全部小端；字符串为 UTF-8 + u16 字节长度前缀。
/// </summary>
public static class ReplayFormat
{
    /// <summary>文件魔数，ASCII 四字节。</summary>
    public const string Magic = "MJR1";

    /// <summary>魔数字节数。</summary>
    public const int MagicSize = 4;

    /// <summary>格式版本；文件中的 formatVersion 不等于该值即报 <see cref="ReplayErrorKind.UnsupportedVersion"/>，不做迁移。</summary>
    public const ushort Version = 2;

    /// <summary>v2 同构回放 Body 的顶层同步批帧类型标记。</summary>
    public const byte SyncBatchFrameType = 0x01;

    /// <summary>内容哈希原始字节数。</summary>
    public const int ContentHashSize = 32;

    /// <summary>座位数；Header 的 playerCount 固定为该值，座位号 0–3。</summary>
    public const int SeatCount = 4;

    /// <summary>
    /// Header 固定段：magic 4 + formatVersion 2 + protocolVersion 2 + rulesVersion 2 + contentHash 32
    /// + tickRate 1 + seed 8 + createdAtUnixMs 8 + playerCount 1，合计 60 字节。
    /// </summary>
    public const int HeaderFixedSize = 4 + 2 + 2 + 2 + 32 + 1 + 8 + 8 + 1;

    /// <summary>一座的固定段：seatId 1 + tokenHash 32 + nameLen 2 + avatarId 2 + isBot 1，合计 38 字节；名字本身不计入。</summary>
    public const int SeatFixedSize = 1 + 32 + 2 + 2 + 1;

    /// <summary>单机样例的座位名 UTF-8 字节数（七字节名）。</summary>
    public const int SinglePlayerNameByteCount = 7;

    /// <summary>单机样例四座总字节：4 × (38 + 7)，合计 180 字节。</summary>
    public const int SinglePlayerSeatsSize = 4 * (SeatFixedSize + SinglePlayerNameByteCount);

    /// <summary>settings 计数前缀的字节数。</summary>
    public const int SettingsCountSize = 2;

    /// <summary>一条 settings 的固定开销：keyLen 2 + valLen 2。</summary>
    public const int SettingsEntryHeaderSize = 4;

    /// <summary>settings 允许的键数上限；基础三键固定，可选 roundContinueTimeoutTicks、六项玩法规则键（含 botDifficulty）与四座语音键 seatVoices。</summary>
    public const int SettingsKeyCount = 11;

    /// <summary>单机样例 settings 总字节：计数 2 + 三组 (4 + key + value)，合计 62 字节。</summary>
    public const int SinglePlayerSettingsSize = 2 + (4 + 5 + 1) + (4 + 16 + 3) + (4 + 20 + 3);

    /// <summary>单机样例 Header 总字节，即 Body 起点：60 + 180 + 62，合计 302 字节。</summary>
    public const int SinglePlayerHeaderSize = HeaderFixedSize + SinglePlayerSeatsSize + SinglePlayerSettingsSize;

    /// <summary>Trailer 固定段：indexOffset 8 + indexLength 4 + frameCount 4 + finalStateHash 32 + flags 1 + sha256Body 32，合计 81 字节。</summary>
    public const int TrailerSize = 8 + 4 + 4 + 32 + 1 + 32;

    /// <summary>Index 一项：roundNo 1 + startTick 8 + firstFrameOffset 8 + winnerSeat 1 + scoreDelta 16，合计 34 字节。</summary>
    public const int IndexEntrySize = 1 + 8 + 8 + 1 + 16;

    /// <summary>Index 固定段：roundsCount 1 + checkpointsCount 2，合计 3 字节。</summary>
    public const int IndexFixedSize = 1 + 2;

    /// <summary>一场的局数上限。</summary>
    public const int MaxRounds = 16;

    /// <summary>满局 Index 长度：3 + 34 × 8，合计 275 字节。</summary>
    public const int MaxIndexSize = IndexFixedSize + (IndexEntrySize * MaxRounds);

    /// <summary>帧长下限：类型 1 字节加至少 1 字节 payload。</summary>
    public const int MinFrameLength = 2;

    /// <summary>帧长上限：u16 长度字段能表示的最大值。</summary>
    public const int MaxFrameLength = 65535;

    /// <summary>字符串 UTF-8 字节数上限：u16 前缀。</summary>
    public const int MaxStringByteCount = 65535;

    /// <summary>settings 的规则键。</summary>
    public const string RulesKey = "rules";

    /// <summary>settings 的回合超时键。</summary>
    public const string TurnTimeoutKey = "turnTimeoutTicks";

    /// <summary>settings 的响应超时键。</summary>
    public const string ResponseTimeoutKey = "responseTimeoutTicks";

    /// <summary>settings 的局间确认停顿超时键（可选第 4 键；0 时省略以兼容既有三键金标）。</summary>
    public const string RoundContinueTimeoutKey = "roundContinueTimeoutTicks";

    /// <summary>settings 的四座语音性别键（可选，逗号分隔四座 male/female；省略时由播放器按座位回退）。</summary>
    public const string SeatVoicesKey = "seatVoices";

    /// <summary>把四座语音性别列表规范化并编码为逗号分隔字符串。</summary>
    public static string FormatSeatVoices(IReadOnlyList<string> voiceGenders)
    {
        ArgumentNullException.ThrowIfNull(voiceGenders);
        if (voiceGenders.Count != SeatCount)
        {
            throw new ArgumentException("seatVoices 必须包含四座。", nameof(voiceGenders));
        }

        string[] normalized = new string[SeatCount];
        for (int index = 0; index < SeatCount; index++)
        {
            normalized[index] = VoiceGenders.ToSetting(VoiceGenders.FromSetting(voiceGenders[index]));
        }

        return string.Join(',', normalized);
    }

    /// <summary>从回放 settings 中解析四座语音性别；缺失或格式非法返回 false。</summary>
    public static bool TryParseSeatVoices(
        IReadOnlyList<ReplaySettingsEntry>? settings,
        out string[] voiceGenders)
    {
        voiceGenders = [];
        if (settings is null)
        {
            return false;
        }

        for (int index = 0; index < settings.Count; index++)
        {
            if (!string.Equals(settings[index].Key, SeatVoicesKey, StringComparison.Ordinal))
            {
                continue;
            }

            string[] parts = settings[index].Value.Split(',');
            if (parts.Length != SeatCount)
            {
                return false;
            }

            string[] parsed = new string[SeatCount];
            for (int seat = 0; seat < SeatCount; seat++)
            {
                string trimmed = parts[seat].Trim();
                if (string.Equals(trimmed, "male", StringComparison.OrdinalIgnoreCase))
                {
                    parsed[seat] = "male";
                }
                else if (string.Equals(trimmed, "female", StringComparison.OrdinalIgnoreCase))
                {
                    parsed[seat] = "female";
                }
                else
                {
                    return false;
                }
            }

            voiceGenders = parsed;
            return true;
        }

        return false;
    }

    /// <summary>解析回放四座语音性别：优先使用头信息记录的 seatVoices，旧录像缺失时对本地真人座回退到当前语音设置。</summary>
    public static string[] ResolveSeatVoices(
        ReplayHeader header,
        string? localVoiceGender,
        string? localPlayerName = null)
    {
        ArgumentNullException.ThrowIfNull(header);
        if (TryParseSeatVoices(header.Settings, out string[] recorded))
        {
            return recorded;
        }

        int humanCount = 0;
        for (int seat = 0; seat < header.Seats.Count && seat < SeatCount; seat++)
        {
            if (!header.Seats[seat].IsBot)
            {
                humanCount++;
            }
        }

        string normalizedLocal = VoiceGenders.ToSetting(VoiceGenders.FromSetting(localVoiceGender));
        string[] resolved = new string[SeatCount];
        for (int seat = 0; seat < SeatCount; seat++)
        {
            bool useLocalVoice = seat < header.Seats.Count
                && !header.Seats[seat].IsBot
                && (humanCount == 1
                    || (!string.IsNullOrWhiteSpace(localPlayerName)
                        && string.Equals(header.Seats[seat].Name, localPlayerName, StringComparison.Ordinal)));
            resolved[seat] = useLocalVoice
                ? normalizedLocal
                : (seat % 2 == 0 ? "female" : "male");
        }

        return resolved;
    }

    /// <summary>魔数的字节视图，供写入与读侧校验直接比较；由 <see cref="Magic"/> 派生，避免两处字面量。</summary>
    public static ReadOnlySpan<byte> MagicBytes => MagicByteArray;

    private static readonly byte[] MagicByteArray = Encoding.ASCII.GetBytes(Magic);
}
