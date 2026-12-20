using System.Globalization;
using System.Numerics;
using System.Text;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Display unit system for editor dimension labels and drag read-outs (backlog H9, <c>cl_editor_units</c>).
///
/// Xonotic's standard block scale is <see cref="EditorDragReadoutModel.QuakeUnitsPerMetre"/> (<c>32u = 1m</c>):
/// a 32u block is ~1 metre, a 69u standing player hull is ~2.15m tall, and a 128u room grid equals 4.0m.
/// </summary>
public enum EditorUnitMode
{
    /// <summary>Native Quake/Xonotic world units (e.g. <c>128u</c>).</summary>
    GameUnits = 0,

    /// <summary>Metric display using Xonotic's <c>32u = 1m</c> block scale (e.g. <c>4.0m</c>).</summary>
    Metres = 1,
}

/// <summary>
/// Visibility mode for on-selection 3D bounding-box dimension labels (backlog H9, <c>cl_editor_size_labels</c>).
/// </summary>
public enum EditorSizeLabelMode
{
    /// <summary>Never draw edge size labels.</summary>
    Never = 0,

    /// <summary>Draw edge size labels only while a transform drag is active.</summary>
    WhileDragging = 1,

    /// <summary>Always draw edge size labels on the current selection (default).</summary>
    Always = 2,
}

/// <summary>
/// Godot-free formatting helpers for H9 gizmo read-outs: bounding-box dimensions, live drag deltas,
/// snap guide callouts, and mid-drag typed numeric entry prompts (overhaul plan §4–§5, mockup 1 &amp; 3C).
/// </summary>
public static class EditorDragReadoutModel
{
    /// <summary>
    /// Standard Xonotic block scale used for <see cref="EditorUnitMode.Metres"/> conversions:
    /// <c>32 Quake units = 1.0 metre</c> (matching overhaul plan §8's 32u block scale).
    /// </summary>
    public const float QuakeUnitsPerMetre = 32f;

    private const float ZeroEpsilon = 0.05f;
    private const float AxisDominanceThreshold = 0.5f;

    /// <summary>Parse <c>cl_editor_units</c> into an <see cref="EditorUnitMode"/> (defaults to <see cref="EditorUnitMode.GameUnits"/>).</summary>
    public static EditorUnitMode ParseUnitMode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return EditorUnitMode.GameUnits;

