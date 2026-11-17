using System.Runtime.InteropServices;

namespace Indiko.Imaging.Formats.Tiff;

/// <summary>
/// Photometric conversions to RGB storage: palette, CMYK (InkSet 1), YCbCr (TIFF 6.0 section 21)
/// and the three Lab encodings (section 23 and Adobe technical notes).
/// </summary>
/// <remarks>
/// Lab is converted from the CIE definitions: L*a*b* to XYZ under D50, which all three TIFF Lab
/// encodings use, Bradford-adapted to D65, then the sRGB matrix and transfer function of
/// IEC 61966-2-1.
/// </remarks>
internal sealed class TiffColor
{
    private readonly TiffPage _page;
    private readonly int _samples;
    private readonly int _alpha;
    private readonly int _outChannels;

    // Palette
    private readonly ushort[]? _map;
    private readonly int _entries;
    private readonly bool _map8;

    // YCbCr
    private readonly float[]? _y, _cbToB, _crToR;
    private readonly float _lumaRed, _lumaGreen, _lumaBlue;

    // Lab: value = offset + code * scale, per component
    private readonly float[] _labScale = new float[3];
    private readonly float[] _labOffset = new float[3];
    private readonly bool _labSigned;

    // CMYK through the page's ICC profile, when converting to sRGB on decode.
    private readonly Icc.IccTransform? _cmykProfile;

    public TiffColor(TiffPage page, Icc.IccTransform? cmykProfile = null)
    {
        _page = page;
        _cmykProfile = cmykProfile;
        _samples = page.Samples;
        _alpha = page.AlphaSample;
        _outChannels = page.Storage.Channels;
        switch (page.Photometric)
        {
            case TiffPhotometricValue.Palette:
                _map = page.ColorMap;
                _entries = 1 << page.Bits;
                _map8 = page.Storage.Component == ComponentType.U8;
                break;

            case TiffPhotometricValue.YCbCr:
            {
                var k = page.YCbCrCoefficients;
                _lumaRed = (float)k[0];
                _lumaGreen = (float)k[1];
                _lumaBlue = (float)k[2];
                double[] rb = page.ReferenceBlackWhite ?? [0, 255, 128, 255, 128, 255];
                _y = new float[256];
                _cbToB = new float[256];
                _crToR = new float[256];
                for (var v = 0; v < 256; v++)
                {
                    _y[v] = (float)((v - rb[0]) * 255 / Nonzero(rb[1] - rb[0]));
                    _cbToB[v] = (float)((v - rb[2]) * 127 / Nonzero(rb[3] - rb[2]) * (2 - 2 * k[2]));
                    _crToR[v] = (float)((v - rb[4]) * 127 / Nonzero(rb[5] - rb[4]) * (2 - 2 * k[0]));
                }

                break;
            }

            case TiffPhotometricValue.CieLab or TiffPhotometricValue.IccLab or TiffPhotometricValue.ItuLab:
            {
                var max = (float)((1 << page.Bits) - 1);
                if (page.Photometric == TiffPhotometricValue.ItuLab)
                {
                    // ITU-T T.42 defaults when there is no Decode tag.
                    double[] d = page.DecodeRanges ?? [0, 100, -85, 85, -75, 125];
                    for (var c = 0; c < 3; c++)
                    {
                        _labOffset[c] = (float)d[c * 2];
                        _labScale[c] = (float)((d[c * 2 + 1] - d[c * 2]) / max);
                    }
                }
                else
                {
                    _labScale[0] = 100f / max;
                    var unit = page.Bits == 8 ? 1f : 1f / 256;
                    _labScale[1] = _labScale[2] = unit;
                    _labSigned = page.Photometric == TiffPhotometricValue.CieLab;
                    // ICC Lab stores a and b offset by half the range.
                    _labOffset[1] = _labOffset[2] = _labSigned ? 0 : -128;
                }

                break;
            }
        }
    }

    private static double Nonzero(double v) => v == 0 ? 1 : v;

    public void Convert(ReadOnlySpan<byte> samples, Span<byte> storage, int pixels)
    {
        switch (_page.Photometric)
        {
            case TiffPhotometricValue.Palette:
                Palette(samples, storage, pixels);
                break;
            case TiffPhotometricValue.Separated:
                Cmyk(samples, storage, pixels);
                break;
            case TiffPhotometricValue.YCbCr:
                YCbCr(samples, storage, pixels);
                break;
            default:
                Lab(samples, storage, pixels);
                break;
        }
    }

