using System.Buffers.Binary;

namespace WattSmith.Ftms.Codec;

// A bounds-checked little-endian reader. Every error names the characteristic
// and the field that did not fit.
internal ref struct ByteReader(ReadOnlySpan<byte> data, string characteristic)
{
    private readonly ReadOnlySpan<byte> data = data;
    private int offset;

    public readonly int Remaining => data.Length - offset;

    private readonly ReadOnlySpan<byte> Need(int bytes, string field)
    {
        if (Remaining < bytes)
        {
            throw new CodecException(
                $"{characteristic}: {field} needs {bytes} byte(s) at offset {offset}, {Remaining} left");
        }
        return data.Slice(offset, bytes);
    }

    public byte UInt8(string field)
    {
        var value = Need(1, field)[0];
        offset += 1;
        return value;
    }

    public ushort UInt16(string field)
    {
        var value = BinaryPrimitives.ReadUInt16LittleEndian(Need(2, field));
        offset += 2;
        return value;
    }

    public short SInt16(string field)
    {
        var value = BinaryPrimitives.ReadInt16LittleEndian(Need(2, field));
        offset += 2;
        return value;
    }

    public int UInt24(string field)
    {
        var bytes = Need(3, field);
        offset += 3;
        return bytes[0] | (bytes[1] << 8) | (bytes[2] << 16);
    }

    public uint UInt32(string field)
    {
        var value = BinaryPrimitives.ReadUInt32LittleEndian(Need(4, field));
        offset += 4;
        return value;
    }

    public void Skip(int bytes, string field)
    {
        Need(bytes, field);
        offset += bytes;
    }

    public static bool Bit(uint flags, int n) => (flags & (1u << n)) != 0;
}
