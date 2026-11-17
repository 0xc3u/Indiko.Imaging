using System.Runtime.CompilerServices;

namespace Indiko.Imaging.ColorSpaces;

/// <summary>The codec of each colour type, chosen once per type.</summary>
internal static class Codecs<T>
{
    public static readonly Codec<T>? Value = (Codec<T>?)Create();

    private static object? Create()
    {
        if (typeof(T) == typeof(Rgb))
        {
            return new RgbCodec();
        }

        if (typeof(T) == typeof(Rgb8))
        {
            return new Rgb8Codec();
        }

        if (typeof(T) == typeof(Rgba8))
        {
            return new Rgba8Codec();
        }

        if (typeof(T) == typeof(CieXyz))
        {
            return new XyzCodec();
        }

        if (typeof(T) == typeof(CieXyy))
        {
            return new XyyCodec();
        }

        if (typeof(T) == typeof(CieLab))
        {
            return new LabCodec();
        }

        if (typeof(T) == typeof(CieLch))
        {
            return new LchCodec();
        }

        if (typeof(T) == typeof(CieLuv))
        {
            return new LuvCodec();
        }

        if (typeof(T) == typeof(CieLchuv))
        {
            return new LchuvCodec();
        }

        if (typeof(T) == typeof(HunterLab))
        {
            return new HunterLabCodec();
        }

        if (typeof(T) == typeof(Lms))
        {
            return new LmsCodec();
        }

        if (typeof(T) == typeof(Hsl))
        {
            return new HslCodec();
        }

        if (typeof(T) == typeof(Hsv))
        {
            return new HsvCodec();
        }

        if (typeof(T) == typeof(Cmyk))
        {
            return new CmykCodec();
        }

        if (typeof(T) == typeof(YCbCr))
        {
            return new YCbCrCodec();
        }

        if (typeof(T) == typeof(Ycck))
        {
            return new YcckCodec();
        }

        if (typeof(T) == typeof(Luma))
        {
            return new LumaCodec();
        }

        return null;
    }
}

/// <summary>Helpers shared by the codecs.</summary>
internal static class CodecMath
{
    public const float DegreesPerRadian = 180f / MathF.PI;
    public const float RadiansPerDegree = MathF.PI / 180f;

    /// <summary>The white of a Lab-family value; a zero white means D65.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static CieXyz White(CieXyz w) => w.Y > 0 ? w : Illuminants.D65;

    /// <summary>An angle in degrees in [0, 360).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Hue(float y, float x)
    {
        var h = MathF.Atan2(y, x) * DegreesPerRadian;
        return h < 0 ? h + 360 : h >= 360 ? h - 360 : h;
    }
}

// ---------------------------------------------------------------- RGB family

internal abstract class DeviceCodec<T> : Codec<T>
{
    public override Hub SourceHub(in T value, ColorSpaceConverter converter) => Hub.Rgb(converter.WorkingSpace);

    public override Hub TargetHub(ColorSpaceConverter converter) => Hub.Rgb(converter.WorkingSpace);
}

internal sealed class RgbCodec : Codec<Rgb>
{
    public override bool PerValueHub => true;

    public override bool SameHub(in Rgb a, in Rgb b) => ReferenceEquals(a.WorkingSpace, b.WorkingSpace);

    public override Hub SourceHub(in Rgb value, ColorSpaceConverter converter) => Hub.Rgb(value.WorkingSpace);

    public override Hub TargetHub(ColorSpaceConverter converter) => Hub.Rgb(converter.WorkingSpace);

    public override void Decode(ReadOnlySpan<Rgb> source, Span<float> x, Span<float> y, Span<float> z, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        for (var i = 0; i < source.Length; i++)
        {
            ref readonly var c = ref source[i];
            x[i] = c.R;
            y[i] = c.G;
            z[i] = c.B;
        }
    }

