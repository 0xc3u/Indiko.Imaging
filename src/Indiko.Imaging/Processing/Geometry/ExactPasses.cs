using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Indiko.Imaging.Conversion;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Processing;

/// <summary>
/// One of the eight symmetries of a rectangle (the dihedral group of order 8), as a 2×2 matrix
/// with entries 0 and ±1 acting on coordinates measured from the centre, y pointing down:
/// <c>x' = A x + B y</c>, <c>y' = C x + D y</c>.
/// </summary>
internal readonly record struct Dihedral(sbyte A, sbyte B, sbyte C, sbyte D)
{
    public static Dihedral Identity => new(1, 0, 0, 1);

    public static Dihedral FlipHorizontal => new(-1, 0, 0, 1);

    public static Dihedral FlipVertical => new(1, 0, 0, -1);

    /// <summary>Clockwise on screen: the point to the right of the centre moves below it.</summary>
    public static Dihedral Rotate90 => new(0, -1, 1, 0);

    public static Dihedral Rotate180 => new(-1, 0, 0, -1);

    public static Dihedral Rotate270 => new(0, 1, -1, 0);

    public bool IsIdentity => this == Identity;

    /// <summary>Whether rows become columns.</summary>
    public bool Transposes => A == 0;

    /// <summary>This symmetry followed by <paramref name="next"/>.</summary>
    public Dihedral Then(Dihedral next) => new(
        (sbyte)(next.A * A + next.B * C),
        (sbyte)(next.A * B + next.B * D),
        (sbyte)(next.C * A + next.D * C),
        (sbyte)(next.C * B + next.D * D));

    public static Dihedral From(RotateMode rotate) => rotate switch
    {
        RotateMode.None => Identity,
        RotateMode.Rotate90 => Rotate90,
        RotateMode.Rotate180 => Rotate180,
        RotateMode.Rotate270 => Rotate270,
        _ => throw new ArgumentOutOfRangeException(nameof(rotate), rotate, null),
    };

    public static Dihedral From(FlipAxis flip) => flip switch
    {
        FlipAxis.None => Identity,
        FlipAxis.Horizontal => FlipHorizontal,
        FlipAxis.Vertical => FlipVertical,
        _ => throw new ArgumentOutOfRangeException(nameof(flip), flip, null),
    };

    /// <summary>The symmetry that shows a picture stored with <paramref name="orientation"/> as it is meant to be seen.</summary>
    public static Dihedral From(ExifOrientation orientation) => orientation switch
    {
        ExifOrientation.TopRight => FlipHorizontal,
        ExifOrientation.BottomRight => Rotate180,
        ExifOrientation.BottomLeft => FlipVertical,
        ExifOrientation.LeftTop => Rotate90.Then(FlipHorizontal),
        ExifOrientation.RightTop => Rotate90,
        ExifOrientation.RightBottom => Rotate90.Then(FlipVertical),
        ExifOrientation.LeftBottom => Rotate270,
        _ => Identity,
    };
}

/// <summary>Quarter turns and flips, combined into one symmetry. Copies pixels; never resamples.</summary>
public sealed class OrientStep : PassStep
{
    internal OrientStep(Dihedral transform)
    {
        Transform = transform;
    }

    internal Dihedral Transform { get; }

    internal override Pass Build() => new OrientPass(Transform);

    /// <inheritdoc/>
    public override string ToString() => $"Orient({Transform.A}, {Transform.B}, {Transform.C}, {Transform.D})";
}

/// <summary>A rectangle cut out of the picture.</summary>
public sealed class CropStep : PassStep
{
    internal CropStep(Rectangle rectangle)
    {
        Rectangle = rectangle;
    }

    /// <summary>The part kept.</summary>
    public Rectangle Rectangle { get; }

    internal override Pass Build() => new CropPass(Rectangle);

    /// <inheritdoc/>
    public override string ToString() => $"Crop({Rectangle})";
}

/// <summary>The picture placed on a canvas of another size, filled with a colour.</summary>
public sealed class PadStep : PassStep
{
    internal PadStep(Size size, RgbaF color, Anchor anchor)
    {
        Size = size;
        Color = color;
        Anchor = anchor;
    }

