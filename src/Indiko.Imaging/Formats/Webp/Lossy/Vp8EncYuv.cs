namespace Indiko.Imaging.Formats.Webp.Lossy;

/// <summary>
/// RGB to Y′CbCr 4:2:0, BT.601 with limited range (Y′ 16 … 235, Cb/Cr 16 … 240), the colour space
/// VP8 decoders assume. Chroma is the conversion of the plain average of each 2×2 block of
/// samples: averaging the encoded values rather than linear light keeps the chroma consistent with
/// the luma the decoder reconstructs it against, which is what minimises the error after
/// upsampling and conversion back.
/// </summary>
internal static unsafe class Vp8EncYuv
{
    // 2^16 × 219/255 × (0.299, 0.587, 0.114).
    private const int YR = 16829, YG = 33039, YB = 6416;

    // 2^16 × 224/255 × the Cb and Cr rows of BT.601, adjusted so each row sums to zero.
    private const int UR = -9714, UG = -19071, UB = 28785;
    private const int VR = 28785, VG = -24103, VB = -4682;

    public static void ConvertRowPair(byte* rgba, int stride, int width, int height, int pair, Vp8EncFrame frame)
    {
        var y0 = pair * 2;
        var y1 = Math.Min(y0 + 1, height - 1);
        var row0 = rgba + (long)y0 * stride;
        var row1 = rgba + (long)y1 * stride;
        Luma(row0, width, frame.Y + y0 * frame.YStride);
        if (y1 != y0)
        {
            Luma(row1, width, frame.Y + y1 * frame.YStride);
        }

        var u = frame.U + pair * frame.UvStride;
        var v = frame.V + pair * frame.UvStride;
        var cw = (width + 1) >> 1;
        for (var x = 0; x < cw; x++)
        {
            var xa = x * 2 * 4;
            var xb = Math.Min(x * 2 + 1, width - 1) * 4;
            var r = row0[xa] + row0[xb] + row1[xa] + row1[xb];
            var g = row0[xa + 1] + row0[xb + 1] + row1[xa + 1] + row1[xb + 1];
            var b = row0[xa + 2] + row0[xb + 2] + row1[xa + 2] + row1[xb + 2];
            u[x] = Vp8Transforms.Clamp((UR * r + UG * g + UB * b + (128 << 18) + (1 << 17)) >> 18);
            v[x] = Vp8Transforms.Clamp((VR * r + VG * g + VB * b + (128 << 18) + (1 << 17)) >> 18);
        }
    }

    private static void Luma(byte* rgba, int width, byte* y)
    {
        for (var x = 0; x < width; x++)
        {
            var p = rgba + x * 4;
            y[x] = (byte)((YR * p[0] + YG * p[1] + YB * p[2] + (16 << 16) + (1 << 15)) >> 16);
        }
    }
}
