# Indiko.Imaging

Fully managed, cross-platform image decoding, encoding and processing for .NET.

- **100 % managed.** No native libraries, no platform packages. It runs wherever .NET runs and
  is trimming- and Native-AOT-compatible.
- **Fast by design.**
  - Work on 8-bit pixels uses integer arithmetic.
  - Row-wise operations are fused into one pass over the image instead of one pass per operation.
  - Decoders produce a reduced size directly when that is all you need.
  - Every change is measured against a fixed baseline, and a slower result does not merge
    (see [docs/PERFORMANCE.md](docs/PERFORMANCE.md)).
- **Colour-correct.** ICC profiles are honoured on decode, and resampling can work in linear
  light.
- **Safe with untrusted files.** A damaged or hostile file is read or rejected with an
  `ImagingException`, nothing else. `LoadOptions.MaxPixels` caps what a header can make the
  decoder allocate. A fuzzer checks both (see [docs/FUZZING.md](docs/FUZZING.md)).
- **Apache 2.0.**

> **Status: M5 — parity.** Every format of version 1 decodes and encodes, every processing
> operation exists, colour management (ICC v2/v4, colour spaces, CICP) and the metadata models
> (EXIF, IPTC, XMP, per-format and format-neutral metadata) are complete. The same-session speed
> gate passes over the whole catalog. Open before the 1.0 release: 12-bit JPEG. See [docs/ROADMAP.md](docs/ROADMAP.md) for what comes when and
> [docs/SPEC.md](docs/SPEC.md) for the complete scope.

## Planned scope (version 1)

| | |
|---|---|
| **Formats** | JPEG, PNG/APNG, GIF, WebP, TIFF, BMP, TGA, PBM/PGM/PPM, QOI, ICO/CUR/ANI, OpenEXR. Each format can be decoded and encoded. |
| **Processing** | Resize with 15 resampling filters, crop, rotate, flip, affine and projective transforms. Blurs, sharpening and edge detection. Colour adjustments, colour matrices, histogram equalisation, thresholds. Quantisation and dithering. Compositing with 18 blend modes × 13 alpha-composition modes. |
| **Colour** | ICC v4 profile conversion, colour spaces (Lab, LCh, Luv, XYZ, HSL, HSV, CMYK, YCbCr …), HDR transfer functions (PQ, HLG). |
| **Metadata** | EXIF, ICC, IPTC, XMP, CICP; preserved across format conversion. |
| **Pixel data** | 8-bit, 16-bit, half and float pixels; 1 to 4 channels; straight or premultiplied alpha. |

AVIF, JPEG XL and vector drawing follow as separate packages after version 1.

## Building

```powershell
dotnet build -c Release

# xunit v3 runs on Microsoft.Testing.Platform: run the test project directly.
dotnet run -c Release --project tests/Indiko.Imaging.Tests
```

### Benchmarks

```powershell
# Generate the corpus (about 240 MB, not committed) and check it against bench/corpus.manifest.json.
dotnet run -c Release --project tools/Indiko.Imaging.Corpus

dotnet run -c Release --project bench/Indiko.Imaging.Benchmarks -- list
dotnet run -c Release --project bench/Indiko.Imaging.Benchmarks -- smoke
dotnet run -c Release --project bench/Indiko.Imaging.Benchmarks -- run [--scenarios "decode/*"] [--quick]
dotnet run -c Release --project bench/Indiko.Imaging.Benchmarks -- gate bench/results/indiko.json <baseline.json>
```

## Contributing

Read [CONTRIBUTING.md](CONTRIBUTING.md) first. This is a clean-room implementation, and the rules
on where code may come from are not negotiable.

## License

[Apache License 2.0](LICENSE). See [NOTICE](NOTICE).