    public override void Encode(Span<float> x, Span<float> y, Span<float> z, Span<Rgb> destination, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        var space = hub.Space ?? RgbWorkingSpace.Srgb;
        for (var i = 0; i < x.Length; i++)
        {
            destination[i] = new Rgb(x[i], y[i], z[i], space);
        }
    }
}

internal sealed class Rgb8Codec : DeviceCodec<Rgb8>
{
    public override bool FusesTransfer => true;

    public override void Decode(ReadOnlySpan<Rgb8> source, Span<float> x, Span<float> y, Span<float> z, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        if (linear)
        {
            var table = hub.Space!.Companding.ByteToLinear;
            for (var i = 0; i < source.Length; i++)
            {
                var c = source[i];
                x[i] = table[c.R];
                y[i] = table[c.G];
                z[i] = table[c.B];
            }

            return;
        }

        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            x[i] = c.R * (1f / 255f);
            y[i] = c.G * (1f / 255f);
            z[i] = c.B * (1f / 255f);
        }
    }

    [SkipLocalsInit]
    public override void Encode(Span<float> x, Span<float> y, Span<float> z, Span<Rgb8> destination, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        if (linear)
        {
            var n = x.Length;
            Span<byte> codes = stackalloc byte[n * 3];
            Companding.LinearToBytes(LabCodec.Contiguous(x, z), codes, hub.Space!.Companding.ByteTables);
            for (var i = 0; i < n; i++)
            {
                destination[i] = new Rgb8(codes[i], codes[n + i], codes[2 * n + i]);
            }

            return;
        }

        for (var i = 0; i < x.Length; i++)
        {
            destination[i] = new Rgb8(ToByte(x[i]), ToByte(y[i]), ToByte(z[i]));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static byte ToByte(float v) => v > 0 ? v < 1 ? (byte)(v * 255f + 0.5f) : (byte)255 : (byte)0;
}

internal sealed class Rgba8Codec : DeviceCodec<Rgba8>
{
    public override bool FusesTransfer => true;

    public override void Decode(ReadOnlySpan<Rgba8> source, Span<float> x, Span<float> y, Span<float> z, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        var table = linear ? hub.Space!.Companding.ByteToLinear : null;
        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            if (table is not null)
            {
                x[i] = table[c.R];
                y[i] = table[c.G];
                z[i] = table[c.B];
            }
            else
            {
                x[i] = c.R * (1f / 255f);
                y[i] = c.G * (1f / 255f);
                z[i] = c.B * (1f / 255f);
            }
        }
    }

    [SkipLocalsInit]
    public override void Encode(Span<float> x, Span<float> y, Span<float> z, Span<Rgba8> destination, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        if (linear)
        {
            var n = x.Length;
            Span<byte> codes = stackalloc byte[n * 3];
            Companding.LinearToBytes(LabCodec.Contiguous(x, z), codes, hub.Space!.Companding.ByteTables);
            for (var i = 0; i < n; i++)
            {
                destination[i] = new Rgba8(codes[i], codes[n + i], codes[2 * n + i], 255);
            }

            return;
        }

        for (var i = 0; i < x.Length; i++)
        {
            destination[i] = new Rgba8(Rgb8Codec.ToByte(x[i]), Rgb8Codec.ToByte(y[i]), Rgb8Codec.ToByte(z[i]), 255);
        }
    }
}

