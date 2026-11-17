using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Indiko.Imaging.ColorSpaces;

/// <summary>The family of a <see cref="Companding"/>.</summary>
public enum CompandingKind
{
    /// <summary>The sRGB transfer function of IEC 61966-2-1.</summary>
    Srgb,

    /// <summary>
    /// A power law with a linear segment at the foot, as ITU-R BT.709, BT.2020 and SMPTE 240M define
    /// it: <c>V = α L^γ − (α − 1)</c> above the break, <c>V = slope × L</c> below it.
    /// </summary>
    PowerWithLinearSegment,

    /// <summary>A pure power law, <c>V = L^(1/γ)</c>; γ = 1 is linear.</summary>
    Gamma,

    /// <summary>CIE L* scaled to 0..1, as ECI RGB v2 uses it.</summary>
    LStar,

    /// <summary>The perceptual quantizer of SMPTE ST 2084 / ITU-R BT.2100.</summary>
    PerceptualQuantizer,

    /// <summary>The hybrid log-gamma OETF of ITU-R BT.2100 / ARIB STD-B67.</summary>
    HybridLogGamma,
}

/// <summary>
/// A transfer function between linear values and the companded (encoded) values an RGB working space
/// stores. Negative values are mirrored, <c>f(−v) = −f(v)</c>, so out-of-gamut colours survive.
/// </summary>
/// <remarks>
/// The single-value methods compute in double precision. The span methods compute the same functions
/// in double precision with SIMD where the hardware has it, and agree with the single-value methods to
/// float precision.
/// </remarks>
public abstract class Companding
{
    private float[]? _byteToLinear;
    private ByteEncoding? _byteEncoding;

    private protected Companding(string name, CompandingKind kind)
    {
        Name = name;
        Kind = kind;
    }

    /// <summary>IEC 61966-2-1 sRGB: linear below 0.04045 (encoded), exponent 2.4 above.</summary>
    public static Companding Srgb { get; } = new SrgbCompanding();

    /// <summary>ITU-R BT.709: α = 1.099, β = 0.018, γ = 0.45, slope 4.5.</summary>
    public static Companding Rec709 { get; } = new SegmentedCompanding("Rec709", 1.099, 0.018, 0.45, 4.5);

    /// <summary>ITU-R BT.2020: the BT.709 curve with the exact constants α = 1.09929682680944, β = 0.018053968510807.</summary>
    public static Companding Rec2020 { get; } = new SegmentedCompanding("Rec2020", 1.09929682680944, 0.018053968510807, 0.45, 4.5);

    /// <summary>SMPTE 240M: α = 1.1115, β = 0.0228, γ = 0.45, slope 4.</summary>
    public static Companding Smpte240M { get; } = new SegmentedCompanding("Smpte240M", 1.1115, 0.0228, 0.45, 4);

    /// <summary>The identity: linear storage.</summary>
    public static Companding Linear { get; } = new GammaCompanding(1);

    /// <summary>
    /// CIE L* scaled to 0..1: <c>V = L*(Y) / 100</c> with the CIE constants ε = 216/24389 and
    /// κ = 24389/27.
    /// </summary>
    public static Companding LStar { get; } = new LStarCompanding();

    /// <summary>
    /// The SMPTE ST 2084 perceptual quantizer (ITU-R BT.2100 PQ). Linear 1 is 10 000 cd/m²: the
    /// expanded value is the EOTF output divided by 10 000.
    /// </summary>
    public static Companding PerceptualQuantizer { get; } = new PqCompanding();

    /// <summary>
    /// The ITU-R BT.2100 hybrid log-gamma OETF and its inverse, on normalised scene light 0..1
    /// (no OOTF is applied).
    /// </summary>
    public static Companding HybridLogGamma { get; } = new HlgCompanding();

    /// <summary>What the transfer function is.</summary>
    public string Name { get; }

    /// <summary>The family.</summary>
    public CompandingKind Kind { get; }

    /// <summary>A pure power law with exponent <paramref name="gamma"/>: <c>linear = encoded^γ</c>.</summary>
    /// <param name="gamma">The exponent, for example 2.2; must be positive.</param>
    public static Companding Gamma(double gamma)
    {
        if (!(gamma > 0) || !double.IsFinite(gamma))
        {
            throw new ArgumentOutOfRangeException(nameof(gamma));
        }

        return gamma == 1 ? Linear : new GammaCompanding(gamma);
    }

    /// <summary>Encoded value to linear.</summary>
    public double Expand(double encoded) => encoded < 0 ? -ExpandCore(-encoded) : ExpandCore(encoded);

