using ImageMagick;
using Indiko.Imaging.Benchmarks;

namespace Indiko.Imaging.Corpus;

/// <summary>Decodes every corpus file with the established decoder and records the result.</summary>
internal static class References
{
    private static readonly HashSet<string> LossyExtensions = [".jpg", ".jpeg"];

    public static CorpusReferenceSet Build(string folder, IEnumerable<CorpusFile> files)
    {
        var refFolder = Path.Combine(folder, "ref");
        Directory.CreateDirectory(refFolder);
        var references = new List<CorpusReference>();
        foreach (var file in files)
        {
            var path = Path.Combine(folder, file.Name);
            try
            {
                references.Add(Reference(path, file.Name, refFolder));
                Console.WriteLine($"reference  {file.Name}");
            }
            catch (MagickException ex)
            {
                Console.Error.WriteLine($"reference  {file.Name}: cannot decode: {ex.Message}");
            }
        }

        return new CorpusReferenceSet($"Magick.NET {typeof(MagickImage).Assembly.GetName().Version}", references);
    }

    private static CorpusReference Reference(string path, string name, string refFolder)
    {
        using var collection = new MagickImageCollection(path);
        var lossy = LossyExtensions.Contains(Path.GetExtension(name)) || name.Contains("lossy", StringComparison.Ordinal)
            || name.EndsWith("anim-vga-20f.webp", StringComparison.Ordinal);

        // Animations are compared as full composed frames; icons by their largest image.
        List<IMagickImage<ushort>> frames;
        if (name.EndsWith(".ico", StringComparison.Ordinal))
        {
            frames = [collection.OrderByDescending(i => i.Width * i.Height).ThenByDescending(i => i.Depth).First()];
        }
        else
        {
            collection.Coalesce();
            frames = [.. collection];
        }

        var first = frames[0];
        var depth = first.Depth > 8 && !lossy ? 16 : 8;
        var width = (int)first.Width;
        var height = (int)first.Height;
        var rowBytes = width * 4 * (depth / 8);

        var hashes = lossy ? null : new List<string>();
        using var raw = lossy ? File.Create(Path.Combine(refFolder, name + ".rgba8")) : null;
        foreach (var frame in frames)
        {
            if (frame.ColorSpace is ColorSpace.CMYK)
            {
                frame.ColorSpace = ColorSpace.sRGB;
            }

            using var pixels = frame.GetPixelsUnsafe();
            byte[] bytes;
            if (depth == 16)
            {
                var shorts = pixels.ToShortArray(PixelMapping.RGBA)!;
                bytes = new byte[shorts.Length * 2];
                Buffer.BlockCopy(shorts, 0, bytes, 0, bytes.Length);
            }
            else
            {
                bytes = pixels.ToByteArray(PixelMapping.RGBA)!;
            }

            if (raw is not null)
            {
                raw.Write(bytes);
            }
            else
            {
                for (var y = 0; y < height; y++)
                {
                    hashes!.Add(CorpusReference.HashRow(bytes.AsSpan(y * rowBytes, rowBytes)));
                }
            }
        }

        return new CorpusReference(name, width, height, frames.Count, depth, !lossy, hashes, lossy ? $"ref/{name}.rgba8" : null);
    }
}
