using ImageMagick;
using Indiko.Imaging.Benchmarks;
using Indiko.Imaging.Formats;
using Indiko.Imaging.Formats.Gif;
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

                // GIF is lossy through quantisation; "exact" compares both decodes of the same file.
                ("gif wu fs", new GifEncoder(), true),
                ("gif octree", new GifEncoder { Quantizer = new Processing.Quantization.OctreeQuantizer() }, true),
                ("gif no dither", new GifEncoder { Quantizer = new Processing.Quantization.WuQuantizer { Dither = null } }, true),
                ("gif local table", new GifEncoder { ColorTableMode = GifColorTableMode.Local }, true),
                ("gif interlaced", new GifEncoder { Interlace = true }, true),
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

        failures += CheckGifFrames(folder);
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
}
