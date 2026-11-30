using System.Buffers.Binary;

namespace Indiko.Imaging.Formats.Webp;

/// <summary>Where one frame's data lies in the file, and how it is placed on the canvas.</summary>
internal sealed class WebpFrameInfo
{
    public int X;
    public int Y;
    public int Width;
    public int Height;

    /// <summary>Milliseconds.</summary>
    public int Duration;

    /// <summary>Alpha-blend onto the canvas (false: overwrite the rectangle).</summary>
    public bool Blend;

    /// <summary>Clear the rectangle to the background after showing the frame.</summary>
    public bool DisposeToBackground;

    public int AlphaOffset = -1;
    public int AlphaLength;
    public int BitstreamOffset = -1;
    public int BitstreamLength;
    public bool Lossless;
}

/// <summary>The chunk structure of a WebP file (RFC 9649 section 2): canvas, frames, metadata.</summary>
internal sealed class WebpContainer
{
    public const uint Vp8 = 0x56503820;   // "VP8 "
    public const uint Vp8L = 0x5650384C;  // "VP8L"
    public const uint Vp8X = 0x56503858;  // "VP8X"
    public const uint Alph = 0x414C5048;  // "ALPH"
    public const uint Anim = 0x414E494D;  // "ANIM"
    public const uint Anmf = 0x414E4D46;  // "ANMF"
    public const uint IccpId = 0x49434350;  // "ICCP"
    public const uint ExifId = 0x45584946;  // "EXIF"
    public const uint XmpId = 0x584D5020;   // "XMP "

    public int CanvasWidth { get; private set; }

    public int CanvasHeight { get; private set; }

    /// <summary>A VP8X header was present.</summary>
    public bool Extended { get; private set; }

    /// <summary>The VP8X animation flag.</summary>
    public bool Animated { get; private set; }

    /// <summary>The VP8X alpha flag, or for a simple lossless file the bitstream's alpha hint.</summary>
    public bool AlphaFlag { get; private set; }

    /// <summary>The ANIM background colour as stored: blue, green, red, alpha.</summary>
    public uint Background { get; private set; }

    public int LoopCount { get; private set; }

    public List<WebpFrameInfo> Frames { get; } = [];

    public byte[]? Icc { get; private set; }

    public byte[]? Exif { get; private set; }

    public byte[]? Xmp { get; private set; }

    /// <summary>The chunk data ended early, and the integrity mode let decoding go on.</summary>
    public bool Truncated { get; private set; }

    /// <summary>Walk the chunks of a WebP file held in memory.</summary>
    public static WebpContainer Parse(ReadOnlySpan<byte> file, LoadOptions options)
    {
        var container = new WebpContainer();
        container.Read(file, options);
        return container;
    }

