# Performance

Speed is a requirement of this library. This document describes how it is measured and what the
rule is.

## The rule

Every scenario in [`bench/scenarios.json`](../bench/scenarios.json) has a **baseline**: the time a
mature managed imaging library takes for the same work, measured on the same corpus and on the
same machine.

- A supported scenario must be **at most 2 % slower than the baseline**, judged on the median.
  Being faster is the goal.
- A change that breaks this for any supported scenario does not merge.
- A milestone that claims parity for a feature area must also have **no pending scenarios** in
  that area: `gate --require-complete`.
- A lossy encoder is judged on two axes, time and the size of the file it writes at a given
  quality. Being faster by writing worse files is not faster. The quality measurement is added
  in M2, together with the first lossy encoder.

## The pieces

| Piece | What it does |
|---|---|
| `bench/scenarios.json` | The catalog: about 100 scenarios across identify, decode, decode-to-size, encode, convert, process and pipeline. Ids are stable and never renamed. |
| `tools/Indiko.Imaging.Corpus` | Draws the inputs in code from a fixed seed and encodes them into `bench/corpus/` (about 240 MB, not committed). |
| `bench/corpus.manifest.json` | Pins every corpus file by SHA-256. Every run verifies the corpus against it, so two libraries compared with each other provably read identical bytes. |
| `bench/Indiko.Imaging.Benchmarks.Catalog` | Shared by every harness: catalog, corpus check, the BenchmarkDotNet class, the neutral result file, the gate. |
| `bench/Indiko.Imaging.Benchmarks` | The harness for this library. Its `IndikoRunner.Supports` is the honest list of what exists. |

## Commands

```powershell
dotnet run -c Release --project tools/Indiko.Imaging.Corpus            # generate, verify against the manifest
dotnet run -c Release --project tools/Indiko.Imaging.Corpus -- pin     # regenerate and rewrite the manifest

$bench = "bench/Indiko.Imaging.Benchmarks"
dotnet run -c Release --project $bench -- list                         # scenarios, run/pending
dotnet run -c Release --project $bench -- verify                       # corpus matches the manifest
dotnet run -c Release --project $bench -- smoke [--scenarios "decode/*"]   # each scenario once, untimed
dotnet run -c Release --project $bench -- run   [--scenarios "decode/*,encode/png-*"] [--quick] [--out file]
dotnet run -c Release --project $bench -- gate bench/results/indiko.json <baseline.json> [--tolerance 0.02] [--require-complete] [--markdown report.md]
```

- `run` merges into an existing result file from the same machine, so a filtered run updates only
  the scenarios it measured.
- `--quick` uses BenchmarkDotNet's short job and is for orientation only. The gate is only
  meaningful on full runs.

## What a scenario measures

- **identify:** reading the header for dimensions and format, without decoding pixels.
- **decode:** encoded bytes in memory to pixels, in the format's natural pixel layout.
  Animated inputs decode every frame.
- **decode-to-size:** encoded bytes to pixels no larger than the target, by the fastest route
  available, for example scaling inside the decoder.
- **convert:** pixels decoded during setup, in the `from` layout, to a new buffer in the `to`
  layout.
- **encode:** pixels to encoded bytes. The pixels are decoded during setup and are not measured.
  The output stream is reused.
- **process:** one operation producing a **new** image from a source decoded during setup, as
  8-bit RGBA. Allocating and releasing the result is part of the measurement, the same for
  every library.
- **pipeline:** several steps end to end, from encoded bytes to encoded bytes.

Arguments are explicit wherever libraries have different defaults, so the same work is compared:
quantiser, dithering, predictor, subsampling, resampling filter.

## The corpus

The pictures are drawn in code (`tools/Indiko.Imaging.Corpus/Scenes.cs`), so the corpus has no
third-party content.
- **Photographs:** a landscape with sky and clouds, textured ground, objects with hard edges,
  surface detail at the scale of a few pixels, and grain. Tuned so that a 12 MP JPEG at
  quality 85 has about 2.2 MB, roughly 1.5 bits per pixel, in the range of real photographs.
- **Documents:** a page of glyph-like text at 300 dpi, for bilevel formats.
- **Animations:** a 20-frame loop at 640×480.
- **Encoding:** the files are written by a pinned version of an established encoder, so that the
  inputs never depend on the code under test.

The generator uses only arithmetic that IEEE 754 defines exactly, so the same seed gives the same
pixels on every machine. Regenerating is verified to reproduce the manifest byte for byte.

## Machines and sessions

**Same session.** The same machine is not enough: on 16 November 2026 the M2 code measured
25.9 ms for `decode/jpeg-420` in the morning and 36.6 ms in the afternoon, with no code change
and an idle machine (power plan, temperature or background activity). A gate that compares runs
from different sessions compares machine states, not code. So the baseline and this library are
measured back to back, and a gate result is valid only for result files from the same session.

### Machines

Timings are compared only between runs on the **same machine**. A result file records the CPU,
thread count, architecture and operating system, and the gate refuses to compare files whose
fingerprints differ. The baseline is therefore measured on each machine that runs the gate. It is
not a fixed table of numbers.
