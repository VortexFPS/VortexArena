using System;
using System.Numerics;
using VortexArena.Common.Math;

namespace VortexArena.Common.Gameplay;

/// <summary>Classification of carried objective items that track a carrying player's rendered transform.</summary>
public enum CarriedItemKind : byte
{
    None = 0,
    CtfFlag = 1,
    KeyHuntKey = 2,
    KeepawayBall = 3,
    Nexball = 4,
    GenericAttached = 5,
}

/// <summary>
/// Pure Godot-free attachment helper for carried objective items (Key Hunt keys, CTF flags, Keepaway/TeamKeepaway
/// balls, Nexball basketball, and generic player-owned items). Anchors carried items directly onto the carrier's
/// live rendered transform (local predicted origin/angles or remote interpolated origin/angles) so carried items
/// track with zero lag or jitter in both first-person and third-person and at any <c>slowmo</c> timescale.
/// </summary>
public static class CarriedItemAttachment
{
    /// <summary>Max distance (Quake units) between a server item origin and its carrier's server origin to treat
    /// the item as actively carried/attached (guards against stale owner links on dropped/thrown items).</summary>
    public const float MaxAttachDistance = 160f;
    private const float MaxAttachDistanceSq = MaxAttachDistance * MaxAttachDistance;

    /// <summary>Maximum time delta (seconds, sim time) used to smoothly advance/rewind an orbiting item's phase
    /// from the latest snapshot timestamp to the active render clock.</summary>
    public const float MaxOrbitDeltaSeconds = 0.25f;

    /// <summary>Nexball basketball carried viewmodel offset (QC <c>g_nexball_viewmodel_offset "8 8 0"</c>).</summary>
    public static readonly Vector3 NexballCarryOffset = new(8f, 8f, 0f);

    /// <summary>Standing eye height fallback for remote/local Nexball attachment (QC <c>PL_VIEW_OFS.z</c>).</summary>
    public const float StandingEyeHeightZ = 35f;

    /// <summary>Crouched eye height fallback for remote/local Nexball attachment (QC <c>PL_CROUCH_VIEW_OFS.z</c>).</summary>
    public const float CrouchedEyeHeightZ = 20f;

    /// <summary>Classify a carried item's model path into its attachment behavior.</summary>
    public static CarriedItemKind ClassifyModel(string? modelPath)
    {
        if (string.IsNullOrEmpty(modelPath))
            return CarriedItemKind.GenericAttached;
        if (CtfFlagAttachment.IsCtfFlagModel(modelPath))
            return CarriedItemKind.CtfFlag;
        if (modelPath.Contains("keyhunt/key", StringComparison.OrdinalIgnoreCase))
            return CarriedItemKind.KeyHuntKey;
        if (modelPath.Contains("orbs/orbblue", StringComparison.OrdinalIgnoreCase))
            return CarriedItemKind.KeepawayBall;
        if (modelPath.Contains("nexball/ball", StringComparison.OrdinalIgnoreCase))
            return CarriedItemKind.Nexball;
        return CarriedItemKind.GenericAttached;
    }

    /// <summary>
    /// Compute the smooth rendered world pose of an orbiting carried item (Key Hunt key or Keepaway/TKA ball)
    /// anchored to <paramref name="carrierRenderedOrigin"/>. Preserves the exact multi-item phase offset from the
    /// server snapshot (<paramref name="itemServerOrigin"/> - <paramref name="carrierServerOrigin"/>) and smoothly
    /// rotates its horizontal orbit vector by <paramref name="orbitSpeedDegPerSec"/> over
    /// <paramref name="dtFromSnapshot"/> (clamped to ±<see cref="MaxOrbitDeltaSeconds"/>).
    /// </summary>
    public static bool TryComputeOrbitingPose(
        Vector3 itemServerOrigin,
        Vector3 carrierServerOrigin,
        Vector3 carrierRenderedOrigin,
        float orbitSpeedDegPerSec,
        float dtFromSnapshot,
        out Vector3 renderedOrigin)
    {
        Vector3 rel = itemServerOrigin - carrierServerOrigin;
        if (rel.LengthSquared() > MaxAttachDistanceSq)
        {
            renderedOrigin = default;
            return false;
        }

        float dt = System.Math.Clamp(dtFromSnapshot, -MaxOrbitDeltaSeconds, MaxOrbitDeltaSeconds);
        float rad = dt * orbitSpeedDegPerSec * QMath.Deg2Rad;
        (float sin, float cos) = MathF.SinCos(rad);
        float rx = rel.X * cos - rel.Y * sin;
        float ry = rel.X * sin + rel.Y * cos;
        renderedOrigin = carrierRenderedOrigin + new Vector3(rx, ry, rel.Z);
        return true;
    }

    /// <summary>
    /// Compute the rendered world pose of a carried item anchored to its carrier's live rendered transform.
    /// Returns false when the item should keep its snapshot pose (e.g. a vehicle-mounted flag whose cockpit pose is
    /// owned by the vehicle, or an out-of-range dropped item that still carries a previous owner id).
    /// </summary>
    public static bool TryComputeCarriedPose(
        CarriedItemKind kind,
        Vector3 itemServerOrigin,
        Vector3 carrierServerOrigin,
        Vector3 carrierRenderedOrigin,
        Vector3 carrierRenderedAngles,
        bool carrierInVehicle,
        bool carrierCrouched,
        float dtFromSnapshot,
        ref Vector3 origin,
        ref Vector3 angles)
    {
        switch (kind)
        {
            case CarriedItemKind.CtfFlag:
                if (carrierInVehicle)
                    return false;
                CtfFlagAttachment.ComputeCarriedPose(
                    carrierRenderedOrigin, carrierRenderedAngles.Y,
                    CtfFlagAttachment.DefaultCarryOffset, out origin, out angles);
                return true;

            case CarriedItemKind.KeyHuntKey:
                return TryComputeOrbitingPose(
                    itemServerOrigin, carrierServerOrigin, carrierRenderedOrigin,
                    KeyHunt.KeyOrbitSpeed, dtFromSnapshot, out origin);

            case CarriedItemKind.KeepawayBall:
                return TryComputeOrbitingPose(
                    itemServerOrigin, carrierServerOrigin, carrierRenderedOrigin,
                    BallEntity.BallOrbitSpeed, dtFromSnapshot, out origin);

            case CarriedItemKind.Nexball:
            {
                if (Vector3.DistanceSquared(itemServerOrigin, carrierServerOrigin) > MaxAttachDistanceSq)
                    return false;
                float eyeZ = carrierCrouched ? CrouchedEyeHeightZ : StandingEyeHeightZ;
                QMath.AngleVectors(carrierRenderedAngles, out Vector3 fwd, out Vector3 right, out Vector3 up);
                origin = carrierRenderedOrigin + new Vector3(0f, 0f, eyeZ)
                       + fwd * NexballCarryOffset.X
                       + right * NexballCarryOffset.Y
                       + up * NexballCarryOffset.Z;
                return true;
            }

            case CarriedItemKind.GenericAttached:
            {
                Vector3 rel = itemServerOrigin - carrierServerOrigin;
                if (rel.LengthSquared() > MaxAttachDistanceSq)
                    return false;
                origin = carrierRenderedOrigin + rel;
                return true;
            }

            default:
                return false;
        }
    }
}
