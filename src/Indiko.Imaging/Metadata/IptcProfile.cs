using System.Buffers.Binary;
using System.Text;
using System.Text.Unicode;
using System.Diagnostics.CodeAnalysis;

namespace Indiko.Imaging.Metadata;

/// <summary>A dataset number of IPTC-IIM 4.2: record and dataset, with the common ones as static members.</summary>
/// <param name="Record">The record (1 envelope, 2 application, ...).</param>
/// <param name="DataSet">The dataset within the record.</param>
public readonly record struct IptcTag(byte Record, byte DataSet)
{
    /// <summary>1:0 Model Version (binary, 2 bytes).</summary>
    public static IptcTag EnvelopeRecordVersion => new(1, 0);

    /// <summary>1:5 Destination.</summary>
    public static IptcTag Destination => new(1, 5);

    /// <summary>1:20 File Format (binary, 2 bytes).</summary>
    public static IptcTag FileFormat => new(1, 20);

    /// <summary>1:22 File Format Version (binary, 2 bytes).</summary>
    public static IptcTag FileFormatVersion => new(1, 22);

    /// <summary>1:30 Service Identifier.</summary>
    public static IptcTag ServiceIdentifier => new(1, 30);

    /// <summary>1:40 Envelope Number.</summary>
    public static IptcTag EnvelopeNumber => new(1, 40);

    /// <summary>1:50 Product I.D.</summary>
    public static IptcTag ProductId => new(1, 50);

    /// <summary>1:60 Envelope Priority.</summary>
    public static IptcTag EnvelopePriority => new(1, 60);

    /// <summary>1:70 Date Sent (CCYYMMDD).</summary>
    public static IptcTag DateSent => new(1, 70);

    /// <summary>1:80 Time Sent (HHMMSS±HHMM).</summary>
    public static IptcTag TimeSent => new(1, 80);

    /// <summary>1:90 Coded Character Set: ISO 2022 escape sequences; ESC % G is UTF-8.</summary>
    public static IptcTag CodedCharacterSet => new(1, 90);

    /// <summary>1:100 Unique Name of Object.</summary>
    public static IptcTag UniqueNameOfObject => new(1, 100);

    /// <summary>2:0 Record Version (binary, 2 bytes; 4 for IIM 4).</summary>
    public static IptcTag RecordVersion => new(2, 0);

    /// <summary>2:3 Object Type Reference.</summary>
    public static IptcTag ObjectTypeReference => new(2, 3);

    /// <summary>2:4 Object Attribute Reference (repeatable).</summary>
    public static IptcTag ObjectAttributeReference => new(2, 4);

    /// <summary>2:5 Object Name: the title.</summary>
    public static IptcTag ObjectName => new(2, 5);

    /// <summary>2:7 Edit Status.</summary>
    public static IptcTag EditStatus => new(2, 7);

    /// <summary>2:10 Urgency.</summary>
    public static IptcTag Urgency => new(2, 10);

    /// <summary>2:12 Subject Reference (repeatable).</summary>
    public static IptcTag SubjectReference => new(2, 12);

    /// <summary>2:15 Category.</summary>
    public static IptcTag Category => new(2, 15);

    /// <summary>2:20 Supplemental Category (repeatable).</summary>
    public static IptcTag SupplementalCategories => new(2, 20);

    /// <summary>2:22 Fixture Identifier.</summary>
    public static IptcTag FixtureIdentifier => new(2, 22);

    /// <summary>2:25 Keywords (repeatable).</summary>
    public static IptcTag Keywords => new(2, 25);

    /// <summary>2:26 Content Location Code (repeatable).</summary>
    public static IptcTag ContentLocationCode => new(2, 26);

    /// <summary>2:27 Content Location Name (repeatable).</summary>
    public static IptcTag ContentLocationName => new(2, 27);

    /// <summary>2:30 Release Date (CCYYMMDD).</summary>
    public static IptcTag ReleaseDate => new(2, 30);

    /// <summary>2:35 Release Time (HHMMSS±HHMM).</summary>
    public static IptcTag ReleaseTime => new(2, 35);

    /// <summary>2:37 Expiration Date.</summary>
    public static IptcTag ExpirationDate => new(2, 37);

    /// <summary>2:38 Expiration Time.</summary>
    public static IptcTag ExpirationTime => new(2, 38);

    /// <summary>2:40 Special Instructions.</summary>
    public static IptcTag SpecialInstructions => new(2, 40);

    /// <summary>2:42 Action Advised.</summary>
    public static IptcTag ActionAdvised => new(2, 42);

    /// <summary>2:45 Reference Service (repeatable).</summary>
    public static IptcTag ReferenceService => new(2, 45);

    /// <summary>2:47 Reference Date (repeatable).</summary>
    public static IptcTag ReferenceDate => new(2, 47);

    /// <summary>2:50 Reference Number (repeatable).</summary>
    public static IptcTag ReferenceNumber => new(2, 50);

    /// <summary>2:55 Date Created (CCYYMMDD).</summary>
    public static IptcTag DateCreated => new(2, 55);

    /// <summary>2:60 Time Created (HHMMSS±HHMM).</summary>
    public static IptcTag TimeCreated => new(2, 60);

    /// <summary>2:62 Digital Creation Date.</summary>
    public static IptcTag DigitalCreationDate => new(2, 62);

    /// <summary>2:63 Digital Creation Time.</summary>
    public static IptcTag DigitalCreationTime => new(2, 63);

    /// <summary>2:65 Originating Program.</summary>
    public static IptcTag OriginatingProgram => new(2, 65);

    /// <summary>2:70 Program Version.</summary>
    public static IptcTag ProgramVersion => new(2, 70);

    /// <summary>2:75 Object Cycle.</summary>
    public static IptcTag ObjectCycle => new(2, 75);

    /// <summary>2:80 By-line: the creator (repeatable).</summary>
    public static IptcTag Byline => new(2, 80);

    /// <summary>2:85 By-line Title (repeatable).</summary>
    public static IptcTag BylineTitle => new(2, 85);

    /// <summary>2:90 City.</summary>
    public static IptcTag City => new(2, 90);

    /// <summary>2:92 Sub-location.</summary>
    public static IptcTag SubLocation => new(2, 92);

    /// <summary>2:95 Province/State.</summary>
    public static IptcTag ProvinceState => new(2, 95);

    /// <summary>2:100 Country/Primary Location Code.</summary>
    public static IptcTag CountryCode => new(2, 100);

    /// <summary>2:101 Country/Primary Location Name.</summary>
    public static IptcTag CountryName => new(2, 101);

    /// <summary>2:103 Original Transmission Reference.</summary>
    public static IptcTag OriginalTransmissionReference => new(2, 103);

    /// <summary>2:105 Headline.</summary>
    public static IptcTag Headline => new(2, 105);

    /// <summary>2:110 Credit.</summary>
    public static IptcTag Credit => new(2, 110);

    /// <summary>2:115 Source.</summary>
    public static IptcTag Source => new(2, 115);

    /// <summary>2:116 Copyright Notice.</summary>
    public static IptcTag CopyrightNotice => new(2, 116);

    /// <summary>2:118 Contact (repeatable).</summary>
    public static IptcTag Contact => new(2, 118);

    /// <summary>2:120 Caption/Abstract.</summary>
    public static IptcTag Caption => new(2, 120);

    /// <summary>2:122 Writer/Editor (repeatable).</summary>
    public static IptcTag WriterEditor => new(2, 122);

    /// <summary>2:130 Image Type.</summary>
    public static IptcTag ImageType => new(2, 130);

    /// <summary>2:131 Image Orientation.</summary>
    public static IptcTag ImageOrientation => new(2, 131);

    /// <summary>2:135 Language Identifier.</summary>
    public static IptcTag LanguageIdentifier => new(2, 135);

    /// <summary>Whether the dataset holds binary data rather than text (the version and format numbers).</summary>
    public bool IsBinary => (Record, DataSet) is (1, 0) or (1, 20) or (1, 22) or (1, 120) or (1, 122) or (2, 0) or (1, 90);

    /// <inheritdoc/>
    public override string ToString() => $"{Record}:{DataSet}";
}

