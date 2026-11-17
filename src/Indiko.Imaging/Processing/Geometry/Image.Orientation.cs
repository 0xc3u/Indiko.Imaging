using System.Buffers.Binary;
using Indiko.Imaging.Processing;

namespace Indiko.Imaging;

public sealed partial class Image
{
    /// <summary>
    /// The orientation recorded in this image's EXIF block (tag 0x0112 of IFD0), or
    /// <see cref="ExifOrientation.Unknown"/> when there is none or it cannot be read.
    /// </summary>
    public ExifOrientation ExifOrientation => ExifOrientationTag.Read(Metadata.Exif, out _, out _, out _);

    /// <summary>
    /// Turn and flip the pixels of every frame, in place, so that the picture shows as its EXIF
    /// orientation says it is meant to be seen, then set that orientation to 1 (as stored) in a copy
    /// of the EXIF block. When the turn swaps width and height (orientations 5 to 8), the dimensions
    /// the EXIF block records -- PixelXDimension and PixelYDimension of the EXIF IFD, ImageWidth and
    /// ImageLength of IFD0 -- are swapped too. Pixels are moved exactly, never resampled. An image
    /// without a readable orientation, or already upright, is left as it is.
    /// </summary>
    /// <returns>The orientation that was applied.</returns>
    /// <remarks>
    /// This is a method of the image rather than a processing step because it reads and rewrites
    /// the image's metadata, which processing steps do not see. For a copy, use
    /// <c>image.Clone()</c> first, or <c>image.Derive(p =&gt; p.Orient(image.ExifOrientation))</c>
    /// and reset the tag yourself.
    /// </remarks>
    public ExifOrientation AutoOrient()
    {
        ThrowIfDisposed();
        var exif = Metadata.Exif;
        var orientation = ExifOrientationTag.Read(exif, out var offset, out var bigEndian, out var wide);
        if (orientation is ExifOrientation.Unknown or ExifOrientation.TopLeft)
        {
            return orientation;
        }

        Apply(p => p.Orient(orientation));

        // Orientations 5 to 8 transpose the picture: the stored dimensions swap with it.
        var transposed = (int)orientation >= 5;
        Metadata.Exif = ExifOrientationTag.Reset(exif!, offset, bigEndian, wide, transposed);
        return orientation;
    }
}

/// <summary>
/// A small, bounds-checked reader for the orientation tag of IFD0 in a TIFF-structured EXIF block
/// (TIFF 6.0 section 2; CIPA DC-008 section 4.6), in either byte order. Anything malformed reads
/// as <see cref="ExifOrientation.Unknown"/>.
/// </summary>
internal static class ExifOrientationTag
{
    private const ushort OrientationTag = 0x0112;
    private const ushort TypeShort = 3;
    private const ushort TypeLong = 4;

    /// <summary>The orientation, and where its value lies in <paramref name="exif"/>.</summary>
    public static ExifOrientation Read(byte[]? exif, out int valueOffset, out bool bigEndian, out bool wide)
    {
        valueOffset = -1;
        bigEndian = false;
        wide = false;
        if (exif is null)
        {
            return ExifOrientation.Unknown;
        }

        // Tolerate the "Exif\0\0" prefix of the JPEG APP1 segment.
        var start = exif.AsSpan().StartsWith("Exif\0\0"u8) ? 6 : 0;
        var tiff = exif.AsSpan(start);
        if (tiff.Length < 8)
        {
            return ExifOrientation.Unknown;
        }

        if (tiff[0] == 'I' && tiff[1] == 'I')
        {
            bigEndian = false;
        }
        else if (tiff[0] == 'M' && tiff[1] == 'M')
        {
            bigEndian = true;
        }
        else
        {
            return ExifOrientation.Unknown;
        }

        var big = bigEndian;
        if (U16(tiff, big, 2) != 42)
        {
            return ExifOrientation.Unknown;
        }

        var ifd = U32(tiff, big, 4);
        if (ifd < 8 || ifd > (uint)tiff.Length - 2)
        {
            return ExifOrientation.Unknown;
        }

        var position = (int)ifd;
        int count = U16(tiff, big, position);
        for (var i = 0; i < count; i++)
        {
            var entry = position + 2 + i * 12;
            if (entry + 12 > tiff.Length)
            {
                break;
            }

            if (U16(tiff, big, entry) != OrientationTag)
            {
                continue;
            }

            var type = U16(tiff, big, entry + 2);
            if (U32(tiff, big, entry + 4) < 1 || type is not (TypeShort or TypeLong))
            {
                return ExifOrientation.Unknown;
            }

            // A single SHORT or LONG fits in the four-byte value field, left-justified.
            wide = type == TypeLong;
            var value = wide ? U32(tiff, big, entry + 8) : U16(tiff, big, entry + 8);
            if (value is < 1 or > 8)
            {
                return ExifOrientation.Unknown;
            }

            valueOffset = start + entry + 8;
            return (ExifOrientation)value;
        }

        return ExifOrientation.Unknown;
    }

