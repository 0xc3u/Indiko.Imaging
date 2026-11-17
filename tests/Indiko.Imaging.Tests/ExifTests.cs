using System.Buffers.Binary;
using Indiko.Imaging.Formats;
using Indiko.Imaging.Formats.Jpeg;
using Indiko.Imaging.Formats.Png;
using Indiko.Imaging.Formats.Tiff;
using Indiko.Imaging.Metadata;
using Indiko.Imaging.Processing;

namespace Indiko.Imaging.Tests;

/// <summary>EXIF blocks (CIPA DC-008 on TIFF 6.0 structure): parsing hand-built blocks, typed access, writing, damage.</summary>
public sealed class ExifTests
{
    /// <summary>A TIFF structure written by hand, field by field, in either byte order.</summary>
    private sealed class Block(bool bigEndian)
    {
        private readonly List<byte> _bytes = [];

        public int Length => _bytes.Count;

        public byte[] ToArray() => [.. _bytes];

        public void Header(uint firstIfd)
        {
            _bytes.AddRange(bigEndian ? "MM\0\x2A"u8.ToArray() : "II\x2A\0"u8.ToArray());
            U32(firstIfd);
        }

        public void U16(int value)
        {
            var b = new byte[2];
            if (bigEndian)
            {
                BinaryPrimitives.WriteUInt16BigEndian(b, (ushort)value);
            }
            else
            {
                BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)value);
            }

