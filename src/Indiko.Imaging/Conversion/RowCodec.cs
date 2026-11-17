using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Indiko.Imaging.Conversion;

/// <summary>
/// Reads one pixel layout into float RGBA and writes float RGBA back into it. The general path
/// of every conversion; <see cref="FastPaths"/> short-cuts the frequent pairs.
/// </summary>
/// <remarks>
/// Float RGBA here is nominally 0..1, interleaved, and in the layout's own alpha mode: a
/// premultiplied layout reads as premultiplied floats. <see cref="PixelConverter"/> converts
/// between alpha modes.
/// </remarks>
internal abstract class RowCodec
{
    protected RowCodec(int bytesPerPixel, bool hasAlpha, bool premultiplied)
    {
        BytesPerPixel = bytesPerPixel;
        HasAlpha = hasAlpha;
        Premultiplied = premultiplied;
    }

    public int BytesPerPixel { get; }

    public bool HasAlpha { get; }

    public bool Premultiplied { get; }

    /// <summary>Whether the layout carries colour, so grey must be derived when writing it from colour.</summary>
    public virtual bool IsGray => false;

    public abstract void ToRgbaF(ReadOnlySpan<byte> source, Span<float> rgba, int count);

    public abstract void FromRgbaF(ReadOnlySpan<float> rgba, Span<byte> destination, int count);

    /// <summary>Grey from colour: BT.709 luma on the encoded values.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected static float Luma(float r, float g, float b) => 0.2126f * r + 0.7152f * g + 0.0722f * b;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected static float Clamp01(float v) => v < 0 ? 0 : v > 1 ? 1 : v;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected static byte ToU8(float v) => (byte)(Clamp01(v) * 255f + 0.5f);

    // In double: the product of a float and 65535 is exact there, so this rounds correctly. In
    // float the product is rounded first, and values just below a half step round up.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected static ushort ToU16(float v) => (ushort)(Clamp01(v) * 65535.0 + 0.5);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected static uint ToBits(float v, int max) => (uint)(Clamp01(v) * max + 0.5f);
}

/// <summary>A <see cref="PixelFormat"/> storage.</summary>
internal sealed class StorageCodec : RowCodec
{
    private readonly ColorModel _model;
    private readonly ComponentType _component;
    private readonly int _channels;

    public StorageCodec(PixelFormat format)
        : base(format.BytesPerPixel, format.HasAlpha, format.Premultiplied)
    {
        Format = format;
        _model = format.Model;
        _component = format.Component;
        _channels = format.Channels;
    }

    public PixelFormat Format { get; }

    public override bool IsGray => _model is ColorModel.Gray or ColorModel.GrayAlpha;

