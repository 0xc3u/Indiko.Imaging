# Indiko.Imaging

Fully managed, cross-platform image decoding, encoding and processing for .NET.

- **100 % managed.** No native libraries and no platform packages. Trimming- and
  Native-AOT-compatible.
- **Fast.** 8-bit work in integer arithmetic, row-wise operations fused into one pass, decoders
  that produce a reduced size directly, and a speed gate on every change.
- **Colour-correct.** ICC v2/v4 profiles are honoured on decode, and resampling can work in
  linear light.
- **No dependencies.** Apache 2.0.

## Formats

JPEG, PNG/APNG, GIF, WebP, TIFF, BMP, TGA, PBM/PGM/PPM, QOI, ICO/CUR/ANI and OpenEXR, each
decoded and encoded. EXIF, ICC, IPTC, XMP and CICP metadata are kept across conversions.

## Quick start

```csharp
using Indiko.Imaging;
using Indiko.Imaging.Formats.Jpeg;
using Indiko.Imaging.Processing;

using var image = Image.Load("photo.jpg");
image.AutoOrient();

using var thumbnail = image.Derive(p => p
    .Resize(new ResizeOptions { Size = new Size(800, 800), Mode = FitMode.Max, Linear = true })
    .GaussianBlur(0.5f));

thumbnail.Save("thumbnail.webp");                              // format from the extension
thumbnail.Save("thumbnail.jpg", new JpegEncoder { Quality = 85 });
```

Only what you need is decoded:

```csharp
var info = Image.Identify("photo.jpg");                     // size, format, metadata; no pixels
using var preview = Image.Load("photo.jpg", new LoadOptions { TargetSize = new Size(400, 300) });
```

Pixels in and out, in any common layout:

```csharp
using var fromBuffer = Image.FromPixels(bgra, width, height, ExchangeFormat.Bgra8);
fromBuffer.CopyPixels(rgba, ExchangeFormat.Rgba8);
```

## Links

- Full README (scope, status, image quality): https://github.com/0xc3u/Indiko.Imaging/blob/main/README.md
- Documentation and specification: https://github.com/0xc3u/Indiko.Imaging/tree/main/docs
- Changes: https://github.com/0xc3u/Indiko.Imaging/blob/main/CHANGELOG.md
- Issues: https://github.com/0xc3u/Indiko.Imaging/issues
