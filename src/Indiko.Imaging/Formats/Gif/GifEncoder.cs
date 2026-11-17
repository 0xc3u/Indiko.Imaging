using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Indiko.Imaging.Conversion;
using Indiko.Imaging.Memory;
using Indiko.Imaging.Processing.Quantization;

namespace Indiko.Imaging.Formats.Gif;

/// <summary>Where a GIF's colours are stored.</summary>
public enum GifColorTableMode
{
    /// <summary>
    /// One global colour table for every frame, chosen from all frames together (for long
    /// animations, from an even selection of them). Smallest files.
    /// </summary>
    Global,

    /// <summary>A local colour table per frame, chosen for that frame's pixels. Best colours per frame.</summary>
    Local,
}

/// <summary>Writes GIF89a: still images and animations.</summary>
/// <remarks>
/// Pixels are reduced to at most 256 colours by <see cref="Quantizer"/>, which also carries the
/// dither. Animations store only the rectangle of each frame that differs from what is already on
/// screen, and inside it mark unchanged pixels transparent when that makes the frame smaller.
/// Frame disposal is chosen per frame: frames are left in place, except before a frame in which
/// pixels turn transparent, where the earlier frame is cleared away.
/// <para>
/// Settings not set explicitly follow the image's metadata: the colour table mode
/// (<see cref="GifMetadata"/>, then <see cref="ImageMetadata.ColorTableMode"/>), interlacing, the
/// comments, and the palette itself -- an image whose every pixel is still in
/// <see cref="ImageMetadata.Palette"/> is written with that palette, unquantised. The background
/// colour index points at <see cref="ImageMetadata.BackgroundColor"/> when the global table holds it.
/// </para>
/// </remarks>
public sealed class GifEncoder : ImageEncoder
{
    private readonly ColorQuantizer? _quantizer;
    private readonly GifColorTableMode? _colorTableMode;
    private readonly bool? _interlace;

    /// <inheritdoc/>
    public override ImageFormat Format => ImageFormats.Gif;

    /// <summary>
    /// Chooses the palette and maps pixels onto it, with its dither, matching and colour count
    /// (at most 256). Default: the metadata's palette when every pixel is in it, and otherwise a
    /// <see cref="WuQuantizer"/> with Floyd–Steinberg dither.
    /// </summary>
    public ColorQuantizer Quantizer { get => _quantizer ?? DefaultQuantizer; init => _quantizer = value; }

    private static readonly WuQuantizer DefaultQuantizer = new();

    /// <summary>One global colour table, or one per frame. Default: as the metadata says, otherwise global.</summary>
    public GifColorTableMode ColorTableMode { get => _colorTableMode ?? GifColorTableMode.Global; init => _colorTableMode = value; }

    /// <summary>
    /// Pixels with alpha below this become transparent, all others opaque: GIF has one
    /// transparent palette entry and no partial alpha. 0 makes every pixel opaque. Default 128.
    /// </summary>
    public byte TransparencyThreshold { get; init; } = 128;

    /// <summary>
    /// For animations: how many times the animation plays, 0 for forever. Null takes
    /// <see cref="ImageMetadata.LoopCount"/>, and loops forever when that is not set either.
    /// </summary>
    public int? LoopCount { get; init; }

    /// <summary>Store only what changes from frame to frame. Default true.</summary>
    public bool DeduplicateFrames { get; init; } = true;

    /// <summary>Write the rows interlaced (in four passes). Default: as the first frame was, otherwise not.</summary>
    public bool Interlace { get => _interlace ?? false; init => _interlace = value; }

    /// <summary>The settings in effect for one image: explicit ones, else the metadata's.</summary>
    private sealed record Settings(ColorQuantizer Quantizer, GifColorTableMode ColorTableMode, bool Interlace);

