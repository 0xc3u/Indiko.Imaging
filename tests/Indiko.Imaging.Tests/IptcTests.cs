using System.Text;
using Indiko.Imaging.Formats.Jpeg;
using Indiko.Imaging.Formats.Tiff;
using Indiko.Imaging.Metadata;

namespace Indiko.Imaging.Tests;

/// <summary>IPTC-IIM 4.2 records: hand-built datasets, character sets, extended lengths, and the JPEG and TIFF wrappers.</summary>
public sealed class IptcTests
{
    /// <summary>A dataset as IIM 1.5 lays it out: tag marker, record, dataset, length (extended past 32767), data.</summary>
    private static byte[] DataSet(byte record, byte dataSet, byte[] value)
    {
        if (value.Length < 0x8000)
        {
            return [0x1C, record, dataSet, (byte)(value.Length >> 8), (byte)value.Length, .. value];
        }

        return [0x1C, record, dataSet, 0x80, 4, (byte)(value.Length >> 24), (byte)(value.Length >> 16), (byte)(value.Length >> 8), (byte)value.Length, .. value];
    }

    private static readonly byte[] LongCaption = Encoding.ASCII.GetBytes(new string('c', 40000));

    private static byte[] HandBuilt() =>
    [
        .. DataSet(1, 90, [0x1B, (byte)'%', (byte)'G']),
        .. DataSet(2, 0, [0, 4]),
        .. DataSet(2, 5, "Title"u8.ToArray()),
        .. DataSet(2, 25, "one"u8.ToArray()),
        .. DataSet(2, 25, "Grüße"u8.ToArray()),
        .. DataSet(2, 80, "Ann"u8.ToArray()),
        .. DataSet(2, 80, "Bob"u8.ToArray()),
        .. DataSet(2, 120, LongCaption),
    ];

    [Fact]
    public void HandBuiltRecordsReadWithRepeatsAndExtendedLengths()
    {
        var profile = IptcProfile.Parse(HandBuilt());
        Assert.False(profile.HadDamage);
        Assert.True(profile.IsUtf8);
        Assert.Equal("Title", profile.ObjectName);
        Assert.Equal(["one", "Grüße"], profile.Keywords);
        Assert.Equal(["Ann", "Bob"], profile.Bylines);
        Assert.Equal(40000, profile.Caption!.Length);
        Assert.Equal(8, profile.DataSets.Count);
        Assert.Equal(HandBuilt(), profile.ToBytes()); // unchanged: the same bytes
    }

    [Fact]
    public void AChangedProfileIsWrittenInRecordOrderWithExtendedLengths()
    {
        var profile = IptcProfile.Parse(HandBuilt());
        profile.AddValue(IptcTag.Keywords, "three");
        profile.SetValue(IptcTag.Headline, "Head");
        var bytes = profile.ToBytes();
        var read = IptcProfile.Parse(bytes);
        Assert.Equal(["one", "Grüße", "three"], read.Keywords);
        Assert.Equal("Head", read.Headline);
        Assert.Equal(LongCaption.Length, read.DataSets.Single(d => d.Tag == IptcTag.Caption).Value.Length);
        var records = read.DataSets.Select(d => d.Tag.Record).ToList();
        Assert.Equal(records.Order(), records);
        Assert.Equal(IptcTag.CodedCharacterSet, read.DataSets[0].Tag);
    }

    [Fact]
    public void TextThatIsNotAsciiMarksTheBlockAsUtf8()
    {
        var profile = new IptcProfile();
        profile.SetValue(IptcTag.ObjectName, "plain");
        Assert.DoesNotContain(profile.DataSets, d => d.Tag == IptcTag.CodedCharacterSet);

        profile.AddValue(IptcTag.Keywords, "Ærø");
        var bytes = profile.ToBytes();
        Assert.Equal(DataSet(1, 90, [0x1B, (byte)'%', (byte)'G']), bytes[..8]);
        var read = IptcProfile.Parse(bytes);
        Assert.True(read.IsUtf8);
        Assert.Equal(["Ærø"], read.Keywords);
        Assert.Equal("plain", read.ObjectName);

        // The application record gets its version.
        Assert.Contains(read.DataSets, d => d.Tag == IptcTag.RecordVersion && d.Value.SequenceEqual(new byte[] { 0, 4 }));
    }