        string trimmed = raw.Trim();
        if (string.Equals(trimmed, "1", StringComparison.Ordinal)
            || string.Equals(trimmed, "m", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "metres", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "meters", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "metric", StringComparison.OrdinalIgnoreCase))
        {
            return EditorUnitMode.Metres;
        }

        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int code) && code != 0)
            return EditorUnitMode.Metres;

        return EditorUnitMode.GameUnits;
    }

    /// <summary>Parse <c>cl_editor_size_labels</c> into an <see cref="EditorSizeLabelMode"/> (defaults to <see cref="EditorSizeLabelMode.Always"/>).</summary>
    public static EditorSizeLabelMode ParseSizeLabelMode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return EditorSizeLabelMode.Always;

        string trimmed = raw.Trim();
        if (string.Equals(trimmed, "0", StringComparison.Ordinal)
            || string.Equals(trimmed, "never", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "off", StringComparison.OrdinalIgnoreCase))
        {
            return EditorSizeLabelMode.Never;
        }

        if (string.Equals(trimmed, "1", StringComparison.Ordinal)
            || string.Equals(trimmed, "drag", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "dragging", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "whiledragging", StringComparison.OrdinalIgnoreCase))
        {
            return EditorSizeLabelMode.WhileDragging;
        }

        return EditorSizeLabelMode.Always;
    }

    /// <summary>
    /// Format a single linear distance in the chosen unit mode: e.g. <c>"128u"</c> or <c>"4.0m"</c>.
    /// </summary>
    public static string FormatDimension(float quakeUnits, EditorUnitMode unitMode)
    {
        if (!float.IsFinite(quakeUnits))
            return unitMode == EditorUnitMode.Metres ? "0.0m" : "0u";

        if (unitMode == EditorUnitMode.Metres)
        {
            float metres = quakeUnits / QuakeUnitsPerMetre;
            if (MathF.Abs(metres) < 0.05f)
                metres = 0f;
            return string.Create(CultureInfo.InvariantCulture, $"{metres:0.0}m");
        }

        float v = MathF.Abs(quakeUnits) < ZeroEpsilon ? 0f : quakeUnits;
        return string.Create(CultureInfo.InvariantCulture, $"{v:0.#}u");
    }

    /// <summary>
    /// Format an axis-aligned bounding box's <c>W × D × H</c> extents:
    /// e.g. <c>"128 × 64 × 192"</c> in game units, or <c>"4.0m × 2.0m × 6.0m"</c> in metres.
    /// </summary>
    public static string FormatBoundsSummary(Vector3 mins, Vector3 maxs, EditorUnitMode unitMode)
    {
        Vector3 size = Vector3.Abs(maxs - mins);
        if (unitMode == EditorUnitMode.Metres)
        {
            return $"{FormatDimension(size.X, EditorUnitMode.Metres)} \u00d7 "
                 + $"{FormatDimension(size.Y, EditorUnitMode.Metres)} \u00d7 "
                 + $"{FormatDimension(size.Z, EditorUnitMode.Metres)}";
        }

        return $"{FormatUnitNumber(size.X)} \u00d7 {FormatUnitNumber(size.Y)} \u00d7 {FormatUnitNumber(size.Z)}";
    }

    /// <summary>
    /// Format the live drag delta pill for Move, Rotate, Scale, or Face/ControlPoint drags:
    /// e.g. <c>"+32 X"</c>, <c>"+1.0m X"</c>, <c>"+45° Z"</c>, <c>"1.5×"</c>.
    /// </summary>
    public static string FormatDragDelta(
        ToolMode mode,
        Vector3 delta,
        float angleDeg,
        Vector3 scale,
        Vector3 axis,
        EditorUnitMode unitMode)
    {
        string axisTag = AxisLabel(axis);

        if (mode == ToolMode.Rotate)
        {
            float a = float.IsFinite(angleDeg) && MathF.Abs(angleDeg) >= 0.05f ? angleDeg : 0f;
            string degText = a > 0f
                ? string.Create(CultureInfo.InvariantCulture, $"+{a:0.#}\u00b0")
                : string.Create(CultureInfo.InvariantCulture, $"{a:0.#}\u00b0");
            return axisTag.Length > 0 ? $"{degText} {axisTag}" : degText;
        }

        if (mode == ToolMode.Scale)
        {
            float sx = float.IsFinite(scale.X) ? scale.X : 1f;
            float sy = float.IsFinite(scale.Y) ? scale.Y : 1f;
            float sz = float.IsFinite(scale.Z) ? scale.Z : 1f;

            bool uniform = MathF.Abs(sx - sy) < 0.005f && MathF.Abs(sy - sz) < 0.005f;
            if (uniform)
                return $"{FormatScaleNumber(sx)}\u00d7";

            if (axisTag == "X" && MathF.Abs(sy - 1f) < 0.005f && MathF.Abs(sz - 1f) < 0.005f)
                return $"{FormatScaleNumber(sx)}\u00d7 X";
            if (axisTag == "Y" && MathF.Abs(sx - 1f) < 0.005f && MathF.Abs(sz - 1f) < 0.005f)
                return $"{FormatScaleNumber(sy)}\u00d7 Y";
            if (axisTag == "Z" && MathF.Abs(sx - 1f) < 0.005f && MathF.Abs(sy - 1f) < 0.005f)
                return $"{FormatScaleNumber(sz)}\u00d7 Z";

            return $"{FormatScaleNumber(sx)}\u00d7 {FormatScaleNumber(sy)}\u00d7 {FormatScaleNumber(sz)}\u00d7";
        }

        // Single cardinal axis constraint (e.g. X/Y/Z move arrow or axis-aligned face push)
        if (axisTag == "X")
            return $"{FormatSignedDistance(delta.X, unitMode, withGameUnitSuffix: false)} X";
        if (axisTag == "Y")
            return $"{FormatSignedDistance(delta.Y, unitMode, withGameUnitSuffix: false)} Y";
        if (axisTag == "Z")
            return $"{FormatSignedDistance(delta.Z, unitMode, withGameUnitSuffix: false)} Z";

        // Sloped (non-cardinal) face push along an explicit unit normal
        float axisLenSq = axis.LengthSquared();
        if (axisLenSq > 1e-4f)
        {
            float along = Vector3.Dot(delta, Vector3.Normalize(axis));
            return FormatSignedDistance(along, unitMode, withGameUnitSuffix: true);
        }

        // Multi-axis or unconstrained move: emit only non-zero components
        bool hasX = float.IsFinite(delta.X) && MathF.Abs(delta.X) >= ZeroEpsilon;
        bool hasY = float.IsFinite(delta.Y) && MathF.Abs(delta.Y) >= ZeroEpsilon;
        bool hasZ = float.IsFinite(delta.Z) && MathF.Abs(delta.Z) >= ZeroEpsilon;

        int count = (hasX ? 1 : 0) + (hasY ? 1 : 0) + (hasZ ? 1 : 0);
        if (count == 0)
            return unitMode == EditorUnitMode.Metres ? "0.0m" : "0u";

        var sb = new StringBuilder(24);
        if (hasX)
            sb.Append(FormatSignedDistance(delta.X, unitMode, withGameUnitSuffix: false)).Append(" X");
        if (hasY)
        {
            if (sb.Length > 0) sb.Append("  ");
            sb.Append(FormatSignedDistance(delta.Y, unitMode, withGameUnitSuffix: false)).Append(" Y");
        }
        if (hasZ)
        {
            if (sb.Length > 0) sb.Append("  ");
            sb.Append(FormatSignedDistance(delta.Z, unitMode, withGameUnitSuffix: false)).Append(" Z");
        }
        return sb.ToString();
    }

    /// <summary>
    /// Format a snap-guide callout describing the geometry feature the active drag aligned to:
    /// e.g. <c>"Lines up with Brush #12 face"</c>, or empty when not snapped.
    /// </summary>
    public static string FormatSnapGuide(bool snapped, VmapSelectionKind targetKind, int brushId)
    {
        if (!snapped)
            return string.Empty;

        string feature = targetKind switch
        {
            VmapSelectionKind.Vertex => "corner",
            VmapSelectionKind.Edge => "edge",
            VmapSelectionKind.Face => "face",
            VmapSelectionKind.Brush => "brush",
            VmapSelectionKind.Patch => "curve",
            VmapSelectionKind.Entity => "entity",
            _ => "geometry",
        };

        if (brushId > 0)
        {
            return targetKind == VmapSelectionKind.Brush
                ? $"Lines up with Brush #{brushId}"
                : $"Lines up with Brush #{brushId} {feature}";
        }

        return $"Lines up with {feature}";
    }

    /// <summary>
    /// Format the live mid-drag typed numeric entry pill (e.g. <c>"= -64u X"</c>, <c>"= 45° Z"</c>, <c>"= 1.5×"</c>).
    /// </summary>
    public static string FormatTypedEntry(ToolMode mode, string rawText, Vector3 axis, EditorUnitMode unitMode)
    {
        string text = rawText ?? string.Empty;
        string axisTag = AxisLabel(axis);

        string suffix = mode switch
        {
            ToolMode.Rotate => "\u00b0",
            ToolMode.Scale => "\u00d7",
            _ => unitMode == EditorUnitMode.Metres ? "m" : "u",
        };

        return axisTag.Length > 0 && mode != ToolMode.Scale
            ? $"= {text}{suffix} {axisTag}"
            : $"= {text}{suffix}";
    }

    /// <summary>Return <c>"X"</c>, <c>"Y"</c>, or <c>"Z"</c> when <paramref name="axis"/> is cardinal; otherwise empty.</summary>
    public static string AxisLabel(Vector3 axis)
    {
        float ax = MathF.Abs(axis.X);
        float ay = MathF.Abs(axis.Y);
        float az = MathF.Abs(axis.Z);
        if (ax > AxisDominanceThreshold && ay < AxisDominanceThreshold && az < AxisDominanceThreshold)
            return "X";
        if (ay > AxisDominanceThreshold && ax < AxisDominanceThreshold && az < AxisDominanceThreshold)
            return "Y";
        if (az > AxisDominanceThreshold && ax < AxisDominanceThreshold && ay < AxisDominanceThreshold)
            return "Z";
        return string.Empty;
    }

    private static string FormatSignedDistance(float quakeUnits, EditorUnitMode unitMode, bool withGameUnitSuffix)
    {
        if (!float.IsFinite(quakeUnits))
            return unitMode == EditorUnitMode.Metres ? "0.0m" : (withGameUnitSuffix ? "0u" : "0");

        if (unitMode == EditorUnitMode.Metres)
        {
            float metres = quakeUnits / QuakeUnitsPerMetre;
            if (MathF.Abs(metres) < 0.05f)
                return "0.0m";
            return metres > 0f
                ? string.Create(CultureInfo.InvariantCulture, $"+{metres:0.0}m")
                : string.Create(CultureInfo.InvariantCulture, $"{metres:0.0}m");
        }

        float v = MathF.Abs(quakeUnits) < ZeroEpsilon ? 0f : quakeUnits;
        string suffix = withGameUnitSuffix ? "u" : string.Empty;
        if (v == 0f)
            return $"0{suffix}";
        return v > 0f
            ? string.Create(CultureInfo.InvariantCulture, $"+{v:0.#}{suffix}")
            : string.Create(CultureInfo.InvariantCulture, $"{v:0.#}{suffix}");
    }

    private static string FormatUnitNumber(float value)
    {
        if (!float.IsFinite(value) || MathF.Abs(value) < ZeroEpsilon)
            return "0";
        return string.Create(CultureInfo.InvariantCulture, $"{value:0.#}");
    }

    private static string FormatScaleNumber(float value)
    {
        if (!float.IsFinite(value))
            return "1";
        return string.Create(CultureInfo.InvariantCulture, $"{value:0.##}");
    }
}

