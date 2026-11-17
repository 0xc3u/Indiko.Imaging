using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Indiko.Imaging.Processing;
using System.Diagnostics.CodeAnalysis;

namespace Indiko.Imaging.Metadata;

/// <summary>One field of an EXIF block.</summary>
/// <param name="Tag">The tag, with the directory it belongs in.</param>
/// <param name="Value">The value.</param>
public readonly record struct ExifEntry(ExifTag Tag, ExifValue Value);

/// <summary>
/// An EXIF block (CIPA DC-008, a TIFF 6.0 structure) as typed fields: IFD0, IFD1 with its
/// thumbnail, the EXIF, GPS and interoperability IFDs. Every field is kept, including tags this
/// library does not know; <see cref="ToBytes"/> writes them back.
/// </summary>
/// <remarks>
/// <para>
/// A profile that has not been changed since it was parsed writes back exactly the bytes it was
/// read from. A changed profile is laid out anew in its byte order (<see cref="BigEndian"/>):
/// IFD0, the EXIF, interoperability and GPS IFDs, IFD1, each followed by its values, then the
/// thumbnail. The directory pointers (0x8769, 0x8825, 0xA005) and the thumbnail's offset and
/// length (0x0201, 0x0202, or the strips of an uncompressed thumbnail) are written by the
/// profile and cannot be set.
/// </para>
/// <para>
/// The MakerNote is opaque, and makers' notes often hold offsets counted from the start of the
/// TIFF header. So that those stay valid, a MakerNote that was read and not replaced keeps its
/// original offset: everything else is laid out around it. A replaced MakerNote is placed like
/// any other value. Other unknown tags whose values are offsets (private sub-directories, for
/// example) are kept as numbers, and point to the wrong place once the layout changes.
/// </para>
/// </remarks>
public sealed class ExifProfile
{
    private const ushort ExifPointer = 0x8769;
    private const ushort GpsPointer = 0x8825;
    private const ushort InteropPointer = 0xA005;
    private const ushort ThumbnailOffset = 0x0201;
    private const ushort ThumbnailLength = 0x0202;
    private const ushort StripOffsetsId = 0x0111;
    private const ushort StripByteCountsId = 0x0117;
    private const ushort RowsPerStripId = 0x0116;

    private readonly SortedDictionary<int, ExifEntry> _entries = [];
    private byte[]? _original;
    private bool _bigEndian;
    private byte[]? _thumbnail;
    private bool _thumbnailIsStrip;
    private ExifValue? _pinnedMakerNote;
    private long _makerNoteOffset = -1;

    /// <summary>An empty profile, little-endian.</summary>
    public ExifProfile()
    {
    }

    /// <summary>Whether the block is written big-endian ("MM") rather than little-endian ("II").</summary>
    public bool BigEndian
    {
        get => _bigEndian;
        set
        {
            if (value != _bigEndian)
            {
                _bigEndian = value;
                _original = null;
            }
        }
    }

    /// <summary>Every field, ordered by directory and tag number.</summary>
    public IEnumerable<ExifEntry> Entries => _entries.Values;

    /// <summary>Whether the profile has no fields and no thumbnail.</summary>
    public bool IsEmpty => _entries.Count == 0 && _thumbnail is null;

    /// <summary>Whether parsing skipped damaged fields or directories (only possible when damage is tolerated).</summary>
    public bool HadDamage { get; private set; }

    // ---------------- generic access ----------------

    /// <summary>The value of <paramref name="tag"/>, or null.</summary>
    public ExifValue? GetValue(ExifTag tag)
    {
        ArgumentNullException.ThrowIfNull(tag);
        return _entries.TryGetValue(ExifTag.Key(tag.Ifd, tag.Id), out var entry) ? entry.Value : null;
    }

    /// <summary>The value of tag <paramref name="id"/> in <paramref name="ifd"/>, or null.</summary>
    public ExifValue? GetValue(ExifIfd ifd, ushort id) =>
        _entries.TryGetValue(ExifTag.Key(ifd, id), out var entry) ? entry.Value : null;

    /// <summary>Set or replace the value of <paramref name="tag"/>.</summary>
    /// <exception cref="ArgumentException">
    /// The tag is managed by the profile (a directory pointer or the thumbnail's location), the
    /// value's type is not one the specification allows for it, or its count is not the fixed one.
    /// </exception>
    public void SetValue(ExifTag tag, ExifValue value)
    {
        ArgumentNullException.ThrowIfNull(tag);
        ArgumentNullException.ThrowIfNull(value);
        if (IsManaged(tag.Ifd, tag.Id))
        {
            throw new ArgumentException($"{tag.Name} is written by the profile and cannot be set.", nameof(tag));
        }

        if (!tag.Allows(value.Type))
        {
            throw new ArgumentException($"{tag.Name} takes {tag.Type}, not {value.Type}.", nameof(value));
        }

        if (tag.Count > 0 && value.Count != tag.Count && value.Type is not (ExifDataType.Ascii or ExifDataType.Utf8))
        {
            throw new ArgumentException($"{tag.Name} takes {tag.Count} values, not {value.Count}.", nameof(value));
        }

        _entries[ExifTag.Key(tag.Ifd, tag.Id)] = new ExifEntry(tag, value);
        _original = null;
    }

