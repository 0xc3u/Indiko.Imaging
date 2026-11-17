using System.Buffers.Binary;
using System.Text;
using System.Xml.Linq;
using Indiko.Imaging.Formats.Gif;
using Indiko.Imaging.Formats.Jpeg;
using Indiko.Imaging.Formats.Png;
using Indiko.Imaging.Formats.Tiff;
using Indiko.Imaging.Metadata;

namespace Indiko.Imaging.Tests;

/// <summary>XMP packets (XMP part 1) and their JPEG carriage, including extended XMP (part 3).</summary>
public sealed class XmpTests
{
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";

    /// <summary>An XMP document with one rdf:Description holding dc:title (and, optionally, a long dc:description).</summary>
    private static XDocument Document(string title, int descriptionLength = 0)
    {
        var description = new XElement(XmpProfile.Rdf + "Description",
            new XAttribute(XmpProfile.Rdf + "about", string.Empty),
            new XAttribute(XNamespace.Xmlns + "dc", Dc.NamespaceName),
            new XElement(Dc + "title", title));
        if (descriptionLength > 0)
        {
            description.Add(new XElement(Dc + "description", new string('d', descriptionLength)));
        }

        return new XDocument(new XElement(XmpProfile.Meta + "xmpmeta",
            new XAttribute(XNamespace.Xmlns + "x", XmpProfile.Meta.NamespaceName),
            new XElement(XmpProfile.Rdf + "RDF", new XAttribute(XNamespace.Xmlns + "rdf", XmpProfile.Rdf.NamespaceName), description)));
    }

    private static string? Title(byte[]? packet) =>
        packet is null ? null : new XmpProfile(packet).GetDocument().Descendants(Dc + "title").FirstOrDefault()?.Value;

    [Fact]
    public void ADocumentIsWrappedInAPaddedWritablePacket()
    {
        var profile = new XmpProfile(Document("Grüße"));
        var text = Encoding.UTF8.GetString(profile.ToBytes());
        Assert.StartsWith("<?xpacket begin=\"﻿\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>", text);
        Assert.EndsWith("<?xpacket end=\"w\"?>", text);
        Assert.True(text.Length - text.TrimEnd().Length >= 0);
        Assert.Contains(new string(' ', 99), text);
        Assert.Equal("Grüße", Title(profile.ToBytes()));

        // The document read back keeps the wrapper's instructions; setting it again does not double them.
        var document = profile.GetDocument();
        Assert.Contains(document.Nodes(), n => n is XProcessingInstruction { Target: "xpacket" });
        profile.SetDocument(document, padding: 0);
        var again = Encoding.UTF8.GetString(profile.ToBytes());
        Assert.Equal(1, CountOf(again, "<?xpacket begin"));
        Assert.Equal(1, CountOf(again, "<?xpacket end"));
        Assert.Equal("Grüße", Title(profile.ToBytes()));
    }

