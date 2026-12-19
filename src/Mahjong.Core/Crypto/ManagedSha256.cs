using System.Buffers.Binary;
using System.Numerics;

namespace Mahjong.Core.Crypto;

/// <summary>
/// 纯托管 FIPS 180-4 SHA-256 实现：零原生加密库依赖（不依赖 OpenSSL / Android JNI），
/// 适用于桌面端、服务端与 Android <c>linux-bionic</c> NativeAOT，输出与 .NET <c>SHA256.HashData</c> 逐字节一致。
/// </summary>
public sealed class ManagedSha256 : IDisposable
{
    /// <summary>SHA-256 摘要长度（字节）。</summary>
    public const int HashSizeInBytes = 32;

    private const int BlockSize = 64;

    private static readonly uint[] RoundConstants =
    [
        0x428a2f98u, 0x71374491u, 0xb5c0fbcfu, 0xe9b5dba5u, 0x3956c25bu, 0x59f111f1u, 0x923f82a4u, 0xab1c5ed5u,
        0xd807aa98u, 0x12835b01u, 0x243185beu, 0x550c7dc3u, 0x72be5d74u, 0x80deb1feu, 0x9bdc06a7u, 0xc19bf174u,
        0xe49b69c1u, 0xefbe4786u, 0x0fc19dc6u, 0x240ca1ccu, 0x2de92c6fu, 0x4a7484aau, 0x5cb0a9dcu, 0x76f988dau,
        0x983e5152u, 0xa831c66du, 0xb00327c8u, 0xbf597fc7u, 0xc6e00bf3u, 0xd5a79147u, 0x06ca6351u, 0x14292967u,
        0x27b70a85u, 0x2e1b2138u, 0x4d2c6dfcu, 0x53380d13u, 0x650a7354u, 0x766a0abbu, 0x81c2c92eu, 0x92722c85u,
        0xa2bfe8a1u, 0xa81a664bu, 0xc24b8b70u, 0xc76c51a3u, 0xd192e819u, 0xd6990624u, 0xf40e3585u, 0x106aa070u,
        0x19a4c116u, 0x1e376c08u, 0x2748774cu, 0x34b0bcb5u, 0x391c0cb3u, 0x4ed8aa4au, 0x5b9cca4fu, 0x682e6ff3u,
        0x748f82eeu, 0x78a5636fu, 0x84c87814u, 0x8cc70208u, 0x90befffau, 0xa4506cebu, 0xbef9a3f7u, 0xc67178f2u,
    ];

    private readonly byte[] _block = new byte[BlockSize];
    private uint _h0;
    private uint _h1;
    private uint _h2;
    private uint _h3;
    private uint _h4;
    private uint _h5;
    private uint _h6;
    private uint _h7;
    private int _blockOffset;
    private ulong _totalBytes;
    private bool _disposed;

    /// <summary>创建一个新的增量 SHA-256 摘要计算器。</summary>
    public ManagedSha256()
    {
        Reset();
    }

    /// <summary>一次性计算字节切片的 SHA-256 摘要（32 字节）。</summary>
    public static byte[] HashData(ReadOnlySpan<byte> source)
    {
        using var hasher = new ManagedSha256();
        hasher.AppendData(source);
        return hasher.GetHashAndReset();
    }

    /// <summary>向当前摘要流追加数据。</summary>
    public void AppendData(ReadOnlySpan<byte> data)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (data.IsEmpty)
        {
            return;
        }

        _totalBytes += (ulong)data.Length;
        int offset = 0;

        if (_blockOffset > 0)
        {
            int needed = BlockSize - _blockOffset;
            int toCopy = Math.Min(needed, data.Length);
            data.Slice(0, toCopy).CopyTo(_block.AsSpan(_blockOffset));
            _blockOffset += toCopy;
            offset += toCopy;

            if (_blockOffset == BlockSize)
            {
                ProcessBlock(_block);
                _blockOffset = 0;
            }
        }