    /// <summary>Remove <paramref name="tag"/>. Returns whether it was there.</summary>
    public bool Remove(ExifTag tag)
    {
        ArgumentNullException.ThrowIfNull(tag);
        var removed = _entries.Remove(ExifTag.Key(tag.Ifd, tag.Id));
        if (removed)
        {
            _original = null;
        }

        return removed;
    }

    /// <summary>Remove every field of <paramref name="ifd"/> (for <see cref="ExifIfd.Thumbnail"/>, the thumbnail too).</summary>
    public void RemoveIfd(ExifIfd ifd)
    {
        foreach (var key in _entries.Keys.Where(k => (ExifIfd)(k >> 16) == ifd).ToList())
        {
            _entries.Remove(key);
        }

        if (ifd == ExifIfd.Thumbnail)
        {
            _thumbnail = null;
        }

        _original = null;
    }

    /// <summary>A deep copy.</summary>
    public ExifProfile Clone()
    {
        var copy = new ExifProfile
        {
            _original = _original,
            _bigEndian = _bigEndian,
            _thumbnail = _thumbnail,
            _thumbnailIsStrip = _thumbnailIsStrip,
            _pinnedMakerNote = _pinnedMakerNote,
            _makerNoteOffset = _makerNoteOffset,
            HadDamage = HadDamage,
        };
        foreach (var (key, entry) in _entries)
        {
            copy._entries[key] = entry;
        }

        return copy;
    }

    private static bool IsManaged(ExifIfd ifd, ushort id) => (ifd, id) switch
    {
        (ExifIfd.Primary, ExifPointer or GpsPointer) => true,
        (ExifIfd.Exif, InteropPointer) => true,
        (ExifIfd.Thumbnail, ThumbnailOffset or ThumbnailLength or StripOffsetsId or StripByteCountsId) => true,
        _ => false,
    };

    // ---------------- thumbnail ----------------

    /// <summary>
    /// The thumbnail's bytes: for a JPEG thumbnail (IFD1 JPEGInterchangeFormat) a complete JPEG
    /// file; for an uncompressed one, its strips joined. Null when there is none.
    /// </summary>
    public byte[]? GetThumbnail() => (byte[]?)_thumbnail?.Clone();

    /// <summary>Whether the thumbnail is a JPEG, as opposed to uncompressed strips.</summary>
    public bool HasJpegThumbnail => _thumbnail is not null && !_thumbnailIsStrip;

    /// <summary>
    /// Set a JPEG thumbnail, or remove the thumbnail and IFD1 with null. IFD1 gets Compression 6
    /// (JPEG) and a resolution of 72 per inch when it has no fields yet.
    /// </summary>
    /// <exception cref="ArgumentException">The bytes are not a JPEG file.</exception>
    public void SetThumbnail(byte[]? jpeg)
    {
        if (jpeg is null)
        {
            RemoveIfd(ExifIfd.Thumbnail);
            return;
        }

        if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8)
        {
            throw new ArgumentException("An EXIF thumbnail is a JPEG file.", nameof(jpeg));
        }

        foreach (var key in _entries.Keys.Where(k => (ExifIfd)(k >> 16) == ExifIfd.Thumbnail && (ushort)k is RowsPerStripId).ToList())
        {
            _entries.Remove(key);
        }

        _thumbnail = (byte[])jpeg.Clone();
        _thumbnailIsStrip = false;
        if (!_entries.Keys.Any(k => (ExifIfd)(k >> 16) == ExifIfd.Thumbnail))
        {
            SetValue(ExifTag.ForThumbnail(ExifTag.Compression), ExifValue.FromShorts(6));
            SetValue(ExifTag.ForThumbnail(ExifTag.XResolution), ExifValue.FromRationals(new Rational(72, 1)));
            SetValue(ExifTag.ForThumbnail(ExifTag.YResolution), ExifValue.FromRationals(new Rational(72, 1)));
            SetValue(ExifTag.ForThumbnail(ExifTag.ResolutionUnit), ExifValue.FromShorts(2));
        }
        else
        {
            SetValue(ExifTag.ForThumbnail(ExifTag.Compression), ExifValue.FromShorts(6));
        }

