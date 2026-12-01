using Indiko.Imaging.Formats;
using Indiko.Imaging.Formats.Bmp;
using Indiko.Imaging.Formats.Exr;
using Indiko.Imaging.Formats.Gif;
using Indiko.Imaging.Formats.Icon;
using Indiko.Imaging.Formats.Jpeg;
using Indiko.Imaging.Formats.Netpbm;
using Indiko.Imaging.Formats.Png;
using Indiko.Imaging.Formats.Qoi;
using Indiko.Imaging.Formats.Tga;
using Indiko.Imaging.Formats.Tiff;
using Indiko.Imaging.Formats.Webp;
using Indiko.Imaging.Icc;
using Indiko.Imaging.Memory;
using Indiko.Imaging.Metadata;

namespace Indiko.Imaging.Fuzz;

/// <summary>
/// The starting inputs: small pictures drawn in code and written by the library's own encoders
/// in every variant they offer, so that each decoder path has a well-formed file to start from.
/// Small, because a fuzzer's speed is executions per second.
/// </summary>
internal static class Seeds
{
    public static List<(string Name, byte[] Data)> Create(Action<string>? skipped = null)
    {
        var seeds = new List<(string, byte[])>();

        void Add(string name, Func<Image> picture, ImageEncoder encoder)
        {
            try
            {
                using var image = picture();
                using var stream = new MemoryStream();
                image.Save(stream, encoder);
                seeds.Add((name, stream.ToArray()));
            }
            catch (Exception e) when (e is ImagingException or ArgumentException or NotSupportedException or InvalidOperationException)
            {
                skipped?.Invoke($"{name}: {e.Message}");
            }
        }

        Image Rgba() => Picture(17, 11, alpha: true);
        Image Rgb() => Picture(17, 11, alpha: false);
        Image Gray() => Convert(Rgb(), PixelFormat.Gray8);
        Image Deep() => Convert(Rgba(), PixelFormat.Rgba16);
        Image Float() => Convert(Rgba(), PixelFormat.RgbaF32);
        Image Square(int size) => Picture(size, size, alpha: true);
        Image Tagged() => WithMetadata(Picture(16, 12, alpha: false));
        Image Animated() => Animation(12, 8, 3);

        // PNG
        Add("png-rgba", Rgba, new PngEncoder());
        Add("png-rgb", Rgb, new PngEncoder());
        Add("png-gray", Gray, new PngEncoder());
        Add("png-gray-alpha", Rgba, new PngEncoder { ColorType = PngColorType.GrayscaleAlpha });
        Add("png-palette", Rgba, new PngEncoder { ColorType = PngColorType.Palette });
        Add("png-16", Deep, new PngEncoder());
        Add("png-interlaced", Rgba, new PngEncoder { Interlace = true });
        Add("png-interlaced-16", Deep, new PngEncoder { Interlace = true });
        Add("png-gamma", Rgb, new PngEncoder { Gamma = 0.45455f });
        foreach (var depth in new[] { 1, 2, 4 })
        {
            Add($"png-gray-{depth}", Gray, new PngEncoder { ColorType = PngColorType.Grayscale, BitDepth = depth });
            Add($"png-palette-{depth}", Rgb, new PngEncoder { ColorType = PngColorType.Palette, BitDepth = depth });
        }

        Add("png-metadata", Tagged, new PngEncoder());
        Add("apng", Animated, new PngEncoder { LoopCount = 0 });
        Add("png-1x1", () => Picture(1, 1, alpha: true), new PngEncoder());

        // JPEG
        foreach (var sub in Enum.GetValues<JpegSubsampling>())
        {
            Add($"jpeg-{sub}", Rgb, new JpegEncoder { Subsampling = sub });
        }

        foreach (var color in Enum.GetValues<JpegColorType>())
        {
            Add($"jpeg-{color}", Rgb, new JpegEncoder { ColorType = color });
            Add($"jpeg-{color}-progressive", Rgb, new JpegEncoder { ColorType = color, Progressive = true });
        }

        Add("jpeg-progressive-420", Rgb, new JpegEncoder { Progressive = true, Subsampling = JpegSubsampling.Ratio420 });
        Add("jpeg-restart", Rgb, new JpegEncoder { RestartRows = 1 });
        Add("jpeg-gray", Gray, new JpegEncoder());
        Add("jpeg-metadata", Tagged, new JpegEncoder());
        Add("jpeg-q100", Rgb, new JpegEncoder { Quality = 100 });
        Add("jpeg-q5", Rgb, new JpegEncoder { Quality = 5 });
        Add("jpeg-odd", () => Picture(33, 17, alpha: false), new JpegEncoder { Subsampling = JpegSubsampling.Ratio420 });

        // The encoder writes 8 bits only. The same files declared as 12-bit precision are still
        // well formed, and reach the 12-bit output path in every process the encoder writes.
        foreach (var (name, data) in seeds.Where(s => s.Item1.StartsWith("jpeg-", StringComparison.Ordinal)).ToList())
        {
            if (WithJpegPrecision(data, 12) is { } deep)
            {
                seeds.Add((name + "-12bit", deep));
            }
        }

        // WebP
        Add("webp-lossy", Rgb, new WebpEncoder());
        Add("webp-lossy-alpha", Rgba, new WebpEncoder());
        Add("webp-lossy-alpha-raw", Rgba, new WebpEncoder { AlphaCompression = WebpAlphaCompression.None });
        foreach (var filter in Enum.GetValues<WebpAlphaFilter>())
        {
            Add($"webp-alpha-{filter}", Rgba, new WebpEncoder { AlphaFilter = filter });
        }

        Add("webp-lossy-sns", Rgb, new WebpEncoder { SpatialNoiseShaping = 100, FilterStrength = 100, FilterSharpness = 7, Method = 6, EntropyPasses = 3 });
        Add("webp-lossless", Rgb, new WebpEncoder { Lossless = true });
        Add("webp-lossless-alpha", Rgba, new WebpEncoder { Lossless = true });
        Add("webp-lossless-exact", Rgba, new WebpEncoder { Lossless = true, Exact = true, Method = 6 });
        Add("webp-near-lossless", Rgba, new WebpEncoder { Lossless = true, NearLossless = 60 });
        Add("webp-lossless-palette", () => Convert(Rgb(), PixelFormat.Gray8), new WebpEncoder { Lossless = true });
        Add("webp-metadata", Tagged, new WebpEncoder());
        Add("webp-animated", Animated, new WebpEncoder { LoopCount = 0 });
        Add("webp-animated-lossless", Animated, new WebpEncoder { Lossless = true, LoopCount = 2 });

        // GIF
        Add("gif", Rgba, new GifEncoder());
        Add("gif-interlaced", Rgba, new GifEncoder { Interlace = true });
        Add("gif-animated", Animated, new GifEncoder { LoopCount = 0 });
        Add("gif-animated-local", Animated, new GifEncoder { ColorTableMode = ColorTableMode.Local, DeduplicateFrames = false });

        // TIFF
        foreach (var compression in Enum.GetValues<TiffCompression>())
        {
            var bilevel = compression is TiffCompression.CcittT4 or TiffCompression.CcittT6;
            Add($"tiff-{compression}", bilevel ? Gray : Rgba, new TiffEncoder { Compression = compression, BitsPerPixel = bilevel ? 1 : null, RowsPerStrip = 4 });
        }

        Add("tiff-predictor", Rgba, new TiffEncoder { Compression = TiffCompression.Lzw, Predictor = TiffPredictor.Horizontal });
        Add("tiff-predictor-16", Deep, new TiffEncoder { Compression = TiffCompression.Deflate, Predictor = TiffPredictor.Horizontal });
        Add("tiff-16", Deep, new TiffEncoder());
        Add("tiff-float", Float, new TiffEncoder { FloatingPoint = true });
        Add("tiff-float-predictor", Float, new TiffEncoder { FloatingPoint = true, Compression = TiffCompression.Deflate, Predictor = TiffPredictor.Horizontal });
        foreach (var photometric in Enum.GetValues<TiffPhotometric>())
        {
            Add($"tiff-{photometric}", Rgb, new TiffEncoder { Photometric = photometric });
        }

        Add("tiff-bilevel", Gray, new TiffEncoder { BitsPerPixel = 1 });
        Add("tiff-4bit", () => Picture(4, 4, alpha: false), new TiffEncoder { Photometric = TiffPhotometric.Palette, BitsPerPixel = 4 });
        Add("tiff-metadata", Tagged, new TiffEncoder());
        Add("tiff-pages", Animated, new TiffEncoder { Compression = TiffCompression.PackBits });

        // BMP
        foreach (var bits in new int?[] { 1, 4, 8, 16, 24, 32 })
        {
            Add($"bmp-{bits}", Rgba, new BmpEncoder { BitsPerPixel = bits });
        }

        foreach (var layout in Enum.GetValues<BmpSixteenBitLayout>())
        {
            Add($"bmp-16-{layout}", Rgba, new BmpEncoder { BitsPerPixel = 16, SixteenBitLayout = layout });
        }

        Add("bmp-top-down", Rgb, new BmpEncoder { TopDown = true });
        Add("bmp-alpha", Rgba, new BmpEncoder { KeepTransparency = true });

        // TGA
        foreach (var bits in Enum.GetValues<TgaBitsPerPixel>())
        {
            foreach (var compression in Enum.GetValues<TgaCompression>())
            {
                Add($"tga-{bits}-{compression}", bits == TgaBitsPerPixel.Bit8 ? Gray : Rgba, new TgaEncoder { BitsPerPixel = bits, Compression = compression, Origin = compression == TgaCompression.None ? TgaOrigin.TopLeft : TgaOrigin.BottomLeft });
            }
        }

        // QOI
        Add("qoi-rgb", Rgb, new QoiEncoder { Channels = QoiChannels.Rgb });
        Add("qoi-rgba", Rgba, new QoiEncoder { Channels = QoiChannels.Rgba });

        // Netpbm
        foreach (var encoding in Enum.GetValues<NetpbmEncoding>())
        {
            foreach (var color in Enum.GetValues<NetpbmColor>())
            {
                Add($"pnm-{encoding}-{color}", Rgb, new NetpbmEncoder { Encoding = encoding, Color = color });
            }

            Add($"pnm-{encoding}-16", Deep, new NetpbmEncoder { Encoding = encoding, SixteenBit = true });
            Add($"pnm-{encoding}-max1000", Rgb, new NetpbmEncoder { Encoding = encoding, MaxValue = 1000 });
        }

        // OpenEXR
        foreach (var compression in new[] { ExrCompression.None, ExrCompression.Rle, ExrCompression.Zips, ExrCompression.Zip })
        {
            Add($"exr-{compression}", Float, new ExrEncoder { Compression = compression, PixelType = ExrPixelType.Half });
        }

        // The encoder writes only the zlib and RLE methods. For the others, a ZIP file with its
        // compression attribute changed: the decompressor then starts on data not meant for it.
        if (seeds.Find(x => x.Item1 == "exr-Zip").Item2 is { } zip)
        {
            foreach (var other in new[] { ExrCompression.Piz, ExrCompression.Pxr24, ExrCompression.B44, ExrCompression.B44A, ExrCompression.Dwaa, ExrCompression.Dwab })
            {
                if (WithExrCompression(zip, other) is { } patched)
                {
                    seeds.Add(($"exr-as-{other}", patched));
                }
            }
        }

        Add("exr-float", Float, new ExrEncoder { PixelType = ExrPixelType.SingleFloat, Compression = ExrCompression.Zip });
        Add("exr-uint", Float, new ExrEncoder { PixelType = ExrPixelType.UnsignedInt, Compression = ExrCompression.Zips });

        // ICO, CUR, ANI
        Add("ico-png", () => Square(16), new IconEncoder { Compression = IconCompression.Png });
        Add("ico-bitmap", () => Square(16), new IconEncoder { Compression = IconCompression.Bitmap });
        Add("ico-sizes", () => Square(32), new IconEncoder { Sizes = [8, 16, 32] });
        foreach (var bits in new[] { 1, 4, 8, 24 })
        {
            Add($"ico-{bits}", () => Square(16), new IconEncoder { Compression = IconCompression.Bitmap, BitsPerPixel = bits });
        }

        Add("cur", () => Square(16), new CursorEncoder { Hotspot = new Point(3, 4) });
        Add("ani", () => Animation(16, 16, 3), new AniEncoder { DefaultDuration = TimeSpan.FromMilliseconds(50) });

        // Metadata blocks on their own, for the parsers' direct entry points.
        seeds.Add(("exif", ExifBlock()));
        seeds.Add(("icc-v4", IccProfile.CreateSrgb().ToBytes()));
        seeds.Add(("icc-v2", IccProfile.CreateSrgbV2().ToBytes()));
        seeds.Add(("iptc", IptcBlock()));

        return seeds;
    }