    private static int CountOf(string text, string part)
    {
        var count = 0;
        for (var i = text.IndexOf(part, StringComparison.Ordinal); i >= 0; i = text.IndexOf(part, i + 1, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    [Fact]
    public void DocumentTypeDefinitionsAreRefused()
    {
        var hostile = "<?xml version=\"1.0\"?><!DOCTYPE x [<!ENTITY a \"aaaa\">]><x>&a;</x>"u8.ToArray();
        Assert.Throws<InvalidImageContentException>(() => new XmpProfile(hostile).GetDocument());
        Assert.Throws<InvalidImageContentException>(() => new XmpProfile("<x>"u8.ToArray()).GetDocument());
    }

    [Fact]
    public void ThePacketCarriesOverInEveryFormatThatHasAPlaceForIt()
    {
        var packet = new XmpProfile(Document("carried")).ToBytes();
        foreach (var encoder in new Formats.ImageEncoder[] { new JpegEncoder(), new PngEncoder(), new TiffEncoder(), new GifEncoder() })
        {
            using var image = Image.Create(8, 8, PixelFormat.Rgb8);
            image.Metadata.Xmp = packet;
            using var stream = new MemoryStream();
            image.Save(stream, encoder);
            using var read = Image.Load(stream.ToArray());
            Assert.Equal(packet, read.Metadata.Xmp);
            Assert.Equal("carried", read.Metadata.GetXmpProfile()!.GetDocument().Descendants(Dc + "title").Single().Value);
        }
    }

    [Fact]
    public void JpegSplitsALargePacketIntoExtendedXmpAndJoinsItAgain()
    {
        using var image = Image.Create(8, 8, PixelFormat.Rgb8);
        image.Metadata.SetXmpProfile(new XmpProfile(Document("big", descriptionLength: 200000)));
        using var stream = new MemoryStream();
        image.Save(stream, new JpegEncoder());
        var bytes = stream.ToArray();

        // At least four APP1 segments of extended XMP, each under 64 KB.
        var extensions = CountOf(Encoding.Latin1.GetString(bytes), "http://ns.adobe.com/xmp/extension/");
        Assert.True(extensions >= 4, $"{extensions} extended segments");

        using var read = Image.Load(bytes);
        var document = read.Metadata.GetXmpProfile()!.GetDocument();
        Assert.Equal("big", document.Descendants(Dc + "title").Single().Value);
        Assert.Equal(200000, document.Descendants(Dc + "description").Single().Value.Length);
        Assert.Empty(document.Descendants().Attributes(XmpProfile.XmpNote + "HasExtendedXMP"));
        Assert.Equal(200000, Image.Identify(bytes).Metadata.GetXmpProfile()!.GetDocument().Descendants(Dc + "description").Single().Value.Length);
    }

    /// <summary>An APP1 segment of extended XMP: identifier, GUID, full length, offset, data.</summary>
    private static byte[] ExtendedSegment(string guid, byte[] extended, int offset, int length)
    {
        var body = new List<byte>();
        body.AddRange("http://ns.adobe.com/xmp/extension/\0"u8.ToArray());
        body.AddRange(Encoding.ASCII.GetBytes(guid));
        var numbers = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(numbers, (uint)extended.Length);
        BinaryPrimitives.WriteUInt32BigEndian(numbers.AsSpan(4), (uint)offset);
        body.AddRange(numbers);
        body.AddRange(extended.AsSpan(offset, length).ToArray());
        return [0xFF, 0xE1, (byte)((body.Count + 2) >> 8), (byte)(body.Count + 2), .. body];
    }

    [Fact]
    public void ExtendedXmpIsJoinedWhateverTheOrderOfItsParts()
    {
        const string Guid = "0123456789ABCDEF0123456789ABCDEF";
        var main = Encoding.UTF8.GetBytes(
            "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">"
            + $"<rdf:Description rdf:about=\"\" xmlns:xmpNote=\"http://ns.adobe.com/xmp/note/\" xmpNote:HasExtendedXMP=\"{Guid}\"/>"
            + "</rdf:RDF></x:xmpmeta>");
        var extended = Encoding.UTF8.GetBytes(
            "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">"
            + "<rdf:Description rdf:about=\"\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\"><dc:title>from the extension</dc:title></rdf:Description>"
            + "</rdf:RDF></x:xmpmeta>");

        // A plain JPEG, with the main packet and the extension (second half first) inserted after SOI.
        using var image = Image.Create(8, 8, PixelFormat.Rgb8);
        using var stream = new MemoryStream();
        image.Save(stream, new JpegEncoder());
        var plain = stream.ToArray();
        var half = extended.Length / 2;
        byte[] app1 = [.. "http://ns.adobe.com/xap/1.0/\0"u8, .. main];
        byte[] file =
        [
            0xFF, 0xD8,
            0xFF, 0xE1, (byte)((app1.Length + 2) >> 8), (byte)(app1.Length + 2), .. app1,
            .. ExtendedSegment(Guid, extended, half, extended.Length - half),
            .. ExtendedSegment(Guid, extended, 0, half),
            .. plain[2..],
        ];

        using var read = Image.Load(file);
        Assert.Equal("from the extension", Title(read.Metadata.Xmp));

        // A part missing: the main packet as it was.
        byte[] incomplete = [0xFF, 0xD8, 0xFF, 0xE1, (byte)((app1.Length + 2) >> 8), (byte)(app1.Length + 2), .. app1, .. ExtendedSegment(Guid, extended, 0, half), .. plain[2..]];
        using var partial = Image.Load(incomplete);
        Assert.Equal(main, partial.Metadata.Xmp);
    }
}