        _original = null;
    }

    // ---------------- typed accessors ----------------

    /// <summary>IFD0 Make: the camera's manufacturer.</summary>
    public string? Make { get => GetText(ExifTag.Make); set => SetText(ExifTag.Make, value); }

    /// <summary>IFD0 Model: the camera's model.</summary>
    public string? Model { get => GetText(ExifTag.Model); set => SetText(ExifTag.Model, value); }

    /// <summary>IFD0 Software.</summary>
    public string? Software { get => GetText(ExifTag.Software); set => SetText(ExifTag.Software, value); }

    /// <summary>IFD0 Artist.</summary>
    public string? Artist { get => GetText(ExifTag.Artist); set => SetText(ExifTag.Artist, value); }

    /// <summary>IFD0 Copyright.</summary>
    public string? Copyright { get => GetText(ExifTag.Copyright); set => SetText(ExifTag.Copyright, value); }

    /// <summary>IFD0 ImageDescription.</summary>
    public string? ImageDescription { get => GetText(ExifTag.ImageDescription); set => SetText(ExifTag.ImageDescription, value); }

    /// <summary>EXIF LensMake.</summary>
    public string? LensMake { get => GetText(ExifTag.LensMake); set => SetText(ExifTag.LensMake, value); }

    /// <summary>EXIF LensModel.</summary>
    public string? LensModel { get => GetText(ExifTag.LensModel); set => SetText(ExifTag.LensModel, value); }

    /// <summary>IFD0 Orientation; <see cref="ExifOrientation.Unknown"/> when absent or out of range. Setting Unknown removes it.</summary>
    public ExifOrientation Orientation
    {
        get => GetValue(ExifTag.Orientation)?.GetInteger() is { } v and >= 1 and <= 8 ? (ExifOrientation)v : ExifOrientation.Unknown;
        set
        {
            if (value == ExifOrientation.Unknown)
            {
                Remove(ExifTag.Orientation);
            }
            else
            {
                SetValue(ExifTag.Orientation, ExifValue.FromShorts((ushort)value));
            }
        }
    }

    /// <summary>IFD0 DateTime: when the file was last changed.</summary>
    public DateTime? DateTimeModified { get => GetDate(ExifTag.DateTime); set => SetDate(ExifTag.DateTime, value); }

    /// <summary>EXIF DateTimeOriginal: when the picture was taken.</summary>
    public DateTime? DateTimeOriginal { get => GetDate(ExifTag.DateTimeOriginal); set => SetDate(ExifTag.DateTimeOriginal, value); }

    /// <summary>EXIF DateTimeDigitized: when the picture was stored digitally.</summary>
    public DateTime? DateTimeDigitized { get => GetDate(ExifTag.DateTimeDigitized); set => SetDate(ExifTag.DateTimeDigitized, value); }

    /// <summary>EXIF ExposureTime, in seconds.</summary>
    public Rational? ExposureTime { get => GetValue(ExifTag.ExposureTime)?.GetRational(); set => SetRational(ExifTag.ExposureTime, value); }

    /// <summary>EXIF FNumber.</summary>
    public Rational? FNumber { get => GetValue(ExifTag.FNumber)?.GetRational(); set => SetRational(ExifTag.FNumber, value); }

    /// <summary>EXIF FocalLength, in millimetres.</summary>
    public Rational? FocalLength { get => GetValue(ExifTag.FocalLength)?.GetRational(); set => SetRational(ExifTag.FocalLength, value); }

    /// <summary>EXIF PhotographicSensitivity (the ISO speed), its first value.</summary>
    public int? IsoSpeed
    {
        get => (int?)GetValue(ExifTag.PhotographicSensitivity)?.GetInteger();
        set
        {
            if (value is null)
            {
                Remove(ExifTag.PhotographicSensitivity);
            }
            else
            {
                SetValue(ExifTag.PhotographicSensitivity, ExifValue.FromShorts((ushort)Math.Clamp(value.Value, 0, ushort.MaxValue)));
            }
        }
    }

    /// <summary>EXIF PixelXDimension: the width of the compressed image.</summary>
    public int? PixelXDimension { get => GetDimension(ExifTag.PixelXDimension); set => SetDimension(ExifTag.PixelXDimension, value); }

    /// <summary>EXIF PixelYDimension: the height of the compressed image.</summary>
    public int? PixelYDimension { get => GetDimension(ExifTag.PixelYDimension); set => SetDimension(ExifTag.PixelYDimension, value); }

    /// <summary>
    /// EXIF UserComment as text. Reading understands the ASCII, Unicode (UCS-2 in the block's byte
    /// order) and undefined character codes; writing uses ASCII when it suffices and Unicode otherwise.
    /// </summary>
    public string? UserComment
    {
        get
        {
            var value = GetValue(ExifTag.UserComment);
            if (value is null || value.Count < 8)
            {
                return null;
            }

            var data = value.Data;
            var code = data[..8];
            var text = data[8..];
            string result;
            if (code.SequenceEqual("UNICODE\0"u8))
            {
                result = (_bigEndian ? Encoding.BigEndianUnicode : Encoding.Unicode).GetString(text[..(text.Length & ~1)]);
            }
            else if (code.SequenceEqual("ASCII\0\0\0"u8) || code.IndexOfAnyExcept((byte)0) < 0)
            {
                result = Encoding.Latin1.GetString(text);
            }
            else
            {
                return null; // JIS or unknown: left to the caller through GetValue
            }

            return result.TrimEnd('\0', ' ');
        }

        set
        {
            if (value is null)
            {
                Remove(ExifTag.UserComment);
                return;
            }

            byte[] data;
            if (Ascii.IsValid(value))
            {
                data = [.. "ASCII\0\0\0"u8, .. Encoding.ASCII.GetBytes(value)];
            }
            else
            {
                data = [.. "UNICODE\0"u8, .. (_bigEndian ? Encoding.BigEndianUnicode : Encoding.Unicode).GetBytes(value)];
            }

            SetValue(ExifTag.UserComment, ExifValue.FromUndefined(data));
        }
    }

    /// <summary>GPS latitude in decimal degrees, north positive, from GPSLatitude and GPSLatitudeRef.</summary>
    public double? GpsLatitude
    {
        get => GetCoordinate(ExifTag.GpsLatitude, ExifTag.GpsLatitudeRef, 'S');
        set => SetCoordinate(ExifTag.GpsLatitude, ExifTag.GpsLatitudeRef, value, 90, "N", "S");
    }

    /// <summary>GPS longitude in decimal degrees, east positive, from GPSLongitude and GPSLongitudeRef.</summary>
    public double? GpsLongitude
    {
        get => GetCoordinate(ExifTag.GpsLongitude, ExifTag.GpsLongitudeRef, 'W');
        set => SetCoordinate(ExifTag.GpsLongitude, ExifTag.GpsLongitudeRef, value, 180, "E", "W");
    }

    /// <summary>GPS altitude in metres, negative below sea level, from GPSAltitude and GPSAltitudeRef.</summary>
    public double? GpsAltitude
    {
        get
        {
            var altitude = GetValue(ExifTag.GpsAltitude)?.GetDouble();
            if (altitude is not { } a || double.IsNaN(a))
            {
                return null;
            }

            return GetValue(ExifTag.GpsAltitudeRef)?.GetInteger() == 1 ? -a : a;
        }

        set
        {
            if (value is null)
            {
                Remove(ExifTag.GpsAltitude);
                Remove(ExifTag.GpsAltitudeRef);
                return;
            }

            var a = value.Value;
            SetValue(ExifTag.GpsAltitude, ExifValue.FromRationals(new Rational((uint)Math.Round(Math.Abs(a) * 1000), 1000).Reduce()));
            SetValue(ExifTag.GpsAltitudeRef, ExifValue.FromBytes(a < 0 ? (byte)1 : (byte)0));
            EnsureGpsVersion();
        }
    }

    private string? GetText(ExifTag tag) => GetValue(tag)?.GetString();

    private void SetText(ExifTag tag, string? value)
    {
        if (value is null)
        {
            Remove(tag);
        }
        else
        {
            SetValue(tag, ExifValue.FromString(value));
        }
    }

    private const string DateFormat = "yyyy':'MM':'dd HH':'mm':'ss";

    private DateTime? GetDate(ExifTag tag) =>
        GetText(tag) is { } text && System.DateTime.TryParseExact(text.Trim(), DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;

    private void SetDate(ExifTag tag, DateTime? value) =>
        SetText(tag, value?.ToString(DateFormat, CultureInfo.InvariantCulture));

    private void SetRational(ExifTag tag, Rational? value)
    {
        if (value is null)
        {
            Remove(tag);
        }
        else
        {
            SetValue(tag, ExifValue.FromRationals(value.Value));
        }
    }

    private int? GetDimension(ExifTag tag) => GetValue(tag)?.GetInteger() is { } v and >= 0 and <= int.MaxValue ? (int)v : null;

    private void SetDimension(ExifTag tag, int? value)
    {
        if (value is null)
        {
            Remove(tag);
        }
        else
        {
            SetValue(tag, ExifValue.FromUnsigned((uint)Math.Max(0, value.Value)));
        }
    }

    private double? GetCoordinate(ExifTag tag, ExifTag reference, char negative)
    {
        var value = GetValue(tag);
        if (value is null || value.Count < 1 || value.Type != ExifDataType.Rational)
        {
            return null;
        }

        var degrees = 0.0;
        var scale = 1.0;
        for (var i = 0; i < Math.Min(3, value.Count); i++)
        {
            var part = value.GetRational(i)!.Value;
            if (part.Denominator == 0)
            {
                if (i == 0)
                {
                    return null;
                }

                break;
            }

            degrees += part.ToDouble() / scale;
            scale *= 60;
        }

        var sign = GetText(reference) is { Length: > 0 } r && char.ToUpperInvariant(r[0]) == negative ? -1 : 1;
        return sign * degrees;
    }

    private void SetCoordinate(ExifTag tag, ExifTag reference, double? value, double limit, string positive, string negative)
    {
        if (value is null)
        {
            Remove(tag);
            Remove(reference);
            return;
        }

        var v = value.Value;
        if (!double.IsFinite(v) || Math.Abs(v) > limit)
        {
            throw new ArgumentOutOfRangeException(nameof(value), v, $"A coordinate lies within ±{limit} degrees.");
        }

        // Whole degrees and minutes, seconds to a ten-thousandth: about 3 mm on the ground.
        var a = Math.Abs(v);
        var totalSeconds = (long)Math.Round(a * 3600 * 10000);
        var degrees = totalSeconds / (3600 * 10000);
        var minutes = totalSeconds / (60 * 10000) % 60;
        var seconds = totalSeconds % (60 * 10000);
        SetValue(tag, ExifValue.FromRationals(
            new Rational((uint)degrees, 1),
            new Rational((uint)minutes, 1),
            new Rational((uint)seconds, 10000).Reduce()));
        SetValue(reference, ExifValue.FromString(v < 0 ? negative : positive));
        EnsureGpsVersion();
    }

    private void EnsureGpsVersion()
    {
        if (GetValue(ExifTag.GpsVersionId) is null)
        {
            SetValue(ExifTag.GpsVersionId, ExifValue.FromBytes(2, 3, 0, 0));
        }
    }

    // ---------------- parsing ----------------

    /// <summary>Parse an EXIF block, tolerating damaged fields (they are skipped and <see cref="HadDamage"/> is set).</summary>
    /// <param name="data">The TIFF structure, optionally preceded by the "Exif\0\0" identifier of a JPEG APP1 segment.</param>
    /// <exception cref="InvalidImageContentException">The data does not start with a TIFF header.</exception>
    public static ExifProfile Parse(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return Parse(data, DecodeIntegrity.TolerateAncillary);
    }

    /// <summary>Parse an EXIF block.</summary>
    /// <param name="data">The TIFF structure, optionally preceded by the "Exif\0\0" identifier of a JPEG APP1 segment.</param>
    /// <param name="integrity">
    /// <see cref="DecodeIntegrity.Strict"/> makes any damage an error; otherwise damaged fields
    /// and directories are skipped and <see cref="HadDamage"/> is set.
    /// </param>
    /// <param name="maxBytes">The largest block accepted.</param>
    /// <exception cref="InvalidImageContentException">The header is not a TIFF header, the block is too large, or (strict) it is damaged.</exception>
    public static ExifProfile Parse(ReadOnlySpan<byte> data, DecodeIntegrity integrity, int maxBytes = int.MaxValue)
    {
        if (data.StartsWith("Exif\0\0"u8))
        {
            data = data[6..];
        }

        if (data.Length > maxBytes)
        {
            throw new InvalidImageContentException($"The EXIF block of {data.Length} bytes exceeds the limit of {maxBytes}.");
        }

        if (data.Length < 8 || !(data.StartsWith("II\x2A\0"u8) || data.StartsWith("MM\0\x2A"u8)))
        {
            throw new InvalidImageContentException("The EXIF block does not start with a TIFF header.");
        }

        var profile = new ExifProfile { _bigEndian = data[0] == 'M' };
        new Parser(profile, data, integrity == DecodeIntegrity.Strict).Run();
        profile._original = data.ToArray();
        return profile;
    }

    /// <summary>Read a block without throwing, tolerating damage as <see cref="DecodeIntegrity.TolerateAncillary"/> does.</summary>
    /// <param name="data">The TIFF-structured block, from its byte-order mark.</param>
    /// <param name="profile">The profile, or null when the block cannot be read at all.</param>
    /// <param name="maxBytes">The largest block accepted.</param>
    public static bool TryParse(ReadOnlySpan<byte> data, [NotNullWhen(true)] out ExifProfile? profile, int maxBytes = int.MaxValue)
    {
        try
        {
            profile = Parse(data, DecodeIntegrity.TolerateAncillary, maxBytes);
            return true;
        }
        catch (InvalidImageContentException)
        {
            profile = null;
            return false;
        }
    }

    private ref struct Parser(ExifProfile profile, ReadOnlySpan<byte> data, bool strict)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private readonly HashSet<long> _visited = [];
        private long _ifd1;
        private long _exif = -1, _gps = -1, _interop = -1;
        private long _thumbOffset = -1, _thumbLength = -1;
        private long[]? _stripOffsets, _stripCounts;

        public void Run()
        {
            var first = U32(4);
            ReadIfd(first, ExifIfd.Primary);
            if (_exif >= 0)
            {
                ReadIfd(_exif, ExifIfd.Exif);
            }

            if (_interop >= 0)
            {
                ReadIfd(_interop, ExifIfd.Interoperability);
            }

            if (_gps >= 0)
            {
                ReadIfd(_gps, ExifIfd.Gps);
            }

            if (_ifd1 > 0)
            {
                ReadIfd(_ifd1, ExifIfd.Thumbnail);
                ReadThumbnail();
            }
        }

        private void Damage(string message)
        {
            if (strict)
            {
                throw new InvalidImageContentException("The EXIF block is damaged: " + message);
            }

            profile.HadDamage = true;
        }

        private readonly ushort U16(long at) => profile._bigEndian
            ? BinaryPrimitives.ReadUInt16BigEndian(_data[(int)at..])
            : BinaryPrimitives.ReadUInt16LittleEndian(_data[(int)at..]);

        private readonly uint U32(long at) => profile._bigEndian
            ? BinaryPrimitives.ReadUInt32BigEndian(_data[(int)at..])
            : BinaryPrimitives.ReadUInt32LittleEndian(_data[(int)at..]);

        private void ReadIfd(long offset, ExifIfd kind)
        {
            if (offset < 8 || offset + 2 > _data.Length)
            {
                Damage($"the {kind} IFD offset {offset} lies outside the block.");
                return;
            }

            if (!_visited.Add(offset))
            {
                Damage($"the {kind} IFD at {offset} was already read: the directories form a loop.");
                return;
            }

            int count = U16(offset);
            var fits = (int)Math.Min(count, (_data.Length - offset - 2) / 12);
            if (fits < count)
            {
                Damage($"the {kind} IFD at {offset} declares {count} entries, of which {fits} fit.");
                count = fits;
            }

            for (var i = 0; i < count; i++)
            {
                ReadEntry(offset + 2 + i * 12L, kind);
            }

            if (kind == ExifIfd.Primary)
            {
                var next = offset + 2 + count * 12L;
                if (next + 4 <= _data.Length)
                {
                    _ifd1 = U32(next);
                }
            }
        }

        private void ReadEntry(long entry, ExifIfd kind)
        {
            var id = U16(entry);
            var type = (ExifDataType)U16(entry + 2);
            var count = U32(entry + 4);
            var size = ExifValue.SizeOf(type);
            if (size == 0)
            {
                // TIFF 6.0: readers skip fields of a type they do not know.
                Damage($"tag 0x{id:X4} of the {kind} IFD has the unknown type {(int)type}.");
                return;
            }

            var total = (long)count * size;
            long at;
            if (total <= 4)
            {
                at = entry + 8;
            }
            else
            {
                at = U32(entry + 8);
                if (at + total > _data.Length)
                {
                    Damage($"the value of tag 0x{id:X4} of the {kind} IFD ({total} bytes at {at}) runs past the end.");
                    return;
                }
            }

            var key = ExifTag.Key(kind, id);
            if (profile._entries.ContainsKey(key))
            {
                Damage($"tag 0x{id:X4} appears twice in the {kind} IFD.");
                return;
            }

            var bytes = _data.Slice((int)at, (int)total);
            var value = ExifValue.Read(type, (int)count, bytes, profile._bigEndian);

            // Directory pointers and the thumbnail's location are rebuilt on writing.
            switch (kind, id)
            {
                case (ExifIfd.Primary, ExifPointer):
                    _exif = value.GetInteger() ?? -1;
                    return;
                case (ExifIfd.Primary, GpsPointer):
                    _gps = value.GetInteger() ?? -1;
                    return;
                case (ExifIfd.Exif, InteropPointer):
                    _interop = value.GetInteger() ?? -1;
                    return;
                case (ExifIfd.Thumbnail, ThumbnailOffset):
                    _thumbOffset = value.GetInteger() ?? -1;
                    return;
                case (ExifIfd.Thumbnail, ThumbnailLength):
                    _thumbLength = value.GetInteger() ?? -1;
                    return;
                case (ExifIfd.Thumbnail, StripOffsetsId):
                    _stripOffsets = value.GetIntegers();
                    return;
                case (ExifIfd.Thumbnail, StripByteCountsId):
                    _stripCounts = value.GetIntegers();
                    return;
                case (ExifIfd.Exif, 0x927C) when total > 4:
                    profile._pinnedMakerNote = value;
                    profile._makerNoteOffset = at;
                    break;
            }

            profile._entries[key] = new ExifEntry(ExifTag.Get(kind, id, type), value);
        }

        private void ReadThumbnail()
        {
            if (_thumbOffset >= 0 || _thumbLength >= 0)
            {
                if (_thumbOffset <= 0 || _thumbLength <= 0 || _thumbOffset + _thumbLength > _data.Length)
                {
                    Damage($"the thumbnail ({_thumbLength} bytes at {_thumbOffset}) lies outside the block.");
                    return;
                }

                profile._thumbnail = _data.Slice((int)_thumbOffset, (int)_thumbLength).ToArray();
                profile._thumbnailIsStrip = false;
                return;
            }

            if (_stripOffsets is { Length: > 0 } offsets && _stripCounts is { } counts && counts.Length == offsets.Length)
            {
                var total = 0L;
                for (var i = 0; i < offsets.Length; i++)
                {
                    if (offsets[i] < 0 || counts[i] < 0 || offsets[i] + counts[i] > _data.Length)
                    {
                        Damage("a thumbnail strip lies outside the block.");
                        return;
                    }

                    total += counts[i];
                }

                var joined = new byte[total];
                var o = 0;
                for (var i = 0; i < offsets.Length; i++)
                {
                    _data.Slice((int)offsets[i], (int)counts[i]).CopyTo(joined.AsSpan(o));
                    o += (int)counts[i];
                }

                profile._thumbnail = joined;
                profile._thumbnailIsStrip = true;
            }
            else if (_stripOffsets is not null || _stripCounts is not null)
            {
                Damage("the thumbnail's strip offsets and byte counts do not match.");
            }
        }
    }

    // ---------------- writing ----------------

    /// <summary>
    /// The block as bytes: a TIFF header and the directories, without the "Exif\0\0" identifier.
    /// Unchanged since parsing, the original bytes.
    /// </summary>
    public byte[] ToBytes()
    {
        if (_original is not null)
        {
            return (byte[])_original.Clone();
        }

        return new Writer(this).Write();
    }

    private sealed class Writer(ExifProfile profile)
    {
        private sealed class Ifd(ExifIfd kind)
        {
            public ExifIfd Kind { get; } = kind;

            public List<(ushort Id, ExifValue Value)> Entries { get; } = [];

            public long Offset { get; set; }

            public long[] ValueOffsets { get; set; } = [];

            public long Size => 2 + Entries.Count * 12L + 4;
        }

        private long _cursor = 8;
        private long _reservedStart = -1, _reservedEnd = -1;

        public byte[] Write()
        {
            var big = profile._bigEndian;
            var byKind = new Dictionary<ExifIfd, Ifd>();
            foreach (var entry in profile._entries.Values)
            {
                if (!byKind.TryGetValue(entry.Tag.Ifd, out var ifd))
                {
                    byKind[entry.Tag.Ifd] = ifd = new Ifd(entry.Tag.Ifd);
                }

                ifd.Entries.Add((entry.Tag.Id, entry.Value));
            }

            Ifd Get(ExifIfd kind) => byKind.TryGetValue(kind, out var ifd) ? ifd : byKind[kind] = new Ifd(kind);

            var thumbnail = profile._thumbnail;
            var interop = byKind.GetValueOrDefault(ExifIfd.Interoperability);
            var gps = byKind.GetValueOrDefault(ExifIfd.Gps);
            var exif = byKind.GetValueOrDefault(ExifIfd.Exif) ?? (interop is not null ? Get(ExifIfd.Exif) : null);
            var ifd1 = byKind.GetValueOrDefault(ExifIfd.Thumbnail) ?? (thumbnail is not null ? Get(ExifIfd.Thumbnail) : null);
            var ifd0 = Get(ExifIfd.Primary);

            // Pointers are placeholders now and are filled in once everything has a place.
            if (exif is not null)
            {
                ifd0.Entries.Add((ExifPointer, ExifValue.FromLongs(0)));
            }

            if (gps is not null)
            {
                ifd0.Entries.Add((GpsPointer, ExifValue.FromLongs(0)));
            }

            if (interop is not null)
            {
                exif!.Entries.Add((InteropPointer, ExifValue.FromLongs(0)));
            }

            if (ifd1 is not null && thumbnail is not null)
            {
                if (profile._thumbnailIsStrip)
                {
                    ifd1.Entries.RemoveAll(e => e.Id == RowsPerStripId);
                    ifd1.Entries.Add((StripOffsetsId, ExifValue.FromLongs(0)));
                    ifd1.Entries.Add((StripByteCountsId, ExifValue.FromLongs((uint)thumbnail.Length)));
                }
                else
                {
                    ifd1.Entries.Add((ThumbnailOffset, ExifValue.FromLongs(0)));
                    ifd1.Entries.Add((ThumbnailLength, ExifValue.FromLongs((uint)thumbnail.Length)));
                }
            }

            var order = new List<Ifd> { ifd0 };
            order.AddRange(new[] { exif, interop, gps, ifd1 }.OfType<Ifd>());
            foreach (var ifd in order)
            {
                ifd.Entries.Sort((a, b) => a.Id.CompareTo(b.Id));
            }

            // A MakerNote that was read and kept stays where it was.
            var pinned = profile._pinnedMakerNote;
            if (pinned is not null && profile._makerNoteOffset >= 8 && exif is not null
                && exif.Entries.Any(e => e.Id == 0x927C && ReferenceEquals(e.Value, pinned)))
            {
                _reservedStart = profile._makerNoteOffset;
                _reservedEnd = profile._makerNoteOffset + pinned.Data.Length;
            }
            else
            {
                pinned = null;
            }

            // Lay out: each directory, then its values that do not fit the entry.
            foreach (var ifd in order)
            {
                ifd.Offset = Allocate(ifd.Size);
                ifd.ValueOffsets = new long[ifd.Entries.Count];
                for (var i = 0; i < ifd.Entries.Count; i++)
                {
                    var value = ifd.Entries[i].Value;
                    var length = value.Data.Length;
                    if (length <= 4)
                    {
                        ifd.ValueOffsets[i] = -1;
                    }
                    else if (pinned is not null && ReferenceEquals(value, pinned) && ifd.Kind == ExifIfd.Exif)
                    {
                        ifd.ValueOffsets[i] = _reservedStart;
                    }
                    else
                    {
                        ifd.ValueOffsets[i] = Allocate(length);
                    }
                }
            }

            var thumbnailOffset = thumbnail is not null && ifd1 is not null ? Allocate(thumbnail.Length) : -1;
            var end = Math.Max(_cursor, _reservedEnd);
            if (end > int.MaxValue)
            {
                throw new InvalidOperationException("The EXIF block would exceed 2 GiB.");
            }

            // Resolve the pointers.
            void Point(Ifd? ifd, ushort id, long target)
            {
                if (ifd is null)
                {
                    return;
                }

                var index = ifd.Entries.FindIndex(e => e.Id == id);
                if (index >= 0)
                {
                    ifd.Entries[index] = (id, ExifValue.FromLongs((uint)target));
                }
            }

            Point(ifd0, ExifPointer, exif?.Offset ?? 0);
            Point(ifd0, GpsPointer, gps?.Offset ?? 0);
            Point(exif, InteropPointer, interop?.Offset ?? 0);
            if (thumbnailOffset >= 0)
            {
                Point(ifd1, profile._thumbnailIsStrip ? StripOffsetsId : ThumbnailOffset, thumbnailOffset);
            }

            var output = new byte[end];
            var span = output.AsSpan();
            if (big)
            {
                "MM\0\x2A"u8.CopyTo(span);
            }
            else
            {
                "II\x2A\0"u8.CopyTo(span);
            }

            W32(span[4..], (uint)ifd0.Offset, big);
            foreach (var ifd in order)
            {
                var at = (int)ifd.Offset;
                W16(span[at..], (ushort)ifd.Entries.Count, big);
                for (var i = 0; i < ifd.Entries.Count; i++)
                {
                    var (id, value) = ifd.Entries[i];
                    var entry = span.Slice(at + 2 + i * 12, 12);
                    W16(entry, id, big);
                    W16(entry[2..], (ushort)value.Type, big);
                    W32(entry[4..], (uint)value.Count, big);
                    if (ifd.ValueOffsets[i] < 0)
                    {
                        value.WriteData(entry[8..], big);
                    }
                    else
                    {
                        W32(entry[8..], (uint)ifd.ValueOffsets[i], big);
                        value.WriteData(span[(int)ifd.ValueOffsets[i]..], big);
                    }
                }

                var next = ifd == ifd0 && ifd1 is not null ? (uint)ifd1.Offset : 0u;
                W32(span[(at + 2 + ifd.Entries.Count * 12)..], next, big);
            }

            if (thumbnailOffset >= 0)
            {
                thumbnail!.CopyTo(span[(int)thumbnailOffset..]);
            }

            return output;
        }

        /// <summary>The next word-aligned place for <paramref name="size"/> bytes, around the reserved MakerNote.</summary>
        private long Allocate(long size)
        {
            _cursor = (_cursor + 1) & ~1L;
            if (_reservedStart >= 0 && _cursor < _reservedEnd && _cursor + size > _reservedStart)
            {
                _cursor = (_reservedEnd + 1) & ~1L;
            }

            var at = _cursor;
            _cursor += size;
            return at;
        }

        private static void W16(Span<byte> target, ushort value, bool big)
        {
            if (big)
            {
                BinaryPrimitives.WriteUInt16BigEndian(target, value);
            }
            else
            {
                BinaryPrimitives.WriteUInt16LittleEndian(target, value);
            }
        }

        private static void W32(Span<byte> target, uint value, bool big)
        {
            if (big)
            {
                BinaryPrimitives.WriteUInt32BigEndian(target, value);
            }
            else
            {
                BinaryPrimitives.WriteUInt32LittleEndian(target, value);
            }
        }
    }
}
