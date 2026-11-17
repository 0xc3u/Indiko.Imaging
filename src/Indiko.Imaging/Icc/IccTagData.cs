using System.Text;

namespace Indiko.Imaging.Icc;

/// <summary>
/// The content of a tag: one of the tag types of ICC.1 clause 10, or the raw bytes of a type this
/// library does not interpret.
/// </summary>
/// <remarks>
/// Tag data objects are immutable by convention: the collections they expose must not be changed.
/// To change a profile, build a new object and set it with <see cref="IccProfile.SetTag"/>. Objects
/// read from a profile remember the bytes they were read from and write those bytes back
/// unchanged, so a profile re-serialised after an unrelated change keeps every other tag byte for byte.
/// </remarks>
public abstract class IccTagData
{
    private protected IccTagData()
    {
    }

    /// <summary>The type signature, the first four bytes of the encoded tag.</summary>
    public abstract IccSignature TypeSignature { get; }

    /// <summary>The bytes this object was read from, written back as they are; null for new objects.</summary>
    internal byte[]? Original { get; set; }

    /// <summary>The encoded tag, including the type signature and reserved bytes.</summary>
    public byte[] ToBytes()
    {
        var writer = new IccWriter();
        Write(writer);
        return writer.ToArray();
    }

    internal void Write(IccWriter writer)
    {
        if (Original is not null)
        {
            writer.Bytes(Original);
            return;
        }

        writer.TypeHeader(TypeSignature);
        WriteBody(writer);
    }

    /// <summary>Everything after the type signature and the reserved bytes.</summary>
    internal abstract void WriteBody(IccWriter writer);

    private protected static string AsciiZ(ReadOnlySpan<byte> bytes)
    {
        var end = bytes.IndexOf((byte)0);
        return Encoding.Latin1.GetString(end < 0 ? bytes : bytes[..end]);
    }

    private protected static void FixedAscii(IccWriter writer, string text, int length)
    {
        Span<byte> field = stackalloc byte[length];
        field.Clear();
        var count = Math.Min(text.Length, length - 1);
        for (var i = 0; i < count; i++)
        {
            field[i] = (byte)(text[i] > 0xFF ? '?' : text[i]);
        }

        writer.Bytes(field);
    }
}

/// <summary>A tag type this library does not interpret, kept as the bytes it was read from.</summary>
public sealed class IccUnknownTag : IccTagData
{
    private readonly byte[] _data;

    /// <summary>A tag from its complete encoding (type signature first).</summary>
    /// <exception cref="ArgumentException">Fewer than eight bytes.</exception>
    public IccUnknownTag(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8)
        {
            throw new ArgumentException("A tag has at least eight bytes.", nameof(data));
        }

        _data = data.ToArray();
        TypeSignature = new IccSignature(System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data));
    }

    /// <inheritdoc/>
    public override IccSignature TypeSignature { get; }

    /// <summary>The complete encoding.</summary>
    public ReadOnlySpan<byte> Data => _data;

    internal override void WriteBody(IccWriter writer) => writer.Bytes(_data.AsSpan(8));
}

// ---------------- curves ----------------

/// <summary>A one-dimensional curve: a <see cref="IccCurveTag"/> or a <see cref="IccParametricCurveTag"/>.</summary>
public abstract class IccCurveData : IccTagData
{
    private protected IccCurveData()
    {
    }

    /// <summary>Whether the curve maps every input to itself.</summary>
    public abstract bool IsIdentity { get; }

    /// <summary>The curve at <paramref name="x"/>, which is clamped to 0..1.</summary>
    public abstract double Evaluate(double x);

    /// <summary>The input giving <paramref name="y"/>, for monotonic curves; clamped to 0..1.</summary>
    public virtual double EvaluateInverse(double y)
    {
        // Bisection on a curve rising or falling over 0..1.
        double lo = 0, hi = 1;
        var rising = Evaluate(1) >= Evaluate(0);
        for (var i = 0; i < 40; i++)
        {
            var mid = (lo + hi) * 0.5;
            if (Evaluate(mid) < y == rising)
            {
                lo = mid;
            }
            else
            {
                hi = mid;
            }
        }

        return (lo + hi) * 0.5;
    }
}

/// <summary>'curv' (ICC.1 10.6): identity, a gamma, or a table of 16-bit samples over 0..1.</summary>
public sealed class IccCurveTag : IccCurveData
{
    private readonly ushort[] _entries;
    private readonly bool _ascending;

    /// <summary>A curve from its stored entries: none for identity, one u8Fixed8 gamma, or a table.</summary>
    public IccCurveTag(ReadOnlySpan<ushort> entries)
    {
        _entries = entries.ToArray();
        _ascending = _entries.Length < 2 || _entries[^1] >= _entries[0];
    }

    /// <summary>The identity curve (no entries).</summary>
    public static IccCurveTag Identity { get; } = new([]);

    /// <summary>A pure gamma, stored as one u8Fixed8 number (so rounded to 1/256).</summary>
    public static IccCurveTag FromGamma(double gamma) => new([IccFixed.ToU8Fixed8(gamma)]);