internal sealed class HslCodec : DeviceCodec<Hsl>
{
    public override void Decode(ReadOnlySpan<Hsl> source, Span<float> x, Span<float> y, Span<float> z, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            var chroma = (1 - MathF.Abs(2 * c.L - 1)) * c.S;
            var m = c.L - chroma / 2;
            (x[i], y[i], z[i]) = HueToRgb(c.H, chroma, m);
        }
    }

    public override void Encode(Span<float> x, Span<float> y, Span<float> z, Span<Hsl> destination, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        for (var i = 0; i < x.Length; i++)
        {
            float r = x[i], g = y[i], b = z[i];
            var max = MathF.Max(r, MathF.Max(g, b));
            var min = MathF.Min(r, MathF.Min(g, b));
            var chroma = max - min;
            var l = (max + min) / 2;
            var d = 1 - MathF.Abs(2 * l - 1);
            var s = chroma == 0 || d <= 0 ? 0 : chroma / d;
            destination[i] = new Hsl(RgbToHue(r, g, b, max, chroma), s, l);
        }
    }

    /// <summary>The hue of an RGB colour in degrees, 0 for greys.</summary>
    internal static float RgbToHue(float r, float g, float b, float max, float chroma)
    {
        if (chroma == 0)
        {
            return 0;
        }

        float h;
        if (max == r)
        {
            h = (g - b) / chroma;
            if (h < 0)
            {
                h += 6;
            }
        }
        else if (max == g)
        {
            h = (b - r) / chroma + 2;
        }
        else
        {
            h = (r - g) / chroma + 4;
        }

        h *= 60;
        return h >= 360 ? h - 360 : h;
    }

    /// <summary>RGB from hue, chroma and the amount <paramref name="m"/> added to every channel.</summary>
    internal static (float R, float G, float B) HueToRgb(float hue, float chroma, float m)
    {
        var h = hue % 360;
        if (h < 0)
        {
            h += 360;
        }

        h /= 60;
        var x = chroma * (1 - MathF.Abs(h % 2 - 1));
        var (r, g, b) = (int)h switch
        {
            0 => (chroma, x, 0f),
            1 => (x, chroma, 0f),
            2 => (0f, chroma, x),
            3 => (0f, x, chroma),
            4 => (x, 0f, chroma),
            _ => (chroma, 0f, x),
        };
        return (r + m, g + m, b + m);
    }
}

internal sealed class HsvCodec : DeviceCodec<Hsv>
{
    public override void Decode(ReadOnlySpan<Hsv> source, Span<float> x, Span<float> y, Span<float> z, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            var chroma = c.V * c.S;
            (x[i], y[i], z[i]) = HslCodec.HueToRgb(c.H, chroma, c.V - chroma);
        }
    }

    public override void Encode(Span<float> x, Span<float> y, Span<float> z, Span<Hsv> destination, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        for (var i = 0; i < x.Length; i++)
        {
            float r = x[i], g = y[i], b = z[i];
            var max = MathF.Max(r, MathF.Max(g, b));
            var chroma = max - MathF.Min(r, MathF.Min(g, b));
            var s = max == 0 ? 0 : chroma / max;
            destination[i] = new Hsv(HslCodec.RgbToHue(r, g, b, max, chroma), s, max);
        }
    }
}

internal sealed class CmykCodec : DeviceCodec<Cmyk>
{
    public override void Decode(ReadOnlySpan<Cmyk> source, Span<float> x, Span<float> y, Span<float> z, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            var k = 1 - c.K;
            x[i] = (1 - c.C) * k;
            y[i] = (1 - c.M) * k;
            z[i] = (1 - c.Y) * k;
        }
    }

    public override void Encode(Span<float> x, Span<float> y, Span<float> z, Span<Cmyk> destination, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        for (var i = 0; i < x.Length; i++)
        {
            destination[i] = FromRgb(x[i], y[i], z[i]);
        }
    }

    internal static Cmyk FromRgb(float r, float g, float b)
    {
        var max = MathF.Max(r, MathF.Max(g, b));
        var k = 1 - max;
        if (max <= 0)
        {
            return new Cmyk(0, 0, 0, 1);
        }

        var inv = 1 / max;
        return new Cmyk(1 - r * inv, 1 - g * inv, 1 - b * inv, k);
    }
}

