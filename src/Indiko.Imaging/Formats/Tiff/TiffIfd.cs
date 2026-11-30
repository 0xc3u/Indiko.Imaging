using System.Buffers.Binary;

namespace Indiko.Imaging.Formats.Tiff;

/// <summary>Tag numbers of TIFF 6.0 and the technical notes that this codec reads or writes.</summary>
internal static class TiffTag
{
    public const ushort NewSubfileType = 254;
    public const ushort ImageWidth = 256;
    public const ushort ImageLength = 257;
    public const ushort BitsPerSample = 258;
    public const ushort Compression = 259;
    public const ushort Photometric = 262;
    public const ushort FillOrder = 266;
    public const ushort ImageDescription = 270;
    public const ushort Make = 271;
    public const ushort Model = 272;
    public const ushort StripOffsets = 273;
    public const ushort Orientation = 274;
    public const ushort SamplesPerPixel = 277;
    public const ushort RowsPerStrip = 278;
    public const ushort StripByteCounts = 279;
    public const ushort XResolution = 282;
    public const ushort YResolution = 283;
    public const ushort PlanarConfiguration = 284;
    public const ushort T4Options = 292;
    public const ushort T6Options = 293;
    public const ushort ResolutionUnit = 296;
    public const ushort PageNumber = 297;
    public const ushort Software = 305;
    public const ushort DateTime = 306;
    public const ushort Artist = 315;
    public const ushort Predictor = 317;
    public const ushort ColorMap = 320;
    public const ushort TileWidth = 322;
    public const ushort TileLength = 323;
    public const ushort TileOffsets = 324;
    public const ushort TileByteCounts = 325;
    public const ushort InkSet = 332;
    public const ushort NumberOfInks = 334;
    public const ushort ExtraSamples = 338;
    public const ushort SampleFormat = 339;
    public const ushort JpegTables = 347;
    public const ushort JpegInterchangeFormat = 513;
    public const ushort JpegInterchangeFormatLength = 514;
    public const ushort YCbCrCoefficients = 529;
    public const ushort YCbCrSubSampling = 530;
    public const ushort YCbCrPositioning = 531;
    public const ushort ReferenceBlackWhite = 532;
    public const ushort Decode = 433;
    public const ushort Xmp = 700;
    public const ushort Copyright = 33432;
    public const ushort Iptc = 33723;
    public const ushort ExifIfd = 34665;
    public const ushort Icc = 34675;
    public const ushort GpsIfd = 34853;
    public const ushort InteroperabilityIfd = 40965;
}

/// <summary>Field types of TIFF 6.0, plus the 64-bit types of BigTIFF.</summary>
internal static class TiffType
{
    public const ushort Byte = 1;
    public const ushort Ascii = 2;
    public const ushort Short = 3;
    public const ushort Long = 4;
    public const ushort Rational = 5;
    public const ushort SByte = 6;
    public const ushort Undefined = 7;
    public const ushort SShort = 8;
    public const ushort SLong = 9;
    public const ushort SRational = 10;
    public const ushort Float = 11;
    public const ushort Double = 12;
    public const ushort Ifd = 13;
    public const ushort Long8 = 16;
    public const ushort SLong8 = 17;
    public const ushort Ifd8 = 18;

    /// <summary>Bytes per value; unknown types count as one byte, as the specification asks readers to skip them.</summary>
    public static int Size(ushort type) => type switch
    {
        Byte or Ascii or SByte or Undefined => 1,
        Short or SShort => 2,
        Long or SLong or Float or Ifd => 4,
        Rational or SRational or Double or Long8 or SLong8 or Ifd8 => 8,
        _ => 1,
    };

    /// <summary>
    /// Reverse the byte order of every value of <paramref name="type"/> in place. A rational is two
    /// 32-bit words, each turned on its own.
    /// </summary>
    public static void Swap(ushort type, Span<byte> values)
    {
        var size = type is Rational or SRational ? 4 : Size(type);
        if (size == 1)
        {
            return;
        }

        for (var i = 0; i + size <= values.Length; i += size)
        {
            values.Slice(i, size).Reverse();
        }
    }
}

/// <summary>One directory entry: where its values are, not the values.</summary>
internal readonly record struct TiffEntry(ushort Tag, ushort Type, long Count, long ValueOffset)
{
    public long ByteLength => TiffType.Size(Type) * Count;
}