        while (data.Length - offset >= BlockSize)
        {
            ProcessBlock(data.Slice(offset, BlockSize));
            offset += BlockSize;
        }

        int remaining = data.Length - offset;
        if (remaining > 0)
        {
            data.Slice(offset, remaining).CopyTo(_block);
            _blockOffset = remaining;
        }
    }

    /// <summary>完成当前摘要计算并返回 32 字节结果，同时重置内部状态供下次复用。</summary>
    public byte[] GetHashAndReset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        ulong totalBits = _totalBytes << 3;
        _block[_blockOffset++] = 0x80;

        if (_blockOffset > 56)
        {
            _block.AsSpan(_blockOffset, BlockSize - _blockOffset).Clear();
            ProcessBlock(_block);
            _blockOffset = 0;
        }

        _block.AsSpan(_blockOffset, 56 - _blockOffset).Clear();
        BinaryPrimitives.WriteUInt64BigEndian(_block.AsSpan(56, 8), totalBits);
        ProcessBlock(_block);

        byte[] result = new byte[HashSizeInBytes];
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(0, 4), _h0);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(4, 4), _h1);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(8, 4), _h2);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(12, 4), _h3);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(16, 4), _h4);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(20, 4), _h5);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(24, 4), _h6);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(28, 4), _h7);

        Reset();
        return result;
    }

    /// <summary>重置内部状态到 FIPS 180-4 初始向量。</summary>
    public void Reset()
    {
        _h0 = 0x6a09e667u;
        _h1 = 0xbb67ae85u;
        _h2 = 0x3c6ef372u;
        _h3 = 0xa54ff53au;
        _h4 = 0x510e527fu;
        _h5 = 0x9b05688cu;
        _h6 = 0x1f83d9abu;
        _h7 = 0x5be0cd19u;
        _blockOffset = 0;
        _totalBytes = 0;
        Array.Clear(_block);
    }

    /// <summary>清空内部缓冲并标记为已释放（幂等）。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Array.Clear(_block);
    }

    private void ProcessBlock(ReadOnlySpan<byte> block)
    {
        Span<uint> w = stackalloc uint[64];
        for (int i = 0; i < 16; i++)
        {
            w[i] = BinaryPrimitives.ReadUInt32BigEndian(block.Slice(i * 4, 4));
        }

        for (int i = 16; i < 64; i++)
        {
            uint w15 = w[i - 15];
            uint w2 = w[i - 2];
            uint s0 = BitOperations.RotateRight(w15, 7) ^ BitOperations.RotateRight(w15, 18) ^ (w15 >> 3);
            uint s1 = BitOperations.RotateRight(w2, 17) ^ BitOperations.RotateRight(w2, 19) ^ (w2 >> 10);
            w[i] = w[i - 16] + s0 + w[i - 7] + s1;
        }

        uint a = _h0;
        uint b = _h1;
        uint c = _h2;
        uint d = _h3;
        uint e = _h4;
        uint f = _h5;
        uint g = _h6;
        uint h = _h7;

        for (int i = 0; i < 64; i++)
        {
            uint s1 = BitOperations.RotateRight(e, 6) ^ BitOperations.RotateRight(e, 11) ^ BitOperations.RotateRight(e, 25);
            uint ch = (e & f) ^ (~e & g);
            uint temp1 = h + s1 + ch + RoundConstants[i] + w[i];
            uint s0 = BitOperations.RotateRight(a, 2) ^ BitOperations.RotateRight(a, 13) ^ BitOperations.RotateRight(a, 22);
            uint maj = (a & b) ^ (a & c) ^ (b & c);
            uint temp2 = s0 + maj;

            h = g;
            g = f;
            f = e;
            e = d + temp1;
            d = c;
            c = b;
            b = a;
            a = temp1 + temp2;
        }

        _h0 += a;
        _h1 += b;
        _h2 += c;
        _h3 += d;
        _h4 += e;
        _h5 += f;
        _h6 += g;
        _h7 += h;
    }
}
