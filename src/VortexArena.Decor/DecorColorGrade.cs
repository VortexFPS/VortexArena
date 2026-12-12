using System.Globalization;
using System.Numerics;

namespace VortexArena.Decor;

/// <summary>
/// Per-material, per-layer, or per-variant colour grading parameters (backlog D11, plan §15 decision O3-A).
///
/// Allows shipped game textures to be re-toned across themes and variants without duplicating bitmaps:
/// tint multiplies RGB, hue shift rotates colour around the achromatic axis, saturation scales distance
/// from Rec.709 luminance, contrast scales around 0.5, and brightness scales final output.
/// </summary>
public readonly record struct DecorColorGrade(
    Vector3 TintRgb,
    float HueShiftDeg,
    float Saturation,
    float Contrast,
    float Brightness)
{
    /// <summary>Minimum allowed tint/saturation/contrast/brightness multiplier.</summary>
    public const float MinMultiplier = 0f;

    /// <summary>Maximum sane tint/saturation/contrast/brightness multiplier.</summary>
    public const float MaxMultiplier = 4f;

    /// <summary>Rec.709 relative luminance weights for deterministic desaturation.</summary>
    private static readonly Vector3 LumaWeights = new(0.2126f, 0.7152f, 0.0722f);

    /// <summary>Unit vector along the achromatic (grey) axis <c>(1, 1, 1) / sqrt(3)</c>.</summary>
    private static readonly Vector3 GreyAxis = Vector3.Normalize(Vector3.One);

    /// <summary>Neutral colour grade that leaves input RGB unchanged.</summary>
    public static DecorColorGrade Identity => new(Vector3.One, 0f, 1f, 1f, 1f);

    /// <summary>True when all parameters equal <see cref="Identity"/>.</summary>
    public bool IsIdentity =>
        TintRgb == Vector3.One
        && HueShiftDeg == 0f
        && Saturation == 1f
        && Contrast == 1f
        && Brightness == 1f;

    /// <summary>
    /// True when every component is finite and non-negative (except <see cref="HueShiftDeg"/>, which may be any
    /// finite angle in degrees).
    /// </summary>
    public bool IsFiniteAndValid =>
        float.IsFinite(TintRgb.X) && float.IsFinite(TintRgb.Y) && float.IsFinite(TintRgb.Z)
        && TintRgb.X >= MinMultiplier && TintRgb.Y >= MinMultiplier && TintRgb.Z >= MinMultiplier
        && float.IsFinite(HueShiftDeg)
        && float.IsFinite(Saturation) && Saturation >= MinMultiplier
        && float.IsFinite(Contrast) && Contrast >= MinMultiplier
        && float.IsFinite(Brightness) && Brightness >= MinMultiplier;

    /// <summary>
    /// Normalize a hue shift angle in degrees into the canonical half-open range <c>[-180, 180)</c>.
    /// Non-finite inputs return <c>0</c>.
    /// </summary>
    public static float NormalizeHueShift(float degrees)
    {
        if (!float.IsFinite(degrees))
            return 0f;

        float wrapped = degrees % 360f;
        if (wrapped >= 180f)
            wrapped -= 360f;
        else if (wrapped < -180f)
            wrapped += 360f;
        return wrapped == 0f ? 0f : wrapped;
    }

    /// <summary>
    /// Return a sanitized copy with components clamped to <c>[0, 4]</c> and hue normalized to <c>[-180, 180)</c>.
    /// Non-finite values fall back to <see cref="Identity"/> defaults.
    /// </summary>
    public DecorColorGrade Clamped()
    {
        static float ClampMul(float v, float fallback)
            => float.IsFinite(v) ? Math.Clamp(v, MinMultiplier, MaxMultiplier) : fallback;

        return new DecorColorGrade(
            new Vector3(
                ClampMul(TintRgb.X, 1f),
                ClampMul(TintRgb.Y, 1f),
                ClampMul(TintRgb.Z, 1f)),
            NormalizeHueShift(HueShiftDeg),
            ClampMul(Saturation, 1f),
            ClampMul(Contrast, 1f),
            ClampMul(Brightness, 1f));
    }

    /// <summary>
    /// Compose a base material grade with a variant/global override grade.
    /// Multipliers multiply, hue shifts add modulo 360°, and resulting multipliers are clamped to safe bounds.
    /// </summary>
    public static DecorColorGrade Compose(DecorColorGrade baseGrade, DecorColorGrade variantGrade)
    {
        DecorColorGrade a = baseGrade.Clamped();
        DecorColorGrade b = variantGrade.Clamped();

        return new DecorColorGrade(
            new Vector3(
                Math.Clamp(a.TintRgb.X * b.TintRgb.X, MinMultiplier, MaxMultiplier),
                Math.Clamp(a.TintRgb.Y * b.TintRgb.Y, MinMultiplier, MaxMultiplier),
                Math.Clamp(a.TintRgb.Z * b.TintRgb.Z, MinMultiplier, MaxMultiplier)),
            NormalizeHueShift(a.HueShiftDeg + b.HueShiftDeg),
            Math.Clamp(a.Saturation * b.Saturation, MinMultiplier, MaxMultiplier),
            Math.Clamp(a.Contrast * b.Contrast, MinMultiplier, MaxMultiplier),
            Math.Clamp(a.Brightness * b.Brightness, MinMultiplier, MaxMultiplier));
    }

    /// <summary>
    /// Deterministically apply this colour grade to an RGB colour in <c>[0, 1]</c>, returning the graded RGB
    /// clamped to <c>[0, 1]</c>. Uses Rodrigues rotation around the achromatic axis so pure greys remain grey
    /// and hue shifts compose identically to a GPU colour-grading matrix.
    /// </summary>
    public Vector3 ApplyToRgb(Vector3 rgb)
    {
        Vector3 c = new(
            float.IsFinite(rgb.X) ? rgb.X : 0f,
            float.IsFinite(rgb.Y) ? rgb.Y : 0f,
            float.IsFinite(rgb.Z) ? rgb.Z : 0f);

        if (IsIdentity)
            return Vector3.Clamp(c, Vector3.Zero, Vector3.One);

        DecorColorGrade g = Clamped();

        // 1. Tint multiply.
        c *= g.TintRgb;

        // 2. Hue shift via exact Rodrigues rotation around (1,1,1)/sqrt(3).
        if (MathF.Abs(g.HueShiftDeg) > 1e-5f)
        {
            float rad = g.HueShiftDeg * (MathF.PI / 180f);
            float cosA = MathF.Cos(rad);
            float sinA = MathF.Sin(rad);
            float kDotC = Vector3.Dot(GreyAxis, c);
            c = c * cosA + Vector3.Cross(GreyAxis, c) * sinA + GreyAxis * (kDotC * (1f - cosA));
        }

        // 3. Saturation around Rec.709 luminance.
        if (MathF.Abs(g.Saturation - 1f) > 1e-6f)
        {
            float luma = Vector3.Dot(c, LumaWeights);
            c = new Vector3(
                luma + (c.X - luma) * g.Saturation,
                luma + (c.Y - luma) * g.Saturation,
                luma + (c.Z - luma) * g.Saturation);
        }

        // 4. Contrast around 0.5 midpoint.
        if (MathF.Abs(g.Contrast - 1f) > 1e-6f)
        {
            c = new Vector3(
                (c.X - 0.5f) * g.Contrast + 0.5f,
                (c.Y - 0.5f) * g.Contrast + 0.5f,
                (c.Z - 0.5f) * g.Contrast + 0.5f);
        }

        // 5. Brightness scale.
        if (MathF.Abs(g.Brightness - 1f) > 1e-6f)
            c *= g.Brightness;

        return Vector3.Clamp(c, Vector3.Zero, Vector3.One);
    }

    /// <summary>
    /// Parse a <c>#RRGGBB</c> hex colour into a normalized <see cref="Vector3"/> in <c>[0, 1]</c>.
    /// </summary>
    public static bool TryParseHexRgb(string text, out Vector3 rgb)
    {
        rgb = Vector3.One;
        if (string.IsNullOrEmpty(text) || text.Length != 7 || text[0] != '#')
            return false;

        if (!byte.TryParse(text.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r)
            || !byte.TryParse(text.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g)
            || !byte.TryParse(text.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
        {
            return false;
        }

        rgb = new Vector3(r / 255f, g / 255f, b / 255f);
        return true;
    }
}