/// <summary>
/// Reads the structures of a TIFF (TIFF 6.0 section 2) or BigTIFF file in either byte order from
/// an <see cref="ImageSource"/>. Every offset is checked against the length of the source.
/// </summary>
internal sealed class TiffReader
{
    /// <summary>The most entries a directory may have before it is treated as damage.</summary>
    private const int MaxEntries = 4096;

    public TiffReader(ImageSource source)
    {
        Source = source;
        Span<byte> header = stackalloc byte[16];
        var n = source.ReadAt(0, header);
        if (n < 8 || !((header[0] == 'I' && header[1] == 'I') || (header[0] == 'M' && header[1] == 'M')))
        {
            throw new InvalidImageContentException("The data does not start with a TIFF header.");
        }

        BigEndian = header[0] == 'M';
        var magic = U16(header[2..]);
        if (magic == 42)
        {
            FirstIfd = U32(header[4..]);
        }
        else if (magic == 43)
        {
            // BigTIFF: offset size 8, a reserved zero, then the 8-byte offset of the first IFD.
            if (n < 16 || U16(header[4..]) != 8 || U16(header[6..]) != 0)
            {
                throw new InvalidImageContentException("The BigTIFF header is invalid.");
            }

            Big = true;
            FirstIfd = (long)Math.Min(U64(header[8..]), long.MaxValue);
        }
        else
        {
            throw new InvalidImageContentException($"The TIFF version number {magic} is not 42 or 43.");
        }
    }

    public ImageSource Source { get; }

    public bool BigEndian { get; }

    /// <summary>Whether the file is BigTIFF (64-bit offsets).</summary>
    public bool Big { get; }

    public long FirstIfd { get; }

    public long Length => Source.Length;

    public ushort U16(ReadOnlySpan<byte> b) => BigEndian ? BinaryPrimitives.ReadUInt16BigEndian(b) : BinaryPrimitives.ReadUInt16LittleEndian(b);

    public uint U32(ReadOnlySpan<byte> b) => BigEndian ? BinaryPrimitives.ReadUInt32BigEndian(b) : BinaryPrimitives.ReadUInt32LittleEndian(b);

    public ulong U64(ReadOnlySpan<byte> b) => BigEndian ? BinaryPrimitives.ReadUInt64BigEndian(b) : BinaryPrimitives.ReadUInt64LittleEndian(b);

    /// <summary>The offsets of every directory in the chain, stopping at a loop or after <paramref name="limit"/>.</summary>
    public List<long> PageOffsets(int limit, bool strict)
    {
        var pages = new List<long>();
        var seen = new HashSet<long>();
        var offset = FirstIfd;
        while (offset != 0 && pages.Count < limit && seen.Add(offset))
        {
            if (offset < 8 || offset >= Length)
            {
                if (strict || pages.Count == 0)
                {
                    throw new InvalidImageContentException($"A TIFF directory offset {offset} lies outside the file.");
                }

                break;
            }

            pages.Add(offset);
            try
            {
                offset = NextOf(offset);
            }
            catch (InvalidImageContentException) when (!strict && pages.Count > 0)
            {
                break;
            }
        }

        if (pages.Count == 0)
        {
            throw new InvalidImageContentException("The TIFF has no image file directory.");
        }

        return pages;
    }

    private long NextOf(long offset)
    {
        Span<byte> b = stackalloc byte[8];
        if (Big)
        {
            Source.ReadExactlyAt(offset, b);
            var count = U64(b);
            if (count > MaxEntries)
            {
                throw new InvalidImageContentException("A TIFF directory has too many entries.");
            }

            Source.ReadExactlyAt(offset + 8 + (long)count * 20, b);
            return (long)Math.Min(U64(b), long.MaxValue);
        }

        Source.ReadExactlyAt(offset, b[..2]);
        Source.ReadExactlyAt(offset + 2 + U16(b) * 12L, b[..4]);
        return U32(b);
    }

    /// <summary>Read the directory at <paramref name="offset"/>.</summary>
    /// <exception cref="InvalidImageContentException">The directory does not fit the file or has too many entries.</exception>
    public TiffIfd ReadIfd(long offset) => ReadIfd(offset, null);