    private void Palette(ReadOnlySpan<byte> samples, Span<byte> storage, int pixels)
    {
        var map = _map!;
        var n = _entries;
        var wide = _page.Bits > 8;
        var indices16 = MemoryMarshal.Cast<byte, ushort>(samples);
        var out16 = MemoryMarshal.Cast<byte, ushort>(storage);
        var alphaMax = (1 << _page.Bits) - 1;
        for (var x = 0; x < pixels; x++)
        {
            var s = x * _samples;
            var index = (wide ? indices16[s] : samples[s]) & (n - 1);
            var o = x * _outChannels;
            if (_map8)
            {
                storage[o] = (byte)(map[index] / 257);
                storage[o + 1] = (byte)(map[n + index] / 257);
                storage[o + 2] = (byte)(map[2 * n + index] / 257);
                if (_alpha >= 0)
                {
                    var a = wide ? indices16[s + _alpha] : samples[s + _alpha];
                    storage[o + 3] = (byte)((a * 255 + alphaMax / 2) / alphaMax);
                }
            }
            else
            {
                out16[o] = map[index];
                out16[o + 1] = map[n + index];
                out16[o + 2] = map[2 * n + index];
                if (_alpha >= 0)
                {
                    var a = wide ? indices16[s + _alpha] : samples[s + _alpha];
                    out16[o + 3] = (ushort)((a * 65535L + alphaMax / 2) / alphaMax);
                }
            }
        }
    }

    /// <summary>Ink amounts through the page's CMYK profile to sRGB; alpha is copied.</summary>
    private void CmykThroughProfile(ReadOnlySpan<byte> samples, Span<byte> storage, int pixels, Icc.IccTransform profile)
    {
        if (_page.SampleType == ComponentType.U8)
        {
            profile.Transform(samples, _samples, storage, _outChannels, pixels);
            if (_alpha >= 0)
            {
                for (var x = 0; x < pixels; x++)
                {
                    storage[x * _outChannels + 3] = samples[x * _samples + _alpha];
                }
            }

            return;
        }

        var s16 = MemoryMarshal.Cast<byte, ushort>(samples);
        var o16 = MemoryMarshal.Cast<byte, ushort>(storage);
        profile.Transform(s16, _samples, o16, _outChannels, pixels);
        if (_alpha >= 0)
        {
            for (var x = 0; x < pixels; x++)
            {
                o16[x * _outChannels + 3] = s16[x * _samples + _alpha];
            }
        }
    }

    /// <summary>Ink to light, as the JPEG decoder does for plain (not inverted) CMYK: (1 − C)(1 − K).</summary>
    private void Cmyk(ReadOnlySpan<byte> samples, Span<byte> storage, int pixels)
    {
        if (_cmykProfile is { } profile && _page.SampleType is ComponentType.U8 or ComponentType.U16)
        {
            CmykThroughProfile(samples, storage, pixels, profile);
            return;
        }

        switch (_page.SampleType)
        {
            case ComponentType.U8:
                for (var x = 0; x < pixels; x++)
                {
                    var s = samples.Slice(x * _samples, _samples);
                    var o = storage.Slice(x * _outChannels, _outChannels);
                    var k = 255 - s[3];
                    o[0] = (byte)(((255 - s[0]) * k + 127) / 255);
                    o[1] = (byte)(((255 - s[1]) * k + 127) / 255);
                    o[2] = (byte)(((255 - s[2]) * k + 127) / 255);
                    if (_alpha >= 0)
                    {
                        o[3] = s[_alpha];
                    }
                }

                break;
            case ComponentType.U16:
            {
                var s16 = MemoryMarshal.Cast<byte, ushort>(samples);
                var o16 = MemoryMarshal.Cast<byte, ushort>(storage);
                for (var x = 0; x < pixels; x++)
                {
                    var s = x * _samples;
                    var o = x * _outChannels;
                    var k = 65535L - s16[s + 3];
                    o16[o] = (ushort)(((65535 - s16[s]) * k + 32767) / 65535);
                    o16[o + 1] = (ushort)(((65535 - s16[s + 1]) * k + 32767) / 65535);
                    o16[o + 2] = (ushort)(((65535 - s16[s + 2]) * k + 32767) / 65535);
                    if (_alpha >= 0)
                    {
                        o16[o + 3] = s16[s + _alpha];
                    }
                }

                break;
            }

            case ComponentType.F16:
            {
                var s16 = MemoryMarshal.Cast<byte, Half>(samples);
                var o16 = MemoryMarshal.Cast<byte, Half>(storage);
                for (var x = 0; x < pixels; x++)
                {
                    var s = x * _samples;
                    var o = x * _outChannels;
                    var k = 1 - (float)s16[s + 3];
                    o16[o] = (Half)((1 - (float)s16[s]) * k);
                    o16[o + 1] = (Half)((1 - (float)s16[s + 1]) * k);
                    o16[o + 2] = (Half)((1 - (float)s16[s + 2]) * k);
                    if (_alpha >= 0)
                    {
                        o16[o + 3] = s16[s + _alpha];
                    }
                }

                break;
            }

            default:
            {
                var s32 = MemoryMarshal.Cast<byte, float>(samples);
                var o32 = MemoryMarshal.Cast<byte, float>(storage);
                for (var x = 0; x < pixels; x++)
                {
                    var s = x * _samples;
                    var o = x * _outChannels;
                    var k = 1 - s32[s + 3];
                    o32[o] = (1 - s32[s]) * k;
                    o32[o + 1] = (1 - s32[s + 1]) * k;
                    o32[o + 2] = (1 - s32[s + 2]) * k;
                    if (_alpha >= 0)
                    {
                        o32[o + 3] = s32[s + _alpha];
                    }
                }

                break;
            }
        }
    }

