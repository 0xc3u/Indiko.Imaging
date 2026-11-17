using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace Indiko.Imaging.Icc;

/// <summary>One entry of a profile's tag table.</summary>
/// <param name="Signature">The tag signature, for example 'rXYZ'.</param>
/// <param name="Data">The tag's content; several entries may share one object.</param>
public readonly record struct IccTagEntry(IccSignature Signature, IccTagData Data);

/// <summary>
/// An ICC colour profile (ICC.1:2001-04 version 2 and ICC.1:2022 version 4): the header and the
/// tags. Read with <see cref="Parse(ReadOnlySpan{byte}, DecodeIntegrity, bool)"/>, written with
/// <see cref="ToBytes"/>.
/// </summary>
/// <remarks>
/// A parsed profile keeps the bytes it was read from: as long as nothing is changed,
/// <see cref="ToBytes"/> returns them unchanged. Changing the header or a tag re-serialises the
/// profile; tags read from the original still write their original bytes, entries that shared
/// data still share it, and a version 4 profile gets a freshly computed profile ID.
/// </remarks>
public sealed partial class IccProfile
{
    private const int HeaderSize = 128;
    private static IccSignature Acsp => new(0x61637370);

    private readonly List<IccTagEntry> _tags = [];
    private byte[]? _original;
    private IccSignature _cmm, _class, _colorSpace, _pcs, _platform, _manufacturer, _model, _creator;
    private uint _version, _flags, _intent;
    private ulong _attributes;
    private IccDateTime _created;
    private IccXyz _illuminant = IccXyz.D50;
    private byte[] _id = new byte[16];
    private byte[] _reserved = new byte[28];

    /// <summary>An empty profile with the given header fields; add tags with <see cref="SetTag"/>.</summary>
    /// <param name="profileClass">The class, for example <see cref="IccColorSpaces.DisplayClass"/>.</param>
    /// <param name="colorSpace">The data colour space, for example <see cref="IccColorSpaces.Rgb"/>.</param>
    /// <param name="pcs">The profile connection space: <see cref="IccColorSpaces.Xyz"/> or <see cref="IccColorSpaces.Lab"/>.</param>
    /// <param name="version">The version; 4.4 when null.</param>
    public IccProfile(IccSignature profileClass, IccSignature colorSpace, IccSignature pcs, IccVersion? version = null)
    {
        _class = profileClass;
        _colorSpace = colorSpace;
        _pcs = pcs;
        Version = version ?? IccVersion.V4;
        _created = new IccDateTime(2026, 1, 1, 0, 0, 0);
    }

    private IccProfile()
    {
    }

    // ---------------- header ----------------

    /// <summary>Preferred CMM type.</summary>
    public IccSignature PreferredCmm { get => _cmm; set => Touch(ref _cmm, value); }

    /// <summary>The profile version.</summary>
    public IccVersion Version
    {
        get => new((byte)(_version >> 24), (byte)((_version >> 20) & 0xF), (byte)((_version >> 16) & 0xF));
        set => Touch(ref _version, ((uint)value.Major << 24) | ((uint)(value.Minor & 0xF) << 20) | ((uint)(value.Bugfix & 0xF) << 16));
    }

    /// <summary>The profile/device class, for example 'mntr'.</summary>
    public IccSignature Class { get => _class; set => Touch(ref _class, value); }

    /// <summary>The data colour space, for example 'RGB '.</summary>
    public IccSignature ColorSpace { get => _colorSpace; set => Touch(ref _colorSpace, value); }

    /// <summary>The profile connection space: 'XYZ ' or 'Lab ' (for device links, the output space).</summary>
    public IccSignature Pcs { get => _pcs; set => Touch(ref _pcs, value); }

    /// <summary>When the profile was created.</summary>
    public IccDateTime Created { get => _created; set => Touch(ref _created, value); }

    /// <summary>Primary platform signature.</summary>
    public IccSignature Platform { get => _platform; set => Touch(ref _platform, value); }

    /// <summary>Profile flags (bit 0: embedded, bit 1: not to be used independently).</summary>
    public uint Flags { get => _flags; set => Touch(ref _flags, value); }

