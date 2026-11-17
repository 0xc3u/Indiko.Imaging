using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Indiko.Imaging.Formats.Tiff;

/// <summary>
/// Turns the packed samples of one decoded row into samples of the page's
/// <see cref="TiffPage.SampleType"/>, and those into the page's storage.
/// </summary>
internal sealed class TiffSamples
{
    private readonly TiffPage _page;
    private readonly bool _swap;
    private readonly byte[]? _scale8;
    private readonly TiffColor? _color;

    public TiffSamples(TiffPage page, bool bigEndian, Icc.IccTransform? cmykProfile = null)
    {
        _page = page;
        // After the floating-point predictor the bytes are in the machine's order.
        _swap = page.Predictor != 3 && bigEndian == BitConverter.IsLittleEndian;
        if (page.Bits < 8 && !page.RawSamples)
        {
            var max = (1 << page.Bits) - 1;
            _scale8 = new byte[256];
            for (var v = 0; v <= max; v++)
            {
                _scale8[v] = (byte)((v * 255 + max / 2) / max);
            }
        }

        SampleBytes = page.SampleType switch
        {
            ComponentType.U8 => 1,
            ComponentType.U16 or ComponentType.F16 => 2,
            _ => 4,
        };

        // Direct: the samples already are the storage, apart from inverting WhiteIsZero grey.
        Direct = page.Photometric is TiffPhotometricValue.WhiteIsZero or TiffPhotometricValue.BlackIsZero
                or TiffPhotometricValue.Rgb or TiffPhotometricValue.TransparencyMask
            && page.Samples == page.Storage.Channels
            && page.SampleType == page.Storage.Component;

        InPlace = Direct && !page.Planar && !page.Tiled && !page.IsJpeg && !page.Subsampled
            && page.Bits == SampleBytes * 8 && (page.SampleType != ComponentType.F32 || page.SampleFormat == 3);

        if (!Direct && page.Photometric is not (TiffPhotometricValue.WhiteIsZero or TiffPhotometricValue.BlackIsZero
            or TiffPhotometricValue.Rgb or TiffPhotometricValue.TransparencyMask))
        {
            _color = new TiffColor(page, cmykProfile);
        }
    }

    /// <summary>Bytes per unpacked sample.</summary>
    public int SampleBytes { get; }

    /// <summary>Whether unpacked samples are the storage itself.</summary>
    public bool Direct { get; }

    /// <summary>Whether the file's bytes are the storage's bytes, so a strip can be decoded straight into the destination.</summary>
    public bool InPlace { get; }

    /// <summary>
    /// Fix up, in place, a row whose file bytes were decoded straight into storage: byte order,
    /// signedness and WhiteIsZero.
    /// </summary>
    public void FixInPlace(Span<byte> row, int pixels)
    {
        var count = pixels * _page.Samples;
        switch (SampleBytes)
        {
            case 2:
                var u16 = MemoryMarshal.Cast<byte, ushort>(row[..(count * 2)]);
                if (_swap)
                {
                    BinaryPrimitives.ReverseEndianness(u16, u16);
                }

                if (_page.SampleFormat == 2)
                {
                    Xor(MemoryMarshal.AsBytes(u16), 0x8000, 2);
                }

                break;
            case 4:
                var u32 = MemoryMarshal.Cast<byte, uint>(row[..(count * 4)]);
                if (_swap)
                {
                    BinaryPrimitives.ReverseEndianness(u32, u32);
                }

                break;
            default:
                if (_page.SampleFormat == 2)
                {
                    Xor(row[..count], 0x80, 1);
                }

                break;
        }

        if (_page.Photometric == TiffPhotometricValue.WhiteIsZero)
        {
            InvertFirst(row, pixels, _page.Samples);
        }
    }

