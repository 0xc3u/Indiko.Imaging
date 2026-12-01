# Fuzzing

`tools/Indiko.Imaging.Fuzz` feeds the decoders damaged and hostile input and checks that they
keep the contract in SPEC §1.6. It is a test tool and is not shipped in the package.

## The contract

For any sequence of bytes, every entry point that reads untrusted data either reads it, or
rejects it with an `ImagingException`:

- `UnknownImageFormatException` when no format recognises the input;
- `InvalidImageContentException` when the input is damaged or exceeds a limit;
- `ImageFormatNotSupportedException` when the input uses a feature version 1 refuses.

These count as a **finding**:

- any other exception, such as an index, argument, overflow or null reference error;
- a crash or stack overflow that ends the process;
- an input that runs longer than the timeout (a hang);
- a pixel buffer still allocated when the call returns, whether it succeeded or failed;
- an allocation the input should not be able to cause (see Budgets).

## What runs

Each input goes through every step below in turn. A step is the unit a finding is reported
against.

| Step | Entry point |
|---|---|
| `identify` | `Image.Identify` |
| `load-strict` | `Image.Load` with `DecodeIntegrity.Strict` |
| `load` | `Image.Load` with the default integrity |
| `load-tolerant` | `Image.Load` with `DecodeIntegrity.TolerateImageData` |
| `load-reduced` | `Image.Load` with a target size of 13×9 and conversion to sRGB |
| `load-stream` | `Image.Load` from a stream that cannot seek and returns short reads |
| `tiff` | `TiffFile`: up to eight pages, with their kind, info and pixels |
| `icon` | `IconFile.Load` and every entry |
| `jpeg-transform` | `JpegTransform.Apply` where `IsExact` allows it, and a decode of the result |
| `exif`, `icc`, `iptc` | `ExifProfile.TryParse`, `IccProfile.TryParse`, `IptcProfile.Parse` |

After each successful load the steps also do what a caller would do next: read the orientation,
the colour profile and the EXIF, IPTC, ICC and XMP metadata, and copy every frame out as RGBA.

## Budgets

Every decode runs with `LoadOptions.MaxPixels` set to 4,194,304 pixels (2²²). The limit is kept
small so that a decoder that ignores it shows up in the budgets below rather than as a slow run.

- **Pixel memory.** The allocator refuses to hold more than 2 × 16 bytes × `MaxPixels` at once:
  the limit at the widest pixel format, and twice that for a frame being composed onto a canvas.
- **Managed memory.** One step may allocate up to 256 MB besides the pixel buffers.
- **Time.** One input may run for up to `--timeout-ms` (10 s by default) before it counts as a
  hang.

## How inputs are made

- **Seeds.** The 162 seeds are written by the library's own encoders, so the fuzzer needs no
  sample files. They cover every format and the variants its encoder can write.
- **12-bit JPEG.** The JPEG encoder writes 8 bits only. Every JPEG seed is also added with the
  precision in its frame header set to 12, which keeps it well formed and takes it through the
  12-bit output path.
- **EXR compressions.** The EXR encoder writes only None, RLE, ZIPS and ZIP. Further seeds patch
  the compression byte to PIZ, PXR24, B44, B44A, DWAA and DWAB. Without them the fuzzer would
  never reach the decoders for those compressions, or the code that refuses the ones version 1
  does not support.
- **Mutation.** A mutation applies one to sixteen changes:
  - flipped bits;
  - boundary values written into length and size fields;
  - cut, repeated, overwritten and inserted ranges;
  - splices of two inputs.
- **PNG checksums.** After 80 % of mutations the PNG chunk checksums are repaired. Otherwise
  nearly every change would stop at the checksum and never reach the code behind it.
- **The corpus.** A mutated input joins the corpus when it reaches somewhere new. "Somewhere" is
  coarse: for each step, the exception type and the library method that threw it, or success.

That last point is the main limit of the tool. It does not measure code coverage, so a clean run
means that the paths mutation reaches easily are clean, not that every path was tried.

## Running it

```powershell
# Run for five minutes, or a fixed number of inputs; the same --seed repeats a run.
dotnet run -c Release --project tools/Indiko.Imaging.Fuzz -- run --seconds 300 --seed 1
dotnet run -c Release --project tools/Indiko.Imaging.Fuzz -- run --iterations 200000 --seed 1

# Write the seeds out, for inspection or for another fuzzer.
dotnet run -c Release --project tools/Indiko.Imaging.Fuzz -- seeds fuzz-seeds
```

`run` takes these options:

| Option | Meaning |
|---|---|
| `--seconds N` or `--iterations N` | When to stop |
| `--seed N` | Seeds the run, so that it can be repeated |
| `--out DIR` | Where results go; `fuzz-out` by default |
| `--timeout-ms N` | The hang limit per input |

`run` exits with 1 if it found anything and 0 otherwise.

`run` starts a supervisor that drives a worker process. Before each input, the worker writes the
input to the memory-mapped file `current.bin`, so the input survives when the worker dies.

- **A crash.** The supervisor saves `current.bin` as a finding and starts a new worker.
- **A hang.** A watchdog thread in the worker saves the input and ends the worker with exit code
  3. The supervisor then starts a new worker.

Each distinct finding is written once, to `findings/` in the output folder:

- `<step>-<hash>.bin` is the input;
- `<step>-<hash>.txt` holds the signature and the exception.

The signature is the step, the exception type and the library method that threw. Inputs that
fail in the same way are one finding.

## Working on a finding

```powershell
# Run one input, or every .bin in a folder, and print what happens to each.
dotnet run -c Release --project tools/Indiko.Imaging.Fuzz -- replay fuzz-out/findings/load-3f2a….bin

# Shrink an input while it still fails with the same signature; writes <name>.min.bin.
dotnet run -c Release --project tools/Indiko.Imaging.Fuzz -- minimize fuzz-out/findings/load-3f2a….bin
```

When `replay` runs a single file it records where each pixel buffer was allocated. A leak
report then shows the stack that allocated the buffer that was not released.

Once the fix is in, copy the input to `tests/Indiko.Imaging.Tests/Fuzz/` under its finding name.
`FuzzRegressionTests` replays every file there, and every seed, through the same steps and
budgets as the fuzzer, so a defect that comes back fails the test suite. The test project
compiles `FuzzTarget.cs` and `Seeds.cs` from the fuzzer, so the two cannot drift apart.

## What it has found

The first four runs reported 36 findings, a few of them the same defect reached twice. After the
fixes a fifth run of five minutes and 6.2 million inputs found nothing. Grouped by kind:

| Kind | Examples |
|---|---|
| Unbounded allocations | Headers that declare huge images; an EXR whose data window is far larger than its display window. These led to `LoadOptions.MaxPixels`. |
| Pixel buffers leaked on failure | APNG frames composed before a later frame failed |
| Arithmetic | Division by zero, and range checks that wrapped around for 64-bit TIFF counts |
| Index and argument errors | Short JPEG segments, empty scan headers, over-subscribed Huffman tables, WebP chunk walks |
| Runtime exceptions | zlib errors that escaped as `IOException` instead of reporting damage |