    /// <summary>Device manufacturer.</summary>
    public IccSignature Manufacturer { get => _manufacturer; set => Touch(ref _manufacturer, value); }

    /// <summary>Device model.</summary>
    public IccSignature Model { get => _model; set => Touch(ref _model, value); }

    /// <summary>Device attributes (reflective/transparency, glossy/matte, positive/negative, colour/black and white).</summary>
    public ulong Attributes { get => _attributes; set => Touch(ref _attributes, value); }

    /// <summary>The rendering intent for an embedded profile.</summary>
    public IccRenderingIntent RenderingIntent { get => (IccRenderingIntent)(_intent & 0xFFFF); set => Touch(ref _intent, (uint)value); }

    /// <summary>The PCS illuminant; D50.</summary>
    public IccXyz Illuminant { get => _illuminant; set => Touch(ref _illuminant, value); }

    /// <summary>Profile creator.</summary>
    public IccSignature Creator { get => _creator; set => Touch(ref _creator, value); }

    /// <summary>The profile ID (MD5 fingerprint) as stored; all zero when not computed.</summary>
    public ReadOnlySpan<byte> Id => _id;

    /// <summary>Whether the profile differs from the bytes it was read from (or was made in memory).</summary>
    public bool IsModified => _original is null;

    /// <summary>Channels of the data colour space, 0 when the space is unknown.</summary>
    public int ChannelCount => IccColorSpaces.ChannelCount(_colorSpace);

    // ---------------- tags ----------------

    /// <summary>The tag table in stored order.</summary>
    public IReadOnlyList<IccTagEntry> Tags => _tags;

    /// <summary>The data of a tag, or null.</summary>
    public IccTagData? GetTag(IccSignature signature)
    {
        foreach (var t in _tags)
        {
            if (t.Signature == signature)
            {
                return t.Data;
            }
        }

        return null;
    }

    /// <summary>The data of a tag if it has the given type, or null.</summary>
    public T? GetTag<T>(IccSignature signature)
        where T : IccTagData => GetTag(signature) as T;

    /// <summary>Whether the profile has the tag.</summary>
    public bool Contains(IccSignature signature) => GetTag(signature) is not null;

    /// <summary>Add a tag or replace its data. The same data object may be set on several tags; it is then stored once.</summary>
    public void SetTag(IccSignature signature, IccTagData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        _original = null;
        for (var i = 0; i < _tags.Count; i++)
        {
            if (_tags[i].Signature == signature)
            {
                _tags[i] = new IccTagEntry(signature, data);
                return;
            }
        }

        _tags.Add(new IccTagEntry(signature, data));
    }

    /// <summary>Remove a tag. Returns whether it was there.</summary>
    public bool RemoveTag(IccSignature signature)
    {
        var removed = _tags.RemoveAll(t => t.Signature == signature) > 0;
        if (removed)
        {
            _original = null;
        }

        return removed;
    }

    /// <summary>The profile description from 'desc', or null.</summary>
    public string? Description => GetTag(IccTags.ProfileDescription)?.ToString();

    /// <summary>The media white point ('wtpt'), or D50 when the profile has none.</summary>
    public IccXyz MediaWhitePoint => GetTag<IccXyzTag>(IccTags.MediaWhitePoint) is { Values.Count: > 0 } w ? w.Values[0] : IccXyz.D50;

    // ---------------- reading ----------------