    private void YCbCr(ReadOnlySpan<byte> samples, Span<byte> storage, int pixels)
    {
        var yt = _y!;
        var bt = _cbToB!;
        var rt = _crToR!;
        var stride = _page.Subsampled ? 3 : _samples;
        for (var x = 0; x < pixels; x++)
        {
            var s = x * stride;
            var y = yt[samples[s]];
            var r = y + rt[samples[s + 2]];
            var b = y + bt[samples[s + 1]];
            var g = (y - _lumaBlue * b - _lumaRed * r) / _lumaGreen;
            storage[x * 3] = Clamp8(r);
            storage[x * 3 + 1] = Clamp8(g);
            storage[x * 3 + 2] = Clamp8(b);
        }
    }

    private static byte Clamp8(float v) => (byte)(v <= 0 ? 0 : v >= 255 ? 255 : (int)(v + 0.5f));

    private void Lab(ReadOnlySpan<byte> samples, Span<byte> storage, int pixels)
    {
        var wide = _page.Bits == 16;
        var s16 = MemoryMarshal.Cast<byte, ushort>(samples);
        var o16 = MemoryMarshal.Cast<byte, ushort>(storage);
        var color = _page.ColorSamples == 3;
        for (var x = 0; x < pixels; x++)
        {
            var s = x * _samples;
            float L, a = 0, b = 0;
            if (wide)
            {
                L = _labOffset[0] + s16[s] * _labScale[0];
                if (color)
                {
                    a = _labOffset[1] + (_labSigned ? (short)s16[s + 1] : s16[s + 1]) * _labScale[1];
                    b = _labOffset[2] + (_labSigned ? (short)s16[s + 2] : s16[s + 2]) * _labScale[2];
                }
            }
            else
            {
                L = _labOffset[0] + samples[s] * _labScale[0];
                if (color)
                {
                    a = _labOffset[1] + (_labSigned ? (sbyte)samples[s + 1] : samples[s + 1]) * _labScale[1];
                    b = _labOffset[2] + (_labSigned ? (sbyte)samples[s + 2] : samples[s + 2]) * _labScale[2];
                }
            }

            var o = x * _outChannels;
            if (color)
            {
                var (r, g, bl) = LabToSrgb(L, a, b);
                if (wide)
                {
                    o16[o] = Clamp16(r);
                    o16[o + 1] = Clamp16(g);
                    o16[o + 2] = Clamp16(bl);
                }
                else
                {
                    storage[o] = Clamp8(r * 255);
                    storage[o + 1] = Clamp8(g * 255);
                    storage[o + 2] = Clamp8(bl * 255);
                }
            }
            else
            {
                var grey = Encode(LabFInverse((L + 16) / 116));
                if (wide)
                {
                    o16[o] = Clamp16(grey);
                }
                else
                {
                    storage[o] = Clamp8(grey * 255);
                }
            }

            if (_alpha >= 0)
            {
                var c = _page.Storage.Channels - 1;
                if (wide)
                {
                    o16[o + c] = s16[s + _alpha];
                }
                else
                {
                    storage[o + c] = samples[s + _alpha];
                }
            }
        }
    }

    private static ushort Clamp16(float v) => (ushort)(v <= 0 ? 0 : v >= 1 ? 65535 : (int)(v * 65535 + 0.5f));

    /// <summary>CIE L*a*b* (D50) to sRGB, 0..1, unclamped.</summary>
    internal static (float R, float G, float B) LabToSrgb(float l, float a, float b)
    {
        var fy = (l + 16) / 116;
        var fx = fy + a / 500;
        var fz = fy - b / 200;
        var x = 0.96422f * LabFInverse(fx);
        var y = LabFInverse(fy);
        var z = 0.82521f * LabFInverse(fz);

        // XYZ (D50) to linear sRGB: the Bradford adaptation to D65 folded into the sRGB matrix.
        var r = 3.1338561f * x - 1.6168667f * y - 0.4906146f * z;
        var g = -0.9787684f * x + 1.9161415f * y + 0.0334540f * z;
        var bl = 0.0719453f * x - 0.2289914f * y + 1.4052427f * z;
        return (Encode(r), Encode(g), Encode(bl));
    }

    private static float LabFInverse(float t)
    {
        const float Delta = 6f / 29;
        return t > Delta ? t * t * t : 3 * Delta * Delta * (t - 4f / 29);
    }

    /// <summary>The sRGB transfer function.</summary>
    private static float Encode(float linear) =>
        linear <= 0.0031308f ? 12.92f * linear : 1.055f * MathF.Pow(linear, 1 / 2.4f) - 0.055f;
}