    /// <summary>The canvas size.</summary>
    public Size Size { get; }

    /// <summary>The colour of the canvas around the picture.</summary>
    public RgbaF Color { get; }

    /// <summary>Where the picture sits on the canvas.</summary>
    public Anchor Anchor { get; }

    internal override Pass Build() => new PadPass(Size, Color, Anchor);

    /// <inheritdoc/>
    public override string ToString() => $"Pad({Size.Width}×{Size.Height}, {Anchor})";
}

internal sealed class OrientPass(Dihedral transform) : Pass
{
    public override PixelBuffer Run(PassContext context, PixelBuffer source, bool mayModify)
    {
        if (transform.IsIdentity)
        {
            return source;
        }

        // The inverse of an orthogonal matrix is its transpose: it maps output to source coordinates.
        var p = transform.A;
        var q = transform.C;
        var r = transform.B;
        var s = transform.D;
        if (transform.Transposes)
        {
            var destination = context.Allocate(source.Height, source.Width, source.Format);
            PixelCopy.Dispatch(source.Format.BytesPerPixel, new TransposeCopy(context, source, destination, q < 0, r < 0));
            return destination;
        }

        if (mayModify)
        {
            PixelCopy.Dispatch(source.Format.BytesPerPixel, new FlipInPlace(context, source, p < 0, s < 0));
            return source;
        }

        var copy = context.Allocate(source.Width, source.Height, source.Format);
        PixelCopy.Dispatch(source.Format.BytesPerPixel, new FlipCopy(context, source, copy, p < 0, s < 0));
        return copy;
    }

    private readonly struct FlipCopy(PassContext context, PixelBuffer source, PixelBuffer destination, bool flipX, bool flipY) : IPixelAction
    {
        public void Run<T>()
            where T : unmanaged
        {
            var src = source;
            var dst = destination;
            var height = src.Height;
            var fx = flipX;
            var fy = flipY;
            var stream = PixelCopy.ShouldStream(dst);
            context.ForBands(height, src.RowBytes, (from, to) =>
            {
                // Streaming writes whole lines once, so a mirrored row is reversed in a cached
                // scratch row first; otherwise it is reversed where it lands.
                var temp = fx && stream ? new T[src.Width] : null;
                for (var y = from; y < to; y++)
                {
                    var input = MemoryMarshal.Cast<byte, T>(src.GetRow(fy ? height - 1 - y : y));
                    var output = dst.GetRow(y);
                    if (temp is not null)
                    {
                        input.CopyTo(temp);
                        temp.AsSpan().Reverse();
                        PixelCopy.Copy(MemoryMarshal.AsBytes(temp.AsSpan()), output, stream: true);
                    }
                    else
                    {
                        PixelCopy.Copy(MemoryMarshal.AsBytes(input), output, stream);
                        if (fx)
                        {
                            MemoryMarshal.Cast<byte, T>(output).Reverse();
                        }
                    }
                }

                PixelCopy.StreamFence();
            });
        }
    }

    private readonly struct FlipInPlace(PassContext context, PixelBuffer buffer, bool flipX, bool flipY) : IPixelAction
    {
        public void Run<T>()
            where T : unmanaged
        {
            var b = buffer;
            var height = b.Height;
            var fx = flipX;
            if (!flipY)
            {
                context.ForBands(height, b.RowBytes, (from, to) =>
                {
                    for (var y = from; y < to; y++)
                    {
                        MemoryMarshal.Cast<byte, T>(b.GetRow(y)).Reverse();
                    }
                });
                return;
            }

            // Swap row pairs from the outside in; an odd middle row only needs reversing.
            context.ForBands((height + 1) / 2, b.RowBytes * 2L, (from, to) =>
            {
                var temp = new T[b.Width];
                for (var y = from; y < to; y++)
                {
                    var top = MemoryMarshal.Cast<byte, T>(b.GetRow(y));
                    var mirror = height - 1 - y;
                    if (mirror == y)
                    {
                        if (fx)
                        {
                            top.Reverse();
                        }

                        continue;
                    }

                    var bottom = MemoryMarshal.Cast<byte, T>(b.GetRow(mirror));
                    top.CopyTo(temp);
                    bottom.CopyTo(top);
                    temp.CopyTo(bottom);
                    if (fx)
                    {
                        top.Reverse();
                        bottom.Reverse();
                    }
                }
            });
        }
    }