    /// <summary>Linear value to encoded.</summary>
    public double Compress(double linear) => linear < 0 ? -CompressCore(-linear) : CompressCore(linear);

    /// <summary>Encoded values to linear, in place.</summary>
    public abstract void Expand(Span<float> values);

    /// <summary>Linear values to encoded, in place.</summary>
    public abstract void Compress(Span<float> values);

    /// <inheritdoc/>
    public override string ToString() => Name;

    private protected abstract double ExpandCore(double v);

    private protected abstract double CompressCore(double v);

    /// <summary>The linear value of each 8-bit code.</summary>
    internal float[] ByteToLinear => _byteToLinear ??= BuildByteToLinear();

    /// <summary>
    /// The 8-bit code nearest the companded value of <paramref name="linear"/>: exactly
    /// <c>round(clamp(Compress(v)) × 255)</c>, by the decision thresholds in linear light. The first
    /// candidate code comes from a table indexed by the float's exponent and top ten mantissa bits;
    /// those buckets are narrower than the gaps between thresholds, so one comparison almost always
    /// settles it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static byte LinearToByte(float linear, float[] thresholds, byte[] bucketStart)
    {
        if (!(linear > 0))
        {
            return 0;
        }

        if (linear >= 1)
        {
            return 255;
        }

        var index = (int)(BitConverter.SingleToUInt32Bits(linear) >> BucketShift) - BucketBase;
        int k = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(bucketStart), index < 0 ? 0 : index);
        ref var t = ref MemoryMarshal.GetArrayDataReference(thresholds);
        k += linear >= Unsafe.Add(ref t, k) ? 1 : 0;
        while (linear >= Unsafe.Add(ref t, k))
        {
            k++;
        }

