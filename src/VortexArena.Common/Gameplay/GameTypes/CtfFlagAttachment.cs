using System;
using System.Numerics;
using VortexArena.Common.Math;

namespace VortexArena.Common.Gameplay;

/// <summary>
/// Pure Godot-free CTF flag carry-pose and glow-trail helper shared by the server (<see cref="Ctf"/>) and
/// client (<c>ClientEntityView</c> / <c>ClientWorld</c>). Keeps carried flag attachment math identical on
/// server authority and local client prediction (eliminating 3rd-person/reflection lag and jitter).
/// </summary>
public static class CtfFlagAttachment
{
    /// <summary>Default on-foot carried flag offset relative to the carrier (QC <c>FLAG_CARRY_OFFSET</c>).</summary>
    public static readonly Vector3 DefaultCarryOffset = new(-16f, 0f, 8f);

    /// <summary>Minimum squared movement distance (Quake units²) required to emit a glow trail segment.</summary>
    public const float MinMoveDistanceSq = 0.25f;

    /// <summary>Maximum squared movement distance (Quake units²) before treating the jump as a teleport/return.</summary>
    public const float MaxTrailJumpDistanceSq = 256f * 256f;

    /// <summary>
    /// Compute the world-space origin and angles of a flag attached to a carrier (or vehicle) at
    /// <paramref name="carrierOrigin"/> facing <paramref name="carrierYawDeg"/>.
    /// </summary>
    public static void ComputeCarriedPose(
        Vector3 carrierOrigin,
        float carrierYawDeg,
        Vector3 carryOffset,
        out Vector3 flagOrigin,
        out Vector3 flagAngles)
    {
        QMath.AngleVectors(new Vector3(0f, carrierYawDeg, 0f), out Vector3 fwd, out Vector3 right, out Vector3 up);
        flagOrigin = carrierOrigin + fwd * carryOffset.X + right * carryOffset.Y + up * carryOffset.Z;
        flagAngles = new Vector3(0f, carrierYawDeg, 0f);
    }

    /// <summary>True if <paramref name="modelPath"/> refers to a CTF flag model.</summary>
    public static bool IsCtfFlagModel(string? modelPath)
        => !string.IsNullOrEmpty(modelPath)
           && modelPath.Contains("ctf/flag", StringComparison.OrdinalIgnoreCase);

    /// <summary>Resolve the Xonotic <c>effectinfo.txt</c> team-colored glow trail effect for a CTF flag.</summary>
    public static string TrailEffectName(int team) => team switch
    {
        Teams.Red    => "red_pass",
        Teams.Blue   => "blue_pass",
        Teams.Yellow => "yellow_pass",
        Teams.Pink   => "pink_pass",
        _            => "neutral_pass",
    };

    /// <summary>
    /// Return true when a flag should emit a continuous moving-flag glow trail segment from
    /// <paramref name="prevOrigin"/> to <paramref name="currentOrigin"/> (honoring <c>g_ctf_flag_glowtrails</c>,
    /// skipping stationary flags at base and skipping full-map return teleports).
    /// </summary>
    public static bool ShouldEmitGlowTrail(
        bool glowTrailsEnabled,
        Vector3 prevOrigin,
        Vector3 currentOrigin,
        bool hasPrevious)
    {
        if (!glowTrailsEnabled || !hasPrevious)
            return false;
        float distSq = Vector3.DistanceSquared(prevOrigin, currentOrigin);
        return distSq > MinMoveDistanceSq && distSq < MaxTrailJumpDistanceSq;
    }
}