    /// <summary>Unpack <paramref name="count"/> samples from a packed row.</summary>
    public void Unpack(ReadOnlySpan<byte> packed, Span<byte> samples, int count)
    {
        var bits = _page.Bits;
        var signed = _page.SampleFormat == 2;
        var isFloat = _page.SampleFormat == 3;
        switch (bits)
        {
            case 8 when _page.SampleType == ComponentType.U8:
                packed[..count].CopyTo(samples);
                if (signed)
                {
                    Xor(samples[..count], 0x80, 1);
                }

                return;

            case 16 when _page.SampleType is ComponentType.U16 or ComponentType.F16:
            {
                var source = MemoryMarshal.Cast<byte, ushort>(packed[..(count * 2)]);
                var target = MemoryMarshal.Cast<byte, ushort>(samples[..(count * 2)]);
                if (_swap)
                {
                    BinaryPrimitives.ReverseEndianness(source, target);
                }
                else
                {
                    source.CopyTo(target);
                }

                if (signed)
                {
                    Xor(samples[..(count * 2)], 0x8000, 2);
                }

                return;
            }

            case 32 when isFloat:
            {
                var source = MemoryMarshal.Cast<byte, uint>(packed[..(count * 4)]);
                var target = MemoryMarshal.Cast<byte, uint>(samples[..(count * 4)]);
                if (_swap)
                {
                    BinaryPrimitives.ReverseEndianness(source, target);
                }
                else
                {
                    source.CopyTo(target);
                }

                return;
            }
        }

        var output = MemoryMarshal.Cast<byte, float>(samples);
        if (isFloat)
        {
            for (var i = 0; i < count; i++)
            {
                output[i] = bits == 64
                    ? (float)BitConverter.Int64BitsToDouble((long)Read(packed[(i * 8)..], 8))
                    : Float24((uint)Read(packed[(i * 3)..], 3));
            }

            return;
        }

        if (bits is 24 or 32)
        {
            var bytes = bits / 8;
            var max = (double)((1L << bits) - 1);
            var sign = 1UL << (bits - 1);
            for (var i = 0; i < count; i++)
            {
                var v = Read(packed[(i * bytes)..], bytes);
                output[i] = (float)((signed ? v ^ sign : v) / max);
            }

            return;
        }

        UnpackBits(packed, samples, count, bits, signed);
    }

    /// <summary>A sample of 1 to 4 bytes in the file's byte order.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ulong Read(ReadOnlySpan<byte> b, int bytes)
    {
        ulong v = 0;
        var bigEndian = _swap == BitConverter.IsLittleEndian;
        for (var k = 0; k < bytes; k++)
        {
            v |= (ulong)b[k] << (8 * (bigEndian ? bytes - 1 - k : k));
        }

        return v;
    }

    /// <summary>The 24-bit float of Adobe technical note 3: sign, 7-bit exponent biased by 63, 16-bit mantissa.</summary>
    private static float Float24(uint v)
    {
        var sign = (v >> 23) & 1;
        var exponent = (int)((v >> 16) & 0x7F);
        var mantissa = v & 0xFFFF;
        float value;
        if (exponent == 0)
        {
            value = mantissa / 65536f * MathF.Pow(2, -62);
        }
        else if (exponent == 0x7F)
        {
            value = mantissa == 0 ? float.PositiveInfinity : float.NaN;
        }
        else
        {
            value = BitConverter.Int32BitsToSingle((int)(((uint)(exponent - 63 + 127) << 23) | (mantissa << 7)));
        }

        return sign != 0 ? -value : value;
    }

    /// <summary>Samples that are not whole bytes: a bit stream, most significant bit first, in any byte order.</summary>
    private void UnpackBits(ReadOnlySpan<byte> packed, Span<byte> samples, int count, int bits, bool signed)
    {
        var raw = _page.RawSamples;
        if (bits == 1 && !raw && !signed)
        {
            // Eight samples per byte through a table.
            var full = count >> 3;
            for (var i = 0; i < full; i++)
            {
                Unsafe.WriteUnaligned(ref samples[i * 8], Expand1[packed[i]]);
            }

            for (var i = full * 8; i < count; i++)
            {
                samples[i] = (byte)(((packed[i >> 3] >> (7 - (i & 7))) & 1) * 255);
            }

            return;
        }

        var mask = bits == 32 ? uint.MaxValue : (1u << bits) - 1;
        var signBit = 1u << (bits - 1);
        ulong buffer = 0;
        var available = 0;
        var position = 0;
        var type = _page.SampleType;
        var u16 = MemoryMarshal.Cast<byte, ushort>(samples);
        var f32 = MemoryMarshal.Cast<byte, float>(samples);
        for (var i = 0; i < count; i++)
        {
            while (available < bits)
            {
                buffer = (buffer << 8) | (position < packed.Length ? packed[position] : 0u);
                position++;
                available += 8;
            }

            var v = (uint)(buffer >> (available - bits)) & mask;
            available -= bits;
            if (signed)
            {
                v ^= signBit;
            }

            switch (type)
            {
                case ComponentType.U8:
                    samples[i] = raw ? (byte)v : _scale8![v];
                    break;
                case ComponentType.U16:
                    u16[i] = raw ? (ushort)v : (ushort)((v * 65535UL + mask / 2) / mask);
                    break;
                default:
                    f32[i] = (float)(v / (double)mask);
                    break;
            }
        }
    }