    /// <summary>
    /// Rows become columns. Works on square tiles so that both the reads and the writes stay in
    /// cache: a tile is gathered from source rows into a small scratch block, which is then
    /// written out as contiguous runs of destination rows. Threads take blocks of tiles, a strip
    /// of tile rows by a run of tile columns, so that each touches few memory streams at once.
    /// </summary>
    private readonly struct TransposeCopy(PassContext context, PixelBuffer source, PixelBuffer destination, bool reverseColumns, bool reverseRows) : IPixelAction
    {
        /// <summary>Output rows per tile: the length of each contiguous read from a source row.</summary>
        private const int TileRows = 64;

        /// <summary>Output columns per tile: the number of source rows a tile reads.</summary>
        private const int TileColumns = 64;

        private const int TilesPerBlock = 8;

        public void Run<T>()
            where T : unmanaged
        {
            var src = source;
            var dst = destination;
            var reverseX = reverseColumns;
            var reverseY = reverseRows;
            var sourceWidth = src.Width;
            var sourceHeight = src.Height;
            var outWidth = dst.Width;
            var outHeight = dst.Height;
            var tileRows = (outHeight + TileRows - 1) / TileRows;
            var blockWidth = TileColumns * TilesPerBlock;
            var blocksPerRow = (outWidth + blockWidth - 1) / blockWidth;
            var stream = PixelCopy.ShouldStream(dst);
            context.ForBands(tileRows * blocksPerRow, (long)blockWidth * TileRows * Unsafe.SizeOf<T>(), (from, to) =>
            {
                Span<T> scratch = stackalloc T[TileRows * TileColumns];
                ref var block = ref MemoryMarshal.GetReference(scratch);
                for (var item = from; item < to; item++)
                {
                    var y0 = item / blocksPerRow * TileRows;
                    var n = Math.Min(TileRows, outHeight - y0);
                    var xStart = item % blocksPerRow * blockWidth;
                    var xEnd = Math.Min(outWidth, xStart + blockWidth);

                    // Output row y reads source column y, or W - 1 - y: a contiguous run per source row.
                    var c0 = reverseX ? sourceWidth - y0 - n : y0;
                    for (var x0 = xStart; x0 < xEnd; x0 += TileColumns)
                    {
                        var m = Math.Min(TileColumns, xEnd - x0);
                        var i = 0;
                        if (typeof(T) == typeof(uint) && Sse2.IsSupported && n >= 4)
                        {
                            for (; i + 4 <= m; i += 4)
                            {
                                var x = x0 + i;
                                Gather4x4(
                                    ref Unsafe.As<T, uint>(ref block),
                                    MemoryMarshal.Cast<byte, uint>(src.GetRow(reverseY ? sourceHeight - 1 - x : x)).Slice(c0, n),
                                    MemoryMarshal.Cast<byte, uint>(src.GetRow(reverseY ? sourceHeight - 2 - x : x + 1)).Slice(c0, n),
                                    MemoryMarshal.Cast<byte, uint>(src.GetRow(reverseY ? sourceHeight - 3 - x : x + 2)).Slice(c0, n),
                                    MemoryMarshal.Cast<byte, uint>(src.GetRow(reverseY ? sourceHeight - 4 - x : x + 3)).Slice(c0, n),
                                    i,
                                    reverseX);
                            }
                        }

                        for (; i < m; i++)
                        {
                            var x = x0 + i;
                            var row = MemoryMarshal.Cast<byte, T>(src.GetRow(reverseY ? sourceHeight - 1 - x : x)).Slice(c0, n);
                            ref var run = ref MemoryMarshal.GetReference(row);
                            if (reverseX)
                            {
                                for (var j = 0; j < n; j++)
                                {
                                    Unsafe.Add(ref block, j * TileColumns + i) = Unsafe.Add(ref run, n - 1 - j);
                                }
                            }
                            else
                            {
                                for (var j = 0; j < n; j++)
                                {
                                    Unsafe.Add(ref block, j * TileColumns + i) = Unsafe.Add(ref run, j);
                                }
                            }
                        }

                        for (var j = 0; j < n; j++)
                        {
                            PixelCopy.Copy(
                                MemoryMarshal.AsBytes(scratch.Slice(j * TileColumns, m)),
                                dst.GetRow(y0 + j).Slice(x0 * Unsafe.SizeOf<T>(), m * Unsafe.SizeOf<T>()),
                                stream);
                        }
                    }
                }

                PixelCopy.StreamFence();
            });
        }

        /// <summary>
        /// Four source runs into column <paramref name="i"/> .. <paramref name="i"/> + 3 of the
        /// scratch tile, four by four with a register transpose; the last n mod 4 rows one by one.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Gather4x4(ref uint block, ReadOnlySpan<uint> r0, ReadOnlySpan<uint> r1, ReadOnlySpan<uint> r2, ReadOnlySpan<uint> r3, int i, bool reverse)
        {
            var n = r0.Length;
            ref var a = ref MemoryMarshal.GetReference(r0);
            ref var b = ref MemoryMarshal.GetReference(r1);
            ref var c = ref MemoryMarshal.GetReference(r2);
            ref var d = ref MemoryMarshal.GetReference(r3);
            var j = 0;
            for (; j + 4 <= n; j += 4)
            {
                // Output rows j .. j + 3 read source columns j .. j + 3, or mirrored from the end.
                var at = (nuint)(reverse ? n - 4 - j : j);
                var va = Vector128.LoadUnsafe(ref a, at);
                var vb = Vector128.LoadUnsafe(ref b, at);
                var vc = Vector128.LoadUnsafe(ref c, at);
                var vd = Vector128.LoadUnsafe(ref d, at);
                if (reverse)
                {
                    va = Vector128.Shuffle(va, Vector128.Create(3u, 2, 1, 0));
                    vb = Vector128.Shuffle(vb, Vector128.Create(3u, 2, 1, 0));
                    vc = Vector128.Shuffle(vc, Vector128.Create(3u, 2, 1, 0));
                    vd = Vector128.Shuffle(vd, Vector128.Create(3u, 2, 1, 0));
                }

                var ab0 = Sse2.UnpackLow(va, vb).AsUInt64();
                var ab1 = Sse2.UnpackHigh(va, vb).AsUInt64();
                var cd0 = Sse2.UnpackLow(vc, vd).AsUInt64();
                var cd1 = Sse2.UnpackHigh(vc, vd).AsUInt64();
                Sse2.UnpackLow(ab0, cd0).AsUInt32().StoreUnsafe(ref block, (nuint)(j * TileColumns + i));
                Sse2.UnpackHigh(ab0, cd0).AsUInt32().StoreUnsafe(ref block, (nuint)((j + 1) * TileColumns + i));
                Sse2.UnpackLow(ab1, cd1).AsUInt32().StoreUnsafe(ref block, (nuint)((j + 2) * TileColumns + i));
                Sse2.UnpackHigh(ab1, cd1).AsUInt32().StoreUnsafe(ref block, (nuint)((j + 3) * TileColumns + i));
            }

            for (; j < n; j++)
            {
                var k = reverse ? n - 1 - j : j;
                ref var target = ref Unsafe.Add(ref block, j * TileColumns + i);
                target = Unsafe.Add(ref a, k);
                Unsafe.Add(ref target, 1) = Unsafe.Add(ref b, k);
                Unsafe.Add(ref target, 2) = Unsafe.Add(ref c, k);
                Unsafe.Add(ref target, 3) = Unsafe.Add(ref d, k);
            }
        }
    }
}

