using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Indiko.Imaging.ColorSpaces;

/// <summary>
/// Where a colour type meets the colorimetric machinery: either encoded RGB of a working space, or a
/// linear transform of XYZ relative to a white.
/// </summary>
internal readonly struct Hub
{
    private Hub(RgbWorkingSpace? space, Matrix3x3 toXyz, Matrix3x3 fromXyz, CieXyz white)
    {
        Space = space;
        ToXyz = toXyz;
        FromXyz = fromXyz;
        White = white;
    }

    /// <summary>The working space when the hub is encoded RGB.</summary>
    public RgbWorkingSpace? Space { get; }

    /// <summary>The hub's linear values to XYZ relative to <see cref="White"/>.</summary>
    public Matrix3x3 ToXyz { get; }

    /// <summary>XYZ relative to <see cref="White"/> to the hub's linear values.</summary>
    public Matrix3x3 FromXyz { get; }

    /// <summary>The white the hub's values are relative to.</summary>
    public CieXyz White { get; }

    public static Hub Rgb(RgbWorkingSpace space) => new(space, space.RgbToXyz, space.XyzToRgb, space.WhitePoint);

    public static Hub Xyz(CieXyz white) => new(null, Matrix3x3.Identity, Matrix3x3.Identity, white);

    /// <summary>XYZ divided by the white, as the L*a*b* formulas use it.</summary>
    public static Hub Normalized(CieXyz white) => new(
        null,
        Matrix3x3.Diagonal(white.X, white.Y, white.Z),
        Matrix3x3.Diagonal(1.0 / white.X, 1.0 / white.Y, 1.0 / white.Z),
        white);

    public static Hub Cones(CieXyz white, ChromaticAdaptation adaptation) =>
        new(null, adaptation.InverseConeMatrix, adaptation.ConeMatrix, white);
}

/// <summary>What happens between decoding one type and encoding another: expand, one matrix, compress.</summary>
internal readonly struct Route
{
    public Companding? Expand { get; init; }

    public Companding? Compress { get; init; }

    public bool HasMatrix { get; init; }

    public float M11 { get; init; }

    public float M12 { get; init; }

    public float M13 { get; init; }

    public float M21 { get; init; }

    public float M22 { get; init; }

    public float M23 { get; init; }

    public float M31 { get; init; }

    public float M32 { get; init; }

    public float M33 { get; init; }

    public static Route Build(in Hub source, in Hub target, ChromaticAdaptation adaptation)
    {
        if (source.Space is not null && ReferenceEquals(source.Space, target.Space))
        {
            return default;
        }

        var m = target.FromXyz * adaptation.GetTransform(source.White, target.White) * source.ToXyz;
        return Build(source.Space?.Companding, m, target.Space?.Companding);
    }

    public static Route Build(Companding? expand, Matrix3x3 m, Companding? compress)
    {
        var identity = m.IsIdentity(1e-9);
        if (identity && expand is not null && ReferenceEquals(expand, compress))
        {
            return default;
        }

        return new Route
        {
            Expand = expand,
            Compress = compress,
            HasMatrix = !identity,
            M11 = (float)m.M11, M12 = (float)m.M12, M13 = (float)m.M13,
            M21 = (float)m.M21, M22 = (float)m.M22, M23 = (float)m.M23,
            M31 = (float)m.M31, M32 = (float)m.M32, M33 = (float)m.M33,
        };
    }

    /// <summary>Apply the matrix to planar x, y, z.</summary>
    public void ApplyMatrix(Span<float> x, Span<float> y, Span<float> z)
    {
        ref var px = ref MemoryMarshal.GetReference(x);
        ref var py = ref MemoryMarshal.GetReference(y);
        ref var pz = ref MemoryMarshal.GetReference(z);
        var n = x.Length;
        var i = 0;
        if (Vector.IsHardwareAccelerated && n >= Vector<float>.Count)
        {
            Vector<float> m11 = new(M11), m12 = new(M12), m13 = new(M13);
            Vector<float> m21 = new(M21), m22 = new(M22), m23 = new(M23);
            Vector<float> m31 = new(M31), m32 = new(M32), m33 = new(M33);
            for (; i + Vector<float>.Count <= n; i += Vector<float>.Count)
            {
                var a = Vector.LoadUnsafe(ref px, (nuint)i);
                var b = Vector.LoadUnsafe(ref py, (nuint)i);
                var c = Vector.LoadUnsafe(ref pz, (nuint)i);
                (m11 * a + m12 * b + m13 * c).StoreUnsafe(ref px, (nuint)i);
                (m21 * a + m22 * b + m23 * c).StoreUnsafe(ref py, (nuint)i);
                (m31 * a + m32 * b + m33 * c).StoreUnsafe(ref pz, (nuint)i);
            }
        }

        for (; i < n; i++)
        {
            float a = Unsafe.Add(ref px, i), b = Unsafe.Add(ref py, i), c = Unsafe.Add(ref pz, i);
            Unsafe.Add(ref px, i) = M11 * a + M12 * b + M13 * c;
            Unsafe.Add(ref py, i) = M21 * a + M22 * b + M23 * c;
            Unsafe.Add(ref pz, i) = M31 * a + M32 * b + M33 * c;
        }
    }
}

