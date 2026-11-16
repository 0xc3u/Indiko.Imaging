using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Indiko.Imaging.Benchmarks;

/// <summary>One file of the corpus as the manifest pins it.</summary>
public sealed record CorpusFile(
    string Name,
    string Sha256,
    long Bytes,
    int Width,
    int Height,
    string Description);

/// <summary>
/// <c>bench/corpus.manifest.json</c>: what the generator produced, byte for byte.
/// Two harnesses compared against each other must read identical inputs; the hashes are what
/// makes "identical" checkable rather than assumed.
/// </summary>
public sealed record CorpusManifest(
    int Version,
    string Generator,
    string Encoder,
    IReadOnlyList<CorpusFile> Files)
{
    /// <summary>Serializer settings used for the manifest.</summary>
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Read a manifest file.</summary>
    public static CorpusManifest Load(string path) =>
        JsonSerializer.Deserialize<CorpusManifest>(File.ReadAllText(path), JsonOptions)
        ?? throw new FormatException($"'{path}' is not a corpus manifest.");

    /// <summary>Write a manifest file.</summary>
    public void Save(string path) => File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions) + "\n");
}

/// <summary>The generated benchmark inputs on disk.</summary>
public sealed class Corpus
{
    private readonly Dictionary<string, CorpusFile> _files;

    private Corpus(string folder, CorpusManifest manifest)
    {
        Folder = folder;
        Manifest = manifest;
        _files = manifest.Files.ToDictionary(f => f.Name, StringComparer.Ordinal);
    }

    /// <summary>The folder holding the files.</summary>
    public string Folder { get; }

    /// <summary>The manifest the files are checked against.</summary>
    public CorpusManifest Manifest { get; }

    /// <summary>Open the corpus under a bench folder.</summary>
    public static Corpus Open(string benchFolder) =>
        new(Path.Combine(benchFolder, "corpus"), CorpusManifest.Load(Path.Combine(benchFolder, "corpus.manifest.json")));

    /// <summary>The manifest entry for a file.</summary>
    public CorpusFile Describe(string name) =>
        _files.TryGetValue(name, out var file)
            ? file
            : throw new KeyNotFoundException($"'{name}' is not in the corpus manifest.");

    /// <summary>Full path of a corpus file.</summary>
    public string PathOf(string name) => Path.Combine(Folder, Describe(name).Name);

    /// <summary>The bytes of a corpus file.</summary>
    public byte[] Read(string name) => File.ReadAllBytes(PathOf(name));

    /// <summary>
    /// Every file that is missing or differs from the manifest. Empty means the corpus is exactly
    /// the one the manifest describes.
    /// </summary>
    public IReadOnlyList<string> Verify()
    {
        var problems = new List<string>();
        foreach (var file in Manifest.Files)
        {
            var path = Path.Combine(Folder, file.Name);
            if (!File.Exists(path))
            {
                problems.Add($"{file.Name}: missing");
                continue;
            }

            var actual = HashFile(path);
            if (!string.Equals(actual, file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"{file.Name}: sha256 {actual}, manifest {file.Sha256}");
            }
        }

        return problems;
    }

    /// <summary>Throw unless <see cref="Verify"/> finds nothing.</summary>
    public void EnsureValid()
    {
        var problems = Verify();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                "The benchmark corpus does not match bench/corpus.manifest.json. " +
                "Generate it with: dotnet run --project tools/Indiko.Imaging.Corpus -c Release\n  " +
                string.Join("\n  ", problems));
        }
    }

    /// <summary>Lower-case hex SHA-256 of a file.</summary>
    public static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
}
