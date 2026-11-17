using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Indiko.Imaging.Icc;

/// <summary>A four-character signature (ICC.1 4.13): tag, type, colour space, class or vendor.</summary>
/// <param name="Value">The signature as a big-endian 32-bit number.</param>
public readonly record struct IccSignature(uint Value)
{
    /// <summary>The signature of four ASCII characters, padded with spaces when shorter.</summary>
    /// <exception cref="ArgumentException">The text is longer than four characters or not ASCII.</exception>
    public static IccSignature FromString(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > 4)
        {
            throw new ArgumentException("A signature has at most four characters.", nameof(text));
        }

        uint value = 0;
        for (var i = 0; i < 4; i++)
        {
            var c = i < text.Length ? text[i] : ' ';
            if (c > 0x7F)
            {
                throw new ArgumentException("A signature is ASCII.", nameof(text));
            }

            value = (value << 8) | c;
        }

        return new IccSignature(value);
    }

    /// <summary>Whether the signature is zero, which the format uses for "not set".</summary>
    public bool IsEmpty => Value == 0;

    /// <summary>The four characters, or the hexadecimal value when they are not printable.</summary>
    public override string ToString()
    {
        Span<char> chars = stackalloc char[4];
        for (var i = 0; i < 4; i++)
        {
            var c = (char)((Value >> (24 - i * 8)) & 0xFF);
            if (c < 0x20 || c > 0x7E)
            {
                return Value.ToString("X8", CultureInfo.InvariantCulture);
            }

            chars[i] = c;
        }

        return new string(chars);
    }
}

/// <summary>A profile version: major, minor and bug-fix numbers (ICC.1 7.2.4).</summary>
/// <param name="Major">The major version, 2 or 4 for the profiles this library writes.</param>
/// <param name="Minor">The minor version, 0–15.</param>
/// <param name="Bugfix">The bug-fix version, 0–15.</param>
public readonly record struct IccVersion(byte Major, byte Minor, byte Bugfix)
{
    /// <summary>Version 2.1.0.</summary>
    public static IccVersion V2 { get; } = new(2, 1, 0);

    /// <summary>Version 4.4.0 (ICC.1:2022).</summary>
    public static IccVersion V4 { get; } = new(4, 4, 0);

    /// <inheritdoc/>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Bugfix}");
}

/// <summary>A CIE XYZ triple as profiles store it (s15Fixed16 numbers, Y = 1 for the reference white).</summary>
/// <param name="X">X.</param>
/// <param name="Y">Y.</param>
/// <param name="Z">Z.</param>
public readonly record struct IccXyz(double X, double Y, double Z)
{
    /// <summary>The PCS illuminant, D50, as the format encodes it (0.9642, 1.0, 0.8249).</summary>
    public static IccXyz D50 { get; } = new(IccFixed.FromS15Fixed16(0x0000F6D6), 1.0, IccFixed.FromS15Fixed16(0x0000D32D));
}

/// <summary>A date and time as profiles store it: six numbers, kept as stored so they round-trip.</summary>
/// <param name="Year">Year.</param>
/// <param name="Month">Month, 1–12.</param>
/// <param name="Day">Day, 1–31.</param>
/// <param name="Hour">Hour, 0–23.</param>
/// <param name="Minute">Minute.</param>
/// <param name="Second">Second.</param>
public readonly record struct IccDateTime(ushort Year, ushort Month, ushort Day, ushort Hour, ushort Minute, ushort Second)
{
    /// <summary>The stored numbers from a <see cref="DateTime"/> (taken as UTC).</summary>
    public static IccDateTime From(DateTime value) =>
        new((ushort)value.Year, (ushort)value.Month, (ushort)value.Day, (ushort)value.Hour, (ushort)value.Minute, (ushort)value.Second);

    /// <summary>The value as a UTC <see cref="DateTime"/>, or null when the numbers are not a valid date.</summary>
    public DateTime? ToDateTime()
    {
        if (Year is < 1 or > 9999 || Month is < 1 or > 12 || Day < 1 || Day > DateTime.DaysInMonth(Year, Month) || Hour > 23 || Minute > 59 || Second > 59)
        {
            return null;
        }

        return new DateTime(Year, Month, Day, Hour, Minute, Second, DateTimeKind.Utc);
    }
}

