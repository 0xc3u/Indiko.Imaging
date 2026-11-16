# Changelog

All notable changes to this project are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project uses
[Semantic Versioning](https://semver.org/).

## [Unreleased]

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