/// <summary>
/// Mid-drag numeric entry buffer (backlog H9, overhaul plan §4 rule 5).
///
/// While dragging a move, rotate, or scale handle, typing digits (<c>'0'..'9'</c>), a decimal point (<c>'.'</c>),
/// sign toggle (<c>'-'</c>), and <see cref="Backspace"/> builds an exact numeric value committed on Enter
/// without grid or angle re-quantization.
/// </summary>
public sealed class EditorTypedDragInput
{
    /// <summary>Maximum characters accepted in the numeric buffer to prevent runaway input.</summary>
    public const int MaxLength = 16;

    private readonly StringBuilder _buffer = new(MaxLength);

    /// <summary>Current raw entry string (empty when idle).</summary>
    public string Text => _buffer.ToString();

    /// <summary>True when at least one character has been typed.</summary>
    public bool HasInput => _buffer.Length > 0;

    /// <summary>True when the buffer is empty.</summary>
    public bool IsEmpty => _buffer.Length == 0;

    /// <summary>
    /// Feed one typed character into the buffer.
    /// Accepts digits <c>'0'..'9'</c>, a single decimal point <c>'.'</c>, <c>'-'</c> to toggle the leading
    /// negative sign, and <c>'+'</c> to clear a leading negative sign. Returns true when the buffer changed.
    /// </summary>
    public bool AppendChar(char c)
    {
        if (c == '-')
        {
            if (_buffer.Length > 0 && _buffer[0] == '-')
            {
                _buffer.Remove(0, 1);
                return true;
            }

            if (_buffer.Length >= MaxLength)
                return false;

            _buffer.Insert(0, '-');
            return true;
        }

        if (c == '+')
        {
            if (_buffer.Length > 0 && _buffer[0] == '-')
            {
                _buffer.Remove(0, 1);
                return true;
            }
            return false;
        }

        if (_buffer.Length >= MaxLength)
            return false;

        if (c >= '0' && c <= '9')
        {
            _buffer.Append(c);
            return true;
        }

        if (c == '.')
        {
            for (int i = 0; i < _buffer.Length; i++)
            {
                if (_buffer[i] == '.')
                    return false;
            }
            _buffer.Append('.');
            return true;
        }

        return false;
    }