/// <summary>Y′CbCr arithmetic for a converter's matrix and range.</summary>
internal readonly struct YccMath
{
    private readonly float _kr, _kg, _kb, _yScale, _yOffset, _cScale, _cbScale, _crScale;

    public YccMath(ColorSpaceConverter converter)
    {
        var m = converter.YCbCrMatrix;
        _kr = (float)m.Kr;
        _kb = (float)m.Kb;
        _kg = (float)m.Kg;
        var limited = converter.YCbCrRange == YCbCrRange.Limited;
        _yScale = limited ? 219f : 255f;
        _yOffset = limited ? 16f : 0f;
        _cScale = limited ? 224f : 255f;
        _cbScale = (float)(1 / (2 * (1 - m.Kb)));
        _crScale = (float)(1 / (2 * (1 - m.Kr)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public (float Y, float Cb, float Cr) Forward(float r, float g, float b)
    {
        var luma = _kr * r + _kg * g + _kb * b;
        return (_yOffset + _yScale * luma, 128f + _cScale * _cbScale * (b - luma), 128f + _cScale * _crScale * (r - luma));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public (float R, float G, float B) Inverse(float y, float cb, float cr)
    {
        var luma = (y - _yOffset) / _yScale;
        var pb = (cb - 128f) / (_cScale * _cbScale);
        var pr = (cr - 128f) / (_cScale * _crScale);
        var r = luma + pr;
        var b = luma + pb;
        return (r, (luma - _kr * r - _kb * b) / _kg, b);
    }
}

internal sealed class YCbCrCodec : DeviceCodec<YCbCr>
{
    public override void Decode(ReadOnlySpan<YCbCr> source, Span<float> x, Span<float> y, Span<float> z, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        var m = new YccMath(converter);
        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            (x[i], y[i], z[i]) = m.Inverse(c.Y, c.Cb, c.Cr);
        }
    }

    public override void Encode(Span<float> x, Span<float> y, Span<float> z, Span<YCbCr> destination, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        var m = new YccMath(converter);
        for (var i = 0; i < x.Length; i++)
        {
            var (l, cb, cr) = m.Forward(x[i], y[i], z[i]);
            destination[i] = new YCbCr(l, cb, cr);
        }
    }
}

internal sealed class YcckCodec : DeviceCodec<Ycck>
{
    public override void Decode(ReadOnlySpan<Ycck> source, Span<float> x, Span<float> y, Span<float> z, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        var m = new YccMath(converter);
        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            var (r, g, b) = m.Inverse(c.Y, c.Cb, c.Cr);
            var k = 1 - c.K * (1f / 255f);
            x[i] = r * k;
            y[i] = g * k;
            z[i] = b * k;
        }
    }

    public override void Encode(Span<float> x, Span<float> y, Span<float> z, Span<Ycck> destination, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        var m = new YccMath(converter);
        for (var i = 0; i < x.Length; i++)
        {
            var cmyk = CmykCodec.FromRgb(x[i], y[i], z[i]);
            var (l, cb, cr) = m.Forward(1 - cmyk.C, 1 - cmyk.M, 1 - cmyk.Y);
            destination[i] = new Ycck(l, cb, cr, cmyk.K * 255f);
        }
    }
}

internal sealed class LumaCodec : DeviceCodec<Luma>
{
    public override void Decode(ReadOnlySpan<Luma> source, Span<float> x, Span<float> y, Span<float> z, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        for (var i = 0; i < source.Length; i++)
        {
            x[i] = y[i] = z[i] = source[i].Y;
        }
    }

    public override void Encode(Span<float> x, Span<float> y, Span<float> z, Span<Luma> destination, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        var m = converter.YCbCrMatrix;
        float kr = (float)m.Kr, kg = (float)m.Kg, kb = (float)m.Kb;
        for (var i = 0; i < x.Length; i++)
        {
            destination[i] = new Luma(kr * x[i] + kg * y[i] + kb * z[i]);
        }
    }
}

// ---------------------------------------------------------------- XYZ family

internal sealed class XyzCodec : Codec<CieXyz>
{
    public override Hub SourceHub(in CieXyz value, ColorSpaceConverter converter) => Hub.Xyz(converter.WhitePoint);

    public override Hub TargetHub(ColorSpaceConverter converter) => Hub.Xyz(converter.WhitePoint);

    public override void Decode(ReadOnlySpan<CieXyz> source, Span<float> x, Span<float> y, Span<float> z, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        for (var i = 0; i < source.Length; i++)
        {
            ref readonly var c = ref source[i];
            x[i] = c.X;
            y[i] = c.Y;
            z[i] = c.Z;
        }
    }

    public override void Encode(Span<float> x, Span<float> y, Span<float> z, Span<CieXyz> destination, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        for (var i = 0; i < x.Length; i++)
        {
            destination[i] = new CieXyz(x[i], y[i], z[i]);
        }
    }
}

internal sealed class XyyCodec : Codec<CieXyy>
{
    public override Hub SourceHub(in CieXyy value, ColorSpaceConverter converter) => Hub.Xyz(converter.WhitePoint);

    public override Hub TargetHub(ColorSpaceConverter converter) => Hub.Xyz(converter.WhitePoint);

    public override void Decode(ReadOnlySpan<CieXyy> source, Span<float> x, Span<float> y, Span<float> z, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            if (c.ChromaticityY == 0)
            {
                x[i] = y[i] = z[i] = 0;
                continue;
            }

            var k = c.Luminance / c.ChromaticityY;
            x[i] = c.ChromaticityX * k;
            y[i] = c.Luminance;
            z[i] = (1 - c.ChromaticityX - c.ChromaticityY) * k;
        }
    }

    public override void Encode(Span<float> x, Span<float> y, Span<float> z, Span<CieXyy> destination, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        // Black has no chromaticity of its own; give it the white's, as is customary.
        var w = hub.White;
        var wSum = w.X + w.Y + w.Z;
        float wx = w.X / wSum, wy = w.Y / wSum;
        for (var i = 0; i < x.Length; i++)
        {
            var sum = x[i] + y[i] + z[i];
            destination[i] = sum == 0 ? new CieXyy(wx, wy, y[i]) : new CieXyy(x[i] / sum, y[i] / sum, y[i]);
        }
    }
}

internal sealed class LmsCodec : Codec<Lms>
{
    public override Hub SourceHub(in Lms value, ColorSpaceConverter converter) => Hub.Cones(converter.WhitePoint, converter.Adaptation);

    public override Hub TargetHub(ColorSpaceConverter converter) => Hub.Cones(converter.WhitePoint, converter.Adaptation);

    public override void Decode(ReadOnlySpan<Lms> source, Span<float> x, Span<float> y, Span<float> z, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        for (var i = 0; i < source.Length; i++)
        {
            ref readonly var c = ref source[i];
            x[i] = c.L;
            y[i] = c.M;
            z[i] = c.S;
        }
    }

    public override void Encode(Span<float> x, Span<float> y, Span<float> z, Span<Lms> destination, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        for (var i = 0; i < x.Length; i++)
        {
            destination[i] = new Lms(x[i], y[i], z[i]);
        }
    }
}

internal sealed class LabCodec : Codec<CieLab>
{
    public override bool PerValueHub => true;

    public override bool SameHub(in CieLab a, in CieLab b) => a.WhitePoint == b.WhitePoint;

    public override Hub SourceHub(in CieLab value, ColorSpaceConverter converter) => Hub.Normalized(CodecMath.White(value.WhitePoint));

    public override Hub TargetHub(ColorSpaceConverter converter) => Hub.Normalized(converter.WhitePoint);

    public override void Decode(ReadOnlySpan<CieLab> source, Span<float> x, Span<float> y, Span<float> z, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        for (var i = 0; i < source.Length; i++)
        {
            ref readonly var c = ref source[i];
            var fy = (c.L + 16f) * (1f / 116f);
            x[i] = fy + c.A * (1f / 500f);
            y[i] = fy;
            z[i] = fy - c.B * (1f / 200f);
        }

        // x, y and z are consecutive slices of one buffer.
        LabMath.FInverse(Contiguous(x, z));
    }

    public override void Encode(Span<float> x, Span<float> y, Span<float> z, Span<CieLab> destination, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        LabMath.F(Contiguous(x, z));
        var white = hub.White;
        for (var i = 0; i < x.Length; i++)
        {
            float fx = x[i], fy = y[i], fz = z[i];
            destination[i] = new CieLab(116f * fy - 16f, 500f * (fx - fy), 200f * (fy - fz), white);
        }
    }

    /// <summary>The span from the start of <paramref name="first"/> to the end of <paramref name="last"/>.</summary>
    internal static Span<float> Contiguous(Span<float> first, Span<float> last)
    {
        var length = (int)(Unsafe.ByteOffset(ref first[0], ref last[0]) / sizeof(float)) + last.Length;
        return System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref first[0], length);
    }
}

