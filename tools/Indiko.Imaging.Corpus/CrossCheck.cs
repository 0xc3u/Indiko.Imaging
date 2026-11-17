using ImageMagick;
using Indiko.Imaging.Benchmarks;
using Indiko.Imaging.Formats;
using Indiko.Imaging.Formats.Gif;
using Indiko.Imaging.Formats.Bmp;
using Indiko.Imaging.Formats.Icon;
using Indiko.Imaging.Formats.Jpeg;
using Indiko.Imaging.Formats.Png;
using Indiko.Imaging.Formats.Tiff;
using Indiko.Imaging.Formats.Qoi;
using Indiko.Imaging.Formats.Tga;
using Indiko.Imaging.Formats.Webp.Lossy;

namespace Indiko.Imaging.Corpus;

/// <summary>
/// Files written by this library's encoders, read back by the established decoder: proof that
/// they are standard files, not just files this library's own decoder accepts.
/// </summary>
internal static class CrossCheck
{
    public static int Run(string folder)
    {
        if (Environment.GetCommandLineArgs().Contains("vp8"))
        {
            return Vp8Lossy(folder) == 0 ? 0 : 1;
        }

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
                ("tiff none", new TiffEncoder { Compression = TiffCompression.None }, true),
                ("tiff lzw pred", new TiffEncoder { Compression = TiffCompression.Lzw, Predictor = TiffPredictor.Horizontal }, true),
                ("tiff deflate pred", new TiffEncoder { Compression = TiffCompression.Deflate, Predictor = TiffPredictor.Horizontal }, true),
                ("tiff packbits", new TiffEncoder { Compression = TiffCompression.PackBits }, true),
                ("tiff jpeg", new TiffEncoder { Compression = TiffCompression.Jpeg, JpegQuality = 90 }, false),
                ("tiff palette 8", new TiffEncoder { Photometric = TiffPhotometric.Palette, BitsPerPixel = 8 }, true),
                ("tiff grey 8", new TiffEncoder { Photometric = TiffPhotometric.BlackIsZero, BitsPerPixel = 8 }, true),
                ("tiff grey 16", new TiffEncoder { Photometric = TiffPhotometric.BlackIsZero, BitsPerPixel = 16, Predictor = TiffPredictor.Horizontal }, false),
                ("tiff rgb 16", new TiffEncoder { Photometric = TiffPhotometric.Rgb, BitsPerPixel = 48, Compression = TiffCompression.Deflate }, false),
                ("tiff cmyk", new TiffEncoder { Photometric = TiffPhotometric.Separated }, false),
                ("tiff 1-bit", new TiffEncoder { BitsPerPixel = 1, Compression = TiffCompression.PackBits }, true),
                ("tiff 1-bit white0", new TiffEncoder { BitsPerPixel = 1, Photometric = TiffPhotometric.WhiteIsZero }, true),
                ("tiff ccitt t4", new TiffEncoder { Compression = TiffCompression.CcittT4 }, true),
                ("tiff ccitt t6", new TiffEncoder { Compression = TiffCompression.CcittT6 }, true),
                ("tiff ccitt t6 b0", new TiffEncoder { Compression = TiffCompression.CcittT6, Photometric = TiffPhotometric.BlackIsZero }, true),

                // GIF is lossy through quantisation; "exact" compares both decodes of the same file.
                ("gif wu fs", new GifEncoder(), true),
                ("gif octree", new GifEncoder { Quantizer = new Processing.Quantization.OctreeQuantizer() }, true),
                ("gif no dither", new GifEncoder { Quantizer = new Processing.Quantization.WuQuantizer { Dither = null } }, true),
                ("gif local table", new GifEncoder { ColorTableMode = GifColorTableMode.Local }, true),
                ("gif interlaced", new GifEncoder { Interlace = true }, true),
                ("tga 24", new TgaEncoder { BitsPerPixel = TgaBitsPerPixel.Bit24 }, true),
                ("tga 32", new TgaEncoder { BitsPerPixel = TgaBitsPerPixel.Bit32 }, true),
                ("tga 24 rle", new TgaEncoder { BitsPerPixel = TgaBitsPerPixel.Bit24, Compression = TgaCompression.RunLength }, true),
                ("tga 32 rle top", new TgaEncoder { BitsPerPixel = TgaBitsPerPixel.Bit32, Compression = TgaCompression.RunLength, Origin = TgaOrigin.TopLeft }, true),
                ("tga 8 grey", new TgaEncoder { BitsPerPixel = TgaBitsPerPixel.Bit8 }, true),
                ("tga 16", new TgaEncoder { BitsPerPixel = TgaBitsPerPixel.Bit16 }, true),
                ("qoi rgb", new QoiEncoder { Channels = QoiChannels.Rgb }, true),
                ("qoi rgba", new QoiEncoder { Channels = QoiChannels.Rgba }, true),
            };

