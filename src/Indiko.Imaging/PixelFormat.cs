using System.Runtime.CompilerServices;

namespace Indiko.Imaging;

/// <summary>The numeric type of one channel value.</summary>
public enum ComponentType : byte
{
    /// <summary>8-bit unsigned integer, 0..255.</summary>
    U8,

    /// <summary>16-bit unsigned integer, 0..65535.</summary>
    U16,

    /// <summary>IEEE 754 half-precision float, nominally 0..1.</summary>
    F16,

    /// <summary>IEEE 754 single-precision float, nominally 0..1.</summary>
    F32,
}

/// <summary>Which channels a pixel has. Channels are always stored in the order of the name.</summary>
public enum ColorModel : byte
{
    /// <summary>Coverage only.</summary>
    Alpha,

    /// <summary>One grey channel.</summary>
    Gray,

    /// <summary>Grey, then alpha.</summary>
    GrayAlpha,

    /// <summary>Red, green, blue.</summary>
    Rgb,

    /// <summary>Red, green, blue, alpha.</summary>
    Rgba,
}

/// <summary>
/// How a frame stores its pixels: which channels, of which numeric type, and whether colour is
/// premultiplied by alpha. Channels are interleaved in canonical order.
/// </summary>
/// <remarks>
/// Five channel models in four component types, straight or premultiplied where there is alpha,
/// cover everything the library processes. Any other layout -- swapped channel
/// orders, packed or signed types -- is an <see cref="ExchangeFormat"/>, converted on the way in
/// and out.
/// </remarks>
public readonly record struct PixelFormat
{
    /// <summary>A storage.</summary>
    /// <exception cref="ArgumentException">Premultiplication requested for a model without alpha.</exception>
    public PixelFormat(ColorModel model, ComponentType component, bool premultiplied = false)
    {
        if (premultiplied && !HasAlphaChannel(model))
        {
            throw new ArgumentException($"{model} has no alpha to premultiply by.", nameof(premultiplied));
        }

        Model = model;
        Component = component;
        Premultiplied = premultiplied;
    }

    /// <summary>The channels.</summary>
    public ColorModel Model { get; }

    /// <summary>The numeric type of each channel.</summary>
    public ComponentType Component { get; }

    /// <summary>Whether colour channels are multiplied by alpha.</summary>
    public bool Premultiplied { get; }

    /// <summary>Number of channels.</summary>
    public int Channels => Model switch
    {
        ColorModel.Alpha or ColorModel.Gray => 1,
        ColorModel.GrayAlpha => 2,
        ColorModel.Rgb => 3,
        _ => 4,
    };

    /// <summary>Bytes per channel value.</summary>
    public int BytesPerComponent => Component switch
    {
        ComponentType.U8 => 1,
        ComponentType.U16 or ComponentType.F16 => 2,
        _ => 4,
    };

    /// <summary>Bytes per pixel.</summary>
    public int BytesPerPixel => Channels * BytesPerComponent;

    /// <summary>Bits per pixel.</summary>
    public int BitsPerPixel => BytesPerPixel * 8;

    /// <summary>Whether there is an alpha channel.</summary>
    public bool HasAlpha => HasAlphaChannel(Model);

    /// <summary>How alpha is held: none, straight or premultiplied.</summary>
    public AlphaRepresentation Alpha =>
        !HasAlpha ? AlphaRepresentation.None : Premultiplied ? AlphaRepresentation.Premultiplied : AlphaRepresentation.Straight;

    /// <summary>Bits per component.</summary>
    public int BitsPerComponent => BytesPerComponent * 8;

    /// <summary>Whether the pixel carries colour (three colour channels) rather than grey.</summary>
    public bool IsColor => Model is ColorModel.Rgb or ColorModel.Rgba;

    /// <summary>Index of the alpha channel, or -1.</summary>
    public int AlphaIndex => Model switch
    {
        ColorModel.Alpha => 0,
        ColorModel.GrayAlpha => 1,
        ColorModel.Rgba => 3,
        _ => -1,
    };

    /// <summary>This storage with another component type.</summary>
    public PixelFormat WithComponent(ComponentType component) => new(Model, component, Premultiplied);

    /// <summary>This storage, premultiplied or not.</summary>
    public PixelFormat WithPremultiplied(bool premultiplied) => new(Model, Component, premultiplied && HasAlpha);

    /// <inheritdoc/>
    public override string ToString() =>
        $"{Model}{Component switch { ComponentType.U8 => "8", ComponentType.U16 => "16", ComponentType.F16 => "F16", _ => "F32" }}{(Premultiplied ? "P" : "")}";

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasAlphaChannel(ColorModel model) => model is ColorModel.Alpha or ColorModel.GrayAlpha or ColorModel.Rgba;

    /// <summary>8-bit RGBA, straight alpha.</summary>
    public static PixelFormat Rgba8 { get; } = new(ColorModel.Rgba, ComponentType.U8);

    /// <summary>8-bit RGBA, premultiplied alpha.</summary>
    public static PixelFormat Rgba8Premultiplied { get; } = new(ColorModel.Rgba, ComponentType.U8, true);

    /// <summary>8-bit RGB.</summary>
    public static PixelFormat Rgb8 { get; } = new(ColorModel.Rgb, ComponentType.U8);

    /// <summary>8-bit grey.</summary>
    public static PixelFormat Gray8 { get; } = new(ColorModel.Gray, ComponentType.U8);

    /// <summary>8-bit grey and alpha.</summary>
    public static PixelFormat GrayAlpha8 { get; } = new(ColorModel.GrayAlpha, ComponentType.U8);

    /// <summary>8-bit alpha only.</summary>
    public static PixelFormat Alpha8 { get; } = new(ColorModel.Alpha, ComponentType.U8);

    /// <summary>16-bit RGBA.</summary>
    public static PixelFormat Rgba16 { get; } = new(ColorModel.Rgba, ComponentType.U16);

    /// <summary>16-bit RGB.</summary>
    public static PixelFormat Rgb16 { get; } = new(ColorModel.Rgb, ComponentType.U16);

    /// <summary>16-bit RGBA, premultiplied alpha.</summary>
    public static PixelFormat Rgba16Premultiplied { get; } = new(ColorModel.Rgba, ComponentType.U16, true);

    /// <summary>16-bit grey.</summary>
    public static PixelFormat Gray16 { get; } = new(ColorModel.Gray, ComponentType.U16);

    /// <summary>16-bit grey and alpha.</summary>
    public static PixelFormat GrayAlpha16 { get; } = new(ColorModel.GrayAlpha, ComponentType.U16);

    /// <summary>Half-float RGBA, straight alpha.</summary>
    public static PixelFormat RgbaF16 { get; } = new(ColorModel.Rgba, ComponentType.F16);

    /// <summary>Half-float RGBA, premultiplied alpha.</summary>
    public static PixelFormat RgbaF16Premultiplied { get; } = new(ColorModel.Rgba, ComponentType.F16, true);

    /// <summary>Float RGBA, straight alpha.</summary>
    public static PixelFormat RgbaF32 { get; } = new(ColorModel.Rgba, ComponentType.F32);

    /// <summary>Float RGBA, premultiplied alpha.</summary>
    public static PixelFormat RgbaF32Premultiplied { get; } = new(ColorModel.Rgba, ComponentType.F32, true);

    /// <summary>Float RGB.</summary>
    public static PixelFormat RgbF32 { get; } = new(ColorModel.Rgb, ComponentType.F32);
}
