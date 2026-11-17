using ImageMagick;
using Indiko.Imaging.Benchmarks;
using Indiko.Imaging.Formats;
using Indiko.Imaging.Formats.Gif;
using Indiko.Imaging.Formats.Bmp;
using Indiko.Imaging.Formats.Exr;
using Indiko.Imaging.Formats.Icon;
using Indiko.Imaging.Formats.Jpeg;
using Indiko.Imaging.Formats.Png;
using Indiko.Imaging.Formats.Tiff;
using Indiko.Imaging.Formats.Qoi;
using Indiko.Imaging.Formats.Tga;
using Indiko.Imaging.Icc;
using Indiko.Imaging.Formats.Webp;
using Indiko.Imaging.Formats.Webp.Lossy;
using Indiko.Imaging.Formats.Webp.Lossless;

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
        failures += OpenExr(folder);
        failures += ColorProfiles(folder);
        failures += CheckWebp(folder);
        failures += Vp8Lossy(folder);
        failures += LosslessWebp(folder);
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

    private static Image Grey(Image image)
    {
        var grey = new byte[image.Width * image.Height];
        image.CopyPixels(grey, ExchangeFormat.Gray8);
        return Image.FromPixels(grey, image.Width, image.Height, ExchangeFormat.Gray8);
    }

    /// <summary>
    /// OpenEXR at 16 bits: this library's decode and the established decoder's of the same file.
    /// </summary>
    private static int OpenExr(string folder)
    {
        var failures = 0;
        var cases = new (string Source, string Label, ExrEncoder Encoder)[]
        {
            ("small-vga.png", "exr half zip", new ExrEncoder { Compression = ExrCompression.Zip }),
            ("small-vga.png", "exr half zips", new ExrEncoder { Compression = ExrCompression.Zips }),
            ("small-vga.png", "exr half rle", new ExrEncoder { Compression = ExrCompression.Rle }),
            ("small-vga.png", "exr half none", new ExrEncoder { Compression = ExrCompression.None }),
            ("small-vga.png", "exr float none", new ExrEncoder { Compression = ExrCompression.None, PixelType = ExrPixelType.SingleFloat }),
            ("small-vga.png", "exr float zip", new ExrEncoder { Compression = ExrCompression.Zip, PixelType = ExrPixelType.SingleFloat }),
            ("overlay-vga-rgba.png", "exr rgba half zip", new ExrEncoder { Compression = ExrCompression.Zip }),
            ("overlay-vga-rgba.png", "exr rgba float zips", new ExrEncoder { Compression = ExrCompression.Zips, PixelType = ExrPixelType.SingleFloat }),
            ("small-vga.png", "exr grey half zip", new ExrEncoder { Compression = ExrCompression.Zip }),
        };

        foreach (var (name, label, encoder) in cases)
        {
            using var loaded = Image.Load(Path.Combine(folder, name));
            using var source = label.Contains("grey", StringComparison.Ordinal) ? Grey(loaded) : loaded.Clone();
            using var stream = new MemoryStream();
            source.Save(stream, encoder);
            var bytes = stream.ToArray();
            using var ours = Image.Load(bytes);

            // OpenEXR colour is premultiplied. The established decoder hands it out as stored, so
            // it is compared with this library's premultiplied values, scaled to 16 bits.
            var mine = new float[ours.Width * ours.Height * 4];
            ours.CopyPixels(System.Runtime.InteropServices.MemoryMarshal.AsBytes(mine.AsSpan()), ExchangeFormat.RgbaF32Premultiplied);
            var mine16 = new ushort[mine.Length];
            for (var i = 0; i < mine.Length; i++)
            {
                mine16[i] = (ushort)(Math.Clamp(mine[i], 0f, 1f) * 65535.0 + 0.5);
            }

            ushort[] theirs;
            try
            {
                using var reference = new MagickImage(bytes, MagickFormat.Exr);
                using var pixels = reference.GetPixelsUnsafe();
                theirs = pixels.ToShortArray(PixelMapping.RGBA)!;
            }
            catch (MagickException ex)
            {
                Console.WriteLine($"FAIL  {name,-20} {label,-20} the established decoder refuses it: {ex.Message}");
                failures++;
                continue;
            }

            var max = 0;
            var differ = 0;
            for (var i = 0; i < mine16.Length; i++)
            {
                var d = Math.Abs(mine16[i] - theirs[i]);
                max = Math.Max(max, d);
                differ += d > 0 ? 1 : 0;
            }

            var ok = max == 0;
            failures += ok ? 0 : 1;
            Console.WriteLine($"{(ok ? "ok  " : "FAIL")}  {name,-20} {label,-20} {bytes.Length,10:N0} B  16-bit decoders differ: max {max}, {differ} samples");
        }

        return failures;
    }

    /// <summary>
    /// ICC conversions: the same generated profiles through this library's transform and the
    /// established tool's colour management, on the same 8-bit pixels. Also proves the established
    /// tool accepts the profiles this library writes.
    /// </summary>
    private static int ColorProfiles(string folder)
    {
        using var source = Image.Load(Path.Combine(folder, "small-vga.png")).ConvertTo(PixelFormat.Rgb8);
        var rgb = new byte[source.Width * source.Height * 3];
        source.CopyPixels(rgb, ExchangeFormat.Rgb8);

        // A wide-gamut matrix/TRC profile: Adobe RGB (1998) primaries adapted to D50, gamma 563/256.
        var wide = new IccProfile(IccColorSpaces.DisplayClass, IccColorSpaces.Rgb, IccColorSpaces.Xyz, new IccVersion(2, 1, 0));
        wide.SetTag(IccTags.ProfileDescription, new IccTextDescriptionTag("Wide RGB"));
        wide.SetTag(IccTags.Copyright, new IccTextTag("No copyright"));
        wide.SetTag(IccTags.MediaWhitePoint, new IccXyzTag(IccXyz.D50));
        wide.SetTag(IccTags.RedColorant, new IccXyzTag(new IccXyz(0.60974, 0.31111, 0.01947)));
        wide.SetTag(IccTags.GreenColorant, new IccXyzTag(new IccXyz(0.20528, 0.62567, 0.06087)));
        wide.SetTag(IccTags.BlueColorant, new IccXyzTag(new IccXyz(0.14919, 0.06322, 0.74457)));
        var gamma = IccCurveTag.FromGamma(563 / 256.0);
        wide.SetTag(IccTags.RedTrc, gamma);
        wide.SetTag(IccTags.GreenTrc, gamma);
        wide.SetTag(IccTags.BlueTrc, gamma);

        var srgb4 = IccProfile.CreateSrgb();
        var srgb2 = IccProfile.CreateSrgbV2();
        var failures = 0;
        foreach (var (label, from, to) in new[]
        {
            ("icc srgb4 > wide", srgb4, wide), ("icc wide > srgb4", wide, srgb4),
            ("icc srgb2 > wide", srgb2, wide), ("icc wide > srgb2", wide, srgb2),
        })
        {
            var mine = (byte[])rgb.Clone();
            new IccTransform(from, to, IccRenderingIntent.RelativeColorimetric).Transform(mine, 3, mine, 3, source.Width * source.Height);
            var exact = (byte[])rgb.Clone();
            new IccTransform(from, to, IccRenderingIntent.RelativeColorimetric, new IccTransformOptions { Exact = true }).Transform(exact, 3, exact, 3, source.Width * source.Height);

            byte[] theirs;
            try
            {
                using var reference = new MagickImage(rgb, new MagickReadSettings { Width = (uint)source.Width, Height = (uint)source.Height, Format = MagickFormat.Rgb, Depth = 8 });
                reference.RenderingIntent = RenderingIntent.Relative;
                reference.BlackPointCompensation = false;
                reference.TransformColorSpace(new ColorProfile(from.ToBytes()), new ColorProfile(to.ToBytes()));
                using var pixels = reference.GetPixelsUnsafe();
                theirs = pixels.ToByteArray(PixelMapping.RGB)!;
            }
            catch (MagickException ex)
            {
                Console.WriteLine($"FAIL  {"small-vga.png",-14} {label,-18} the established tool refuses the profiles: {ex.Message}");
                failures++;
                continue;
            }

            long sum = 0;
            int max = 0, mineToExact = 0, theirsToExact = 0;
            for (var i = 0; i < mine.Length; i++)
            {
                var d = Math.Abs(mine[i] - theirs[i]);
                sum += d;
                max = Math.Max(max, d);
                mineToExact = Math.Max(mineToExact, Math.Abs(mine[i] - exact[i]));
                theirsToExact = Math.Max(theirsToExact, Math.Abs(theirs[i] - exact[i]));
            }

            // Where the two differ by more than a step, the full-precision pipeline decides.
            var mean = (double)sum / mine.Length;
            var ok = mean < 0.5 && (max <= 4 || mineToExact <= 1);
            failures += ok ? 0 : 1;
            Console.WriteLine($"{(ok ? "ok  " : "FAIL")}  {"small-vga.png",-14} {label,-18} {from.ToBytes().Length,6:N0} → {to.ToBytes().Length,6:N0} B profiles  transforms differ: mean {mean:0.000}, max {max}; to the exact pipeline: this library max {mineToExact}, the established tool max {theirsToExact}");
        }

        return failures;
    }

    /// <summary>
    /// WebP: lossy, lossy with alpha, lossless and animated, every frame of this library's decode
    /// against the established decoder's coalesced frames. Lossy within tolerance (the two decoders
    /// round the colour conversion differently), lossless exactly.
    /// </summary>
    private static int CheckWebp(string folder)
    {
        var failures = 0;
        var cases = new (string Source, string Label, WebpEncoder Encoder, bool Exact)[]
        {
            ("small-vga.png", "webp lossy q75", new WebpEncoder { Quality = 75 }, false),
            ("overlay-vga-rgba.png", "webp lossy+alpha", new WebpEncoder { Quality = 75 }, false),
            ("overlay-vga-rgba.png", "webp alpha raw", new WebpEncoder { Quality = 75, AlphaCompression = WebpAlphaCompression.None, AlphaFilter = WebpAlphaFilter.Gradient }, false),
            ("small-vga.png", "webp lossless", new WebpEncoder { Lossless = true }, true),
            ("overlay-vga-rgba.png", "webp lossless rgba", new WebpEncoder { Lossless = true, Exact = true }, true),
            ("anim-vga-20f.gif", "webp animated", new WebpEncoder { Quality = 75 }, false),
            ("anim-vga-20f.gif", "webp anim lossless", new WebpEncoder { Lossless = true }, true),
        };

        foreach (var (name, label, encoder, exact) in cases)
        {
            using var source = Image.Load(Path.Combine(folder, name));
            using var stream = new MemoryStream();
            try
            {
                source.Save(stream, encoder);
            }
            catch (NotImplementedException)
            {
                Console.WriteLine($"skip  {name,-14} {label,-18} skipped: encoder not merged");
                continue;
            }

            var bytes = stream.ToArray();
            var ok = true;
            var detail = "";
            try
            {
                using var ours = Image.Load(bytes);
                using var reference = new MagickImageCollection(bytes);
                reference.Coalesce();
                if (reference.Count != ours.Frames.Count)
                {
                    ok = false;
                    detail = $"{reference.Count} frames against {ours.Frames.Count}";
                }

                var mine = new byte[ours.Width * ours.Height * 4];
                long sum = 0, samples = 0;
                var max = 0;
                for (var f = 0; ok && f < reference.Count; f++)
                {
                    ours.CopyPixels(mine, ExchangeFormat.Rgba8, f);
                    using var pixels = reference[f].GetPixelsUnsafe();
                    var theirs = pixels.ToByteArray(PixelMapping.RGBA)!;
                    for (var i = 0; i < mine.Length; i++)
                    {
                        // A transparent pixel's colour is immaterial.
                        if (mine[i | 3] == 0 && theirs[i | 3] == 0)
                        {
                            continue;
                        }

                        var d = Math.Abs(mine[i] - theirs[i]);
                        sum += d;
                        samples++;
                        max = Math.Max(max, d);
                    }
                }

                var mean = samples == 0 ? 0 : (double)sum / samples;
                ok &= exact ? max == 0 : mean < 1.0 && max <= 32;
                detail = detail.Length > 0 ? detail : $"decoders differ: mean {mean:0.000}, max {max}";
            }
            catch (MagickException ex)
            {
                ok = false;
                detail = $"the established decoder refuses it: {ex.Message}";
            }
            catch (NotImplementedException)
            {
                Console.WriteLine($"skip  {name,-14} {label,-18} skipped: decoder not merged");
                continue;
            }

            failures += ok ? 0 : 1;
            Console.WriteLine($"{(ok ? "ok  " : "FAIL")}  {name,-14} {label,-18} {bytes.Length,10:N0} B  {detail}");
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

    /// <summary>
    /// The VP8L encoder: its bitstreams in a minimal simple-format container, read back by the
    /// established decoder (exactly the source, or for near-lossless exactly this library's own
    /// decode, with the deviation from the source reported), next to the established encoder's
    /// size for the same input and method.
    /// </summary>
    private static int LosslessWebp(string folder)
    {
        var failures = 0;
        var inputs = new List<(string Name, uint[] Pixels, int Width, int Height)>();
        foreach (var name in new[] { "small-vga.png", "overlay-vga-rgba.png", "photo-12mp.png", "photo-12mp-palette.png" })
        {
            using var image = Image.Load(Path.Combine(folder, name));
            var rgba = new byte[image.Width * image.Height * 4];
            image.CopyPixels(rgba, ExchangeFormat.Rgba8);
            inputs.Add((name, ToArgb(rgba), image.Width, image.Height));
        }

        // Few colours, for every bundling width of the colour-indexing transform.
        foreach (var colours in new[] { 2, 4, 16, 200 })
        {
            var px = new uint[640 * 480];
            for (var i = 0; i < px.Length; i++)
            {
                var x = i % 640;
                var y = i / 640;
                var index = ((x / 9) + (y / 7 * 3) + (x * y / 211)) % colours;
                px[i] = 0xFF000000u | (uint)(index * 0x00350F1B % 0x01000000);
            }

            inputs.Add(($"graphic-{colours}c", px, 640, 480));
        }

        foreach (var (name, px, width, height) in inputs)
        {
            var large = width * height > 1_000_000;
            var cases = new List<(string Label, Vp8LEncodeOptions Options)>();
            foreach (var method in large ? new[] { 4 } : [0, 2, 4, 6])
            {
                cases.Add(($"m{method}", new Vp8LEncodeOptions(method, 75, 100, true)));
            }

            if (name.StartsWith("small", StringComparison.Ordinal))
            {
                cases.Add(("m4 near 80", new Vp8LEncodeOptions(4, 75, 80, true)));
                cases.Add(("m4 near 60", new Vp8LEncodeOptions(4, 75, 60, true)));
                cases.Add(("m4 near 20", new Vp8LEncodeOptions(4, 75, 20, true)));
            }

            if (name.StartsWith("overlay", StringComparison.Ordinal))
            {
                cases.Add(("m4 not exact", new Vp8LEncodeOptions(4, 75, 100, false)));
            }

            foreach (var (label, options) in cases)
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var bitstream = Vp8LEncoder.Encode(px, width, height, width, options, headerless: false, ImagingConfiguration.Default);
                var ms = clock.Elapsed.TotalMilliseconds;
                var file = Riff(bitstream);

                var mine = new uint[width * height];
                Vp8LDecoder.Decode(bitstream, width, height, false, mine, ImagingConfiguration.Default);

                uint[] theirs;
                try
                {
                    using var reference = new MagickImage(file);
                    using var pixels = reference.GetPixelsUnsafe();
                    theirs = ToArgb(pixels.ToByteArray(PixelMapping.RGBA)!);
                }
                catch (MagickException ex)
                {
                    Console.WriteLine($"FAIL  {name,-22} vp8l {label,-13} the established decoder refuses it: {ex.Message}");
                    failures++;
                    continue;
                }

                var lossless = options.NearLossless == 100;
                var ok = true;
                var maxDeviation = 0;
                for (var i = 0; i < px.Length && ok; i++)
                {
                    // Without Exact, the colour under a fully transparent pixel is free.
                    var free = !options.Exact && px[i] < 0x01000000u;
                    var want = lossless ? px[i] : mine[i];
                    ok = free ? theirs[i] >> 24 == 0 && mine[i] >> 24 == 0 : theirs[i] == want && mine[i] == want;
                    if (!free)
                    {
                        for (var shift = 0; shift < 32; shift += 8)
                        {
                            maxDeviation = Math.Max(maxDeviation, Math.Abs((int)((mine[i] >> shift) & 0xFF) - (int)((px[i] >> shift) & 0xFF)));
                        }
                    }
                }

                // The established encoder, as built here, ignores near-lossless: no size to compare.
                var comparison = "                                     ";
                if (lossless)
                {
                    var established = EstablishedSize(px, width, height, options);
                    comparison = $"({(100.0 * file.Length / established) - 100,6:+0.0;-0.0} % against {established,12:N0} B)";
                }

                failures += ok ? 0 : 1;
                Console.WriteLine($"{(ok ? "ok  " : "FAIL")}  {name,-22} vp8l {label,-13} {file.Length,12:N0} B {comparison}  {ms,7:0} ms  max deviation {maxDeviation}");
            }
        }

        return failures;
    }

    private static uint[] ToArgb(byte[] rgba)
    {
        var px = new uint[rgba.Length / 4];
        for (var i = 0; i < px.Length; i++)
        {
            px[i] = ((uint)rgba[(4 * i) + 3] << 24) | ((uint)rgba[4 * i] << 16) | ((uint)rgba[(4 * i) + 1] << 8) | rgba[(4 * i) + 2];
        }

        return px;
    }

    /// <summary>A simple-format WebP file around a VP8L bitstream.</summary>
    private static byte[] Riff(byte[] bitstream)
    {
        var padded = bitstream.Length + (bitstream.Length & 1);
        var file = new byte[20 + padded];
        "RIFF"u8.CopyTo(file);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), (uint)(12 + padded));
        "WEBPVP8L"u8.CopyTo(file.AsSpan(8));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(16), (uint)bitstream.Length);
        bitstream.CopyTo(file, 20);
        return file;
    }

    /// <summary>The size of the established encoder's file for the same pixels and settings.</summary>
    private static long EstablishedSize(uint[] px, int width, int height, Vp8LEncodeOptions options)
    {
        var rgba = new byte[px.Length * 4];
        for (var i = 0; i < px.Length; i++)
        {
            rgba[4 * i] = (byte)(px[i] >> 16);
            rgba[(4 * i) + 1] = (byte)(px[i] >> 8);
            rgba[(4 * i) + 2] = (byte)px[i];
            rgba[(4 * i) + 3] = (byte)(px[i] >> 24);
        }

        using var image = new MagickImage(rgba, new PixelReadSettings((uint)width, (uint)height, StorageType.Char, PixelMapping.RGBA));
        image.Settings.SetDefine(MagickFormat.WebP, "lossless", "true");
        image.Settings.SetDefine(MagickFormat.WebP, "method", options.Method.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (options.Exact)
        {
            image.Settings.SetDefine(MagickFormat.WebP, "exact", "true");
        }

        return image.ToByteArray(MagickFormat.WebP).Length;
    }
}
