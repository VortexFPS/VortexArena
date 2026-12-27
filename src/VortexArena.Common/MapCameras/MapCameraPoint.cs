using System;
using System.Collections.Generic;
using System.Numerics;

namespace VortexArena.Common.MapCameras;

/// <summary>
/// One fixed place to look at a map from: behind the join menu, between spectated players, and for the picture on
/// the loading screen. Positions and angles are Quake's (Z up; angles are pitch, yaw, roll; positive pitch looks down).
/// </summary>
public sealed record MapCameraPoint
{
    /// <summary>The field of view used when a camera names none. Like the <c>fov</c> cvar it is the horizontal
    /// angle of a 4:3 picture; a wider picture shows more at the sides.</summary>
    public const float DefaultFov = 90f;

    /// <summary>Unique in its map; lower case letters, digits and dashes.</summary>
    public required string Id { get; init; }

    public string Label { get; init; } = "";

    /// <summary>The eye itself, not the feet of somebody standing there.</summary>
    public Vector3 Origin { get; init; }

    public Vector3 Angles { get; init; }

    public float? Fov { get; init; }

    /// <summary>How much tends to happen in this view; 1 is ordinary. Decides between views when nobody is in any.</summary>
    public float ActionWeight { get; init; } = 1f;

    /// <summary>The view the 1080p preview picture is taken from. One per map.</summary>
    public bool IsHeroPreview { get; init; }

    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();

    public float EffectiveFov => Fov is { } fov && fov is >= 10f and <= 150f ? fov : DefaultFov;

    /// <summary>True when every number can be used: finite, and not upside down.</summary>
    public bool IsValid => Id.Length > 0 && Finite(Origin) && Finite(Angles)
        && MathF.Abs(Angles.X) <= 90f && MathF.Abs(Angles.Z) < 90f && float.IsFinite(ActionWeight) && ActionWeight >= 0f;

    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    /// <summary>The half widths of the picture at distance 1: x sideways, y upward.</summary>
    public Vector2 HalfExtents(float aspect)
    {
        float y = MathF.Tan(EffectiveFov * (MathF.PI / 360f)) * 0.75f;
        return new Vector2(y * aspect, y);
    }
}
