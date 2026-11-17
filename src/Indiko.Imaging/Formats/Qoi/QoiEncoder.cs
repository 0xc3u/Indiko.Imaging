using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Indiko.Imaging.Conversion;

namespace Indiko.Imaging.Formats.Qoi;

/// <summary>The channel count a QOI file declares.</summary>
public enum QoiChannels
{
    /// <summary>RGBA when the image has alpha, RGB otherwise.</summary>
    Auto,

    /// <summary>RGB: alpha is dropped and written as opaque.</summary>
    Rgb,

    /// <summary>RGBA.</summary>
    Rgba,
}

/// <summary>The colour-space byte of a QOI header. It is informative and does not change how pixels are encoded.</summary>
public enum QoiColorSpace : byte
{
    /// <summary>sRGB colour with linear alpha.</summary>
    Srgb = 0,

    /// <summary>All channels linear.</summary>
    Linear = 1,
}

/// <summary>Writes QOI (the QOI specification 1.0, qoiformat.org).</summary>
public sealed class QoiEncoder : ImageEncoder
{
    /// <inheritdoc/>
    public override ImageFormat Format => ImageFormats.Qoi;

    /// <summary>The channel count to declare; by default chosen by whether the image has alpha.</summary>
    public QoiChannels Channels { get; init; } = QoiChannels.Auto;

    private readonly QoiColorSpace? _colorSpace;

    /// <summary>
    /// The colour-space byte to write. Default: the one the image was read with
    /// (<see cref="QoiMetadata.ColorSpace"/>), otherwise sRGB.
    /// </summary>
    public QoiColorSpace ColorSpace { get => _colorSpace ?? QoiColorSpace.Srgb; init => _colorSpace = value; }

    /// <summary>The colour-space byte of an encoded QOI file, or null if the bytes do not start with a QOI header.</summary>
    /// <param name="encoded">At least the first 14 bytes of the file.</param>
    public static QoiColorSpace? ColorSpaceOf(ReadOnlySpan<byte> encoded) =>
        encoded.Length >= Qoi.HeaderSize && encoded.StartsWith("qoif"u8) && encoded[13] <= 1
            ? (QoiColorSpace)encoded[13]
            : null;

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">The colour space is not one QOI defines.</exception>
    protected override void EncodeCore(Image image, Stream destination)
    {
        var qoi = image.Metadata.GetFormatMetadata<QoiMetadata>();
        var colorSpace = _colorSpace ?? qoi?.ColorSpace ?? QoiColorSpace.Srgb;
        if (colorSpace is not (QoiColorSpace.Srgb or QoiColorSpace.Linear))
        {
            throw new InvalidOperationException($"QOI defines colour spaces 0 and 1 only, not {(int)colorSpace}.");
        }

        var width = image.Width;
        var height = image.Height;

        // Automatic: RGBA for an image with alpha, and for one read from an RGBA file.
        var rgba = Channels == QoiChannels.Rgba
            || (Channels == QoiChannels.Auto && (image.Format.HasAlpha || qoi?.Channels == QoiChannels.Rgba));

        // Worst case: an RGBA op of five bytes for every pixel of a row.
        var rowWorst = width * 5;
        var output = ArrayPool<byte>.Shared.Rent(Math.Max(256 * 1024, rowWorst + 64));
        var scratch = image.Format == PixelFormat.Rgba8 ? null : ArrayPool<byte>.Shared.Rent(width * 4);
        try
        {
            var o = 0;
            "qoif"u8.CopyTo(output);
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(4), (uint)width);
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(8), (uint)height);
            output[12] = rgba ? (byte)4 : (byte)3;
            output[13] = (byte)colorSpace;
            o = Qoi.HeaderSize;

            var state = new State();
            var convert = scratch is null ? null : PixelConverter.Resolve(image.Format, ExchangeFormat.Rgba8);
            var opaque = rgba ? 0u : 0xFF000000u;
            var pixels = image.Frames.Root.Pixels;
            for (var y = 0; y < height; y++)
            {
                ReadOnlySpan<byte> row = pixels.GetRow(y);
                if (convert is not null)
                {
                    convert(row, scratch, width);
                    row = scratch.AsSpan(0, width * 4);
                }

                if (output.Length - o < rowWorst + 16)
                {
                    destination.Write(output, 0, o);
                    o = 0;
                }

                o += EncodeRow(MemoryMarshal.Cast<byte, uint>(row[..(width * 4)]), output.AsSpan(o), opaque, ref state);
            }

