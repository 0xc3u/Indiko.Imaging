using Indiko.Imaging.Conversion;

namespace Indiko.Imaging;

/// <summary>How a pixel layout holds alpha.</summary>
public enum AlphaRepresentation
{
    /// <summary>No alpha: every pixel is opaque.</summary>
    None,

    /// <summary>Alpha beside colour that is independent of it.</summary>
    Straight,

    /// <summary>Alpha beside colour that has already been multiplied by it.</summary>
    Premultiplied,
}

/// <summary>What each <see cref="ExchangeFormat"/> is: its size, channels, precision and alpha.</summary>
public static class ExchangeFormatExtensions
{
    // Bits per channel in memory order (for packed words, from the least significant bit), and alpha.
    private static readonly (byte[] Bits, AlphaRepresentation Alpha)[] Table = Build();

    private static (byte[] Bits, AlphaRepresentation Alpha)[] Build()
    {
        var table = new (byte[], AlphaRepresentation)[Enum.GetValues<ExchangeFormat>().Length];
        const AlphaRepresentation None = AlphaRepresentation.None, Straight = AlphaRepresentation.Straight, Pre = AlphaRepresentation.Premultiplied;
        void Set(ExchangeFormat f, AlphaRepresentation alpha, params byte[] bits) => table[(int)f] = (bits, alpha);

        Set(ExchangeFormat.Alpha8, Straight, 8);
        Set(ExchangeFormat.Gray8, None, 8);
        Set(ExchangeFormat.Gray16, None, 16);
        Set(ExchangeFormat.GrayAlpha8, Straight, 8, 8);
        Set(ExchangeFormat.GrayAlpha8Premultiplied, Pre, 8, 8);
        Set(ExchangeFormat.GrayAlpha16, Straight, 16, 16);
        Set(ExchangeFormat.Rgb8, None, 8, 8, 8);
        Set(ExchangeFormat.Rgb16, None, 16, 16, 16);
        Set(ExchangeFormat.RgbF32, None, 32, 32, 32);
        Set(ExchangeFormat.Rgba8, Straight, 8, 8, 8, 8);
        Set(ExchangeFormat.Rgba8Premultiplied, Pre, 8, 8, 8, 8);
        Set(ExchangeFormat.Rgba16, Straight, 16, 16, 16, 16);
        Set(ExchangeFormat.Rgba16Premultiplied, Pre, 16, 16, 16, 16);
        Set(ExchangeFormat.RgbaF16, Straight, 16, 16, 16, 16);
        Set(ExchangeFormat.RgbaF16Premultiplied, Pre, 16, 16, 16, 16);
        Set(ExchangeFormat.RgbaF32, Straight, 32, 32, 32, 32);
        Set(ExchangeFormat.RgbaF32Premultiplied, Pre, 32, 32, 32, 32);
        Set(ExchangeFormat.Bgr8, None, 8, 8, 8);
        Set(ExchangeFormat.Bgra8, Straight, 8, 8, 8, 8);
        Set(ExchangeFormat.Bgra8Premultiplied, Pre, 8, 8, 8, 8);
        Set(ExchangeFormat.Argb8, Straight, 8, 8, 8, 8);
        Set(ExchangeFormat.Argb8Premultiplied, Pre, 8, 8, 8, 8);
        Set(ExchangeFormat.Abgr8, Straight, 8, 8, 8, 8);
        Set(ExchangeFormat.Abgr8Premultiplied, Pre, 8, 8, 8, 8);
        Set(ExchangeFormat.Bgr565, None, 5, 6, 5);
        Set(ExchangeFormat.Bgra4444, Straight, 4, 4, 4, 4);
        Set(ExchangeFormat.Bgra5551, Straight, 5, 5, 5, 1);
        Set(ExchangeFormat.Rgba1010102, Straight, 10, 10, 10, 2);
        Set(ExchangeFormat.SByte2, None, 8, 8);
        Set(ExchangeFormat.SByte4, Straight, 8, 8, 8, 8);
        Set(ExchangeFormat.NormalizedByte2, None, 8, 8);
        Set(ExchangeFormat.NormalizedByte4, Straight, 8, 8, 8, 8);
        Set(ExchangeFormat.NormalizedShort2, None, 16, 16);
        Set(ExchangeFormat.NormalizedShort4, Straight, 16, 16, 16, 16);
        Set(ExchangeFormat.Short2, None, 16, 16);
        Set(ExchangeFormat.Short4, Straight, 16, 16, 16, 16);
        Set(ExchangeFormat.Rg16, None, 16, 16);
        Set(ExchangeFormat.HalfSingle, None, 16);
        Set(ExchangeFormat.Half2, None, 16, 16);
        return table;
    }

    private static (byte[] Bits, AlphaRepresentation Alpha) Entry(ExchangeFormat format) =>
        (uint)format < (uint)Table.Length && Table[(int)format].Bits is not null
            ? Table[(int)format]
            : throw new ArgumentOutOfRangeException(nameof(format), format, "Not an exchange format.");

    /// <summary>The description of an exchange format.</summary>
    /// <param name="format">The format.</param>
    extension(ExchangeFormat format)
    {
        /// <summary>Bits per pixel.</summary>
        /// <exception cref="ArgumentOutOfRangeException">Not a member of <see cref="ExchangeFormat"/>.</exception>
        public int BitsPerPixel
        {
            get
            {
                var bits = 0;
                foreach (var b in Entry(format).Bits)
                {
                    bits += b;
                }

                return bits;
            }
        }

        /// <summary>Bytes per pixel.</summary>
        /// <exception cref="ArgumentOutOfRangeException">Not a member of <see cref="ExchangeFormat"/>.</exception>
        public int BytesPerPixel => format.BitsPerPixel / 8;

        /// <summary>The number of channels, alpha included.</summary>
        /// <exception cref="ArgumentOutOfRangeException">Not a member of <see cref="ExchangeFormat"/>.</exception>
        public int ChannelCount => Entry(format).Bits.Length;

        /// <summary>
        /// The bits of each channel in memory order; for the packed layouts, from the least
        /// significant bit of the word.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">Not a member of <see cref="ExchangeFormat"/>.</exception>
        public IReadOnlyList<int> ChannelBits => Array.ConvertAll(Entry(format).Bits, b => (int)b);

        /// <summary>How the layout holds alpha.</summary>
        /// <exception cref="ArgumentOutOfRangeException">Not a member of <see cref="ExchangeFormat"/>.</exception>
        public AlphaRepresentation Alpha => Entry(format).Alpha;

        /// <summary>The storage an image takes when it is brought in from this layout.</summary>
        /// <exception cref="ArgumentOutOfRangeException">Not a member of <see cref="ExchangeFormat"/>.</exception>
        public PixelFormat Storage => PixelConverter.StorageFor(format);
    }
}
