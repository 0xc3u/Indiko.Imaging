using ImageMagick;

namespace Indiko.Imaging.Corpus;

/// <summary>One file of the corpus and how to make it.</summary>
internal sealed record CorpusEntry(string Name, int Width, int Height, string Description, Action<string> Write);

/// <summary>
/// The corpus: which files, in which encodings, drawn from which scenes. The scenario catalog
/// refers to these names; the manifest pins their bytes.
/// </summary>
internal static class CorpusSpec
{
    private const uint Seed = 20261116;

    private static readonly (int W, int H) Mp12 = (4000, 3000);
    private static readonly (int W, int H) Mp3 = (2000, 1500);
    private static readonly (int W, int H) Vga = (640, 480);
    private static readonly (int W, int H) A4At300 = (2480, 3508);

    private static readonly Lazy<float[]> Photo12 = new(() => Scenes.Photo(Mp12.W, Mp12.H, Seed));
    private static readonly Lazy<float[]> Alpha12 = new(() => Scenes.Alpha(Mp12.W, Mp12.H, Seed));
    private static readonly Lazy<float[]> Photo3 = new(() => Scenes.Photo(Mp3.W, Mp3.H, Seed + 1));
    private static readonly Lazy<bool[]> Page = new(() => Scenes.Document(A4At300.W, A4At300.H, Seed + 2));

