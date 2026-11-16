using Indiko.Imaging.Benchmarks;

namespace Indiko.Imaging.Tests;

/// <summary>The catalog and manifest in the repository are consistent with each other.</summary>
public sealed class BenchCatalogTests
{
    [Fact]
    public void TheCatalogLoadsAndEveryIdIsUnique()
    {
        var catalog = BenchEnvironment.Catalog;

        Assert.NotEmpty(catalog.Scenarios);
        Assert.Equal(catalog.Scenarios.Count, catalog.Scenarios.Select(s => s.Id).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void EveryFileTheCatalogReadsIsPinnedByTheManifest()
    {
        var pinned = BenchEnvironment.Corpus.Manifest.Files.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);

        var unpinned = BenchEnvironment.Catalog.ReferencedFiles().Where(f => !pinned.Contains(f)).ToArray();

        Assert.Empty(unpinned);
    }

    [Fact]
    public void EveryPinnedFileHasAHashAndAPositiveSize()
    {
        foreach (var file in BenchEnvironment.Corpus.Manifest.Files)
        {
            Assert.Matches("^[0-9a-f]{64}$", file.Sha256);
            Assert.True(file.Bytes > 0, file.Name);
            Assert.True(file.Width > 0 && file.Height > 0, file.Name);
        }
    }

    [Theory]
    [InlineData("""{ "version": 1, "scenarios": [ { "id": "decode/a", "kind": "decode", "input": "x" }, { "id": "decode/a", "kind": "decode", "input": "y" } ] }""")]
    [InlineData("""{ "version": 1, "scenarios": [ { "id": "encode/a", "kind": "decode", "input": "x" } ] }""")]
    [InlineData("""{ "version": 1, "scenarios": [ { "id": "warp/a", "kind": "warp", "input": "x" } ] }""")]
    public void ACatalogWithDuplicateIdsMislabelledKindsOrUnknownKindsIsRejected(string json)
    {
        Assert.Throws<FormatException>(() => ScenarioCatalog.Parse(json));
    }

    [Fact]
    public void ArgumentsAreReadInvariantly()
    {
        var catalog = ScenarioCatalog.Parse("""
            { "version": 1, "scenarios": [ { "id": "process/a", "kind": "process", "input": "x",
              "args": { "amount": "1.25", "width": "800", "linear": "true" } } ] }
            """);
        var scenario = catalog.Get("process/a");

        Assert.Equal(1.25f, scenario.FloatArg("amount"));
        Assert.Equal(800, scenario.IntArg("width"));
        Assert.True(scenario.BoolArg("linear"));
        Assert.False(scenario.BoolArg("absent"));
        Assert.Null(scenario.OptionalArg("absent"));
    }

    [Theory]
    [InlineData("", "decode/png", true)]
    [InlineData("decode/*", "decode/png", true)]
    [InlineData("decode/*", "encode/png", false)]
    [InlineData("encode/*, process/resize-*", "process/resize-bicubic-2000", true)]
    [InlineData("process/resize-?", "process/resize-ab", false)]
    public void TheScenarioFilterMatchesGlobs(string globs, string id, bool expected)
    {
        Assert.Equal(expected, ScenarioBenchmark.GlobFilter(globs)(id));
    }
}
