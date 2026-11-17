namespace Indiko.Imaging.Metadata;

#pragma warning disable CA1720 // The names are those of TIFF 6.0 and CIPA DC-008.

/// <summary>The field types of TIFF 6.0 section 2 and CIPA DC-008, with the UTF-8 type of EXIF 3.0.</summary>
public enum ExifDataType : ushort
{
    /// <summary>8-bit unsigned integers.</summary>
    Byte = 1,

    /// <summary>7-bit ASCII, NUL-terminated.</summary>
    Ascii = 2,

    /// <summary>16-bit unsigned integers.</summary>
    Short = 3,

    /// <summary>32-bit unsigned integers.</summary>
    Long = 4,

    /// <summary>Two LONGs: numerator and denominator.</summary>
    Rational = 5,

    /// <summary>8-bit signed integers.</summary>
    SByte = 6,

    /// <summary>Bytes whose meaning the tag defines.</summary>
    Undefined = 7,

    /// <summary>16-bit signed integers.</summary>
    SShort = 8,

    /// <summary>32-bit signed integers.</summary>
    SLong = 9,

    /// <summary>Two SLONGs: numerator and denominator.</summary>
    SRational = 10,

    /// <summary>IEEE single precision.</summary>
    Float = 11,

    /// <summary>IEEE double precision.</summary>
    Double = 12,

    /// <summary>A LONG that is the offset of a directory (TIFF technical note 1).</summary>
    Ifd = 13,

    /// <summary>UTF-8 text, NUL-terminated (EXIF 3.0).</summary>
    Utf8 = 129,
}

#pragma warning restore CA1720

/// <summary>The directories of an EXIF block (CIPA DC-008 section 4.6).</summary>
public enum ExifIfd : byte
{
    /// <summary>IFD0: the primary image's TIFF tags.</summary>
    Primary,

    /// <summary>IFD1: the thumbnail's TIFF tags.</summary>
    Thumbnail,

    /// <summary>The EXIF IFD: capture conditions.</summary>
    Exif,

    /// <summary>The GPS IFD.</summary>
    Gps,

    /// <summary>The interoperability IFD.</summary>
    Interoperability,
}

/// <summary>
/// A tag of an EXIF block: its number, the directory it belongs in, its type and count as CIPA
/// DC-008 (EXIF 2.32 and 3.0) specifies them. The static members are the catalogue of every tag
/// the specification defines; any other number makes an unknown tag, which is read and written
/// like the others.
/// </summary>
public sealed class ExifTag : IEquatable<ExifTag>
{
    /// <summary>A tag. Tags of the catalogue are the static members.</summary>
    /// <param name="ifd">The directory.</param>
    /// <param name="id">The tag number.</param>
    /// <param name="type">The type the specification gives; for an unknown tag, the type found.</param>
    /// <param name="count">The value count the specification fixes, or 0 for any.</param>
    /// <param name="name">The specification's name.</param>
    /// <param name="alternateType">A second type the specification allows (SHORT or LONG), or null.</param>
    public ExifTag(ExifIfd ifd, ushort id, ExifDataType type, int count, string name, ExifDataType? alternateType = null)
    {
        Ifd = ifd;
        Id = id;
        Type = type;
        Count = count;
        Name = name;
        AlternateType = alternateType;
    }

    /// <summary>The directory the tag belongs in.</summary>
    public ExifIfd Ifd { get; }

    /// <summary>The tag number.</summary>
    public ushort Id { get; }

    /// <summary>The type the specification gives.</summary>
    public ExifDataType Type { get; }

    /// <summary>A second type the specification allows, or null. ASCII tags also take <see cref="ExifDataType.Utf8"/> (EXIF 3.0).</summary>
    public ExifDataType? AlternateType { get; }

    /// <summary>The count the specification fixes, or 0 when any count is allowed.</summary>
    public int Count { get; }

    /// <summary>The specification's name, or "Unknown" with the number.</summary>
    public string Name { get; }

    /// <summary>Whether a value of <paramref name="type"/> may be stored under this tag.</summary>
    public bool Allows(ExifDataType type) =>
        type == Type || type == AlternateType || (Type == ExifDataType.Ascii && type == ExifDataType.Utf8) || !IsKnown;

    /// <summary>Whether the tag is in the catalogue.</summary>
    public bool IsKnown => Find(Ifd, Id) is not null;

    /// <summary>The catalogue tag of a directory and number, or null.</summary>
    public static ExifTag? Find(ExifIfd ifd, ushort id) => Catalogue.TryGetValue(Key(ifd, id), out var tag) ? tag : null;

    /// <summary>The catalogue tag, or an unknown tag with that number and <paramref name="type"/>.</summary>
    public static ExifTag Get(ExifIfd ifd, ushort id, ExifDataType type) =>
        Find(ifd, id) ?? new ExifTag(ifd, id, type, 0, $"Unknown 0x{id:X4}");

    /// <summary>Every tag of the catalogue.</summary>
    public static IReadOnlyCollection<ExifTag> All => Catalogue.Values;

    /// <inheritdoc/>
    public bool Equals(ExifTag? other) => other is not null && other.Ifd == Ifd && other.Id == Id;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is ExifTag tag && Equals(tag);

    /// <inheritdoc/>
    public override int GetHashCode() => Key(Ifd, Id);

    /// <inheritdoc/>
    public override string ToString() => $"{Name} ({Ifd} 0x{Id:X4})";

    internal static int Key(ExifIfd ifd, ushort id) => ((int)ifd << 16) | id;

