using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Indiko.Imaging.Metadata;

/// <summary>
/// An XMP packet (XMP specification part 1, section 7: the packet wrapper around an RDF/XML
/// document). The packet's bytes are the source of truth; <see cref="GetDocument"/> parses them
/// and <see cref="SetDocument"/> serialises a document back into a padded packet.
/// </summary>
public sealed class XmpProfile
{
    /// <summary>The packet id every XMP packet carries (XMP part 1, 7.3.2).</summary>
    public const string PacketId = "W5M0MpCehiHzreSzNTczkc9d";

    /// <summary>The RDF namespace.</summary>
    public static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";

    /// <summary>The adobe:ns:meta/ namespace of the x:xmpmeta element.</summary>
    public static readonly XNamespace Meta = "adobe:ns:meta/";

    /// <summary>The xmpNote namespace, which holds HasExtendedXMP.</summary>
    public static readonly XNamespace XmpNote = "http://ns.adobe.com/xmp/note/";

    private byte[] _packet;

    /// <summary>A profile holding <paramref name="packet"/> (UTF-8, with or without the packet wrapper).</summary>
    public XmpProfile(byte[] packet)
    {
        ArgumentNullException.ThrowIfNull(packet);
        _packet = (byte[])packet.Clone();
    }

    /// <summary>A profile holding <paramref name="document"/>, wrapped and padded.</summary>
    public XmpProfile(XDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        _packet = Serialize(document, DefaultPadding);
    }

    /// <summary>The padding <see cref="SetDocument"/> adds by default: 2 KiB, as part 1 recommends, so the packet can be edited in place.</summary>
    public const int DefaultPadding = 2048;

    /// <summary>The packet's bytes.</summary>
    public byte[] ToBytes() => (byte[])_packet.Clone();

    /// <summary>The packet as text.</summary>
    public override string ToString() => Decode(_packet);

    /// <summary>
    /// The packet parsed as XML. The packet wrapper's processing instructions are kept in the
    /// document. DTDs are refused and no external resources are resolved.
    /// </summary>
    /// <exception cref="InvalidImageContentException">The packet is not well-formed XML.</exception>
    public XDocument GetDocument() => Parse(_packet);

