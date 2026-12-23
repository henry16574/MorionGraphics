namespace Morion.Graphics.Effects;

/// <summary>
/// Two-stop color gradient overlay mode applied over decoded RGBA pixels (preserving source alpha).
/// </summary>
public enum ImageGradientOverlayStyle
{
    /// <summary>No color gradient overlay applied.</summary>
    None = 0,

    /// <summary>Linear two-color gradient oriented by <see cref="ImageEffectOptions.GradientAngleDegrees"/>.</summary>
    Linear = 1,

    /// <summary>Radial two-color gradient radiating outward from image center.</summary>
    Radial = 2
}

/// <summary>
/// Built-in artistic color tone filter presets applied deterministically to RGBA pixels.
/// </summary>
public enum ImageColorTonePreset
{
    /// <summary>Original image colors.</summary>
    None = 0,

    /// <summary>Perceptual Rec.709 grayscale conversion.</summary>
    Grayscale = 1,

    /// <summary>Warm archival sepia tone.</summary>
    Sepia = 2,

    /// <summary>RGB color negative inversion (alpha preserved).</summary>
    Invert = 3,

    /// <summary>Golden warm sunlight shift.</summary>
    Warm = 4,

    /// <summary>Crisp cool azure shift.</summary>
    Cool = 5,

    /// <summary>Softened high-key washout suited for subtle page watermarks.</summary>
    Washout = 6
}