/// <summary>The rendering intents (ICC.1 7.2.15).</summary>
public enum IccRenderingIntent
{
    /// <summary>Perceptual: the whole gamut is mapped for pleasing reproduction.</summary>
    Perceptual = 0,

    /// <summary>Media-relative colorimetric: colours in gamut are reproduced exactly, relative to the media white.</summary>
    RelativeColorimetric = 1,

    /// <summary>Saturation: vividness is kept at the expense of accuracy.</summary>
    Saturation = 2,

    /// <summary>ICC-absolute colorimetric: colours are reproduced as measured, including the media white.</summary>
    AbsoluteColorimetric = 3,
}

/// <summary>How a colour lookup table with three or more inputs is interpolated.</summary>
public enum IccInterpolation
{
    /// <summary>Tetrahedral: four grid points per lookup; the default.</summary>
    Tetrahedral,

    /// <summary>Trilinear (multilinear for other input counts): all corners of the grid cell.</summary>
    Trilinear,
}

/// <summary>Signatures of the tags this library knows by name (ICC.1 clause 9).</summary>
public static class IccTags
{
    /// <summary>'A2B0': device to PCS, perceptual.</summary>
    public static IccSignature AToB0 { get; } = IccSignature.FromString("A2B0");

    /// <summary>'A2B1': device to PCS, colorimetric.</summary>
    public static IccSignature AToB1 { get; } = IccSignature.FromString("A2B1");

    /// <summary>'A2B2': device to PCS, saturation.</summary>
    public static IccSignature AToB2 { get; } = IccSignature.FromString("A2B2");

    /// <summary>'B2A0': PCS to device, perceptual.</summary>
    public static IccSignature BToA0 { get; } = IccSignature.FromString("B2A0");

    /// <summary>'B2A1': PCS to device, colorimetric.</summary>
    public static IccSignature BToA1 { get; } = IccSignature.FromString("B2A1");

    /// <summary>'B2A2': PCS to device, saturation.</summary>
    public static IccSignature BToA2 { get; } = IccSignature.FromString("B2A2");

    /// <summary>'D2B0': float device to PCS, perceptual.</summary>
    public static IccSignature DToB0 { get; } = IccSignature.FromString("D2B0");

    /// <summary>'D2B1': float device to PCS, media-relative colorimetric.</summary>
    public static IccSignature DToB1 { get; } = IccSignature.FromString("D2B1");

    /// <summary>'D2B2': float device to PCS, saturation.</summary>
    public static IccSignature DToB2 { get; } = IccSignature.FromString("D2B2");

    /// <summary>'D2B3': float device to PCS, ICC-absolute colorimetric.</summary>
    public static IccSignature DToB3 { get; } = IccSignature.FromString("D2B3");

    /// <summary>'B2D0': float PCS to device, perceptual.</summary>
    public static IccSignature BToD0 { get; } = IccSignature.FromString("B2D0");

    /// <summary>'B2D1': float PCS to device, media-relative colorimetric.</summary>
    public static IccSignature BToD1 { get; } = IccSignature.FromString("B2D1");

    /// <summary>'B2D2': float PCS to device, saturation.</summary>
    public static IccSignature BToD2 { get; } = IccSignature.FromString("B2D2");

    /// <summary>'B2D3': float PCS to device, ICC-absolute colorimetric.</summary>
    public static IccSignature BToD3 { get; } = IccSignature.FromString("B2D3");

    /// <summary>'rXYZ': red colorant.</summary>
    public static IccSignature RedColorant { get; } = IccSignature.FromString("rXYZ");