internal sealed class LchCodec : Codec<CieLch>
{
    public override bool PerValueHub => true;

    public override bool SameHub(in CieLch a, in CieLch b) => a.WhitePoint == b.WhitePoint;

    public override Hub SourceHub(in CieLch value, ColorSpaceConverter converter) => Hub.Normalized(CodecMath.White(value.WhitePoint));

    public override Hub TargetHub(ColorSpaceConverter converter) => Hub.Normalized(converter.WhitePoint);

    public override void Decode(ReadOnlySpan<CieLch> source, Span<float> x, Span<float> y, Span<float> z, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            var (sin, cos) = MathF.SinCos(c.H * CodecMath.RadiansPerDegree);
            var fy = (c.L + 16f) * (1f / 116f);
            x[i] = fy + c.C * cos * (1f / 500f);
            y[i] = fy;
            z[i] = fy - c.C * sin * (1f / 200f);
        }

        LabMath.FInverse(LabCodec.Contiguous(x, z));
    }

    public override void Encode(Span<float> x, Span<float> y, Span<float> z, Span<CieLch> destination, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        LabMath.F(LabCodec.Contiguous(x, z));
        var white = hub.White;
        for (var i = 0; i < x.Length; i++)
        {
            float fx = x[i], fy = y[i], fz = z[i];
            float a = 500f * (fx - fy), b = 200f * (fy - fz);
            destination[i] = new CieLch(116f * fy - 16f, MathF.Sqrt(a * a + b * b), CodecMath.Hue(b, a), white);
        }
    }
}

