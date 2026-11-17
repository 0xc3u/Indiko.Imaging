using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Unicode;

namespace Indiko.Imaging.Metadata;

/// <summary>
/// The value of an EXIF field: its type, count and data. Values are immutable; numeric data is
/// held little-endian whatever the block's byte order, and converted when the block is written.
/// </summary>
public sealed class ExifValue : IEquatable<ExifValue>
{
    private readonly byte[] _data;

    private ExifValue(ExifDataType type, int count, byte[] data)
    {
        Type = type;
        Count = count;
        _data = data;
    }

    /// <summary>The field type.</summary>
    public ExifDataType Type { get; }

    /// <summary>The number of values (characters including the NUL for text; bytes for UNDEFINED).</summary>
    public int Count { get; }

    /// <summary>The data, little-endian for numeric types.</summary>
    public ReadOnlySpan<byte> Data => _data;

    /// <summary>The size in bytes of one value of <paramref name="type"/>, or 0 for a type TIFF does not define.</summary>
    public static int SizeOf(ExifDataType type) => type switch
    {
        ExifDataType.Byte or ExifDataType.Ascii or ExifDataType.SByte or ExifDataType.Undefined or ExifDataType.Utf8 => 1,
        ExifDataType.Short or ExifDataType.SShort => 2,
        ExifDataType.Long or ExifDataType.SLong or ExifDataType.Float or ExifDataType.Ifd => 4,
        ExifDataType.Rational or ExifDataType.SRational or ExifDataType.Double => 8,
        _ => 0,
    };

    // ---------------- construction ----------------

    /// <summary>A value of any type from its little-endian bytes.</summary>
    /// <exception cref="ArgumentException">The length is not a whole number of values, or the type is unknown.</exception>
    public static ExifValue FromRaw(ExifDataType type, ReadOnlySpan<byte> littleEndian)
    {
        var size = SizeOf(type);
        if (size == 0)
        {
            throw new ArgumentException($"EXIF type {(int)type} is not defined.", nameof(type));
        }

        if (littleEndian.Length % size != 0)
        {
            throw new ArgumentException($"{littleEndian.Length} bytes are not a whole number of {type} values.", nameof(littleEndian));
        }

        return new ExifValue(type, littleEndian.Length / size, littleEndian.ToArray());
    }

    /// <summary>Text, NUL-terminated: ASCII when every character is, UTF-8 (EXIF 3.0) otherwise.</summary>
    public static ExifValue FromString(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var ascii = Ascii.IsValid(text);
        var bytes = new byte[Encoding.UTF8.GetByteCount(text) + 1];
        Encoding.UTF8.GetBytes(text, bytes);
        return new ExifValue(ascii ? ExifDataType.Ascii : ExifDataType.Utf8, bytes.Length, bytes);
    }

    /// <summary>BYTE values.</summary>
    public static ExifValue FromBytes(params ReadOnlySpan<byte> values) => new(ExifDataType.Byte, values.Length, values.ToArray());

    /// <summary>UNDEFINED bytes.</summary>
    public static ExifValue FromUndefined(params ReadOnlySpan<byte> values) => new(ExifDataType.Undefined, values.Length, values.ToArray());

    /// <summary>SBYTE values.</summary>
    public static ExifValue FromSBytes(params ReadOnlySpan<sbyte> values) =>
        new(ExifDataType.SByte, values.Length, System.Runtime.InteropServices.MemoryMarshal.AsBytes(values).ToArray());

    /// <summary>SHORT values.</summary>
    public static ExifValue FromShorts(params ReadOnlySpan<ushort> values)
    {
        var data = new byte[values.Length * 2];
        for (var i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(i * 2), values[i]);
        }

