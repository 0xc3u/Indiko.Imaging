# Indiko.Imaging — Specification of version 1

This document says **what** version 1 does. It does not say how the public API spells it; the API
is designed milestone by milestone and documented with the code. Every capability listed here is
in scope. Anything not listed is out of scope for version 1.

## 1. Principles

1. **Managed only.** No native code, no platform-specific packages. Trimming and Native AOT work.
2. **Speed is a requirement.** See [PERFORMANCE.md](PERFORMANCE.md).
3. **Few pixel storages inside, many pixel formats outside.**
   - Internally there are four component types: 8-bit unsigned, 16-bit unsigned, half float and
     32-bit float.
   - Each has 1 to 4 channels, interleaved, with straight or premultiplied alpha.
   - Every other pixel layout (packed 5-6-5, 10-10-10-2, signed normalised, swapped channel
     orders …) is converted on the way in and out.
   - Every operation has a dedicated 8-bit integer path and a float path.
4. **Describe, then run.**
   - Processing steps are collected into a plan before anything runs.
   - Row-local steps (colour adjustments, matrices, conversions, thresholds) are fused into a
     single pass over cache-sized bands.
   - Steps that need neighbourhoods (resampling, convolution) mark band boundaries.
5. **Colour-correct by choice, fast by default.**
   - Resampling and compositing can work in linear light; this is an option per operation.
   - ICC profiles can be preserved, compacted, or converted to sRGB on decode.
6. **Robust input handling.**
   - Decoders are hardened against malformed and hostile input: bounded allocations,
     no unbounded recursion, a configurable size limit for ancillary data.
   - A configurable pixel limit (2²⁸ by default) is summed over all frames of a decode and
     checked before any pixel memory is allocated. A file that declares more is rejected as
     invalid content while it has cost nothing.
   - The contract for any input: it is read, or it is rejected with an imaging exception. Nothing
     else escapes, and no pixel memory is left allocated. A fuzzer holds the decoders to it; see
     [FUZZING.md](FUZZING.md).
   - The integrity mode is selectable: strict, ignore damaged ancillary data, or ignore damaged
     image data where the format allows partial recovery.

## 2. Core

| Capability | Detail |
|---|---|
| Image model | Multi-frame images; frames with their own metadata; frame collection operations (add, insert, remove, move, export one frame as an image) |
| Construction | Blank with fill colour; from pixel data (copied); wrapping existing memory (managed memory, memory owner, pointer) without copying |
| Loading | From stream (seekable or not, sync and async), byte span, file path. Format auto-detected from content, never from the extension |
| Identify | Dimensions, pixel type, frame count, metadata and format without decoding pixels |
| Decoder options | Target size with resampler (decode-to-size), skip metadata, maximum frame count, maximum pixel count, integrity mode, colour-profile handling |
| Saving | Explicit encoder or chosen by file extension; to stream (sync and async) or path |
| Pixel access | Row spans; processing up to three images row-aligned at once; contiguous memory where it exists; copy pixel data out in any supported layout |
| Conversion | Any image to any pixel format; Base64 data URI |
| Configuration | Format registry with pluggable formats; memory allocator; degree of parallelism; stream buffer size; prefer-contiguous-buffers option |
| Memory | Pooled allocation with limits; images over a threshold are held in segments, not one block; allocation tracking for leak diagnostics |

## 3. Pixel formats

Exchange formats (`ExchangeFormat`) that can be read and written, mapped onto the four storages
(unsigned 8 and 16 bit, half and single float):

- **8-bit per channel:**
  - alpha only;
  - grey; grey + alpha, straight and premultiplied;
  - RGB in both channel orders;
  - RGBA in all four common channel orders, straight and premultiplied. Byte×4 is RGBA.
- **Packed:** 5-6-5; 4-4-4-4; 5-5-5-1; 10-10-10-2; signed byte×2/×4; signed short×2/×4;
  normalised signed byte and short ×2/×4; 16-bit RG.
- **16-bit per channel:** grey; grey + alpha; RGB; RGBA, straight and premultiplied.
- **Half float:** ×1, ×2, and RGBA (×4) straight and premultiplied.
- **32-bit float:** RGB; RGBA (vector RGBA) straight and premultiplied.

Each maps onto the storage that holds it without loss. The one exception is the most negative
code of the normalised signed layouts (−128, −32768), which reads as −1 like the code after it.