    public override void ToRgbaF(ReadOnlySpan<byte> source, Span<float> rgba, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var s = i * _channels;
            var d = i * 4;
            switch (_model)
            {
                case ColorModel.Alpha:
                    rgba[d] = rgba[d + 1] = rgba[d + 2] = 0;
                    rgba[d + 3] = Read(source, s);
                    break;
                case ColorModel.Gray:
                    rgba[d] = rgba[d + 1] = rgba[d + 2] = Read(source, s);
                    rgba[d + 3] = 1;
                    break;
                case ColorModel.GrayAlpha:
                    rgba[d] = rgba[d + 1] = rgba[d + 2] = Read(source, s);
                    rgba[d + 3] = Read(source, s + 1);
                    break;
                case ColorModel.Rgb:
                    rgba[d] = Read(source, s);
                    rgba[d + 1] = Read(source, s + 1);
                    rgba[d + 2] = Read(source, s + 2);
                    rgba[d + 3] = 1;
                    break;
                default:
                    rgba[d] = Read(source, s);
                    rgba[d + 1] = Read(source, s + 1);
                    rgba[d + 2] = Read(source, s + 2);
                    rgba[d + 3] = Read(source, s + 3);
                    break;
            }
        }
    }

    public override void FromRgbaF(ReadOnlySpan<float> rgba, Span<byte> destination, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var s = i * 4;
            var d = i * _channels;
            switch (_model)
            {
                case ColorModel.Alpha:
                    Write(destination, d, rgba[s + 3]);
                    break;
                case ColorModel.Gray:
                    Write(destination, d, Luma(rgba[s], rgba[s + 1], rgba[s + 2]));
                    break;
                case ColorModel.GrayAlpha:
                    Write(destination, d, Luma(rgba[s], rgba[s + 1], rgba[s + 2]));
                    Write(destination, d + 1, rgba[s + 3]);
                    break;
                case ColorModel.Rgb:
                    Write(destination, d, rgba[s]);
                    Write(destination, d + 1, rgba[s + 1]);
                    Write(destination, d + 2, rgba[s + 2]);
                    break;
                default:
                    Write(destination, d, rgba[s]);
                    Write(destination, d + 1, rgba[s + 1]);
                    Write(destination, d + 2, rgba[s + 2]);
                    Write(destination, d + 3, rgba[s + 3]);
                    break;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float Read(ReadOnlySpan<byte> source, int index) => _component switch
    {
        ComponentType.U8 => source[index] * (1f / 255f),
        ComponentType.U16 => MemoryMarshal.Cast<byte, ushort>(source)[index] * (1f / 65535f),
        ComponentType.F16 => (float)MemoryMarshal.Cast<byte, Half>(source)[index],
        _ => MemoryMarshal.Cast<byte, float>(source)[index],
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Write(Span<byte> destination, int index, float value)
    {
        switch (_component)
        {
            case ComponentType.U8:
                destination[index] = ToU8(value);
                break;
            case ComponentType.U16:
                MemoryMarshal.Cast<byte, ushort>(destination)[index] = ToU16(value);
                break;
            case ComponentType.F16:
                MemoryMarshal.Cast<byte, Half>(destination)[index] = (Half)value;
                break;
            default:
                MemoryMarshal.Cast<byte, float>(destination)[index] = value;
                break;
        }
    }
}

/// <summary>8-bit layouts with three or four channels in some order.</summary>
internal sealed class Swizzle8Codec : RowCodec
{
    // For each byte of a pixel in memory, which RGBA channel it holds.
    private readonly int[] _order;

    public Swizzle8Codec(int[] order, bool premultiplied)
        : base(order.Length, order.Length == 4, premultiplied)
    {
        _order = order;
    }

    public IReadOnlyList<int> Order => _order;

    public override void ToRgbaF(ReadOnlySpan<byte> source, Span<float> rgba, int count)
    {
        var n = _order.Length;
        for (var i = 0; i < count; i++)
        {
            var d = i * 4;
            rgba[d + 3] = 1;
            for (var c = 0; c < n; c++)
            {
                rgba[d + _order[c]] = source[i * n + c] * (1f / 255f);
            }
        }
    }

    public override void FromRgbaF(ReadOnlySpan<float> rgba, Span<byte> destination, int count)
    {
        var n = _order.Length;
        for (var i = 0; i < count; i++)
        {
            for (var c = 0; c < n; c++)
            {
                destination[i * n + c] = ToU8(rgba[i * 4 + _order[c]]);
            }
        }
    }
}

/// <summary>Packed 16- and 32-bit layouts.</summary>
internal sealed class PackedCodec : RowCodec
{
    private readonly ExchangeFormat _format;

    public PackedCodec(ExchangeFormat format)
        : base(format == ExchangeFormat.Rgba1010102 ? 4 : 2, format != ExchangeFormat.Bgr565, premultiplied: false)
    {
        _format = format;
    }

    public override void ToRgbaF(ReadOnlySpan<byte> source, Span<float> rgba, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var d = i * 4;
            switch (_format)
            {
                case ExchangeFormat.Bgr565:
                {
                    var w = BinaryPrimitives.ReadUInt16LittleEndian(source[(i * 2)..]);
                    rgba[d] = ((w >> 11) & 31) / 31f;
                    rgba[d + 1] = ((w >> 5) & 63) / 63f;
                    rgba[d + 2] = (w & 31) / 31f;
                    rgba[d + 3] = 1;
                    break;
                }

                case ExchangeFormat.Bgra4444:
                {
                    var w = BinaryPrimitives.ReadUInt16LittleEndian(source[(i * 2)..]);
                    rgba[d] = ((w >> 8) & 15) / 15f;
                    rgba[d + 1] = ((w >> 4) & 15) / 15f;
                    rgba[d + 2] = (w & 15) / 15f;
                    rgba[d + 3] = ((w >> 12) & 15) / 15f;
                    break;
                }

                case ExchangeFormat.Bgra5551:
                {
                    var w = BinaryPrimitives.ReadUInt16LittleEndian(source[(i * 2)..]);
                    rgba[d] = ((w >> 10) & 31) / 31f;
                    rgba[d + 1] = ((w >> 5) & 31) / 31f;
                    rgba[d + 2] = (w & 31) / 31f;
                    rgba[d + 3] = (w >> 15) & 1;
                    break;
                }

                default:
                {
                    var w = BinaryPrimitives.ReadUInt32LittleEndian(source[(i * 4)..]);
                    rgba[d] = (w & 1023) / 1023f;
                    rgba[d + 1] = ((w >> 10) & 1023) / 1023f;
                    rgba[d + 2] = ((w >> 20) & 1023) / 1023f;
                    rgba[d + 3] = (w >> 30) / 3f;
                    break;
                }
            }
        }
    }

    public override void FromRgbaF(ReadOnlySpan<float> rgba, Span<byte> destination, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var s = i * 4;
            float r = rgba[s], g = rgba[s + 1], b = rgba[s + 2], a = rgba[s + 3];
            switch (_format)
            {
                case ExchangeFormat.Bgr565:
                    BinaryPrimitives.WriteUInt16LittleEndian(destination[(i * 2)..],
                        (ushort)((ToBits(r, 31) << 11) | (ToBits(g, 63) << 5) | ToBits(b, 31)));
                    break;
                case ExchangeFormat.Bgra4444:
                    BinaryPrimitives.WriteUInt16LittleEndian(destination[(i * 2)..],
                        (ushort)((ToBits(a, 15) << 12) | (ToBits(r, 15) << 8) | (ToBits(g, 15) << 4) | ToBits(b, 15)));
                    break;
                case ExchangeFormat.Bgra5551:
                    BinaryPrimitives.WriteUInt16LittleEndian(destination[(i * 2)..],
                        (ushort)((ToBits(a, 1) << 15) | (ToBits(r, 31) << 10) | (ToBits(g, 31) << 5) | ToBits(b, 31)));
                    break;
                default:
                    BinaryPrimitives.WriteUInt32LittleEndian(destination[(i * 4)..],
                        (ToBits(a, 3) << 30) | (ToBits(b, 1023) << 20) | (ToBits(g, 1023) << 10) | ToBits(r, 1023));
                    break;
            }
        }
    }
}

