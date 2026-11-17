using System.Buffers.Binary;
using System.Text;

namespace Indiko.Imaging.Formats.Tiff;

/// <summary>
/// Builds one classic TIFF directory with its values and any sub-directories, laid out from a
/// given file offset: entries, next pointer, then the values that do not fit in an entry, then the
/// sub-directories, each on a word boundary.
/// </summary>
internal sealed class TiffIfdBuilder(bool bigEndian)
{
    private readonly SortedDictionary<ushort, Field> _fields = [];

    private sealed record Field(ushort Type, long Count, byte[] Value, TiffIfdBuilder? Sub);

    public bool BigEndian { get; } = bigEndian;

    public int Count => _fields.Count;

    public bool Has(ushort tag) => _fields.ContainsKey(tag);

    /// <summary>A field whose bytes are already in this directory's byte order.</summary>
    public void Add(ushort tag, ushort type, long count, byte[] value) => _fields[tag] = new Field(type, count, value, null);

    public void AddSub(ushort tag, TiffIfdBuilder sub) => _fields[tag] = new Field(TiffType.Long, 1, new byte[4], sub);

    public void Remove(ushort tag) => _fields.Remove(tag);

    /// <summary>Give a field of this directory, if it has it, to <paramref name="target"/>; both must share the byte order.</summary>
    public void MoveTo(ushort tag, TiffIfdBuilder target)
    {
        if (_fields.Remove(tag, out var field))
        {
            target._fields[tag] = field;
        }
    }

    public void AddShorts(ushort tag, params ReadOnlySpan<ushort> values)
    {
        var bytes = new byte[values.Length * 2];
        for (var i = 0; i < values.Length; i++)
        {
            Write16(bytes.AsSpan(i * 2), values[i]);
        }

        Add(tag, TiffType.Short, values.Length, bytes);
    }

    public void AddLongs(ushort tag, params ReadOnlySpan<uint> values)
    {
        var bytes = new byte[values.Length * 4];
        for (var i = 0; i < values.Length; i++)
        {
            Write32(bytes.AsSpan(i * 4), values[i]);
        }

        Add(tag, TiffType.Long, values.Length, bytes);
    }

    /// <summary>A SHORT tag when every value fits, LONG otherwise.</summary>
    public void AddInts(ushort tag, params ReadOnlySpan<long> values)
    {
        var small = true;
        foreach (var v in values)
        {
            small &= v <= ushort.MaxValue;
        }

        if (small)
        {
            var s = new ushort[values.Length];
            for (var i = 0; i < s.Length; i++)
            {
                s[i] = (ushort)values[i];
            }

            AddShorts(tag, s);
        }
        else
        {
            var l = new uint[values.Length];
            for (var i = 0; i < l.Length; i++)
            {
                l[i] = (uint)values[i];
            }

            AddLongs(tag, l);
        }
    }

    public void AddRational(ushort tag, double value)
    {
        // Enough precision for resolutions: a denominator of 10000 unless the value is whole.
        uint numerator, denominator;
        if (value == Math.Floor(value) && value < uint.MaxValue)
        {
            (numerator, denominator) = ((uint)value, 1);
        }
        else
        {
            (numerator, denominator) = ((uint)Math.Round(Math.Min(value, uint.MaxValue / 10000.0) * 10000), 10000);
        }

        var bytes = new byte[8];
        Write32(bytes, numerator);
        Write32(bytes.AsSpan(4), denominator);
        Add(tag, TiffType.Rational, 1, bytes);
    }

    public void AddAscii(ushort tag, string text)
    {
        var bytes = Encoding.ASCII.GetBytes(text + "\0");
        Add(tag, TiffType.Ascii, bytes.Length, bytes);
    }

    private void Write16(Span<byte> b, ushort v)
    {
        if (BigEndian)
        {
            BinaryPrimitives.WriteUInt16BigEndian(b, v);
        }
        else
        {
            BinaryPrimitives.WriteUInt16LittleEndian(b, v);
        }
    }

