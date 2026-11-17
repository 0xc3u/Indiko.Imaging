using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Indiko.Imaging.Conversion;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Formats.Webp.Lossy;

internal sealed partial class Vp8Decoder
{
    // ITU-R BT.601 with limited-range luma and chroma, in 14-bit fixed point:
    // R = 255/219 (Y - 16) + 1.402 * 255/224 (V - 128), and so on.
    private const int KY = 19077;
    private const int KVR = 26149;
    private const int KUG = 6419;
    private const int KVG = 13320;
    private const int KUB = 33050;

    /// <summary>Per-row work buffers of the colour conversion, used by one thread at a time.</summary>
    private sealed class ConvertBuffers
    {
        public ConvertBuffers(int width)
        {
            var padded = (width + 31) & ~15;
            var chroma = ((width + 1) >> 1) + 16;
            BlendU = new short[chroma + 2];
            BlendV = new short[chroma + 2];
            U = new short[padded + 16];
            V = new short[padded + 16];
            Rgba = new byte[padded * 4];
            Alpha = new byte[padded];
        }

        /// <summary>3 × nearer chroma row + farther one, with a repeated sample at each end.</summary>
        public readonly short[] BlendU;
        public readonly short[] BlendV;

        /// <summary>Chroma at full resolution.</summary>
        public readonly short[] U;
        public readonly short[] V;
        public readonly byte[] Rgba;
        public readonly byte[] Alpha;
    }

    private ConvertBuffers? _convert;

    /// <summary>
    /// Turn the luma lines of one macroblock row into RGB. Chroma is upsampled bilinearly: each
    /// output pixel weighs the four nearest chroma samples 9:3:3:1, the samples sitting between
    /// pairs of luma pixels; at the picture's edges the nearest samples repeat.
    /// </summary>
    private void ConvertRow(Planes planes, int mbRow, PixelBuffer destination, byte[]? alpha)
    {
        var buffers = _convert ??= new ConvertBuffers(_width);
        var y1 = Math.Min(_height, mbRow * 16 + 16);
        for (var y = mbRow * 16; y < y1; y++)
        {
            ConvertLine(planes, y, destination, alpha, buffers);
        }
    }

    private unsafe void ConvertLine(Planes planes, int y, PixelBuffer destination, byte[]? alpha, ConvertBuffers buffers)
    {
        var width = _width;
        var chromaWidth = (width + 1) >> 1;
        var chromaHeight = (_height + 1) >> 1;
        var near = y >> 1;
        var far = (y & 1) == 0 ? Math.Max(0, near - 1) : Math.Min(chromaHeight - 1, near + 1);
        var simd = Sse41.IsSupported;
        fixed (byte* uPlane = planes.U, vPlane = planes.V, yPlane = planes.Y, rgba = buffers.Rgba)
        fixed (short* tu = buffers.BlendU, tv = buffers.BlendV, u = buffers.U, v = buffers.V)
        {
            var stride = planes.UvStride;
            Blend(uPlane + near * stride, uPlane + far * stride, tu + 1, chromaWidth, simd);
            Blend(vPlane + near * stride, vPlane + far * stride, tv + 1, chromaWidth, simd);
            tu[0] = tu[1];
            tv[0] = tv[1];
            tu[chromaWidth + 1] = tu[chromaWidth];
            tv[chromaWidth + 1] = tv[chromaWidth];
            Upsample(tu, u, chromaWidth, simd);
            Upsample(tv, v, chromaWidth, simd);

            var luma = yPlane + y * planes.YStride;
            byte* a = null;
            if (alpha is not null && destination.Format.BytesPerPixel == 4)
            {
                alpha.AsSpan(y * width, width).CopyTo(buffers.Alpha);
                fixed (byte* ap = buffers.Alpha)
                {
                    a = ap;
                    ToRgba(luma, u, v, a, rgba, width, simd);
                }
            }
            else
            {
                ToRgba(luma, u, v, null, rgba, width, simd);
            }
        }

        var row = buffers.Rgba.AsSpan(0, width * 4);
        var output = destination.GetRow(y);
        if (destination.Format.BytesPerPixel == 4)
        {
            row.CopyTo(output);
        }
        else
        {
            FastPaths.Rgba8ToRgb8(row, output, width);
        }
    }

    /// <summary>t[i] = 3 near[i] + far[i]: the vertical half of the bilinear weights.</summary>
    private static unsafe void Blend(byte* near, byte* far, short* t, int count, bool simd)
    {
        var i = 0;
        if (simd)
        {
            for (; i + 8 <= count; i += 8)
            {
                var n = Sse41.ConvertToVector128Int16(near + i);
                var f = Sse41.ConvertToVector128Int16(far + i);
                Sse2.Store(t + i, Sse2.Add(Sse2.Add(Sse2.Add(n, n), n), f));
            }
        }

        for (; i < count; i++)
        {
            t[i] = (short)(3 * near[i] + far[i]);
        }
    }

