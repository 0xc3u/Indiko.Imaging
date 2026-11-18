using Indiko.Imaging;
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
using Indiko.Imaging.Metadata;
using Indiko.Imaging.Processing;

// A picture made in code, so the sample needs no files: a gradient with a soft disc on it.
const int Width = 96, Height = 64;
var pixels = new byte[Width * Height * 4];
for (var y = 0; y < Height; y++)
{
    for (var x = 0; x < Width; x++)
    {
        var i = (y * Width + x) * 4;
        var inside = (x - 48) * (x - 48) + (y - 32) * (y - 32) < 400;
        pixels[i] = (byte)(x * 255 / (Width - 1));
        pixels[i + 1] = (byte)(y * 255 / (Height - 1));
        pixels[i + 2] = inside ? (byte)230 : (byte)40;
        pixels[i + 3] = 255;
    }
}

using var source = Image.FromPixels(pixels, Width, Height, ExchangeFormat.Rgba8);
source.Metadata.Exif = new ExifProfile { Orientation = ExifOrientation.TopLeft, Software = "AOT sample" }.ToBytes();
source.Metadata.Icc = IccProfile.CreateSrgb().ToBytes();

// Processing: resize in linear light, blur, a colour adjustment, a turn.
using var processed = source.Derive(p => p
    .Resize(new ResizeOptions { Size = new Size(48, 32), Linear = true })
    .GaussianBlur(0.8f)
    .Brightness(1.05f)
    .Rotate(RotateMode.Rotate90));
Check(processed.Size == new Size(32, 48), "processing");

ImageEncoder[] encoders =
[
    new PngEncoder(), new JpegEncoder(), new WebpEncoder(), new WebpEncoder { Lossless = true },
    new GifEncoder(), new TiffEncoder(), new BmpEncoder(), new TgaEncoder(), new QoiEncoder(),
    new NetpbmEncoder(), new ExrEncoder(), new IconEncoder(),
];

var failures = 0;
foreach (var encoder in encoders)
{
    var name = encoder.GetType().Name;
    try
    {
        using var stream = new MemoryStream();
        processed.Save(stream, encoder);
        var bytes = stream.ToArray();
        var info = Image.Identify(bytes);
        using var decoded = Image.Load(bytes);
        Check(decoded.Size == processed.Size && info.Size == processed.Size, name);
        Console.WriteLine($"{name,-16} {info.Format.Name,-8} {bytes.Length,8:N0} bytes  ok");
    }
    catch (Exception e)
    {
        failures++;
        Console.WriteLine($"{name,-16} FAILED: {e.GetType().Name}: {e.Message}");
    }
}

// Metadata and colour management.
var exif = source.Metadata.GetExifProfile();
Check(exif?.Software == "AOT sample", "EXIF");
using var converted = source.Clone();
converted.ConvertColorProfile(IccProfile.CreateSrgbV2());
Check(converted.Size == source.Size, "ICC");

Console.WriteLine(failures == 0 ? "All round trips passed." : $"{failures} round trip(s) failed.");
return failures == 0 ? 0 : 1;

static void Check(bool condition, string what)
{
    if (!condition)
    {
        throw new InvalidOperationException($"Check failed: {what}.");
    }
}
