using VortexArena.Common.Math;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using Godot;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Client;

internal partial struct DebrisMotion
{
    public Transform3D Draw(float remainder, float gravity, bool sloppy, float floorZ,
        NVec3 halfSize, DebrisTrace? trace, bool flattenOnGround, float sink, out bool startSolid)
    {
        startSolid = false;
        NVec3 pos = Origin;
        NVec3 angles = Angles;
        if (!Resting && remainder > 0f)
        {
            NVec3 v = Velocity;
            v.Z -= 0.5f * gravity * remainder;
            pos += v * remainder;
            angles += AngularVelocity * remainder;
            if (!sloppy)
            {
                TraceResult hit = Sweep(pos, floorZ, halfSize, trace);
                startSolid = hit.StartSolid;
                pos = startSolid ? _lastDrawOrigin : hit.EndPos;
            }
        }
        else if (Resting && flattenOnGround)
        {
            angles.X = angles.Z = 0f;
        }

        _lastDrawOrigin = pos;
        QMath.AngleVectors(angles, out NVec3 forward, out NVec3 right, out NVec3 up);
        var basis = new Basis(Coords.ToGodot(forward), Coords.ToGodot(up), Coords.ToGodot(right));
        return new Transform3D(basis, Coords.ToGodot(pos) - new Vector3(0f, sink, 0f));
    }
}