    // --------------------------------------------------------------------------------------------
    // The catalogue: CIPA DC-008-2019 (EXIF 2.32) tables 4, 5, 6, 7, 8, 9 and 10, CIPA DC-008-2023
    // (EXIF 3.0) additions, and the interoperability tags of the Design rule for Camera File system.
    // --------------------------------------------------------------------------------------------

    private static readonly Dictionary<int, ExifTag> Catalogue = [];

    /// <summary>IFD1 holds the TIFF tags of IFD0 for the thumbnail: the catalogue lists them for both.</summary>
    static ExifTag()
    {
        foreach (var tag in Catalogue.Values.Where(t => t.Ifd == ExifIfd.Primary && t.Id is not (0x8769 or 0x8825)).ToList())
        {
            Catalogue[Key(ExifIfd.Thumbnail, tag.Id)] = new ExifTag(ExifIfd.Thumbnail, tag.Id, tag.Type, tag.Count, tag.Name, tag.AlternateType);
        }
    }

    private static ExifTag Define(ExifIfd ifd, ushort id, ExifDataType type, int count, string name, ExifDataType? alternate = null)
    {
        var tag = new ExifTag(ifd, id, type, count, name, alternate);
        Catalogue[Key(ifd, id)] = tag;
        return tag;
    }

    private const ExifDataType B = ExifDataType.Byte;
    private const ExifDataType A = ExifDataType.Ascii;
    private const ExifDataType S = ExifDataType.Short;
    private const ExifDataType L = ExifDataType.Long;
    private const ExifDataType R = ExifDataType.Rational;
    private const ExifDataType SR = ExifDataType.SRational;
    private const ExifDataType U = ExifDataType.Undefined;

    // ---- IFD0: TIFF tags of the primary image (table 4) ----

    /// <summary>0x0100 ImageWidth (SHORT or LONG, 1).</summary>
    public static readonly ExifTag ImageWidth = Define(ExifIfd.Primary, 0x0100, S, 1, "ImageWidth", L);

    /// <summary>0x0101 ImageLength (SHORT or LONG, 1).</summary>
    public static readonly ExifTag ImageLength = Define(ExifIfd.Primary, 0x0101, S, 1, "ImageLength", L);

    /// <summary>0x0102 BitsPerSample (SHORT, 3).</summary>
    public static readonly ExifTag BitsPerSample = Define(ExifIfd.Primary, 0x0102, S, 3, "BitsPerSample");

    /// <summary>0x0103 Compression (SHORT, 1).</summary>
    public static readonly ExifTag Compression = Define(ExifIfd.Primary, 0x0103, S, 1, "Compression");

    /// <summary>0x0106 PhotometricInterpretation (SHORT, 1).</summary>
    public static readonly ExifTag PhotometricInterpretation = Define(ExifIfd.Primary, 0x0106, S, 1, "PhotometricInterpretation");

    /// <summary>0x010E ImageDescription (ASCII).</summary>
    public static readonly ExifTag ImageDescription = Define(ExifIfd.Primary, 0x010E, A, 0, "ImageDescription");

    /// <summary>0x010F Make (ASCII).</summary>
    public static readonly ExifTag Make = Define(ExifIfd.Primary, 0x010F, A, 0, "Make");

    /// <summary>0x0110 Model (ASCII).</summary>
    public static readonly ExifTag Model = Define(ExifIfd.Primary, 0x0110, A, 0, "Model");

    /// <summary>0x0111 StripOffsets (SHORT or LONG).</summary>
    public static readonly ExifTag StripOffsets = Define(ExifIfd.Primary, 0x0111, S, 0, "StripOffsets", L);

    /// <summary>0x0112 Orientation (SHORT, 1).</summary>
    public static readonly ExifTag Orientation = Define(ExifIfd.Primary, 0x0112, S, 1, "Orientation");

    /// <summary>0x0115 SamplesPerPixel (SHORT, 1).</summary>
    public static readonly ExifTag SamplesPerPixel = Define(ExifIfd.Primary, 0x0115, S, 1, "SamplesPerPixel");

    /// <summary>0x0116 RowsPerStrip (SHORT or LONG, 1).</summary>
    public static readonly ExifTag RowsPerStrip = Define(ExifIfd.Primary, 0x0116, S, 1, "RowsPerStrip", L);

    /// <summary>0x0117 StripByteCounts (SHORT or LONG).</summary>
    public static readonly ExifTag StripByteCounts = Define(ExifIfd.Primary, 0x0117, S, 0, "StripByteCounts", L);

    /// <summary>0x011A XResolution (RATIONAL, 1).</summary>
    public static readonly ExifTag XResolution = Define(ExifIfd.Primary, 0x011A, R, 1, "XResolution");

    /// <summary>0x011B YResolution (RATIONAL, 1).</summary>
    public static readonly ExifTag YResolution = Define(ExifIfd.Primary, 0x011B, R, 1, "YResolution");

    /// <summary>0x011C PlanarConfiguration (SHORT, 1).</summary>
    public static readonly ExifTag PlanarConfiguration = Define(ExifIfd.Primary, 0x011C, S, 1, "PlanarConfiguration");

    /// <summary>0x0128 ResolutionUnit (SHORT, 1).</summary>
    public static readonly ExifTag ResolutionUnit = Define(ExifIfd.Primary, 0x0128, S, 1, "ResolutionUnit");

    /// <summary>0x012D TransferFunction (SHORT, 3 × 256).</summary>
    public static readonly ExifTag TransferFunction = Define(ExifIfd.Primary, 0x012D, S, 768, "TransferFunction");

    /// <summary>0x0131 Software (ASCII).</summary>
    public static readonly ExifTag Software = Define(ExifIfd.Primary, 0x0131, A, 0, "Software");