/// <summary>CIE 1976 L*u*v* arithmetic relative to one white.</summary>
internal readonly struct LuvMath
{
    private readonly float _un, _vn, _yn;

    public LuvMath(CieXyz white)
    {
        var d = white.X + 15 * white.Y + 3 * white.Z;
        _un = 4 * white.X / d;
        _vn = 9 * white.Y / d;
        _yn = white.Y;
    }

    public (float L, float U, float V) Forward(float x, float y, float z)
    {
        var l = 116f * LabMath.F(y / _yn) - 16f;
        var d = x + 15 * y + 3 * z;
        if (d == 0)
        {
            return (l, 0, 0);
        }

        var up = 4 * x / d;
        var vp = 9 * y / d;
        return (l, 13 * l * (up - _un), 13 * l * (vp - _vn));
    }

    public (float X, float Y, float Z) Inverse(float l, float u, float v)
    {
        if (l <= 0)
        {
            return (0, 0, 0);
        }

        var y = LabMath.FInverse((l + 16f) * (1f / 116f)) * _yn;
        var up = u / (13 * l) + _un;
        var vp = v / (13 * l) + _vn;
        if (vp == 0)
        {
            return (0, y, 0);
        }

        var x = y * 9 * up / (4 * vp);
        var z = y * (12 - 3 * up - 20 * vp) / (4 * vp);
        return (x, y, z);
    }
}

internal sealed class LuvCodec : Codec<CieLuv>
{
    public override bool PerValueHub => true;

    public override bool SameHub(in CieLuv a, in CieLuv b) => a.WhitePoint == b.WhitePoint;

    public override Hub SourceHub(in CieLuv value, ColorSpaceConverter converter) => Hub.Xyz(CodecMath.White(value.WhitePoint));

    public override Hub TargetHub(ColorSpaceConverter converter) => Hub.Xyz(converter.WhitePoint);