internal sealed class CropPass(Rectangle rectangle) : Pass
{
    public override PixelBuffer Run(PassContext context, PixelBuffer source, bool mayModify)
    {
        var r = rectangle;
        if (r.X < 0 || r.Y < 0 || r.Width <= 0 || r.Height <= 0 || r.Right > source.Width || r.Bottom > source.Height)
        {
            throw new InvalidOperationException($"The crop rectangle {r} does not lie inside the {source.Width}×{source.Height} image.");
        }

        if (r == new Rectangle(0, 0, source.Width, source.Height))
        {
            return source;
        }

        var destination = context.Allocate(r.Width, r.Height, source.Format);
        var bpp = source.Format.BytesPerPixel;
        var stream = PixelCopy.ShouldStream(destination);

        // A plain copy gains nothing from more bands than threads; fewer means less to schedule.
        var groups = Math.Clamp(context.Configuration.MaxDegreeOfParallelism, 1, r.Height);
        var rowsPerGroup = (r.Height + groups - 1) / groups;
        groups = (r.Height + rowsPerGroup - 1) / rowsPerGroup;
        context.ForBands(groups, (long)r.Width * bpp * rowsPerGroup, (from, to) =>
        {
            var end = Math.Min(r.Height, to * rowsPerGroup);
            for (var y = from * rowsPerGroup; y < end; y++)
            {
                PixelCopy.Copy(source.GetRow(r.Y + y).Slice(r.X * bpp, r.Width * bpp), destination.GetRow(y), stream);
            }

            PixelCopy.StreamFence();
        });
        return destination;
    }
}

