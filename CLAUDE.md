# Indiko.Imaging

Fully managed image decoding, encoding and processing for .NET 10. Apache 2.0.

```
src/Indiko.Imaging/                     the library (no package dependencies, AOT-compatible)
tests/Indiko.Imaging.Tests/             xunit v3
bench/scenarios.json                    the benchmark catalog (stable ids)
bench/corpus.manifest.json              SHA-256 of every corpus file
bench/Indiko.Imaging.Benchmarks.Catalog shared harness code: catalog, corpus, gate, CLI
bench/Indiko.Imaging.Benchmarks         this library's harness; IndikoRunner.Supports = what exists
tools/Indiko.Imaging.Corpus             draws and encodes the corpus
tools/Indiko.Imaging.Fuzz               mutation fuzzer for every decoder entry point
docs/SPEC.md                            the version-1 scope -- the binding feature list
docs/PERFORMANCE.md                     how speed is measured and the 2 % rule
docs/ROADMAP.md                         milestones M0-M5
docs/FUZZING.md                         the decode contract and how the fuzzer checks it
```

## Standing rules

### 1. Clean room, and no names
- Write code only from public specifications, papers, and permissively licensed reference code
  (MIT, BSD, zlib, IJG, libpng, Apache-2.0, public domain), as CONTRIBUTING.md defines it.
  Derived code names its origin and licence in the file header, and NOTICE lists it.
- Never read, copy or paraphrase source code of image libraries under other licences:
  split, dual, commercial, source-available or copyleft.
- **No other imaging library is named as a model, comparison or reference anywhere in
  this repository**: code, comments, docs, commit messages, issues, package metadata, test
  names. Describe behaviour by what it does or by the specification. The reference the speed
  gate compares with is only ever called "baseline", and its name never appears here, not even
  in the package lists. The only library named is the corpus encoder, and only where the
  dependency must be declared: package references, `using` directives, the manifest.
- The baseline harness lives outside this repository and is never committed to it.

### 2. Speed is a requirement
- **Paused (2026-12-01, by the owner's decision):** speed measurements are skipped for now --
  no `smoke`, no before/after runs, no gate. Do not run benchmarks until the owner lifts this.
  The rules below still describe the target and apply again once it is lifted; the full gate
  stays open before the 1.0 release.
- A supported scenario more than 2 % slower than the baseline (median, same machine) is a defect.
- Run `smoke` and the affected scenarios before and after any change to a codec or
  operation, and report both numbers.
- `IndikoRunner.Supports` returns true only for scenarios whose code exists. Never fake a
  scenario with a stand-in: "pending" is the honest state.
- Never rename a scenario id; add a new one.

### 3. Managed, dependency-free, AOT-safe
- Nothing under `src/` takes a package dependency or P/Invokes native code.
- No reflection, `dynamic` or runtime code generation in `src/`. `IsAotCompatible` stays on and
  its warnings are errors.

### 4. Corpus
- The corpus is drawn in code with IEEE-exact arithmetic only: no sin, exp or pow, which differ
  by platform in the last bit. Regenerating must reproduce the manifest byte for byte.
- Changing the generator or the encoder version means `pin` and committing the new manifest.
  Results measured on the old corpus are then void.
- Never commit corpus files.

## Build, test, measure

```powershell
dotnet build -c Release
dotnet run -c Release --project tests/Indiko.Imaging.Tests     # xunit v3: run directly
dotnet run -c Release --project tools/Indiko.Imaging.Corpus     # generate + verify corpus
dotnet run -c Release --project bench/Indiko.Imaging.Benchmarks -- smoke
dotnet run -c Release --project bench/Indiko.Imaging.Benchmarks -- run --scenarios "decode/png-*"
dotnet run -c Release --project bench/Indiko.Imaging.Benchmarks -- gate bench/results/indiko.json <baseline.json>
```

Do not build or run tests while a benchmark is running on the same machine: the numbers are
then worthless.

## Architecture decisions (M0)

- **Pixel storage:** four component types (u8, u16, f16, f32) × 1–4 channels × straight or
  premultiplied. Every other pixel format is converted on the way in and out. Each operation
  has a u8 integer path and a float path.
- **Execution:** processing is described first, then planned. Row-local steps are fused into
  one pass over cache-sized bands; neighbourhood steps (resample, convolve) mark band
  boundaries.
- **Packaging:** `Indiko.Imaging` is the core. Formats may later split into
  `Indiko.Imaging.<Format>` packages; AVIF, JPEG XL and Drawing are separate packages after
  version 1.
