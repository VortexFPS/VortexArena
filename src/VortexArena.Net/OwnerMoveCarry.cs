using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;

namespace VortexArena.Net;

/// <summary>
/// Per-owner physics modifiers and ground-mover carry state replicated at the END of
/// <c>ServerNet.WriteOwnerState</c> and decoded by <c>ClientNet.HandleSnapshot</c> — one <c>Write</c>/<c>Read</c>
/// pair so the server and client layouts can never drift.
///
/// <list type="bullet">
///   <item><see cref="Gravity"/> — per-player <see cref="Entity.Gravity"/> multiplier (0 = 1.0× default,
///         e.g. 0.375 inside Xoylent's <c>trigger_gravity</c> low-gravity zone).</item>
///   <item><see cref="ConveyorMoveDir"/> — active conveyor velocity (0 when not on a conveyor; 1 bool bit).</item>
///   <item><see cref="GroundBrushNetId"/> / <see cref="GroundVelocity"/> / <see cref="GroundYawSpeed"/> —
///         identifies the <see cref="Solid.Bsp"/> mover the owner is standing on (0 = world/air) and its
///         instantaneous world carry velocity (linear + rotational tangential) so client prediction rides
///         elevators/trains/bobbers/rotators in lockstep with server <c>PushMove</c> and view smoothing snaps
///         instead of lagging behind moving floors.</item>
/// </list>
/// </summary>
public struct OwnerMoveCarry : IEquatable<OwnerMoveCarry>
{
    public float Gravity;
    public Vector3 ConveyorMoveDir;
    public ushort GroundBrushNetId;
    public Vector3 GroundVelocity;
    public float GroundYawSpeed;

    public static readonly OwnerMoveCarry None = default;

    public readonly void Write(BitWriter w)
    {
        w.WriteFloat(Gravity);

        bool hasConveyor = ConveyorMoveDir != Vector3.Zero;
        w.WriteBool(hasConveyor);
        if (hasConveyor)
            w.WriteVector(ConveyorMoveDir, NetPrecision.Float);

        w.WriteUShort(GroundBrushNetId);
        if (GroundBrushNetId != 0)
        {
            bool hasVel = GroundVelocity != Vector3.Zero;
            w.WriteBool(hasVel);
            if (hasVel)
                w.WriteVector(GroundVelocity, NetPrecision.Float);

            bool hasYaw = GroundYawSpeed != 0f;
            w.WriteBool(hasYaw);
            if (hasYaw)
                w.WriteFloat(GroundYawSpeed);
        }
    }

    public static OwnerMoveCarry Read(ref BitReader r)
    {
        OwnerMoveCarry c = default;
        c.Gravity = r.ReadFloat();

        if (r.ReadBool())
            c.ConveyorMoveDir = r.ReadVector(NetPrecision.Float);

        c.GroundBrushNetId = (ushort)r.ReadUShort();
        if (c.GroundBrushNetId != 0)
        {
            if (r.ReadBool())
                c.GroundVelocity = r.ReadVector(NetPrecision.Float);
            if (r.ReadBool())
                c.GroundYawSpeed = r.ReadFloat();
        }
        return c;
    }

    public readonly bool Equals(OwnerMoveCarry other) =>
        Gravity == other.Gravity
        && ConveyorMoveDir == other.ConveyorMoveDir
        && GroundBrushNetId == other.GroundBrushNetId
        && GroundVelocity == other.GroundVelocity
        && GroundYawSpeed == other.GroundYawSpeed;

    public readonly override bool Equals(object? obj) => obj is OwnerMoveCarry other && Equals(other);

    public readonly override int GetHashCode() =>
        HashCode.Combine(Gravity, ConveyorMoveDir, GroundBrushNetId, GroundVelocity, GroundYawSpeed);

    public static bool operator ==(OwnerMoveCarry left, OwnerMoveCarry right) => left.Equals(right);
    public static bool operator !=(OwnerMoveCarry left, OwnerMoveCarry right) => !left.Equals(right);
}