    /// <summary>A table sampled from a function on 0..1.</summary>
    public static IccCurveTag Sample(Func<double, double> function, int count)
    {
        ArgumentNullException.ThrowIfNull(function);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 2);
        var entries = new ushort[count];
        for (var i = 0; i < count; i++)
        {
            entries[i] = (ushort)Math.Clamp(Math.Round(function(i / (double)(count - 1)) * 65535.0), 0, 65535);
        }

        return new IccCurveTag(entries);
    }

    /// <inheritdoc/>
    public override IccSignature TypeSignature => Signature;

    internal static IccSignature Signature { get; } = IccSignature.FromString("curv");

    /// <summary>The stored entries.</summary>
    public IReadOnlyList<ushort> Entries => _entries;

    /// <summary>The gamma of a one-entry curve, or null.</summary>
    public double? Gamma => _entries.Length == 1 ? IccFixed.FromU8Fixed8(_entries[0]) : null;

    /// <inheritdoc/>
    public override bool IsIdentity => _entries.Length == 0 || (_entries.Length == 1 && _entries[0] == 256);

    /// <inheritdoc/>
    public override double Evaluate(double x)
    {
        x = Math.Clamp(x, 0, 1);
        switch (_entries.Length)
        {
            case 0:
                return x;
            case 1:
                return Math.Pow(x, _entries[0] / 256.0);
        }

        var position = x * (_entries.Length - 1);
        var i = Math.Min((int)position, _entries.Length - 2);
        var f = position - i;
        return (_entries[i] + f * (_entries[i + 1] - _entries[i])) / 65535.0;
    }

    /// <inheritdoc/>
    public override double EvaluateInverse(double y)
    {
        switch (_entries.Length)
        {
            case 0:
                return Math.Clamp(y, 0, 1);
            case 1:
                return _entries[0] == 0 ? 0 : Math.Pow(Math.Clamp(y, 0, 1), 256.0 / _entries[0]);
        }

        var v = y * 65535.0;
        var n = _entries.Length;
        int lo = 0, hi = n - 1;

        // The segment [lo, lo + 1] holding v, by bisection over a monotonic table.
        if (_ascending ? v <= _entries[0] : v >= _entries[0])
        {
            return FirstOf(0);
        }

        if (_ascending ? v >= _entries[^1] : v <= _entries[^1])
        {
            return LastOf(n - 1);
        }

        while (hi - lo > 1)
        {
            var mid = (lo + hi) >> 1;
            if (_ascending ? _entries[mid] <= v : _entries[mid] >= v)
            {
                lo = mid;
            }
            else
            {
                hi = mid;
            }
        }

        double a = _entries[lo], b = _entries[lo + 1];
        var f = b == a ? 0 : (v - a) / (b - a);
        return (lo + f) / (n - 1);

        // A flat run at either end: take its inner end, which keeps the inverse continuous.
        double FirstOf(int i)
        {
            while (i + 1 < n && _entries[i + 1] == _entries[0])
            {
                i++;
            }

            return i / (double)(n - 1);
        }

        double LastOf(int i)
        {
            while (i > 0 && _entries[i - 1] == _entries[^1])
            {
                i--;
            }

            return i / (double)(n - 1);
        }
    }

    internal override void WriteBody(IccWriter writer)
    {
        writer.U32((uint)_entries.Length);
        foreach (var e in _entries)
        {
            writer.U16(e);
        }
    }
}

/// <summary>
/// 'para' (ICC.1 10.18): one of five parametric functions. Function type 0 takes (g), 1 takes
/// (g, a, b), 2 takes (g, a, b, c), 3 takes (g, a, b, c, d) and 4 takes (g, a, b, c, d, e, f).
/// </summary>
public sealed class IccParametricCurveTag : IccCurveData
{
    private readonly double[] _p;

    /// <summary>A parametric curve.</summary>
    /// <exception cref="ArgumentException">The function type is not 0–4, or the parameter count does not fit it.</exception>
    public IccParametricCurveTag(int functionType, params double[] parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if (functionType is < 0 or > 4)
        {
            throw new ArgumentException("The function type is 0 to 4.", nameof(functionType));
        }

        if (parameters.Length != ParameterCount(functionType))
        {
            throw new ArgumentException($"Function type {functionType} takes {ParameterCount(functionType)} parameters.", nameof(parameters));
        }

        FunctionType = functionType;
        _p = [.. parameters.Select(IccFixed.RoundS15)];
    }

    /// <summary>The sRGB transfer function (IEC 61966-2-1) as function type 3.</summary>
    public static IccParametricCurveTag Srgb { get; } = new(3, 2.4, 1 / 1.055, 0.055 / 1.055, 1 / 12.92, 0.04045);

    internal static IccSignature Signature { get; } = IccSignature.FromString("para");

    /// <inheritdoc/>
    public override IccSignature TypeSignature => Signature;

    /// <summary>The function type, 0–4.</summary>
    public int FunctionType { get; }

