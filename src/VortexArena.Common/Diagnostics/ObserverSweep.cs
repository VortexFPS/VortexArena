using System;
using System.Numerics;

namespace VortexArena.Common.Diagnostics;

/// <summary>Small repeatable observer orbit in map coordinates. Positive pitch looks down.</summary>
public static class ObserverSweep
{
    public static (Vector3 Eye, Vector3 Angles) At(Vector3 eye, Vector3 angles, ulong frame, int period)
    {
        if (period < 1) throw new ArgumentOutOfRangeException(nameof(period));
        float phase = (frame % (ulong)period) * MathF.Tau / period;
        float yaw = angles.Y * (MathF.PI / 180);
        Vector3 forward = new(MathF.Cos(yaw), MathF.Sin(yaw), 0);
        Vector3 right = new(forward.Y, -forward.X, 0);
        float turn = MathF.Sin(phase), rise = MathF.Sin(phase * 2);
        return (eye + right * (30 * turn) + forward * (22 * (1 - MathF.Cos(phase))) + Vector3.UnitZ * (6 * rise),
            angles - new Vector3(6.3f * rise, 18.9f * turn, 0));
    }
}