    public override void Decode(ReadOnlySpan<CieLuv> source, Span<float> x, Span<float> y, Span<float> z, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        var m = new LuvMath(hub.White);
        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            (x[i], y[i], z[i]) = m.Inverse(c.L, c.U, c.V);
        }
    }

    public override void Encode(Span<float> x, Span<float> y, Span<float> z, Span<CieLuv> destination, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        var m = new LuvMath(hub.White);
        var white = hub.White;
        for (var i = 0; i < x.Length; i++)
        {
            var (l, u, v) = m.Forward(x[i], y[i], z[i]);
            destination[i] = new CieLuv(l, u, v, white);
        }
    }
}

internal sealed class LchuvCodec : Codec<CieLchuv>
{
    public override bool PerValueHub => true;

    public override bool SameHub(in CieLchuv a, in CieLchuv b) => a.WhitePoint == b.WhitePoint;

    public override Hub SourceHub(in CieLchuv value, ColorSpaceConverter converter) => Hub.Xyz(CodecMath.White(value.WhitePoint));

    public override Hub TargetHub(ColorSpaceConverter converter) => Hub.Xyz(converter.WhitePoint);

    public override void Decode(ReadOnlySpan<CieLchuv> source, Span<float> x, Span<float> y, Span<float> z, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        var m = new LuvMath(hub.White);
        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            var (sin, cos) = MathF.SinCos(c.H * CodecMath.RadiansPerDegree);
            (x[i], y[i], z[i]) = m.Inverse(c.L, c.C * cos, c.C * sin);
        }
    }

    public override void Encode(Span<float> x, Span<float> y, Span<float> z, Span<CieLchuv> destination, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        var m = new LuvMath(hub.White);
        var white = hub.White;
        for (var i = 0; i < x.Length; i++)
        {
            var (l, u, v) = m.Forward(x[i], y[i], z[i]);
            destination[i] = new CieLchuv(l, MathF.Sqrt(u * u + v * v), CodecMath.Hue(v, u), white);
        }
    }
}

internal sealed class HunterLabCodec : Codec<HunterLab>
{
    public override bool PerValueHub => true;

    public override bool SameHub(in HunterLab a, in HunterLab b) => a.WhitePoint == b.WhitePoint;

    public override Hub SourceHub(in HunterLab value, ColorSpaceConverter converter) => Hub.Xyz(CodecMath.White(value.WhitePoint));

    public override Hub TargetHub(ColorSpaceConverter converter) => Hub.Xyz(converter.WhitePoint);

    private static (float Ka, float Kb) Coefficients(CieXyz w)
    {
        // Ka and Kb are defined on the 0..100 tristimulus scale.
        var scale = 100f / w.Y;
        return (175f / 198.04f * (w.X + w.Y) * scale, 70f / 218.11f * (w.Y + w.Z) * scale);
    }

    public override void Decode(ReadOnlySpan<HunterLab> source, Span<float> x, Span<float> y, Span<float> z, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        var w = hub.White;
        var (ka, kb) = Coefficients(w);
        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            var root = c.L / 100f;
            var yr = root * root;
            y[i] = yr * w.Y;
            x[i] = (c.A / ka * root + yr) * w.X;
            z[i] = (yr - c.B / kb * root) * w.Z;
        }
    }

    public override void Encode(Span<float> x, Span<float> y, Span<float> z, Span<HunterLab> destination, in Hub hub, ColorSpaceConverter converter, bool linear)
    {
        var w = hub.White;
        var (ka, kb) = Coefficients(w);
        for (var i = 0; i < x.Length; i++)
        {
            var yr = y[i] / w.Y;
            var root = MathF.Sqrt(MathF.Max(yr, 0));
            if (root == 0)
            {
                destination[i] = new HunterLab(0, 0, 0, w);
                continue;
            }

            destination[i] = new HunterLab(100f * root, ka * (x[i] / w.X - yr) / root, kb * (yr - z[i] / w.Z) / root, w);
        }
    }
}