    /// <summary>The parameters, in the order g, a, b, c, d, e, f.</summary>
    public IReadOnlyList<double> Parameters => _p;

    /// <summary>The number of parameters of a function type.</summary>
    public static int ParameterCount(int functionType) => functionType switch
    {
        0 => 1,
        1 => 3,
        2 => 4,
        3 => 5,
        4 => 7,
        _ => 0,
    };

    /// <inheritdoc/>
    public override bool IsIdentity => FunctionType == 0 && _p[0] == 1;

    /// <inheritdoc/>
    public override double Evaluate(double x)
    {
        x = Math.Clamp(x, 0, 1);
        var g = _p[0];
        switch (FunctionType)
        {
            case 0:
                return Math.Pow(x, g);
            case 1:
            {
                var (a, b) = (_p[1], _p[2]);
                return a != 0 && x >= -b / a ? Pow(a * x + b, g) : 0;
            }

            case 2:
            {
                var (a, b, c) = (_p[1], _p[2], _p[3]);
                return a != 0 && x >= -b / a ? Pow(a * x + b, g) + c : c;
            }

            case 3:
            {
                var (a, b, c, d) = (_p[1], _p[2], _p[3], _p[4]);
                return x >= d ? Pow(a * x + b, g) : c * x;
            }

            default:
            {
                var (a, b, c, d, e, f) = (_p[1], _p[2], _p[3], _p[4], _p[5], _p[6]);
                return x >= d ? Pow(a * x + b, g) + e : c * x + f;
            }
        }
    }

    /// <inheritdoc/>
    public override double EvaluateInverse(double y)
    {
        var g = _p[0];
        if (g == 0 || (FunctionType > 0 && _p[1] <= 0))
        {
            return base.EvaluateInverse(y);
        }

        double x;
        switch (FunctionType)
        {
            case 0:
                x = Pow(y, 1 / g);
                break;
            case 1:
                x = y <= 0 ? -_p[2] / _p[1] : (Pow(y, 1 / g) - _p[2]) / _p[1];
                break;
            case 2:
                x = y <= _p[3] ? -_p[2] / _p[1] : (Pow(y - _p[3], 1 / g) - _p[2]) / _p[1];
                break;
            case 3:
            {
                var (a, b, c, d) = (_p[1], _p[2], _p[3], _p[4]);
                var yd = Pow(a * d + b, g);
                if (y >= yd)
                {
                    x = (Pow(y, 1 / g) - b) / a;
                }
                else if (c > 0)
                {
                    x = y / c;
                }
                else
                {
                    return base.EvaluateInverse(y);
                }

                break;
            }

            default:
            {
                var (a, b, c, d, e, f) = (_p[1], _p[2], _p[3], _p[4], _p[5], _p[6]);
                var yd = Pow(a * d + b, g) + e;
                if (y >= yd)
                {
                    x = (Pow(y - e, 1 / g) - b) / a;
                }
                else if (c > 0)
                {
                    x = (y - f) / c;
                }
                else
                {
                    return base.EvaluateInverse(y);
                }

                break;
            }
        }

        return Math.Clamp(double.IsFinite(x) ? x : 0, 0, 1);
    }

    private static double Pow(double x, double g) => x <= 0 ? 0 : Math.Pow(x, g);

    internal override void WriteBody(IccWriter writer)
    {
        writer.U16((ushort)FunctionType);
        writer.U16(0);
        foreach (var p in _p)
        {
            writer.S15(p);
        }
    }
}

// ---------------- numbers ----------------

/// <summary>'XYZ ' (ICC.1 10.31): one or more XYZ triples.</summary>
public sealed class IccXyzTag : IccTagData
{
    private readonly IccXyz[] _values;

    /// <summary>A tag with the given triples.</summary>
    public IccXyzTag(params IccXyz[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        _values = [.. values.Select(IccFixed.Round)];
    }

    internal static IccSignature Signature { get; } = IccSignature.FromString("XYZ ");

    /// <inheritdoc/>
    public override IccSignature TypeSignature => Signature;

    /// <summary>The triples.</summary>
    public IReadOnlyList<IccXyz> Values => _values;

    internal override void WriteBody(IccWriter writer)
    {
        foreach (var v in _values)
        {
            writer.Xyz(v);
        }
    }
}

/// <summary>'sf32' (ICC.1 10.22): an array of s15Fixed16 numbers, for example the 'chad' matrix.</summary>
public sealed class IccS15Fixed16ArrayTag : IccTagData
{
    private readonly double[] _values;

    /// <summary>A tag with the given numbers (rounded to 1/65536 on write).</summary>
    public IccS15Fixed16ArrayTag(params double[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        _values = [.. values.Select(IccFixed.RoundS15)];
    }

    internal static IccSignature Signature { get; } = IccSignature.FromString("sf32");

    /// <inheritdoc/>
    public override IccSignature TypeSignature => Signature;

    /// <summary>The numbers.</summary>
    public IReadOnlyList<double> Values => _values;

    internal override void WriteBody(IccWriter writer)
    {
        foreach (var v in _values)
        {
            writer.S15(v);
        }
    }
}

/// <summary>'uf32' (ICC.1 10.25): an array of u16Fixed16 numbers.</summary>
public sealed class IccU16Fixed16ArrayTag : IccTagData
{
    private readonly double[] _values;