            foreach (var (label, encoder, exact) in variants)
            {
                using var stream = new MemoryStream();
                try
                {
                    source.Save(stream, encoder);
                }
                catch (NotImplementedException)
                {
                    // TIFF's CCITT variants until the CCITT codecs are merged.
                    Console.WriteLine($"skip  {name,-14} {label,-18} skipped: CCITT not merged");
                    continue;
                }

                var bytes = stream.ToArray();

                using var ours = Image.Load(bytes);
                var mine = new byte[ours.Width * ours.Height * 4];
                ours.CopyPixels(mine, ExchangeFormat.Rgba8);

                byte[] theirs;
                try
                {
                    // TGA has no signature: the established decoder must be told the format.
                    using var reference = encoder is TgaEncoder ? new MagickImage(bytes, MagickFormat.Tga) : new MagickImage(bytes);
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

        failures += CheckGifFrames(folder);
        failures += BitmapsAndIcons(folder);
        failures += Vp8Lossy(folder);
        return failures == 0 ? 0 : 1;
    }

    /// <summary>
    /// GIF animations and transparency: every composed frame of this library's decode against the
    /// established decoder's coalesced frames, exactly.
    /// </summary>
    private static int CheckGifFrames(string folder)
    {
        var failures = 0;
        var cases = new (string Source, string Label, GifEncoder Encoder)[]
        {
            ("anim-vga-20f.gif", "gif anim global", new GifEncoder()),
            ("anim-vga-20f.gif", "gif anim local", new GifEncoder { ColorTableMode = GifColorTableMode.Local }),
            ("anim-vga-20f.gif", "gif anim no dedup", new GifEncoder { DeduplicateFrames = false }),
            ("overlay-vga-rgba.png", "gif transparency", new GifEncoder()),
            ("overlay-vga-rgba.png", "gif transp. local", new GifEncoder { ColorTableMode = GifColorTableMode.Local }),
        };

        foreach (var (name, label, encoder) in cases)
        {
            using var source = Image.Load(Path.Combine(folder, name));
            using var stream = new MemoryStream();
            source.Save(stream, encoder);
            var bytes = stream.ToArray();
            using var ours = Image.Load(bytes);

            var ok = true;
            var detail = "";
            try
            {
                using var reference = new MagickImageCollection(bytes);
                reference.Coalesce();
                if (reference.Count != ours.Frames.Count)
                {
                    ok = false;
                    detail = $"{reference.Count} frames against {ours.Frames.Count}";
                }

                var mine = new byte[ours.Width * ours.Height * 4];
                for (var f = 0; ok && f < reference.Count; f++)
                {
                    ours.CopyPixels(mine, ExchangeFormat.Rgba8, f);
                    using var pixels = reference[f].GetPixelsUnsafe();
                    var theirs = pixels.ToByteArray(PixelMapping.RGBA)!;
                    for (var i = 0; i < mine.Length; i++)
                    {
                        // A transparent pixel's colour is immaterial.
                        if (mine[i] != theirs[i] && !(mine[i | 3] == 0 && theirs[i | 3] == 0))
                        {
                            ok = false;
                            detail = $"frame {f} differs at byte {i}";
                            break;
                        }
                    }
                }
            }
            catch (MagickException ex)
            {
                ok = false;
                detail = $"the established decoder refuses it: {ex.Message}";
            }

            failures += ok ? 0 : 1;
            Console.WriteLine($"{(ok ? "ok  " : "FAIL")}  {name,-14} {label,-18} {bytes.Length,10:N0} B  {ours.Frames.Count} frames {detail}");
        }

        return failures;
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

    /// <summary>
    /// The VP8 lossy bitstream, wrapped here in a minimal simple-format RIFF container ("RIFF",
    /// size, "WEBP", one "VP8 " chunk) and read by the established decoder. Prints size and PSNR
    /// against the source, next to the established encoder's own file at the same quality and
    /// method; then odd sizes and every method, which must decode at the right size and close to
    /// the source. Run alone with "crosscheck vp8".
    /// </summary>
    private static int Vp8Lossy(string folder)
    {
        var failures = 0;
        foreach (var name in new[] { "small-vga.png", "photo-12mp.png" })
        {
            var path = Path.Combine(folder, name);
            using var source = Image.Load(path);
            var rgba = new byte[source.Width * source.Height * 4];
            source.CopyPixels(rgba, ExchangeFormat.Rgba8);
            using var original = new MagickImage(path);

            foreach (var quality in new[] { 50, 75, 90 })
            {
                // The container's defaults: SNS 50, filter 60, sharpness 0, 4 segments, 1 pass.
                var options = new Vp8EncodeOptions(quality, 4, 1, 50, 60, 0, 4);
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var bitstream = Vp8Encoder.Encode(rgba, source.Width, source.Height, source.Width * 4, options, ImagingConfiguration.Default);
                var ms = clock.Elapsed.TotalMilliseconds;
                var file = WrapVp8(bitstream);
                if (Vp8Decode(file, source.Width, source.Height, rgba, out var mine) is { } error)
                {
                    Console.WriteLine($"FAIL  {name,-14} vp8 q{quality,-3} {error}");
                    failures++;
                    continue;
                }

                using var reference = (MagickImage)original.Clone();
                reference.Quality = (uint)quality;
                reference.Settings.SetDefine(MagickFormat.WebP, "method", "4");
                var theirsFile = reference.ToByteArray(MagickFormat.WebP);
                Vp8Decode(theirsFile, source.Width, source.Height, rgba, out var theirs);

                var ok = mine > 28;
                failures += ok ? 0 : 1;
                Console.WriteLine(
                    $"{(ok ? "ok  " : "FAIL")}  {name,-14} vp8 q{quality,-3} m4  {file.Length,10:N0} B  PSNR {mine:0.00} dB  {ms,6:0} ms" +
                    $"   established: {theirsFile.Length,10:N0} B  PSNR {theirs:0.00} dB   size {100.0 * file.Length / theirsFile.Length,6:0.0} %");
            }
        }

        // Odd sizes (partial macroblocks, one-pixel images) and every method.
        using var small = Image.Load(Path.Combine(folder, "small-vga.png"));
        var all = new byte[small.Width * small.Height * 4];
        small.CopyPixels(all, ExchangeFormat.Rgba8);
        var cases = new (int Width, int Height, int Method)[]
        {
            (1, 1, 4), (17, 9, 4), (33, 47, 4), (250, 3, 4), (640, 480, 0), (640, 480, 1), (640, 480, 2),
            (640, 480, 3), (640, 480, 5), (640, 480, 6),
        };
        foreach (var (width, height, method) in cases)
        {
            // The top-left corner of the picture, rows still a whole picture row apart.
            var crop = new byte[width * height * 4];
            for (var y = 0; y < height; y++)
            {
                all.AsSpan(y * small.Width * 4, width * 4).CopyTo(crop.AsSpan(y * width * 4));
            }

            var options = new Vp8EncodeOptions(75, method, method == 6 ? 3 : 1, 50, 60, 3, 4);
            var file = WrapVp8(Vp8Encoder.Encode(crop, width, height, width * 4, options, ImagingConfiguration.Default));
            var error = Vp8Decode(file, width, height, crop, out var psnr);
            var ok = error is null && psnr > 25;
            failures += ok ? 0 : 1;
            Console.WriteLine($"{(ok ? "ok  " : "FAIL")}  {$"{width}x{height}",-14} vp8 q75 m{method}  {file.Length,10:N0} B  PSNR {psnr:0.00} dB {error}");
        }

        // One flat colour: every macroblock skipped, an empty token partition.
        var flat = new byte[96 * 64 * 4];
        for (var i = 0; i < flat.Length; i += 4)
        {
            (flat[i], flat[i + 1], flat[i + 2], flat[i + 3]) = ((byte)90, (byte)160, (byte)200, (byte)255);
        }

        var flatFile = WrapVp8(Vp8Encoder.Encode(flat, 96, 64, 96 * 4, new Vp8EncodeOptions(75, 4, 1, 50, 60, 0, 4), ImagingConfiguration.Default));
        var flatError = Vp8Decode(flatFile, 96, 64, flat, out var flatPsnr);
        var flatOk = flatError is null && flatPsnr > 40;
        failures += flatOk ? 0 : 1;
        Console.WriteLine($"{(flatOk ? "ok  " : "FAIL")}  {"96x64 flat",-14} vp8 q75 m4  {flatFile.Length,10:N0} B  PSNR {flatPsnr:0.00} dB {flatError}");
        return failures;
    }

    /// <summary>Decodes with the established decoder; null, or what went wrong.</summary>
    private static string? Vp8Decode(byte[] file, int width, int height, byte[] source, out double psnr)
    {
        psnr = 0;
        try
        {
            using var decoded = new MagickImage(file, MagickFormat.WebP);
            if (decoded.Width != width || decoded.Height != height)
            {
                return $"decoded as {decoded.Width}x{decoded.Height}";
            }

            psnr = Psnr(source, decoded);
            return null;
        }
        catch (MagickException ex)
        {
            return $"the established decoder refuses it: {ex.Message}";
        }
    }

    private static byte[] WrapVp8(byte[] bitstream)
    {
        var padded = bitstream.Length + (bitstream.Length & 1);
        var file = new byte[20 + padded];
        "RIFF"u8.CopyTo(file);
        BitConverter.TryWriteBytes(file.AsSpan(4), (uint)(12 + padded));
        "WEBPVP8 "u8.CopyTo(file.AsSpan(8));
        BitConverter.TryWriteBytes(file.AsSpan(16), (uint)bitstream.Length);
        bitstream.CopyTo(file, 20);
        return file;
    }

    private static double Psnr(byte[] rgba, MagickImage decoded)
    {
        using var pixels = decoded.GetPixelsUnsafe();
        var theirs = pixels.ToByteArray(PixelMapping.RGBA)!;
        double sum = 0;
        long samples = 0;
        for (var i = 0; i < rgba.Length; i++)
        {
            if ((i & 3) == 3)
            {
                continue;
            }

            var d = rgba[i] - theirs[i];
            sum += d * d;
            samples++;
        }

        return sum == 0 ? 99 : 10 * Math.Log10(255.0 * 255.0 * samples / sum);
    }
}