    /// <summary>0x0132 DateTime (ASCII, 20).</summary>
    public static readonly ExifTag DateTime = Define(ExifIfd.Primary, 0x0132, A, 20, "DateTime");

    /// <summary>0x013B Artist (ASCII).</summary>
    public static readonly ExifTag Artist = Define(ExifIfd.Primary, 0x013B, A, 0, "Artist");

    /// <summary>0x013E WhitePoint (RATIONAL, 2).</summary>
    public static readonly ExifTag WhitePoint = Define(ExifIfd.Primary, 0x013E, R, 2, "WhitePoint");

    /// <summary>0x013F PrimaryChromaticities (RATIONAL, 6).</summary>
    public static readonly ExifTag PrimaryChromaticities = Define(ExifIfd.Primary, 0x013F, R, 6, "PrimaryChromaticities");

    /// <summary>0x0201 JPEGInterchangeFormat (LONG, 1): managed by the profile through the thumbnail.</summary>
    public static readonly ExifTag JpegInterchangeFormat = Define(ExifIfd.Primary, 0x0201, L, 1, "JPEGInterchangeFormat");

    /// <summary>0x0202 JPEGInterchangeFormatLength (LONG, 1): managed by the profile through the thumbnail.</summary>
    public static readonly ExifTag JpegInterchangeFormatLength = Define(ExifIfd.Primary, 0x0202, L, 1, "JPEGInterchangeFormatLength");

    /// <summary>0x0211 YCbCrCoefficients (RATIONAL, 3).</summary>
    public static readonly ExifTag YCbCrCoefficients = Define(ExifIfd.Primary, 0x0211, R, 3, "YCbCrCoefficients");

    /// <summary>0x0212 YCbCrSubSampling (SHORT, 2).</summary>
    public static readonly ExifTag YCbCrSubSampling = Define(ExifIfd.Primary, 0x0212, S, 2, "YCbCrSubSampling");

    /// <summary>0x0213 YCbCrPositioning (SHORT, 1).</summary>
    public static readonly ExifTag YCbCrPositioning = Define(ExifIfd.Primary, 0x0213, S, 1, "YCbCrPositioning");

    /// <summary>0x0214 ReferenceBlackWhite (RATIONAL, 6).</summary>
    public static readonly ExifTag ReferenceBlackWhite = Define(ExifIfd.Primary, 0x0214, R, 6, "ReferenceBlackWhite");

    /// <summary>0x8298 Copyright (ASCII).</summary>
    public static readonly ExifTag Copyright = Define(ExifIfd.Primary, 0x8298, A, 0, "Copyright");

    /// <summary>0x8769 Exif IFD Pointer (LONG, 1): managed by the profile.</summary>
    public static readonly ExifTag ExifIfdPointer = Define(ExifIfd.Primary, 0x8769, L, 1, "ExifIFDPointer");

    /// <summary>0x8825 GPS Info IFD Pointer (LONG, 1): managed by the profile.</summary>
    public static readonly ExifTag GpsIfdPointer = Define(ExifIfd.Primary, 0x8825, L, 1, "GPSInfoIFDPointer");

    // ---- EXIF IFD (tables 7 and 8) ----

    /// <summary>0x829A ExposureTime (RATIONAL, 1), in seconds.</summary>
    public static readonly ExifTag ExposureTime = Define(ExifIfd.Exif, 0x829A, R, 1, "ExposureTime");

    /// <summary>0x829D FNumber (RATIONAL, 1).</summary>
    public static readonly ExifTag FNumber = Define(ExifIfd.Exif, 0x829D, R, 1, "FNumber");

    /// <summary>0x8822 ExposureProgram (SHORT, 1).</summary>
    public static readonly ExifTag ExposureProgram = Define(ExifIfd.Exif, 0x8822, S, 1, "ExposureProgram");

    /// <summary>0x8824 SpectralSensitivity (ASCII).</summary>
    public static readonly ExifTag SpectralSensitivity = Define(ExifIfd.Exif, 0x8824, A, 0, "SpectralSensitivity");

    /// <summary>0x8827 PhotographicSensitivity (SHORT, any), the ISO speed.</summary>
    public static readonly ExifTag PhotographicSensitivity = Define(ExifIfd.Exif, 0x8827, S, 0, "PhotographicSensitivity");

    /// <summary>0x8828 OECF (UNDEFINED).</summary>
    public static readonly ExifTag Oecf = Define(ExifIfd.Exif, 0x8828, U, 0, "OECF");

    /// <summary>0x8830 SensitivityType (SHORT, 1).</summary>
    public static readonly ExifTag SensitivityType = Define(ExifIfd.Exif, 0x8830, S, 1, "SensitivityType");

    /// <summary>0x8831 StandardOutputSensitivity (LONG, 1).</summary>
    public static readonly ExifTag StandardOutputSensitivity = Define(ExifIfd.Exif, 0x8831, L, 1, "StandardOutputSensitivity");

    /// <summary>0x8832 RecommendedExposureIndex (LONG, 1).</summary>
    public static readonly ExifTag RecommendedExposureIndex = Define(ExifIfd.Exif, 0x8832, L, 1, "RecommendedExposureIndex");

    /// <summary>0x8833 ISOSpeed (LONG, 1).</summary>
    public static readonly ExifTag IsoSpeed = Define(ExifIfd.Exif, 0x8833, L, 1, "ISOSpeed");

    /// <summary>0x8834 ISOSpeedLatitudeyyy (LONG, 1).</summary>
    public static readonly ExifTag IsoSpeedLatitudeYyy = Define(ExifIfd.Exif, 0x8834, L, 1, "ISOSpeedLatitudeyyy");

