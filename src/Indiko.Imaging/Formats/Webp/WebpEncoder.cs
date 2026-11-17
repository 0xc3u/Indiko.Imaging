using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Indiko.Imaging.Formats.Webp.Lossless;
using Indiko.Imaging.Formats.Webp.Lossy;

namespace Indiko.Imaging.Formats.Webp;

/// <summary>How the alpha of a lossy image is stored.</summary>
public enum WebpAlphaCompression
{
    /// <summary>Coded with the lossless format: exact and compact. The default.</summary>
    Lossless,

    /// <summary>Stored raw, one byte per pixel after the filter.</summary>
    None,
}

/// <summary>The spatial filter applied to the alpha of a lossy image before it is stored.</summary>
public enum WebpAlphaFilter
{
    /// <summary>Try each filter and keep the one that leaves the smallest residues. The default.</summary>
    Adaptive,

    /// <summary>No filter.</summary>
    None,

    /// <summary>Predict each value from its left neighbour.</summary>
    Horizontal,

    /// <summary>Predict each value from the one above.</summary>
    Vertical,

    /// <summary>Predict each value from left + above - above-left.</summary>
    Gradient,
}

/// <summary>Writes WebP (RFC 9649): lossy or lossless, with alpha, metadata and animation.</summary>
/// <remarks>
/// A single image without alpha or metadata is written in the simple format; anything more uses
/// the extended format. Alpha of a lossy image goes into an alpha chunk, filtered and coded as
/// <see cref="AlphaFilter"/> and <see cref="AlphaCompression"/> say; a lossless image carries alpha
/// itself. Animations store only the rectangle of each frame that changed. Inside it, unchanged
/// pixels are made transparent and the frame is alpha-blended onto the canvas when every changed
/// pixel is opaque; otherwise the rectangle replaces what is there. A frame is disposed of to the
/// (transparent) background when the next one turns pixels inside it transparent.
/// </remarks>
public sealed class WebpEncoder : ImageEncoder
{
    /// <inheritdoc/>
    public override ImageFormat Format => ImageFormats.Webp;

    /// <summary>Write lossless WebP. Default false: lossy.</summary>
    public bool Lossless { get; init; }

    /// <summary>
    /// 0–100. Lossy: the quality, higher is better and larger. Lossless: the effort spent on
    /// compression, higher is smaller and slower. Null takes <see cref="ImageMetadata.Quality"/>,
    /// and 75 when that is not set either.
    /// </summary>
    public int? Quality { get; init; }

    /// <summary>0–6: the trade-off between encoding speed (0) and file size (6). Default 4.</summary>
    public int Method { get; init; } = 4;

    /// <summary>
    /// Lossless only: 100 is off, 0–99 lets pixel values change slightly before coding for smaller
    /// files, less as the value rises. Default 100.
    /// </summary>
    public int NearLossless { get; init; } = 100;

    /// <summary>Lossy only: 1–10 passes over the image to refine the coding statistics. Default 1.</summary>
    public int EntropyPasses { get; init; } = 1;

    /// <summary>Lossy only: 0–100, how far bits move from flat areas to detailed ones (spatial noise shaping). Default 50.</summary>
    public int SpatialNoiseShaping { get; init; } = 50;

    /// <summary>Lossy only: 0–100, the strength of the deblocking filter, 0 for none. Default 60.</summary>
    public int FilterStrength { get; init; } = 60;

    /// <summary>Lossy only: 0–7, the sharpness of the deblocking filter, 0 the softest. Default 0.</summary>
    public int FilterSharpness { get; init; }

    /// <summary>Lossy only: how alpha is stored. Default <see cref="WebpAlphaCompression.Lossless"/>.</summary>
    public WebpAlphaCompression AlphaCompression { get; init; } = WebpAlphaCompression.Lossless;

    /// <summary>Lossy only: the filter applied to alpha before it is stored. Default <see cref="WebpAlphaFilter.Adaptive"/>.</summary>
    public WebpAlphaFilter AlphaFilter { get; init; } = WebpAlphaFilter.Adaptive;

