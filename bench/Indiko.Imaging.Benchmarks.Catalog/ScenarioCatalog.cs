using System.Text.Json;

namespace Indiko.Imaging.Benchmarks;

/// <summary>The parsed and validated <c>bench/scenarios.json</c>.</summary>
public sealed class ScenarioCatalog
{
    private readonly Dictionary<string, Scenario> _byId;

    private ScenarioCatalog(int version, IReadOnlyList<Scenario> scenarios)
    {
        Version = version;
        Scenarios = scenarios;
        _byId = scenarios.ToDictionary(s => s.Id, StringComparer.Ordinal);
    }

    /// <summary>Catalog format version.</summary>
    public int Version { get; }

    /// <summary>All scenarios, in file order.</summary>
    public IReadOnlyList<Scenario> Scenarios { get; }

    /// <summary>The scenario with this id.</summary>
    public Scenario Get(string id) =>
        _byId.TryGetValue(id, out var scenario)
            ? scenario
            : throw new KeyNotFoundException($"No scenario '{id}' in the catalog.");

    /// <summary>Every file the scenarios read: their inputs and any overlay argument.</summary>
    public IReadOnlySet<string> ReferencedFiles() =>
        Scenarios
            .SelectMany(s => s.OptionalArg("overlay") is { } overlay ? [s.Input, overlay] : new[] { s.Input })
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>Load and validate a catalog file.</summary>
    public static ScenarioCatalog Load(string path) => Parse(File.ReadAllText(path));

    /// <summary>Parse and validate catalog JSON.</summary>
    public static ScenarioCatalog Parse(string json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
        var root = document.RootElement;
        var version = root.GetProperty("version").GetInt32();

        var scenarios = new List<Scenario>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var element in root.GetProperty("scenarios").EnumerateArray())
        {
            var id = element.GetProperty("id").GetString() ?? throw new FormatException("A scenario has no id.");
            var kindName = element.GetProperty("kind").GetString() ?? "";
            var kind = ParseKind(kindName) ?? throw new FormatException($"Scenario '{id}' has an unknown kind '{kindName}'.");
            var input = element.GetProperty("input").GetString() ?? throw new FormatException($"Scenario '{id}' has no input.");

            // The id carries the kind as its first segment, so a result file can be read without the catalog.
            if (!id.StartsWith(kindName + "/", StringComparison.Ordinal))
            {
                throw new FormatException($"Scenario '{id}' must start with its kind '{kindName}/'.");
            }

            if (!seen.Add(id))
            {
                throw new FormatException($"Scenario id '{id}' appears twice.");
            }

            var args = new Dictionary<string, string>(StringComparer.Ordinal);
            if (element.TryGetProperty("args", out var argsElement))
            {
                foreach (var property in argsElement.EnumerateObject())
                {
                    args[property.Name] = property.Value.GetString() ?? "";
                }
            }

            scenarios.Add(new Scenario(id, kind, input, args));
        }

        return new ScenarioCatalog(version, scenarios);
    }

    private static ScenarioKind? ParseKind(string name) => name switch
    {
        "identify" => ScenarioKind.Identify,
        "decode" => ScenarioKind.Decode,
        "decode-to-size" => ScenarioKind.DecodeToSize,
        "encode" => ScenarioKind.Encode,
        "convert" => ScenarioKind.Convert,
        "process" => ScenarioKind.Process,
        "pipeline" => ScenarioKind.Pipeline,
        _ => null,
    };
}