        return (byte)k;
    }

    /// <summary><see cref="LinearToByte"/> for many values, eight at a time with AVX2 gathers where available.</summary>
    internal static unsafe void LinearToBytes(ReadOnlySpan<float> linear, Span<byte> codes, ByteEncoding encoding)
    {
        var thresholds = encoding.Thresholds;
        var bucketStart = encoding.BucketStart;
        var n = linear.Length;
        var i = 0;
        if (Avx2.IsSupported && encoding.SingleStep && n >= 32)
        {
            fixed (float* t = thresholds)
            fixed (byte* starts = bucketStart)
            fixed (float* source = linear)
            fixed (byte* target = codes)
            {
                for (; i + 32 <= n; i += 32)
                {
                    var c0 = Codes(Vector256.Load(source + i), t, starts);
                    var c1 = Codes(Vector256.Load(source + i + 8), t, starts);
                    var c2 = Codes(Vector256.Load(source + i + 16), t, starts);
                    var c3 = Codes(Vector256.Load(source + i + 24), t, starts);
                    Vector256.Narrow(Vector256.Narrow(c0, c1), Vector256.Narrow(c2, c3)).AsByte().Store(target + i);
                }
            }
        }

        for (; i < n; i++)
        {
            codes[i] = LinearToByte(linear[i], thresholds, bucketStart);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe Vector256<int> Codes(Vector256<float> v, float* thresholds, byte* starts)
    {
        var index = Vector256.ShiftRightLogical(v.AsInt32(), BucketShift) - Vector256.Create(BucketBase);
        index = Avx2.Min(Avx2.Max(index, Vector256<int>.Zero), Vector256.Create(BucketCount - 1));
        var k = Avx2.GatherVector256((int*)starts, index, 1) & Vector256.Create(0xFF);
        k -= Vector256.GreaterThanOrEqual(v, Avx2.GatherVector256(thresholds, k, 4)).AsInt32();

        // Not above zero (NaN included) is code 0; one and above is 255.
        k = Vector256.ConditionalSelect(Vector256.GreaterThan(v, Vector256<float>.Zero).AsInt32(), k, Vector256<int>.Zero);
        return Vector256.ConditionalSelect(Vector256.GreaterThanOrEqual(v, Vector256<float>.One).AsInt32(), Vector256.Create(255), k);
    }

    // Buckets: exponent and the top ten mantissa bits of floats from 2^-32 up to 1.
    private const int BucketShift = 13;
    private const int BucketBase = (127 - 32) << 10;
    private const int BucketCount = 32 << 10;

    /// <summary>The tables of <see cref="LinearToByte"/>.</summary>
    internal ByteEncoding ByteTables => _byteEncoding ??= BuildByteEncoding();

    private ByteEncoding BuildByteEncoding()
    {
        // Threshold k separates code k from code k + 1; the last is infinite so searches stop there.
        var thresholds = new float[256];
        for (var k = 0; k < 255; k++)
        {
            thresholds[k] = (float)ExpandCore((k + 0.5) / 255);
        }

        thresholds[255] = float.PositiveInfinity;
        // Four spare bytes so a 32-bit gather at the last bucket stays inside the array.
        var start = new byte[BucketCount + 4];
        var code = 0;
        var singleStep = true;
        for (var b = 1; b < BucketCount; b++)
        {
            var lower = BitConverter.UInt32BitsToSingle((uint)(b + BucketBase) << BucketShift);
            var first = code;
            while (lower >= thresholds[code])
            {
                code++;
            }

            start[b] = (byte)code;

            // Bucket b - 1 held the thresholds first .. code - 1.
            singleStep &= code - (b == 1 ? 0 : first) <= 1;
        }

        singleStep &= 255 - code <= 1;
        return new ByteEncoding(thresholds, start, singleStep);
    }

    private float[] BuildByteToLinear()
    {
        var table = new float[256];
        for (var i = 0; i < 256; i++)
        {
            table[i] = (float)ExpandCore(i / 255.0);
        }

        return table;
    }

    // ------------------------------------------------------------------ vector machinery

    /// <summary>A curve on non-negative values, scalar and SIMD.</summary>
    private protected interface ICurve
    {
        double Scalar(double v);

        Vector256<double> Vector(Vector256<double> v);
    }

    /// <summary>Apply a curve to every value, mirrored for negatives.</summary>
    private protected static void Apply<TCurve>(Span<float> values, TCurve curve)
        where TCurve : struct, ICurve
    {
        ref var p = ref MemoryMarshal.GetReference(values);
        var n = values.Length;
        var i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            for (; i + 8 <= n; i += 8)
            {
                Apply8(ref Unsafe.Add(ref p, i), curve);
            }

            if (i < n)
            {
                // The tail through the same SIMD code, so a single value converts exactly as in bulk.
                Span<float> tail = [1, 1, 1, 1, 1, 1, 1, 1];
                values[i..].CopyTo(tail);
                Apply8(ref MemoryMarshal.GetReference(tail), curve);
                tail[..(n - i)].CopyTo(values[i..]);
                return;
            }
        }

        for (; i < n; i++)
        {
            double v = Unsafe.Add(ref p, i);
            Unsafe.Add(ref p, i) = (float)(v < 0 ? -curve.Scalar(-v) : curve.Scalar(v));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Apply8<TCurve>(ref float p, TCurve curve)
        where TCurve : struct, ICurve
    {
        var signMask = Vector256.Create(-0.0);
        var (lo, hi) = Vector256.Widen(Vector256.LoadUnsafe(ref p));
        lo = Vector256.ConditionalSelect(signMask, lo, curve.Vector(Vector256.Abs(lo)));
        hi = Vector256.ConditionalSelect(signMask, hi, curve.Vector(Vector256.Abs(hi)));
        Vector256.Narrow(lo, hi).StoreUnsafe(ref p);
    }

    /// <summary><c>x^y</c> for <c>x ≥ 0</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private protected static Vector256<double> Pow(Vector256<double> x, double y)
    {
        var r = Vector256.Exp(Vector256.Log(x) * y);
        return Vector256.ConditionalSelect(Vector256.GreaterThan(x, Vector256<double>.Zero), r, Vector256<double>.Zero);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private protected static Vector256<double> Select(Vector256<double> condition, Vector256<double> whenTrue, Vector256<double> whenFalse) =>
        Vector256.ConditionalSelect(condition, whenTrue, whenFalse);
}

/// <summary>The decision thresholds, in linear light, between consecutive 8-bit codes.</summary>
internal sealed class ByteEncoding(float[] thresholds, byte[] bucketStart, bool singleStep)
{
    public float[] Thresholds { get; } = thresholds;

    public byte[] BucketStart { get; } = bucketStart;

    /// <summary>Whether no bucket holds more than one threshold, so one comparison always settles a code.</summary>
    public bool SingleStep { get; } = singleStep;
}

/// <summary>IEC 61966-2-1.</summary>
internal sealed class SrgbCompanding : Companding
{
    public SrgbCompanding()
        : base("sRGB", CompandingKind.Srgb)
    {
    }

    public override void Expand(Span<float> values) => Apply(values, default(ExpandCurve));

    public override void Compress(Span<float> values) => Apply(values, default(CompressCurve));

    private protected override double ExpandCore(double v) => default(ExpandCurve).Scalar(v);

    private protected override double CompressCore(double v) => default(CompressCurve).Scalar(v);

    private readonly struct ExpandCurve : ICurve
    {
        public double Scalar(double v) => v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);

        public Vector256<double> Vector(Vector256<double> v) =>
            Select(Vector256.LessThanOrEqual(v, Vector256.Create(0.04045)), v * (1 / 12.92), Pow((v + Vector256.Create(0.055)) * (1 / 1.055), 2.4));
    }

    private readonly struct CompressCurve : ICurve
    {
        public double Scalar(double v) => v <= 0.0031308 ? v * 12.92 : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055;

        public Vector256<double> Vector(Vector256<double> v) =>
            Select(Vector256.LessThanOrEqual(v, Vector256.Create(0.0031308)), v * 12.92, Pow(v, 1 / 2.4) * 1.055 - Vector256.Create(0.055));
    }
}

/// <summary>A power law with a linear foot: BT.709, BT.2020, SMPTE 240M.</summary>
internal sealed class SegmentedCompanding : Companding
{
    public SegmentedCompanding(string name, double alpha, double beta, double gamma, double slope)
        : base(name, CompandingKind.PowerWithLinearSegment)
    {
        Alpha = alpha;
        Beta = beta;
        Exponent = gamma;
        Slope = slope;
    }

    public double Alpha { get; }

    public double Beta { get; }

    public double Exponent { get; }

    public double Slope { get; }

    private ExpandCurve ExpandOne => new(Alpha, Beta * Slope, 1 / Exponent, Slope);

    private CompressCurve CompressOne => new(Alpha, Beta, Exponent, Slope);

    public override void Expand(Span<float> values) => Apply(values, ExpandOne);

    public override void Compress(Span<float> values) => Apply(values, CompressOne);

    private protected override double ExpandCore(double v) => ExpandOne.Scalar(v);

    private protected override double CompressCore(double v) => CompressOne.Scalar(v);

    private readonly struct ExpandCurve(double alpha, double knee, double exponent, double slope) : ICurve
    {
        public double Scalar(double v) => v < knee ? v / slope : Math.Pow((v + alpha - 1) / alpha, exponent);

        public Vector256<double> Vector(Vector256<double> v) =>
            Select(Vector256.LessThan(v, Vector256.Create(knee)), v * (1 / slope), Pow((v + Vector256.Create(alpha - 1)) * (1 / alpha), exponent));
    }

    private readonly struct CompressCurve(double alpha, double beta, double exponent, double slope) : ICurve
    {
        public double Scalar(double v) => v < beta ? v * slope : alpha * Math.Pow(v, exponent) - (alpha - 1);

        public Vector256<double> Vector(Vector256<double> v) =>
            Select(Vector256.LessThan(v, Vector256.Create(beta)), v * slope, Pow(v, exponent) * alpha - Vector256.Create(alpha - 1));
    }
}

/// <summary>A pure power law.</summary>
internal sealed class GammaCompanding : Companding
{
    public GammaCompanding(double gamma)
        : base(gamma == 1 ? "Linear" : FormattableString.Invariant($"Gamma({gamma})"), CompandingKind.Gamma)
    {
        Exponent = gamma;
    }

    /// <summary>The exponent from encoded to linear.</summary>
    public double Exponent { get; }

    public override void Expand(Span<float> values)
    {
        if (Exponent != 1)
        {
            Apply(values, new PowerCurve(Exponent));
        }
    }

    public override void Compress(Span<float> values)
    {
        if (Exponent != 1)
        {
            Apply(values, new PowerCurve(1 / Exponent));
        }
    }

    private protected override double ExpandCore(double v) => Exponent == 1 ? v : Math.Pow(v, Exponent);

    private protected override double CompressCore(double v) => Exponent == 1 ? v : Math.Pow(v, 1 / Exponent);

    private readonly struct PowerCurve(double exponent) : ICurve
    {
        public double Scalar(double v) => Math.Pow(v, exponent);

        public Vector256<double> Vector(Vector256<double> v) => Pow(v, exponent);
    }
}

/// <summary>CIE L* / 100.</summary>
internal sealed class LStarCompanding : Companding
{
    private const double Epsilon = 216.0 / 24389.0;
    private const double Kappa = 24389.0 / 27.0;

    public LStarCompanding()
        : base("LStar", CompandingKind.LStar)
    {
    }

    public override void Expand(Span<float> values) => Apply(values, default(ExpandCurve));

    public override void Compress(Span<float> values) => Apply(values, default(CompressCurve));

    private protected override double ExpandCore(double v) => default(ExpandCurve).Scalar(v);

    private protected override double CompressCore(double v) => default(CompressCurve).Scalar(v);

    private readonly struct ExpandCurve : ICurve
    {
        public double Scalar(double v) => v <= 0.08 ? v * (100 / Kappa) : Cube((v + 0.16) / 1.16);

        public Vector256<double> Vector(Vector256<double> v)
        {
            var t = (v + Vector256.Create(0.16)) * (1 / 1.16);
            return Select(Vector256.LessThanOrEqual(v, Vector256.Create(0.08)), v * (100 / Kappa), t * t * t);
        }

        private static double Cube(double t) => t * t * t;
    }

    private readonly struct CompressCurve : ICurve
    {
        public double Scalar(double v) => v <= Epsilon ? v * (Kappa / 100) : 1.16 * Math.Cbrt(v) - 0.16;

        public Vector256<double> Vector(Vector256<double> v) =>
            Select(Vector256.LessThanOrEqual(v, Vector256.Create(Epsilon)), v * (Kappa / 100), Pow(v, 1.0 / 3) * 1.16 - Vector256.Create(0.16));
    }
}

/// <summary>SMPTE ST 2084.</summary>
internal sealed class PqCompanding : Companding
{
    private const double M1 = 2610.0 / 16384;
    private const double M2 = 2523.0 / 4096 * 128;
    private const double C1 = 3424.0 / 4096;
    private const double C2 = 2413.0 / 4096 * 32;
    private const double C3 = 2392.0 / 4096 * 32;

    public PqCompanding()
        : base("PQ", CompandingKind.PerceptualQuantizer)
    {
    }

    public override void Expand(Span<float> values) => Apply(values, default(ExpandCurve));

    public override void Compress(Span<float> values) => Apply(values, default(CompressCurve));

    private protected override double ExpandCore(double v) => default(ExpandCurve).Scalar(v);

    private protected override double CompressCore(double v) => default(CompressCurve).Scalar(v);

    private readonly struct ExpandCurve : ICurve
    {
        public double Scalar(double v)
        {
            var p = Math.Pow(v, 1 / M2);
            return Math.Pow(Math.Max(p - C1, 0) / (C2 - C3 * p), 1 / M1);
        }

        public Vector256<double> Vector(Vector256<double> v)
        {
            var p = Pow(v, 1 / M2);
            var num = Vector256.Max(p - Vector256.Create(C1), Vector256<double>.Zero);
            return Pow(num / (Vector256.Create(C2) - p * C3), 1 / M1);
        }
    }

    private readonly struct CompressCurve : ICurve
    {
        public double Scalar(double v)
        {
            var y = Math.Pow(v, M1);
            return Math.Pow((C1 + C2 * y) / (1 + C3 * y), M2);
        }

        public Vector256<double> Vector(Vector256<double> v)
        {
            var y = Pow(v, M1);
            return Pow((Vector256.Create(C1) + y * C2) / (Vector256<double>.One + y * C3), M2);
        }
    }
}

/// <summary>ITU-R BT.2100 hybrid log-gamma.</summary>
internal sealed class HlgCompanding : Companding
{
    private const double A = 0.17883277;
    private const double B = 1 - 4 * A;
    private static readonly double C = 0.5 - A * Math.Log(4 * A);

    public HlgCompanding()
        : base("HLG", CompandingKind.HybridLogGamma)
    {
    }

    public override void Expand(Span<float> values) => Apply(values, default(ExpandCurve));

    public override void Compress(Span<float> values) => Apply(values, default(CompressCurve));

    private protected override double ExpandCore(double v) => default(ExpandCurve).Scalar(v);

    private protected override double CompressCore(double v) => default(CompressCurve).Scalar(v);

    private readonly struct ExpandCurve : ICurve
    {
        public double Scalar(double v) => v <= 0.5 ? v * v / 3 : (Math.Exp((v - C) / A) + B) / 12;

        public Vector256<double> Vector(Vector256<double> v) =>
            Select(
                Vector256.LessThanOrEqual(v, Vector256.Create(0.5)),
                v * v * (1.0 / 3),
                (Vector256.Exp((v - Vector256.Create(C)) * (1 / A)) + Vector256.Create(B)) * (1.0 / 12));
    }

    private readonly struct CompressCurve : ICurve
    {
        public double Scalar(double v) => v <= 1.0 / 12 ? Math.Sqrt(3 * v) : A * Math.Log(12 * v - B) + C;

        public Vector256<double> Vector(Vector256<double> v)
        {
            // Keep the logarithm's argument positive in the lanes the square root serves.
            var log = Vector256.Log(Vector256.Max(v * 12 - Vector256.Create(B), Vector256.Create(1e-300)));
            return Select(Vector256.LessThanOrEqual(v, Vector256.Create(1.0 / 12)), Vector256.Sqrt(v * 3), log * A + Vector256.Create(C));
        }
    }
}
