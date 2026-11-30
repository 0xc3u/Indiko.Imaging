using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using Indiko.Imaging.Metadata;

namespace Indiko.Imaging.Formats.Jpeg;

/// <summary>
/// What a JPEG states about its coding: read on decode, and used by <see cref="JpegEncoder"/> for
/// settings not set explicitly. The estimated quality is also <see cref="ImageMetadata.Quality"/>.
/// </summary>
public sealed class JpegMetadata : IFormatMetadata
{
    /// <summary>The colour model of the components.</summary>
    public JpegColorType ColorType { get; set; } = JpegColorType.YCbCr;

    /// <summary>The chroma subsampling, or null when the sampling factors are not one of the named ratios.</summary>
    public JpegSubsampling? Subsampling { get; set; }

    /// <summary>Whether the frame is progressive (SOF2 or SOF10).</summary>
    public bool Progressive { get; set; }

    /// <summary>Whether the frame is arithmetic-coded (SOF9 or SOF10).</summary>
    public bool Arithmetic { get; set; }

    /// <summary>Sample precision: 8 or 12 bits.</summary>
    public int Precision { get; set; } = 8;

    /// <summary>The Adobe APP14 transform flag (0 none, 1 YCbCr, 2 YCCK), or null when there is no Adobe segment.</summary>
    public int? AdobeTransform { get; set; }

    /// <summary>
    /// The quality the quantisation tables correspond to on the scale of ITU-T T.81 Annex K
    /// scaling, 1–100, or null when the tables are not scaled Annex K tables at all.
    /// </summary>
    public int? Quality { get; set; }

    /// <summary>The text of COM segments, in order.</summary>
    public List<string> Comments { get; } = [];

    /// <summary>
    /// The Photoshop image resources of APP13 other than the IPTC records (resource 0x0404, which
    /// is <see cref="ImageMetadata.Iptc"/>), as the "8BIM" resource blocks were stored; null when
    /// there were none. The encoder writes them back with the IPTC records.
    /// </summary>
    public byte[]? PhotoshopResources { get; set; }

    /// <inheritdoc/>
    public IFormatMetadata Clone()
    {
        var copy = new JpegMetadata
        {
            ColorType = ColorType,
            Subsampling = Subsampling,
            Progressive = Progressive,
            Arithmetic = Arithmetic,
            Precision = Precision,
            AdobeTransform = AdobeTransform,
            Quality = Quality,
            PhotoshopResources = (byte[]?)PhotoshopResources?.Clone(),
        };
        copy.Comments.AddRange(Comments);
        return copy;
    }
}

/// <summary>
/// Collects what JPEG segments say beyond the pixels -- APPn blocks, COM, DQT, SOF, Adobe -- into
/// <see cref="ImageMetadata"/> and <see cref="JpegMetadata"/>. Shared by decoding and identifying.
/// </summary>
internal sealed class JpegMetadataReader(LoadOptions options)
{
    private static readonly byte[] XmpId = "http://ns.adobe.com/xap/1.0/\0"u8.ToArray();
    private static readonly byte[] ExtendedXmpId = "http://ns.adobe.com/xmp/extension/\0"u8.ToArray();

    private readonly ImageMetadata _metadata = new();
    private readonly JpegMetadata _jpeg = new();
    private readonly ushort[]?[] _quant = new ushort[4][];
    private SortedDictionary<int, byte[]>? _icc;
    private List<byte>? _photoshop;
    private Dictionary<string, (uint Length, SortedDictionary<uint, byte[]> Parts)>? _extended;
    private long _extendedBytes;
    private int[]? _sampling; // H, V per component
    private int _components;
    private bool _jfif;
    private int _firstComponentId;

    public ImageMetadata Metadata => _metadata;

