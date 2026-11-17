# Roadmap

Version 1 covers the complete scope in [SPEC.md](SPEC.md). Each milestone ends when its
scenarios pass the speed gate (see [PERFORMANCE.md](PERFORMANCE.md)) and its conformance tests
pass.

| | Milestone | Content | Done when |
|---|---|---|---|
| **M0** ✔ | Foundations | Repository, licence, clean-room rules, specification, scenario catalog, corpus, harness, gate, baseline | The baseline is measured on all catalog scenarios it supports |
| **M1** ✔ | Core | Image and frame model, memory (pooled, segmented for large images), the four pixel storages, bulk conversion with SIMD, the fused execution plan, format registry and detection, identify | Core tests pass; bulk-conversion micro benchmarks run |
| **M2** ✔ | PNG, JPEG, resize | PNG/APNG and JPEG decode and encode, decode-to-size, all resampling filters, linear-light resizing | `decode/png-*`, `decode/jpeg-*`, `encode/png-*`, `encode/jpeg-*`, `decode-to-size/*`, `process/resize-*`, `pipeline/thumbnail-jpeg` pass the gate with `--require-complete` |
| **M3** ✔ | Processing | Every remaining operation | `process/*` complete |
| **M4** ✔ | More formats | GIF, BMP, TGA, PBM/PGM/PPM, QOI, ICO/CUR/ANI, TIFF | The corresponding `decode/*` and `encode/*` complete |
| **M5** ✔ | Parity | WebP, OpenEXR, ICC conversion, colour spaces, EXIF/IPTC/XMP/CICP in full, metadata across format conversion | The whole catalog complete: **version 1** |

After version 1, as separate packages: `Indiko.Imaging.Avif` (AV1 decode and encode),
`Indiko.Imaging.JpegXl`, `Indiko.Imaging.Drawing` (paths, fills, text).

## Carried forward

- **12-bit JPEG.** Still open after M5. The corpus encoder writes only 8-bit JPEG, and a decoder
  path without an independent reference file breaks the verification rule. It needs a
  permissively licensed 12-bit conformance file first.
- **Speed gate for M3, M4 and M5.** These milestones were closed without a same-session gate run,
  at the owner's decision; every catalog scenario is supported (`list` shows none pending).
  Before version 1 is released, measure baseline and library back to back and run
  `gate --require-complete`. Candidates to look at first are `process/draw-image-*`,
  `process/crop`, `encode/tga` and `encode/bmp`, which are bound by memory copies.
- **Not in version 1, refused clearly:** OpenEXR tiled, deep and multi-part files and the PIZ and
  DWA compressions; writing BigTIFF; the CCITT uncompressed extension mode.