    /// <summary>A gradient with a disc and a few hard edges: smooth and sharp content both.</summary>
    internal static Image Picture(int width, int height, bool alpha, int phase = 0)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                var dx = x - width / 2;
                var dy = y - height / 2;
                var inside = dx * dx + dy * dy < width * height / 6;
                pixels[i] = (byte)((x * 255 / Math.Max(1, width - 1) + phase * 40) & 0xFF);
                pixels[i + 1] = (byte)(y * 255 / Math.Max(1, height - 1));
                pixels[i + 2] = inside ? (byte)220 : (byte)((x ^ y) * 16);
                pixels[i + 3] = alpha ? (byte)(inside ? 255 : (x + y) * 12 & 0xFF) : (byte)255;
            }
        }

        return Image.FromPixels(pixels, width, height, ExchangeFormat.Rgba8);
    }

    private static Image Animation(int width, int height, int frames)
    {
        var image = Picture(width, height, alpha: true);
        image.Frames.Root.Metadata.Duration = TimeSpan.FromMilliseconds(40);
        for (var i = 1; i < frames; i++)
        {
            using var next = Picture(width, height, alpha: true, phase: i);
            image.Frames.Add(next.Frames.Root.Pixels.Clone(image.Configuration.Allocator), new FrameMetadata { Duration = TimeSpan.FromMilliseconds(40 * (i + 1)) });
        }

        return image;
    }

    /// <summary>The file with its <c>compression</c> attribute set to <paramref name="compression"/>.</summary>
    private static byte[]? WithExrCompression(byte[] file, ExrCompression compression)
    {
        ReadOnlySpan<byte> name = "compression\0compression\0"u8;
        var at = file.AsSpan().IndexOf(name);
        if (at < 0)
        {
            return null;
        }

        var patched = (byte[])file.Clone();
        patched[at + name.Length + 4] = (byte)compression;
        return patched;
    }

    /// <summary>The file with the precision of its frame header set to <paramref name="bits"/>.</summary>
    private static byte[]? WithJpegPrecision(byte[] file, byte bits)
    {
        for (var at = 2; at + 4 < file.Length && file[at] == 0xFF;)
        {
            var marker = file[at + 1];
            if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC9 or 0xCA)
            {
                var patched = (byte[])file.Clone();
                patched[at + 4] = bits;
                return patched;
            }

            if (marker == 0xDA)
            {
                return null;
            }

            at += 2 + ((file[at + 2] << 8) | file[at + 3]);
        }

        return null;
    }

    private static Image Convert(Image image, PixelFormat format)
    {
        using (image)
        {
            return image.ConvertTo(format);
        }
    }

    private static Image WithMetadata(Image image)
    {
        image.Metadata.SetExifProfile(new ExifProfile { Make = "Fuzz", Model = "Seed", Orientation = ExifOrientation.RightTop, Software = "Indiko.Imaging.Fuzz", PixelXDimension = 16, PixelYDimension = 12 });
        image.Metadata.Icc = IccProfile.CreateSrgb().ToBytes();
        image.Metadata.SetXmpProfile(new XmpProfile(System.Xml.Linq.XDocument.Parse("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><t>seed</t></x:xmpmeta>")));
        image.Metadata.SetIptcProfile(IptcProfile.Parse(IptcBlock()));
        return image;
    }

    private static byte[] ExifBlock() =>
        new ExifProfile { Make = "Fuzz", Model = "Seed", Orientation = ExifOrientation.LeftBottom, Software = "Indiko.Imaging.Fuzz", PixelXDimension = 640, PixelYDimension = 480 }.ToBytes();

    private static byte[] IptcBlock()
    {
        var iptc = new IptcProfile();
        iptc.SetValue(IptcTag.ObjectName, "Seed");
        iptc.SetValue(IptcTag.Keywords, "fuzz");
        return iptc.ToBytes();
    }
}