/// <summary>
/// Shared client-prediction step helper for riding moving <see cref="Solid.Bsp"/> brushes
/// (<c>func_plat</c>, vertical <c>func_door</c>, <c>func_train</c>, <c>func_bobbing</c>,
/// <c>func_rotating</c>, <c>func_fourier</c>, <c>func_vectormamamam</c>).
///
/// <para>During an unacked-input replay the brush collider sits at a single fixed pose (the snapshot pose on a
/// remote client, or the live server pose shifted by <paramref name="colliderLead"/> on a listen server) while
/// the server's <c>PushMove</c> advances the brush and its rider by <c>groundVelocity * dt</c> every tick.
/// Evaluating <c>Movement.Move</c> in the brush's current frame (offsetting by
/// <c>-(state.MoverCarryOffset - colliderLead)</c>) keeps the predicted player resting cleanly on top of the
/// brush without floating off a rising platform or clipping into a descending one, then sweeps the carry
/// displacement <c>groundVelocity * dt</c> against world geometry. The moment the player jumps or walks off
/// the solid brush onto air or worldspawn, <see cref="PredictedState.OnGroundMover"/> clears and normal
/// movement resumes from the true world position.</para>
/// </summary>
public static class MoverPredictionCarry
{
    public static void Step(
        Entity carrier,
        ref PredictedState state,
        in MovementInput input,
        in OwnerMoveCarry carry,
        Vector3 colliderLead,
        WarpzoneManager? warpzones)
    {
        carrier.Ledge = state.Ledge;
        carrier.Gravity = carry.Gravity;
        carrier.ConveyorMoveDir = carry.ConveyorMoveDir;

        bool ridingMover = state.OnGroundMover
            && carry.GroundBrushNetId != 0
            && carry.GroundVelocity != Vector3.Zero;

        if (!ridingMover)
        {
            carrier.Origin = state.Origin;
            carrier.Velocity = state.Velocity;
            SetOnGround(carrier, state.OnGround);
            carrier.WarpFrame = state.WarpFrame;
            carrier.Angles = input.ViewAngles;

            Movement.Move(carrier, input, warpzones);

            state.Ledge = carrier.Ledge;
            state.WarpFrame = carrier.WarpFrame;
            state.Origin = carrier.Origin;
            state.Velocity = carrier.Velocity;
            state.OnGround = carrier.OnGround;
            state.OnGroundMover = false;
            state.MoverCarryOffset = Vector3.Zero;
            return;
        }

        // Evaluate Movement.Move in the brush collider's current frame so the hull stays cleanly seated on
        // the moving brush across multi-tick replays (both rising and descending, remote and listen server).
        Vector3 frameShift = state.MoverCarryOffset - colliderLead;
        carrier.Origin = state.Origin - frameShift;
        carrier.Velocity = state.Velocity;
        SetOnGround(carrier, state.OnGround);
        carrier.WarpFrame = state.WarpFrame;
        carrier.Angles = input.ViewAngles;

        Movement.Move(carrier, input, warpzones);

        Vector3 movedWorldOrigin = carrier.Origin + frameShift;
        bool stillOnBrush = carrier.OnGround && carrier.GroundEntity is { Solid: Solid.Bsp };

        if (stillOnBrush)
        {
            Vector3 carryStep = carry.GroundVelocity * input.FrameTime;
            Vector3 carriedOrigin = movedWorldOrigin + carryStep;
            if (Api.Services is not null && carryStep != Vector3.Zero)
            {
                // World-only sweep prevents a rising elevator from carrying the predicted head through a
                // ceiling while letting a descending elevator carry smoothly without hitting its own static copy.
                TraceResult tr = Api.Trace.Trace(
                    movedWorldOrigin, carrier.Mins, carrier.Maxs, carriedOrigin, MoveFilter.WorldOnly, carrier);
                if (!tr.StartSolid)
                    carriedOrigin = tr.EndPos;
            }
            Vector3 actualCarry = carriedOrigin - movedWorldOrigin;
            carrier.Origin = carriedOrigin;
            state.Origin = carriedOrigin;
            state.MoverCarryOffset += actualCarry;
            state.OnGroundMover = true;
        }
        else
        {
            carrier.Origin = movedWorldOrigin;
            state.Origin = movedWorldOrigin;
            state.MoverCarryOffset = Vector3.Zero;
            state.OnGroundMover = false;
        }

        state.Ledge = carrier.Ledge;
        state.WarpFrame = carrier.WarpFrame;
        state.Velocity = carrier.Velocity;
        state.OnGround = carrier.OnGround;
    }

    private static void SetOnGround(Entity e, bool onGround)
    {
        if (onGround) e.Flags |= EntFlags.OnGround;
        else e.Flags &= ~EntFlags.OnGround;
    }
}