    /// <summary>0x8835 ISOSpeedLatitudezzz (LONG, 1).</summary>
    public static readonly ExifTag IsoSpeedLatitudeZzz = Define(ExifIfd.Exif, 0x8835, L, 1, "ISOSpeedLatitudezzz");

    /// <summary>0x9000 ExifVersion (UNDEFINED, 4).</summary>
    public static readonly ExifTag ExifVersion = Define(ExifIfd.Exif, 0x9000, U, 4, "ExifVersion");

    /// <summary>0x9003 DateTimeOriginal (ASCII, 20).</summary>
    public static readonly ExifTag DateTimeOriginal = Define(ExifIfd.Exif, 0x9003, A, 20, "DateTimeOriginal");

    /// <summary>0x9004 DateTimeDigitized (ASCII, 20).</summary>
    public static readonly ExifTag DateTimeDigitized = Define(ExifIfd.Exif, 0x9004, A, 20, "DateTimeDigitized");

    /// <summary>0x9010 OffsetTime (ASCII, 7).</summary>
    public static readonly ExifTag OffsetTime = Define(ExifIfd.Exif, 0x9010, A, 7, "OffsetTime");

    /// <summary>0x9011 OffsetTimeOriginal (ASCII, 7).</summary>
    public static readonly ExifTag OffsetTimeOriginal = Define(ExifIfd.Exif, 0x9011, A, 7, "OffsetTimeOriginal");

    /// <summary>0x9012 OffsetTimeDigitized (ASCII, 7).</summary>
    public static readonly ExifTag OffsetTimeDigitized = Define(ExifIfd.Exif, 0x9012, A, 7, "OffsetTimeDigitized");

    /// <summary>0x9101 ComponentsConfiguration (UNDEFINED, 4).</summary>
    public static readonly ExifTag ComponentsConfiguration = Define(ExifIfd.Exif, 0x9101, U, 4, "ComponentsConfiguration");

    /// <summary>0x9102 CompressedBitsPerPixel (RATIONAL, 1).</summary>
    public static readonly ExifTag CompressedBitsPerPixel = Define(ExifIfd.Exif, 0x9102, R, 1, "CompressedBitsPerPixel");

    /// <summary>0x9201 ShutterSpeedValue (SRATIONAL, 1), APEX.</summary>
    public static readonly ExifTag ShutterSpeedValue = Define(ExifIfd.Exif, 0x9201, SR, 1, "ShutterSpeedValue");

    /// <summary>0x9202 ApertureValue (RATIONAL, 1), APEX.</summary>
    public static readonly ExifTag ApertureValue = Define(ExifIfd.Exif, 0x9202, R, 1, "ApertureValue");

    /// <summary>0x9203 BrightnessValue (SRATIONAL, 1), APEX.</summary>
    public static readonly ExifTag BrightnessValue = Define(ExifIfd.Exif, 0x9203, SR, 1, "BrightnessValue");

    /// <summary>0x9204 ExposureBiasValue (SRATIONAL, 1), APEX.</summary>
    public static readonly ExifTag ExposureBiasValue = Define(ExifIfd.Exif, 0x9204, SR, 1, "ExposureBiasValue");

    /// <summary>0x9205 MaxApertureValue (RATIONAL, 1), APEX.</summary>
    public static readonly ExifTag MaxApertureValue = Define(ExifIfd.Exif, 0x9205, R, 1, "MaxApertureValue");

    /// <summary>0x9206 SubjectDistance (RATIONAL, 1), in metres.</summary>
    public static readonly ExifTag SubjectDistance = Define(ExifIfd.Exif, 0x9206, R, 1, "SubjectDistance");

    /// <summary>0x9207 MeteringMode (SHORT, 1).</summary>
    public static readonly ExifTag MeteringMode = Define(ExifIfd.Exif, 0x9207, S, 1, "MeteringMode");

    /// <summary>0x9208 LightSource (SHORT, 1).</summary>
    public static readonly ExifTag LightSource = Define(ExifIfd.Exif, 0x9208, S, 1, "LightSource");

    /// <summary>0x9209 Flash (SHORT, 1).</summary>
    public static readonly ExifTag Flash = Define(ExifIfd.Exif, 0x9209, S, 1, "Flash");

    /// <summary>0x920A FocalLength (RATIONAL, 1), in millimetres.</summary>
    public static readonly ExifTag FocalLength = Define(ExifIfd.Exif, 0x920A, R, 1, "FocalLength");

    /// <summary>0x9214 SubjectArea (SHORT, 2 to 4).</summary>
    public static readonly ExifTag SubjectArea = Define(ExifIfd.Exif, 0x9214, S, 0, "SubjectArea");

    /// <summary>0x927C MakerNote (UNDEFINED): kept as opaque bytes, at its original offset where possible.</summary>
    public static readonly ExifTag MakerNote = Define(ExifIfd.Exif, 0x927C, U, 0, "MakerNote");

    /// <summary>0x9286 UserComment (UNDEFINED): an 8-byte character code, then the text.</summary>
    public static readonly ExifTag UserComment = Define(ExifIfd.Exif, 0x9286, U, 0, "UserComment");

    /// <summary>0x9290 SubSecTime (ASCII).</summary>
    public static readonly ExifTag SubSecTime = Define(ExifIfd.Exif, 0x9290, A, 0, "SubSecTime");

    /// <summary>0x9291 SubSecTimeOriginal (ASCII).</summary>
    public static readonly ExifTag SubSecTimeOriginal = Define(ExifIfd.Exif, 0x9291, A, 0, "SubSecTimeOriginal");

