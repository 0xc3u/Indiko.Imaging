using System.Runtime.InteropServices;

namespace Indiko.Imaging;

/// <summary>A pixel struct laid out exactly as one <see cref="PixelFormat"/> stores a pixel.</summary>
public interface IPixel
{
    /// <summary>The storage this struct matches.</summary>
    static abstract PixelFormat Format { get; }
}

/// <summary>An 8-bit RGBA pixel, straight alpha.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public record struct Rgba8(byte R, byte G, byte B, byte A) : IPixel
{
    /// <inheritdoc/>
    public static PixelFormat Format => PixelFormat.Rgba8;
}

/// <summary>An 8-bit RGB pixel.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public record struct Rgb8(byte R, byte G, byte B) : IPixel
{
    /// <inheritdoc/>
    public static PixelFormat Format => PixelFormat.Rgb8;
}

/// <summary>An 8-bit grey pixel.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public record struct Gray8(byte L) : IPixel
{
    /// <inheritdoc/>
    public static PixelFormat Format => PixelFormat.Gray8;
}

/// <summary>An 8-bit grey and alpha pixel.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public record struct GrayAlpha8(byte L, byte A) : IPixel
{
    /// <inheritdoc/>
    public static PixelFormat Format => PixelFormat.GrayAlpha8;
}

/// <summary>A 16-bit RGBA pixel.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 2)]
public record struct Rgba16(ushort R, ushort G, ushort B, ushort A) : IPixel
{
    /// <inheritdoc/>
    public static PixelFormat Format => PixelFormat.Rgba16;
}

/// <summary>A 16-bit RGB pixel.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 2)]
public record struct Rgb16(ushort R, ushort G, ushort B) : IPixel
{
    /// <inheritdoc/>
    public static PixelFormat Format => PixelFormat.Rgb16;
}

/// <summary>A 16-bit grey pixel.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 2)]
public record struct Gray16(ushort L) : IPixel
{
    /// <inheritdoc/>
    public static PixelFormat Format => PixelFormat.Gray16;
}

/// <summary>A 16-bit grey and alpha pixel.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 2)]
public record struct GrayAlpha16(ushort L, ushort A) : IPixel
{
    /// <inheritdoc/>
    public static PixelFormat Format => PixelFormat.GrayAlpha16;
}

/// <summary>A float RGBA pixel, straight alpha.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public record struct RgbaF(float R, float G, float B, float A) : IPixel
{
    /// <inheritdoc/>
    public static PixelFormat Format => PixelFormat.RgbaF32;
}