    /// <summary>A tag with the given numbers (rounded to 1/65536 on write).</summary>
    public IccU16Fixed16ArrayTag(params double[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        _values = [.. values.Select(IccFixed.RoundU16)];
    }

    internal static IccSignature Signature { get; } = IccSignature.FromString("uf32");

    /// <inheritdoc/>
    public override IccSignature TypeSignature => Signature;

    /// <summary>The numbers.</summary>
    public IReadOnlyList<double> Values => _values;

    internal override void WriteBody(IccWriter writer)
    {
        foreach (var v in _values)
        {
            writer.U32(IccFixed.ToU16Fixed16(v));
        }
    }
}

/// <summary>'ui08', 'ui16', 'ui32' or 'ui64' (ICC.1 10.26–10.29): an array of unsigned integers.</summary>
public sealed class IccUIntArrayTag : IccTagData
{
    private readonly ulong[] _values;

    /// <summary>A tag of unsigned integers of the given width in bits (8, 16, 32 or 64).</summary>
    /// <exception cref="ArgumentException">The width is not 8, 16, 32 or 64, or a value does not fit it.</exception>
    public IccUIntArrayTag(int bits, params ulong[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (bits is not (8 or 16 or 32 or 64))
        {
            throw new ArgumentException("The width is 8, 16, 32 or 64 bits.", nameof(bits));
        }

        var max = bits == 64 ? ulong.MaxValue : (1UL << bits) - 1;
        if (values.Any(v => v > max))
        {
            throw new ArgumentException($"A value does not fit in {bits} bits.", nameof(values));
        }

        Bits = bits;
        _values = (ulong[])values.Clone();
    }

    /// <inheritdoc/>
    public override IccSignature TypeSignature => SignatureFor(Bits);

    internal static IccSignature SignatureFor(int bits) => IccSignature.FromString(bits switch
    {
        8 => "ui08",
        16 => "ui16",
        32 => "ui32",
        _ => "ui64",
    });

    /// <summary>The width of each number in bits.</summary>
    public int Bits { get; }

    /// <summary>The numbers.</summary>
    public IReadOnlyList<ulong> Values => _values;

    internal override void WriteBody(IccWriter writer)
    {
        foreach (var v in _values)
        {
            switch (Bits)
            {
                case 8:
                    writer.U8((byte)v);
                    break;
                case 16:
                    writer.U16((ushort)v);
                    break;
                case 32:
                    writer.U32((uint)v);
                    break;
                default:
                    writer.U64(v);
                    break;
            }
        }
    }
}

// ---------------- text ----------------

/// <summary>'text' (ICC.1 10.24): a null-terminated 7-bit ASCII string.</summary>
public sealed class IccTextTag : IccTagData
{
    /// <summary>A text tag.</summary>
    public IccTextTag(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        Text = text;
    }

    internal static IccSignature Signature { get; } = IccSignature.FromString("text");

    /// <inheritdoc/>
    public override IccSignature TypeSignature => Signature;

    /// <summary>The text.</summary>
    public string Text { get; }

    internal override void WriteBody(IccWriter writer)
    {
        writer.Bytes(Encoding.Latin1.GetBytes(Text));
        writer.U8(0);
    }

    internal static IccTextTag Read(IccSpan s) => new(AsciiZ(s.Bytes[8..]));

    /// <inheritdoc/>
    public override string ToString() => Text;
}

/// <summary>
/// 'desc' (ICC.1:2001-04 6.5.17, version 2 only): an ASCII description, an optional Unicode
/// description and an optional Macintosh ScriptCode description.
/// </summary>
public sealed class IccTextDescriptionTag : IccTagData
{
    private readonly byte[] _scriptCode;

    /// <summary>A description.</summary>
    /// <param name="ascii">The 7-bit ASCII description.</param>
    /// <param name="unicode">The Unicode description, or null for none.</param>
    /// <param name="unicodeLanguage">The Unicode language code.</param>
    /// <param name="scriptCodeCode">The Macintosh script code.</param>
    /// <param name="scriptCode">The ScriptCode description, at most 67 bytes including its terminator; null for none.</param>
    public IccTextDescriptionTag(string ascii, string? unicode = null, uint unicodeLanguage = 0, ushort scriptCodeCode = 0, byte[]? scriptCode = null)
    {
        ArgumentNullException.ThrowIfNull(ascii);
        Ascii = ascii;
        Unicode = unicode;
        UnicodeLanguage = unicodeLanguage;
        ScriptCodeCode = scriptCodeCode;
        _scriptCode = scriptCode is null ? [] : scriptCode.AsSpan(0, Math.Min(scriptCode.Length, 67)).ToArray();
    }

    internal static IccSignature Signature { get; } = IccSignature.FromString("desc");

    /// <inheritdoc/>
    public override IccSignature TypeSignature => Signature;