    /// <summary>Full-resolution chroma from the blended row: pixel 2i weighs t[i] 3:1 with t[i-1], pixel 2i+1 with t[i+1].</summary>
    private static unsafe void Upsample(short* t, short* output, int chromaWidth, bool simd)
    {
        // t[0] and t[chromaWidth + 1] repeat the samples at the ends.
        var i = 0;
        if (simd)
        {
            var eight = Vector128.Create((short)8);
            for (; i + 8 <= chromaWidth; i += 8)
            {
                var c = Sse2.LoadVector128(t + i + 1);
                var l = Sse2.LoadVector128(t + i);
                var r = Sse2.LoadVector128(t + i + 2);
                var c3 = Sse2.Add(Sse2.Add(c, c), Sse2.Add(c, eight));
                var even = Sse2.ShiftRightArithmetic(Sse2.Add(c3, l), 4);
                var odd = Sse2.ShiftRightArithmetic(Sse2.Add(c3, r), 4);
                Sse2.Store(output + 2 * i, Sse2.UnpackLow(even, odd));
                Sse2.Store(output + 2 * i + 8, Sse2.UnpackHigh(even, odd));
            }
        }

        for (; i < chromaWidth; i++)
        {
            var c3 = 3 * t[i + 1] + 8;
            output[2 * i] = (short)((c3 + t[i]) >> 4);
            output[2 * i + 1] = (short)((c3 + t[i + 2]) >> 4);
        }
    }

    /// <summary>RGBA from Y, full-resolution U and V, and optionally alpha (else opaque); in groups of 16 pixels past <paramref name="width"/>.</summary>
    private static unsafe void ToRgba(byte* y, short* u, short* v, byte* alpha, byte* rgba, int width, bool simd)
    {
        var x = 0;
        if (simd)
        {
            var ky = Vector128.Create(KY);
            var kvr = Vector128.Create(KVR);
            var kug = Vector128.Create(KUG);
            var kvg = Vector128.Create(KVG);
            var kub = Vector128.Create(KUB);

            // KY (y - 16) + 8192 - 128 (KVR v' ...): the offsets of y, u and v folded into constants.
            var offR = Vector128.Create(8192 - 16 * KY - 128 * KVR);
            var offG = Vector128.Create(8192 - 16 * KY + 128 * KUG + 128 * KVG);
            var offB = Vector128.Create(8192 - 16 * KY - 128 * KUB);
            var opaque = Vector128.Create((byte)255);
            for (; x < width; x += 16)
            {
                Vector128<short> r01, r23, g01, g23, b01, b23;
                Pixels4(y + x, u + x, v + x, out var r0, out var g0, out var b0);
                Pixels4(y + x + 4, u + x + 4, v + x + 4, out var r1, out var g1, out var b1);
                r01 = Sse2.PackSignedSaturate(r0, r1);
                g01 = Sse2.PackSignedSaturate(g0, g1);
                b01 = Sse2.PackSignedSaturate(b0, b1);
                Pixels4(y + x + 8, u + x + 8, v + x + 8, out r0, out g0, out b0);
                Pixels4(y + x + 12, u + x + 12, v + x + 12, out r1, out g1, out b1);
                r23 = Sse2.PackSignedSaturate(r0, r1);
                g23 = Sse2.PackSignedSaturate(g0, g1);
                b23 = Sse2.PackSignedSaturate(b0, b1);
                var r = Sse2.PackUnsignedSaturate(r01, r23);
                var g = Sse2.PackUnsignedSaturate(g01, g23);
                var b = Sse2.PackUnsignedSaturate(b01, b23);
                var a = alpha is null ? opaque : Sse2.LoadVector128(alpha + x);
                var rg0 = Sse2.UnpackLow(r, g);
                var rg1 = Sse2.UnpackHigh(r, g);
                var ba0 = Sse2.UnpackLow(b, a);
                var ba1 = Sse2.UnpackHigh(b, a);
                var o = rgba + x * 4;
                Sse2.Store(o, Sse2.UnpackLow(rg0.AsUInt16(), ba0.AsUInt16()).AsByte());
                Sse2.Store(o + 16, Sse2.UnpackHigh(rg0.AsUInt16(), ba0.AsUInt16()).AsByte());
                Sse2.Store(o + 32, Sse2.UnpackLow(rg1.AsUInt16(), ba1.AsUInt16()).AsByte());
                Sse2.Store(o + 48, Sse2.UnpackHigh(rg1.AsUInt16(), ba1.AsUInt16()).AsByte());
            }

            return;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            void Pixels4(byte* yp, short* up, short* vp, out Vector128<int> r, out Vector128<int> g, out Vector128<int> b)
            {
                var yy = Sse41.MultiplyLow(Sse41.ConvertToVector128Int32(yp), ky);
                var uu = Sse41.ConvertToVector128Int32(up);
                var vv = Sse41.ConvertToVector128Int32(vp);
                r = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(yy, offR), Sse41.MultiplyLow(vv, kvr)), 14);
                g = Sse2.ShiftRightArithmetic(Sse2.Subtract(Sse2.Add(yy, offG), Sse2.Add(Sse41.MultiplyLow(uu, kug), Sse41.MultiplyLow(vv, kvg))), 14);
                b = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(yy, offB), Sse41.MultiplyLow(uu, kub)), 14);
            }
        }

        for (; x < width; x++)
        {
            var o = new Span<byte>(rgba + x * 4, 4);
            ToRgb(y[x], u[x], v[x], o);
            o[3] = alpha is null ? (byte)255 : alpha[x];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ToRgb(int y, int u, int v, Span<byte> rgb)
    {
        var luma = KY * (y - 16) + 8192;
        u -= 128;
        v -= 128;
        rgb[0] = Clamp14(luma + KVR * v);
        rgb[1] = Clamp14(luma - KUG * u - KVG * v);
        rgb[2] = Clamp14(luma + KUB * u);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Clamp14(int v)
    {
        v >>= 14;
        return (uint)v <= 255 ? (byte)v : v < 0 ? (byte)0 : (byte)255;
    }
}