Every exchange format and every storage exposes:
- bits per pixel;
- channel count and the bits of each channel;
- how alpha is represented: none, straight or premultiplied.

Conversion rules:
- Writing to an integer layout clamps to its range and rounds half up. Writing to a float layout
  neither clamps nor rounds.
- Multi-byte values are in the machine's byte order; the words of the packed layouts are
  little-endian.
- Bulk conversion between any two layouts works on rows in parallel. The pairs that dominate real
  use (channel-order swaps, 3↔4 channels, 8-bit↔float, premultiplication, grey↔colour) have
  vectorised paths. Every other pair goes through float RGBA. A vectorised path may differ from the
  general one by at most one level, and only where it uses exact integer arithmetic.

## 4. Formats

All formats can be decoded and encoded. "Natural layout" means the decoder produces the storage
closest to the file's content without loss.

### JPEG — ITU-T T.81, T.871 (JFIF), Adobe APP14
- Decode:
  - baseline and extended Huffman; progressive; arithmetic coding;
  - 8- and 12-bit precision; 12-bit decodes into 16-bit storage;
  - grey, YCbCr, RGB, CMYK, YCCK;
  - any subsampling;
  - restart intervals;
  - EXIF, ICC (multi-segment), IPTC, XMP, JFIF density.
- Decode-to-size scales in the frequency domain (1/2, 1/4, 1/8) before any spatial resampling.
  The mode is selectable: frequency only, spatial only, or combined.
- Encode:
  - quality 1–100;
  - baseline or progressive;
  - interleaved or not;
  - subsampling 4:4:4, 4:2:2, 4:2:0, 4:1:1, 4:1:0;
  - grey, RGB, CMYK, YCCK;
  - optimised Huffman tables.
- Lossless transforms: the eight orientations (turns, mirrors, transposes) applied to the
  quantised coefficients, where the MCU grid allows it exactly; metadata segments kept.

### PNG and APNG — W3C PNG 3rd edition
- Decode:
  - colour types: grey, grey + alpha, RGB, RGBA, palette;
  - bit depths 1/2/4/8/16;
  - tRNS transparency;
  - Adam7 interlacing;
  - gAMA, cHRM, sRGB, iCCP, cICP, pHYs, tEXt/zTXt/iTXt, eXIf;
  - APNG animation with frame control, blend and dispose.
- Encode:
  - bit depth, colour type, filter (none/sub/up/average/Paeth/adaptive);
  - compression level 0–9;
  - Adam7;
  - gamma;
  - text compression threshold;
  - chunk filtering to drop ancillary chunks;
  - palette through any quantiser;
  - APNG.

### GIF — GIF89a
- Decode: global and local colour tables; transparency; disposal; delays; looping (application
  extension); interlace; XMP application extension.
- Encode:
  - global or per-frame colour tables;
  - any quantiser and dither;
  - transparency;
  - animation with delay, disposal, loop count;
  - frame deduplication (only changed regions are stored).

### WebP — RFC 9649; RFC 6386 (VP8)
- Decode: lossy, lossy + alpha (compressed and filtered alpha), lossless, animated; background
  colour handling selectable.
- Encode:
  - lossy with quality 0–100, method 0–6, entropy passes, spatial noise shaping, filter strength;
  - alpha compression;
  - lossless with method 0–6;
  - near-lossless with level;
  - animation.

### TIFF — TIFF 6.0, technical notes, ITU-T T.4/T.6
- Decode:
  - multi-page; strips and tiles; chunky and planar;
  - photometric: white-is-zero, black-is-zero, RGB, palette, transparency mask, separated (CMYK),
    YCbCr with subsampling, CIE Lab, ICC Lab, ITU Lab;
  - 1 to 32 bits per sample, unsigned integer and IEEE float;
  - extra samples (associated and unassociated alpha);
  - compression: none, CCITT modified Huffman (RLE), CCITT T.4 (1D/2D), CCITT T.6, LZW,
    PackBits, Deflate (both tag values), JPEG (new-style and old-style), WebP;
  - horizontal and floating-point predictors;
  - fill order.
- Encode:
  - bits per pixel 1/4/8/16/24/32/48/64 and float;
  - photometric choice;
  - compression: none, LZW, PackBits, Deflate with level, CCITT T.4, CCITT T.6, JPEG;
  - horizontal predictor;
  - multi-page.