internal sealed class PadPass(Size size, RgbaF color, Anchor anchor) : Pass
{
    public override PixelBuffer Run(PassContext context, PixelBuffer source, bool mayModify)
    {
        if (size.Width == source.Width && size.Height == source.Height)
        {
            return source;
        }

        var (ox, oy) = Placement(anchor, source.Width, source.Height, size.Width, size.Height);
        var destination = context.Allocate(size.Width, size.Height, source.Format);
        var bpp = source.Format.BytesPerPixel;
        var fill = PixelCopy.FillRow(source.Format, color, size.Width);

        // The part of the canvas the picture covers, and the part of the picture that shows.
        var left = Math.Max(0, ox);
        var right = Math.Min(size.Width, ox + source.Width);
        var top = Math.Max(0, oy);
        var bottom = Math.Min(size.Height, oy + source.Height);
        context.ForBands(size.Height, destination.RowBytes, (from, to) =>
        {
            for (var y = from; y < to; y++)
            {
                var row = destination.GetRow(y);
                if (y < top || y >= bottom || left >= right)
                {
                    fill.CopyTo(row);
                    continue;
                }

                fill.AsSpan(0, left * bpp).CopyTo(row);
                fill.AsSpan(right * bpp).CopyTo(row[(right * bpp)..]);
                source.GetRow(y - oy).Slice((left - ox) * bpp, (right - left) * bpp).CopyTo(row[(left * bpp)..]);
            }
        });
        return destination;
    }

    /// <summary>Where the top-left corner of a picture goes on a canvas, by anchor. May be negative.</summary>
    internal static (int X, int Y) Placement(Anchor anchor, int width, int height, int canvasWidth, int canvasHeight)
    {
        var dx = canvasWidth - width;
        var dy = canvasHeight - height;
        var x = anchor switch
        {
            Anchor.Left or Anchor.TopLeft or Anchor.BottomLeft => 0,
            Anchor.Right or Anchor.TopRight or Anchor.BottomRight => dx,
            _ => dx / 2,
        };
        var y = anchor switch
        {
            Anchor.Top or Anchor.TopLeft or Anchor.TopRight => 0,
            Anchor.Bottom or Anchor.BottomLeft or Anchor.BottomRight => dy,
            _ => dy / 2,
        };
        return (x, y);
    }
}

/// <summary>An operation written once for every pixel size, run with the right one.</summary>
internal interface IPixelAction
{
    void Run<T>()
        where T : unmanaged;
}