/// <summary>One dataset of an IPTC-IIM block: a tag and its value bytes.</summary>
/// <param name="Tag">The record and dataset number.</param>
/// <param name="Value">The value as stored.</param>
public readonly record struct IptcDataSet(IptcTag Tag, byte[] Value);

/// <summary>
/// IPTC-IIM 4.2 records: the datasets in file order, repeatable ones repeated. Text is decoded as
/// UTF-8 when the envelope's coded character set (1:90) says so or the bytes are valid UTF-8, and
/// as ISO 8859-1 otherwise;
/// writing marks the block as UTF-8 (ESC % G) whenever a value is not plain ASCII.
/// </summary>
/// <remarks>
/// An unchanged profile writes back the bytes it was read from. A changed one is written in record
/// order (records ascending, datasets in the order they were added within a record), with an
/// extended length (IIM 1.5.1) for any value of 32 KiB or more, and with 2:0 Record Version 4
/// when the application record has datasets and no version.
/// </remarks>
public sealed class IptcProfile
{
    private static readonly byte[] Utf8Marker = [0x1B, (byte)'%', (byte)'G'];

    private readonly List<IptcDataSet> _dataSets = [];
    private byte[]? _original;

    /// <summary>An empty profile.</summary>
    public IptcProfile()
    {
    }

    /// <summary>Every dataset in order.</summary>
    public IReadOnlyList<IptcDataSet> DataSets => _dataSets;

