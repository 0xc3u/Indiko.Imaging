using System.Diagnostics;
using ImageMagick;
using Indiko.Imaging.Benchmarks;
using Indiko.Imaging.Corpus;

// generate  (default)  write the corpus, then compare it with the manifest; exit 1 on any difference
// pin                  write the corpus and rewrite the manifest from it
// crosscheck           encode with this library, decode with the established decoder, compare
// reference            decode the existing corpus with the established decoder into bench/corpus/reference.json
// --only name[,name]   restrict to some files (generate only)
//
// generate and pin also write the references when they succeed.

var pin = args.Contains("pin");
var only = args.SkipWhile(a => a != "--only").Skip(1).FirstOrDefault()?.Split(',').ToHashSet(StringComparer.Ordinal);

var bench = BenchEnvironment.Root;
var folder = Path.Combine(bench, "corpus");
var manifestPath = Path.Combine(bench, "corpus.manifest.json");
Directory.CreateDirectory(folder);

if (args.Contains("crosscheck"))
{
    return CrossCheck.Run(folder);
}

if (args.Contains("reference"))
{
    References.Build(folder, CorpusManifest.Load(manifestPath).Files).Save(folder);
    return 0;
}

var files = new List<CorpusFile>();
var failed = false;
foreach (var entry in CorpusSpec.Entries)
{
    if (only is not null && !only.Contains(entry.Name))
    {
        continue;
    }

    var path = Path.Combine(folder, entry.Name);
    var clock = Stopwatch.StartNew();
    try
    {
        entry.Write(path);
    }
    catch (MagickException ex)
    {
        Console.Error.WriteLine($"{entry.Name}: cannot encode: {ex.Message}");
        failed = true;
        continue;
    }

    var file = new CorpusFile(entry.Name, Corpus.HashFile(path), new FileInfo(path).Length, entry.Width, entry.Height, entry.Description);
    files.Add(file);
    Console.WriteLine($"{entry.Name,-30} {file.Bytes,12:N0} B  {clock.Elapsed.TotalSeconds,5:0.0} s  {file.Sha256[..12]}");
}

var encoder = $"Magick.NET {typeof(MagickImage).Assembly.GetName().Version} / {MagickNET.Version}";
var fresh = new CorpusManifest(1, "tools/Indiko.Imaging.Corpus", encoder, files);

if (pin)
{
    if (failed || only is not null)
    {
        Console.Error.WriteLine("Not pinning: every file must be generated, and generated without error.");
        return 1;
    }

    fresh.Save(manifestPath);
    Console.WriteLine($"Pinned {files.Count} files in {manifestPath}");
    References.Build(folder, files).Save(folder);
    return 0;
}

if (!File.Exists(manifestPath))
{
    Console.Error.WriteLine($"No manifest at {manifestPath}. Run with 'pin' to create it.");
    return 1;
}

var pinned = CorpusManifest.Load(manifestPath).Files.ToDictionary(f => f.Name, StringComparer.Ordinal);
var differences = files
    .Where(f => !pinned.TryGetValue(f.Name, out var p) || !string.Equals(p.Sha256, f.Sha256, StringComparison.OrdinalIgnoreCase))
    .Select(f => f.Name)
    .ToArray();
foreach (var name in differences)
{
    Console.Error.WriteLine($"{name}: differs from the manifest");
}

if (failed || differences.Length > 0)
{
    Console.Error.WriteLine(
        "The corpus does not reproduce. A different encoder version writes different bytes; " +
        "if the change is intended, run 'pin' and commit the manifest.");
    return 1;
}

Console.WriteLine($"Corpus reproduces the manifest: {files.Count} files.");
if (only is null)
{
    References.Build(folder, files).Save(folder);
}

return 0;