    private static readonly ulong[] Expand1 = BuildExpand1();

    private static ulong[] BuildExpand1()
    {
        var table = new ulong[256];
        for (var b = 0; b < 256; b++)
        {
            ulong v = 0;
            for (var k = 0; k < 8; k++)
            {
                if (((b >> (7 - k)) & 1) != 0)
                {
                    v |= 0xFFUL << (8 * k);
                }
            }

            table[b] = v;
        }

        return table;
    }

    private static void Xor(Span<byte> data, int value, int size)
    {
        if (size == 1)
        {
            var i = 0;
            if (Vector128.IsHardwareAccelerated)
            {
                ref var p = ref MemoryMarshal.GetReference(data);
                var x = Vector128.Create((byte)value);
                for (; i + 16 <= data.Length; i += 16)
                {
                    (Vector128.LoadUnsafe(ref p, (nuint)i) ^ x).StoreUnsafe(ref p, (nuint)i);
                }
            }

            for (; i < data.Length; i++)
            {
                data[i] ^= (byte)value;
            }
        }
        else
        {
            var u = MemoryMarshal.Cast<byte, ushort>(data);
            for (var i = 0; i < u.Length; i++)
            {
                u[i] ^= (ushort)value;
            }
        }
    }

    /// <summary>Invert the first sample of every pixel (WhiteIsZero grey), leaving alpha alone.</summary>
    public void InvertFirst(Span<byte> samples, int pixels, int stride)
    {
        switch (_page.SampleType)
        {
            case ComponentType.U8:
                if (stride == 1)
                {
                    TiffBits.Invert(samples[..pixels]);
                }
                else
                {
                    for (var i = 0; i < pixels; i++)
                    {
                        samples[i * stride] = (byte)~samples[i * stride];
                    }
                }

                break;
            case ComponentType.U16:
            {
                var u = MemoryMarshal.Cast<byte, ushort>(samples);
                for (var i = 0; i < pixels; i++)
                {
                    u[i * stride] = (ushort)~u[i * stride];
                }

                break;
            }

            case ComponentType.F16:
            {
                var h = MemoryMarshal.Cast<byte, Half>(samples);
                for (var i = 0; i < pixels; i++)
                {
                    h[i * stride] = (Half)(1f - (float)h[i * stride]);
                }

                break;
            }

            default:
            {
                var f = MemoryMarshal.Cast<byte, float>(samples);
                for (var i = 0; i < pixels; i++)
                {
                    f[i * stride] = 1f - f[i * stride];
                }

                break;
            }
        }
    }

    /// <summary>Convert one row of unpacked samples (all of a pixel's samples, interleaved) to storage.</summary>
    public void Convert(ReadOnlySpan<byte> samples, Span<byte> storage, int pixels)
    {
        if (_color is not null)
        {
            _color.Convert(samples, storage, pixels);
            return;
        }

        // Grey or RGB with samples to drop: keep the colour samples and the alpha sample.
        var size = SampleBytes;
        var samplesPerPixel = _page.Samples;
        var colour = _page.ColorSamples;
        var alpha = _page.AlphaSample;
        var outChannels = _page.Storage.Channels;
        for (var x = 0; x < pixels; x++)
        {
            var from = samples.Slice(x * samplesPerPixel * size, samplesPerPixel * size);
            var to = storage.Slice(x * outChannels * size, outChannels * size);
            from[..(colour * size)].CopyTo(to);
            if (alpha >= 0)
            {
                from.Slice(alpha * size, size).CopyTo(to[(colour * size)..]);
            }
        }
    }

    /// <summary>
    /// Convert row <paramref name="r"/> of a block row of subsampled YCbCr data units (TIFF 6.0
    /// section 21) to RGB. Chroma is replicated over its block.
    /// </summary>
    public void ConvertSubsampledRow(ReadOnlySpan<byte> units, int r, int pixels, Span<byte> target)
    {
        var h = _page.SubsampleH;
        var v = _page.SubsampleV;
        var unit = h * v + 2;
        Span<byte> ycc = stackalloc byte[3];
        for (var x = 0; x < pixels; x++)
        {
            var u = units.Slice(x / h * unit, unit);
            ycc[0] = u[r * h + x % h];
            ycc[1] = u[h * v];
            ycc[2] = u[h * v + 1];
            _color!.Convert(ycc, target.Slice(x * 3, 3), 1);
        }
    }
}
