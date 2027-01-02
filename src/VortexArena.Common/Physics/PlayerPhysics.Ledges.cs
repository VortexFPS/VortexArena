using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Services;

namespace VortexArena.Common.Physics;

/// <summary>Owner movement state. A grab consumes the jump window, including on cancellation.</summary>
public record struct LedgeMotion
{
    public float JumpTime;
    public Vector3 Start;
    public Vector3 Inward;
    public float Rise;
    public float Progress;
    public float Idle;
    public readonly bool Climbing => Rise > 0f;
    public readonly Vector3 Top => Start + Vector3.UnitZ * Rise;
    public readonly Vector3 End => Top + Inward * 18f;

    // Ease to zero speed at the corner so the full box clears the wall before moving inward.
    public readonly Vector3 Position(float phase)
    {
        static float Ease(float t) => t * t * (3f - 2f * t);
        return phase < 0.72f
            ? Vector3.Lerp(Start, Top, Ease(phase / 0.72f))
            : Vector3.Lerp(Top, End, Ease((phase - 0.72f) / 0.28f));
    }
}

public sealed partial class PlayerPhysics
{
    private static Vector3 ClimbInput(Vector3 angles, Vector3 move, in MovementParameters mp)
    {
        var (dir, speed) = WishDir2D(angles, move);
        return dir * MathF.Min(1f, speed / MathF.Max(1f, mp.MaxSpeed));
    }

    private static bool TryGrab(Entity p, in MovementParameters mp, float step, Vector3 inward, Vector3 approach)
    {
        // Let a rising jump reach its apex instead of stealing a step it can clear unaided.
        if (mp.LedgeClimbHeight <= step || Vector3.Dot(approach, inward) < 0.45f
            || p.IsDucked || p.Velocity.Z is > 0f or < -260f
            || Vector3.Dot(p.Velocity, inward) <= 0f)
            return false;

        MoveFilter filter = PlayerClipFilter(mp.PlayerSoftCollision);
        TraceResult Sweep(Vector3 from, Vector3 to) => Api.Trace.Trace(from, p.Mins, p.Maxs, to, filter, p);
        Vector3 start = p.Origin;
        var up = Sweep(start, start + Vector3.UnitZ * (mp.LedgeClimbHeight + 0.125f));
        if (up.StartSolid || up.EndPos.Z <= start.Z + step) return false;
        var across = Sweep(up.EndPos, up.EndPos + inward * 18f);
        if (across.StartSolid || across.Fraction < 1f) return false;
        var down = Sweep(across.EndPos, start + inward * 18f);
        float rise = down.EndPos.Z - start.Z;
        if (down.StartSolid || down.Fraction >= 1f || down.Ent is not null
            || down.PlaneNormal.Z <= OnGroundNormalZ || rise <= step || rise > mp.LedgeClimbHeight + 0.04f
            || (down.DpHitQ3SurfaceFlags & Q3SurfaceFlagSlick) != 0)
            return false;

        // The grip and the landing need real support. A thin rail, a second stair
        // behind the lip or a high corner under just one side of the hull won't do.
        Vector3 side = Vector3.Cross(Vector3.UnitZ, inward);
        float edge = MathF.Abs(inward.X) * p.Maxs.X + MathF.Abs(inward.Y) * p.Maxs.Y;
        Vector3 grip = start + inward * (edge + 2f) + Vector3.UnitZ * (rise + p.Mins.Z);
        for (int i = -1; i <= 1; ++i)
        {
            Vector3 point = grip + side * (i * 7f) + inward * (i == 0 ? 9f : 0f);
            var support = Api.Trace.Trace(point + Vector3.UnitZ, Vector3.Zero, Vector3.Zero,
                point - Vector3.UnitZ * 3f, filter, p);
            if (support.StartSolid || support.Fraction == 1f || support.Ent is not null
                || support.PlaneNormal.Z <= OnGroundNormalZ) return false;
        }

        p.Ledge = new LedgeMotion { Start = start, Inward = inward, Rise = rise };
        p.Velocity = Vector3.Zero;
        return true;
    }

    private static bool AdvanceClimb(Entity p, in MovementParameters mp, Vector3 angles, Vector3 move, float dt)
    {
        LedgeMotion grip = p.Ledge;
        p.Ledge = default; // every abort resumes ordinary air movement with the external velocity intact
        float pressure = Vector3.Dot(ClimbInput(angles, move, mp), grip.Inward);
        if (pressure < -0.05f || p.IsDucked || p.Velocity != Vector3.Zero
            || mp.LedgeClimbHeight + 0.04f < grip.Rise
            || Vector3.DistanceSquared(p.Origin, grip.Position(grip.Progress)) > 0.25f)
            return false;

        if (pressure < 0.1f)
        {
            grip.Idle += dt;
            if (grip.Idle >= 0.10f) return false;
            p.Ledge = grip;
            return true;
        }

        grip.Idle = 0f;
        float duration = System.Math.Clamp(grip.Rise / 175f, 0.2f, 0.35f);
        float next = MathF.Min(1f, grip.Progress + dt * pressure / duration);
        MoveFilter filter = PlayerClipFilter(mp.PlayerSoftCollision);
        bool Clear(Vector3 from, Vector3 to)
        {
            var hit = Api.Trace.Trace(from, p.Mins, p.Maxs, to, filter, p);
            return !hit.StartSolid && hit.Fraction == 1f;
        }
        // Split even a long tick at the corner. Never cut through the lip.
        Vector3 target = grip.Position(next);
        if (grip.Progress < 0.72f && next >= 0.72f)
        {
            if (!Clear(p.Origin, grip.Top) || !Clear(grip.Top, target)) return false;
        }
        else if (!Clear(p.Origin, target)) return false;

        if (next == 1f)
        {
            var floor = Api.Trace.Trace(target, p.Mins, p.Maxs, target - Vector3.UnitZ, filter, p);
            if (floor.StartSolid || floor.Fraction == 1f || floor.Ent is not null
                || floor.PlaneNormal.Z <= OnGroundNormalZ) return false;
            p.Origin = floor.EndPos;
            p.Flags |= EntFlags.OnGround;
            p.GroundNormal = floor.PlaneNormal;
            p.GroundEntity = null;
        }
        else
        {
            p.Origin = target;
            grip.Progress = next;
            p.Ledge = grip;
        }
        return true;
    }
}
