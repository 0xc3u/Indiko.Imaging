namespace Indiko.Imaging.Formats.Gif;

/// <summary>
/// What a GIF states besides pixels and the format-neutral metadata: read on decode, and used by
/// <see cref="GifEncoder"/> for settings not set explicitly. The global colour table is
/// <see cref="ImageMetadata.Palette"/>; a frame's local table is <see cref="FrameMetadata.Palette"/>.
/// </summary>
public sealed class GifMetadata : IFormatMetadata
{
    /// <summary>Whether the frames used one global colour table or local ones.</summary>
    public GifColorTableMode ColorTableMode { get; set; } = GifColorTableMode.Global;

    /// <summary>The logical screen's background colour index.</summary>
    public byte BackgroundColorIndex { get; set; }

    /// <summary>The logical screen's pixel aspect ratio byte (0: not given; otherwise (n + 15) / 64).</summary>
    public byte PixelAspectRatio { get; set; }

    /// <summary>The text of the comment extensions, in order (ASCII as the specification asks; decoded as ISO 8859-1).</summary>
    public List<string> Comments { get; } = [];

    /// <inheritdoc/>
    public IFormatMetadata Clone()
    {
        var copy = new GifMetadata
        {
            ColorTableMode = ColorTableMode,
            BackgroundColorIndex = BackgroundColorIndex,
            PixelAspectRatio = PixelAspectRatio,
        };
        copy.Comments.AddRange(Comments);
        return copy;
    }
}

/// <summary>What a GIF states about one frame, as stored.</summary>
public sealed class GifFrameMetadata : IFormatMetadata
{
    /// <summary>The disposal method of the graphic control extension, 0 to 7 (0 and 1 leave the frame, 2 clears it, 3 restores).</summary>
    public byte DisposalMethod { get; set; }

    /// <summary>The transparent colour index, or null when the frame has none.</summary>
    public byte? TransparencyIndex { get; set; }

    /// <summary>The delay in hundredths of a second, as stored.</summary>
    public ushort DelayCentiseconds { get; set; }

    /// <summary>Whether the frame had a local colour table.</summary>
    public bool HasLocalColorTable { get; set; }

    /// <summary>Whether the frame's rows were interlaced.</summary>
    public bool Interlaced { get; set; }

    /// <inheritdoc/>
    public IFormatMetadata Clone() => new GifFrameMetadata
    {
        DisposalMethod = DisposalMethod,
        TransparencyIndex = TransparencyIndex,
        DelayCentiseconds = DelayCentiseconds,
        HasLocalColorTable = HasLocalColorTable,
        Interlaced = Interlaced,
    };
}
