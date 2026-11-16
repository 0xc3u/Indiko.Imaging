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
    /// of the EXIF block. Pixels are moved exactly, never resampled. An image without a readable
    /// orientation, or already upright, is left as it is.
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
        Metadata.Exif = ExifOrientationTag.Reset(exif!, offset, bigEndian, wide);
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

    /// <summary>A copy of <paramref name="exif"/> with the orientation value set to 1.</summary>
    public static byte[] Reset(byte[] exif, int valueOffset, bool bigEndian, bool wide)
    {
        var copy = (byte[])exif.Clone();
        var target = copy.AsSpan(valueOffset);
        if (wide)
        {
            if (bigEndian)
            {
                BinaryPrimitives.WriteUInt32BigEndian(target, 1);
            }
            else
            {
                BinaryPrimitives.WriteUInt32LittleEndian(target, 1);
            }
        }
        else if (bigEndian)
        {
            BinaryPrimitives.WriteUInt16BigEndian(target, 1);
        }
        else
        {
            BinaryPrimitives.WriteUInt16LittleEndian(target, 1);
        }

        return copy;
    }
}