    public static IReadOnlyList<CorpusEntry> Entries { get; } =
    [
        // The 12-megapixel photograph: the size a phone or camera produces, in the formats that carry photographs.
        Rgb("photo-12mp.png", Mp12, Photo12, "12 MP photograph, PNG truecolour 8-bit, default compression",
            (img, path) => img.Write(path, MagickFormat.Png24)),
        Entry("photo-12mp-rgba.png", Mp12, "12 MP photograph with soft-edged alpha, PNG truecolour+alpha 8-bit", path =>
        {
            using var img = Rgba8(Photo12.Value, Alpha12.Value, Mp12);
            Png(img).Write(path, MagickFormat.Png32);
        }),
        Entry("photo-12mp-16bit.png", Mp12, "12 MP photograph, PNG truecolour 16-bit", path =>
        {
            using var img = Rgb16(Photo12.Value, Mp12);
            img.Depth = 16;
            Png(img).Write(path, MagickFormat.Png48);
        }),
        Rgb("photo-12mp-palette.png", Mp12, Photo12, "12 MP photograph quantised to 256 colours, PNG indexed 8-bit", (img, path) =>
        {
            img.Quantize(new QuantizeSettings { Colors = 256, DitherMethod = DitherMethod.FloydSteinberg });
            img.Write(path, MagickFormat.Png8);
        }),
        Rgb("photo-12mp-interlaced.png", Mp12, Photo12, "12 MP photograph, PNG truecolour 8-bit, Adam7 interlaced", (img, path) =>
        {
            img.Settings.Interlace = Interlace.Png;
            img.Write(path, MagickFormat.Png24);
        }),
        Rgb("photo-12mp-420.jpg", Mp12, Photo12, "12 MP photograph, baseline JPEG, quality 85, 4:2:0", (img, path) =>
            Jpeg(img, 85, "4:2:0").Write(path, MagickFormat.Jpeg)),
        Rgb("photo-12mp-444.jpg", Mp12, Photo12, "12 MP photograph, baseline JPEG, quality 90, 4:4:4", (img, path) =>
            Jpeg(img, 90, "4:4:4").Write(path, MagickFormat.Jpeg)),
        Rgb("photo-12mp-progressive.jpg", Mp12, Photo12, "12 MP photograph, progressive JPEG, quality 85, 4:2:0", (img, path) =>
        {
            Jpeg(img, 85, "4:2:0").Settings.Interlace = Interlace.Jpeg;
            img.Write(path, MagickFormat.Jpeg);
        }),
        Rgb("photo-12mp-lossy.webp", Mp12, Photo12, "12 MP photograph, lossy WebP, quality 75, method 4", (img, path) =>
        {
            img.Quality = 75;
            img.Settings.SetDefine(MagickFormat.WebP, "method", "4");
            img.Write(path, MagickFormat.WebP);
        }),
        Rgb("photo-12mp-lossless.webp", Mp12, Photo12, "12 MP photograph, lossless WebP, method 4", (img, path) =>
        {
            img.Settings.SetDefine(MagickFormat.WebP, "lossless", "true");
            img.Settings.SetDefine(MagickFormat.WebP, "method", "4");
            img.Write(path, MagickFormat.WebP);
        }),

        // The 3-megapixel photograph: for the formats that carry pictures less often, and for operations
        // whose cost grows faster than the pixel count.
        Rgb("photo-3mp-cmyk.jpg", Mp3, Photo3, "3 MP photograph converted to CMYK, baseline JPEG, quality 90", (img, path) =>
        {
            img.ColorSpace = ColorSpace.CMYK;
            Jpeg(img, 90, "1x1").Write(path, MagickFormat.Jpeg);
        }),
        Rgb("photo-3mp-arith.jpg", Mp3, Photo3, "3 MP photograph, arithmetic-coded sequential JPEG, quality 90, 4:2:0", (img, path) =>
        {
            Jpeg(img, 90, "4:2:0").Settings.SetDefine(MagickFormat.Jpeg, "arithmetic-coding", "true");
            img.Write(path, MagickFormat.Jpeg);
        }),
        Rgb("photo-3mp-arith-progressive.jpg", Mp3, Photo3, "3 MP photograph, arithmetic-coded progressive JPEG, quality 90, 4:2:0", (img, path) =>
        {
            Jpeg(img, 90, "4:2:0").Settings.SetDefine(MagickFormat.Jpeg, "arithmetic-coding", "true");
            img.Settings.Interlace = Interlace.Jpeg;
            img.Write(path, MagickFormat.Jpeg);
        }),
        Rgb("photo-3mp.gif", Mp3, Photo3, "3 MP photograph quantised to 256 colours with Floyd-Steinberg, GIF", (img, path) =>
        {
            img.Quantize(new QuantizeSettings { Colors = 256, DitherMethod = DitherMethod.FloydSteinberg });
            img.Write(path, MagickFormat.Gif);
        }),
        Rgb("photo-3mp.bmp", Mp3, Photo3, "3 MP photograph, BMP 24-bit, BITMAPINFOHEADER", (img, path) =>
            img.Write(path, MagickFormat.Bmp3)),
        Rgb("photo-3mp.tga", Mp3, Photo3, "3 MP photograph, TGA 24-bit uncompressed", (img, path) =>
        {
            img.Settings.Compression = CompressionMethod.NoCompression;
            img.Write(path, MagickFormat.Tga);
        }),
        Rgb("photo-3mp-rle.tga", Mp3, Photo3, "3 MP photograph, TGA 24-bit run-length encoded", (img, path) =>
        {
            img.Settings.Compression = CompressionMethod.RLE;
            img.Write(path, MagickFormat.Tga);
        }),
        Rgb("photo-3mp-lzw.tif", Mp3, Photo3, "3 MP photograph, TIFF RGB 8-bit, LZW with horizontal predictor, strips", (img, path) =>
            Tiff(img, CompressionMethod.LZW, predictor: true).Write(path, MagickFormat.Tiff)),
        Rgb("photo-3mp-deflate.tif", Mp3, Photo3, "3 MP photograph, TIFF RGB 8-bit, Deflate with horizontal predictor, strips", (img, path) =>
            Tiff(img, CompressionMethod.Zip, predictor: true).Write(path, MagickFormat.Tiff)),
        Rgb("photo-3mp-packbits.tif", Mp3, Photo3, "3 MP photograph, TIFF RGB 8-bit, PackBits", (img, path) =>
            Tiff(img, CompressionMethod.RLE, predictor: false).Write(path, MagickFormat.Tiff)),
        Rgb("photo-3mp.qoi", Mp3, Photo3, "3 MP photograph, QOI RGB", (img, path) =>
            img.Write(path, MagickFormat.Qoi)),
        Rgb("photo-3mp.ppm", Mp3, Photo3, "3 MP photograph, binary PPM 8-bit", (img, path) =>
            img.Write(path, MagickFormat.Ppm)),
        Rgb("photo-3mp.pgm", Mp3, Photo3, "3 MP photograph in greyscale, binary PGM 8-bit", (img, path) =>
        {
            img.ColorType = ColorType.Grayscale;
            img.Write(path, MagickFormat.Pgm);
        }),
        Entry("photo-3mp-half.exr", Mp3, "3 MP photograph, OpenEXR RGB half float", path =>
        {
            using var img = RgbFloat(Photo3.Value, Mp3);
            img.Write(path, MagickFormat.Exr);
        }),

        // The printed page: bilevel material.
        Entry("doc-a4-g4.tif", A4At300, "A4 page of text at 300 dpi, bilevel TIFF, CCITT Group 4", path =>
        {
            using var img = Bilevel(Page.Value, A4At300);
            img.Settings.Compression = CompressionMethod.Group4;
            img.Write(path, MagickFormat.Tiff);
        }),
        Entry("doc-a4.pbm", A4At300, "A4 page of text at 300 dpi, binary PBM", path =>
        {
            using var img = Bilevel(Page.Value, A4At300);
            img.Write(path, MagickFormat.Pbm);
        }),

        // Small pictures: per-call overhead, upscaling, and the operations too slow for 12 MP.
        Entry("small-vga.png", Vga, "640×480 photograph, PNG truecolour 8-bit", path =>
        {
            using var img = Rgb8(Scenes.Photo(Vga.W, Vga.H, Seed + 3), Vga);
            Png(img).Write(path, MagickFormat.Png24);
        }),
        Entry("overlay-vga-rgba.png", Vga, "640×480 photograph with soft-edged alpha, for compositing, PNG truecolour+alpha", path =>
        {
            using var img = Rgba8(Scenes.Photo(Vga.W, Vga.H, Seed + 4), Scenes.Alpha(Vga.W, Vga.H, Seed + 4), Vga);
            Png(img).Write(path, MagickFormat.Png32);
        }),
        Entry("anim-vga-20f.gif", Vga, "640×480 loop of 20 frames at 20 fps, GIF, full frames", path =>
            Animation(MagickFormat.Gif, path)),
        Entry("anim-vga-20f.webp", Vga, "640×480 loop of 20 frames at 20 fps, lossy WebP quality 75", path =>
            Animation(MagickFormat.WebP, path)),
        Entry("icon-multi.ico", (256, 256), "Icon with 16, 32, 48 and 256 px images, 32-bit with alpha", path =>
        {
            using var icons = new MagickImageCollection();
            foreach (var size in new[] { 256, 48, 32, 16 })
            {
                var dims = (size, size);
                icons.Add(Rgba8(Scenes.Photo(size, size, Seed + 5), Scenes.Alpha(size, size, Seed + 5), dims));
            }

            icons.Write(path, MagickFormat.Ico);
        }),
    ];

