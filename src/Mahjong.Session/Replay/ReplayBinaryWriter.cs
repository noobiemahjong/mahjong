using System.Buffers.Binary;
using System.Text;

namespace Mahjong.Session.Replay;

/// <summary>
/// 回放层的小端写入原语：固定宽度整数按小端写，字符串按 UTF-8 + u16 字节长度前缀写。
/// 缓冲区按需增长；写满一次序列化后可用 <see cref="WrittenSpan"/> 直接交给 <see cref="IFileSink"/>。
/// 实例不跨线程共享。
/// </summary>
internal sealed class ReplayBinaryWriter
{
    private byte[] _buffer;
    private int _length;

    /// <summary>创建写入器。</summary>
    /// <param name="initialCapacity">初始缓冲区字节数；至少 1。</param>
    internal ReplayBinaryWriter(int initialCapacity = 64)
    {
        _buffer = new byte[Math.Max(initialCapacity, 1)];
    }

    /// <summary>已写入的字节数。</summary>
    internal int Length => _length;

    /// <summary>已写入字节的只读视图；有效期至下一次写入或重置。</summary>
    internal ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _length);

    /// <summary>清空已写字节，保留缓冲区。</summary>
    internal void Reset() => _length = 0;

    /// <summary>复制已写字节。</summary>
    /// <returns>长度等于 <see cref="Length"/> 的新数组。</returns>
    internal byte[] ToArray() => _buffer.AsSpan(0, _length).ToArray();

    /// <summary>写一个字节。</summary>
    /// <param name="value">字节值。</param>
    internal void WriteByte(byte value)
    {
        Ensure(1);
        _buffer[_length] = value;
        _length++;
    }

    /// <summary>写一个有符号字节。</summary>
    /// <param name="value">字节值。</param>
    internal void WriteSByte(sbyte value) => WriteByte(unchecked((byte)value));

    /// <summary>写 u16 小端。</summary>
    /// <param name="value">取值。</param>
    internal void WriteUInt16(ushort value)
    {
        Ensure(2);
        BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(_length), value);
        _length += 2;
    }

    /// <summary>写 u32 小端。</summary>
    /// <param name="value">取值。</param>
    internal void WriteUInt32(uint value)
    {
        Ensure(4);
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(_length), value);
        _length += 4;
    }

    /// <summary>写 i32 小端。</summary>
    /// <param name="value">取值。</param>
    internal void WriteInt32(int value)
    {
        Ensure(4);
        BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(_length), value);
        _length += 4;
    }

    /// <summary>写 u64 小端。</summary>
    /// <param name="value">取值。</param>
    internal void WriteUInt64(ulong value)
    {
        Ensure(8);
        BinaryPrimitives.WriteUInt64LittleEndian(_buffer.AsSpan(_length), value);
        _length += 8;
    }

    /// <summary>写 i64 小端。</summary>
    /// <param name="value">取值。</param>
    internal void WriteInt64(long value)
    {
        Ensure(8);
        BinaryPrimitives.WriteInt64LittleEndian(_buffer.AsSpan(_length), value);
        _length += 8;
    }

    /// <summary>写一段字节，原样追加。</summary>
    /// <param name="value">要追加的字节。</param>
    internal void WriteBytes(ReadOnlySpan<byte> value)
    {
        Ensure(value.Length);
        value.CopyTo(_buffer.AsSpan(_length));
        _length += value.Length;
    }

    /// <summary>写 UTF-8 字符串：u16 字节长度前缀 + 字节。</summary>
    /// <param name="value">字符串；不能为 null。</param>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> 为 null。</exception>
    /// <exception cref="ArgumentException"><paramref name="value"/> 的 UTF-8 字节数超过 65535。</exception>
    internal void WriteString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        int byteCount = Encoding.UTF8.GetByteCount(value);
        if (byteCount > ReplayFormat.MaxStringByteCount)
        {
            throw new ArgumentException("UTF-8 字节数超过 65535，无法写入 u16 长度前缀。", nameof(value));
        }

        WriteUInt16((ushort)byteCount);
        Ensure(byteCount);
        Encoding.UTF8.GetBytes(value, _buffer.AsSpan(_length));
        _length += byteCount;
    }

    private void Ensure(int count)
    {
        int required = _length + count;
        if (required <= _buffer.Length)
        {
            return;
        }

        int capacity = _buffer.Length;
        while (capacity < required)
        {
            capacity = capacity <= int.MaxValue / 2 ? capacity * 2 : int.MaxValue;
        }

        Array.Resize(ref _buffer, capacity);
    }
}