            if (state.Run > 0)
            {
                output[o++] = (byte)(Qoi.OpRun | (state.Run - 1));
            }

            if (output.Length - o < Qoi.EndMarker.Length)
            {
                destination.Write(output, 0, o);
                o = 0;
            }

            Qoi.EndMarker.CopyTo(output.AsSpan(o));
            o += Qoi.EndMarker.Length;
            destination.Write(output, 0, o);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(output);
            if (scratch is not null)
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }
    }

    /// <summary>What carries from one row to the next: the previous pixel, the pending run and the index.</summary>
    private struct State
    {
        public uint Previous;
        public int Run;
        public IndexTable Index;

        public State()
        {
            Previous = 0xFF000000;
        }
    }

    [InlineArray(64)]
    private struct IndexTable
    {
        private uint _element;
    }

    /// <summary>Encode one row of RGBA pixels. Returns the bytes written.</summary>
    private static int EncodeRow(ReadOnlySpan<uint> row, Span<byte> output, uint opaque, ref State state)
    {
        ref var o0 = ref MemoryMarshal.GetReference(output);
        ref var index = ref Unsafe.As<IndexTable, uint>(ref state.Index);
        var previous = state.Previous;
        var run = state.Run;
        var o = 0;
        for (var i = 0; i < row.Length; i++)
        {
            var px = BitConverter.IsLittleEndian ? row[i] : BinaryPrimitives.ReverseEndianness(row[i]);
            px |= opaque;

            if (px == previous)
            {
                if (++run == 62)
                {
                    Unsafe.Add(ref o0, o++) = Qoi.OpRun | 61;
                    run = 0;
                }

                continue;
            }

            if (run > 0)
            {
                Unsafe.Add(ref o0, o++) = (byte)(Qoi.OpRun | (run - 1));
                run = 0;
            }

            var hash = Qoi.Hash(px);
            ref var slot = ref Unsafe.Add(ref index, hash);
            if (slot == px)
            {
                Unsafe.Add(ref o0, o++) = (byte)(Qoi.OpIndex | hash);
                previous = px;
                continue;
            }

            slot = px;
            if ((px ^ previous) >> 24 == 0)
            {
                var dr = (sbyte)(byte)(px - previous);
                var dg = (sbyte)(byte)((px >> 8) - (previous >> 8));
                var db = (sbyte)(byte)((px >> 16) - (previous >> 16));
                if ((uint)(dr + 2) < 4 && (uint)(dg + 2) < 4 && (uint)(db + 2) < 4)
                {
                    Unsafe.Add(ref o0, o++) = (byte)(Qoi.OpDiff | ((dr + 2) << 4) | ((dg + 2) << 2) | (db + 2));
                }
                else
                {
                    var drg = dr - dg;
                    var dbg = db - dg;
                    if ((uint)(dg + 32) < 64 && (uint)(drg + 8) < 16 && (uint)(dbg + 8) < 16)
                    {
                        Unsafe.Add(ref o0, o++) = (byte)(Qoi.OpLuma | (dg + 32));
                        Unsafe.Add(ref o0, o++) = (byte)(((drg + 8) << 4) | (dbg + 8));
                    }
                    else
                    {
                        Unsafe.Add(ref o0, o++) = Qoi.OpRgb;
                        Unsafe.Add(ref o0, o++) = (byte)px;
                        Unsafe.Add(ref o0, o++) = (byte)(px >> 8);
                        Unsafe.Add(ref o0, o++) = (byte)(px >> 16);
                    }
                }
            }
            else
            {
                Unsafe.Add(ref o0, o++) = Qoi.OpRgba;
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref o0, o), BitConverter.IsLittleEndian ? px : BinaryPrimitives.ReverseEndianness(px));
                o += 4;
            }

            previous = px;
        }

        state.Previous = previous;
        state.Run = run;
        return o;
    }
}