    /// <summary>
    /// Keep the colour of fully transparent pixels exactly. Default false: it may be changed to
    /// whatever codes smallest, which is invisible but not a round trip of the colour.
    /// </summary>
    public bool Exact { get; init; }

    /// <summary>
    /// For animations: how many times the animation plays, 0 for forever. Null takes
    /// <see cref="ImageMetadata.LoopCount"/>, and loops forever when that is not set either.
    /// </summary>
    public int? LoopCount { get; init; }

    /// <inheritdoc/>
    protected override void EncodeCore(Image image, Stream destination)
    {
        Validate(image);
        var metadata = image.Metadata;
        var icc = SkipMetadata ? null : metadata.Icc;
        var exif = SkipMetadata || metadata.Exif is null ? null : EncodingDefaults.Exif(metadata.Exif, image.Width, image.Height);
        var xmp = SkipMetadata ? null : metadata.Xmp;
        var quality = Math.Clamp(Quality ?? metadata.Quality ?? 75, 0, 100);
        var animated = image.Frames.Count > 1;
        var width = image.Width;
        var height = image.Height;

        using var body = new MemoryStream();
        var alphaUsed = false;
        if (animated)
        {
            alphaUsed = WriteAnimation(image, body, quality);
        }
        else
        {
            var rgba = ArrayPool<byte>.Shared.Rent(width * height * 4);
            try
            {
                image.CopyPixels(rgba.AsSpan(0, width * height * 4), ExchangeFormat.Rgba8);
                alphaUsed = image.Format.HasAlpha && HasTransparency(rgba.AsSpan(0, width * height * 4));
                WriteImageChunks(body, rgba.AsSpan(0, width * height * 4), width, height, alphaUsed, quality, image.Configuration);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rgba);
            }
        }

        var extended = animated || icc is not null || exif is not null || xmp is not null || (alphaUsed && !Lossless);
        using var file = new MemoryStream();
        file.Write("RIFF\0\0\0\0WEBP"u8);
        if (extended)
        {
            Span<byte> vp8x = stackalloc byte[10];
            vp8x.Clear();
            vp8x[0] = (byte)((icc is not null ? 0x20 : 0) | (alphaUsed ? 0x10 : 0) | (exif is not null ? 0x08 : 0) | (xmp is not null ? 0x04 : 0) | (animated ? 0x02 : 0));
            Write24(vp8x[4..], width - 1);
            Write24(vp8x[7..], height - 1);
            WriteChunk(file, WebpContainer.Vp8X, vp8x);
            if (icc is not null)
            {
                WriteChunk(file, WebpContainer.IccpId, icc);
            }

            if (animated)
            {
                Span<byte> anim = stackalloc byte[6];
                var background = metadata.BackgroundColor ?? default;
                anim[0] = background.B;
                anim[1] = background.G;
                anim[2] = background.R;
                anim[3] = background.A;
                BinaryPrimitives.WriteUInt16LittleEndian(anim[4..], (ushort)Math.Clamp(LoopCount ?? metadata.LoopCount ?? 0, 0, ushort.MaxValue));
                WriteChunk(file, WebpContainer.Anim, anim);
            }
        }

        file.Write(body.GetBuffer(), 0, (int)body.Length);
        if (exif is not null)
        {
            WriteChunk(file, WebpContainer.ExifId, exif);
        }

        if (xmp is not null)
        {
            WriteChunk(file, WebpContainer.XmpId, xmp);
        }