    /// <summary>Replace the packet with <paramref name="document"/>, wrapped and with <paramref name="padding"/> bytes of padding.</summary>
    public void SetDocument(XDocument document, int padding = DefaultPadding)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentOutOfRangeException.ThrowIfNegative(padding);
        _packet = Serialize(document, padding);
    }

    internal static XDocument Parse(byte[] packet)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreWhitespace = false,
            MaxCharactersFromEntities = 1024,
        };

        try
        {
            using var text = new StringReader(Decode(packet));
            using var reader = XmlReader.Create(text, settings);
            return XDocument.Load(reader, System.Xml.Linq.LoadOptions.PreserveWhitespace);
        }
        catch (XmlException e)
        {
            throw new InvalidImageContentException("The XMP packet is not well-formed XML: " + e.Message, e);
        }
    }

    /// <summary>The text of a packet: UTF-8, or UTF-16/32 when it starts with a byte-order mark.</summary>
    private static string Decode(byte[] packet)
    {
        var span = packet.AsSpan();
        var text = span.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]) ? Encoding.BigEndianUnicode.GetString(span[2..])
            : span.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]) ? Encoding.Unicode.GetString(span[2..])
            : Encoding.UTF8.GetString(span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? span[3..] : span);

        // Writers pad after the end processing instruction too, and some leave NULs.
        return text.TrimEnd('\0');
    }

    /// <summary>The document as a packet: the begin instruction, the XML, padding, and the end instruction marking the packet writable.</summary>
    internal static byte[] Serialize(XDocument document, int padding)
    {
        // The wrapper is written here; any the document carries is left out.
        var root = document.Root ?? throw new ArgumentException("The XMP document has no root element.", nameof(document));
        var settings = new XmlWriterSettings
        {
            OmitXmlDeclaration = true,
            Encoding = new UTF8Encoding(false),
            Indent = false,
        };

        var builder = new StringBuilder();
        builder.Append("<?xpacket begin=\"﻿\" id=\"").Append(PacketId).Append("\"?>\n");
        using (var writer = XmlWriter.Create(builder, settings))
        {
            root.WriteTo(writer);
        }

        builder.Append('\n');
        for (var written = 0; written < padding; written += 100)
        {
            builder.Append(' ', Math.Min(99, padding - written)).Append('\n');
        }

        builder.Append("<?xpacket end=\"w\"?>");
        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    // ---------------- extended XMP in JPEG (XMP part 3, 1.1.3.1) ----------------

    /// <summary>The most bytes of a standard XMP packet in one JPEG APP1 segment.</summary>
    internal const int MaxStandardPacket = 65502;

    /// <summary>The most bytes of extended XMP in one JPEG APP1 segment.</summary>
    internal const int MaxExtendedChunk = 65400;

    /// <summary>The GUID the main packet names in xmpNote:HasExtendedXMP, or null.</summary>
    internal static string? ExtendedGuid(byte[] packet)
    {
        // A cheap check first: most packets have no extension.
        if (packet.AsSpan().IndexOf("HasExtendedXMP"u8) < 0)
        {
            return null;
        }

        try
        {
            var document = Parse(packet);
            foreach (var element in document.Descendants())
            {
                if (element.Attribute(XmpNote + "HasExtendedXMP") is { } attribute)
                {
                    return attribute.Value;
                }

                if (element.Name == XmpNote + "HasExtendedXMP")
                {
                    return element.Value;
                }
            }
        }
        catch (InvalidImageContentException)
        {
        }

        return null;
    }

    /// <summary>
    /// The main packet with the extended XMP's properties merged in and HasExtendedXMP removed.
    /// On any failure, the main packet as it was.
    /// </summary>
    internal static byte[] MergeExtended(byte[] main, byte[] extended)
    {
        try
        {
            var document = Parse(main);
            var extension = Parse(extended);
            var rdf = document.Descendants(Rdf + "RDF").FirstOrDefault();
            if (rdf is null)
            {
                return main;
            }

            foreach (var element in document.Descendants().ToList())
            {
                element.Attribute(XmpNote + "HasExtendedXMP")?.Remove();
                if (element.Name == XmpNote + "HasExtendedXMP")
                {
                    element.Remove();
                }
            }

            foreach (var description in extension.Descendants(Rdf + "Description").ToList())
            {
                rdf.Add(new XElement(description));
            }

            return Serialize(document, DefaultPadding);
        }
        catch (InvalidImageContentException)
        {
            return main;
        }
    }

    /// <summary>
    /// Split a packet too large for one JPEG segment: a small main packet naming the extension's
    /// GUID, and the full serialised XMP (without wrapper) as the extension. The GUID is the
    /// MD5 digest of the extension, as 32 upper-case hexadecimal digits.
    /// </summary>
    internal static (byte[] Main, byte[] Extended, string Guid)? Split(byte[] packet)
    {
        XDocument document;
        try
        {
            document = Parse(packet);
        }
        catch (InvalidImageContentException)
        {
            return null;
        }

        if (document.Root is not { } root)
        {
            return null;
        }

        var settings = new XmlWriterSettings { OmitXmlDeclaration = true, Encoding = new UTF8Encoding(false) };
        var builder = new StringBuilder();
        using (var writer = XmlWriter.Create(builder, settings))
        {
            root.WriteTo(writer);
        }

        var extended = Encoding.UTF8.GetBytes(builder.ToString());
        string guid;
        try
        {
#pragma warning disable CA5351 // XMP part 3 defines the GUID as the MD5 digest; it is an identifier, not a security measure.
            guid = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(extended));
#pragma warning restore CA5351
        }
        catch (PlatformNotSupportedException)
        {
            return null;
        }

        var main = new XDocument(
            new XElement(Meta + "xmpmeta",
                new XAttribute(XNamespace.Xmlns + "x", Meta.NamespaceName),
                new XElement(Rdf + "RDF",
                    new XAttribute(XNamespace.Xmlns + "rdf", Rdf.NamespaceName),
                    new XElement(Rdf + "Description",
                        new XAttribute(Rdf + "about", string.Empty),
                        new XAttribute(XNamespace.Xmlns + "xmpNote", XmpNote.NamespaceName),
                        new XAttribute(XmpNote + "HasExtendedXMP", guid)))));
        return (Serialize(main, 0), extended, guid);
    }
}