    private static CorpusEntry Entry(string name, (int W, int H) size, string description, Action<string> write) =>
        new(name, size.W, size.H, description, write);

    private static CorpusEntry Rgb(string name, (int W, int H) size, Lazy<float[]> scene, string description, Action<MagickImage, string> write) =>
        new(name, size.W, size.H, description, path =>
        {
            using var img = Rgb8(scene.Value, size);
            Png(img);
            write(img, path);
        });

    private static void Animation(MagickFormat format, string path)
    {
        const int Frames = 20;
        using var frames = new MagickImageCollection();
        for (var i = 0; i < Frames; i++)
        {
            var frame = Rgb8(Scenes.AnimationFrame(Vga.W, Vga.H, i, Frames, Seed + 6), Vga);
            frame.AnimationDelay = 5;
            frame.AnimationIterations = 0;
            frame.GifDisposeMethod = GifDisposeMethod.None;
            frame.Quality = 75;
            frames.Add(frame);
        }

        frames.Write(path, format);
    }

    private static MagickImage Png(MagickImage img)
    {
        // Dates and times would make every run's bytes different.
        img.Settings.SetDefine(MagickFormat.Png, "exclude-chunks", "date,time");
        return img;
    }

    private static MagickImage Jpeg(MagickImage img, uint quality, string sampling)
    {
        img.Quality = quality;
        img.Settings.SetDefine(MagickFormat.Jpeg, "sampling-factor", sampling);
        return img;
    }