    private void Read(ReadOnlySpan<byte> file, LoadOptions options)
    {
        var strict = options.Integrity == DecodeIntegrity.Strict;
        var tolerateImage = options.Integrity == DecodeIntegrity.TolerateImageData;
        if (file.Length < 12 || !file.StartsWith("RIFF"u8) || !file[8..12].SequenceEqual("WEBP"u8))
        {
            throw new InvalidImageContentException("The content is not a WebP file.");
        }

        var riffSize = BinaryPrimitives.ReadUInt32LittleEndian(file[4..]);
        var end = file.Length;
        if (riffSize + 8L < file.Length)
        {
            end = (int)(riffSize + 8); // anything after the RIFF chunk is not part of the image
        }
        else if (riffSize + 8L > file.Length)
        {
            if (strict)
            {
                throw new InvalidImageContentException("The WebP file is shorter than its RIFF header says.");
            }

            Truncated = true;
        }

        var offset = 12;
        var first = true;
        var maxFrames = Math.Max(1, options.MaxFrames);
        WebpFrameInfo? still = null;
        var stillAlphaOffset = -1;
        var stillAlphaLength = 0;
        // Not offset + 8 <= end: Next saturates at int.MaxValue, and the sum would wrap.
        while (end - offset >= 8)
        {
            var id = BinaryPrimitives.ReadUInt32BigEndian(file[offset..]);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(file[(offset + 4)..]);
            var start = offset + 8;
            long chunkEnd = start + (long)size;
            var image = id is Vp8 or Vp8L or Alph or Anmf or Vp8X;
            if (chunkEnd > end)
            {
                // A chunk cut short. Image data may be decoded as far as it goes, if allowed.
                if (strict || (image && !tolerateImage))
                {
                    throw new InvalidImageContentException($"The WebP chunk '{FourCc(id)}' runs past the end of the file.");
                }

                Truncated = true;
                if (!image)
                {
                    break;
                }

                chunkEnd = end;
            }

            var payload = file[start..(int)chunkEnd];
            if (first)
            {
                first = false;
                if (id == Vp8X)
                {
                    ReadHeader(payload, strict);
                    offset = Next(start, size);
                    continue;
                }

                if (id is not (Vp8 or Vp8L))
                {
                    throw new InvalidImageContentException($"A WebP file starts with '{FourCc(id)}' instead of an image chunk.");
                }
            }

            switch (id)
            {
                case Vp8 or Vp8L when !Animated:
                    if (still is not null)
                    {
                        if (strict)
                        {
                            throw new InvalidImageContentException("The WebP file holds more than one image chunk.");
                        }

                        break;
                    }

                    still = Bitstream(id, start, payload, strict);
                    if (id != Vp8L && stillAlphaOffset >= 0)
                    {
                        still.AlphaOffset = stillAlphaOffset;
                        still.AlphaLength = stillAlphaLength;
                    }

                    if (!Extended)
                    {
                        CanvasWidth = still.Width;
                        CanvasHeight = still.Height;
                        if (id == Vp8L)
                        {
                            AlphaFlag = ReadLosslessHeader(payload).AlphaHint;
                        }
                    }

                    Frames.Add(still);
                    break;

                case Alph when !Animated:
                    if (still is not null)
                    {
                        if (strict)
                        {
                            throw new InvalidImageContentException("The WebP alpha chunk follows the image data.");
                        }

                        break;
                    }

                    if (stillAlphaOffset < 0)
                    {
                        stillAlphaOffset = start;
                        stillAlphaLength = payload.Length;
                    }

                    break;

                case Anim when Animated:
                    if (payload.Length < 6)
                    {
                        if (strict)
                        {
                            throw new InvalidImageContentException("The WebP ANIM chunk is too short.");
                        }

                        break;
                    }

                    Background = BinaryPrimitives.ReadUInt32LittleEndian(payload);
                    LoopCount = BinaryPrimitives.ReadUInt16LittleEndian(payload[4..]);
                    break;

                case Anmf when Animated:
                    if (Frames.Count < maxFrames)
                    {
                        var frame = ReadFrame(file, start, payload.Length, strict);
                        if (frame is not null)
                        {
                            Frames.Add(frame);
                        }
                    }

                    break;

                case IccpId when Icc is null:
                    Icc = Ancillary(payload, options);
                    break;

                case ExifId when Exif is null:
                    var exif = Ancillary(payload, options);
                    Exif = exif is not null && exif.AsSpan().StartsWith("Exif\0\0"u8) ? exif[6..] : exif;
                    break;

                case XmpId when Xmp is null:
                    Xmp = Ancillary(payload, options);
                    break;
            }

            if (chunkEnd >= end)
            {
                break;
            }

            offset = Next(start, size);
        }

        if (Frames.Count == 0)
        {
            throw new InvalidImageContentException(Animated ? "The animated WebP holds no frames." : "The WebP holds no image.");
        }

        if (CanvasWidth == 0 || CanvasHeight == 0)
        {
            throw new InvalidImageContentException("The WebP canvas is empty.");
        }

        if (!Animated)
        {
            var frame = Frames[0];
            if (frame.Width != CanvasWidth || frame.Height != CanvasHeight)
            {
                throw new InvalidImageContentException($"The WebP image is {frame.Width}×{frame.Height} on a canvas of {CanvasWidth}×{CanvasHeight}.");
            }
        }
    }

    private static int Next(int start, uint size) => (int)Math.Min(int.MaxValue, start + (long)size + (size & 1));

    private void ReadHeader(ReadOnlySpan<byte> payload, bool strict)
    {
        if (payload.Length < 10)
        {
            throw new InvalidImageContentException("The WebP VP8X chunk is too short.");
        }

        Extended = true;
        var flags = payload[0];
        AlphaFlag = (flags & 0x10) != 0;
        Animated = (flags & 0x02) != 0;
        CanvasWidth = (int)Read24(payload[4..]) + 1;
        CanvasHeight = (int)Read24(payload[7..]) + 1;
        if ((long)CanvasWidth * CanvasHeight > uint.MaxValue && strict)
        {
            throw new InvalidImageContentException("The WebP canvas is larger than the format allows.");
        }
    }

    private static WebpFrameInfo Bitstream(uint id, int start, ReadOnlySpan<byte> payload, bool strict)
    {
        _ = strict;
        var frame = new WebpFrameInfo
        {
            BitstreamOffset = start,
            BitstreamLength = payload.Length,
            Lossless = id == Vp8L,
        };

        if (id == Vp8L)
        {
            var header = ReadLosslessHeader(payload);
            frame.Width = header.Width;
            frame.Height = header.Height;
        }
        else
        {
            (frame.Width, frame.Height) = Lossy.Vp8Decoder.ReadSize(payload);
        }

        return frame;
    }

