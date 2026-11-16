# M1 — Core design

Working notes for milestone M1. Folded into the API documentation once M1 is done.

## Pixels

- **`PixelFormat`** describes how a frame stores its pixels. It has three parts:
  - **`ColorModel`:** Alpha, Gray, GrayAlpha, Rgb, Rgba. Channels are always in that canonical
    order.
  - **`ComponentType`:** U8, U16, F16, F32.
  - **Premultiplied:** only meaningful when there is alpha.

  That gives 4 × 5 storages, plus premultiplied variants. Every operation is written against these.
- **`ExchangeFormat`** covers every other layout: BGRA, ARGB, ABGR, BGR, 5-6-5, 4-4-4-4,
  5-5-5-1, 10-10-10-2, signed and normalised types, two-channel types.
  - It is used only to bring pixels in (`Image.FromPixels`) and out (`Image.CopyPixels`).
  - Every exchange format maps to the storage that holds it without loss.
- **Typed pixel structs** give typed row access for the common storages: `Rgba8`, `Rgb8`, `Gray8`,
  `GrayAlpha8`, `Rgba16`, `RgbaF`. `GetRow<T>` checks that `T` matches the frame's format.

## Memory

- **`ImageAllocator`** hands out `IMemoryOwner<byte>`.
- **The default allocator** pools arrays in power-of-two size classes:
  - arrays from 64 KiB up live on the pinned object heap, so they never move and never
    fragment the large-object heap;
  - memory is not zeroed unless asked;
  - the pool keeps at most a configurable number of bytes;
  - `Trim()` empties it.

  Pixel memory is managed, not native, on purpose. A span over a managed array keeps the
  array alive. A span over native memory does not keep its owner alive, so a finaliser that
  frees native memory could free it under code still writing to it. A buffer that is never
  disposed is therefore simply collected; only its reuse is lost.
- **`PixelBuffer`** holds a frame's rows in one or more **segments** of whole rows. A segment is at
  most 32 MiB by default, so a 12 MP RGBA frame is two segments, not one 48 MB block.
  - Row access is O(1).
  - `TryGetContiguous` succeeds when there is one segment.
  - `ImagingConfiguration.PreferContiguous` forces one segment.

## Images

- **`Image`** (not generic): a size, a `PixelFormat`, a `FrameCollection` (at least one
  `ImageFrame`), and `ImageMetadata`. All frames share the size and format.
- **`ImageMetadata`:**
  - resolution;
  - the raw EXIF, ICC, IPTC and XMP blocks as bytes; their object models come in M5;
  - the format the image was decoded from.
- **Creating images:**
  - `Image.Create(width, height, format, fill)`;
  - `Image.FromPixels(span, width, height, ExchangeFormat)`, which copies;
  - `Image.Wrap(memory, width, height, format, stride)`, which wraps without copying.
- **Other operations:**
  - `image.ConvertTo(format)` returns a new image;
  - `image.CopyPixels(destination, ExchangeFormat)`;
  - `image.Clone()`.

## Processing: describe, plan, run

- **Two entry points:**
  - `image.Apply(p => p.Brightness(1.1f).Contrast(1.2f).Grayscale())` changes the image in place;
  - `image.Derive(p => …)` returns a new image and never touches the source.
- **Steps.** The builder only records steps; nothing runs until it returns. Then the **planner**
  turns the steps into passes:
  - **Point steps** (each output pixel depends only on the same input pixel) are fused into one
    pass. Within it:
    - **Per-channel curve steps** (invert, brightness, contrast, …) compose into one lookup table
      per channel. Clamping between steps is kept, so the result equals running them one by
      one, only with less rounding.
    - **Matrix steps** (grayscale, saturation, hue, colour matrices) multiply into one matrix.
    - A curve after a matrix starts a new stage. The stages run over each row before the next
      row starts.
  - **Neighbourhood and geometry steps** (resize, blur, rotate …) are their own passes. They come
    from M2 on.
- **Running a pass.** It runs over bands of rows in parallel, at most
  `ImagingConfiguration.MaxDegreeOfParallelism` of them. Each band uses one row-sized scratch
  buffer, so working memory stays in the cache.
- **`Derive` of a point-only plan** reads the source and writes the destination in the same pass.
  It never copies first and then modifies.
- **8-bit images take integer paths:**
  - lookup tables run directly on the bytes;
  - matrices run on float rows widened from bytes in SIMD registers, and are narrowed back with
    rounding.
- **16-bit and float images** take the float path throughout.

## Formats

- **`ImageFormat`** is the descriptor of a format:
  - name, MIME types and extensions;
  - how many header bytes detection needs, and a `IsMatch(header)` predicate;
  - an optional `IImageInfoReader` (identify), decoder and encoder.
- **The `FormatRegistry`** of the default configuration knows every version-1 format from the
  start, so detection works for all of them in M1.
- **M1 implements identify** for JPEG, PNG, GIF, BMP, WebP, TIFF, QOI and Netpbm. It reads the
  dimensions, pixel layout, frame count where the header gives it, and the raw metadata blocks.
- **M1 implements the Netpbm decoder and encoder.** The format is trivial, and with it the
  benchmark can feed real pictures into the processing scenarios before PNG arrives in M2.
- **Detection.**
  - It looks at content only, never at the file extension.
  - TGA has no signature: it is matched last, by a header plausibility check and the
    `TRUEVISION-XFILE` footer if present.

## Errors

| Exception | Meaning |
|---|---|
| `UnknownImageFormatException` | Nothing matched the content. |
| `InvalidImageContentException` | The content is malformed for its format. |
| `ImageFormatNotSupportedException` | The format is recognised, but the operation is not implemented yet: a decoder before its milestone. |

## Benchmarks added in M1

Catalog scenarios that M1 makes runnable:
- `identify/*` (4)
- `decode/ppm`, `decode/pgm`, `decode/pbm`
- `encode/ppm`

New catalog scenarios, using `photo-3mp.ppm` as input:
- `convert/rgb8-to-rgba8`, `convert/rgba8-to-bgra8`, `convert/rgba8-to-rgbaf32`,
  `convert/rgba8-premultiply`
- `process/invert-3mp`
- `process/point-chain-3mp`: brightness 1.2, contrast 1.2, grayscale. This is the case fusion
  exists for.