    /// <summary>0x9292 SubSecTimeDigitized (ASCII).</summary>
    public static readonly ExifTag SubSecTimeDigitized = Define(ExifIfd.Exif, 0x9292, A, 0, "SubSecTimeDigitized");

    /// <summary>0x9400 Temperature (SRATIONAL, 1), in degrees Celsius.</summary>
    public static readonly ExifTag Temperature = Define(ExifIfd.Exif, 0x9400, SR, 1, "Temperature");

    /// <summary>0x9401 Humidity (RATIONAL, 1), in percent.</summary>
    public static readonly ExifTag Humidity = Define(ExifIfd.Exif, 0x9401, R, 1, "Humidity");

    /// <summary>0x9402 Pressure (RATIONAL, 1), in hectopascal.</summary>
    public static readonly ExifTag Pressure = Define(ExifIfd.Exif, 0x9402, R, 1, "Pressure");

    /// <summary>0x9403 WaterDepth (SRATIONAL, 1), in metres.</summary>
    public static readonly ExifTag WaterDepth = Define(ExifIfd.Exif, 0x9403, SR, 1, "WaterDepth");

    /// <summary>0x9404 Acceleration (RATIONAL, 1), in milligal.</summary>
    public static readonly ExifTag Acceleration = Define(ExifIfd.Exif, 0x9404, R, 1, "Acceleration");

    /// <summary>0x9405 CameraElevationAngle (SRATIONAL, 1), in degrees.</summary>
    public static readonly ExifTag CameraElevationAngle = Define(ExifIfd.Exif, 0x9405, SR, 1, "CameraElevationAngle");

    /// <summary>0xA000 FlashpixVersion (UNDEFINED, 4).</summary>
    public static readonly ExifTag FlashpixVersion = Define(ExifIfd.Exif, 0xA000, U, 4, "FlashpixVersion");

    /// <summary>0xA001 ColorSpace (SHORT, 1): 1 is sRGB, 0xFFFF uncalibrated.</summary>
    public static readonly ExifTag ColorSpace = Define(ExifIfd.Exif, 0xA001, S, 1, "ColorSpace");

    /// <summary>0xA002 PixelXDimension (SHORT or LONG, 1).</summary>
    public static readonly ExifTag PixelXDimension = Define(ExifIfd.Exif, 0xA002, S, 1, "PixelXDimension", L);

    /// <summary>0xA003 PixelYDimension (SHORT or LONG, 1).</summary>
    public static readonly ExifTag PixelYDimension = Define(ExifIfd.Exif, 0xA003, S, 1, "PixelYDimension", L);

    /// <summary>0xA004 RelatedSoundFile (ASCII, 13).</summary>
    public static readonly ExifTag RelatedSoundFile = Define(ExifIfd.Exif, 0xA004, A, 13, "RelatedSoundFile");

    /// <summary>0xA005 Interoperability IFD Pointer (LONG, 1): managed by the profile.</summary>
    public static readonly ExifTag InteroperabilityIfdPointer = Define(ExifIfd.Exif, 0xA005, L, 1, "InteroperabilityIFDPointer");

    /// <summary>0xA20B FlashEnergy (RATIONAL, 1).</summary>
    public static readonly ExifTag FlashEnergy = Define(ExifIfd.Exif, 0xA20B, R, 1, "FlashEnergy");

    /// <summary>0xA20C SpatialFrequencyResponse (UNDEFINED).</summary>
    public static readonly ExifTag SpatialFrequencyResponse = Define(ExifIfd.Exif, 0xA20C, U, 0, "SpatialFrequencyResponse");

    /// <summary>0xA20E FocalPlaneXResolution (RATIONAL, 1).</summary>
    public static readonly ExifTag FocalPlaneXResolution = Define(ExifIfd.Exif, 0xA20E, R, 1, "FocalPlaneXResolution");

    /// <summary>0xA20F FocalPlaneYResolution (RATIONAL, 1).</summary>
    public static readonly ExifTag FocalPlaneYResolution = Define(ExifIfd.Exif, 0xA20F, R, 1, "FocalPlaneYResolution");

    /// <summary>0xA210 FocalPlaneResolutionUnit (SHORT, 1).</summary>
    public static readonly ExifTag FocalPlaneResolutionUnit = Define(ExifIfd.Exif, 0xA210, S, 1, "FocalPlaneResolutionUnit");

    /// <summary>0xA214 SubjectLocation (SHORT, 2).</summary>
    public static readonly ExifTag SubjectLocation = Define(ExifIfd.Exif, 0xA214, S, 2, "SubjectLocation");

    /// <summary>0xA215 ExposureIndex (RATIONAL, 1).</summary>
    public static readonly ExifTag ExposureIndex = Define(ExifIfd.Exif, 0xA215, R, 1, "ExposureIndex");

    /// <summary>0xA217 SensingMethod (SHORT, 1).</summary>
    public static readonly ExifTag SensingMethod = Define(ExifIfd.Exif, 0xA217, S, 1, "SensingMethod");

    /// <summary>0xA300 FileSource (UNDEFINED, 1).</summary>
    public static readonly ExifTag FileSource = Define(ExifIfd.Exif, 0xA300, U, 1, "FileSource");

    /// <summary>0xA301 SceneType (UNDEFINED, 1).</summary>
    public static readonly ExifTag SceneType = Define(ExifIfd.Exif, 0xA301, U, 1, "SceneType");

