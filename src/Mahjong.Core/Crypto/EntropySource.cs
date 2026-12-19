using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Mahjong.Core.Crypto;

/// <summary>
/// 跨平台一次性熵源：仅用于昵称、房间码、不透明 RoomId、回放 id、新局初始种子等非确定性一次性值
/// （绝不参与双端同构对局/回放的确定性 PRNG）。
/// Windows 走系统 BCrypt（<see cref="RandomNumberGenerator"/>），Linux/Android <c>linux-bionic</c>
/// 直接读内核 <c>/dev/urandom</c>，避开 NativeAOT 下缺少 OpenSSL/JNI 加密桥导致的 SIGABRT。
/// </summary>
public static class EntropySource
{
    /// <summary>用操作系统随机字节填满目标缓冲。</summary>
    public static void Fill(Span<byte> destination)
    {
        if (destination.IsEmpty)
        {
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            RandomNumberGenerator.Fill(destination);
            return;
        }

        using var stream = new FileStream(
            "/dev/urandom",
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 0);
        stream.ReadExactly(destination);
    }

    /// <summary>生成指定长度的随机字节数组。</summary>
    public static byte[] GetBytes(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (count == 0)
        {
            return [];
        }

        byte[] bytes = new byte[count];
        Fill(bytes);
        return bytes;
    }

    /// <summary>在 <c>[0, toExclusive)</c> 范围内均匀随机生成一个整数（无模偏差）。</summary>
    public static int GetInt32(int toExclusive)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(toExclusive);
        if (toExclusive == 1)
        {
            return 0;
        }

        uint range = (uint)toExclusive;
        uint limit = uint.MaxValue - (uint.MaxValue % range);
        Span<byte> buffer = stackalloc byte[sizeof(uint)];
        while (true)
        {
            Fill(buffer);
            uint value = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
            if (value < limit)
            {
                return (int)(value % range);
            }
        }
    }

    /// <summary>在 <c>[fromInclusive, toExclusive)</c> 范围内均匀随机生成一个整数。</summary>
    public static int GetInt32(int fromInclusive, int toExclusive)
    {
        if (fromInclusive >= toExclusive)
        {
            throw new ArgumentException("fromInclusive must be less than toExclusive.", nameof(fromInclusive));
        }

        uint range = (uint)((long)toExclusive - fromInclusive);
        if (range == 1)
        {
            return fromInclusive;
        }

        uint limit = uint.MaxValue - (uint.MaxValue % range);
        Span<byte> buffer = stackalloc byte[sizeof(uint)];
        while (true)
        {
            Fill(buffer);
            uint value = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
            if (value < limit)
            {
                return (int)(fromInclusive + (long)(value % range));
            }
        }
    }

    /// <summary>生成指定字符长度的随机十六进制字符串。</summary>
    public static string GetHexString(int stringLength, bool lowercase = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(stringLength);
        if (stringLength == 0)
        {
            return string.Empty;
        }

        int byteCount = (stringLength + 1) / 2;
        byte[] bytes = GetBytes(byteCount);
        string hex = lowercase ? Convert.ToHexStringLower(bytes) : Convert.ToHexString(bytes);
        return hex.Length == stringLength ? hex : hex[..stringLength];
    }
}