    /// <summary>
    /// Read the directory at <paramref name="offset"/>. With <paramref name="damage"/>, a directory
    /// that declares more entries than the data holds keeps those that fit, and that and duplicate
    /// tags are reported to it; without, the first is an error.
    /// </summary>
    /// <exception cref="InvalidImageContentException">The directory's count cannot be read, or (without <paramref name="damage"/>) it does not fit.</exception>
    public TiffIfd ReadIfd(long offset, Action<string>? damage)
    {
        Span<byte> b = stackalloc byte[8];
        long count;
        long start;
        int entrySize;
        var clipped = false;
        if (Big)
        {
            Source.ReadExactlyAt(offset, b);
            count = (long)Math.Min(U64(b), MaxEntries + 1);
            start = offset + 8;
            entrySize = 20;
        }
        else
        {
            Source.ReadExactlyAt(offset, b[..2]);
            count = U16(b);
            start = offset + 2;
            entrySize = 12;
        }

        if (count > MaxEntries || start + count * entrySize > Length)
        {
            if (damage is null)
            {
                throw new InvalidImageContentException($"The TIFF directory at offset {offset} is invalid.");
            }

            var fits = Math.Max(0, Math.Min(MaxEntries, (Length - start) / entrySize));
            damage($"the directory at {offset} declares {count} entries, of which {fits} are read.");
            count = fits;
            clipped = true;
        }

        Span<byte> block = count * entrySize <= 1024 ? stackalloc byte[(int)(count * entrySize)] : new byte[count * entrySize];
        Source.ReadExactlyAt(start, block);
        var entries = new TiffEntry[count];
        var inline = Big ? 8 : 4;
        var sorted = true;
        for (var i = 0; i < count; i++)
        {
            var e = block[(i * entrySize)..];
            var tag = U16(e);
            var type = U16(e[2..]);
            var n = Big ? (long)Math.Min(U64(e[4..]), long.MaxValue / 8) : U32(e[4..]);
            var size = TiffType.Size(type) * n;
            var fieldOffset = start + i * entrySize + (Big ? 12 : 8);
            var valueOffset = size <= inline ? fieldOffset : Big ? (long)Math.Min(U64(e[12..]), long.MaxValue) : U32(e[8..]);
            entries[i] = new TiffEntry(tag, type, n, valueOffset);
            sorted &= i == 0 || entries[i - 1].Tag < tag;
        }

        if (!sorted)
        {
            // TIFF requires ascending tags; tolerate files that break it, keeping the first of duplicates.
            var ordered = entries.Select((e, i) => (Entry: e, Index: i)).OrderBy(p => p.Entry.Tag).ThenBy(p => p.Index).Select(p => p.Entry).ToArray();
            entries = ordered.Where((e, i) => i == 0 || ordered[i - 1].Tag != e.Tag).ToArray();
            if (entries.Length < ordered.Length)
            {
                damage?.Invoke($"the directory at {offset} holds a tag twice.");
            }
        }

        long next;
        var tail = start + count * entrySize;
        if (!clipped && tail + (Big ? 8 : 4) <= Length)
        {
            Source.ReadExactlyAt(tail, b[..(Big ? 8 : 4)]);
            next = Big ? (long)Math.Min(U64(b), long.MaxValue) : U32(b);
        }
        else
        {
            next = 0;
        }

        return new TiffIfd(this, offset, entries, next);
    }
}

/// <summary>An image file directory: the tags of one page, read on demand.</summary>
internal sealed class TiffIfd(TiffReader reader, long offset, TiffEntry[] entries, long next)
{
    public TiffReader Reader { get; } = reader;

    public long Offset { get; } = offset;

    public long Next { get; } = next;

    public TiffEntry[] Entries { get; } = entries;

    public bool TryGet(ushort tag, out TiffEntry entry)
    {
        // Entries are sorted by tag: binary search.
        int lo = 0, hi = Entries.Length - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            var t = Entries[mid].Tag;
            if (t == tag)
            {
                entry = Entries[mid];
                return true;
            }

            if (t < tag)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        entry = default;
        return false;
    }

    public bool Has(ushort tag) => TryGet(tag, out _);

    /// <summary>The first value of an integer tag, or <paramref name="fallback"/>.</summary>
    public long Get(ushort tag, long fallback = 0)
    {
        if (!TryGet(tag, out var e) || e.Count < 1)
        {
            return fallback;
        }

        Span<byte> b = stackalloc byte[8];
        var size = TiffType.Size(e.Type);
        if (Reader.Source.ReadAt(e.ValueOffset, b[..size]) != size)
        {
            return fallback;
        }

        return Integer(e.Type, b);
    }