    /// <summary>'gXYZ': green colorant.</summary>
    public static IccSignature GreenColorant { get; } = IccSignature.FromString("gXYZ");

    /// <summary>'bXYZ': blue colorant.</summary>
    public static IccSignature BlueColorant { get; } = IccSignature.FromString("bXYZ");

    /// <summary>'rTRC': red tone reproduction curve.</summary>
    public static IccSignature RedTrc { get; } = IccSignature.FromString("rTRC");

    /// <summary>'gTRC': green tone reproduction curve.</summary>
    public static IccSignature GreenTrc { get; } = IccSignature.FromString("gTRC");

    /// <summary>'bTRC': blue tone reproduction curve.</summary>
    public static IccSignature BlueTrc { get; } = IccSignature.FromString("bTRC");

    /// <summary>'kTRC': grey tone reproduction curve.</summary>
    public static IccSignature GrayTrc { get; } = IccSignature.FromString("kTRC");

    /// <summary>'wtpt': media white point.</summary>
    public static IccSignature MediaWhitePoint { get; } = IccSignature.FromString("wtpt");

    /// <summary>'bkpt': media black point (version 2).</summary>
    public static IccSignature MediaBlackPoint { get; } = IccSignature.FromString("bkpt");

    /// <summary>'chad': chromatic adaptation matrix.</summary>
    public static IccSignature ChromaticAdaptation { get; } = IccSignature.FromString("chad");

    /// <summary>'desc': profile description.</summary>
    public static IccSignature ProfileDescription { get; } = IccSignature.FromString("desc");

    /// <summary>'cprt': copyright.</summary>
    public static IccSignature Copyright { get; } = IccSignature.FromString("cprt");

    /// <summary>'chrm': chromaticity.</summary>
    public static IccSignature Chromaticity { get; } = IccSignature.FromString("chrm");

    /// <summary>'cicp': coding-independent code points.</summary>
    public static IccSignature Cicp { get; } = IccSignature.FromString("cicp");

    /// <summary>'meas': measurement conditions.</summary>
    public static IccSignature Measurement { get; } = IccSignature.FromString("meas");

    /// <summary>'view': viewing conditions.</summary>
    public static IccSignature ViewingConditions { get; } = IccSignature.FromString("view");

    /// <summary>'calt': calibration date and time.</summary>
    public static IccSignature CalibrationDateTime { get; } = IccSignature.FromString("calt");

    /// <summary>'tech': technology.</summary>
    public static IccSignature Technology { get; } = IccSignature.FromString("tech");

    /// <summary>'clro': colorant order.</summary>
    public static IccSignature ColorantOrder { get; } = IccSignature.FromString("clro");

    /// <summary>'clrt': colorant table.</summary>
    public static IccSignature ColorantTable { get; } = IccSignature.FromString("clrt");

    /// <summary>'ncl2': named colours.</summary>
    public static IccSignature NamedColor2 { get; } = IccSignature.FromString("ncl2");

    /// <summary>'gamt': gamut tag.</summary>
    public static IccSignature Gamut { get; } = IccSignature.FromString("gamt");
}

/// <summary>Signatures of colour spaces (ICC.1 Table 19) and profile classes (Table 18).</summary>
public static class IccColorSpaces
{
    /// <summary>'XYZ '.</summary>
    public static IccSignature Xyz { get; } = IccSignature.FromString("XYZ ");

    /// <summary>'Lab '.</summary>
    public static IccSignature Lab { get; } = IccSignature.FromString("Lab ");

    /// <summary>'RGB '.</summary>
    public static IccSignature Rgb { get; } = IccSignature.FromString("RGB ");

    /// <summary>'GRAY'.</summary>
    public static IccSignature Gray { get; } = IccSignature.FromString("GRAY");

    /// <summary>'CMYK'.</summary>
    public static IccSignature Cmyk { get; } = IccSignature.FromString("CMYK");

    /// <summary>'CMY '.</summary>
    public static IccSignature Cmy { get; } = IccSignature.FromString("CMY ");