    private static ushort U16(ReadOnlySpan<byte> data, bool bigEndian, int at) =>
        bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(data[at..]) : BinaryPrimitives.ReadUInt16LittleEndian(data[at..]);

    private static uint U32(ReadOnlySpan<byte> data, bool bigEndian, int at) =>
        bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(data[at..]) : BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);

    private const ushort ImageWidthTag = 0x0100;
    private const ushort ImageLengthTag = 0x0101;
    private const ushort ExifIfdPointerTag = 0x8769;
    private const ushort PixelXDimensionTag = 0xA002;
    private const ushort PixelYDimensionTag = 0xA003;

    /// <summary>
    /// A copy of <paramref name="exif"/> with the orientation value set to 1 and, when
    /// <paramref name="swapDimensions"/>, the recorded width and height exchanged.
    /// </summary>
    public static byte[] Reset(byte[] exif, int valueOffset, bool bigEndian, bool wide, bool swapDimensions = false)
    {
        var copy = (byte[])exif.Clone();
        WriteValue(copy.AsSpan(valueOffset), bigEndian, wide, 1);

        if (swapDimensions)
        {
            var start = copy.AsSpan().StartsWith("Exif\0\0"u8) ? 6 : 0;
            var tiff = copy.AsSpan(start);
            var ifd0 = U32(tiff, bigEndian, 4);
            SwapPair(tiff, bigEndian, ifd0, ImageWidthTag, ImageLengthTag);
            if (FindEntry(tiff, bigEndian, ifd0, ExifIfdPointerTag) is var pointer and >= 0)
            {
                SwapPair(tiff, bigEndian, U32(tiff, bigEndian, pointer + 8), PixelXDimensionTag, PixelYDimensionTag);
            }
        }

        return copy;
    }

    /// <summary>
    /// <paramref name="exif"/> with the dimensions it records -- PixelXDimension and
    /// PixelYDimension of the EXIF IFD, ImageWidth and ImageLength of IFD0 -- set to
    /// <paramref name="width"/> and <paramref name="height"/> where they are present and differ.
    /// The block itself when nothing differs or it cannot be read; otherwise a copy, patched in
    /// place when the values fit their fields' types, and rewritten through the EXIF profile when not.
    /// </summary>
    public static byte[] SetDimensions(byte[] exif, int width, int height)
    {
        var start = exif.AsSpan().StartsWith("Exif\0\0"u8) ? 6 : 0;
        var tiff = exif.AsSpan(start);
        if (tiff.Length < 8 || !(tiff.StartsWith("II\x2A\0"u8) || tiff.StartsWith("MM\0\x2A"u8)))
        {
            return exif;
        }

        var big = tiff[0] == 'M';
        var ifd0 = U32(tiff, big, 4);
        var exifIfd = FindEntry(tiff, big, ifd0, ExifIfdPointerTag) is var pointer and >= 0 ? U32(tiff, big, pointer + 8) : 0u;
        var targets = new[]
        {
            (Ifd: ifd0, Tag: ImageWidthTag, Value: (uint)width),
            (Ifd: ifd0, Tag: ImageLengthTag, Value: (uint)height),
            (Ifd: exifIfd, Tag: PixelXDimensionTag, Value: (uint)width),
            (Ifd: exifIfd, Tag: PixelYDimensionTag, Value: (uint)height),
        };

        byte[]? copy = null;
        foreach (var (ifd, tag, value) in targets)
        {
            var entry = ifd == 0 ? -1 : FindEntry(tiff, big, ifd, tag);
            if (entry < 0 || !TryReadValue(tiff, big, entry, out var wide, out var current) || current == value)
            {
                continue;
            }

            if (!wide && value > ushort.MaxValue)
            {
                return Rewrite(exif, start, width, height);
            }

            copy ??= (byte[])exif.Clone();
            WriteValue(copy.AsSpan(start + entry + 8), big, wide, value);
        }

        return copy ?? exif;
    }

    private static byte[] Rewrite(byte[] exif, int start, int width, int height)
    {
        var profile = Metadata.ExifProfile.TryParse(exif.AsSpan(start));
        if (profile is null)
        {
            return exif;
        }

        if (profile.GetValue(Metadata.ExifTag.ImageWidth) is not null)
        {
            profile.SetValue(Metadata.ExifTag.ImageWidth, Metadata.ExifValue.FromUnsigned((uint)width));
            profile.SetValue(Metadata.ExifTag.ImageLength, Metadata.ExifValue.FromUnsigned((uint)height));
        }

        if (profile.PixelXDimension is not null)
        {
            profile.PixelXDimension = width;
            profile.PixelYDimension = height;
        }

        var bytes = profile.ToBytes();
        return start == 0 ? bytes : [.. exif.AsSpan(0, start), .. bytes];
    }

    /// <summary>
    /// Exchange the values of two single-value SHORT or LONG entries of one IFD. Each keeps its own
    /// type; when a value does not fit the other entry's type, the pair is left as it is rather than
    /// written wrongly. Missing or malformed entries are ignored.
    /// </summary>
    private static void SwapPair(Span<byte> tiff, bool big, uint ifd, ushort first, ushort second)
    {
        var a = FindEntry(tiff, big, ifd, first);
        var b = FindEntry(tiff, big, ifd, second);
        if (a < 0 || b < 0 || !TryReadValue(tiff, big, a, out var aWide, out var aValue) || !TryReadValue(tiff, big, b, out var bWide, out var bValue))
        {
            return;
        }

        if ((!aWide && bValue > ushort.MaxValue) || (!bWide && aValue > ushort.MaxValue))
        {
            return;
        }

        WriteValue(tiff[(a + 8)..], big, aWide, bValue);
        WriteValue(tiff[(b + 8)..], big, bWide, aValue);
    }

    /// <summary>The offset of the entry with <paramref name="tag"/> in the IFD at <paramref name="ifd"/>, or -1.</summary>
    private static int FindEntry(ReadOnlySpan<byte> tiff, bool big, uint ifd, ushort tag)
    {
        if (ifd < 8 || ifd > (uint)tiff.Length - 2)
        {
            return -1;
        }

        int count = U16(tiff, big, (int)ifd);
        for (var i = 0; i < count; i++)
        {
            var entry = (int)ifd + 2 + i * 12;
            if (entry + 12 > tiff.Length)
            {
                return -1;
            }

            if (U16(tiff, big, entry) == tag)
            {
                return entry;
            }
        }

        return -1;
    }

    private static bool TryReadValue(ReadOnlySpan<byte> tiff, bool big, int entry, out bool wide, out uint value)
    {
        var type = U16(tiff, big, entry + 2);
        wide = type == TypeLong;
        value = 0;
        if (U32(tiff, big, entry + 4) != 1 || type is not (TypeShort or TypeLong))
        {
            return false;
        }

        value = wide ? U32(tiff, big, entry + 8) : U16(tiff, big, entry + 8);
        return true;
    }

    private static void WriteValue(Span<byte> target, bool bigEndian, bool wide, uint value)
    {
        if (wide)
        {
            if (bigEndian)
            {
                BinaryPrimitives.WriteUInt32BigEndian(target, value);
            }
            else
            {
                BinaryPrimitives.WriteUInt32LittleEndian(target, value);
            }
        }
        else if (bigEndian)
        {
            BinaryPrimitives.WriteUInt16BigEndian(target, (ushort)value);
        }
        else
        {
            BinaryPrimitives.WriteUInt16LittleEndian(target, (ushort)value);
        }
    }
}