    /// <summary>The ASCII description.</summary>
    public string Ascii { get; }

    /// <summary>The Unicode description, or null.</summary>
    public string? Unicode { get; }

    /// <summary>The Unicode language code.</summary>
    public uint UnicodeLanguage { get; }

    /// <summary>The Macintosh script code.</summary>
    public ushort ScriptCodeCode { get; }

    /// <summary>The ScriptCode description bytes.</summary>
    public ReadOnlySpan<byte> ScriptCode => _scriptCode;

    internal override void WriteBody(IccWriter writer)
    {
        var ascii = Encoding.Latin1.GetBytes(Ascii);
        writer.U32((uint)ascii.Length + 1);
        writer.Bytes(ascii);
        writer.U8(0);
        writer.U32(UnicodeLanguage);
        if (Unicode is null)
        {
            writer.U32(0);
        }
        else
        {
            writer.U32((uint)Unicode.Length + 1);
            writer.Bytes(Encoding.BigEndianUnicode.GetBytes(Unicode));
            writer.U16(0);
        }

        writer.U16(ScriptCodeCode);
        writer.U8((byte)_scriptCode.Length);
        writer.Bytes(_scriptCode);
        writer.Zeros(67 - _scriptCode.Length);
    }

    internal static IccTextDescriptionTag Read(IccSpan s, bool strict)
    {
        var count = s.U32(8);
        var ascii = IccTagData.AsciiZ(s.Slice(12, count));
        var at = 12L + count;

        // Many profiles in the wild end after the ASCII part; that is damage only in strict mode.
        if (at + 8 > s.Length && !strict)
        {
            return new IccTextDescriptionTag(ascii);
        }

        var language = s.U32(at);
        var unicodeCount = s.U32(at + 4);
        string? unicode = null;
        at += 8;
        if (unicodeCount > 0)
        {
            var bytes = s.Slice(at, unicodeCount * 2L);
            unicode = Encoding.BigEndianUnicode.GetString(bytes).TrimEnd('\0');
            at += unicodeCount * 2L;
        }

        if (at + 3 > s.Length && !strict)
        {
            return new IccTextDescriptionTag(ascii, unicode, language);
        }

        var scriptCodeCode = s.U16(at);
        var scriptCount = Math.Min((int)s.U8(at + 2), 67);
        var script = at + 3 + 67 <= s.Length || strict ? s.Slice(at + 3, scriptCount).ToArray() : [];
        return new IccTextDescriptionTag(ascii, unicode, language, scriptCodeCode, script);
    }

    /// <inheritdoc/>
    public override string ToString() => Ascii;
}

/// <summary>One string of a <see cref="IccMultiLocalizedUnicodeTag"/>.</summary>
/// <param name="Language">ISO 639-1 language code, two letters.</param>
/// <param name="Country">ISO 3166-1 country code, two letters.</param>
/// <param name="Text">The text.</param>
public readonly record struct IccLocalizedString(string Language, string Country, string Text);

/// <summary>'mluc' (ICC.1 10.15): strings in several languages, UTF-16BE.</summary>
public sealed class IccMultiLocalizedUnicodeTag : IccTagData
{
    private readonly IccLocalizedString[] _strings;

    /// <summary>A tag with the given strings.</summary>
    public IccMultiLocalizedUnicodeTag(params IccLocalizedString[] strings)
    {
        ArgumentNullException.ThrowIfNull(strings);
        _strings = (IccLocalizedString[])strings.Clone();
    }

    /// <summary>A tag with one English (US) string.</summary>
    public IccMultiLocalizedUnicodeTag(string text)
        : this(new IccLocalizedString("en", "US", text))
    {
    }

    internal static IccSignature Signature { get; } = IccSignature.FromString("mluc");

    /// <inheritdoc/>
    public override IccSignature TypeSignature => Signature;

    /// <summary>The strings.</summary>
    public IReadOnlyList<IccLocalizedString> Strings => _strings;

    internal override void WriteBody(IccWriter writer)
    {
        writer.U32((uint)_strings.Length);
        writer.U32(12);
        var offset = 16 + 12 * _strings.Length;
        var encoded = _strings.Select(s => Encoding.BigEndianUnicode.GetBytes(s.Text)).ToArray();
        for (var i = 0; i < _strings.Length; i++)
        {
            writer.U16(Code(_strings[i].Language));
            writer.U16(Code(_strings[i].Country));
            writer.U32((uint)encoded[i].Length);
            writer.U32((uint)offset);
            offset += encoded[i].Length;
        }

        foreach (var e in encoded)
        {
            writer.Bytes(e);
        }

        static ushort Code(string code) => (ushort)(((code.Length > 0 ? code[0] & 0xFF : 0) << 8) | (code.Length > 1 ? code[1] & 0xFF : 0));
    }

