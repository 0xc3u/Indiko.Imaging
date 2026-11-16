using System.Buffers;
using System.Collections.Concurrent;
using System.Numerics;

namespace Indiko.Imaging.Memory;

/// <summary>Provides the memory pixel data lives in.</summary>
public abstract class ImageAllocator
{
    /// <summary>The largest single block, in bytes. Frames larger than this are held in segments.</summary>
    public int MaxBlockBytes { get; init; } = 32 * 1024 * 1024;

    /// <summary>A block of at least <paramref name="bytes"/> bytes.</summary>
    /// <param name="bytes">The size needed.</param>
    /// <param name="clear">Whether the block must be zeroed. Unzeroed blocks are faster to obtain.</param>
    public abstract IMemoryOwner<byte> Allocate(int bytes, bool clear);

    /// <summary>Release pooled memory.</summary>
    public virtual void Trim()
    {
    }

    /// <summary>The allocator used unless configured otherwise.</summary>
    public static ImageAllocator Default { get; } = new PooledAllocator();
}

/// <summary>
/// Pools arrays in power-of-two size classes. Arrays from 64 KiB up live on the pinned object
/// heap: they never move and never fragment the large-object heap.
/// </summary>
/// <remarks>
/// Pixel memory is deliberately managed rather than native. A span over a managed array keeps the
/// array alive; a span over native memory does not keep its owner alive, so freeing native memory
/// from a finaliser could pull it from under code still using it. A buffer that is never disposed
/// is therefore simply collected, and only its reuse is lost.
/// </remarks>
public sealed class PooledAllocator : ImageAllocator
{
    private const int MinPooledClass = 16; // 64 KiB
    private readonly ConcurrentBag<byte[]>[] _pools = new ConcurrentBag<byte[]>[31];
    private long _pooledBytes;

    /// <summary>Create an allocator.</summary>
    public PooledAllocator()
    {
        for (var i = 0; i < _pools.Length; i++)
        {
            _pools[i] = [];
        }
    }

    /// <summary>The most memory the pool keeps for reuse.</summary>
    public long MaxPooledBytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>Memory currently held by the pool for reuse.</summary>
    public long PooledBytes => Interlocked.Read(ref _pooledBytes);

    /// <inheritdoc/>
    public override IMemoryOwner<byte> Allocate(int bytes, bool clear)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        var sizeClass = SizeClass(bytes);
        if (sizeClass < MinPooledClass)
        {
            return new Lease(this, new byte[bytes], bytes, pooled: false);
        }

        if (_pools[sizeClass].TryTake(out var array))
        {
            Interlocked.Add(ref _pooledBytes, -array.Length);
            if (clear)
            {
                array.AsSpan(0, bytes).Clear();
            }
        }
        else
        {
            array = clear
                ? GC.AllocateArray<byte>(1 << sizeClass, pinned: true)
                : GC.AllocateUninitializedArray<byte>(1 << sizeClass, pinned: true);
        }

        return new Lease(this, array, bytes, pooled: true);
    }

    /// <inheritdoc/>
    public override void Trim()
    {
        foreach (var pool in _pools)
        {
            while (pool.TryTake(out var array))
            {
                Interlocked.Add(ref _pooledBytes, -array.Length);
            }
        }
    }

    private static int SizeClass(int bytes) => bytes <= 1 ? 0 : 32 - BitOperations.LeadingZeroCount((uint)(bytes - 1));

    private void Return(byte[] array)
    {
        if (Interlocked.Add(ref _pooledBytes, array.Length) <= MaxPooledBytes)
        {
            _pools[BitOperations.Log2((uint)array.Length)].Add(array);
        }
        else
        {
            Interlocked.Add(ref _pooledBytes, -array.Length);
        }
    }

    private sealed class Lease(PooledAllocator owner, byte[] array, int length, bool pooled) : IMemoryOwner<byte>
    {
        private byte[]? _array = array;

        public Memory<byte> Memory => _array is { } a ? a.AsMemory(0, length) : throw new ObjectDisposedException(nameof(Lease));

        public void Dispose()
        {
            var a = Interlocked.Exchange(ref _array, null);
            if (a is not null && pooled)
            {
                owner.Return(a);
            }
        }
    }
}

/// <summary>Plain managed arrays, unpooled.</summary>
public sealed class ManagedAllocator : ImageAllocator
{
    /// <inheritdoc/>
    public override IMemoryOwner<byte> Allocate(int bytes, bool clear) =>
        new ArrayOwner(clear ? new byte[bytes] : GC.AllocateUninitializedArray<byte>(bytes));

    private sealed class ArrayOwner(byte[] array) : IMemoryOwner<byte>
    {
        public Memory<byte> Memory => array;

        public void Dispose()
        {
        }
    }
}
