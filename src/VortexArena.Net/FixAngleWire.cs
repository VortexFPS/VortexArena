using System;
using System.Numerics;

namespace VortexArena.Net;

/// <summary>
/// Pure Godot-free wire codec and client-side applier for authoritative <c>FixAngle</c> view snaps
/// (F03: respawn, initial spawn, and teleporter facing for both listen hosts and pure remote clients).
/// </summary>
public static class FixAngleWire
{
    /// <summary>Wire payload size in bytes after the leading <c>NetControl.FixAngle</c> byte (pitch + yaw).</summary>
    public const int PayloadBytes = 2 * sizeof(float);

    /// <summary>Encode pitch and yaw onto the wire, sanitizing any non-finite component to 0.</summary>
    public static void Write(BitWriter w, Vector3 angles)
    {
        float pitch = float.IsFinite(angles.X) ? angles.X : 0f;
        float yaw = float.IsFinite(angles.Y) ? angles.Y : 0f;
        w.WriteFloat(pitch);
        w.WriteFloat(yaw);
    }

    /// <summary>Decode pitch and yaw from the wire; rejects truncated or non-finite payloads.</summary>
    public static bool TryRead(ref BitReader r, out Vector3 angles)
    {
        angles = default;
        if (r.Remaining != PayloadBytes)
            return false;
        float pitch = r.ReadFloat();
        float yaw = r.ReadFloat();
        if (r.BadRead || !float.IsFinite(pitch) || !float.IsFinite(yaw))
            return false;
        angles = new Vector3(pitch, yaw, 0f);
        return true;
    }

    /// <summary>
    /// Apply an authoritative server <c>FixAngle</c> snap to the client's local view angles unless an identical
    /// predicted teleporter snap was already applied within the last second.
    /// Returns <c>true</c> if <paramref name="viewAngles"/> was updated.
    /// </summary>
    public static bool ApplyAuthoritative(
        ref Vector3 viewAngles,
        Vector3 fixAngles,
        float pitchMin,
        float pitchMax,
        float nowSec,
        float lastPredictedFixTime,
        Vector3 lastPredictedFixAngles)
    {
        float clampedPitch = Math.Clamp(fixAngles.X, pitchMin, pitchMax);
        float yawDiff = MathF.Abs(WrapAngleDeg(fixAngles.Y - lastPredictedFixAngles.Y));
        bool predictedSame = float.IsFinite(lastPredictedFixTime)
            && (nowSec - lastPredictedFixTime) is >= 0f and < 1f
            && yawDiff < 2f
            && MathF.Abs(clampedPitch - lastPredictedFixAngles.X) < 2f;

        if (predictedSame)
            return false;

        viewAngles = new Vector3(clampedPitch, fixAngles.Y, 0f);
        return true;
    }

    private static float WrapAngleDeg(float deg)
    {
        deg %= 360f;
        if (deg > 180f) deg -= 360f;
        else if (deg < -180f) deg += 360f;
        return deg;
    }
}

/// <summary>
/// Pure-client inbox latching the most recent reliable <c>FixAngle</c> message received from the server
/// until consumed before the next input sample.
/// </summary>
public sealed class FixAngleInbox
{
    private Vector3? _pending;

    /// <summary>True when an unconsumed authoritative angle snap is waiting.</summary>
    public bool HasPending => _pending.HasValue;

    /// <summary>Decode and latch a <c>FixAngle</c> payload when the client session is accepted.</summary>
    public bool Receive(ref BitReader r, bool accepted)
    {
        if (!accepted || !FixAngleWire.TryRead(ref r, out Vector3 angles))
            return false;
        _pending = angles;
        return true;
    }

    /// <summary>Consume and clear the pending authoritative view snap, or null if none.</summary>
    public Vector3? Consume()
    {
        Vector3? value = _pending;
        _pending = null;
        return value;
    }

    /// <summary>Discard any pending snap (used on disconnect/reconnect/map change).</summary>
    public void Reset() => _pending = null;
}