    internal static IccMultiLocalizedUnicodeTag Read(IccSpan s)
    {
        var count = s.U32(8);
        var size = s.U32(12);
        if (size < 12 || count > (s.Length - 16L) / size)
        {
            throw new InvalidImageContentException("The ICC 'mluc' tag has a bad record table.");
        }

        var strings = new IccLocalizedString[count];
        for (var i = 0; i < count; i++)
        {
            var at = 16 + i * (long)size;
            var language = s.U16(at);
            var country = s.U16(at + 2);
            var length = s.U32(at + 4);
            var offset = s.U32(at + 8);
            var text = Encoding.BigEndianUnicode.GetString(s.Slice(offset, length & ~1u));
            strings[i] = new IccLocalizedString(Code(language), Code(country), text);
        }

        return new IccMultiLocalizedUnicodeTag(strings);

        static string Code(ushort value) => value == 0 ? "" : new string([(char)(value >> 8), (char)(value & 0xFF)]);
    }

    /// <inheritdoc/>
    public override string ToString() => _strings.Length > 0 ? _strings[0].Text : "";
}

// ---------------- small structures ----------------

/// <summary>'dtim' (ICC.1 10.8): a date and time.</summary>
public sealed class IccDateTimeTag(IccDateTime value) : IccTagData
{
    internal static IccSignature Signature { get; } = IccSignature.FromString("dtim");

    /// <inheritdoc/>
    public override IccSignature TypeSignature => Signature;

    /// <summary>The date and time.</summary>
    public IccDateTime Value { get; } = value;

    internal override void WriteBody(IccWriter writer)
    {
        writer.U16(Value.Year);
        writer.U16(Value.Month);
        writer.U16(Value.Day);
        writer.U16(Value.Hour);
        writer.U16(Value.Minute);
        writer.U16(Value.Second);
    }
}

/// <summary>'meas' (ICC.1 10.14): measurement conditions.</summary>
/// <param name="observer">Standard observer: 0 unknown, 1 CIE 1931, 2 CIE 1964.</param>
/// <param name="backing">XYZ of the measurement backing.</param>
/// <param name="geometry">Geometry: 0 unknown, 1 0/45 or 45/0, 2 0/d or d/0.</param>
/// <param name="flare">Flare, 0..1.</param>
/// <param name="illuminant">Standard illuminant: 0 unknown, 1 D50, 2 D65, 3 D93, 4 F2, 5 D55, 6 A, 7 E, 8 F8.</param>
public sealed class IccMeasurementTag(uint observer, IccXyz backing, uint geometry, double flare, uint illuminant) : IccTagData
{
    internal static IccSignature Signature { get; } = IccSignature.FromString("meas");

    /// <inheritdoc/>
    public override IccSignature TypeSignature => Signature;

    /// <summary>Standard observer.</summary>
    public uint Observer { get; } = observer;

    /// <summary>XYZ of the measurement backing.</summary>
    public IccXyz Backing { get; } = IccFixed.Round(backing);

    /// <summary>Measurement geometry.</summary>
    public uint Geometry { get; } = geometry;

    /// <summary>Flare, 0..1.</summary>
    public double Flare { get; } = IccFixed.RoundU16(flare);

    /// <summary>Standard illuminant.</summary>
    public uint Illuminant { get; } = illuminant;

    internal override void WriteBody(IccWriter writer)
    {
        writer.U32(Observer);
        writer.Xyz(Backing);
        writer.U32(Geometry);
        writer.U32(IccFixed.ToU16Fixed16(Flare));
        writer.U32(Illuminant);
    }
}

/// <summary>'view' (ICC.1 10.30): viewing conditions.</summary>
/// <param name="illuminant">Un-normalised XYZ of the illuminant (Y in cd/m²).</param>
/// <param name="surround">Un-normalised XYZ of the surround.</param>
/// <param name="illuminantType">Standard illuminant code, as in <see cref="IccMeasurementTag.Illuminant"/>.</param>
public sealed class IccViewingConditionsTag(IccXyz illuminant, IccXyz surround, uint illuminantType) : IccTagData
{
    internal static IccSignature Signature { get; } = IccSignature.FromString("view");

    /// <inheritdoc/>
    public override IccSignature TypeSignature => Signature;

    /// <summary>XYZ of the illuminant.</summary>
    public IccXyz Illuminant { get; } = IccFixed.Round(illuminant);

    /// <summary>XYZ of the surround.</summary>
    public IccXyz Surround { get; } = IccFixed.Round(surround);

    /// <summary>Standard illuminant code.</summary>
    public uint IlluminantType { get; } = illuminantType;

    internal override void WriteBody(IccWriter writer)
    {
        writer.Xyz(Illuminant);
        writer.Xyz(Surround);
        writer.U32(IlluminantType);
    }
}

/// <summary>'sig ' (ICC.1 10.23): one signature.</summary>
public sealed class IccSignatureTag(IccSignature value) : IccTagData
{
    internal static IccSignature Signature { get; } = IccSignature.FromString("sig ");

    /// <inheritdoc/>
    public override IccSignature TypeSignature => Signature;

    /// <summary>The signature.</summary>
    public IccSignature Value { get; } = value;