        return new ExifValue(ExifDataType.Short, values.Length, data);
    }

    /// <summary>SSHORT values.</summary>
    public static ExifValue FromSShorts(params ReadOnlySpan<short> values)
    {
        var data = new byte[values.Length * 2];
        for (var i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(i * 2), values[i]);
        }

        return new ExifValue(ExifDataType.SShort, values.Length, data);
    }

    /// <summary>LONG values.</summary>
    public static ExifValue FromLongs(params ReadOnlySpan<uint> values)
    {
        var data = new byte[values.Length * 4];
        for (var i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i * 4), values[i]);
        }

        return new ExifValue(ExifDataType.Long, values.Length, data);
    }

    /// <summary>SLONG values.</summary>
    public static ExifValue FromSLongs(params ReadOnlySpan<int> values)
    {
        var data = new byte[values.Length * 4];
        for (var i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(i * 4), values[i]);
        }

        return new ExifValue(ExifDataType.SLong, values.Length, data);
    }

    /// <summary>RATIONAL values.</summary>
    public static ExifValue FromRationals(params ReadOnlySpan<Rational> values)
    {
        var data = new byte[values.Length * 8];
        for (var i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i * 8), values[i].Numerator);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i * 8 + 4), values[i].Denominator);
        }

        return new ExifValue(ExifDataType.Rational, values.Length, data);
    }

    /// <summary>SRATIONAL values.</summary>
    public static ExifValue FromSignedRationals(params ReadOnlySpan<SignedRational> values)
    {
        var data = new byte[values.Length * 8];
        for (var i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(i * 8), values[i].Numerator);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(i * 8 + 4), values[i].Denominator);
        }

        return new ExifValue(ExifDataType.SRational, values.Length, data);
    }

    /// <summary>FLOAT values.</summary>
    public static ExifValue FromFloats(params ReadOnlySpan<float> values)
    {
        var data = new byte[values.Length * 4];
        for (var i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(i * 4), values[i]);
        }

        return new ExifValue(ExifDataType.Float, values.Length, data);
    }

    /// <summary>DOUBLE values.</summary>
    public static ExifValue FromDoubles(params ReadOnlySpan<double> values)
    {
        var data = new byte[values.Length * 8];
        for (var i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(data.AsSpan(i * 8), values[i]);
        }

        return new ExifValue(ExifDataType.Double, values.Length, data);
    }

    /// <summary>A SHORT when <paramref name="value"/> fits 16 bits, a LONG otherwise.</summary>
    public static ExifValue FromUnsigned(uint value) => value <= ushort.MaxValue ? FromShorts((ushort)value) : FromLongs(value);

    // ---------------- reading ----------------

    /// <summary>The text of an ASCII or UTF-8 value, up to the first NUL; null for other types.</summary>
    public string? GetString()
    {
        if (Type is not (ExifDataType.Ascii or ExifDataType.Utf8))
        {
            return null;
        }

        var span = _data.AsSpan();
        var end = span.IndexOf((byte)0);
        if (end >= 0)
        {
            span = span[..end];
        }

        // ASCII fields in the wild carry Latin-1 as often as UTF-8; take UTF-8 where it is valid.
        return Type == ExifDataType.Utf8 || Utf8.IsValid(span) ? Encoding.UTF8.GetString(span) : Encoding.Latin1.GetString(span);
    }

    /// <summary>Value <paramref name="index"/> of an integer type (BYTE, SHORT, LONG, IFD and their signed forms) as a long, or null.</summary>
    public long? GetInteger(int index = 0)
    {
        if ((uint)index >= (uint)Count)
        {
            return null;
        }

        var d = _data.AsSpan();
        return Type switch
        {
            ExifDataType.Byte or ExifDataType.Undefined => d[index],
            ExifDataType.SByte => (sbyte)d[index],
            ExifDataType.Short => BinaryPrimitives.ReadUInt16LittleEndian(d[(index * 2)..]),
            ExifDataType.SShort => BinaryPrimitives.ReadInt16LittleEndian(d[(index * 2)..]),
            ExifDataType.Long or ExifDataType.Ifd => BinaryPrimitives.ReadUInt32LittleEndian(d[(index * 4)..]),
            ExifDataType.SLong => BinaryPrimitives.ReadInt32LittleEndian(d[(index * 4)..]),
            _ => null,
        };
    }

    /// <summary>Every value of an integer type as longs; empty for other types.</summary>
    public long[] GetIntegers()
    {
        if (GetInteger() is null)
        {
            return [];
        }

        var values = new long[Count];
        for (var i = 0; i < Count; i++)
        {
            values[i] = GetInteger(i)!.Value;
        }

        return values;
    }

    /// <summary>Value <paramref name="index"/> of a RATIONAL, or null.</summary>
    public Rational? GetRational(int index = 0) =>
        Type == ExifDataType.Rational && (uint)index < (uint)Count
            ? new Rational(BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(index * 8)), BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(index * 8 + 4)))
            : null;

    /// <summary>Every value of a RATIONAL; empty for other types.</summary>
    public Rational[] GetRationals() => Type == ExifDataType.Rational ? [.. Enumerable.Range(0, Count).Select(i => GetRational(i)!.Value)] : [];

    /// <summary>Value <paramref name="index"/> of an SRATIONAL, or null.</summary>
    public SignedRational? GetSignedRational(int index = 0) =>
        Type == ExifDataType.SRational && (uint)index < (uint)Count
            ? new SignedRational(BinaryPrimitives.ReadInt32LittleEndian(_data.AsSpan(index * 8)), BinaryPrimitives.ReadInt32LittleEndian(_data.AsSpan(index * 8 + 4)))
            : null;

    /// <summary>Every value of an SRATIONAL; empty for other types.</summary>
    public SignedRational[] GetSignedRationals() => Type == ExifDataType.SRational ? [.. Enumerable.Range(0, Count).Select(i => GetSignedRational(i)!.Value)] : [];

    /// <summary>Value <paramref name="index"/> of any numeric type as a double, or null.</summary>
    public double? GetDouble(int index = 0)
    {
        if ((uint)index >= (uint)Count)
        {
            return null;
        }

        return Type switch
        {
            ExifDataType.Rational => GetRational(index)!.Value.ToDouble(),
            ExifDataType.SRational => GetSignedRational(index)!.Value.ToDouble(),
            ExifDataType.Float => BinaryPrimitives.ReadSingleLittleEndian(_data.AsSpan(index * 4)),
            ExifDataType.Double => BinaryPrimitives.ReadDoubleLittleEndian(_data.AsSpan(index * 8)),
            ExifDataType.Ascii or ExifDataType.Utf8 => null,
            _ => GetInteger(index),
        };
    }

    /// <summary>A copy of the bytes, for BYTE, SBYTE, UNDEFINED and text values; the little-endian data otherwise.</summary>
    public byte[] GetBytes() => (byte[])_data.Clone();

    /// <summary>The same value with its numeric data in the given byte order (for writing).</summary>
    internal void WriteData(Span<byte> target, bool bigEndian)
    {
        _data.CopyTo(target);
        if (!bigEndian)
        {
            return;
        }

        Swap(target[.._data.Length], Type);
    }

    /// <summary>Reverse the byte order of every value of <paramref name="type"/> in place.</summary>
    internal static void Swap(Span<byte> data, ExifDataType type)
    {
        var size = type switch
        {
            ExifDataType.Rational or ExifDataType.SRational => 4, // two 32-bit halves
            _ => SizeOf(type),
        };
        if (size <= 1)
        {
            return;
        }

        for (var i = 0; i + size <= data.Length; i += size)
        {
            data.Slice(i, size).Reverse();
        }
    }

    /// <summary>A value read from a block: <paramref name="data"/> in the block's byte order.</summary>
    internal static ExifValue Read(ExifDataType type, int count, ReadOnlySpan<byte> data, bool bigEndian)
    {
        var copy = data.ToArray();
        if (bigEndian)
        {
            Swap(copy, type);
        }

        return new ExifValue(type, count, copy);
    }

    /// <inheritdoc/>
    public bool Equals(ExifValue? other) =>
        other is not null && other.Type == Type && other.Count == Count && other._data.AsSpan().SequenceEqual(_data);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is ExifValue value && Equals(value);

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Type);
        hash.AddBytes(_data);
        return hash.ToHashCode();
    }

    /// <inheritdoc/>
    public override string ToString()
    {
        const int Shown = 16;
        switch (Type)
        {
            case ExifDataType.Ascii or ExifDataType.Utf8:
                return GetString() ?? string.Empty;
            case ExifDataType.Undefined:
                return $"{Count} bytes";
            case ExifDataType.Rational:
                return string.Join(" ", GetRationals().Take(Shown));
            case ExifDataType.SRational:
                return string.Join(" ", GetSignedRationals().Take(Shown));
            case ExifDataType.Float or ExifDataType.Double:
                return string.Join(" ", Enumerable.Range(0, Math.Min(Count, Shown)).Select(i => GetDouble(i)!.Value.ToString(CultureInfo.InvariantCulture)));
            default:
                return string.Join(" ", GetIntegers().Take(Shown).Select(v => v.ToString(CultureInfo.InvariantCulture)));
        }
    }
}