    /// <summary>'scnr': input device profile class.</summary>
    public static IccSignature InputClass { get; } = IccSignature.FromString("scnr");

    /// <summary>'mntr': display device profile class.</summary>
    public static IccSignature DisplayClass { get; } = IccSignature.FromString("mntr");

    /// <summary>'prtr': output device profile class.</summary>
    public static IccSignature OutputClass { get; } = IccSignature.FromString("prtr");

    /// <summary>'link': device link profile class.</summary>
    public static IccSignature DeviceLinkClass { get; } = IccSignature.FromString("link");

    /// <summary>'spac': colour space profile class.</summary>
    public static IccSignature ColorSpaceClass { get; } = IccSignature.FromString("spac");

    /// <summary>'abst': abstract profile class.</summary>
    public static IccSignature AbstractClass { get; } = IccSignature.FromString("abst");

    /// <summary>'nmcl': named colour profile class.</summary>
    public static IccSignature NamedColorClass { get; } = IccSignature.FromString("nmcl");

    /// <summary>
    /// The number of channels of a colour space, or 0 when the signature is not one of the
    /// spaces of ICC.1 Table 19.
    /// </summary>
    public static int ChannelCount(IccSignature space)
    {
        var s = space.ToString();
        switch (s)
        {
            case "GRAY":
                return 1;
            case "XYZ " or "Lab " or "Luv " or "YCbr" or "Yxy " or "RGB " or "HSV " or "HLS " or "CMY ":
                return 3;
            case "CMYK":
                return 4;
        }

        // "2CLR" .. "FCLR": 2 to 15 colours.
        if (s.Length == 4 && s.EndsWith("CLR", StringComparison.Ordinal))
        {
            var c = s[0];
            var n = c is >= '2' and <= '9' ? c - '0' : c is >= 'A' and <= 'F' ? c - 'A' + 10 : 0;
            return n;
        }

        return 0;
    }
}

/// <summary>The fixed-point number encodings of ICC.1 4.6–4.9.</summary>
internal static class IccFixed
{
    public static double FromS15Fixed16(int value) => value / 65536.0;

    public static double FromU16Fixed16(uint value) => value / 65536.0;

    /// <summary>Nearest s15Fixed16, saturated to the representable range −32768 .. 32767.99998.</summary>
    public static int ToS15Fixed16(double value)
    {
        var scaled = Math.Round(value * 65536.0, MidpointRounding.AwayFromZero);
        return scaled >= int.MaxValue ? int.MaxValue : scaled <= int.MinValue ? int.MinValue : (int)scaled;
    }

    public static uint ToU16Fixed16(double value)
    {
        var scaled = Math.Round(value * 65536.0, MidpointRounding.AwayFromZero);
        return scaled >= uint.MaxValue ? uint.MaxValue : scaled <= 0 ? 0 : (uint)scaled;
    }

    /// <summary>The value an s15Fixed16 field will hold.</summary>
    public static double RoundS15(double value) => FromS15Fixed16(ToS15Fixed16(value));

    /// <summary>The value a u16Fixed16 field will hold.</summary>
    public static double RoundU16(double value) => FromU16Fixed16(ToU16Fixed16(value));

    /// <summary>The triple an XYZNumber will hold.</summary>
    public static IccXyz Round(IccXyz value) => new(RoundS15(value.X), RoundS15(value.Y), RoundS15(value.Z));

    /// <summary>u8Fixed8 (the gamma of a one-entry curve).</summary>
    public static double FromU8Fixed8(ushort value) => value / 256.0;

    public static ushort ToU8Fixed8(double value)
    {
        var scaled = Math.Round(value * 256.0, MidpointRounding.AwayFromZero);
        return scaled >= ushort.MaxValue ? ushort.MaxValue : scaled <= 0 ? (ushort)0 : (ushort)scaled;
    }
}

