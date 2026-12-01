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

- **12-bit JPEG** ✔ (2026-12-01). Decoded into 16-bit pixels. Sequential Huffman coding is
  verified against an independent, BSD-licensed 12-bit file and the 16-bit picture it was
  encoded from (`tests/Indiko.Imaging.Tests/Reference`). Progressive and arithmetic coding at
  12 bits are exercised by the fuzzer only: a reference file for them is still wanted.
  Encoding stays 8-bit, as SPEC §4 says.
- **Speed gate for M3, M4 and M5** ✔ (2026-11-17). Baseline and library measured in one
  session, `gate --require-complete` passes: all 95 shared scenarios faster, none at par or
  slower. The scenarios touched by the fixes for the gate (PNG and JPEG decode, identify,
  draw-image) were measured again after the fixes, on the same machine and day. Re-run the gate
  back to back before the 1.0 release.
- **Not in version 1, refused clearly:** OpenEXR tiled, deep and multi-part files and the PIZ and
  DWA compressions; writing BigTIFF; the CCITT uncompressed extension mode.