/// <summary>How one colour type is read into and written from planar floats.</summary>
internal abstract class Codec<T>
{
    /// <summary>Whether values of this type carry their own space or white, so a span may mix them.</summary>
    public virtual bool PerValueHub => false;

    /// <summary>Whether the type reads straight to linear light and writes straight from it (8-bit types use tables).</summary>
    public virtual bool FusesTransfer => false;

    /// <summary>Whether two values share a hub.</summary>
    public virtual bool SameHub(in T a, in T b) => true;

    public abstract Hub SourceHub(in T value, ColorSpaceConverter converter);

    public abstract Hub TargetHub(ColorSpaceConverter converter);

    /// <summary>Read values into planar floats. <paramref name="linear"/> asks a fusing type for linear light.</summary>
    public abstract void Decode(ReadOnlySpan<T> source, Span<float> x, Span<float> y, Span<float> z, in Hub hub, ColorSpaceConverter converter, bool linear);

    /// <summary>Write planar floats. <paramref name="linear"/> says they are linear light and a fusing type must compress them.</summary>
    public abstract void Encode(Span<float> x, Span<float> y, Span<float> z, Span<T> destination, in Hub hub, ColorSpaceConverter converter, bool linear);
}

/// <summary>The conversion loop: runs of values sharing a hub, in chunks, through planar buffers.</summary>
internal static class ConversionEngine
{
    public const int Chunk = 512;

    [SkipLocalsInit]
    public static void Run<TFrom, TTo>(ColorSpaceConverter converter, ReadOnlySpan<TFrom> source, Span<TTo> destination)
    {
        if (destination.Length < source.Length)
        {
            throw new ArgumentException("The destination is shorter than the source.", nameof(destination));
        }

        var from = Codecs<TFrom>.Value ?? throw new NotSupportedException($"{typeof(TFrom).Name} is not a colour type.");
        var to = Codecs<TTo>.Value ?? throw new NotSupportedException($"{typeof(TTo).Name} is not a colour type.");
        var n = source.Length;
        if (n == 0)
        {
            return;
        }

        var size = Math.Min(n, Chunk);
        Span<float> buffer = stackalloc float[size * 3];

        // The route of the previous call is reused when it starts from the same hub: building one
        // multiplies matrices and costs more than converting a single colour.
        Hub sourceHub, targetHub;
        Route route;
        if (converter.LastRoute is RouteEntry<TFrom, TTo> last && from.SameHub(last.Anchor, source[0]))
        {
            (sourceHub, targetHub, route) = (last.SourceHub, last.TargetHub, last.Route);
        }
        else
        {
            targetHub = to.TargetHub(converter);
            sourceHub = from.SourceHub(source[0], converter);
            route = Route.Build(sourceHub, targetHub, converter.Adaptation);
            converter.LastRoute = new RouteEntry<TFrom, TTo>(source[0], sourceHub, targetHub, route);
        }

        var anchor = 0;
        var i = 0;
        while (i < n)
        {
            var end = Math.Min(n, i + Chunk);
            if (from.PerValueHub)
            {
                var j = i + 1;
                while (j < end && from.SameHub(source[i], source[j]))
                {
                    j++;
                }

                end = j;
            }

            if (from.PerValueHub && !from.SameHub(source[anchor], source[i]))
            {
                sourceHub = from.SourceHub(source[i], converter);
                route = Route.Build(sourceHub, targetHub, converter.Adaptation);
                anchor = i;
            }

            var k = end - i;
            var all = buffer[..(k * 3)];
            var x = all[..k];
            var y = all.Slice(k, k);
            var z = all.Slice(2 * k, k);

            var fuseIn = route.Expand is not null && from.FusesTransfer;
            from.Decode(source[i..end], x, y, z, sourceHub, converter, fuseIn);
            if (route.Expand is not null && !fuseIn)
            {
                route.Expand.Expand(all);
            }

            if (route.HasMatrix)
            {
                route.ApplyMatrix(x, y, z);
            }

            var fuseOut = route.Compress is not null && to.FusesTransfer;
            if (route.Compress is not null && !fuseOut)
            {
                route.Compress.Compress(all);
            }

            to.Encode(x, y, z, destination[i..end], targetHub, converter, fuseOut);
            i = end;
        }
    }
}

/// <summary>A route remembered with the value it was built for.</summary>
internal sealed class RouteEntry<TFrom, TTo>(TFrom anchor, Hub sourceHub, Hub targetHub, Route route)
{
    public TFrom Anchor { get; } = anchor;

    public Hub SourceHub { get; } = sourceHub;

    public Hub TargetHub { get; } = targetHub;

    public Route Route { get; } = route;
}