    [Fact]
    public void TextWithoutAMarkerReadsAsLatin1UnlessItIsUtf8()
    {
        byte[] latin1 = [.. DataSet(2, 5, [0x47, 0xFC, 0x6E]), .. DataSet(2, 120, "Grüße"u8.ToArray())];
        var profile = IptcProfile.Parse(latin1);
        Assert.False(profile.IsUtf8);
        Assert.Equal("Gün", profile.ObjectName);
        Assert.Equal("Grüße", profile.Caption);

        // Adding UTF-8 text converts the Latin-1 value, so both still read the same.
        profile.AddValue(IptcTag.Keywords, "東京");
        var read = IptcProfile.Parse(profile.ToBytes());
        Assert.Equal("Gün", read.ObjectName);
        Assert.Equal(["東京"], read.Keywords);
    }

    [Fact]
    public void DamageStopsReadingWhenToleratedAndIsAnErrorWhenStrict()
    {
        byte[] truncated = [.. DataSet(2, 5, "ok"u8.ToArray()), 0x1C, 2, 120, 0, 50, (byte)'x'];
        var profile = IptcProfile.Parse(truncated, DecodeIntegrity.TolerateAncillary);
        Assert.True(profile.HadDamage);
        Assert.Equal("ok", profile.ObjectName);
        Assert.Throws<InvalidImageContentException>(() => IptcProfile.Parse(truncated, DecodeIntegrity.Strict));

        byte[] junk = [.. DataSet(2, 5, "ok"u8.ToArray()), 0x55, 1, 2];
        Assert.True(IptcProfile.Parse(junk, DecodeIntegrity.TolerateAncillary).HadDamage);
        Assert.Throws<InvalidImageContentException>(() => IptcProfile.Parse(junk, DecodeIntegrity.Strict));

        // Zero padding after the records is not damage.
        Assert.False(IptcProfile.Parse([.. DataSet(2, 5, "ok"u8.ToArray()), 0, 0, 0], DecodeIntegrity.Strict).HadDamage);
        Assert.Throws<InvalidImageContentException>(() => IptcProfile.Parse(HandBuilt(), DecodeIntegrity.Strict, maxBytes: 100));
    }

    [Fact]
    public void JpegWrapsTheRecordsInAPhotoshopResourceAndKeepsTheOthers()
    {
        using var image = Image.Create(16, 16, PixelFormat.Rgb8);
        var iptc = HandBuilt()[..33]; // the first four datasets: short ones
        image.Metadata.Iptc = iptc;

        // A resolution resource (0x03ED) and a named resource with an odd size, as a source might hold them.
        byte[] others =
        [
            .. "8BIM"u8, 0x03, 0xED, 0, 0, 0, 0, 0, 4, 1, 2, 3, 4,
            .. "8BIM"u8, 0x04, 0x0C, 3, (byte)'a', (byte)'b', (byte)'c', 0, 0, 0, 3, 7, 8, 9, 0,
        ];
        var jpeg = new JpegMetadata { PhotoshopResources = others };
        image.Metadata.SetFormatMetadata(jpeg);

        using var stream = new MemoryStream();
        image.Save(stream, new JpegEncoder());
        var bytes = stream.ToArray();
        Assert.True(bytes.AsSpan().IndexOf("Photoshop 3.0\08BIM"u8) > 0);

        using var read = Image.Load(bytes);
        Assert.Equal(iptc, read.Metadata.Iptc);
        Assert.Equal(others, read.Metadata.GetFormatMetadata<JpegMetadata>()!.PhotoshopResources);
        Assert.Equal(iptc, Image.Identify(bytes).Metadata.Iptc);
    }

    [Fact]
    public void LargeRecordsSpanSeveralApp13Segments()
    {
        using var image = Image.Create(8, 8, PixelFormat.Rgb8);
        image.Metadata.Iptc = HandBuilt(); // 40 KB caption plus the rest
        var big = new IptcProfile();
        big.SetValue(IptcTag.Caption, new string('z', 100000));
        image.Metadata.SetIptcProfile(big);

        using var stream = new MemoryStream();
        image.Save(stream, new JpegEncoder());
        using var read = Image.Load(stream.ToArray());
        Assert.Equal(100000, read.Metadata.GetIptcProfile()!.Caption!.Length);
    }

    [Fact]
    public void TiffCarriesTheRecordsInTag33723()
    {
        using var image = Image.Create(8, 8, PixelFormat.Rgb8);
        image.Metadata.Iptc = HandBuilt();
        using var stream = new MemoryStream();
        image.Save(stream, new TiffEncoder());
        using var read = Image.Load(stream.ToArray());
        Assert.Equal(HandBuilt(), read.Metadata.Iptc);
        Assert.Equal(["one", "Grüße"], read.Metadata.GetIptcProfile()!.Keywords);
    }
}