    /// <summary>0xA302 CFAPattern (UNDEFINED).</summary>
    public static readonly ExifTag CfaPattern = Define(ExifIfd.Exif, 0xA302, U, 0, "CFAPattern");

    /// <summary>0xA401 CustomRendered (SHORT, 1).</summary>
    public static readonly ExifTag CustomRendered = Define(ExifIfd.Exif, 0xA401, S, 1, "CustomRendered");

    /// <summary>0xA402 ExposureMode (SHORT, 1).</summary>
    public static readonly ExifTag ExposureMode = Define(ExifIfd.Exif, 0xA402, S, 1, "ExposureMode");

    /// <summary>0xA403 WhiteBalance (SHORT, 1).</summary>
    public static readonly ExifTag WhiteBalance = Define(ExifIfd.Exif, 0xA403, S, 1, "WhiteBalance");

    /// <summary>0xA404 DigitalZoomRatio (RATIONAL, 1).</summary>
    public static readonly ExifTag DigitalZoomRatio = Define(ExifIfd.Exif, 0xA404, R, 1, "DigitalZoomRatio");

    /// <summary>0xA405 FocalLengthIn35mmFilm (SHORT, 1).</summary>
    public static readonly ExifTag FocalLengthIn35mmFilm = Define(ExifIfd.Exif, 0xA405, S, 1, "FocalLengthIn35mmFilm");

    /// <summary>0xA406 SceneCaptureType (SHORT, 1).</summary>
    public static readonly ExifTag SceneCaptureType = Define(ExifIfd.Exif, 0xA406, S, 1, "SceneCaptureType");

    /// <summary>0xA407 GainControl (SHORT, 1).</summary>
    public static readonly ExifTag GainControl = Define(ExifIfd.Exif, 0xA407, S, 1, "GainControl");

    /// <summary>0xA408 Contrast (SHORT, 1).</summary>
    public static readonly ExifTag Contrast = Define(ExifIfd.Exif, 0xA408, S, 1, "Contrast");

    /// <summary>0xA409 Saturation (SHORT, 1).</summary>
    public static readonly ExifTag Saturation = Define(ExifIfd.Exif, 0xA409, S, 1, "Saturation");

    /// <summary>0xA40A Sharpness (SHORT, 1).</summary>
    public static readonly ExifTag Sharpness = Define(ExifIfd.Exif, 0xA40A, S, 1, "Sharpness");

    /// <summary>0xA40B DeviceSettingDescription (UNDEFINED).</summary>
    public static readonly ExifTag DeviceSettingDescription = Define(ExifIfd.Exif, 0xA40B, U, 0, "DeviceSettingDescription");

    /// <summary>0xA40C SubjectDistanceRange (SHORT, 1).</summary>
    public static readonly ExifTag SubjectDistanceRange = Define(ExifIfd.Exif, 0xA40C, S, 1, "SubjectDistanceRange");

    /// <summary>0xA420 ImageUniqueID (ASCII, 33).</summary>
    public static readonly ExifTag ImageUniqueId = Define(ExifIfd.Exif, 0xA420, A, 33, "ImageUniqueID");

    /// <summary>0xA430 CameraOwnerName (ASCII).</summary>
    public static readonly ExifTag CameraOwnerName = Define(ExifIfd.Exif, 0xA430, A, 0, "CameraOwnerName");

    /// <summary>0xA431 BodySerialNumber (ASCII).</summary>
    public static readonly ExifTag BodySerialNumber = Define(ExifIfd.Exif, 0xA431, A, 0, "BodySerialNumber");

    /// <summary>0xA432 LensSpecification (RATIONAL, 4).</summary>
    public static readonly ExifTag LensSpecification = Define(ExifIfd.Exif, 0xA432, R, 4, "LensSpecification");

    /// <summary>0xA433 LensMake (ASCII).</summary>
    public static readonly ExifTag LensMake = Define(ExifIfd.Exif, 0xA433, A, 0, "LensMake");

    /// <summary>0xA434 LensModel (ASCII).</summary>
    public static readonly ExifTag LensModel = Define(ExifIfd.Exif, 0xA434, A, 0, "LensModel");

    /// <summary>0xA435 LensSerialNumber (ASCII).</summary>
    public static readonly ExifTag LensSerialNumber = Define(ExifIfd.Exif, 0xA435, A, 0, "LensSerialNumber");

    /// <summary>0xA436 ImageTitle (ASCII or UTF-8; EXIF 3.0).</summary>
    public static readonly ExifTag ImageTitle = Define(ExifIfd.Exif, 0xA436, A, 0, "ImageTitle");

    /// <summary>0xA437 Photographer (ASCII or UTF-8; EXIF 3.0).</summary>
    public static readonly ExifTag Photographer = Define(ExifIfd.Exif, 0xA437, A, 0, "Photographer");

    /// <summary>0xA438 ImageEditor (ASCII or UTF-8; EXIF 3.0).</summary>
    public static readonly ExifTag ImageEditor = Define(ExifIfd.Exif, 0xA438, A, 0, "ImageEditor");

    /// <summary>0xA439 CameraFirmware (ASCII or UTF-8; EXIF 3.0).</summary>
    public static readonly ExifTag CameraFirmware = Define(ExifIfd.Exif, 0xA439, A, 0, "CameraFirmware");

    /// <summary>0xA43A RAWDevelopingSoftware (ASCII or UTF-8; EXIF 3.0).</summary>
    public static readonly ExifTag RawDevelopingSoftware = Define(ExifIfd.Exif, 0xA43A, A, 0, "RAWDevelopingSoftware");