    /// <summary>Whether text is UTF-8: the coded character set (1:90) is ESC % G.</summary>
    public bool IsUtf8 => _dataSets.Any(d => d.Tag == IptcTag.CodedCharacterSet && d.Value.AsSpan().SequenceEqual(Utf8Marker));

    /// <summary>Whether parsing skipped damaged data (only possible when damage is tolerated).</summary>
    public bool HadDamage { get; private set; }

    /// <summary>The first value of <paramref name="tag"/> as text, or null.</summary>
    public string? GetValue(IptcTag tag) => GetValues(tag) is { Count: > 0 } values ? values[0] : null;

    /// <summary>Every value of <paramref name="tag"/> as text, in order.</summary>
    public IReadOnlyList<string> GetValues(IptcTag tag)
    {
        var utf8 = IsUtf8;
        return _dataSets.Where(d => d.Tag == tag).Select(d => Decode(d.Value, utf8)).ToList();
    }

    /// <summary>Replace every value of <paramref name="tag"/> with one text value; null removes them.</summary>
    public void SetValue(IptcTag tag, string? value)
    {
        Remove(tag);
        if (value is not null)
        {
            AddValue(tag, value);
        }
    }

    /// <summary>Replace every value of a repeatable <paramref name="tag"/> with <paramref name="values"/>.</summary>
    public void SetValues(IptcTag tag, IEnumerable<string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        Remove(tag);
        foreach (var value in values)
        {
            AddValue(tag, value);
        }
    }

    /// <summary>Add a text value of <paramref name="tag"/> after the existing ones.</summary>
    public void AddValue(IptcTag tag, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        AddDataSet(tag, Encoding.UTF8.GetBytes(value));
    }

    /// <summary>Add a dataset with raw bytes after the existing ones of its tag.</summary>
    public void AddDataSet(IptcTag tag, byte[] value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!Ascii.IsValid(value) && !tag.IsBinary && !IsUtf8)
        {
            // Text that is not ASCII is written as UTF-8, and the block says so. Earlier text that
            // read as ISO 8859-1 is converted so that it still reads the same.
            for (var i = 0; i < _dataSets.Count; i++)
            {
                var d = _dataSets[i];
                if (!d.Tag.IsBinary && !Utf8.IsValid(d.Value))
                {
                    _dataSets[i] = d with { Value = Encoding.UTF8.GetBytes(Encoding.Latin1.GetString(d.Value)) };
                }
            }

            _dataSets.RemoveAll(d => d.Tag == IptcTag.CodedCharacterSet);
            _dataSets.Insert(0, new IptcDataSet(IptcTag.CodedCharacterSet, (byte[])Utf8Marker.Clone()));
        }