    private void Write32(Span<byte> b, uint v)
    {
        if (BigEndian)
        {
            BinaryPrimitives.WriteUInt32BigEndian(b, v);
        }
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        }
    }

    private static long Align(long v) => (v + 1) & ~1L;

    /// <summary>Bytes the directory takes, everything included, when written at <paramref name="offset"/>.</summary>
    public long Size(long offset) => Layout(offset) - offset;

    /// <summary>The end offset of everything, assigning sub-directory offsets on the way.</summary>
    private long Layout(long offset)
    {
        var end = Align(offset + 2 + 12L * _fields.Count + 4);
        foreach (var field in _fields.Values)
        {
            if (field.Sub is null && field.Value.Length > 4)
            {
                end = Align(end + field.Value.Length);
            }
        }

        foreach (var field in _fields.Values)
        {
            if (field.Sub is not null)
            {
                end = Align(field.Sub.Layout(end));
            }
        }

        return end;
    }

    /// <summary>The bytes of the directory written at file offset <paramref name="offset"/>, its next pointer <paramref name="next"/>.</summary>
    public byte[] Build(long offset, long next)
    {
        var bytes = new byte[Size(offset)];
        Write(bytes, offset, offset, next);
        return bytes;
    }

    private long Write(Span<byte> output, long origin, long offset, long next)
    {
        var at = (int)(offset - origin);
        Write16(output[at..], (ushort)_fields.Count);
        var values = Align(offset + 2 + 12L * _fields.Count + 4);
        var entry = at + 2;
        var subs = new List<(TiffIfdBuilder Sub, int Entry)>();
        foreach (var (tag, field) in _fields)
        {
            Write16(output[entry..], tag);
            Write16(output[(entry + 2)..], field.Type);
            Write32(output[(entry + 4)..], (uint)field.Count);
            if (field.Sub is not null)
            {
                subs.Add((field.Sub, entry + 8));
            }
            else if (field.Value.Length <= 4)
            {
                field.Value.CopyTo(output[(entry + 8)..]);
            }
            else
            {
                Write32(output[(entry + 8)..], (uint)values);
                field.Value.CopyTo(output[(int)(values - origin)..]);
                values = Align(values + field.Value.Length);
            }

            entry += 12;
        }

        Write32(output[entry..], (uint)next);
        foreach (var (sub, pointer) in subs)
        {
            Write32(output[pointer..], (uint)values);
            values = Align(sub.Write(output, origin, values, 0));
        }

        return values;
    }

    /// <summary>
    /// A copy of a directory read from a file, with the EXIF, GPS and interoperability sub-directories
    /// copied too, converted to <paramref name="bigEndian"/> order.
    /// Fields that cannot be read are left out.
    /// </summary>
    public static TiffIfdBuilder Copy(TiffIfd source, bool bigEndian, int maxBytes, Func<ushort, bool> include, int depth = 0)
    {
        var builder = new TiffIfdBuilder(bigEndian);
        var budget = (long)maxBytes;
        foreach (var e in source.Entries)
        {
            if (!include(e.Tag))
            {
                continue;
            }

            if (e.Tag is TiffTag.ExifIfd or TiffTag.GpsIfd or TiffTag.InteroperabilityIfd && e.Count == 1 && depth < 4)
            {
                var offset = source.Get(e.Tag);
                if (offset <= 0 || offset >= source.Reader.Length || offset == source.Offset)
                {
                    continue;
                }

                try
                {
                    builder.AddSub(e.Tag, Copy(source.Reader.ReadIfd(offset), bigEndian, maxBytes, _ => true, depth + 1));
                }
                catch (InvalidImageContentException)
                {
                    // A broken sub-directory is left out.
                }

                continue;
            }

            if (e.ByteLength > budget || source.ReadBytes(e) is not { } value)
            {
                continue;
            }

            budget -= value.Length;
            if (e.Type is TiffType.Long8 or TiffType.SLong8 or TiffType.Ifd8)
            {
                // The copy is a classic directory (an EXIF block), which has no 64-bit types:
                // narrow the values when they fit and leave the field out when they do not.
                if (Narrow(e.Type, value, source.Reader.BigEndian, bigEndian) is { } narrowed)
                {
                    builder.Add(e.Tag, narrowed.Type, e.Count, narrowed.Bytes);
                }

                continue;
            }

            if (bigEndian != source.Reader.BigEndian)
            {
                Swap(e.Type, value);
            }

            builder.Add(e.Tag, e.Type, e.Count, value);
        }

        return builder;
    }

    /// <summary>
    /// 64-bit integers as LONG (or SLONG when signed) in <paramref name="toBigEndian"/> order, or
    /// null when a value does not fit in 32 bits.
    /// </summary>
    internal static (ushort Type, byte[] Bytes)? Narrow(ushort type, ReadOnlySpan<byte> value, bool fromBigEndian, bool toBigEndian)
    {
        var signed = type == TiffType.SLong8;
        var count = value.Length / 8;
        var result = new byte[count * 4];
        for (var i = 0; i < count; i++)
        {
            var raw = value.Slice(i * 8, 8);
            var v = fromBigEndian ? BinaryPrimitives.ReadUInt64BigEndian(raw) : BinaryPrimitives.ReadUInt64LittleEndian(raw);
            uint narrow;
            if (signed)
            {
                var s = (long)v;
                if (s is < int.MinValue or > int.MaxValue)
                {
                    return null;
                }

                narrow = (uint)(int)s;
            }
            else
            {
                if (v > uint.MaxValue)
                {
                    return null;
                }

                narrow = (uint)v;
            }

            var slot = result.AsSpan(i * 4, 4);
            if (toBigEndian)
            {
                BinaryPrimitives.WriteUInt32BigEndian(slot, narrow);
            }
            else
            {
                BinaryPrimitives.WriteUInt32LittleEndian(slot, narrow);
            }
        }

        return (signed ? TiffType.SLong : TiffType.Long, result);
    }

    /// <summary>Reverse the byte order of every value of a field.</summary>
    private static void Swap(ushort type, Span<byte> value)
    {
        var size = type switch
        {
            TiffType.Short or TiffType.SShort => 2,
            TiffType.Long or TiffType.SLong or TiffType.Float or TiffType.Ifd or TiffType.Rational or TiffType.SRational => 4,
            TiffType.Double or TiffType.Long8 or TiffType.SLong8 or TiffType.Ifd8 => 8,
            _ => 1,
        };
        if (size == 1)
        {
            return;
        }

        for (var i = 0; i + size <= value.Length; i += size)
        {
            value.Slice(i, size).Reverse();
        }
    }
}