    /// <summary>A segment's marker and body, in file order.</summary>
    public void Segment(byte marker, ReadOnlySpan<byte> body)
    {
        switch (marker)
        {
            case >= 0xC0 and <= 0xCF when marker is not (0xC4 or 0xC8 or 0xCC):
                Frame(marker, body);
                return;
            case 0xDB:
                Quantization(body);
                return;
            case 0xE0:
                Jfif(body);
                return;
            case 0xEE when body.Length >= 12 && body.StartsWith("Adobe"u8):
                _jpeg.AdobeTransform = body[11];
                return;
        }

        if (options.SkipMetadata || body.Length > options.MaxAncillaryBytes)
        {
            return;
        }

        switch (marker)
        {
            case 0xE1 when body.StartsWith("Exif\0\0"u8):
                _metadata.Exif ??= body[6..].ToArray();
                break;
            case 0xE1 when body.StartsWith(XmpId):
                _metadata.Xmp ??= body[XmpId.Length..].ToArray();
                break;
            case 0xE1 when body.StartsWith(ExtendedXmpId):
                ExtendedXmp(body[ExtendedXmpId.Length..]);
                break;
            case 0xE2 when body.Length >= 14 && body.StartsWith("ICC_PROFILE\0"u8):
                (_icc ??= [])[body[12]] = body[14..].ToArray();
                break;
            case 0xED when body.StartsWith("Photoshop 3.0\0"u8):
                // Large resource blocks continue over several APP13 segments: join them.
                (_photoshop ??= []).AddRange(body[14..]);
                break;
            case 0xFE:
                _jpeg.Comments.Add(System.Text.Encoding.Latin1.GetString(body.TrimEnd((byte)0)));
                break;
        }
    }

    private void Frame(byte marker, ReadOnlySpan<byte> body)
    {
        if (body.Length < 6)
        {
            return;
        }

        _jpeg.Progressive = marker is 0xC2 or 0xCA;
        _jpeg.Arithmetic = marker >= 0xC9;
        _jpeg.Precision = body[0];
        // A later frame header replaces an earlier one entirely, or not at all.
        var components = body[5];
        if (body.Length < 6 + components * 3)
        {
            return;
        }

        _components = components;
        _sampling = new int[_components * 2];
        for (var i = 0; i < _components; i++)
        {
            _sampling[i * 2] = body[7 + i * 3] >> 4;
            _sampling[i * 2 + 1] = body[7 + i * 3] & 15;
        }

        _firstComponentId = _components > 0 ? body[6] : 0;
    }

    private void Quantization(ReadOnlySpan<byte> body)
    {
        while (body.Length > 0)
        {
            var precision = body[0] >> 4;
            var id = body[0] & 3;
            var size = precision == 0 ? 64 : 128;
            if (body.Length < 1 + size)
            {
                return;
            }

            var table = new ushort[64];
            for (var k = 0; k < 64; k++)
            {
                table[JpegConstants.NaturalOrder[k]] = precision == 0 ? body[1 + k] : BinaryPrimitives.ReadUInt16BigEndian(body[(1 + k * 2)..]);
            }

            _quant[id] = table;
            body = body[(1 + size)..];
        }
    }

    private void Jfif(ReadOnlySpan<byte> body)
    {
        if (body.Length < 12 || !body.StartsWith("JFIF\0"u8))
        {
            return;
        }

        _jfif = true;
        var x = BinaryPrimitives.ReadUInt16BigEndian(body[8..]);
        var y = BinaryPrimitives.ReadUInt16BigEndian(body[10..]);
        if (x > 0 && y > 0)
        {
            _metadata.Resolution = new Resolution(x, y, body[7] switch
            {
                1 => ResolutionUnit.PerInch,
                2 => ResolutionUnit.PerCentimeter,
                _ => ResolutionUnit.AspectRatio,
            });
        }
    }

    /// <summary>One part of extended XMP (XMP part 3, 1.1.3.1): GUID, full length, offset, data.</summary>
    private void ExtendedXmp(ReadOnlySpan<byte> body)
    {
        if (body.Length < 40)
        {
            return;
        }

        var guid = System.Text.Encoding.ASCII.GetString(body[..32]);
        var length = BinaryPrimitives.ReadUInt32BigEndian(body[32..]);
        var offset = BinaryPrimitives.ReadUInt32BigEndian(body[36..]);
        var part = body[40..];
        if (length > (uint)options.MaxAncillaryBytes || offset > length || part.Length > length - offset)
        {
            return;
        }

        // Parts are kept as they come, so memory follows what the file holds, not what it claims.
        _extended ??= [];
        if (!_extended.TryGetValue(guid, out var entry))
        {
            if (_extended.Count >= 4)
            {
                return; // a bound on what hostile input can make us hold
            }

            entry = (length, []);
            _extended[guid] = entry;
        }

        if (entry.Length != length || _extendedBytes + part.Length > options.MaxAncillaryBytes)
        {
            return;
        }

        _extendedBytes += part.Length;
        entry.Parts[offset] = part.ToArray();
    }