    /// <summary>0xA43B ImageEditingSoftware (ASCII or UTF-8; EXIF 3.0).</summary>
    public static readonly ExifTag ImageEditingSoftware = Define(ExifIfd.Exif, 0xA43B, A, 0, "ImageEditingSoftware");

    /// <summary>0xA43C MetadataEditingSoftware (ASCII or UTF-8; EXIF 3.0).</summary>
    public static readonly ExifTag MetadataEditingSoftware = Define(ExifIfd.Exif, 0xA43C, A, 0, "MetadataEditingSoftware");

    /// <summary>0xA460 CompositeImage (SHORT, 1).</summary>
    public static readonly ExifTag CompositeImage = Define(ExifIfd.Exif, 0xA460, S, 1, "CompositeImage");

    /// <summary>0xA461 SourceImageNumberOfCompositeImage (SHORT, 2).</summary>
    public static readonly ExifTag SourceImageNumberOfCompositeImage = Define(ExifIfd.Exif, 0xA461, S, 2, "SourceImageNumberOfCompositeImage");

    /// <summary>0xA462 SourceExposureTimesOfCompositeImage (UNDEFINED).</summary>
    public static readonly ExifTag SourceExposureTimesOfCompositeImage = Define(ExifIfd.Exif, 0xA462, U, 0, "SourceExposureTimesOfCompositeImage");

    /// <summary>0xA500 Gamma (RATIONAL, 1).</summary>
    public static readonly ExifTag Gamma = Define(ExifIfd.Exif, 0xA500, R, 1, "Gamma");

    // ---- GPS IFD (table 9) ----

    /// <summary>0x0000 GPSVersionID (BYTE, 4).</summary>
    public static readonly ExifTag GpsVersionId = Define(ExifIfd.Gps, 0x0000, B, 4, "GPSVersionID");

    /// <summary>0x0001 GPSLatitudeRef (ASCII, 2): "N" or "S".</summary>
    public static readonly ExifTag GpsLatitudeRef = Define(ExifIfd.Gps, 0x0001, A, 2, "GPSLatitudeRef");

    /// <summary>0x0002 GPSLatitude (RATIONAL, 3): degrees, minutes, seconds.</summary>
    public static readonly ExifTag GpsLatitude = Define(ExifIfd.Gps, 0x0002, R, 3, "GPSLatitude");

    /// <summary>0x0003 GPSLongitudeRef (ASCII, 2): "E" or "W".</summary>
    public static readonly ExifTag GpsLongitudeRef = Define(ExifIfd.Gps, 0x0003, A, 2, "GPSLongitudeRef");

    /// <summary>0x0004 GPSLongitude (RATIONAL, 3): degrees, minutes, seconds.</summary>
    public static readonly ExifTag GpsLongitude = Define(ExifIfd.Gps, 0x0004, R, 3, "GPSLongitude");

    /// <summary>0x0005 GPSAltitudeRef (BYTE, 1): 0 above sea level, 1 below.</summary>
    public static readonly ExifTag GpsAltitudeRef = Define(ExifIfd.Gps, 0x0005, B, 1, "GPSAltitudeRef");

    /// <summary>0x0006 GPSAltitude (RATIONAL, 1), in metres.</summary>
    public static readonly ExifTag GpsAltitude = Define(ExifIfd.Gps, 0x0006, R, 1, "GPSAltitude");

    /// <summary>0x0007 GPSTimeStamp (RATIONAL, 3): hours, minutes, seconds, UTC.</summary>
    public static readonly ExifTag GpsTimeStamp = Define(ExifIfd.Gps, 0x0007, R, 3, "GPSTimeStamp");

    /// <summary>0x0008 GPSSatellites (ASCII).</summary>
    public static readonly ExifTag GpsSatellites = Define(ExifIfd.Gps, 0x0008, A, 0, "GPSSatellites");

    /// <summary>0x0009 GPSStatus (ASCII, 2).</summary>
    public static readonly ExifTag GpsStatus = Define(ExifIfd.Gps, 0x0009, A, 2, "GPSStatus");

    /// <summary>0x000A GPSMeasureMode (ASCII, 2).</summary>
    public static readonly ExifTag GpsMeasureMode = Define(ExifIfd.Gps, 0x000A, A, 2, "GPSMeasureMode");

    /// <summary>0x000B GPSDOP (RATIONAL, 1).</summary>
    public static readonly ExifTag GpsDop = Define(ExifIfd.Gps, 0x000B, R, 1, "GPSDOP");

    /// <summary>0x000C GPSSpeedRef (ASCII, 2).</summary>
    public static readonly ExifTag GpsSpeedRef = Define(ExifIfd.Gps, 0x000C, A, 2, "GPSSpeedRef");

    /// <summary>0x000D GPSSpeed (RATIONAL, 1).</summary>
    public static readonly ExifTag GpsSpeed = Define(ExifIfd.Gps, 0x000D, R, 1, "GPSSpeed");

    /// <summary>0x000E GPSTrackRef (ASCII, 2).</summary>
    public static readonly ExifTag GpsTrackRef = Define(ExifIfd.Gps, 0x000E, A, 2, "GPSTrackRef");

    /// <summary>0x000F GPSTrack (RATIONAL, 1).</summary>
    public static readonly ExifTag GpsTrack = Define(ExifIfd.Gps, 0x000F, R, 1, "GPSTrack");

    /// <summary>0x0010 GPSImgDirectionRef (ASCII, 2).</summary>
    public static readonly ExifTag GpsImgDirectionRef = Define(ExifIfd.Gps, 0x0010, A, 2, "GPSImgDirectionRef");

