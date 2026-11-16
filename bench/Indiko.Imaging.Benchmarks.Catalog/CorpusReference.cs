using System.Security.Cryptography;
using System.Text.Json;

namespace Indiko.Imaging.Benchmarks;

/// <summary>
/// How an established decoder reads one corpus file: the yardstick for this library's decoders.
/// </summary>
/// <remarks>
/// Lossless formats are pinned exactly, by a hash per row of RGBA pixels, so a mismatch names
/// its row. Lossy formats differ legitimately between correct decoders (rounding, IDCT,
/// upsampling); for them the reference pixels are stored, and tests compare within a tolerance.
/// </remarks>
public sealed record CorpusReference(
    string Name,
    int Width,
    int Height,
    int Frames,
    int Depth,
    bool Exact,
    IReadOnlyList<string>? RowHashes,
    string? PixelFile)
{
    /// <summary>Hash of one row of RGBA samples (8 or 16 bits, little-endian), as stored in <see cref="RowHashes"/>.</summary>
    public static string HashRow(ReadOnlySpan<byte> row) => Convert.ToHexStringLower(SHA256.HashData(row)[..8]);
}

/// <summary><c>bench/corpus/reference.json</c>: every reference, written by the corpus tool.</summary>
public sealed record CorpusReferenceSet(string Decoder, IReadOnlyList<CorpusReference> Files)
{
    /// <summary>Where the set lives under a corpus folder.</summary>
    public static string PathIn(string corpusFolder) => Path.Combine(corpusFolder, "reference.json");

    /// <summary>Read the set, or null when it has not been generated.</summary>
    public static CorpusReferenceSet? TryLoad(string corpusFolder)
    {
        var path = PathIn(corpusFolder);
        return File.Exists(path)
            ? JsonSerializer.Deserialize<CorpusReferenceSet>(File.ReadAllText(path), CorpusManifest.JsonOptions)
            : null;
    }

    /// <summary>Write the set.</summary>
    public void Save(string corpusFolder) =>
        File.WriteAllText(PathIn(corpusFolder), JsonSerializer.Serialize(this, CorpusManifest.JsonOptions) + "\n");
}
