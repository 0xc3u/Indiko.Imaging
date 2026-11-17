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
}
