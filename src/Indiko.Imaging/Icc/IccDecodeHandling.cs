namespace Indiko.Imaging.Icc;

/// <summary>What <see cref="LoadOptions.ColorProfiles"/> does after a decoder has run.</summary>
internal static class IccDecodeHandling
{
    public static void Apply(Image image, LoadOptions options)
    {
        if (options.ColorProfiles == ColorProfileHandling.Preserve || image.Metadata.Icc is not { Length: > 0 } bytes)
        {
            return;
        }

        if (!TryParse(bytes, options, out var profile))
        {
            return;
        }

        var equivalent = profile.IsSrgbEquivalent();
        if (options.ColorProfiles == ColorProfileHandling.Compact)
        {
            if (equivalent)
            {
                image.Metadata.Icc = (byte[])IccProfile.CompactSrgbBytes.Clone();
            }

            return;
        }

        if (equivalent)
        {
            image.Metadata.Icc = null;
            return;
        }

        // A profile that does not fit the pixels (say CMYK on pixels a decoder already made
        // RGB, or one without a usable transform) is left where it is, with the pixels.
        IccTransform transform;
        try
        {
            transform = new IccTransform(profile, IccProfile.SrgbInstance, IntentOf(profile));
        }
        catch (InvalidImageContentException)
        {
            return;
        }

        if (!transform.CanApply(image.Format))
        {
            return;
        }

        transform.Apply(image);
        image.Metadata.Icc = null;
    }

    /// <summary>The intent to convert an embedded profile with: its header's, with absolute taken as relative.</summary>
    public static IccRenderingIntent IntentOf(IccProfile profile) =>
        profile.RenderingIntent is IccRenderingIntent.AbsoluteColorimetric or > IccRenderingIntent.AbsoluteColorimetric
            ? IccRenderingIntent.RelativeColorimetric
            : profile.RenderingIntent;

    /// <summary>
    /// Parse an embedded profile. Damage is an error in strict mode; otherwise the profile is
    /// left alone.
    /// </summary>
    public static bool TryParse(byte[] bytes, LoadOptions options, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IccProfile? profile)
    {
        if (options.Integrity == DecodeIntegrity.Strict)
        {
            profile = IccProfile.Parse(bytes, DecodeIntegrity.Strict);
            return true;
        }

        return IccProfile.TryParse(bytes, out profile, DecodeIntegrity.TolerateAncillary);
    }

    /// <summary>
    /// For decoders holding CMYK samples: a transform to sRGB when the options ask for
    /// conversion and the embedded profile is a usable CMYK profile; null otherwise.
    /// </summary>
    public static IccTransform? CmykToSrgb(byte[]? bytes, LoadOptions options)
    {
        if (options.ColorProfiles != ColorProfileHandling.ConvertToSrgb || bytes is not { Length: > 0 } || !TryParse(bytes, options, out var profile)
            || profile.ColorSpace != IccColorSpaces.Cmyk)
        {
            return null;
        }

        try
        {
            var transform = new IccTransform(profile, IccProfile.SrgbInstance, IntentOf(profile));
            return transform is { InputChannels: 4, OutputChannels: 3 } ? transform : null;
        }
        catch (InvalidImageContentException)
        {
            return null;
        }
    }
}