    internal override void WriteBody(IccWriter writer) => writer.Sig(Value);
}

/// <summary>'chrm' (ICC.1 10.2): chromaticities of the colorants.</summary>
public sealed class IccChromaticityTag : IccTagData
{
    private readonly (double X, double Y)[] _colorants;

    /// <summary>A chromaticity tag.</summary>
    /// <param name="colorantType">Phosphor or colorant type: 0 unknown, 1 ITU-R BT.709, 2 SMPTE RP145, 3 EBU Tech 3213-E, 4 P22.</param>
    /// <param name="colorants">CIE xy of each channel.</param>
    public IccChromaticityTag(ushort colorantType, params (double X, double Y)[] colorants)
    {
        ArgumentNullException.ThrowIfNull(colorants);
        ColorantType = colorantType;
        _colorants = [.. colorants.Select(c => (IccFixed.RoundU16(c.X), IccFixed.RoundU16(c.Y)))];
    }

    internal static IccSignature Signature { get; } = IccSignature.FromString("chrm");

    /// <inheritdoc/>
    public override IccSignature TypeSignature => Signature;

    /// <summary>Phosphor or colorant type.</summary>
    public ushort ColorantType { get; }

    /// <summary>CIE xy of each channel.</summary>
    public IReadOnlyList<(double X, double Y)> Colorants => _colorants;

    internal override void WriteBody(IccWriter writer)
    {
        writer.U16((ushort)_colorants.Length);
        writer.U16(ColorantType);
        foreach (var (x, y) in _colorants)
        {
            writer.U32(IccFixed.ToU16Fixed16(x));
            writer.U32(IccFixed.ToU16Fixed16(y));
        }
    }
}

/// <summary>'clro' (ICC.1 10.4): the order colorants are laid down.</summary>
public sealed class IccColorantOrderTag : IccTagData
{
    private readonly byte[] _order;

    /// <summary>A colorant order.</summary>
    public IccColorantOrderTag(params byte[] order)
    {
        ArgumentNullException.ThrowIfNull(order);
        _order = (byte[])order.Clone();
    }

    internal static IccSignature Signature { get; } = IccSignature.FromString("clro");

    /// <inheritdoc/>
    public override IccSignature TypeSignature => Signature;

    /// <summary>Channel numbers in laydown order.</summary>
    public IReadOnlyList<byte> Order => _order;

    internal override void WriteBody(IccWriter writer)
    {
        writer.U32((uint)_order.Length);
        writer.Bytes(_order);
    }
}

/// <summary>One entry of a <see cref="IccColorantTableTag"/>.</summary>
/// <param name="Name">The colorant's name, at most 31 ASCII characters.</param>
/// <param name="Pcs1">First PCS value (16-bit encoding).</param>
/// <param name="Pcs2">Second PCS value.</param>
/// <param name="Pcs3">Third PCS value.</param>
public readonly record struct IccColorant(string Name, ushort Pcs1, ushort Pcs2, ushort Pcs3);

/// <summary>'clrt' (ICC.1 10.5): names and PCS values of the colorants.</summary>
public sealed class IccColorantTableTag : IccTagData
{
    private readonly IccColorant[] _colorants;

    /// <summary>A colorant table.</summary>
    public IccColorantTableTag(params IccColorant[] colorants)
    {
        ArgumentNullException.ThrowIfNull(colorants);
        _colorants = (IccColorant[])colorants.Clone();
    }

    internal static IccSignature Signature { get; } = IccSignature.FromString("clrt");

    /// <inheritdoc/>
    public override IccSignature TypeSignature => Signature;

    /// <summary>The colorants.</summary>
    public IReadOnlyList<IccColorant> Colorants => _colorants;

    internal override void WriteBody(IccWriter writer)
    {
        writer.U32((uint)_colorants.Length);
        foreach (var c in _colorants)
        {
            FixedAscii(writer, c.Name, 32);
            writer.U16(c.Pcs1);
            writer.U16(c.Pcs2);
            writer.U16(c.Pcs3);
        }
    }

    internal static IccColorantTableTag Read(IccSpan s)
    {
        var count = s.U32(8);
        if (count > (s.Length - 12L) / 38)
        {
            IccSpan.ThrowTruncated();
        }

        var colorants = new IccColorant[count];
        for (var i = 0; i < count; i++)
        {
            var at = 12 + i * 38L;
            colorants[i] = new IccColorant(AsciiZ(s.Slice(at, 32)), s.U16(at + 32), s.U16(at + 34), s.U16(at + 36));
        }

        return new IccColorantTableTag(colorants);
    }
}

/// <summary>One named colour of a <see cref="IccNamedColor2Tag"/>.</summary>
/// <param name="Name">The root name, at most 31 ASCII characters.</param>
/// <param name="Pcs">The three PCS values (16-bit encoding).</param>
/// <param name="Device">The device coordinates (16-bit), possibly none.</param>
public readonly record struct IccNamedColor(string Name, ushort[] Pcs, ushort[] Device);

/// <summary>'ncl2' (ICC.1 10.17): named colours with PCS and device coordinates.</summary>
public sealed class IccNamedColor2Tag : IccTagData
{
    private readonly IccNamedColor[] _colors;

