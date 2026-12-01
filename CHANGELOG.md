# Changelog

All notable changes to this project are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project uses
[Semantic Versioning](https://semver.org/).

## [1.1.0] - 2026-12-01

### Added
- `JpegTransform`: turns and mirrors a JPEG's picture data without decoding it to pixels, for
  programs that ignore the EXIF orientation tag. The quantised coefficients are rearranged and
  coded again; APPn and COM segments are kept byte for byte. `IsExact` says whether a transform
  keeps every pixel: a cut MCU edge must end up right or at the bottom. Turning there and back
  gives the picture exactly, for every orientation and subsampling.

### Changed
- Chroma subsampled vertically only (4:4:0, what a turned 4:2:2 becomes) is upsampled by the
  triangle filter, as horizontal subsampling already was, instead of by repeating rows.

## [1.0.0] - 2026-12-01

### Added (JPEG)
- JPEG of 12-bit precision decodes, into `Rgb16` or `Gray16`, with decode-to-size in the
  frequency domain. `Identify` already reported the 16-bit format. Sequential Huffman coding is
  tested against an independent 12-bit file and the 16-bit picture it was encoded from.
  Progressive and arithmetic coding share the entropy decoders of 8-bit files and are exercised
  by the fuzzer, but no 12-bit reference file checks their pixels.
- TIFF pages with JPEG compression convert a decoded strip or tile whose sample size differs
  from the page's, not only one whose channel count does.

### Added (hardening against hostile input)
- `LoadOptions.MaxPixels`, 2²⁸ pixels by default, summed over every frame of a decode. Each
  decoder claims a frame against it before allocating, so a header that declares a huge image,
  or an animation that declares many large frames, is rejected with
  `InvalidImageContentException` before any pixel memory is taken. Nested decodes (the icons of
  an animated cursor, the entries of an icon file) share the limit.
- A fuzzer, `tools/Indiko.Imaging.Fuzz`. It runs mutated inputs through every entry point that
  reads untrusted bytes and reports anything that breaks the contract: an exception other than
  an `ImagingException`, a crash, a hang, leaked pixel memory or an unbounded allocation. See
  [docs/FUZZING.md](docs/FUZZING.md). The inputs it failed on, and its seeds, are replayed by
  the test suite.

### Fixed (found by fuzzing)
- Decoders no longer let index, argument, overflow and division errors escape from damaged
  files; these are now reported as `InvalidImageContentException`. Affected:
  - JPEG: short SOF and DRI segments, empty scan headers, table ids out of range,
    over-subscribed Huffman tables, and progressive scans whose band lies outside the 64
    coefficients. The sequential processes now ignore the band fields, which T.81 fixes.
  - TIFF: SRATIONAL and floating-point fields read as integers, unknown field types, and 64-bit
    byte counts that wrapped a range check.
  - WebP: chunk walks near the end of the file.
  - ANI: more steps than frames.
  - ICO and CUR: an entry whose bitmap header declares JPEG or PNG compression, which only a
    bitmap file may, was read as uncompressed pixels.
  - zlib errors in PNG, TIFF and EXR.
- APNG no longer leaks the pixel buffers of frames it has composed when a later frame fails.
- An EXR whose data window is much larger than its display window is held to the pixel limit;
  the decoder works over the data window and could be made to allocate hundreds of megabytes
  from a file of two kilobytes.
- EXR chunk buffers are sized for the lines a chunk can hold, not the lines its compression
  allows, and buffers over 1 MB are no longer taken from the shared pool, which rounded them up
  to a power of two and kept them after the decode. A ZIP file 11 lines high and 262,161
  pixels wide took 268 MB for this; it now takes 92 MB.
- BMP, Netpbm, QOI and TGA check that the file can hold the pixels it declares before
  allocating for them.
- A JPEG metadata read keeps the last complete frame header instead of a truncated later one.

### Fixed
- Resizing and drawing in linear light, and compositing in general, no longer clip floating-point
  values to 0..1: HDR images keep their highlights. Integer storage still clamps when written.
- EXIF read from a BigTIFF keeps fields stored as LONG8, SLONG8 or IFD8: they are narrowed to
  32 bits when they fit instead of being dropped as damage.
- The VP8 encoder's vector inverse transform and its inverse Walsh–Hadamard transform keep the
  16-bit intermediate of the reference decoder, so reconstruction matches a decoder for every
  coefficient, not only for the ones the encoder produces today.

### Changed (API review, breaking)
- `Point`, `Rectangle` and `ExifOrientation` moved from `Indiko.Imaging.Processing` to
  `Indiko.Imaging`, beside `Size`. Netpbm's public types moved to `Indiko.Imaging.Formats.Netpbm`.
- One type per concept: `GifColorTableMode` is `ColorTableMode`; `PngRenderingIntent` is
  `IccRenderingIntent`; `PngChromaticities` and `ExrChromaticities` are
  `ColorSpaces.Chromaticities` (primaries and white point, `Chromaticities.FromXy`).
- One name per concept: `PngEncoder.RepeatCount` is `LoopCount`; the resampling filter is
  `Resampler` everywhere (`ResizeOptions.Resampler`, `TransformStep.Resampler`, parameters named
  `resampler`); writing several images is `Encode(IEnumerable<Image>, Stream)` on the TIFF, ICO
  and CUR encoders (was `TiffEncoder.EncodePages`, and `IReadOnlyList` for icons).
- `ExifProfile.TryParse` follows the `bool TryParse(…, out profile)` pattern of
  `IccProfile.TryParse`; `IptcProfile.TryParse` is new.
- Removed duplicates: `Rgb.Space` (`Rgb.WorkingSpace` is never null), the `Dithering` enum and
  `ColorQuantizer.Dithering` (set `Dither`), `ProcessingBuilder.LomographMatrix` and
  `PolaroidMatrix` (use `ColorMatrix(ColorMatrices.Lomograph)`); `ColorMatrix` takes an optional
  area like every other step.

### Changed (pixel formats, SPEC §3)
- `NormalizedShort2` and `NormalizedShort4` are held in float storage: 16-bit storage cannot
  hold their 65535 values without loss (0 fell on a rounding boundary and came back as 1).
- Writing signed and normalised layouts rounds half up like every other integer layout
  (was half to even).
- Un-premultiplying through the general path divides instead of multiplying by the reciprocal.
- SPEC §3 states what is vectorised, the rounding and byte-order rules, and the one lossy code
  of the normalised signed layouts; "unknown" alpha is gone, since every layout defines its alpha.

### Added (pixel formats, SPEC §3)
- Exchange formats `GrayAlpha8Premultiplied`, `Rgba16Premultiplied`, `SByte2` and `SByte4`.
- Every `ExchangeFormat` describes itself (`BitsPerPixel`, `BytesPerPixel`, `ChannelCount`,
  `ChannelBits`, `Alpha`, `Storage`); `PixelFormat.Alpha` and `BitsPerComponent`; the
  `AlphaRepresentation` enum.
- Tests for every exchange format in and out, for eighteen more vectorised pairs against the
  general path, and for NaN written to 8 bits.

### Added (packaging)
- Package metadata, a package README for nuget.org, release notes linked, deterministic
  CI builds with Source Link, and a package icon in the INDIKO style.
- The public API is held to a reviewed list by a test.
- A Native AOT sample that round-trips an image through every encoder and decoder; CI publishes
  and runs it on Linux (x64 and ARM64) and Windows.
- CI builds and tests on ARM64 Linux and Windows besides x64 and macOS, and packs the library.

### Changed (one implementation per concept)
- EXIF blocks, the orientation tag and TIFF files are read by one TIFF structure reader. A
  damaged EXIF directory that declares more entries than it holds keeps the ones that fit, and
  no longer takes the bytes after them for the next directory.
- One sRGB transfer function, one CIE Lab f and its inverse, and one 3×3 matrix type serve the
  colour spaces, the ICC engine, linear-light resizing and the TIFF CIELab decoder; the TIFF
  decoder uses the library's D50 white instead of its own copy.
- The VP8 encoder and decoder share their constant tables and their inverse transforms, so the
  encoder predicts from exactly what the decoder reconstructs by construction.
- zlib compression and decompression for PNG chunks, TIFF and EXR go through one helper.

### Added (API review)
- `Image.LoadAsync(string path)`.
- `MetadataExtensions.GetIccProfile` and `SetIccProfile`, beside the EXIF, IPTC and XMP views.
- `PixelFormat.GrayAlpha16`, `Rgba16Premultiplied`, `RgbaF16Premultiplied`; pixel structs
  `Rgb16`, `Gray16`, `GrayAlpha16`.

### Changed (speed gate for M3–M5)
- `DrawImage` into a new image copies and blends in one pass, streaming the untouched rows past
  the cache.
- JPEG quality estimation compares against precomputed Annex K tables with SIMD (identify 3× faster).
- Interlaced and blended PNG inflate ahead on a worker thread while rows are reconstructed;
  Adam7 passes scatter without per-pixel slicing.
- Progressive arithmetic-coded JPEG decodes independent scans in parallel; the QM decoder looks
  up its state transitions by whole statistics bin.

### Added (M5: parity)
- **WebP:** container (simple and extended, ICCP/EXIF/XMP chunks), VP8 lossy decoder, alpha
  with all filters, animation composed with blend and dispose, selectable background handling
  (`WebpDecoder.Background`). `WebpEncoder`: lossy (quality, method 0–6, spatial noise shaping,
  filter strength and sharpness, segments), lossless VP8L (method 0–6, near-lossless, exact),
  compressed or raw alpha, animation storing only changed rectangles.
- **OpenEXR:** scanline decoding of half, float and uint channels with none, RLE, ZIPS, ZIP,
  PXR24, B44 and B44A; `ExrEncoder` for half, float or uint with none, RLE, ZIPS or ZIP.
- **Colour spaces** (`Indiko.Imaging.ColorSpaces`): RGB in 22 working spaces, CIE XYZ, xyY, Lab,
  LCh(ab), Luv, LCh(uv), Hunter Lab, LMS, HSL, HSV, CMYK, YCbCr, YCCK and luma; sRGB, BT.709/2020,
  gamma, L*, PQ and HLG companding; Bradford, von Kries and XYZ-scaling adaptation; standard
  illuminants; any-to-any conversion single and in bulk; CICP mapping; `ConvertWorkingSpace` step.
- **ICC profiles** (`Indiko.Imaging.Icc`): read and write v2 and v4 (byte-exact when unmodified,
  unknown tags kept, profile ID), matrix/TRC, lut8/lut16, lutAtoB/BtoA and multi-process
  transforms with every rendering intent, tetrahedral or trilinear CLUT interpolation, a 480-byte
  built-in sRGB profile. `LoadOptions.ColorProfiles` converts or compacts on decode for every
  format, including CMYK JPEG and TIFF through their profiles; `ConvertColorProfile`.
- **Metadata** (`Indiko.Imaging.Metadata`): typed EXIF (all CIPA DC-008 tags, GPS and
  interoperability IFDs, thumbnails, MakerNote kept in place, unknown tags kept), IPTC IIM 4.2 with
  the UTF-8 marker and Photoshop resource wrapping, XMP as an XML document including JPEG extended
  XMP; per-format metadata for every format, read on decode and used by default on encode;
  quality, background, palette, colour-table mode, CICP, loop count and per-frame duration, blend,
  disposal and stored bounds carry across format conversion; encoders correct EXIF dimensions.
- **Core:** wrap memory owners and unmanaged memory; `SaveAsync`; Base64 data URIs;
  rows of up to three images at once; live allocation counters and leak tracking on allocators.
- TIFF strips and tiles compressed with WebP decode.

### Changed (M5)
- Float to 16-bit conversion rounds exactly (the product was rounded to float first).
- Header parsing reads straight from in-memory sources: identify is 2–4× faster.
- Encoder properties that were not set explicitly take their value from the image's metadata.

### Added (M4: more formats)
- **GIF:** decoder with global and local colour tables, interlace, transparency, disposal,
  delays, loop count and XMP; every frame composed onto the full canvas. Encoder with any
  quantiser and dither, global or per-frame colour tables, transparency, animation, and frame
  deduplication (only the changed rectangle is stored).
- **TIFF:** classic and BigTIFF reading; multi-page (`TiffFile` for single pages); strips and
  tiles, chunky and planar, fill order; white/black-is-zero, RGB, palette, transparency mask,
  CMYK, YCbCr with subsampling, CIE/ICC/ITU Lab; 1–32-bit integer, signed, and 16/24/32/64-bit
  float samples; associated and unassociated alpha; none, LZW (also the pre-6.0 bit order),
  PackBits, Deflate, JPEG (new and old style) and CCITT; horizontal and floating-point
  predictors; EXIF, ICC, XMP, IPTC. Encoder for 1–64 bits per pixel and float, every photometric
  above but Lab, all those compressions but old-style JPEG, multi-page, strips compressed in
  parallel.
- **CCITT fax codecs** (ITU-T T.4 and T.6): modified Huffman, T.4 one- and two-dimensional,
  T.6, both fill orders; decoding works on changing elements only.
- **BMP:** core, info, V4, V5 and OS/2 headers; 1–32 bits; RLE4, RLE8, RLE24; bitfields of any
  width; embedded ICC; selectable treatment of pixels RLE skips (`BmpDecoder`). Encoder for
  1/2/4/8 (through a quantiser), 16, 24 and 32 bits.
- **ICO, CUR, ANI:** PNG and bitmap entries with AND masks; `Image.Load` returns the largest
  entry, `IconFile` every entry with its hotspot. Encoders for icons, cursors (hotspot scaled
  per size) and animated cursors (`rate` and `seq`).
- **TGA:** all six image types, 8–32 bits, colour maps, all four origins, RLE packets that run
  across rows, the 2.0 extension area's alpha type. Encoder for 8/16/24/32 bits with optional
  RLE.
- **QOI:** decoder and encoder for RGB and RGBA with the colour-space byte.
- `ImageMetadata.LoopCount`, read and written by GIF and APNG.

### Changed (M4)
- `PngEncoder.RepeatCount` is `int?`; when null, the image's `LoopCount` is used.
- Floyd–Steinberg error diffusion runs several rows at once when not serpentine, with identical
  output; the Wu quantiser builds its histogram in parallel bands.
- ICO identification reports one frame, matching what decoding returns.

### Added (M3: processing)
- **Geometry:**
  - crop and pad; flips; exact quarter turns; rotate-and-flip;
  - rotation by any angle, skew;
  - composable affine and projective transform builders (with taper);
  - entropy crop;
  - EXIF orientation: `Image.AutoOrient`, and `Orient` as a step.
- **Convolution:**
  - arbitrary 2D and separable kernels with clamp, repeat and mirror edges;
  - Gaussian blur and sharpen, box blur;
  - median by sliding histograms;
  - bokeh blur from complex separable kernels;
  - edge detection with ten kernel families, including compass kernels;
  - pixelate, oil paint.
- **Colour and tone:**
  - W3C saturate, hue rotation and sepia; lightness, opacity;
  - looks (black and white, Kodachrome-like, lomograph-like, Polaroid-like);
  - colour-vision-deficiency simulation (Machado et al. 2009);
  - background colour, vignette, glow;
  - histogram equalisation: global, adaptive tiles (CLAHE), sliding window, auto-level;
  - binary and adaptive (Bradley–Roth) thresholds;
  - channel swizzle and spatial remapping.
- **Quantisation and dithering:**
  - octree quantiser with alpha; web-safe, Werner and arbitrary palettes;
  - exact or coarse colour matching; pixel sampling;
  - nine error-diffusion kernels (optionally serpentine) and five ordered matrices;
  - `Quantize` and `BinaryDither` steps.
- **Compositing:** `DrawImage` with the 18 blend modes and 13 Porter–Duff operators of W3C
  Compositing and Blending Level 1; opacity, tiling and resampled placement.
- **Infrastructure:**
  - steps bring their own passes;
  - row functions know where their row lies;
  - most operations can be restricted to a rectangle.


### Added (M2: PNG, JPEG, resize — in progress)
- **PNG and APNG decoder.**
  - All colour types and bit depths, tRNS, Adam7.
  - APNG frames composed with blend and dispose operations.
  - Vectorised unfiltering.
  - Inflation pipelined against reconstruction.
- **PNG and APNG encoder.**
  - Adaptive filtering in parallel.
  - zlib compression in parallel segments joined by sync flushes.
  - Palettes, smallest bit depth for the palette size, metadata chunks.
- **JPEG decoder.**
  - Arithmetic coding, sequential and progressive (QM coder, T.81 Annex D; table D.3 verified
    entry by entry against the specification).
  - Baseline, extended and progressive Huffman.
  - AVX inverse DCT; fancy chroma upsampling; JFIF colour conversion; CMYK and YCCK.
  - Decode-to-size through reduced inverse transforms.
  - EXIF, ICC (multi-segment), XMP, IPTC.
- **JPEG encoder.**
  - Quality 1–100; subsampling 4:4:4, 4:2:2, 4:2:0, 4:1:1, 4:1:0.
  - Optimal Huffman tables (T.81 Annex K.2).
  - Parallel entropy coding over restart intervals.
  - Progressive (spectral selection).
  - YCbCr, grey, RGB, CMYK and YCCK.
- **Resize.**
  - 15 filters; fit modes Stretch, Crop, Pad, BoxPad, Max, Min and Manual.
  - Linear light; premultiplied alpha.
  - Parallel separable passes.
- **Quantisation:** Wu colour quantiser, Floyd–Steinberg dithering.
- **Corpus:** two arithmetic-coded JPEGs, with scenarios `decode/jpeg-arithmetic` and
  `decode/jpeg-arithmetic-progressive`.
- **Verification:**
  - the corpus tool writes reference decodes of every corpus file;
  - `crosscheck` reads this library's encoder output with an established decoder.


### Added (M1: core)
- Pixel model:
  - `PixelFormat`: five colour models × four component types (u8, u16, f16, f32), straight or
    premultiplied;
  - `ExchangeFormat`: 35 layouts for bringing pixels in and copying them out, including other
    channel orders, packed, signed and two-channel types;
  - typed pixel structs for row access.
- Pixel conversion between any two layouts:
  - vectorised fast paths for channel swizzles, 3↔4 channels, 8-bit↔float,
    premultiplication and grey;
  - a general path through float RGBA for everything else.
- Memory: a pooled allocator on the pinned object heap; frames held in segments of whole rows;
  wrapping caller memory without copying.
- `Image`, `ImageFrame`, `FrameCollection`, `ImageMetadata` (resolution and the raw EXIF, ICC,
  IPTC and XMP blocks).
- Processing:
  - steps are recorded, planned, then run;
  - `Apply` works in place, `Derive` produces a new image;
  - consecutive point steps fuse into one parallel pass, where curves compose into lookup tables
    and matrices multiply.
  - First operations: invert, brightness, contrast, grayscale (W3C Filter Effects definitions),
    custom curves and colour matrices, conversion.
- Formats:
  - detection by content for all version-1 formats;
  - identify for JPEG, PNG, GIF, WebP, TIFF, BMP, QOI, Netpbm, TGA, ICO, CUR, ANI and OpenEXR;
  - Netpbm decoder and encoder (P1–P6, 8 and 16 bits).
- Benchmark: a `convert` scenario kind and six scenarios for M1.

### M0

### Added
- M0 foundations: repository, Apache 2.0 licence, clean-room contribution rules,
  version-1 specification and roadmap.
- Benchmark catalog of 91 scenarios (identify, decode, decode-to-size, encode, process,
  pipeline) with stable ids.
- Corpus generator: 29 files drawn in code from a fixed seed and pinned by SHA-256.
- Shared benchmark harness with `list`, `verify`, `smoke`, `run` and `gate`. The gate
  compares medians on the same machine with a 2 % tolerance.