        var bytes = file.GetBuffer();
        if (file.Length - 8 > uint.MaxValue)
        {
            throw new InvalidOperationException("The WebP file would be larger than 4 GiB.");
        }

        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), (uint)(file.Length - 8));
        destination.Write(bytes, 0, (int)file.Length);
    }

    private void Validate(Image image)
    {
        var maxSide = Lossless ? 16384 : 16383;
        if (image.Frames.Count == 1 && (image.Width > maxSide || image.Height > maxSide))
        {
            throw new ArgumentException($"A {(Lossless ? "lossless" : "lossy")} WebP image is at most {maxSide}×{maxSide}; this one is {image.Width}×{image.Height}.", nameof(image));
        }

        if (image.Width > 1 << 24 || image.Height > 1 << 24)
        {
            throw new ArgumentException($"A WebP canvas is at most 16777216 pixels on a side; this one is {image.Width}×{image.Height}.", nameof(image));
        }

        if (Method is < 0 or > 6)
        {
            throw new ArgumentOutOfRangeException(nameof(image), Method, "Method must be 0–6.");
        }

        if (NearLossless is < 0 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(image), NearLossless, "NearLossless must be 0–100.");
        }

        if (EntropyPasses is < 1 or > 10)
        {
            throw new ArgumentOutOfRangeException(nameof(image), EntropyPasses, "EntropyPasses must be 1–10.");
        }

        if (SpatialNoiseShaping is < 0 or > 100 || FilterStrength is < 0 or > 100 || FilterSharpness is < 0 or > 7)
        {
            throw new ArgumentOutOfRangeException(nameof(image), "SpatialNoiseShaping and FilterStrength must be 0–100, FilterSharpness 0–7.");
        }
    }

    private static bool HasTransparency(ReadOnlySpan<byte> rgba)
    {
        for (var i = 3; i < rgba.Length; i += 4)
        {
            if (rgba[i] != 255)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The image chunks of one picture: VP8L, or VP8 with an optional ALPH before it.</summary>
    private void WriteImageChunks(Stream output, Span<byte> rgba, int width, int height, bool alpha, int quality, ImagingConfiguration configuration)
    {
        if (Lossless)
        {
            var argb = ToArgb(rgba, width * height);
            try
            {
                var options = new Vp8LEncodeOptions(Method, quality, NearLossless, Exact);
                var bitstream = Vp8LEncoder.Encode(argb.AsSpan(0, width * height), width, height, width, options, headerless: false, configuration);
                WriteChunk(output, WebpContainer.Vp8L, bitstream);
            }
            finally
            {
                ArrayPool<uint>.Shared.Return(argb);
            }

            return;
        }

        if (alpha)
        {
            if (!Exact)
            {
                FlattenTransparent(rgba, width, height);
            }

            WriteChunk(output, WebpContainer.Alph, EncodeAlpha(rgba, width, height, quality, configuration));
        }

        var vp8 = Vp8Encoder.Encode(rgba, width, height, width * 4, LossyOptions(quality), configuration);
        WriteChunk(output, WebpContainer.Vp8, vp8);
    }

    internal Vp8EncodeOptions LossyOptions(int quality) =>
        new(quality, Method, EntropyPasses, SpatialNoiseShaping, FilterStrength, FilterSharpness, Segments: 4);

    /// <summary>
    /// Under fully transparent pixels, repeat the colour to their left: invisible, and cheaper to
    /// code than whatever colour happened to be there.
    /// </summary>
    private static void FlattenTransparent(Span<byte> rgba, int width, int height)
    {
        for (var y = 0; y < height; y++)
        {
            var row = rgba.Slice(y * width * 4, width * 4);
            for (var x = 1; x < width; x++)
            {
                if (row[x * 4 + 3] == 0)
                {
                    row.Slice((x - 1) * 4, 3).CopyTo(row.Slice(x * 4, 3));
                }
            }
        }
    }

    /// <summary>The payload of an ALPH chunk: header byte, then the filtered alpha raw or lossless-coded.</summary>
    internal byte[] EncodeAlpha(ReadOnlySpan<byte> rgba, int width, int height, int quality, ImagingConfiguration configuration)
    {
        var count = width * height;
        var alpha = new byte[count];
        for (var i = 0; i < count; i++)
        {
            alpha[i] = rgba[i * 4 + 3];
        }

        var filter = AlphaFilter switch
        {
            WebpAlphaFilter.None => WebpAlpha.FilterNone,
            WebpAlphaFilter.Horizontal => WebpAlpha.FilterHorizontal,
            WebpAlphaFilter.Vertical => WebpAlpha.FilterVertical,
            WebpAlphaFilter.Gradient => WebpAlpha.FilterGradient,
            _ => WebpAlpha.ChooseFilter(alpha, width, height),
        };

        var residue = new byte[count];
        WebpAlpha.Filter(alpha, residue, width, height, filter);
        if (AlphaCompression == WebpAlphaCompression.None)
        {
            var raw = new byte[count + 1];
            raw[0] = (byte)(filter << 2 | WebpAlpha.CompressionNone);
            residue.CopyTo(raw.AsSpan(1));
            return raw;
        }

        // The lossless coder carries alpha in the green channel.
        var argb = ArrayPool<uint>.Shared.Rent(count);
        try
        {
            for (var i = 0; i < count; i++)
            {
                argb[i] = 0xFF000000u | ((uint)residue[i] << 8);
            }

            var coded = Vp8LEncoder.Encode(argb.AsSpan(0, count), width, height, width, new Vp8LEncodeOptions(Method, quality, 100, Exact: false), headerless: true, configuration);
            var payload = new byte[coded.Length + 1];
            payload[0] = (byte)(filter << 2 | WebpAlpha.CompressionLossless);
            coded.CopyTo(payload.AsSpan(1));
            return payload;
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(argb);
        }
    }

    private static uint[] ToArgb(ReadOnlySpan<byte> rgba, int count)
    {
        var argb = ArrayPool<uint>.Shared.Rent(count);
        for (var i = 0; i < count; i++)
        {
            argb[i] = ((uint)rgba[i * 4 + 3] << 24) | ((uint)rgba[i * 4] << 16) | ((uint)rgba[i * 4 + 1] << 8) | rgba[i * 4 + 2];
        }

        return argb;
    }

    // ---------------------------------------------------------------------------------------------
    // Animation

    /// <summary>Write the ANMF chunks. Returns whether any frame uses alpha.</summary>
    private bool WriteAnimation(Image image, Stream output, int quality)
    {
        var width = image.Width;
        var height = image.Height;
        var frameBytes = width * height * 4;
        var configuration = image.Configuration;
        var shown = new byte[frameBytes];    // the canvas a decoder shows after the previous frame, disposal applied
        var current = new byte[frameBytes];
        var next = new byte[frameBytes];
        var alphaUsed = false;
        var transparentBackground = (image.Metadata.BackgroundColor ?? default).A == 0;
        Span<byte> header = stackalloc byte[16];
        image.CopyPixels(current, ExchangeFormat.Rgba8, 0);
        for (var f = 0; f < image.Frames.Count; f++)
        {
            var hasNext = f + 1 < image.Frames.Count;
            if (hasNext)
            {
                image.CopyPixels(next, ExchangeFormat.Rgba8, f + 1);
            }

            // The changed rectangle, at an even offset.
            Processing.Rectangle rect;
            bool blend;
            if (f == 0)
            {
                rect = new Processing.Rectangle(0, 0, width, height);
                blend = false;
            }
            else
            {
                rect = ChangedRectangle(shown, current, width, height);
                blend = CanBlend(shown, current, width, rect);
            }

            // Dispose to the transparent background when the next frame clears pixels in this rectangle.
            var dispose = hasNext && transparentBackground && TurnsTransparent(current, next, width, rect);

            var w = rect.Width;
            var h = rect.Height;
            var sub = new byte[w * h * 4];
            for (var y = 0; y < h; y++)
            {
                var src = current.AsSpan(((rect.Y + y) * width + rect.X) * 4, w * 4);
                var dst = sub.AsSpan(y * w * 4, w * 4);
                src.CopyTo(dst);
                if (blend)
                {
                    // Unchanged pixels become transparent and let the canvas show through.
                    var old = shown.AsSpan(((rect.Y + y) * width + rect.X) * 4, w * 4);
                    for (var x = 0; x < w; x++)
                    {
                        if (MemoryMarshal.Read<uint>(old[(x * 4)..]) == MemoryMarshal.Read<uint>(src[(x * 4)..]))
                        {
                            MemoryMarshal.Write(dst[(x * 4)..], 0u);
                        }
                    }
                }
            }

            var frameAlpha = HasTransparency(sub);
            alphaUsed |= frameAlpha;
            using var frameData = new MemoryStream();
            Write24(header, rect.X / 2);
            Write24(header[3..], rect.Y / 2);
            Write24(header[6..], w - 1);
            Write24(header[9..], h - 1);
            Write24(header[12..], (int)Math.Clamp(Math.Round(image.Frames[f].Metadata.Duration.TotalMilliseconds), 0, 0xFFFFFF));
            header[15] = (byte)((blend ? 0 : 0x02) | (dispose ? 0x01 : 0));
            frameData.Write(header);
            WriteImageChunks(frameData, sub, w, h, frameAlpha, quality, configuration);
            WriteChunk(output, WebpContainer.Anmf, frameData.GetBuffer().AsSpan(0, (int)frameData.Length));

            // What the decoder will show before the next frame: this frame composed, then disposed.
            for (var y = 0; y < h; y++)
            {
                current.AsSpan(((rect.Y + y) * width + rect.X) * 4, w * 4).CopyTo(shown.AsSpan(((rect.Y + y) * width + rect.X) * 4));
            }

            if (dispose)
            {
                for (var y = 0; y < h; y++)
                {
                    shown.AsSpan(((rect.Y + y) * width + rect.X) * 4, w * 4).Clear();
                }
            }

            (current, next) = (next, current);
        }

        return alphaUsed;
    }

    /// <summary>The bounding box of the pixels that differ, its corner moved to even coordinates; at least one pixel.</summary>
    private static Processing.Rectangle ChangedRectangle(ReadOnlySpan<byte> before, ReadOnlySpan<byte> after, int width, int height)
    {
        int x0 = width, y0 = height, x1 = -1, y1 = -1;
        var a = MemoryMarshal.Cast<byte, uint>(before);
        var b = MemoryMarshal.Cast<byte, uint>(after);
        for (var y = 0; y < height; y++)
        {
            var ra = a.Slice(y * width, width);
            var rb = b.Slice(y * width, width);
            if (ra.SequenceEqual(rb))
            {
                continue;
            }

            var first = ra.CommonPrefixLength(rb);
            var last = width - 1;
            while (ra[last] == rb[last])
            {
                last--;
            }

            x0 = Math.Min(x0, first);
            x1 = Math.Max(x1, last);
            y0 = Math.Min(y0, y);
            y1 = y;
        }

        if (x1 < 0)
        {
            return new Processing.Rectangle(0, 0, 1, 1);
        }

        x0 &= ~1;
        y0 &= ~1;
        return new Processing.Rectangle(x0, y0, x1 - x0 + 1, y1 - y0 + 1);
    }

    /// <summary>Blending reproduces the frame exactly when every pixel that changes becomes opaque.</summary>
    private static bool CanBlend(ReadOnlySpan<byte> before, ReadOnlySpan<byte> after, int width, Processing.Rectangle rect)
    {
        for (var y = rect.Y; y < rect.Y + rect.Height; y++)
        {
            for (var x = rect.X; x < rect.X + rect.Width; x++)
            {
                var i = (y * width + x) * 4;
                if (after[i + 3] != 255 && MemoryMarshal.Read<uint>(before[i..]) != MemoryMarshal.Read<uint>(after[i..]))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>Whether a pixel inside <paramref name="rect"/> loses opacity from one frame to the next.</summary>
    private static bool TurnsTransparent(ReadOnlySpan<byte> current, ReadOnlySpan<byte> next, int width, Processing.Rectangle rect)
    {
        for (var y = rect.Y; y < rect.Y + rect.Height; y++)
        {
            for (var x = rect.X; x < rect.X + rect.Width; x++)
            {
                var i = (y * width + x) * 4 + 3;
                if (next[i] < current[i])
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void Write24(Span<byte> destination, int value)
    {
        destination[0] = (byte)value;
        destination[1] = (byte)(value >> 8);
        destination[2] = (byte)(value >> 16);
    }

    private static void WriteChunk(Stream output, uint id, ReadOnlySpan<byte> payload)
    {
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(header, id);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], (uint)payload.Length);
        output.Write(header);
        output.Write(payload);
        if ((payload.Length & 1) != 0)
        {
            output.WriteByte(0);
        }
    }
}