    private Settings Resolve(Image image)
    {
        var metadata = image.Metadata;
        var gif = metadata.GetFormatMetadata<GifMetadata>();
        var mode = _colorTableMode ?? gif?.ColorTableMode ?? (metadata.ColorTableMode == Imaging.ColorTableMode.Local ? GifColorTableMode.Local : GifColorTableMode.Global);
        var interlace = _interlace ?? image.Frames.Root.Metadata.GetFormatMetadata<GifFrameMetadata>()?.Interlaced ?? false;
        var quantizer = _quantizer
            ?? (metadata.Palette is { Length: > 0 and <= 256 } palette && EncodingDefaults.FitsPalette(image, palette)
                ? EncodingDefaults.ExactPalette(palette)
                : DefaultQuantizer);
        return new Settings(quantizer, mode, interlace);
    }

    /// <inheritdoc/>
    protected override void EncodeCore(Image image, Stream destination)
    {
        if (_quantizer is null || _colorTableMode is null || _interlace is null)
        {
            // Every setting explicit from here on: an encoder of its own, so this one stays shareable.
            var settings = Resolve(image);
            new GifEncoder
            {
                Quantizer = settings.Quantizer,
                ColorTableMode = settings.ColorTableMode,
                Interlace = settings.Interlace,
                TransparencyThreshold = TransparencyThreshold,
                LoopCount = LoopCount,
                DeduplicateFrames = DeduplicateFrames,
                SkipMetadata = SkipMetadata,
            }.EncodeCore(image, destination);
            return;
        }

        var width = image.Width;
        var height = image.Height;
        if (width > ushort.MaxValue || height > ushort.MaxValue)
        {
            throw new ArgumentException($"A GIF is at most 65535×65535; this image is {width}×{height}.", nameof(image));
        }

        using var header = new MemoryStream();
        header.Write("GIF89a"u8);
        Span<byte> screen = stackalloc byte[7];
        BinaryPrimitives.WriteUInt16LittleEndian(screen, (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(screen[2..], (ushort)height);

        var frames = image.Frames;
        var alpha = image.Format.HasAlpha && TransparencyThreshold > 0;
        if (frames.Count == 1 && !alpha)
        {
            EncodeOpaqueStill(image, destination, header, screen);
            return;
        }

        new AnimationWriter(this, image, destination, header, screen.ToArray(), alpha).Run();
    }

    /// <summary>The common case: one opaque frame, quantised and mapped straight from its storage.</summary>
    private void EncodeOpaqueStill(Image image, Stream destination, MemoryStream header, Span<byte> screen)
    {
        var configuration = image.Configuration;
        var pixels = image.Frames.Root.Pixels;
        var palette = Quantizer.BuildPalette(pixels, configuration);
        var indexed = PaletteMapper.Map(pixels, palette, Quantizer.Dither, Quantizer.DitherStrength, TransparencyHandling.Keep, Quantizer.Matching, configuration);
        var table = new ColorTable(palette, -1);
        var global = ColorTableMode == GifColorTableMode.Global;
        WriteScreen(header, screen, global ? table : null, image);
        WriteMetadata(header, image, animated: false);
        destination.Write(header.GetBuffer(), 0, (int)header.Length);

        var data = Compress(indexed.Indices, image.Width, image.Height, table.Bits, configuration);
        WriteImage(destination, new Rect(0, 0, image.Width, image.Height), global ? null : table, data);
        destination.WriteByte(0x3B);
    }

    private static void WriteScreen(MemoryStream output, Span<byte> screen, ColorTable? global, Image image)
    {
        screen[4] = global is null ? (byte)0 : (byte)(0x80 | ((global.Bits - 1) << 4) | (global.Bits - 1));
        screen[5] = 0; // background colour index
        if (global is not null && image.Metadata.BackgroundColor is { } background)
        {
            var index = Array.FindIndex(global.Colors, c => c.A != 0 && c.R == background.R && c.G == background.G && c.B == background.B);
            screen[5] = (byte)Math.Max(0, index);
        }

        screen[6] = image.Metadata.GetFormatMetadata<GifMetadata>()?.PixelAspectRatio ?? 0;
        output.Write(screen);
        global?.Write(output);
    }

    private void WriteMetadata(MemoryStream output, Image image, bool animated)
    {
        if (animated)
        {
            var plays = Math.Max(0, LoopCount ?? image.Metadata.LoopCount ?? 0);
            if (plays != 1)
            {
                // The file counts repetitions after the first showing.
                var repeats = plays == 0 ? 0 : Math.Min(ushort.MaxValue, plays - 1);
                output.Write([0x21, 0xFF, 11]);
                output.Write("NETSCAPE2.0"u8);
                output.Write([3, 1, (byte)repeats, (byte)(repeats >> 8), 0]);
            }
        }

        if (!SkipMetadata && image.Metadata.GetFormatMetadata<GifMetadata>() is { Comments.Count: > 0 } gif)
        {
            foreach (var comment in gif.Comments)
            {
                // Comment extension: the text in sub-blocks of up to 255 bytes.
                var text = System.Text.Encoding.Latin1.GetBytes(comment);
                output.Write([0x21, 0xFE]);
                for (var i = 0; i < text.Length; i += 255)
                {
                    var n = Math.Min(255, text.Length - i);
                    output.WriteByte((byte)n);
                    output.Write(text, i, n);
                }

                output.WriteByte(0);
            }
        }

        if (!SkipMetadata && image.Metadata.Xmp is { Length: > 0 } xmp)
        {
            // XMP specification part 3: the packet raw, then a trailer that leads any sub-block
            // walk to the terminator.
            output.Write([0x21, 0xFF, 11]);
            output.Write("XMP DataXMP"u8);
            output.Write(xmp);
            output.WriteByte(1);
            for (var i = 255; i >= 0; i--)
            {
                output.WriteByte((byte)i);
            }

            output.WriteByte(0);
        }
    }

    /// <summary>LZW-compress a frame's indices, reordering rows first when interlacing.</summary>
    private byte[] Compress(byte[] indices, int width, int height, int bits, ImagingConfiguration configuration)
    {
        var source = indices;
        if (Interlace)
        {
            source = new byte[width * height];
            var stream = 0;
            foreach (var (start, step) in new[] { (0, 8), (4, 8), (2, 4), (1, 2) })
            {
                for (var y = start; y < height; y += step)
                {
                    indices.AsSpan(y * width, width).CopyTo(source.AsSpan(stream++ * width));
                }
            }
        }

        var minCodeSize = Math.Max(2, bits);
        var compressed = GifLzw.Encode(source, width * height, minCodeSize, configuration.MaxDegreeOfParallelism, out var size);

        // Framed: the minimum code size, sub-blocks of up to 255 bytes, a terminator.
        var blocks = (size + 254) / 255;
        var framed = new byte[1 + size + blocks + 1];
        framed[0] = (byte)minCodeSize;
        var o = 1;
        for (var i = 0; i < size; i += 255)
        {
            var n = Math.Min(255, size - i);
            framed[o++] = (byte)n;
            compressed.AsSpan(i, n).CopyTo(framed.AsSpan(o));
            o += n;
        }

        framed[o] = 0;
        return framed;
    }

    private void WriteImage(Stream destination, Rect rect, ColorTable? local, byte[] data)
    {
        Span<byte> descriptor = stackalloc byte[10];
        descriptor[0] = 0x2C;
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor[1..], (ushort)rect.X);
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor[3..], (ushort)rect.Y);
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor[5..], (ushort)rect.Width);
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor[7..], (ushort)rect.Height);
        descriptor[9] = (byte)((local is null ? 0 : 0x80 | (local.Bits - 1)) | (Interlace ? 0x40 : 0));
        destination.Write(descriptor);
        if (local is not null)
        {
            using var table = new MemoryStream();
            local.Write(table);
            destination.Write(table.GetBuffer(), 0, (int)table.Length);
        }

        destination.Write(data);
    }

    private readonly record struct Rect(int X, int Y, int Width, int Height)
    {
        public bool IsEmpty => Width <= 0 || Height <= 0;

        public Rect Union(Rect other) => IsEmpty ? other : other.IsEmpty ? this : FromEdges(
            Math.Min(X, other.X), Math.Min(Y, other.Y),
            Math.Max(X + Width, other.X + other.Width), Math.Max(Y + Height, other.Y + other.Height));

        public static Rect FromEdges(int x0, int y0, int x1, int y1) => new(x0, y0, x1 - x0, y1 - y0);
    }

    /// <summary>A palette as written: a power of two of at least two entries, and the transparent index.</summary>
    private sealed class ColorTable
    {
        public ColorTable(Rgba8[] colors, int transparent)
        {
            Colors = colors;
            Transparent = transparent;
            Bits = 1;
            while (1 << Bits < colors.Length)
            {
                Bits++;
            }
        }

        public Rgba8[] Colors { get; }

        public int Transparent { get; }

        /// <summary>log2 of the stored size, 1..8.</summary>
        public int Bits { get; }

        public void Write(Stream output)
        {
            var entries = 1 << Bits;
            var bytes = new byte[entries * 3];
            for (var i = 0; i < Colors.Length; i++)
            {
                bytes[i * 3] = Colors[i].R;
                bytes[i * 3 + 1] = Colors[i].G;
                bytes[i * 3 + 2] = Colors[i].B;
            }

            output.Write(bytes);
        }

        /// <summary>
        /// Make a quantiser's palette writable: one fully transparent entry at most (the most
        /// transparent, when it is below half), every other entry opaque. When
        /// <paramref name="required"/> and there is none, one is added, replacing the last entry
        /// if the palette is full; when only <paramref name="wanted"/>, it is added if there is room.
        /// </summary>
        public static ColorTable From(Rgba8[] palette, bool required, bool wanted)
        {
            var colors = palette.Length > 256 ? palette[..256] : (Rgba8[])palette.Clone();
            var transparent = -1;
            for (var i = 0; i < colors.Length; i++)
            {
                if (colors[i].A < 128 && (transparent < 0 || colors[i].A < colors[transparent].A))
                {
                    transparent = i;
                }
            }

            for (var i = 0; i < colors.Length; i++)
            {
                colors[i] = i == transparent ? default : colors[i] with { A = 255 };
            }

            if (transparent < 0 && (required || wanted))
            {
                if (colors.Length < 256)
                {
                    colors = [.. colors, default];
                    transparent = colors.Length - 1;
                }
                else if (required)
                {
                    transparent = colors.Length - 1;
                    colors[transparent] = default;
                }
            }

            if (colors.Length == 0)
            {
                colors = [new Rgba8(0, 0, 0, 255)];
            }

            return new ColorTable(colors, transparent);
        }
    }

    /// <summary>
    /// Writes frames one after another while keeping a model of the decoder's screen: which
    /// source colour each pixel shows. A frame stores the rectangle in which the next source
    /// frame differs from that model.
    /// </summary>
    private sealed class AnimationWriter(GifEncoder encoder, Image image, Stream destination, MemoryStream header, byte[] screen, bool alpha)
    {
        private readonly ImagingConfiguration _configuration = image.Configuration;
        private readonly int _width = image.Width;
        private readonly int _height = image.Height;
        private readonly byte _threshold = encoder.TransparencyThreshold;

        public void Run()
        {
            var frames = image.Frames;
            var count = frames.Count;
            var animated = count > 1;
            var dedup = encoder.DeduplicateFrames;
            var pixels = _width * _height;

            ColorTable? global = null;
            if (encoder.ColorTableMode == GifColorTableMode.Global)
            {
                global = BuildGlobal(alpha, wantTransparent: animated && dedup);
            }

            WriteScreen(header, screen, global, image);
            encoder.WriteMetadata(header, image, animated);
            destination.Write(header.GetBuffer(), 0, (int)header.Length);

            // What the decoder's screen shows, as the source colour each pixel came from; starts transparent.
            var shown = new uint[pixels];
            var current = Target(0);
            for (var f = 0; f < count; f++)
            {
                var next = f + 1 < count ? Target(f + 1) : null;

                // The part that changes; with no deduplication, everything.
                var rect = dedup ? Changed(current, shown) : new Rect(0, 0, _width, _height);

                // Pixels turning transparent in the next frame can only be cleared by disposing this one.
                var clear = next is not null && alpha ? TurningTransparent(current, next) : default;
                rect = rect.Union(clear);
                if (rect.IsEmpty)
                {
                    rect = new Rect(0, 0, 1, 1);
                }

                var disposal = !animated ? 0 : clear.IsEmpty ? 1 : 2;
                WriteFrame(frames[f], current, shown, rect, global, disposal, dedup && f > 0);

                // The screen now shows this frame in the rectangle, then the disposal.
                for (var y = rect.Y; y < rect.Y + rect.Height; y++)
                {
                    var line = shown.AsSpan(y * _width + rect.X, rect.Width);
                    if (disposal == 2)
                    {
                        line.Clear();
                    }
                    else
                    {
                        current.AsSpan(y * _width + rect.X, rect.Width).CopyTo(line);
                    }
                }

                current = next!;
            }

            destination.WriteByte(0x3B);
        }

        /// <summary>A frame as 8-bit RGBA words, alpha made binary: transparent pixels are 0.</summary>
        private uint[] Target(int index)
        {
            var source = image.Frames[index].Pixels;
            var target = new uint[_width * _height];
            var threshold = _threshold;
            var hasAlpha = alpha;
            new Processing.PassContext(_configuration).ForBands(_height, (long)_width * 4, (from, to) =>
            {
                for (var y = from; y < to; y++)
                {
                    var row = target.AsSpan(y * _width, _width);
                    PixelConverter.Convert(source.Format, source.GetRow(y), PixelFormat.Rgba8, MemoryMarshal.AsBytes(row), _width);
                    if (hasAlpha)
                    {
                        var bytes = MemoryMarshal.AsBytes(row);
                        for (var x = 0; x < row.Length; x++)
                        {
                            if (bytes[x * 4 + 3] < threshold)
                            {
                                row[x] = 0;
                            }
                            else
                            {
                                bytes[x * 4 + 3] = 255;
                            }
                        }
                    }
                }
            });

            return target;
        }

        /// <summary>The bounding box of the pixels in which the frame differs from the screen.</summary>
        private Rect Changed(uint[] target, uint[] shown)
        {
            int x0 = _width, y0 = -1, x1 = 0, y1 = -1;
            for (var y = 0; y < _height; y++)
            {
                var a = target.AsSpan(y * _width, _width);
                var b = shown.AsSpan(y * _width, _width);
                var first = a.CommonPrefixLength(b);
                if (first == _width)
                {
                    continue;
                }

                var last = _width - 1;
                while (last > first && a[last] == b[last])
                {
                    last--;
                }

                if (y0 < 0)
                {
                    y0 = y;
                }

                y1 = y;
                x0 = Math.Min(x0, first);
                x1 = Math.Max(x1, last + 1);
            }

            return y0 < 0 ? default : Rect.FromEdges(x0, y0, x1, y1 + 1);
        }

        /// <summary>The bounding box of pixels opaque in this frame and transparent in the next.</summary>
        private Rect TurningTransparent(uint[] current, uint[] next)
        {
            int x0 = _width, y0 = -1, x1 = 0, y1 = -1;
            for (var y = 0; y < _height; y++)
            {
                var o = y * _width;
                for (var x = 0; x < _width; x++)
                {
                    if (next[o + x] == 0 && current[o + x] != 0)
                    {
                        if (y0 < 0)
                        {
                            y0 = y;
                        }

                        y1 = y;
                        x0 = Math.Min(x0, x);
                        x1 = Math.Max(x1, x + 1);
                    }
                }
            }

            return y0 < 0 ? default : Rect.FromEdges(x0, y0, x1, y1 + 1);
        }

        /// <summary>
        /// One palette for every frame, from the frames stacked (an even selection of them when
        /// they are many). An animation gets a transparent row added, so that the quantiser keeps
        /// an entry free for unchanged pixels.
        /// </summary>
        private ColorTable BuildGlobal(bool transparency, bool wantTransparent)
        {
            var count = image.Frames.Count;
            var pixels = (long)_width * _height;
            var take = (int)Math.Clamp((1L << 23) / Math.Max(1, pixels), 1, count);
            var extra = wantTransparent ? 1 : 0;
            var rows = take * _height + extra;
            var anyTransparent = false;
            var stacked = new byte[(long)rows * _width * 4 > int.MaxValue ? throw new InvalidOperationException("The frames are too large to stack.") : rows * _width * 4];
            for (var i = 0; i < take; i++)
            {
                var index = (int)((long)i * count / take);
                var target = Target(index);
                anyTransparent |= transparency && Array.IndexOf(target, 0u) >= 0;
                MemoryMarshal.AsBytes(target.AsSpan()).CopyTo(stacked.AsSpan(i * _height * _width * 4));
            }

            var buffer = PixelBuffer.Wrap(stacked, _width, rows, PixelFormat.Rgba8);
            var palette = encoder.Quantizer.BuildPalette(buffer, _configuration);
            return ColorTable.From(palette, required: transparency && (anyTransparent || take < count), wanted: wantTransparent);
        }

        private void WriteFrame(ImageFrame frame, uint[] target, uint[] shown, Rect rect, ColorTable? global, int disposal, bool keepUnchanged)
        {
            // The rectangle's pixels, and the same with unchanged opaque pixels made transparent.
            var area = rect.Width * rect.Height;
            var plain = new uint[area];
            uint[]? kept = keepUnchanged ? new uint[area] : null;
            var keptAny = false;
            var transparentAny = false;
            for (var y = 0; y < rect.Height; y++)
            {
                var source = target.AsSpan((rect.Y + y) * _width + rect.X, rect.Width);
                source.CopyTo(plain.AsSpan(y * rect.Width));
                transparentAny |= source.Contains(0u);
                if (kept is not null)
                {
                    var screenRow = shown.AsSpan((rect.Y + y) * _width + rect.X, rect.Width);
                    var keptRow = kept.AsSpan(y * rect.Width, rect.Width);
                    for (var x = 0; x < rect.Width; x++)
                    {
                        var same = source[x] == screenRow[x];
                        keptAny |= same && source[x] != 0;
                        keptRow[x] = same ? 0 : source[x];
                    }
                }
            }

            var best = Encode(plain, rect, global, transparentAny);
            if (keptAny && (global is null || global.Transparent >= 0))
            {
                var candidate = Encode(kept!, rect, global, transparentRequired: true);
                if (candidate.Data.Length < best.Data.Length)
                {
                    best = candidate;
                }
            }

            var table = best.Table;
            var animated = image.Frames.Count > 1;
            if (animated || table.Transparent >= 0)
            {
                var delay = (int)Math.Clamp(Math.Round(frame.Metadata.Duration.TotalMilliseconds / 10), 0, ushort.MaxValue);
                destination.Write([
                    0x21, 0xF9, 4,
                    (byte)((disposal << 2) | (table.Transparent >= 0 ? 1 : 0)),
                    (byte)delay, (byte)(delay >> 8),
                    (byte)Math.Max(0, table.Transparent),
                    0,
                ]);
            }

            encoder.WriteImage(destination, rect, global is null ? table : null, best.Data);
        }

        private (ColorTable Table, byte[] Data) Encode(uint[] rgba, Rect rect, ColorTable? global, bool transparentRequired)
        {
            var bytes = MemoryMarshal.AsBytes(rgba.AsSpan()).ToArray();
            var buffer = PixelBuffer.Wrap(bytes, rect.Width, rect.Height, PixelFormat.Rgba8);
            var quantizer = encoder.Quantizer;
            var table = global ?? ColorTable.From(quantizer.BuildPalette(buffer, _configuration), transparentRequired, wanted: false);
            var indexed = PaletteMapper.Map(buffer, table.Colors, quantizer.Dither, quantizer.DitherStrength, TransparencyHandling.Clear, quantizer.Matching, _configuration);
            return (table, encoder.Compress(indexed.Indices, rect.Width, rect.Height, table.Bits, _configuration));
        }
    }
}