    /// <summary>Read a profile.</summary>
    /// <param name="data">The profile bytes.</param>
    /// <param name="integrity">
    /// <see cref="DecodeIntegrity.Strict"/> rejects any damage. The tolerant modes accept a size
    /// field larger than the data, a missing 'acsp' signature, tag entries pointing outside the
    /// profile (they are dropped) and tag data that cannot be interpreted (it is kept as an
    /// <see cref="IccUnknownTag"/>).
    /// </param>
    /// <param name="validateId">Reject a version 4 profile whose non-zero profile ID does not match its content.</param>
    /// <exception cref="InvalidImageContentException">The data is not a usable profile.</exception>
    public static IccProfile Parse(ReadOnlySpan<byte> data, DecodeIntegrity integrity = DecodeIntegrity.Strict, bool validateId = false)
    {
        var strict = integrity == DecodeIntegrity.Strict;
        if (data.Length < HeaderSize + 4)
        {
            throw new InvalidImageContentException("The ICC profile is shorter than its header.");
        }

        var s = new IccSpan(data);
        long size = s.U32(0);
        if (size > data.Length || size < HeaderSize + 4)
        {
            if (strict)
            {
                throw new InvalidImageContentException($"The ICC profile states {size} bytes but holds {data.Length}.");
            }

            size = data.Length;
        }

        if (s.Sig(36) != Acsp && strict)
        {
            throw new InvalidImageContentException("The ICC profile lacks the 'acsp' signature.");
        }

        var p = new IccProfile
        {
            _cmm = s.Sig(4),
            _version = s.U32(8),
            _class = s.Sig(12),
            _colorSpace = s.Sig(16),
            _pcs = s.Sig(20),
            _created = new IccDateTime(s.U16(24), s.U16(26), s.U16(28), s.U16(30), s.U16(32), s.U16(34)),
            _platform = s.Sig(40),
            _flags = s.U32(44),
            _manufacturer = s.Sig(48),
            _model = s.Sig(52),
            _attributes = s.U64(56),
            _intent = s.U32(64),
            _illuminant = s.Xyz(68),
            _creator = s.Sig(80),
            _id = s.Slice(84, 16).ToArray(),
            _reserved = s.Slice(100, 28).ToArray(),
        };

        var profile = new IccSpan(data[..(int)size]);
        long count = profile.U32(HeaderSize);
        var tableEnd = HeaderSize + 4 + count * 12;
        if (tableEnd > size)
        {
            if (strict)
            {
                throw new InvalidImageContentException($"The ICC profile's tag count {count} does not fit in it.");
            }

            // Take entries while they lie before the first tag data they point to.
            long first = size, n = 0;
            while (HeaderSize + 4 + (n + 1) * 12 <= first)
            {
                var offset = profile.U32(HeaderSize + 4 + n * 12 + 4);
                if (offset >= HeaderSize + 4 + (n + 1) * 12 && offset < first)
                {
                    first = offset;
                }

                n++;
            }

            count = n;
            tableEnd = HeaderSize + 4 + count * 12;
        }

        var read = new Dictionary<(uint Offset, uint Size), IccTagData>();
        var ranges = new List<(long Start, long End)>();
        for (var i = 0; i < count; i++)
        {
            var at = HeaderSize + 4 + i * 12L;
            var signature = profile.Sig(at);
            var offset = profile.U32(at + 4);
            var length = profile.U32(at + 8);
            if (offset < tableEnd || offset + (long)length > size || length < 8)
            {
                if (strict)
                {
                    throw new InvalidImageContentException($"The ICC tag '{signature}' lies outside the profile's data.");
                }

                continue;
            }

            if (p.Contains(signature))
            {
                if (strict)
                {
                    throw new InvalidImageContentException($"The ICC tag '{signature}' appears twice.");
                }

                continue;
            }

            if (!read.TryGetValue((offset, length), out var tag))
            {
                // Tags may share data exactly; partly overlapping data is damage.
                if (strict && ranges.Any(r => offset < r.End && offset + (long)length > r.Start && offset != r.Start))
                {
                    throw new InvalidImageContentException($"The ICC tag '{signature}' overlaps another tag's data.");
                }

                var bytes = profile.Slice(offset, length);
                try
                {
                    tag = IccTagReader.Read(bytes, strict);
                }
                catch (InvalidImageContentException) when (!strict)
                {
                    tag = new IccUnknownTag(bytes) { Original = bytes.ToArray() };
                }

                read[(offset, length)] = tag;
                ranges.Add((offset, offset + (long)length));
            }

            p._tags.Add(new IccTagEntry(signature, tag));
        }

        p._original = data.ToArray();
        if (validateId && !p.HasValidId())
        {
            throw new InvalidImageContentException("The ICC profile ID does not match the profile's content.");
        }

        return p;
    }

