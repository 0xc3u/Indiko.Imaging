# Changelog

All notable changes to this project are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project uses
[Semantic Versioning](https://semver.org/).

## [Unreleased]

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