### BMP — Windows bitmap formats
- Decode:
  - core/V3/V4/V5 headers and OS/2 variants;
  - 1/2/4/8/16/24/32 bits;
  - RLE4, RLE8, RLE24;
  - bitfields;
  - embedded or linked ICC in V5;
  - top-down and bottom-up;
  - selectable handling of pixels that RLE skips.
- Encode: 1/2/4/8/16/24/32 bits, with or without transparency.

### TGA — Truevision TGA 2.0
- Decode: 8/15/16/24/32 bits; colour-mapped; RLE; all origins.
- Encode: 8/16/24/32 bits; RLE optional.

### PBM, PGM, PPM — Netpbm
- Decode: plain (ASCII) and raw; bilevel, grey, RGB; 8- and 16-bit.
- Encode: plain or raw; bilevel, grey or RGB; byte or short.

### QOI
- Decode and encode RGB and RGBA; colour-space byte (sRGB or linear).

### ICO, CUR, ANI
- ICO/CUR: multiple images; BMP- and PNG-encoded entries; per-entry size and bit depth;
  cursor hotspot.
- ANI: RIFF animated cursor; frames, rates, sequence.

### OpenEXR
- Decode:
  - scanline images;
  - half, float and uint channels;
  - compression none, RLE, ZIPS, ZIP, PXR24, B44, B44A.
- Encode: half, float or uint; compression none, ZIPS, ZIP.

### Format-independent metadata
- When an image is converted from one format to another, these carry over through a
  format-neutral layer:
  - quality;
  - palette and colour-table mode;
  - background colour;
  - loop count;
  - per-frame duration, blend mode, disposal mode and encoded size.

## 5. Processing

Every operation can be applied to the whole image or to a rectangle of it, unless noted.

### Geometry
- **Resize.**
  - Fit modes: stretch, crop to fill, pad to fit, box pad (pad without upscaling),
    max (fit inside), min (cover), manual target rectangle.
  - Anchor in nine positions, or a centre point.
  - Linear-light option, premultiplied-alpha option, pad colour.
- **Resampling filters (15).**
  - Nearest neighbour; box; triangle; Hermite; bicubic; Catmull-Rom; Mitchell-Netravali;
    Robidoux; Robidoux sharp; spline; Welch.
  - Lanczos with 2, 3, 5 and 8 lobes.
- **Crop.** To a rectangle; to content by entropy threshold.
- **Pad.** To a size, with colour.
- **Rotate and flip.**
  - Rotation by any angle; exact quarter turns take a lossless fast path.
  - Horizontal and vertical flip.
  - Rotate and flip combined.
  - Orientation from EXIF applied and reset.
- **Skew** by two angles.
- **Affine transforms.** A composable builder: translate, scale, rotate (degrees or radians,
  about any centre), skew, arbitrary matrix.
- **Projective transforms.** A composable builder for perspective, including tapering one side
  of the image by a fraction.
- **Common to resize and transforms:** every transform resamples with any filter.

### Convolution
- **Gaussian blur and Gaussian sharpen**, by sigma or kernel size.
- **Box blur** by radius.
- **Median filter** by radius, alpha preserved optionally.
- **Bokeh blur**, a lens blur from complex kernels, set by radius, component count and gamma.
- **Arbitrary convolution** with a 1D, separable or 2D kernel. Edge handling: clamp (repeat the
  edge pixel), repeat (wrap around: the picture continues periodically) and mirror.
- **Edge detection.**
  - Kernels: Kayyali, Kirsch, Laplacian 3×3, Laplacian 5×5, Laplacian of Gaussian, Prewitt,
    Roberts cross, Robinson, Scharr, Sobel.
  - Single, two-direction and eight-direction (compass) variants.
  - Optional greyscale first.

### Colour
- **Adjustments.** Brightness, contrast, saturation, hue rotation, lightness, opacity, invert.
- **Greyscale** with BT.709 or BT.601 weights, with an amount.
- **Colour matrix.** Arbitrary 5×4.
- **Presets.** Sepia, black and white, Kodachrome-like, lomograph-like and Polaroid-like
  looks, each as a pure matrix and as a full effect.
- **Colour-vision-deficiency simulation:** protanopia, protanomaly, deuteranopia,
  deuteranomaly, tritanopia, tritanomaly, achromatopsia, achromatomaly.