    private static MagickImage Tiff(MagickImage img, CompressionMethod compression, bool predictor)
    {
        img.Settings.Compression = compression;
        if (predictor)
        {
            img.Settings.SetDefine(MagickFormat.Tiff, "predictor", "2");
        }

        return img;
    }

    private static MagickImage Rgb8(float[] rgb, (int W, int H) size)
    {
        var bytes = new byte[rgb.Length];
        for (var i = 0; i < rgb.Length; i++)
        {
            bytes[i] = (byte)(rgb[i] * 255f + 0.5f);
        }

        return FromPixels(bytes, size, StorageType.Char, PixelMapping.RGB);
    }

    private static MagickImage Rgba8(float[] rgb, float[] alpha, (int W, int H) size)
    {
        var bytes = new byte[alpha.Length * 4];
        for (var p = 0; p < alpha.Length; p++)
        {
            bytes[p * 4 + 0] = (byte)(rgb[p * 3 + 0] * 255f + 0.5f);
            bytes[p * 4 + 1] = (byte)(rgb[p * 3 + 1] * 255f + 0.5f);
            bytes[p * 4 + 2] = (byte)(rgb[p * 3 + 2] * 255f + 0.5f);
            bytes[p * 4 + 3] = (byte)(alpha[p] * 255f + 0.5f);
        }

        return FromPixels(bytes, size, StorageType.Char, PixelMapping.RGBA);
    }

    private static MagickImage Rgb16(float[] rgb, (int W, int H) size)
    {
        var bytes = new byte[rgb.Length * 2];
        for (var i = 0; i < rgb.Length; i++)
        {
            var value = (ushort)(rgb[i] * 65535f + 0.5f);
            bytes[i * 2] = (byte)value;
            bytes[i * 2 + 1] = (byte)(value >> 8);
        }

        return FromPixels(bytes, size, StorageType.Short, PixelMapping.RGB);
    }

    private static MagickImage RgbFloat(float[] rgb, (int W, int H) size)
    {
        var bytes = new byte[rgb.Length * 4];
        Buffer.BlockCopy(rgb, 0, bytes, 0, bytes.Length);
        return FromPixels(bytes, size, StorageType.Float, PixelMapping.RGB);
    }

    private static MagickImage Bilevel(bool[] ink, (int W, int H) size)
    {
        var bytes = new byte[ink.Length * 3];
        for (var i = 0; i < ink.Length; i++)
        {
            var v = ink[i] ? (byte)0 : (byte)255;
            bytes[i * 3] = v;
            bytes[i * 3 + 1] = v;
            bytes[i * 3 + 2] = v;
        }

        var img = FromPixels(bytes, size, StorageType.Char, PixelMapping.RGB);
        img.ColorType = ColorType.Bilevel;
        return img;
    }

    private static MagickImage FromPixels(byte[] bytes, (int W, int H) size, StorageType storage, PixelMapping mapping)
    {
        var img = new MagickImage();
        img.ReadPixels(bytes, new PixelReadSettings((uint)size.W, (uint)size.H, storage, mapping));
        return img;
    }
}