    /// <summary>A named colour table.</summary>
    /// <exception cref="ArgumentException">A colour has not three PCS values or not <paramref name="deviceCoordinates"/> device values.</exception>
    public IccNamedColor2Tag(uint vendorFlags, string prefix, string suffix, int deviceCoordinates, params IccNamedColor[] colors)
    {
        ArgumentNullException.ThrowIfNull(colors);
        if (colors.Any(c => c.Pcs is not { Length: 3 } || (c.Device?.Length ?? 0) != deviceCoordinates))
        {
            throw new ArgumentException("Every colour needs three PCS values and the stated number of device coordinates.", nameof(colors));
        }

        VendorFlags = vendorFlags;
        Prefix = prefix ?? "";
        Suffix = suffix ?? "";
        DeviceCoordinates = deviceCoordinates;
        _colors = (IccNamedColor[])colors.Clone();
    }

    internal static IccSignature Signature { get; } = IccSignature.FromString("ncl2");

    /// <inheritdoc/>
    public override IccSignature TypeSignature => Signature;

    /// <summary>Vendor-specific flags.</summary>
    public uint VendorFlags { get; }

    /// <summary>Prefix of every name.</summary>
    public string Prefix { get; }

    /// <summary>Suffix of every name.</summary>
    public string Suffix { get; }

    /// <summary>Device coordinates per colour.</summary>
    public int DeviceCoordinates { get; }

    /// <summary>The colours.</summary>
    public IReadOnlyList<IccNamedColor> Colors => _colors;

    internal override void WriteBody(IccWriter writer)
    {
        writer.U32(VendorFlags);
        writer.U32((uint)_colors.Length);
        writer.U32((uint)DeviceCoordinates);
        FixedAscii(writer, Prefix, 32);
        FixedAscii(writer, Suffix, 32);
        foreach (var c in _colors)
        {
            FixedAscii(writer, c.Name, 32);
            foreach (var v in c.Pcs)
            {
                writer.U16(v);
            }

            foreach (var v in c.Device ?? [])
            {
                writer.U16(v);
            }
        }
    }

    internal static IccNamedColor2Tag Read(IccSpan s)
    {
        var flags = s.U32(8);
        var count = s.U32(12);
        var device = s.U32(16);
        if (device > 15)
        {
            throw new InvalidImageContentException("The ICC 'ncl2' tag has more than 15 device coordinates.");
        }

        var size = 38 + 2 * device;
        if (count > (s.Length - 84L) / size)
        {
            IccSpan.ThrowTruncated();
        }

        var prefix = AsciiZ(s.Slice(20, 32));
        var suffix = AsciiZ(s.Slice(52, 32));
        var colors = new IccNamedColor[count];
        for (var i = 0; i < count; i++)
        {
            var at = 84 + i * (long)size;
            var pcs = new[] { s.U16(at + 32), s.U16(at + 34), s.U16(at + 36) };
            var coordinates = new ushort[device];
            for (var j = 0; j < device; j++)
            {
                coordinates[j] = s.U16(at + 38 + 2 * j);
            }

            colors[i] = new IccNamedColor(AsciiZ(s.Slice(at, 32)), pcs, coordinates);
        }

        return new IccNamedColor2Tag(flags, prefix, suffix, (int)device, colors);
    }
}

/// <summary>'data' (ICC.1 10.7): ASCII text or binary data.</summary>
public sealed class IccDataTag : IccTagData
{
    private readonly byte[] _data;

    /// <summary>A data tag.</summary>
    /// <param name="flags">0 for ASCII, 1 for binary.</param>
    /// <param name="data">The data.</param>
    public IccDataTag(uint flags, ReadOnlySpan<byte> data)
    {
        Flags = flags;
        _data = data.ToArray();
    }

    internal static IccSignature Signature { get; } = IccSignature.FromString("data");

    /// <inheritdoc/>
    public override IccSignature TypeSignature => Signature;

    /// <summary>0 for ASCII, 1 for binary.</summary>
    public uint Flags { get; }

    /// <summary>The data.</summary>
    public ReadOnlySpan<byte> Data => _data;

    internal override void WriteBody(IccWriter writer)
    {
        writer.U32(Flags);
        writer.Bytes(_data);
    }
}

/// <summary>'cicp' (ICC.1:2022 10.3): coding-independent code points (ITU-T H.273).</summary>
public sealed class IccCicpTag(Cicp value) : IccTagData
{
    internal static IccSignature Signature { get; } = IccSignature.FromString("cicp");

    /// <inheritdoc/>
    public override IccSignature TypeSignature => Signature;

    /// <summary>The code points.</summary>
    public Cicp Value { get; } = value;

    internal override void WriteBody(IccWriter writer)
    {
        writer.U8(Value.ColorPrimaries);
        writer.U8(Value.TransferCharacteristics);
        writer.U8(Value.MatrixCoefficients);
        writer.U8(Value.FullRange ? (byte)1 : (byte)0);
    }
}