/// <summary>The EXIF block of a page, as a self-contained TIFF structure, and back.</summary>
internal static class TiffExif
{
    /// <summary>Tags of a page directory that EXIF readers look for in IFD0.</summary>
    private static bool IsIfd0Tag(ushort tag) => tag is TiffTag.ImageDescription or TiffTag.Make or TiffTag.Model or TiffTag.Orientation
        or TiffTag.Software or TiffTag.DateTime or TiffTag.Artist or TiffTag.Copyright or TiffTag.ExifIfd or TiffTag.GpsIfd;

    /// <summary>
    /// An EXIF block in the shape other decoders produce it (a TIFF header, IFD0 with the
    /// descriptive tags and the EXIF and GPS pointers, and the sub-directories), or null when the
    /// page has neither an EXIF nor a GPS directory.
    /// </summary>
    public static byte[]? Extract(TiffIfd page, int maxBytes)
    {
        if (!page.Has(TiffTag.ExifIfd) && !page.Has(TiffTag.GpsIfd))
        {
            return null;
        }

        var big = page.Reader.BigEndian;
        var ifd0 = TiffIfdBuilder.Copy(page, big, maxBytes, IsIfd0Tag);
        if (!ifd0.Has(TiffTag.ExifIfd) && !ifd0.Has(TiffTag.GpsIfd))
        {
            return null;
        }

        var body = ifd0.Build(8, 0);
        if (8L + body.Length > maxBytes)
        {
            return null;
        }

        var block = new byte[8 + body.Length];
        if (big)
        {
            "MM\0\x2A\0\0\0\x08"u8.CopyTo(block);
        }
        else
        {
            "II\x2A\0\x08\0\0\0"u8.CopyTo(block);
        }

        body.CopyTo(block, 8);
        return block;
    }

    /// <summary>
    /// Put the content of an EXIF block into a page directory being written: its IFD0 tags and its
    /// EXIF and GPS sub-directories. A block that cannot be read is left out.
    /// </summary>
    public static void Merge(byte[] exif, TiffIfdBuilder page, int maxBytes)
    {
        try
        {
            using var source = ImageSource.FromMemory(exif);
            var reader = new TiffReader(source);
            var ifd0 = reader.ReadIfd(reader.FirstIfd);
            var copy = TiffIfdBuilder.Copy(ifd0, page.BigEndian, maxBytes, IsIfd0Tag);
            foreach (var tag in new[] { TiffTag.ImageDescription, TiffTag.Make, TiffTag.Model, TiffTag.Orientation, TiffTag.Software,
                TiffTag.DateTime, TiffTag.Artist, TiffTag.Copyright, TiffTag.ExifIfd, TiffTag.GpsIfd })
            {
                if (!page.Has(tag))
                {
                    copy.MoveTo(tag, page);
                }
            }
        }
        catch (InvalidImageContentException)
        {
        }
    }
}