            _bytes.AddRange(b);
        }

        public void U32(uint value)
        {
            var b = new byte[4];
            if (bigEndian)
            {
                BinaryPrimitives.WriteUInt32BigEndian(b, value);
            }
            else
            {
                BinaryPrimitives.WriteUInt32LittleEndian(b, value);
            }

            _bytes.AddRange(b);
        }

        /// <summary>An entry whose value is <paramref name="inline"/> (four bytes, left-justified) or an offset.</summary>
        public void Entry(int tag, ExifDataType type, uint count, uint valueOrOffset, bool shortValue = false)
        {
            U16(tag);
            U16((int)type);
            U32(count);
            if (shortValue)
            {
                U16((int)valueOrOffset);
                U16(0);
            }
            else
            {
                U32(valueOrOffset);
            }
        }

        public void Bytes(ReadOnlySpan<byte> data) => _bytes.AddRange(data.ToArray());

        public void PadTo(int offset)
        {
            while (_bytes.Count < offset)
            {
                _bytes.Add(0);
            }
        }
    }

    private static readonly byte[] Thumbnail = [0xFF, 0xD8, 0xFF, 0xD9];

    /// <summary>
    /// IFD0 (Make, Orientation, EXIF and GPS pointers) → IFD1 (JPEG thumbnail); the EXIF IFD
    /// (ExposureTime, an unknown SLONG, MakerNote, interoperability pointer); the GPS IFD (latitude
    /// 48°51'29.6" N, longitude 2°17'40.2" E, altitude 35 m); the interoperability IFD ("R98").
    /// </summary>
    private static byte[] HandBuilt(bool bigEndian, int makerNoteOffset = 0)
    {
        var b = new Block(bigEndian);
        const int Ifd0 = 8, Make = 8 + 2 + 4 * 12 + 4; // 62
        const int Exif = Make + 6; // 68
        const int ExposureValue = Exif + 2 + 4 * 12 + 4; // 122
        const int MakerNoteDefault = ExposureValue + 8; // 130
        var makerNote = makerNoteOffset == 0 ? MakerNoteDefault : makerNoteOffset;
        var gps = makerNote + 16;
        var latitude = gps + 2 + 6 * 12 + 4;
        var longitude = latitude + 24;
        var altitude = longitude + 24;
        var interop = altitude + 8;
        var ifd1 = interop + 2 + 12 + 4;
        var thumbnail = ifd1 + 2 + 2 * 12 + 4;

        b.Header(Ifd0);
        b.U16(4);
        b.Entry(0x010F, ExifDataType.Ascii, 6, Make);
        b.Entry(0x0112, ExifDataType.Short, 1, 6, shortValue: true);
        b.Entry(0x8769, ExifDataType.Long, 1, Exif);
        b.Entry(0x8825, ExifDataType.Long, 1, (uint)gps);
        b.U32((uint)ifd1);
        b.Bytes("Canon\0"u8);

        b.U16(4);
        b.Entry(0x829A, ExifDataType.Rational, 1, ExposureValue);
        b.Entry(0x927C, ExifDataType.Undefined, 16, (uint)makerNote);
        b.Entry(0xA005, ExifDataType.Long, 1, (uint)interop);
        b.Entry(0xC000, ExifDataType.SLong, 1, unchecked((uint)-5));
        b.U32(0);
        b.U32(1);
        b.U32(250);
        b.PadTo(makerNote);
        b.Bytes("MAKER\0\x01\x02\x03\x04\x05\x06\x07\x08\x09\x0A"u8);

        b.U16(6);
        b.Entry(0x0000, ExifDataType.Byte, 4, BitConverter.IsLittleEndian && !bigEndian ? 0x00000302u : 0x02030000u);
        b.Entry(0x0001, ExifDataType.Ascii, 2, bigEndian ? 0x4E000000u : 0x0000004Eu); // "N"
        b.Entry(0x0002, ExifDataType.Rational, 3, (uint)latitude);
        b.Entry(0x0003, ExifDataType.Ascii, 2, bigEndian ? 0x45000000u : 0x00000045u); // "E"
        b.Entry(0x0004, ExifDataType.Rational, 3, (uint)longitude);
        b.Entry(0x0006, ExifDataType.Rational, 1, (uint)altitude);
        b.U32(0);
        foreach (var (n, d) in new[] { (48u, 1u), (51u, 1u), (296u, 10u), (2u, 1u), (17u, 1u), (402u, 10u), (35u, 1u) })
        {
            b.U32(n);
            b.U32(d);
        }

        b.U16(1);
        b.Entry(0x0001, ExifDataType.Ascii, 4, bigEndian ? 0x52393800u : 0x00383952u); // "R98"
        b.U32(0);

        b.U16(2);
        b.Entry(0x0201, ExifDataType.Long, 1, (uint)thumbnail);
        b.Entry(0x0202, ExifDataType.Long, 1, (uint)Thumbnail.Length);
        b.U32(0);
        b.Bytes(Thumbnail);
        return b.ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AHandBuiltBlockReadsInEitherByteOrder(bool bigEndian)
    {
        var profile = ExifProfile.Parse(HandBuilt(bigEndian));
        Assert.Equal(bigEndian, profile.BigEndian);
        Assert.False(profile.HadDamage);
        Assert.Equal("Canon", profile.Make);
        Assert.Equal(ExifOrientation.RightTop, profile.Orientation);
        Assert.Equal(new Rational(1, 250), profile.ExposureTime);
        Assert.Equal(-5, profile.GetValue(ExifIfd.Exif, 0xC000)!.GetInteger());
        Assert.Equal(ExifDataType.SLong, profile.GetValue(ExifIfd.Exif, 0xC000)!.Type);
        Assert.Equal("R98", profile.GetValue(ExifTag.InteroperabilityIndex)!.GetString());
        Assert.Equal(48 + 51 / 60.0 + 29.6 / 3600, profile.GpsLatitude!.Value, 9);
        Assert.Equal(2 + 17 / 60.0 + 40.2 / 3600, profile.GpsLongitude!.Value, 9);
        Assert.Equal(35, profile.GpsAltitude);
        Assert.Equal(Thumbnail, profile.GetThumbnail());
        Assert.True(profile.HasJpegThumbnail);
        Assert.Equal(16, profile.GetValue(ExifTag.MakerNote)!.Count);
        Assert.Null(profile.GetValue(ExifTag.ExifIfdPointer)); // pointers are the profile's business
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnchangedProfileWritesTheBytesItWasReadFrom(bool bigEndian)
    {
        var bytes = HandBuilt(bigEndian);
        Assert.Equal(bytes, ExifProfile.Parse(bytes).ToBytes());

        // So does the "Exif\0\0" form of a JPEG segment, without the identifier.
        Assert.Equal(bytes, ExifProfile.Parse([.. "Exif\0\0"u8, .. bytes]).ToBytes());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AChangedProfileKeepsEveryFieldIncludingUnknownOnes(bool bigEndian)
    {
        var profile = ExifProfile.Parse(HandBuilt(bigEndian));
        profile.Artist = "Someone";
        var rewritten = ExifProfile.Parse(profile.ToBytes());

        Assert.Equal(bigEndian, rewritten.BigEndian);
        Assert.Equal("Someone", rewritten.Artist);
        Assert.Equal(profile.Entries.Select(e => (e.Tag, e.Value)), rewritten.Entries.Select(e => (e.Tag, e.Value)));
        Assert.Equal(Thumbnail, rewritten.GetThumbnail());
        Assert.Equal(-5, rewritten.GetValue(ExifIfd.Exif, 0xC000)!.GetInteger());
        Assert.False(rewritten.HadDamage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheMakerNoteKeepsItsOffsetWhenTheRestIsRewritten(bool bigEndian)
    {
        // The maker note sits at 400, well after everything else; growing IFD0 must not move it.
        var original = HandBuilt(bigEndian, makerNoteOffset: 400);
        var profile = ExifProfile.Parse(original);
        profile.Artist = new string('x', 300);
        profile.Software = "test";
        var bytes = profile.ToBytes();

        var note = "MAKER\0"u8.ToArray();
        Assert.Equal(400, bytes.AsSpan().IndexOf(note));
        Assert.Equal(original.AsSpan(400, 16).ToArray(), bytes.AsSpan(400, 16).ToArray());
        var reread = ExifProfile.Parse(bytes);
        Assert.Equal(new string('x', 300), reread.Artist);
        Assert.Equal(profile.GetValue(ExifTag.MakerNote), reread.GetValue(ExifTag.MakerNote));

        // A replaced maker note is placed like any value.
        reread.SetValue(ExifTag.MakerNote, ExifValue.FromUndefined(1, 2, 3, 4, 5, 6));
        Assert.Equal([1, 2, 3, 4, 5, 6], ExifProfile.Parse(reread.ToBytes()).GetValue(ExifTag.MakerNote)!.GetBytes());
    }

    /// <summary>A value of every TIFF type, under unknown tags so that any type is allowed.</summary>
    private static readonly ExifValue[] EveryType =
    [
        ExifValue.FromBytes(1, 2, 255),
        ExifValue.FromString("plain ascii"),
        ExifValue.FromShorts(1, 65535, 300),
        ExifValue.FromLongs(1, uint.MaxValue),
        ExifValue.FromRationals(new Rational(1, 3), new Rational(uint.MaxValue, 7)),
        ExifValue.FromSBytes(-128, 0, 127),
        ExifValue.FromUndefined(0, 1, 2, 3, 4, 5),
        ExifValue.FromSShorts(-32768, 32767),
        ExifValue.FromSLongs(int.MinValue, int.MaxValue),
        ExifValue.FromSignedRationals(new SignedRational(-1, 3), new SignedRational(5, -7)),
        ExifValue.FromFloats(1.5f, -0.25f),
        ExifValue.FromDoubles(Math.PI, -1e300),
        ExifValue.FromString("Grüße, 東京"),
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryTypeRoundTripsInEitherByteOrder(bool bigEndian)
    {
        var profile = new ExifProfile { BigEndian = bigEndian };
        for (var i = 0; i < EveryType.Length; i++)
        {
            profile.SetValue(ExifTag.Get(ExifIfd.Exif, (ushort)(0xC100 + i), EveryType[i].Type), EveryType[i]);
        }

        var bytes = profile.ToBytes();
        Assert.Equal(bigEndian ? (byte)'M' : (byte)'I', bytes[0]);
        var read = ExifProfile.Parse(bytes);
        for (var i = 0; i < EveryType.Length; i++)
        {
            Assert.Equal(EveryType[i], read.GetValue(ExifIfd.Exif, (ushort)(0xC100 + i)));
        }

        Assert.Equal(ExifDataType.Utf8, read.GetValue(ExifIfd.Exif, 0xC10C)!.Type);
        Assert.Equal("Grüße, 東京", read.GetValue(ExifIfd.Exif, 0xC10C)!.GetString());
        Assert.Equal(Math.PI, read.GetValue(ExifIfd.Exif, 0xC10B)!.GetDouble());
        Assert.Equal(new SignedRational(5, -7), read.GetValue(ExifIfd.Exif, 0xC109)!.GetSignedRational(1));
        Assert.Equal(-128, read.GetValue(ExifIfd.Exif, 0xC105)!.GetInteger());
    }

    [Fact]
    public void BigEndianNumbersAreStoredInTheirByteOrder()
    {
        var profile = new ExifProfile { BigEndian = true };
        profile.SetValue(ExifTag.ExposureTime, ExifValue.FromRationals(new Rational(0x01020304, 0x05060708)));
        var bytes = profile.ToBytes();
        Assert.True(bytes.AsSpan().IndexOf((ReadOnlySpan<byte>)[1, 2, 3, 4, 5, 6, 7, 8]) > 0);
    }

    [Fact]
    public void TypedAccessorsWriteWhatTheSpecificationAsks()
    {
        var profile = new ExifProfile
        {
            Make = "Maker",
            Model = "Model 1",
            Orientation = ExifOrientation.LeftBottom,
            DateTimeOriginal = new DateTime(2024, 5, 6, 7, 8, 9),
            ExposureTime = new Rational(1, 125),
            FNumber = new Rational(28, 10),
            IsoSpeed = 400,
            GpsLatitude = -33.8568,
            GpsLongitude = 151.2153,
            GpsAltitude = -12.5,
            PixelXDimension = 70000,
            PixelYDimension = 100,
            UserComment = "Grüße",
        };

        var read = ExifProfile.Parse(profile.ToBytes());
        Assert.Equal("2024:05:06 07:08:09", read.GetValue(ExifTag.DateTimeOriginal)!.GetString());
        Assert.Equal(20, read.GetValue(ExifTag.DateTimeOriginal)!.Count);
        Assert.Equal(new DateTime(2024, 5, 6, 7, 8, 9), read.DateTimeOriginal);
        Assert.Equal(ExifOrientation.LeftBottom, read.Orientation);
        Assert.Equal(new Rational(1, 125), read.ExposureTime);
        Assert.Equal(2.8, read.FNumber!.Value.ToDouble(), 9);
        Assert.Equal(400, read.IsoSpeed);
        Assert.Equal(-33.8568, read.GpsLatitude!.Value, 6);
        Assert.Equal(151.2153, read.GpsLongitude!.Value, 6);
        Assert.Equal(-12.5, read.GpsAltitude);
        Assert.Equal("S", read.GetValue(ExifTag.GpsLatitudeRef)!.GetString());
        Assert.Equal([2, 3, 0, 0], read.GetValue(ExifTag.GpsVersionId)!.GetBytes());
        Assert.Equal(ExifDataType.Long, read.GetValue(ExifTag.PixelXDimension)!.Type);
        Assert.Equal(ExifDataType.Short, read.GetValue(ExifTag.PixelYDimension)!.Type);
        Assert.Equal(70000, read.PixelXDimension);
        Assert.Equal("Grüße", read.UserComment);
        Assert.StartsWith("UNICODE\0", System.Text.Encoding.ASCII.GetString(read.GetValue(ExifTag.UserComment)!.Data[..8]));
    }

    [Fact]
    public void TheCatalogueCoversTheSpecificationsDirectories()
    {
        Assert.Equal(ExifIfd.Exif, ExifTag.Find(ExifIfd.Exif, 0x9003)!.Ifd);
        Assert.Equal("DateTimeOriginal", ExifTag.Find(ExifIfd.Exif, 0x9003)!.Name);
        Assert.Equal(20, ExifTag.DateTimeOriginal.Count);
        Assert.Equal(ExifDataType.Rational, ExifTag.GpsLatitude.Type);
        Assert.Equal(3, ExifTag.GpsLatitude.Count);
        Assert.Equal(ExifDataType.Long, ExifTag.PixelXDimension.AlternateType);
        Assert.NotNull(ExifTag.Find(ExifIfd.Interoperability, 0x0001));
        Assert.NotNull(ExifTag.Find(ExifIfd.Thumbnail, 0x0103)); // IFD1 has IFD0's tags
        Assert.Null(ExifTag.Find(ExifIfd.Gps, 0x0100));
        Assert.True(ExifTag.All.Count > 150);
        Assert.Equal(ExifTag.All.Count, ExifTag.All.Select(t => (t.Ifd, t.Id)).Distinct().Count());
    }

    [Fact]
    public void ManagedAndMistypedFieldsAreRefused()
    {
        var profile = new ExifProfile();
        Assert.Throws<ArgumentException>(() => profile.SetValue(ExifTag.ExifIfdPointer, ExifValue.FromLongs(8)));
        Assert.Throws<ArgumentException>(() => profile.SetValue(ExifTag.ExposureTime, ExifValue.FromShorts(1)));
        Assert.Throws<ArgumentException>(() => profile.SetValue(ExifTag.GpsLatitude, ExifValue.FromRationals(new Rational(1, 1))));
    }

    [Fact]
    public void AThumbnailCanBeSetReplacedAndRemoved()
    {
        var profile = new ExifProfile { Make = "x" };
        byte[] jpeg = [0xFF, 0xD8, 1, 2, 3, 0xFF, 0xD9];
        profile.SetThumbnail(jpeg);
        var read = ExifProfile.Parse(profile.ToBytes());
        Assert.Equal(jpeg, read.GetThumbnail());
        Assert.Equal(6, read.GetValue(ExifTag.ForThumbnail(ExifTag.Compression))!.GetInteger());

        read.SetThumbnail(null);
        var removed = ExifProfile.Parse(read.ToBytes());
        Assert.Null(removed.GetThumbnail());
        Assert.DoesNotContain(removed.Entries, e => e.Tag.Ifd == ExifIfd.Thumbnail);
        Assert.Equal("x", removed.Make);
        Assert.Throws<ArgumentException>(() => profile.SetThumbnail([1, 2, 3, 4]));
    }

    [Fact]
    public void AnUncompressedThumbnailIsReadFromItsStrips()
    {
        var b = new Block(bigEndian: false);
        b.Header(8);
        b.U16(0);
        b.U32(14); // IFD1
        b.U16(3);
        b.Entry(0x0111, ExifDataType.Long, 2, 56); // two strips, offsets at 56
        b.Entry(0x0117, ExifDataType.Short, 2, 0x00020003); // 3 and 2 bytes
        b.Entry(0x0103, ExifDataType.Short, 1, 1, shortValue: true);
        b.U32(0);
        b.U32(64);
        b.U32(68);
        b.PadTo(64);
        b.Bytes([1, 2, 3, 0, 4, 5]);
        var profile = ExifProfile.Parse(b.ToArray());
        Assert.Equal([1, 2, 3, 4, 5], profile.GetThumbnail());
        Assert.False(profile.HasJpegThumbnail);

        profile.Software = "x";
        Assert.Equal([1, 2, 3, 4, 5], ExifProfile.Parse(profile.ToBytes()).GetThumbnail());
    }

    // ---------------------------------------------------------------- damage

    private static byte[] Damaged(Action<Block, int> exifIfd)
    {
        var b = new Block(bigEndian: false);
        b.Header(8);
        b.U16(2);
        b.Entry(0x010F, ExifDataType.Ascii, 4, 0x00796E41); // "Any" inline
        b.Entry(0x8769, ExifDataType.Long, 1, 38);
        b.U32(0);
        exifIfd(b, 38);
        return b.ToArray();
    }

    public static TheoryData<string> DamageKinds => ["loop", "overflow", "outside", "type", "truncated", "duplicate"];

    private static byte[] DamageOf(string kind) => kind switch
    {
        // The EXIF IFD points back to IFD0 as its interoperability IFD: a cycle.
        "loop" => Damaged((b, at) =>
        {
            b.U16(2);
            b.Entry(0x829A, ExifDataType.Long, 1, 7);
            b.Entry(0xA005, ExifDataType.Long, 1, 38);
            b.U32(0);
        }),

        // count × size overflows 32 bits.
        "overflow" => Damaged((b, at) =>
        {
            b.U16(1);
            b.Entry(0x9286, ExifDataType.Double, 0x40000000, 8);
            b.U32(0);
        }),

        // A value beyond the end.
        "outside" => Damaged((b, at) =>
        {
            b.U16(1);
            b.Entry(0x9286, ExifDataType.Undefined, 100, 1000);
            b.U32(0);
        }),

        // A type TIFF does not define.
        "type" => Damaged((b, at) =>
        {
            b.U16(1);
            b.Entry(0x9286, (ExifDataType)99, 1, 0);
            b.U32(0);
        }),

        // More entries declared than the block holds.
        "truncated" => Damaged((b, at) =>
        {
            b.U16(500);
            b.Entry(0x829A, ExifDataType.Long, 1, 7);
        }),

        // One tag twice in a directory: the first is kept.
        "duplicate" => Damaged((b, at) =>
        {
            b.U16(2);
            b.Entry(0x829A, ExifDataType.Long, 1, 7);
            b.Entry(0x829A, ExifDataType.Long, 1, 8);
            b.U32(0);
        }),
        _ => throw new ArgumentException(kind),
    };

    [Theory]
    [MemberData(nameof(DamageKinds))]
    public void DamageIsSkippedWhenToleratedAndAnErrorWhenStrict(string kind)
    {
        var bytes = DamageOf(kind);
        var tolerant = ExifProfile.Parse(bytes, DecodeIntegrity.TolerateAncillary);
        Assert.True(tolerant.HadDamage);
        Assert.Equal("Any", tolerant.Make); // what was intact is kept
        Assert.Throws<InvalidImageContentException>(() => ExifProfile.Parse(bytes, DecodeIntegrity.Strict));
    }

    [Fact]
    public void ATruncatedIfd0KeepsWhatFitsAndHasNoNextDirectory()
    {
        // IFD0 declares three entries; one fits, and the four bytes after it would read as an IFD1
        // offset pointing back at IFD0 if the directory were taken to end there.
        var b = new Block(bigEndian: false);
        b.Header(8);
        b.U16(3);
        b.Entry(0x010F, ExifDataType.Ascii, 2, 0x00000041);
        b.U32(8);
        var profile = ExifProfile.Parse(b.ToArray());
        Assert.True(profile.HadDamage);
        Assert.Equal("A", profile.Make);
        Assert.Null(profile.GetThumbnail());
        Assert.DoesNotContain(profile.Entries, e => e.Tag.Ifd == ExifIfd.Thumbnail);
    }

    [Fact]
    public void AnIfd1ThatIsIfd0IsALoopNotAnInfiniteRead()
    {
        var b = new Block(bigEndian: true);
        b.Header(8);
        b.U16(1);
        b.Entry(0x010F, ExifDataType.Ascii, 2, 0x41000000);
        b.U32(8); // IFD1 = IFD0
        var profile = ExifProfile.Parse(b.ToArray());
        Assert.True(profile.HadDamage);
        Assert.Equal("A", profile.Make);
    }

    [Fact]
    public void BlocksThatAreNotTiffOrTooLargeAreRefused()
    {
        Assert.Throws<InvalidImageContentException>(() => ExifProfile.Parse([1, 2, 3, 4, 5, 6, 7, 8, 9]));
        Assert.False(ExifProfile.TryParse([1, 2, 3], out var none));
        Assert.Null(none);
        Assert.False(IptcProfile.TryParse(new byte[] { 0x1C, 2, 5, 0x80, 0x10 }, out _, maxBytes: 4));
        Assert.Throws<InvalidImageContentException>(() => ExifProfile.Parse(HandBuilt(false), DecodeIntegrity.TolerateAncillary, maxBytes: 64));
    }

    // ---------------------------------------------------------------- with images

    [Fact]
    public void TheProfileIsAViewOfTheMetadataBytes()
    {
        var metadata = new ImageMetadata { Exif = HandBuilt(bigEndian: false) };
        var profile = metadata.GetExifProfile()!;
        Assert.Equal("Canon", profile.Make);
        profile.Model = "M";
        metadata.SetExifProfile(profile);
        Assert.Equal("M", metadata.GetExifProfile()!.Model);
        metadata.SetExifProfile(null);
        Assert.Null(metadata.Exif);
        Assert.Null(metadata.GetExifProfile());
    }

    [Fact]
    public void EncodersUpdateTheRecordedDimensionsToThoseWritten()
    {
        using var image = Image.Create(40, 30, PixelFormat.Rgb8);
        var exif = new ExifProfile { Make = "x", PixelXDimension = 4000, PixelYDimension = 3000 };
        image.Metadata.SetExifProfile(exif);

        foreach (var encoder in new ImageEncoder[] { new JpegEncoder(), new PngEncoder(), new TiffEncoder() })
        {
            using var stream = new MemoryStream();
            image.Save(stream, encoder);
            using var read = Image.Load(stream.ToArray());
            var profile = read.Metadata.GetExifProfile()!;
            Assert.Equal(40, profile.PixelXDimension);
            Assert.Equal(30, profile.PixelYDimension);
            Assert.Equal("x", profile.Make);
        }

        // The image's own block is left as it was.
        Assert.Equal(4000, image.Metadata.GetExifProfile()!.PixelXDimension);
    }

    [Fact]
    public void ADimensionTooLargeForItsShortIsRewrittenAsALong()
    {
        var exif = new ExifProfile { PixelXDimension = 10, PixelYDimension = 10 };
        using var image = Image.Create(70000, 1, PixelFormat.Gray8);
        image.Metadata.SetExifProfile(exif);
        using var stream = new MemoryStream();
        image.Save(stream, new PngEncoder());
        using var read = Image.Load(stream.ToArray());
        Assert.Equal(70000, read.Metadata.GetExifProfile()!.PixelXDimension);
        Assert.Equal(1, read.Metadata.GetExifProfile()!.PixelYDimension);
    }

    [Fact]
    public void AutoOrientStillResetsTheTagOfABlockWrittenByTheProfile()
    {
        using var image = Image.Create(4, 2, PixelFormat.Rgb8);
        image.Metadata.SetExifProfile(new ExifProfile { Orientation = ExifOrientation.RightTop, PixelXDimension = 4, PixelYDimension = 2 });
        Assert.Equal(ExifOrientation.RightTop, image.AutoOrient());
        var profile = image.Metadata.GetExifProfile()!;
        Assert.Equal(ExifOrientation.TopLeft, profile.Orientation);
        Assert.Equal(2, profile.PixelXDimension);
        Assert.Equal(4, profile.PixelYDimension);
    }

    [Theory]
    [InlineData(0.004, 1u, 250u)]
    [InlineData(2.8, 14u, 5u)]
    [InlineData(1.0 / 3, 1u, 3u)]
    [InlineData(0, 0u, 1u)]
    [InlineData(123456, 123456u, 1u)]
    public void RationalsApproximateDoublesByContinuedFractions(double value, uint numerator, uint denominator)
    {
        Assert.Equal(new Rational(numerator, denominator), Rational.FromDouble(value));
        if (numerator != 0)
        {
            Assert.Equal(new SignedRational(-(int)numerator, (int)denominator), SignedRational.FromDouble(-value));
        }

        Assert.True(double.IsNaN(new Rational(1, 0).ToDouble()));
        Assert.Equal(new Rational(2, 5), new Rational(4, 10).Reduce());
    }
}