/// <summary>Bounds-checked big-endian reads from a tag or profile.</summary>
internal readonly ref struct IccSpan
{
    private readonly ReadOnlySpan<byte> _data;

    public IccSpan(ReadOnlySpan<byte> data) => _data = data;

    public int Length => _data.Length;

    public ReadOnlySpan<byte> Bytes => _data;

    public ReadOnlySpan<byte> Slice(long offset, long length)
    {
        Check(offset, length);
        return _data.Slice((int)offset, (int)length);
    }

    public byte U8(long offset)
    {
        Check(offset, 1);
        return _data[(int)offset];
    }

    public ushort U16(long offset)
    {
        Check(offset, 2);
        return BinaryPrimitives.ReadUInt16BigEndian(_data[(int)offset..]);
    }

    public uint U32(long offset)
    {
        Check(offset, 4);
        return BinaryPrimitives.ReadUInt32BigEndian(_data[(int)offset..]);
    }

    public int S32(long offset) => (int)U32(offset);

    public ulong U64(long offset)
    {
        Check(offset, 8);
        return BinaryPrimitives.ReadUInt64BigEndian(_data[(int)offset..]);
    }

    public float F32(long offset) => BitConverter.Int32BitsToSingle(S32(offset));

    public double S15(long offset) => IccFixed.FromS15Fixed16(S32(offset));

    public IccXyz Xyz(long offset) => new(S15(offset), S15(offset + 4), S15(offset + 8));

    public IccSignature Sig(long offset) => new(U32(offset));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Check(long offset, long length)
    {
        if (offset < 0 || length < 0 || offset + length > _data.Length)
        {
            ThrowTruncated();
        }
    }

    public static void ThrowTruncated() => throw new InvalidImageContentException("The ICC profile data is truncated or an offset points outside it.");
}

/// <summary>A growing big-endian buffer for writing profiles.</summary>
internal sealed class IccWriter
{
    private byte[] _buffer = new byte[1024];

    public int Position { get; private set; }

    public void Bytes(ReadOnlySpan<byte> data)
    {
        Ensure(data.Length);
        data.CopyTo(_buffer.AsSpan(Position));
        Position += data.Length;
    }

    public void Zeros(int count)
    {
        Ensure(count);
        _buffer.AsSpan(Position, count).Clear();
        Position += count;
    }

    public void Pad4() => Zeros((4 - (Position & 3)) & 3);

    public void U8(byte value)
    {
        Ensure(1);
        _buffer[Position++] = value;
    }

    public void U16(ushort value)
    {
        Ensure(2);
        BinaryPrimitives.WriteUInt16BigEndian(_buffer.AsSpan(Position), value);
        Position += 2;
    }

    public void U32(uint value)
    {
        Ensure(4);
        BinaryPrimitives.WriteUInt32BigEndian(_buffer.AsSpan(Position), value);
        Position += 4;
    }

    public void U64(ulong value)
    {
        Ensure(8);
        BinaryPrimitives.WriteUInt64BigEndian(_buffer.AsSpan(Position), value);
        Position += 8;
    }

    public void F32(float value) => U32((uint)BitConverter.SingleToInt32Bits(value));

    public void S15(double value) => U32((uint)IccFixed.ToS15Fixed16(value));

    public void Xyz(IccXyz value)
    {
        S15(value.X);
        S15(value.Y);
        S15(value.Z);
    }

    public void Sig(IccSignature value) => U32(value.Value);

    /// <summary>A type signature followed by the four reserved bytes.</summary>
    public void TypeHeader(IccSignature type)
    {
        Sig(type);
        U32(0);
    }

    public void PatchU32(int at, uint value) => BinaryPrimitives.WriteUInt32BigEndian(_buffer.AsSpan(at), value);

    public Span<byte> Written => _buffer.AsSpan(0, Position);

    public byte[] ToArray() => _buffer.AsSpan(0, Position).ToArray();

    private void Ensure(int count)
    {
        if (Position + count > _buffer.Length)
        {
            Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, Position + count));
        }
    }
}
