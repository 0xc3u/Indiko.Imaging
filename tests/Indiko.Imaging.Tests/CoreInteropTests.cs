using System.Buffers;
using System.Runtime.InteropServices;
using Indiko.Imaging.Formats;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Tests;

/// <summary>Wrapping foreign memory, asynchronous saving, data URIs, rows of several images, allocation tracking.</summary>
public sealed class CoreInteropTests
{
    private static Image Noise(int width, int height, int seed)
    {
        var bytes = new byte[width * height * 4];
        new Random(seed).NextBytes(bytes);
        return Image.FromPixels(bytes, width, height, ExchangeFormat.Rgba8);
    }

    private static byte[] Rgba(Image image)
    {
        var bytes = new byte[image.Width * image.Height * 4];
        image.CopyPixels(bytes, ExchangeFormat.Rgba8);
        return bytes;
    }

    private sealed class Owner(byte[] array) : IMemoryOwner<byte>
    {
        public bool Disposed { get; private set; }

        public Memory<byte> Memory => array;

        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void AnOwnedBufferIsUsedInPlaceAndReleasedWithTheImage()
    {
        var owner = new Owner(new byte[4 * 3 * 2]);
        using (var image = Image.Wrap(owner, 3, 2, PixelFormat.Rgba8))
        {
            image.Frames.Root.GetRow<Rgba8>(1)[2] = new Rgba8(1, 2, 3, 4);
            Assert.Equal([1, 2, 3, 4], owner.Memory.Span[20..24].ToArray());
            Assert.False(owner.Disposed);
        }

        Assert.True(owner.Disposed);
    }

    [Fact]
    public unsafe void UnmanagedMemoryIsUsedInPlaceAndNotFreed()
    {
        var native = (byte*)NativeMemory.AllocZeroed(64);
        try
        {
            using (var image = Image.Wrap(native, 64, 4, 2, PixelFormat.Rgba8, stride: 32))
            {
                image.Frames.Root.GetRow<Rgba8>(1)[0] = new Rgba8(9, 8, 7, 6);
            }

            Assert.Equal(9, native[32]);
            Assert.Equal(6, native[35]);
            Assert.Throws<ArgumentException>(() => Image.Wrap(native, 47, 4, 2, PixelFormat.Rgba8, stride: 32));
        }
        finally
        {
            NativeMemory.Free(native);
        }
    }

    [Fact]
    public async Task SavingAsynchronouslyWritesTheSameBytes()
    {
        using var image = Noise(40, 30, 1);
        var encoder = ImageFormats.Png.CreateEncoder()!;
        using var sync = new MemoryStream();
        image.Save(sync, encoder);
        using var async = new MemoryStream();
        await image.SaveAsync(async, encoder, TestContext.Current.CancellationToken);
        Assert.Equal(sync.ToArray(), async.ToArray());

        var path = Path.Combine(Path.GetTempPath(), $"indiko-{Guid.NewGuid():N}.png");
        try
        {
            await image.SaveAsync(path, TestContext.Current.CancellationToken);
            Assert.Equal(sync.ToArray(), await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
            using var back = await Image.LoadAsync(path, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(Rgba(image), Rgba(back));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ADataUriRoundTrips()
    {
        using var image = Noise(9, 7, 2);
        var uri = image.ToBase64DataUri();
        Assert.StartsWith("data:image/png;base64,", uri, StringComparison.Ordinal);
        using var back = Image.LoadDataUri(uri);
        Assert.Equal(Rgba(image), Rgba(back));
        Assert.Throws<FormatException>(() => Image.LoadDataUri("data:image/png,abc"));
        Assert.Throws<FormatException>(() => Image.LoadDataUri("image/png;base64,abc"));
    }

    [Fact]
    public void RowsOfThreeImagesArriveTogether()
    {
        using var a = Noise(5, 4, 3);
        using var b = Noise(7, 4, 4);
        using var c = Image.Create(5, 4, PixelFormat.Rgba8);
        a.ProcessPixelRows(b, c, (y, ra, rb, rc) =>
        {
            Assert.Equal(20, ra.Length);
            Assert.Equal(28, rb.Length);
            for (var i = 0; i < ra.Length; i++)
            {
                rc[i] = (byte)(ra[i] ^ rb[i]);
            }
        });

        var (pa, pb, pc) = (Rgba(a), Rgba(b), Rgba(c));
        for (var y = 0; y < 4; y++)
        {
            for (var i = 0; i < 20; i++)
            {
                Assert.Equal((byte)(pa[y * 20 + i] ^ pb[y * 28 + i]), pc[y * 20 + i]);
            }
        }

        using var shorter = Image.Create(5, 3, PixelFormat.Rgba8);
        Assert.Throws<ArgumentException>(() => a.ProcessPixelRows(shorter, (_, _, _) => { }));
    }

    [Fact]
    public void TrackingFindsWhatWasNotReleased()
    {
        var allocator = new PooledAllocator { TrackAllocations = true };
        var configuration = new ImagingConfiguration { Allocator = allocator };
        var kept = Image.Create(64, 64, PixelFormat.Rgba8, configuration);
        using (Image.Create(32, 32, PixelFormat.Rgba8, configuration))
        {
            Assert.Equal(2, allocator.LiveBlocks);
        }

        Assert.Equal(1, allocator.LiveBlocks);
        Assert.Equal(64 * 64 * 4, allocator.LiveBytes);
        var leak = Assert.Single(allocator.GetLiveAllocations());
        Assert.Equal(64 * 64 * 4, leak.Bytes);
        Assert.Contains(nameof(TrackingFindsWhatWasNotReleased), leak.StackTrace, StringComparison.Ordinal);

        kept.Dispose();
        Assert.Equal(0, allocator.LiveBlocks);
        Assert.Empty(allocator.GetLiveAllocations());
    }
}