    private WebpFrameInfo? ReadFrame(ReadOnlySpan<byte> file, int start, int length, bool strict)
    {
        if (length < 16)
        {
            if (strict)
            {
                throw new InvalidImageContentException("A WebP ANMF chunk is too short.");
            }

            return null;
        }

        var header = file.Slice(start, 16);
        var frame = new WebpFrameInfo
        {
            X = (int)Read24(header) * 2,
            Y = (int)Read24(header[3..]) * 2,
            Width = (int)Read24(header[6..]) + 1,
            Height = (int)Read24(header[9..]) + 1,
            Duration = (int)Read24(header[12..]),
            Blend = (header[15] & 0x02) == 0,
            DisposeToBackground = (header[15] & 0x01) != 0,
        };

        var offset = start + 16;
        var end = start + length;
        WebpFrameInfo? bitstream = null;
        // Not offset + 8 <= end: Next saturates at int.MaxValue, and the sum would wrap.
        while (end - offset >= 8)
        {
            var id = BinaryPrimitives.ReadUInt32BigEndian(file[offset..]);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(file[(offset + 4)..]);
            var payloadStart = offset + 8;
            var payloadEnd = (int)Math.Min(end, payloadStart + (long)size);
            if (payloadStart + (long)size > end && strict)
            {
                throw new InvalidImageContentException($"The WebP chunk '{FourCc(id)}' runs past the end of its frame.");
            }

            var payload = file[payloadStart..payloadEnd];
            if (id == Alph && bitstream is null && frame.AlphaOffset < 0)
            {
                frame.AlphaOffset = payloadStart;
                frame.AlphaLength = payload.Length;
            }
            else if (id is Vp8 or Vp8L && bitstream is null)
            {
                bitstream = Bitstream(id, payloadStart, payload, strict);
            }

            offset = Next(payloadStart, size);
        }

        if (bitstream is null)
        {
            if (strict)
            {
                throw new InvalidImageContentException("A WebP animation frame has no image data.");
            }

            return null;
        }

        if (bitstream.Width != frame.Width || bitstream.Height != frame.Height)
        {
            throw new InvalidImageContentException($"A WebP animation frame of {frame.Width}×{frame.Height} holds an image of {bitstream.Width}×{bitstream.Height}.");
        }

        if (frame.X + frame.Width > CanvasWidth || frame.Y + frame.Height > CanvasHeight)
        {
            if (strict)
            {
                throw new InvalidImageContentException("A WebP animation frame lies outside the canvas.");
            }
        }

        frame.BitstreamOffset = bitstream.BitstreamOffset;
        frame.BitstreamLength = bitstream.BitstreamLength;
        frame.Lossless = bitstream.Lossless;
        if (frame.Lossless)
        {
            frame.AlphaOffset = -1;
        }

        return frame;
    }

    /// <summary>
    /// The 5-byte header of a lossless bitstream (RFC 9649 section 3.4): signature 0x2F, 14 bits of
    /// width - 1, 14 bits of height - 1, the alpha hint, and a 3-bit version that must be 0.
    /// </summary>
    public static (int Width, int Height, bool AlphaHint) ReadLosslessHeader(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 5 || payload[0] != 0x2F)
        {
            throw new InvalidImageContentException("The WebP lossless bitstream has no signature.");
        }

        var bits = BinaryPrimitives.ReadUInt32LittleEndian(payload[1..]);
        if ((bits >> 29) != 0)
        {
            throw new InvalidImageContentException($"WebP lossless version {bits >> 29} is not supported.");
        }

        return ((int)(bits & 0x3FFF) + 1, (int)((bits >> 14) & 0x3FFF) + 1, ((bits >> 28) & 1) != 0);
    }

    private static byte[]? Ancillary(ReadOnlySpan<byte> payload, LoadOptions options) =>
        options.SkipMetadata || payload.Length > options.MaxAncillaryBytes ? null : payload.ToArray();

    private static uint Read24(ReadOnlySpan<byte> b) => b[0] | ((uint)b[1] << 8) | ((uint)b[2] << 16);

    private static string FourCc(uint id) =>
        string.Create(4, id, (span, v) =>
        {
            for (var i = 0; i < 4; i++)
            {
                var c = (char)((v >> (24 - 8 * i)) & 0xFF);
                span[i] = c is >= ' ' and <= '~' ? c : '?';
            }
        });
}