    /// <summary>The extended XMP of <paramref name="guid"/> when its parts cover it exactly, else null.</summary>
    private byte[]? Extended(string guid)
    {
        if (_extended is null || !_extended.TryGetValue(guid, out var entry))
        {
            return null;
        }

        var data = new byte[entry.Length];
        var covered = 0u;
        foreach (var (offset, part) in entry.Parts)
        {
            if (offset > covered)
            {
                return null; // a gap
            }

            part.CopyTo(data.AsSpan((int)offset));
            covered = Math.Max(covered, offset + (uint)part.Length);
        }

        return covered == entry.Length ? data : null;
    }

    /// <summary>Everything collected, with the format metadata attached.</summary>
    public ImageMetadata Finish()
    {
        if (_icc is not null)
        {
            _metadata.Icc = _icc.Values.SelectMany(b => b).ToArray();
        }

        if (_photoshop is not null)
        {
            Photoshop([.. _photoshop]);
        }

        if (_metadata.Xmp is { } xmp && _extended is not null && XmpProfile.ExtendedGuid(xmp) is { } guid && Extended(guid) is { } extended)
        {
            _metadata.Xmp = XmpProfile.MergeExtended(xmp, extended);
        }

        _jpeg.ColorType = ColorType();
        _jpeg.Subsampling = Subsampling();
        _jpeg.Quality = EstimateQuality(_quant[0], _quant[1]);
        _metadata.Quality = _jpeg.Quality;
        _metadata.SetFormatMetadata(_jpeg);
        return _metadata;
    }

    /// <summary>The IPTC records (resource 0x0404) into <see cref="ImageMetadata.Iptc"/>, every other resource kept as it was.</summary>
    private void Photoshop(byte[] data)
    {
        var others = new List<byte>();
        var p = 0;
        while (p + 12 <= data.Length && data.AsSpan(p, 4).SequenceEqual("8BIM"u8))
        {
            var id = (data[p + 4] << 8) | data[p + 5];
            var q = p + 6 + ((data[p + 6] + 2) & ~1);
            if (q + 4 > data.Length)
            {
                break;
            }

            var size = (long)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(q));
            q += 4;
            if (q + size > data.Length)
            {
                break;
            }

            var end = (int)Math.Min(data.Length, q + ((size + 1) & ~1L));
            if (id == 0x0404)
            {
                _metadata.Iptc ??= data.AsSpan(q, (int)size).ToArray();
            }
            else if (id != 0x0425)
            {
                // 0x0425 is the digest of the IPTC records; the encoder writes it afresh.
                others.AddRange(data.AsSpan(p, end - p));
            }

            p = end;
        }