        var last = _dataSets.FindLastIndex(d => d.Tag.Record < tag.Record || (d.Tag.Record == tag.Record && d.Tag.DataSet <= tag.DataSet));
        _dataSets.Insert(last + 1, new IptcDataSet(tag, (byte[])value.Clone()));
        _original = null;
    }

    /// <summary>Remove every value of <paramref name="tag"/>. Returns how many there were.</summary>
    public int Remove(IptcTag tag)
    {
        var removed = _dataSets.RemoveAll(d => d.Tag == tag);
        if (removed > 0)
        {
            _original = null;
        }

        return removed;
    }

    /// <summary>2:5 Object Name.</summary>
    public string? ObjectName { get => GetValue(IptcTag.ObjectName); set => SetValue(IptcTag.ObjectName, value); }

    /// <summary>2:120 Caption/Abstract.</summary>
    public string? Caption { get => GetValue(IptcTag.Caption); set => SetValue(IptcTag.Caption, value); }

    /// <summary>2:116 Copyright Notice.</summary>
    public string? CopyrightNotice { get => GetValue(IptcTag.CopyrightNotice); set => SetValue(IptcTag.CopyrightNotice, value); }

    /// <summary>2:105 Headline.</summary>
    public string? Headline { get => GetValue(IptcTag.Headline); set => SetValue(IptcTag.Headline, value); }

    /// <summary>2:25 Keywords.</summary>
    public IReadOnlyList<string> Keywords => GetValues(IptcTag.Keywords);

    /// <summary>2:80 By-line: the creators.</summary>
    public IReadOnlyList<string> Bylines => GetValues(IptcTag.Byline);

    private static string Decode(byte[] value, bool utf8) =>
        utf8 || Utf8.IsValid(value) ? Encoding.UTF8.GetString(value) : Encoding.Latin1.GetString(value);

    /// <summary>A deep copy.</summary>
    public IptcProfile Clone()
    {
        var copy = new IptcProfile { _original = _original, HadDamage = HadDamage };
        copy._dataSets.AddRange(_dataSets.Select(d => d with { Value = (byte[])d.Value.Clone() }));
        return copy;
    }

    // ---------------- parsing ----------------

    /// <summary>Parse IIM records, tolerating damage at the end (the rest is skipped and <see cref="HadDamage"/> set).</summary>
    public static IptcProfile Parse(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return Parse(data, DecodeIntegrity.TolerateAncillary);
    }

    /// <summary>Read IIM records without throwing, tolerating damage as <see cref="DecodeIntegrity.TolerateAncillary"/> does.</summary>
    /// <param name="data">The records.</param>
    /// <param name="profile">The profile, or null when the block cannot be read at all.</param>
    /// <param name="maxBytes">The largest block accepted.</param>
    public static bool TryParse(ReadOnlySpan<byte> data, [NotNullWhen(true)] out IptcProfile? profile, int maxBytes = int.MaxValue)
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

    /// <summary>Parse IIM records (IIM 4.2 section 1.5: tag marker 0x1C, record, dataset, length, data).</summary>
    /// <param name="data">The records, as a JPEG's Photoshop resource 0x0404 or TIFF tag 33723 holds them.</param>
    /// <param name="integrity"><see cref="DecodeIntegrity.Strict"/> makes damage an error; otherwise reading stops at it.</param>
    /// <param name="maxBytes">The largest block accepted.</param>
    /// <exception cref="InvalidImageContentException">The block is too large, or (strict) damaged.</exception>
    public static IptcProfile Parse(ReadOnlySpan<byte> data, DecodeIntegrity integrity, int maxBytes = int.MaxValue)
    {
        if (data.Length > maxBytes)
        {
            throw new InvalidImageContentException($"The IPTC block of {data.Length} bytes exceeds the limit of {maxBytes}.");
        }

        var profile = new IptcProfile();
        var strict = integrity == DecodeIntegrity.Strict;
        var p = 0;
        while (p < data.Length)
        {
            if (data[p] != 0x1C)
            {
                // Writers pad the block (to an even length, or with zeros); anything else is damage.
                if (data[p..].IndexOfAnyExcept((byte)0) < 0)
                {
                    break;
                }

                if (strict)
                {
                    throw new InvalidImageContentException($"The IPTC block has no tag marker at offset {p}.");
                }

                profile.HadDamage = true;
                break;
            }

            if (p + 5 > data.Length)
            {
                Fail("ends inside a dataset header");
                break;
            }

            var record = data[p + 1];
            var dataSet = data[p + 2];
            long length = BinaryPrimitives.ReadUInt16BigEndian(data[(p + 3)..]);
            p += 5;
            if ((length & 0x8000) != 0)
            {
                // Extended dataset: the low 15 bits count the bytes of the length that follows.
                var lengthBytes = (int)(length & 0x7FFF);
                if (lengthBytes is 0 or > 4 || p + lengthBytes > data.Length)
                {
                    Fail("has an invalid extended length");
                    break;
                }

                length = 0;
                for (var i = 0; i < lengthBytes; i++)
                {
                    length = (length << 8) | data[p + i];
                }

                p += lengthBytes;
            }

            if (p + length > data.Length)
            {
                Fail($"dataset {record}:{dataSet} runs past the end");
                break;
            }

            profile._dataSets.Add(new IptcDataSet(new IptcTag(record, dataSet), data.Slice(p, (int)length).ToArray()));
            p += (int)length;
        }

        profile._original = data.ToArray();
        return profile;

        void Fail(string message)
        {
            if (strict)
            {
                throw new InvalidImageContentException("The IPTC block " + message + ".");
            }

            profile.HadDamage = true;
        }
    }

    // ---------------- writing ----------------

    /// <summary>The records as bytes. Unchanged since parsing, the original bytes.</summary>
    public byte[] ToBytes()
    {
        if (_original is not null)
        {
            return (byte[])_original.Clone();
        }

        var sets = _dataSets.OrderBy(d => d.Tag.Record).ToList(); // stable: keeps order within a record
        if (sets.Any(d => d.Tag.Record == 2) && !sets.Any(d => d.Tag == IptcTag.RecordVersion))
        {
            var first = sets.FindIndex(d => d.Tag.Record == 2);
            sets.Insert(first, new IptcDataSet(IptcTag.RecordVersion, [0, 4]));
        }

        using var output = new MemoryStream();
        foreach (var (tag, value) in sets)
        {
            output.WriteByte(0x1C);
            output.WriteByte(tag.Record);
            output.WriteByte(tag.DataSet);
            if (value.Length < 0x8000)
            {
                output.WriteByte((byte)(value.Length >> 8));
                output.WriteByte((byte)value.Length);
            }
            else
            {
                output.Write([0x80, 4, (byte)(value.Length >> 24), (byte)(value.Length >> 16), (byte)(value.Length >> 8), (byte)value.Length]);
            }

            output.Write(value);
        }

        return output.ToArray();
    }
}