    /// <summary>All values of an integer tag, or null. At most <paramref name="max"/> values are accepted.</summary>
    public long[]? GetArray(ushort tag, long max = 1 << 24)
    {
        if (!TryGet(tag, out var e) || e.Count == 0 || e.Count > max)
        {
            return null;
        }

        var size = TiffType.Size(e.Type);
        var bytes = ReadBytes(e);
        if (bytes is null)
        {
            return null;
        }

        var values = new long[e.Count];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = Integer(e.Type, bytes.AsSpan(i * size));
        }

        return values;
    }

    /// <summary>All values of a numeric tag as doubles (rationals divided out), or null.</summary>
    public double[]? GetDoubles(ushort tag, long max = 4096)
    {
        if (!TryGet(tag, out var e) || e.Count == 0 || e.Count > max)
        {
            return null;
        }

        var size = TiffType.Size(e.Type);
        var bytes = ReadBytes(e);
        if (bytes is null)
        {
            return null;
        }

        var values = new double[e.Count];
        for (var i = 0; i < values.Length; i++)
        {
            var b = bytes.AsSpan(i * size);
            values[i] = e.Type switch
            {
                TiffType.Rational => Ratio(Reader.U32(b), Reader.U32(b[4..])),
                TiffType.SRational => Ratio((int)Reader.U32(b), (int)Reader.U32(b[4..])),
                TiffType.Float => BitConverter.Int32BitsToSingle((int)Reader.U32(b)),
                TiffType.Double => BitConverter.Int64BitsToDouble((long)Reader.U64(b)),
                _ => Integer(e.Type, b),
            };
        }

        return values;

        static double Ratio(double numerator, double denominator) => denominator == 0 ? 0 : numerator / denominator;
    }

    /// <summary>The first value of a numeric tag as a double, or 0.</summary>
    public double GetDouble(ushort tag) => GetDoubles(tag, 64) is { Length: > 0 } v ? v[0] : 0;

    /// <summary>The raw bytes of a tag, or null if absent or larger than <paramref name="maxBytes"/>.</summary>
    public byte[]? GetBytes(ushort tag, int maxBytes) =>
        TryGet(tag, out var e) && e.ByteLength <= maxBytes ? ReadBytes(e) : null;

    public byte[]? ReadBytes(TiffEntry e)
    {
        var length = e.ByteLength;
        if (length < 0 || length > Array.MaxLength || e.ValueOffset < 0 || e.ValueOffset + length > Reader.Length)
        {
            return null;
        }

        var bytes = GC.AllocateUninitializedArray<byte>((int)length);
        return Reader.Source.ReadAt(e.ValueOffset, bytes) == length ? bytes : null;
    }

    private long Integer(ushort type, ReadOnlySpan<byte> b) => type switch
    {
        TiffType.Byte or TiffType.Undefined or TiffType.Ascii => b[0],
        TiffType.SByte => (sbyte)b[0],
        TiffType.Short => Reader.U16(b),
        TiffType.SShort => (short)Reader.U16(b),
        TiffType.SLong => (int)Reader.U32(b),
        TiffType.Long8 or TiffType.Ifd8 => (long)Math.Min(Reader.U64(b), long.MaxValue),
        TiffType.SLong8 => (long)Reader.U64(b),
        TiffType.Rational => Reader.U32(b[4..]) is var d and not 0 ? Reader.U32(b) / d : 0,
        TiffType.SRational => (int)Reader.U32(b[4..]) is var d and not 0 and not -1 ? (int)Reader.U32(b) / d : 0,
        TiffType.Float => Saturate(BitConverter.Int32BitsToSingle((int)Reader.U32(b))),
        TiffType.Double => Saturate(BitConverter.Int64BitsToDouble((long)Reader.U64(b))),
        TiffType.Long or TiffType.Ifd => Reader.U32(b),

        // An unknown type is one byte per value (TiffType.Size), and is read as such.
        _ => b[0],
    };

    /// <summary>A real number as an integer, saturating instead of overflowing.</summary>
    private static long Saturate(double value) => value switch
    {
        double.NaN => 0,
        >= 9.2e18 => long.MaxValue,
        <= -9.2e18 => long.MinValue,
        _ => (long)value,
    };
}
