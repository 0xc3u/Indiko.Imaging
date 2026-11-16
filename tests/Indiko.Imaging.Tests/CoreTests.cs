using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Tests;

/// <summary>Memory, buffers, images and frames.</summary>
public sealed class CoreTests
{
    [Fact]
    public void ALargeFrameIsHeldInSegmentsOfWholeRows()
    {
        var allocator = new PooledAllocator { MaxBlockBytes = 1000 };
        using var buffer = PixelBuffer.Allocate(allocator, 30, 50, PixelFormat.Rgba8, clear: true);

        Assert.True(buffer.SegmentCount > 1);
        Assert.False(buffer.TryGetContiguous(out _));
        for (var y = 0; y < buffer.Height; y++)
        {
            var row = buffer.GetRow(y);
            Assert.Equal(120, row.Length);
            row.Fill((byte)y);
        }

        for (var y = 0; y < buffer.Height; y++)
        {
            Assert.All(buffer.GetRow(y).ToArray(), b => Assert.Equal((byte)y, b));
        }
    }

    [Fact]
    public void AContiguousRequestIsOneBlock()
    {
        var allocator = new PooledAllocator { MaxBlockBytes = 1000 };
        using var buffer = PixelBuffer.Allocate(allocator, 30, 50, PixelFormat.Rgba8, clear: true, contiguous: true);

        Assert.Equal(1, buffer.SegmentCount);
        Assert.True(buffer.TryGetContiguous(out var memory));
        Assert.Equal(30 * 50 * 4, memory.Length);
    }

    [Fact]
    public void ReturnedBlocksAreReusedAndTrimmingFreesThem()
    {
        var allocator = new PooledAllocator();
        allocator.Allocate(200_000, clear: false).Dispose();
        Assert.True(allocator.PooledBytes >= 200_000);

        using (allocator.Allocate(150_000, clear: true))
        {
            Assert.Equal(0, allocator.PooledBytes);
        }

        allocator.Trim();
        Assert.Equal(0, allocator.PooledBytes);
    }

    [Fact]
    public void ClearedMemoryIsZeroEvenWhenReused()
    {
        var allocator = new PooledAllocator();
        using (var dirty = allocator.Allocate(100_000, clear: false))
        {
            dirty.Memory.Span.Fill(0xAB);
        }

        using var clean = allocator.Allocate(100_000, clear: true);
        Assert.True(clean.Memory.Span.IndexOfAnyExcept((byte)0) < 0);
    }

    [Fact]
    public void RowsOutsideTheFrameAreRefused()
    {
        using var buffer = PixelBuffer.Allocate(ImageAllocator.Default, 4, 4, PixelFormat.Gray8, clear: true);
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.GetRow(4).Length);
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.GetRow(-1).Length);
    }

    [Fact]
    public void TypedRowsMustMatchTheStorage()
    {
        using var image = Image.Create(3, 2, PixelFormat.Rgba8, new RgbaF(1, 0, 0, 1));
        var row = image.Frames.Root.GetRow<Rgba8>(1);
        Assert.Equal(new Rgba8(255, 0, 0, 255), row[2]);
        Assert.Throws<InvalidOperationException>(() => image.Frames.Root.GetRow<Rgb8>(0).Length);
    }

    [Fact]
    public void WrappedMemoryIsSharedNotCopied()
    {
        var memory = new byte[2 * 2 * 3];
        using var image = Image.Wrap(memory, 2, 2, PixelFormat.Rgb8);
        image.Apply(p => p.Invert());
        Assert.All(memory, b => Assert.Equal(255, b));
    }

    [Fact]
    public void WrappingTooLittleMemoryIsRefused()
    {
        Assert.Throws<ArgumentException>(() => Image.Wrap(new byte[11], 2, 2, PixelFormat.Rgb8));
        Assert.Throws<ArgumentException>(() => Image.Wrap(new byte[100], 2, 2, PixelFormat.Rgb8, stride: 5));
    }

    [Fact]
    public void ACloneIsIndependent()
    {
        using var image = Image.Create(4, 4, PixelFormat.Gray8);
        using var clone = image.Clone();
        clone.Apply(p => p.Invert());

        Assert.Equal(0, image.Frames.Root.GetRow(0)[0]);
        Assert.Equal(255, clone.Frames.Root.GetRow(0)[0]);
    }

    [Fact]
    public void FramesMustMatchTheImageAndTheLastCannotBeRemoved()
    {
        using var image = Image.Create(4, 4, PixelFormat.Rgba8);
        Assert.Throws<ArgumentException>(() =>
            image.Frames.Add(PixelBuffer.Allocate(ImageAllocator.Default, 5, 4, PixelFormat.Rgba8, clear: true)));

        image.Frames.AddCopyOf(0);
        Assert.Equal(2, image.Frames.Count);
        using var exported = image.Frames.Export(1);
        Assert.Single(image.Frames);
        Assert.Throws<InvalidOperationException>(() => image.Frames.RemoveAt(0));
    }

    [Fact]
    public void ConvertingKeepsTheSourceAndProducesTheNewStorage()
    {
        using var image = Image.Create(8, 8, PixelFormat.Rgb8, new RgbaF(0.5f, 0.25f, 1, 1));
        using var converted = image.ConvertTo(PixelFormat.RgbaF32);

        Assert.Equal(PixelFormat.Rgb8, image.Format);
        Assert.Equal(PixelFormat.RgbaF32, converted.Format);
        var pixel = converted.Frames.Root.GetRow<RgbaF>(3)[3];
        Assert.Equal(128 / 255f, pixel.R, 5);
        Assert.Equal(1f, pixel.A);
    }
}
