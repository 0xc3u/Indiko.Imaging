# Contributing to Indiko.Imaging

Indiko.Imaging is a **clean-room** implementation: it is written from public specifications and
permissively licensed reference code, and from nothing else. The rules below protect the
licence of everyone who depends on the package. A contribution that breaks them is reverted,
however good it is.

## Where code may come from

**Allowed**
1. **Public specifications.**
   - ITU-T, ISO/IEC, W3C, IETF RFCs;
   - format documents published by their owners: TIFF 6.0, the OpenEXR documentation,
     the QOI specification, CIPA DC-008, the ICC specification, IPTC IIM, XMP and the like.
2. **Reference implementations under a permissive licence**, ported or adapted, provided that:
   - the licence is one of MIT, BSD-2-Clause, BSD-3-Clause, zlib, IJG, libpng, Apache-2.0,
     Unlicense or public domain;
   - the header of every file that contains derived code names the origin project, the file
     or files, the version or commit, and the licence;
   - the licence text is added to `NOTICE` the first time an origin is used.
3. **Published papers and textbooks**, for algorithms. Cite the source in a comment.
4. **Your own work.**

**Not allowed**
- Reading, copying, translating or paraphrasing source code of image libraries that are
  **not** under one of the licences above. That covers split, dual, commercial,
  source-available and copyleft licences.
  - If you have studied such code in the area you want to work on, say so in the pull request
    and work on a different area.
  - "Rewriting it in your own words" does not make it clean.
- Test images whose licence is unknown or does not allow redistribution.
- Naming other imaging libraries as a model, a comparison or a reference, anywhere in this
  repository: code, comments, documentation, commit messages, issues, package metadata.
  - Describe behaviour by what it does or by the specification that defines it,
    never by comparison with another library.
  - The one exception is a tooling dependency that has to be declared to be used: the encoder
    behind `tools/Indiko.Imaging.Corpus`. It appears in package references, `using`
    directives and the corpus manifest, and nowhere else.
- New package dependencies in anything under `src/`. The shipping libraries depend on the
  .NET runtime and nothing else.

## Performance

Speed is a requirement. Every scenario in `bench/scenarios.json` has a baseline, and a change
that makes a supported scenario more than 2 % slower than the baseline does not merge. See
[docs/PERFORMANCE.md](docs/PERFORMANCE.md).

- Run `smoke` and the affected scenarios before and after your change, and put both numbers in
  the pull request.
- An optimisation that changes output must say so and show the difference is within the codec's
  or operation's tolerance.

## Code

- .NET 10, C# latest, nullable enabled, warnings are errors.
- The shipping libraries must remain trimming- and AOT-compatible. No reflection, no `dynamic`,
  no runtime code generation.
- Public API needs XML documentation.
- The public API is listed in `tests/Indiko.Imaging.Tests/PublicApi.txt`, and `PublicApiTests`
  fails on any difference. A change to the API updates the list in the same commit, so the
  review sees it; the test writes the current surface to `PublicApi.received.txt` to copy over.
- `samples/Indiko.Imaging.AotSample` is published with Native AOT and run on CI. A trim or AOT
  warning fails the build.
- Tests use xunit v3. Every decoder needs conformance tests against reference output. Every
  operation needs tests that pin its result, not just that it runs.

## Commits

Conventional style (`feat:`, `fix:`, `perf:`, `docs:`, `test:`, `build:`, `chore:`). A `perf:`
commit states the scenario and the before/after numbers in its body.
