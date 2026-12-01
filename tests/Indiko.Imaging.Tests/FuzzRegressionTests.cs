using Indiko.Imaging.Fuzz;

namespace Indiko.Imaging.Tests;

/// <summary>
/// Holds the decoders to the contract the fuzzer checks (docs/FUZZING.md): an input is read or
/// rejected with an <see cref="ImagingException"/>, without leaking pixel memory or allocating
/// past the budget. Replays every input the fuzzer once failed on, and every seed it starts from.
/// </summary>
public sealed class FuzzRegressionTests
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Fuzz");

    private static readonly Lazy<Dictionary<string, byte[]>> SeedsByName = new(() => Seeds.Create().ToDictionary(s => s.Name, s => s.Data));

    public static TheoryData<string> Findings() => [.. Directory.GetFiles(Folder, "*.bin").Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal)];

    public static TheoryData<string> SeedNames() => [.. SeedsByName.Value.Keys.Order(StringComparer.Ordinal)];

    [Fact]
    public void TheFindingsAreThere() => Assert.NotEmpty(Findings());

    [Theory]
    [MemberData(nameof(Findings))]
    public void AFormerFindingKeepsTheContract(string name) => AssertContract(File.ReadAllBytes(Path.Combine(Folder, name)));

    [Theory]
    [MemberData(nameof(SeedNames))]
    public void ASeedKeepsTheContract(string name) => AssertContract(SeedsByName.Value[name]);

    private static void AssertContract(byte[] data)
    {
        var finding = FuzzTarget.Run(data, FuzzTarget.CreateConfiguration(), 0);
        Assert.True(finding is null, finding is null ? null : $"{finding.Signature}\n{finding.Exception}");
    }
}