    /// <summary>Remove the last character from the buffer. Returns true when a character was removed.</summary>
    public bool Backspace()
    {
        if (_buffer.Length == 0)
            return false;

        _buffer.Length--;
        return true;
    }

    /// <summary>Reset the buffer to empty.</summary>
    public void Clear() => _buffer.Clear();

    /// <summary>
    /// Parse the current buffer as a finite floating-point number.
    /// Returns false for empty or incomplete entries such as <c>"-"</c>, <c>"."</c>, or <c>"-."</c>.
    /// </summary>
    public bool TryEvaluate(out float value)
    {
        value = 0f;
        if (_buffer.Length == 0)
            return false;

        string raw = _buffer.ToString();
        if (raw is "-" or "." or "-.")
            return false;

        if (!float.TryParse(
                raw,
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture,
                out float parsed)
            || !float.IsFinite(parsed))
        {
            return false;
        }

        // Normalize -0 to 0.
        value = parsed == 0f ? 0f : parsed;
        return true;
    }

    /// <summary>
    /// Evaluate the buffer and convert <see cref="EditorUnitMode.Metres"/> entries into Quake units for
    /// linear move/face drags (rotation degrees and scale factors remain unitless).
    /// </summary>
    public bool TryEvaluateForDrag(ToolMode mode, EditorUnitMode unitMode, out float value)
    {
        if (!TryEvaluate(out value))
            return false;

        if (unitMode == EditorUnitMode.Metres && mode is not ToolMode.Rotate and not ToolMode.Scale)
            value *= EditorDragReadoutModel.QuakeUnitsPerMetre;

        return float.IsFinite(value);
    }
}