/// <summary>Whole-pixel copies with a type as wide as the pixel.</summary>
internal static class PixelCopy
{
    public static void Dispatch<TAction>(int bytesPerPixel, TAction action)
        where TAction : struct, IPixelAction
    {
        switch (bytesPerPixel)
        {
            case 1: action.Run<byte>(); break;
            case 2: action.Run<ushort>(); break;
            case 3: action.Run<Pixel3>(); break;
            case 4: action.Run<uint>(); break;
            case 6: action.Run<Pixel6>(); break;
            case 8: action.Run<ulong>(); break;
            case 12: action.Run<Pixel12>(); break;
            case 16: action.Run<Pixel16>(); break;
            default: throw new NotSupportedException($"{bytesPerPixel} bytes per pixel.");
        }
    }

    /// <summary>
    /// Copy; when <paramref name="stream"/> is set, whole cache lines go out with streaming
    /// stores, which skip reading the line first, and the partial lines at either end are copied
    /// normally. Call <see cref="StreamFence"/> before another thread reads the destination.
    /// </summary>
    public static unsafe void Copy(ReadOnlySpan<byte> source, Span<byte> destination, bool stream)
    {
        if (!stream || source.Length < 128)
        {
            source.CopyTo(destination);
            return;
        }

        fixed (byte* s = source)
        fixed (byte* d = destination)
        {
            var length = source.Length;
            var head = (int)((64 - ((nuint)d & 63)) & 63);
            var lines = (length - head) & ~63;
            new ReadOnlySpan<byte>(s, head).CopyTo(new Span<byte>(d, head));
            for (var i = head; i < head + lines; i += 64)
            {
                Sse2.StoreAlignedNonTemporal(d + i, Sse2.LoadVector128(s + i));
                Sse2.StoreAlignedNonTemporal(d + i + 16, Sse2.LoadVector128(s + i + 16));
                Sse2.StoreAlignedNonTemporal(d + i + 32, Sse2.LoadVector128(s + i + 32));
                Sse2.StoreAlignedNonTemporal(d + i + 48, Sse2.LoadVector128(s + i + 48));
            }

            var done = head + lines;
            new ReadOnlySpan<byte>(s + done, length - done).CopyTo(new Span<byte>(d + done, length - done));
        }
    }

    /// <summary>
    /// Whether writes to <paramref name="destination"/> should bypass the cache: when it is larger
    /// than the last-level cache of a typical desktop processor it would not stay there anyway,
    /// and streaming saves reading every line before it is overwritten. A smaller result is
    /// better left in cache for whatever reads it next.
    /// </summary>
    public static bool ShouldStream(PixelBuffer destination) =>
        Sse2.IsSupported && (long)destination.RowBytes * destination.Height >= StreamingThreshold;

    private const long StreamingThreshold = 24L << 20;

    /// <summary>Order streaming stores before whatever follows.</summary>
    public static void StreamFence()
    {
        if (Sse.IsSupported)
        {
            Sse.StoreFence();
        }
    }

    /// <summary>One pixel of <paramref name="format"/> holding <paramref name="color"/> (straight float RGBA).</summary>
    public static byte[] Pixel(PixelFormat format, RgbaF color)
    {
        var pixel = new byte[format.BytesPerPixel];
        Span<float> rgba = [color.R, color.G, color.B, color.A];
        PixelConverter.Convert(ExchangeFormat.RgbaF32, MemoryMarshal.AsBytes(rgba), format, pixel, 1);
        return pixel;
    }

    /// <summary>A row of <paramref name="width"/> pixels of one colour.</summary>
    public static byte[] FillRow(PixelFormat format, RgbaF color, int width)
    {
        var pixel = Pixel(format, color);
        var row = new byte[width * pixel.Length];
        for (var i = 0; i < row.Length; i += pixel.Length)
        {
            pixel.CopyTo(row, i);
        }

        return row;
    }
}

#pragma warning disable CS0169 // The fields give the structs their size; they are copied, never read by name.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct Pixel3
{
    private ushort _a;
    private byte _b;
}

[StructLayout(LayoutKind.Sequential, Pack = 2)]
internal struct Pixel6
{
    private uint _a;
    private ushort _b;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct Pixel12
{
    private ulong _a;
    private uint _b;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct Pixel16
{
    private ulong _a;
    private ulong _b;
}
#pragma warning restore CS0169