/// <summary>Signed, two-channel and single-half layouts.</summary>
internal sealed class VectorCodec : RowCodec
{
    private readonly ExchangeFormat _format;
    private readonly int _channels;

    public VectorCodec(ExchangeFormat format)
        : base(BytesOf(format), HasAlphaOf(format), premultiplied: false)
    {
        _format = format;
        _channels = format switch
        {
            ExchangeFormat.HalfSingle => 1,
            ExchangeFormat.NormalizedByte4 or ExchangeFormat.NormalizedShort4 or ExchangeFormat.Short4 or ExchangeFormat.SByte4 => 4,
            _ => 2,
        };
    }

    private static int BytesOf(ExchangeFormat format) => format switch
    {
        ExchangeFormat.HalfSingle or ExchangeFormat.NormalizedByte2 or ExchangeFormat.SByte2 => 2,
        ExchangeFormat.NormalizedByte4 or ExchangeFormat.SByte4 or ExchangeFormat.NormalizedShort2 or ExchangeFormat.Short2
            or ExchangeFormat.Rg16 or ExchangeFormat.Half2 => 4,
        _ => 8,
    };

    private static bool HasAlphaOf(ExchangeFormat format) =>
        format is ExchangeFormat.NormalizedByte4 or ExchangeFormat.NormalizedShort4 or ExchangeFormat.Short4 or ExchangeFormat.SByte4;

