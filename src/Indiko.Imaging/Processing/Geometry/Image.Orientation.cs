using System.Buffers.Binary;
using Indiko.Imaging.Formats;
using Indiko.Imaging.Formats.Tiff;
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
/// The orientation tag of IFD0 in a TIFF-structured EXIF block (TIFF 6.0 section 2; CIPA DC-008
/// section 4.6), in either byte order, and the few fields that change with it, patched in place.
/// <see cref="TiffReader"/> reads the structure. Anything malformed reads as
/// <see cref="ExifOrientation.Unknown"/> and is left alone.
/// </summary>
internal static class ExifOrientationTag
{
    private const ushort OrientationTag = 0x0112;
    private const ushort ImageWidthTag = 0x0100;
    private const ushort ImageLengthTag = 0x0101;
    private const ushort ExifIfdPointerTag = 0x8769;
    private const ushort PixelXDimensionTag = 0xA002;
    private const ushort PixelYDimensionTag = 0xA003;

    /// <summary>The orientation, and where its value lies in <paramref name="exif"/>.</summary>
    public static ExifOrientation Read(byte[]? exif, out int valueOffset, out bool bigEndian, out bool wide)
    {
        valueOffset = -1;
        bigEndian = false;
        wide = false;
        if (exif is null || Open(exif) is not { } block
            || One(block.Ifd0, OrientationTag, block.Start, exactlyOne: false) is not { Value: >= 1 and <= 8 } field)
        {
            return ExifOrientation.Unknown;
        }

        (valueOffset, bigEndian, wide) = (field.Offset, block.BigEndian, field.Wide);
        return (ExifOrientation)field.Value;
    }

    /// <summary>
    /// A copy of <paramref name="exif"/> with the orientation value set to 1 and, when
    /// <paramref name="swapDimensions"/>, the recorded width and height exchanged.
    /// </summary>
    public static byte[] Reset(byte[] exif, int valueOffset, bool bigEndian, bool wide, bool swapDimensions = false)
    {
        var copy = (byte[])exif.Clone();
        WriteValue(copy.AsSpan(valueOffset), bigEndian, wide, 1);
        if (swapDimensions && Open(exif) is { } block)
        {
            SwapPair(copy, bigEndian, One(block.Ifd0, ImageWidthTag, block.Start), One(block.Ifd0, ImageLengthTag, block.Start));
            SwapPair(copy, bigEndian, One(block.Exif, PixelXDimensionTag, block.Start), One(block.Exif, PixelYDimensionTag, block.Start));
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
        if (Open(exif) is not { } block)
        {
            return exif;
        }

        var targets = new[]
        {
            (Field: One(block.Ifd0, ImageWidthTag, block.Start), Value: (uint)width),
            (Field: One(block.Ifd0, ImageLengthTag, block.Start), Value: (uint)height),
            (Field: One(block.Exif, PixelXDimensionTag, block.Start), Value: (uint)width),
            (Field: One(block.Exif, PixelYDimensionTag, block.Start), Value: (uint)height),
        };

        byte[]? copy = null;
        foreach (var (field, value) in targets)
        {
            if (field is not { } f || f.Value == value)
            {
                continue;
            }

            if (!f.Wide && value > ushort.MaxValue)
            {
                return Rewrite(exif, block.Start, width, height);
            }

            copy ??= (byte[])exif.Clone();
            WriteValue(copy.AsSpan(f.Offset), block.BigEndian, f.Wide, value);
        }

        return copy ?? exif;
    }

    /// <summary>A single SHORT or LONG field: where its value lies in the block, and the value.</summary>
    private readonly record struct Field(int Offset, bool Wide, uint Value);

    /// <summary>
    /// The block's IFD0 and, when it has a readable one, its EXIF IFD; null when the block is not a
    /// classic TIFF structure.
    /// </summary>
    private static (TiffIfd Ifd0, TiffIfd? Exif, bool BigEndian, int Start)? Open(byte[] exif)
    {
        // Tolerate the "Exif\0\0" prefix of the JPEG APP1 segment.
        var start = exif.AsSpan().StartsWith("Exif\0\0"u8) ? 6 : 0;
        try
        {
            var reader = new TiffReader(ImageSource.FromMemory(exif.AsMemory(start)));
            if (reader.Big || reader.FirstIfd < 8)
            {
                return null;
            }

            var ifd0 = reader.ReadIfd(reader.FirstIfd, static _ => { });
            TiffIfd? exifIfd = null;
            if (One(ifd0, ExifIfdPointerTag, 0) is { Value: >= 8 } pointer && pointer.Value < reader.Length && pointer.Value != ifd0.Offset)
            {
                try
                {
                    exifIfd = reader.ReadIfd(pointer.Value, static _ => { });
                }
                catch (InvalidImageContentException)
                {
                    // Without its EXIF IFD the block is still worth patching.
                }
            }

            return (ifd0, exifIfd, reader.BigEndian, start);
        }
        catch (InvalidImageContentException)
        {
            return null;
        }
    }

    /// <summary>
    /// The field when it is SHORT or LONG and holds exactly one value (at least one when
    /// <paramref name="exactlyOne"/> is false; the first is taken), with its place in the whole block.
    /// </summary>
    private static Field? One(TiffIfd? ifd, ushort tag, int start, bool exactlyOne = true)
    {
        if (ifd is null || !ifd.TryGet(tag, out var e) || e.Type is not (TiffType.Short or TiffType.Long)
            || (exactlyOne ? e.Count != 1 : e.Count < 1))
        {
            return null;
        }

        var wide = e.Type == TiffType.Long;
        var size = wide ? 4 : 2;
        Span<byte> b = stackalloc byte[4];
        if (ifd.Reader.Source.ReadAt(e.ValueOffset, b[..size]) != size)
        {
            return null;
        }

        var value = wide ? ifd.Reader.U32(b) : ifd.Reader.U16(b);
        return new Field(start + (int)e.ValueOffset, wide, value);
    }

    private static byte[] Rewrite(byte[] exif, int start, int width, int height)
    {
        if (!Metadata.ExifProfile.TryParse(exif.AsSpan(start), out var profile))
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
    /// Exchange the values of two single-value SHORT or LONG fields. Each keeps its own type; when
    /// a value does not fit the other field's type, the pair is left as it is rather than written
    /// wrongly. A missing field leaves the pair alone.
    /// </summary>
    private static void SwapPair(Span<byte> block, bool bigEndian, Field? first, Field? second)
    {
        if (first is not { } a || second is not { } b || (!a.Wide && b.Value > ushort.MaxValue) || (!b.Wide && a.Value > ushort.MaxValue))
        {
            return;
        }

        WriteValue(block[a.Offset..], bigEndian, a.Wide, b.Value);
        WriteValue(block[b.Offset..], bigEndian, b.Wide, a.Value);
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
