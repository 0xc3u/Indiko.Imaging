using Indiko.Imaging.Benchmarks;

namespace Indiko.Imaging.Tests;

/// <summary>
/// Every corpus file this library can decode, against an established decoder: exactly for
/// lossless formats, within tolerance for lossy ones.
/// </summary>
public sealed class ReferenceDecodeTests
{
    public static TheoryData<string> Files()
    {
        var data = new TheoryData<string>();
        var set = CorpusReferenceSet.TryLoad(BenchEnvironment.Corpus.Folder);
        foreach (var reference in set?.Files ?? [])
        {
            data.Add(reference.Name);
        }

        if (data.Count == 0)
        {
            data.Add("(none)");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void DecodingMatchesTheReference(string name)
    {
        var set = CorpusReferenceSet.TryLoad(BenchEnvironment.Corpus.Folder);
        Assert.SkipWhen(set is null, "The corpus references have not been generated.");
        var reference = set!.Files.Single(f => f.Name == name);
        var format = ImagingConfiguration.Default.Formats.FindByExtension(Path.GetExtension(name));
        Assert.SkipUnless(format?.CanDecode == true, $"{format?.Name} cannot be decoded yet.");

        Image loaded;
        try
        {
            loaded = Image.Load(BenchEnvironment.Corpus.Read(name));
        }
        catch (NotImplementedException e)
        {
            // A codec that lives on another branch until it is merged (the WebP lossless bitstream).
            Assert.Skip($"{name}: {e.Message}");
            throw;
        }

        using var image = loaded;
        Assert.Equal(reference.Width, image.Width);
        Assert.Equal(reference.Height, image.Height);
        Assert.Equal(reference.Frames, image.Frames.Count);

        var layout = reference.Depth == 16 ? ExchangeFormat.Rgba16 : ExchangeFormat.Rgba8;
        var rowBytes = image.Width * 4 * (reference.Depth / 8);
        var pixels = new byte[rowBytes * image.Height];

        byte[]? expected = reference.PixelFile is { } file
            ? File.ReadAllBytes(Path.Combine(BenchEnvironment.Corpus.Folder, file))
            : null;

        for (var f = 0; f < image.Frames.Count; f++)
        {
            image.CopyPixels(pixels, layout, f);
            if (reference.Exact)
            {
                for (var y = 0; y < image.Height; y++)
                {
                    var actual = CorpusReference.HashRow(pixels.AsSpan(y * rowBytes, rowBytes));
                    Assert.True(reference.RowHashes![f * image.Height + y] == actual, $"{name}: frame {f}, row {y} differs from the reference.");
                }
            }
            else
            {
                CompareLossy(name, f, pixels, expected!.AsSpan(f * pixels.Length, pixels.Length));
            }
        }
    }

    /// <summary>
    /// Correct lossy decoders differ in rounding, transform precision and chroma upsampling. A
    /// mean error far below one level with rare small peaks is agreement; a decoding error shows
    /// as large peaks or a shifted mean.
    /// </summary>
    private static void CompareLossy(string name, int frame, ReadOnlySpan<byte> actual, ReadOnlySpan<byte> expected)
    {
        long sum = 0;
        var max = 0;
        var over3 = 0;
        for (var i = 0; i < actual.Length; i++)
        {
            var d = Math.Abs(actual[i] - expected[i]);
            sum += d;
            max = Math.Max(max, d);
            over3 += d > 3 ? 1 : 0;
        }

        var mean = (double)sum / actual.Length;
        Assert.True(mean < 0.75 && max <= 24 && over3 < actual.Length / 1000,
            $"{name} frame {frame}: mean |Δ| {mean:0.000}, max {max}, {over3} samples off by more than 3");
    }
}