    /// <summary>Read a profile without throwing.</summary>
    /// <param name="data">The profile bytes.</param>
    /// <param name="profile">The profile, or null.</param>
    /// <param name="integrity">How damage is treated; see <see cref="Parse(ReadOnlySpan{byte}, DecodeIntegrity, bool)"/>.</param>
    public static bool TryParse(ReadOnlySpan<byte> data, [NotNullWhen(true)] out IccProfile? profile, DecodeIntegrity integrity = DecodeIntegrity.TolerateAncillary)
    {
        try
        {
            profile = Parse(data, integrity);
            return true;
        }
        catch (InvalidImageContentException)
        {
            profile = null;
            return false;
        }
    }

    /// <summary>
    /// Whether the stored profile ID matches the content. A zero ID (not computed, or a version 2
    /// profile) counts as valid.
    /// </summary>
    public bool HasValidId()
    {
        if (_id.AsSpan().IndexOfAnyExcept((byte)0) < 0)
        {
            return true;
        }

        var bytes = ToBytes();
        var size = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(bytes), (uint)bytes.Length);
        return ComputeId(bytes.AsSpan(0, size)).AsSpan().SequenceEqual(_id);
    }

    /// <summary>The MD5 profile ID (ICC.1 7.2.18) of encoded profile bytes.</summary>
    public static byte[] ComputeId(ReadOnlySpan<byte> profile)
    {
        var copy = profile.ToArray();
        if (copy.Length >= HeaderSize)
        {
            copy.AsSpan(44, 4).Clear();
            copy.AsSpan(64, 4).Clear();
            copy.AsSpan(84, 16).Clear();
        }

        // The profile ID is an MD5 fingerprint by definition (ICC.1 7.2.18); it is not used for security.
#pragma warning disable CA5351
        return MD5.HashData(copy);
#pragma warning restore CA5351
    }

    // ---------------- writing ----------------

    /// <summary>
    /// The encoded profile: the original bytes when unmodified, otherwise a fresh serialisation
    /// (tags in table order, data aligned to four bytes, shared data stored once, the profile ID
    /// computed for version 4 and later).
    /// </summary>
    public byte[] ToBytes()
    {
        if (_original is not null)
        {
            return (byte[])_original.Clone();
        }

        var w = new IccWriter();
        w.U32(0); // size, patched below
        w.Sig(_cmm);
        w.U32(_version);
        w.Sig(_class);
        w.Sig(_colorSpace);
        w.Sig(_pcs);
        w.U16(_created.Year);
        w.U16(_created.Month);
        w.U16(_created.Day);
        w.U16(_created.Hour);
        w.U16(_created.Minute);
        w.U16(_created.Second);
        w.Sig(Acsp);
        w.Sig(_platform);
        w.U32(_flags);
        w.Sig(_manufacturer);
        w.Sig(_model);
        w.U64(_attributes);
        w.U32(_intent);
        w.Xyz(_illuminant);
        w.Sig(_creator);
        w.Zeros(16); // profile ID, patched below
        w.Bytes(_reserved);

        w.U32((uint)_tags.Count);
        var table = w.Position;
        w.Zeros(12 * _tags.Count);
        var placed = new Dictionary<IccTagData, (int Offset, int Size)>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < _tags.Count; i++)
        {
            var (signature, data) = _tags[i];
            if (!placed.TryGetValue(data, out var place))
            {
                var at = w.Position;
                data.Write(w);
                place = (at, w.Position - at);
                w.Pad4();
                placed[data] = place;
            }

            w.PatchU32(table + i * 12, signature.Value);
            w.PatchU32(table + i * 12 + 4, (uint)place.Offset);
            w.PatchU32(table + i * 12 + 8, (uint)place.Size);
        }

        w.PatchU32(0, (uint)w.Position);
        var bytes = w.ToArray();
        if (Version.Major >= 4)
        {
            _id = ComputeId(bytes);
        }

        _id.CopyTo(bytes.AsSpan(84));
        _original = bytes;
        return (byte[])bytes.Clone();
    }

    /// <summary>A copy that shares no state with this profile.</summary>
    public IccProfile Clone() => Parse(ToBytes(), DecodeIntegrity.TolerateAncillary);

    private void Touch<T>(ref T field, T value)
    {
        field = value;
        _original = null;
    }

    /// <inheritdoc/>
    public override string ToString() => $"ICC {Version} {Class} {ColorSpace}→{Pcs}{(Description is { } d ? $" \"{d}\"" : "")}";
}