- **Background colour.** Flatten alpha onto a colour.

### Effects
- Vignette and glow, with colour and radius.
- Pixelate.
- Oil paint, by levels and brush size.
- A per-row callback on pixels as float vectors, position-aware or not.

### Tone
- **Histogram equalisation:**
  - global;
  - adaptive with tile interpolation (CLAHE);
  - adaptive with a sliding window;
  - auto-level.
- **Options:** luminance levels, clipping with a limit, number of tiles.

### Thresholds and binarisation
- Binary threshold on luminance, saturation or maximum chroma, with upper and lower colours.
- Adaptive threshold over a local window.
- Binary dither: either kind of dither below, reduced to two colours.

### Quantisation and dithering
- **Quantisers:**
  - Wu (colour-cube variance minimisation);
  - an octree variant with alpha;
  - the 216-colour web-safe palette;
  - the Werner nomenclature palette;
  - any given palette.
- **Quantiser options:** maximum colours, dither and dither scale, transparency handling,
  exact or coarse colour matching, pixel sampling strategy (default or extensive).
- **Error diffusion:** Atkinson, Burkes, Floyd–Steinberg, Jarvis–Judice–Ninke, Sierra-2,
  Sierra-3, Sierra Lite, Stevenson–Arce, Stucki.
- **Ordered dither:** Bayer 2×2, 4×4, 8×8, 16×16; ordered 3×3.

### Compositing
- Draw one image onto another, at a point or into a rectangle, with opacity.
  - Optionally repeat as a tiled fill.
  - The two images may differ in pixel type.
- **Colour blending (18 modes):** normal, multiply, add, subtract, screen, darken, lighten,
  overlay, hard light, colour dodge, colour burn, soft light, difference, exclusion, hue,
  saturation, colour, luminosity.
- **Alpha composition (13 Porter–Duff modes):** source-over, source, source-atop, source-in,
  source-out, destination, destination-atop, destination-over, destination-in,
  destination-out, clear, xor, plus.
- **Channels.** Arbitrary channel swizzle.

## 6. Colour

- **Colour spaces:** RGB (any working space), CIE XYZ, CIE xyY, CIE Lab, CIE LCh(ab), CIE Luv,
  CIE LCh(uv), Hunter Lab, LMS, HSL, HSV, CMYK, YCbCr, YCCK, Y (luma).
  - Conversion between any two is available single and in bulk.
- **RGB working spaces:**
  - sRGB, Adobe RGB, Apple RGB, best RGB, Beta RGB, Bruce RGB, CIE RGB, ColorMatch RGB,
    Don RGB 4, ECI RGB v2, Ekta Space PS5, NTSC RGB, PAL/SECAM RGB, ProPhoto RGB, SMPTE-C,
    Wide Gamut RGB, Rec. 709, Rec. 2020;
  - generic gamma and L* companding;
  - PQ and HLG transfer functions.
- **Chromatic adaptation:** von Kries with Bradford, von Kries and XYZ-scaling matrices;
  standard illuminants A–F series and D50/D55/D65/D75.
- **ICC profiles:**
  - Full read and write of version 2 and 4 profiles, including multi-process elements.
  - Conversion through matrix/TRC, LUT8/LUT16, LutAtoB/BtoA and CLUT, with trilinear or
    tetrahedral interpolation.
  - A compact built-in sRGB profile.
- **CICP** (ITU-T H.273): colour primaries, transfer characteristics, matrix coefficients,
  full-range flag.

## 7. Metadata

- **EXIF:**
  - typed read and write of all tags in CIPA DC-008, including GPS and interoperability IFDs;
  - rational values;
  - thumbnail extraction;
  - unknown tags preserved.
- **ICC:** profile object model; round-trip byte-exact where unmodified.
- **IPTC IIM 4.2:** read and write; repeatable records; UTF-8 marker.
- **XMP:** raw packet and XML document.
- **Resolution:** horizontal and vertical, in pixels per inch, per centimetre, per metre,
  or as an aspect ratio only.
- **Per-format metadata** for each format: frame delays, palette, colour type, bit depth,
  compression and the like, read on decode and used by default on encode.

## 8. Not in version 1

AVIF/HEIF, JPEG XL, camera raw formats, vector drawing and text, and any web middleware. AVIF,
JPEG XL and drawing are planned as separate packages after version 1.
