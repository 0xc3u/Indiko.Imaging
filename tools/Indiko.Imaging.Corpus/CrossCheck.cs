using ImageMagick;
using Indiko.Imaging.Benchmarks;
using Indiko.Imaging.Formats;
using Indiko.Imaging.Formats.Bmp;
using Indiko.Imaging.Formats.Icon;
using Indiko.Imaging.Formats.Jpeg;
using Indiko.Imaging.Formats.Png;

namespace Indiko.Imaging.Corpus;

/// <summary>
/// Files written by this library's encoders, read back by the established decoder: proof that
/// they are standard files, not just files this library's own decoder accepts.
/// </summary>
internal static class CrossCheck
{
    public static int Run(string folder)
    {
        var failures = 0;
        foreach (var name in new[] { "small-vga.png", "photo-3mp.ppm" })
        {
            using var source = Image.Load(Path.Combine(folder, name));
            var variants = new (string Label, ImageEncoder Encoder, bool Exact)[]
            {
                ("png", new PngEncoder(), true),
                ("png interlaced", new PngEncoder { Interlace = true }, true),
                ("png palette", new PngEncoder { ColorType = PngColorType.Palette }, false),
                ("jpeg 4:2:0 q85", new JpegEncoder { Quality = 85 }, false),
                ("jpeg 4:4:4 q95", new JpegEncoder { Quality = 95, Subsampling = JpegSubsampling.Ratio444 }, false),
                ("jpeg 4:2:2 q75", new JpegEncoder { Quality = 75, Subsampling = JpegSubsampling.Ratio422 }, false),
                ("jpeg progressive", new JpegEncoder { Quality = 85, Progressive = true }, false),
                ("jpeg restart rows", new JpegEncoder { Quality = 85, RestartRows = 1 }, false),
                ("jpeg rgb", new JpegEncoder { Quality = 90, ColorType = JpegColorType.Rgb }, false),
                ("jpeg cmyk", new JpegEncoder { Quality = 95, ColorType = JpegColorType.Cmyk }, false),
                ("jpeg ycck", new JpegEncoder { Quality = 95, ColorType = JpegColorType.Ycck }, false),
                ("jpeg grey", new JpegEncoder { Quality = 90, ColorType = JpegColorType.Luminance }, false),
            };

            foreach (var (label, encoder, exact) in variants)
            {
                using var stream = new MemoryStream();
                source.Save(stream, encoder);
                var bytes = stream.ToArray();

                using var ours = Image.Load(bytes);
                var mine = new byte[ours.Width * ours.Height * 4];
                ours.CopyPixels(mine, ExchangeFormat.Rgba8);

                byte[] theirs;
                try
                {
                    using var reference = new MagickImage(bytes);
                    if (reference.ColorSpace == ColorSpace.CMYK)
                    {
                        reference.ColorSpace = ColorSpace.sRGB;
                    }

                    using var pixels = reference.GetPixelsUnsafe();
                    theirs = pixels.ToByteArray(PixelMapping.RGBA)!;
                }
                catch (MagickException ex)
                {
                    Console.WriteLine($"FAIL  {name,-14} {label,-18} the established decoder refuses it: {ex.Message}");
                    failures++;
                    continue;
                }

                long sum = 0;
                var max = 0;
                for (var i = 0; i < mine.Length; i++)
                {
                    var d = Math.Abs(mine[i] - theirs[i]);
                    sum += d;
                    max = Math.Max(max, d);
                }

                var mean = (double)sum / mine.Length;
                var ok = exact ? max == 0 : mean < 1.0 && max <= 32;
                failures += ok ? 0 : 1;
                Console.WriteLine($"{(ok ? "ok  " : "FAIL")}  {name,-14} {label,-18} {bytes.Length,10:N0} B  decoders differ: mean {mean:0.000}, max {max}");
            }
        }

        failures += BitmapsAndIcons(folder);
        return failures == 0 ? 0 : 1;
    }