    public override void ToRgbaF(ReadOnlySpan<byte> source, Span<float> rgba, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var d = i * 4;
            rgba[d] = 0;
            rgba[d + 1] = 0;
            rgba[d + 2] = 0;
            rgba[d + 3] = 1;
            for (var c = 0; c < _channels; c++)
            {
                rgba[d + c] = ReadChannel(source, i * _channels + c);
            }
        }
    }

    public override void FromRgbaF(ReadOnlySpan<float> rgba, Span<byte> destination, int count)
    {
        for (var i = 0; i < count; i++)
        {
            for (var c = 0; c < _channels; c++)
            {
                WriteChannel(destination, i * _channels + c, rgba[i * 4 + c]);
            }
        }
    }

    /// <summary>Round half up, as the 8- and 16-bit storages do.</summary>
    private static float RoundHalfUp(float value) => MathF.Floor(value + 0.5f);

    private float ReadChannel(ReadOnlySpan<byte> source, int index) => _format switch
    {
        ExchangeFormat.HalfSingle or ExchangeFormat.Half2 => (float)MemoryMarshal.Cast<byte, Half>(source)[index],
        ExchangeFormat.NormalizedByte2 or ExchangeFormat.NormalizedByte4 =>
            (Math.Max((sbyte)source[index], (sbyte)-127) / 127f + 1) * 0.5f,
        ExchangeFormat.NormalizedShort2 or ExchangeFormat.NormalizedShort4 =>
            (Math.Max(MemoryMarshal.Cast<byte, short>(source)[index], (short)-32767) / 32767f + 1) * 0.5f,
        ExchangeFormat.Short2 or ExchangeFormat.Short4 => (MemoryMarshal.Cast<byte, short>(source)[index] + 32768) / 65535f,
        ExchangeFormat.SByte2 or ExchangeFormat.SByte4 => ((sbyte)source[index] + 128) / 255f,
        _ => MemoryMarshal.Cast<byte, ushort>(source)[index] / 65535f,
    };

    private void WriteChannel(Span<byte> destination, int index, float value)
    {
        switch (_format)
        {
            case ExchangeFormat.HalfSingle or ExchangeFormat.Half2:
                MemoryMarshal.Cast<byte, Half>(destination)[index] = (Half)value;
                break;
            case ExchangeFormat.NormalizedByte2 or ExchangeFormat.NormalizedByte4:
                destination[index] = (byte)(sbyte)RoundHalfUp(Clamp01(value) * 254f - 127f);
                break;
            case ExchangeFormat.NormalizedShort2 or ExchangeFormat.NormalizedShort4:
                MemoryMarshal.Cast<byte, short>(destination)[index] = (short)RoundHalfUp(Clamp01(value) * 65534f - 32767f);
                break;
            case ExchangeFormat.Short2 or ExchangeFormat.Short4:
                MemoryMarshal.Cast<byte, short>(destination)[index] = (short)(RoundHalfUp(Clamp01(value) * 65535f) - 32768);
                break;
            case ExchangeFormat.SByte2 or ExchangeFormat.SByte4:
                destination[index] = (byte)(sbyte)(RoundHalfUp(Clamp01(value) * 255f) - 128);
                break;
            default:
                MemoryMarshal.Cast<byte, ushort>(destination)[index] = ToU16(value);
                break;
        }
    }
}