    /// <summary>0x0011 GPSImgDirection (RATIONAL, 1).</summary>
    public static readonly ExifTag GpsImgDirection = Define(ExifIfd.Gps, 0x0011, R, 1, "GPSImgDirection");

    /// <summary>0x0012 GPSMapDatum (ASCII).</summary>
    public static readonly ExifTag GpsMapDatum = Define(ExifIfd.Gps, 0x0012, A, 0, "GPSMapDatum");

    /// <summary>0x0013 GPSDestLatitudeRef (ASCII, 2).</summary>
    public static readonly ExifTag GpsDestLatitudeRef = Define(ExifIfd.Gps, 0x0013, A, 2, "GPSDestLatitudeRef");

    /// <summary>0x0014 GPSDestLatitude (RATIONAL, 3).</summary>
    public static readonly ExifTag GpsDestLatitude = Define(ExifIfd.Gps, 0x0014, R, 3, "GPSDestLatitude");

    /// <summary>0x0015 GPSDestLongitudeRef (ASCII, 2).</summary>
    public static readonly ExifTag GpsDestLongitudeRef = Define(ExifIfd.Gps, 0x0015, A, 2, "GPSDestLongitudeRef");

    /// <summary>0x0016 GPSDestLongitude (RATIONAL, 3).</summary>
    public static readonly ExifTag GpsDestLongitude = Define(ExifIfd.Gps, 0x0016, R, 3, "GPSDestLongitude");

    /// <summary>0x0017 GPSDestBearingRef (ASCII, 2).</summary>
    public static readonly ExifTag GpsDestBearingRef = Define(ExifIfd.Gps, 0x0017, A, 2, "GPSDestBearingRef");

    /// <summary>0x0018 GPSDestBearing (RATIONAL, 1).</summary>
    public static readonly ExifTag GpsDestBearing = Define(ExifIfd.Gps, 0x0018, R, 1, "GPSDestBearing");

    /// <summary>0x0019 GPSDestDistanceRef (ASCII, 2).</summary>
    public static readonly ExifTag GpsDestDistanceRef = Define(ExifIfd.Gps, 0x0019, A, 2, "GPSDestDistanceRef");

    /// <summary>0x001A GPSDestDistance (RATIONAL, 1).</summary>
    public static readonly ExifTag GpsDestDistance = Define(ExifIfd.Gps, 0x001A, R, 1, "GPSDestDistance");

    /// <summary>0x001B GPSProcessingMethod (UNDEFINED).</summary>
    public static readonly ExifTag GpsProcessingMethod = Define(ExifIfd.Gps, 0x001B, U, 0, "GPSProcessingMethod");

    /// <summary>0x001C GPSAreaInformation (UNDEFINED).</summary>
    public static readonly ExifTag GpsAreaInformation = Define(ExifIfd.Gps, 0x001C, U, 0, "GPSAreaInformation");

    /// <summary>0x001D GPSDateStamp (ASCII, 11): "YYYY:MM:DD".</summary>
    public static readonly ExifTag GpsDateStamp = Define(ExifIfd.Gps, 0x001D, A, 11, "GPSDateStamp");

    /// <summary>0x001E GPSDifferential (SHORT, 1).</summary>
    public static readonly ExifTag GpsDifferential = Define(ExifIfd.Gps, 0x001E, S, 1, "GPSDifferential");

    /// <summary>0x001F GPSHPositioningError (RATIONAL, 1), in metres.</summary>
    public static readonly ExifTag GpsHPositioningError = Define(ExifIfd.Gps, 0x001F, R, 1, "GPSHPositioningError");

    // ---- Interoperability IFD (table 10 and the camera file system rule) ----

    /// <summary>0x0001 InteroperabilityIndex (ASCII, 4), e.g. "R98".</summary>
    public static readonly ExifTag InteroperabilityIndex = Define(ExifIfd.Interoperability, 0x0001, A, 4, "InteroperabilityIndex");

    /// <summary>0x0002 InteroperabilityVersion (UNDEFINED, 4).</summary>
    public static readonly ExifTag InteroperabilityVersion = Define(ExifIfd.Interoperability, 0x0002, U, 4, "InteroperabilityVersion");

    /// <summary>0x1000 RelatedImageFileFormat (ASCII).</summary>
    public static readonly ExifTag RelatedImageFileFormat = Define(ExifIfd.Interoperability, 0x1000, A, 0, "RelatedImageFileFormat");

    /// <summary>0x1001 RelatedImageWidth (SHORT or LONG, 1).</summary>
    public static readonly ExifTag RelatedImageWidth = Define(ExifIfd.Interoperability, 0x1001, S, 1, "RelatedImageWidth", L);

    /// <summary>0x1002 RelatedImageLength (SHORT or LONG, 1).</summary>
    public static readonly ExifTag RelatedImageLength = Define(ExifIfd.Interoperability, 0x1002, S, 1, "RelatedImageLength", L);

    // ---- IFD1: the same TIFF tags, for the thumbnail ----

    /// <summary>The IFD0 tag of the same number, in IFD1 (the thumbnail's directory).</summary>
    /// <exception cref="ArgumentException">The tag is not an IFD0 tag.</exception>
    public static ExifTag ForThumbnail(ExifTag primary)
    {
        ArgumentNullException.ThrowIfNull(primary);
        if (primary.Ifd != ExifIfd.Primary)
        {
            throw new ArgumentException("Only IFD0 tags have IFD1 counterparts.", nameof(primary));
        }

        return Find(ExifIfd.Thumbnail, primary.Id) ?? new ExifTag(ExifIfd.Thumbnail, primary.Id, primary.Type, primary.Count, primary.Name, primary.AlternateType);
    }
}
