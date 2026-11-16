namespace Indiko.Imaging.Formats;

/// <summary>The built-in formats.</summary>
public static class ImageFormats
{
    /// <summary>JPEG (ITU-T T.81).</summary>
    public static ImageFormat Jpeg { get; } = new JpegFormat();

    /// <summary>PNG and APNG.</summary>
    public static ImageFormat Png { get; } = new PngFormat();

    /// <summary>GIF.</summary>
    public static ImageFormat Gif { get; } = new GifFormat();

    /// <summary>WebP.</summary>
    public static ImageFormat Webp { get; } = new WebpFormat();

    /// <summary>TIFF.</summary>
    public static ImageFormat Tiff { get; } = new TiffFormat();

    /// <summary>Windows bitmap.</summary>
    public static ImageFormat Bmp { get; } = new BmpFormat();

    /// <summary>QOI.</summary>
    public static ImageFormat Qoi { get; } = new QoiFormat();

    /// <summary>Netpbm: PBM, PGM, PPM.</summary>
    public static ImageFormat Netpbm { get; } = new NetpbmFormat();

    /// <summary>Windows icon.</summary>
    public static ImageFormat Ico { get; } = new IconFormat(cursor: false);

    /// <summary>Windows cursor.</summary>
    public static ImageFormat Cur { get; } = new IconFormat(cursor: true);

    /// <summary>Windows animated cursor.</summary>
    public static ImageFormat Ani { get; } = new AniFormat();

    /// <summary>OpenEXR.</summary>
    public static ImageFormat Exr { get; } = new ExrFormat();

    /// <summary>Truevision TGA. Has no signature, so it is detected last.</summary>
    public static ImageFormat Tga { get; } = new TgaFormat();

    /// <summary>All built-in formats.</summary>
    public static IReadOnlyList<ImageFormat> All { get; } = [Jpeg, Png, Gif, Webp, Tiff, Bmp, Qoi, Netpbm, Ico, Cur, Ani, Exr, Tga];
}