        if (others.Count > 0)
        {
            _jpeg.PhotoshopResources = [.. others];
        }
    }

    private JpegColorType ColorType()
    {
        switch (_components)
        {
            case 1:
                return JpegColorType.Luminance;
            case 3:
                return _jpeg.AdobeTransform == 0 || (!_jfif && _jpeg.AdobeTransform is null && _firstComponentId == 'R')
                    ? JpegColorType.Rgb
                    : JpegColorType.YCbCr;
            case 4:
                return _jpeg.AdobeTransform == 2 ? JpegColorType.Ycck : JpegColorType.Cmyk;
            default:
                return JpegColorType.YCbCr;
        }
    }

    private JpegSubsampling? Subsampling()
    {
        if (_sampling is null || _components < 3)
        {
            return null;
        }

        // Both chroma components sampled alike; the ratio is luma's factors over theirs.
        int h0 = _sampling[0], v0 = _sampling[1], hc = _sampling[2], vc = _sampling[3];
        if (hc == 0 || vc == 0 || _sampling[4] != hc || _sampling[5] != vc || h0 % hc != 0 || v0 % vc != 0)
        {
            return null;
        }

        return (h0 / hc, v0 / vc) switch
        {
            (1, 1) => JpegSubsampling.Ratio444,
            (2, 1) => JpegSubsampling.Ratio422,
            (2, 2) => JpegSubsampling.Ratio420,
            (4, 1) => JpegSubsampling.Ratio411,
            (4, 2) => JpegSubsampling.Ratio410,
            _ => null,
        };
    }

    /// <summary>
    /// The quality whose Annex K scaling (as <see cref="JpegEncoder"/> applies it) comes closest to
    /// the luma table, and the chroma table when there is one; null when even the closest is far off.
    /// </summary>
    /// <summary>
    /// Annex K's luma and chroma tables as <see cref="JpegEncoder"/> scales them for each quality
    /// from 1 to 100: 128 entries per quality, luma first, in natural order.
    /// </summary>
    private static readonly Lazy<ushort[]> AnnexKTables = new(() =>
    {
        var tables = new ushort[100 * 128];
        for (var q = 1; q <= 100; q++)
        {
            var scale = q < 50 ? 5000 / q : 200 - q * 2;
            for (var i = 0; i < 64; i++)
            {
                tables[(q - 1) * 128 + i] = (ushort)Math.Clamp((JpegEncoder.LumaBase[i] * scale + 50) / 100, 1, 255);
                tables[(q - 1) * 128 + 64 + i] = (ushort)Math.Clamp((JpegEncoder.ChromaBase[i] * scale + 50) / 100, 1, 255);
            }
        }

        return tables;
    });

    internal static int? EstimateQuality(ushort[]? luma, ushort[]? chroma)
    {
        if (luma is null)
        {
            return null;
        }

        // The scale the luma table implies (its sum against Annex K's) gives the quality to within
        // rounding; the neighbours around it decide.
        long sum = 0, baseSum = 0, total = 0;
        for (var i = 0; i < 64; i++)
        {
            sum += luma[i];
            baseSum += JpegEncoder.LumaBase[i];
            total += luma[i] + (chroma?[i] ?? 0);
        }

        var scale = sum * 100.0 / baseSum;
        var guess = scale <= 100 ? (int)Math.Round((200 - scale) / 2) : (int)Math.Round(5000 / scale);
        var best = 0;
        var bestError = long.MaxValue;
        for (var q = guess <= 30 ? 1 : guess - 3; q <= Math.Min(100, guess + 3); q++) // clamping to 255 hides low qualities: search all of them
        {
            var scaled = AnnexKTables.Value.AsSpan((q - 1) * 128, 128);
            var error = Error(luma, scaled[..64]);
            if (chroma is not null)
            {
                error += Error(chroma, scaled[64..]);
            }

            if (error < bestError)
            {
                bestError = error;
                best = q;
                if (error == 0)
                {
                    break; // nothing later can beat an exact match, and ties go to the lower quality
                }
            }
        }

        // Tables unlike Annex K's (a custom design) have no meaningful quality: an average
        // deviation of more than a quarter of the table values means "not scaled Annex K".
        return bestError <= total / 4.0 ? best : null;

        // The summed distance of two 64-entry tables.
        static long Error(ReadOnlySpan<ushort> actual, ReadOnlySpan<ushort> expected)
        {
            if (Vector128.IsHardwareAccelerated)
            {
                var sum = Vector128<uint>.Zero;
                for (var i = 0; i < 64; i += Vector128<ushort>.Count)
                {
                    var a = Vector128.Create(actual.Slice(i, Vector128<ushort>.Count));
                    var e = Vector128.Create(expected.Slice(i, Vector128<ushort>.Count));
                    var (low, high) = Vector128.Widen(Vector128.Max(a, e) - Vector128.Min(a, e));
                    sum += low + high;
                }

                return Vector128.Sum(sum);
            }

            long total = 0;
            for (var i = 0; i < 64; i++)
            {
                total += Math.Abs(actual[i] - expected[i]);
            }

            return total;
        }
    }
}
