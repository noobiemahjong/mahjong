using Mahjong.Core.Crypto;

namespace Mahjong.Session.Network;

/// <summary>
/// 公网房间码生成器与规范化工具：6 位大写字母与数字，排除易混淆字符 <c>0/O/1/I</c>，大小写不敏感。
/// </summary>
public static class RoomCodeGenerator
{
    /// <summary>房间码固定字符数。</summary>
    public const int Length = 6;

    /// <summary>合法字符集（32 个字符，排除 0/O/1/I）。</summary>
    public const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    /// <summary>使用密码学随机源生成一个 6 位大写房间码。</summary>
    public static string Generate()
    {
        byte[] random = EntropySource.GetBytes(Length);
        return string.Create(Length, random, static (chars, bytes) =>
        {
            for (int i = 0; i < chars.Length; i++)
            {
                chars[i] = Alphabet[bytes[i] % Alphabet.Length];
            }
        });
    }

    /// <summary>规范化输入房间码：去首尾空白并转大写；null 返回空串。</summary>
    public static string Normalize(string? code) =>
        string.IsNullOrWhiteSpace(code) ? string.Empty : code.Trim().ToUpperInvariant();

    /// <summary>判断字符串是否为合法 6 位房间码（大小写不敏感）。</summary>
    public static bool IsValid(string? code)
    {
        string normalized = Normalize(code);
        if (normalized.Length != Length)
        {
            return false;
        }

        foreach (char c in normalized)
        {
            if (!Alphabet.Contains(c))
            {
                return false;
            }
        }

        return true;
    }
}