    /// <summary>
    /// Bitmaps and icons: every depth, opaque and with alpha. Palette depths are lossy to write,
    /// so what is compared is the two decoders' reading of the same file, exactly.
    /// </summary>
    private static int BitmapsAndIcons(string folder)
    {
        var failures = 0;
        foreach (var name in new[] { "photo-3mp.ppm", "overlay-vga-rgba.png" })
        {
            using var source = Image.Load(Path.Combine(folder, name));
            // Tolerance: 16-bit channels are scaled to 8 bits as v × 255 / max, rounded, where the
            // established decoder replicates bits; the two differ by at most one level. It also
            // reads a one-bit alpha as 128, so that alpha is compared as on or off. The 2-bit
            // depth (a Windows CE extension) is refused by the established decoder and is covered
            // by round-trip tests instead.
            var variants = new (string Label, ImageEncoder Encoder, int Tolerance, bool AlphaOnOff, MagickFormat Format)[]
            {
                ("bmp 1", new BmpEncoder { BitsPerPixel = 1 }, 0, false, MagickFormat.Bmp),
                ("bmp 4", new BmpEncoder { BitsPerPixel = 4 }, 0, false, MagickFormat.Bmp),
                ("bmp 8", new BmpEncoder { BitsPerPixel = 8 }, 0, false, MagickFormat.Bmp),
                ("bmp 16 rgb555", new BmpEncoder { BitsPerPixel = 16 }, 1, false, MagickFormat.Bmp),
                ("bmp 16 rgb565", new BmpEncoder { BitsPerPixel = 16, SixteenBitLayout = BmpSixteenBitLayout.Rgb565 }, 1, false, MagickFormat.Bmp),
                ("bmp 16 argb1555", new BmpEncoder { BitsPerPixel = 16, SixteenBitLayout = BmpSixteenBitLayout.Argb1555 }, 1, true, MagickFormat.Bmp),
                ("bmp 24", new BmpEncoder { BitsPerPixel = 24 }, 0, false, MagickFormat.Bmp),
                ("bmp 24 top-down", new BmpEncoder { BitsPerPixel = 24, TopDown = true }, 0, false, MagickFormat.Bmp),
                ("bmp 32", new BmpEncoder { BitsPerPixel = 32 }, 0, false, MagickFormat.Bmp),
                ("bmp 32 opaque", new BmpEncoder { BitsPerPixel = 32, KeepTransparency = false }, 0, false, MagickFormat.Bmp),
                ("ico png 256", new IconEncoder { Sizes = [256] }, 0, false, MagickFormat.Ico),
                ("ico dib 48", new IconEncoder { Sizes = [48] }, 0, false, MagickFormat.Ico),
                ("ico dib 24-bit", new IconEncoder { Sizes = [32], BitsPerPixel = 24 }, 0, false, MagickFormat.Ico),
                ("ico dib 8-bit", new IconEncoder { Sizes = [32], BitsPerPixel = 8 }, 0, false, MagickFormat.Ico),
                ("ico dib 4-bit", new IconEncoder { Sizes = [32], BitsPerPixel = 4 }, 0, false, MagickFormat.Ico),
                ("cur dib 32", new CursorEncoder { Sizes = [32], Hotspot = new Processing.Point(5, 7) }, 0, false, MagickFormat.Cur),
            };

            foreach (var (label, encoder, tolerance, alphaOnOff, format) in variants)
            {
                using var stream = new MemoryStream();
                source.Save(stream, encoder);
                var bytes = stream.ToArray();

                using var ours = Image.Load(bytes);
                var mine = new byte[ours.Width * ours.Height * 4];
                ours.CopyPixels(mine, ExchangeFormat.Rgba8);

                byte[] theirs;
                try
                {
                    using var reference = new MagickImage(bytes, new MagickReadSettings { Format = format });
                    using var pixels = reference.GetPixelsUnsafe();
                    theirs = pixels.ToByteArray(PixelMapping.RGBA)!;
                }
                catch (MagickException ex)
                {
                    Console.WriteLine($"FAIL  {name,-20} {label,-18} the established decoder refuses it: {ex.Message}");
                    failures++;
                    continue;
                }

                if (alphaOnOff)
                {
                    for (var i = 3; i < mine.Length; i += 4)
                    {
                        mine[i] = mine[i] == 0 ? (byte)0 : (byte)255;
                        theirs[i] = theirs[i] == 0 ? (byte)0 : (byte)255;
                    }
                }

                long sum = 0;
                var max = 0;
                var differ = 0;
                for (var i = 0; i < mine.Length; i++)
                {
                    // Where both say fully transparent, the colour is not part of the picture.
                    if ((i & 3) != 3 && mine[i | 3] == 0 && theirs[i | 3] == 0)
                    {
                        continue;
                    }

                    var d = Math.Abs(mine[i] - theirs[i]);
                    sum += d;
                    max = Math.Max(max, d);
                    differ += d > 0 ? 1 : 0;
                }

                var mean = (double)sum / mine.Length;
                var ok = max <= tolerance;
                failures += ok ? 0 : 1;
                Console.WriteLine($"{(ok ? "ok  " : "FAIL")}  {name,-20} {label,-18} {bytes.Length,10:N0} B  decoders differ: mean {mean:0.000}, max {max}, {differ} samples");
            }
        }

        return failures;
    }
}
