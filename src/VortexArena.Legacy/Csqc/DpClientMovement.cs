// Port of Base/darkplaces/cl_input.c CL_UpdateMoveVars, CL_ClientMovement_Replay,
// CL_ClientMovement_PlayerMove_Frame, CL_ClientMovement_PlayerMove, CL_ClientMovement_UpdateStatus,
// CL_ClientMovement_Unstick, CL_ClientMovement_Move, CL_ClientMovement_Physics_Swim,
// CL_ClientMovement_Physics_Walk, CL_ClientMovement_Physics_CheckJump,
// CL_ClientMovement_Physics_PM_Accelerate, CL_ClientMovement_Physics_PM_AirAccelerate and
// CL_ClientMovement_Physics_CPM_PM_Aircontrol.
using System.Numerics;
using VortexArena.Legacy.Protocol;
using VortexArena.QuakeC;

namespace VortexArena.Legacy.Csqc;

/// <summary>
/// Server movement physics constants (<c>cl.moveflags</c> and <c>cl.movevars_*</c>), populated from
/// <c>STAT_MOVEVARS_*</c> when published by the server or from <c>cl_movement_*</c>/<c>sv_gravity</c>
/// cvars on servers that do not send those stats (such as plain Quake 1 servers).
/// </summary>
public struct DpMoveVars
{
    public const uint MoveFlagValid = 0x80000000u;
    public const uint MoveFlagQ2AirAccelerate = 0x00000001u;
    public const uint MoveFlagNoGravityOnGround = 0x00000002u;
    public const uint MoveFlagGravityUnaffectedByTicRate = 0x00000004u;

    public uint MoveFlags;
    public float TicRate;
    public float TimeScale;
    public float Gravity;
    public float StopSpeed;
    public float MaxSpeed;
    public float SpectatorMaxSpeed;
    public float Accelerate;
    public float AirAccelerate;
    public float WaterAccelerate;
    public float EntGravity;
    public float JumpVelocity;
    public float EdgeFriction;
    public float MaxAirSpeed;
    public float StepHeight;
    public float AirAccelQw;
    public float AirAccelQwStretchFactor;
    public float AirAccelSidewaysFriction;
    public float Friction;
    public float WallFriction;
    public float WaterFriction;
    public float AirStopAccelerate;
    public float AirStrafeAccelerate;
    public float MaxAirStrafeSpeed;
    public float AirStrafeAccelQw;
    public float AirControl;
    public float AirControlPower;
    public float AirControlPenalty;
    public float WarsowBunnyAirForwardAccel;
    public float WarsowBunnyAccel;
    public float WarsowBunnyTopSpeed;
    public float WarsowBunnyTurnAccel;
    public float WarsowBunnyBackToSideRatio;
    public float AirSpeedLimitNonQw;

    public static DpMoveVars Default => new()
    {
        TimeScale = 1f,
        Gravity = 800f,
        StopSpeed = 100f,
        MaxSpeed = 320f,
        SpectatorMaxSpeed = 320f,
        Accelerate = 10f,
        AirAccelerate = 10f,
        WaterAccelerate = 10f,
        EntGravity = 1f,
        JumpVelocity = 270f,
        EdgeFriction = 1f,
        MaxAirSpeed = 30f,
        StepHeight = 18f,
        AirAccelQw = 1f,
        Friction = 4f,
        WallFriction = 1f,
        WaterFriction = 4f,
        AirControlPower = 2f,
    };
}

/// <summary>
/// DarkPlaces engine-side client movement prediction (<c>CL_ClientMovement_Replay</c>).
///
/// Used automatically when playing on legacy servers without a CSQC player predictor (such as plain
/// Quake 1 / DarkPlaces servers without <c>csprogs.dat</c>, or before CSQC spawns <c>csqcplayer</c>).
/// Xonotic's CSQC sets <c>cl_movement_replay 0</c> once <c>csqcplayer</c> is active and runs its own
/// QuakeC prediction; when <c>cl_movement_replay</c> is 0, or while spectating/demo-playing/dead, this
/// class stays inert and leaves <see cref="CsqcClientState.Velocity"/> at the server's velocity.
/// </summary>
public sealed class DpClientMovement
{
    // qstats.h STAT_MOVEVARS_*
    private const int StatMoveVarsAirAccelQwStretchFactor = 220;
    private const int StatMoveVarsAirControlPenalty = 221;
    private const int StatMoveVarsAirSpeedLimitNonQw = 222;
    private const int StatMoveVarsAirStrafeAccelQw = 223;
    private const int StatMoveVarsAirControlPower = 224;
    private const int StatMoveFlags = 225;
    private const int StatMoveVarsWarsowBunnyAirForwardAccel = 226;
    private const int StatMoveVarsWarsowBunnyAccel = 227;
    private const int StatMoveVarsWarsowBunnyTopSpeed = 228;
    private const int StatMoveVarsWarsowBunnyTurnAccel = 229;
    private const int StatMoveVarsWarsowBunnyBackToSideRatio = 230;
    private const int StatMoveVarsAirStopAccelerate = 231;
    private const int StatMoveVarsAirStrafeAccelerate = 232;
    private const int StatMoveVarsMaxAirStrafeSpeed = 233;
    private const int StatMoveVarsAirControl = 234;
    private const int StatMoveVarsWallFriction = 237;
    private const int StatMoveVarsFriction = 238;
    private const int StatMoveVarsWaterFriction = 239;
    private const int StatMoveVarsTicRate = 240;
    private const int StatMoveVarsTimeScale = 241;
    private const int StatMoveVarsGravity = 242;
    private const int StatMoveVarsStopSpeed = 243;
    private const int StatMoveVarsMaxSpeed = 244;
    private const int StatMoveVarsSpectatorMaxSpeed = 245;
    private const int StatMoveVarsAccelerate = 246;
    private const int StatMoveVarsAirAccelerate = 247;
    private const int StatMoveVarsWaterAccelerate = 248;
    private const int StatMoveVarsEntGravity = 249;
    private const int StatMoveVarsJumpVelocity = 250;
    private const int StatMoveVarsEdgeFriction = 251;
    private const int StatMoveVarsMaxAirSpeed = 252;
    private const int StatMoveVarsStepHeight = 253;
    private const int StatMoveVarsAirAccelQw = 254;
    private const int StatMoveVarsAirAccelSidewaysFriction = 255;

    private const int MoveNormal = 0;
    private const int WaterLevelNone = 0, WaterLevelWetFeet = 1, WaterLevelSwimming = 2, WaterLevelSubmerged = 3;
    private const int ContentsSolid = 0x1, ContentsWater = 0x2, ContentsSlime = 0x4, ContentsLava = 0x8,
        ContentsBody = 0x20, ContentsPlayerClip = 0x100;
    private const int ContentsLiquidsMask = ContentsWater | ContentsSlime | ContentsLava;
    private const int MaskUnstick = ContentsSolid | ContentsPlayerClip;
    private const int MaskMove = ContentsSolid | ContentsBody | ContentsPlayerClip;

    private static readonly QcVector[] UnstickOffsets =
    {
        new( 0.000f,  0.000f,  0.000f),
        new( 0.000f,  0.000f,  0.125f), new( 0.000f,  0.000f, -0.125f),
        new(-0.125f,  0.000f,  0.000f), new( 0.125f,  0.000f,  0.000f),
        new( 0.000f, -0.125f,  0.000f), new( 0.000f,  0.125f,  0.000f),
        new(-0.125f, -0.125f,  0.000f), new( 0.125f, -0.125f,  0.000f),
        new(-0.125f,  0.125f,  0.000f), new( 0.125f,  0.125f,  0.000f),
        new(-0.125f,  0.000f,  0.125f), new( 0.125f,  0.000f,  0.125f),
        new( 0.000f, -0.125f,  0.125f), new( 0.000f,  0.125f,  0.125f),
        new(-0.125f, -0.125f,  0.125f), new( 0.125f, -0.125f,  0.125f),
        new(-0.125f,  0.125f,  0.125f), new( 0.125f,  0.125f,  0.125f),
        new(-0.125f,  0.000f, -0.125f), new( 0.125f,  0.000f, -0.125f),
        new( 0.000f, -0.125f, -0.125f), new( 0.000f,  0.125f, -0.125f),
        new(-0.125f, -0.125f, -0.125f), new( 0.125f, -0.125f, -0.125f),
        new(-0.125f,  0.125f, -0.125f), new( 0.125f,  0.125f, -0.125f),
    };

    private struct MoveState
    {
        public QcVector Origin;
        public QcVector Velocity;
        public QcVector Mins;
        public QcVector Maxs;
        public CsqcUserCommand Cmd;
        public bool OnGround;
        public bool Crouched;
        public int WaterLevel;
        public int WaterType;
        public float WaterJumpTime;
    }

    public DpMoveVars MoveVars = DpMoveVars.Default;

    /// <summary>
    /// CL_UpdateMoveVars (cl_input.c:1525-1600): refreshes <see cref="MoveVars"/> from server stats when
    /// <c>STAT_MOVEVARS_TICRATE</c> is non-zero, otherwise from the <c>cl_movement_*</c> and
    /// <c>sv_gravity</c>/<c>host_timescale</c> cvars.
    /// </summary>
    public void UpdateMoveVars(CsqcClientState state, LegacyQcHost? services)
    {
        int[] stats = state.Stats;
        DpMoveVars mv = DpMoveVars.Default;
        if (stats[StatMoveVarsTicRate] != 0)
        {
            mv.MoveFlags = unchecked((uint)stats[StatMoveFlags]);
            mv.TicRate = StatF(stats, StatMoveVarsTicRate);
            mv.TimeScale = StatF(stats, StatMoveVarsTimeScale);
            mv.Gravity = StatF(stats, StatMoveVarsGravity);
            mv.StopSpeed = StatF(stats, StatMoveVarsStopSpeed);
            mv.MaxSpeed = StatF(stats, StatMoveVarsMaxSpeed);
            mv.SpectatorMaxSpeed = StatF(stats, StatMoveVarsSpectatorMaxSpeed);
            mv.Accelerate = StatF(stats, StatMoveVarsAccelerate);
            mv.AirAccelerate = StatF(stats, StatMoveVarsAirAccelerate);
            mv.WaterAccelerate = StatF(stats, StatMoveVarsWaterAccelerate);
            mv.EntGravity = StatF(stats, StatMoveVarsEntGravity);
            mv.JumpVelocity = StatF(stats, StatMoveVarsJumpVelocity);
            mv.EdgeFriction = StatF(stats, StatMoveVarsEdgeFriction);
            mv.MaxAirSpeed = StatF(stats, StatMoveVarsMaxAirSpeed);
            mv.StepHeight = StatF(stats, StatMoveVarsStepHeight);
            mv.AirAccelQw = StatF(stats, StatMoveVarsAirAccelQw);
            mv.AirAccelQwStretchFactor = StatF(stats, StatMoveVarsAirAccelQwStretchFactor);
            mv.AirAccelSidewaysFriction = StatF(stats, StatMoveVarsAirAccelSidewaysFriction);
            mv.Friction = StatF(stats, StatMoveVarsFriction);
            mv.WallFriction = StatF(stats, StatMoveVarsWallFriction);
            mv.WaterFriction = StatF(stats, StatMoveVarsWaterFriction);
            mv.AirStopAccelerate = StatF(stats, StatMoveVarsAirStopAccelerate);
            mv.AirStrafeAccelerate = StatF(stats, StatMoveVarsAirStrafeAccelerate);
            mv.MaxAirStrafeSpeed = StatF(stats, StatMoveVarsMaxAirStrafeSpeed);
            mv.AirStrafeAccelQw = StatF(stats, StatMoveVarsAirStrafeAccelQw);
            mv.AirControl = StatF(stats, StatMoveVarsAirControl);
            mv.AirControlPower = StatF(stats, StatMoveVarsAirControlPower);
            mv.AirControlPenalty = StatF(stats, StatMoveVarsAirControlPenalty);
            mv.WarsowBunnyAirForwardAccel = StatF(stats, StatMoveVarsWarsowBunnyAirForwardAccel);
            mv.WarsowBunnyAccel = StatF(stats, StatMoveVarsWarsowBunnyAccel);
            mv.WarsowBunnyTopSpeed = StatF(stats, StatMoveVarsWarsowBunnyTopSpeed);
            mv.WarsowBunnyTurnAccel = StatF(stats, StatMoveVarsWarsowBunnyTurnAccel);
            mv.WarsowBunnyBackToSideRatio = StatF(stats, StatMoveVarsWarsowBunnyBackToSideRatio);
            mv.AirSpeedLimitNonQw = StatF(stats, StatMoveVarsAirSpeedLimitNonQw);
        }
        else
        {
            mv.MoveFlags = 0;
            mv.TicRate = 0;
            float hostTimeScale = Cvar(services, "host_timescale", 1f);
            mv.TimeScale = state.IsDemo || hostTimeScale <= 0f ? 1f : hostTimeScale;
            mv.Gravity = Cvar(services, "sv_gravity", 800f);
            mv.StopSpeed = Cvar(services, "cl_movement_stopspeed", 100f);
            mv.MaxSpeed = Cvar(services, "cl_movement_maxspeed", 320f);
            mv.SpectatorMaxSpeed = mv.MaxSpeed;
            mv.Accelerate = Cvar(services, "cl_movement_accelerate", 10f);
            float airAccel = Cvar(services, "cl_movement_airaccelerate", -1f);
            mv.AirAccelerate = airAccel < 0f ? mv.Accelerate : airAccel;
            float waterAccel = Cvar(services, "cl_movement_wateraccelerate", -1f);
            mv.WaterAccelerate = waterAccel < 0f ? mv.Accelerate : waterAccel;
            mv.Friction = Cvar(services, "cl_movement_friction", 4f);
            mv.WallFriction = Cvar(services, "cl_movement_wallfriction", 1f);
            float waterFric = Cvar(services, "cl_movement_waterfriction", -1f);
            mv.WaterFriction = waterFric < 0f ? mv.Friction : waterFric;
            mv.EntGravity = 1f;
            mv.JumpVelocity = Cvar(services, "cl_movement_jumpvelocity", 270f);
            mv.EdgeFriction = Cvar(services, "cl_movement_edgefriction", 1f);
            mv.MaxAirSpeed = Cvar(services, "cl_movement_maxairspeed", 30f);
            mv.StepHeight = Cvar(services, "cl_movement_stepheight", 18f);
            mv.AirAccelQw = Cvar(services, "cl_movement_airaccel_qw", 1f);
            mv.AirAccelSidewaysFriction = Cvar(services, "cl_movement_airaccel_sideways_friction", 0f);
        }

        if (!(mv.AirControlPower > 0f)) mv.AirControlPower = 2f;
        if (!float.IsFinite(mv.TicRate) || mv.TicRate < 0f) mv.TicRate = 0f;
        if (!float.IsFinite(mv.TimeScale) || mv.TimeScale <= 0f) mv.TimeScale = 1f;
        MoveVars = mv;

        static float StatF(int[] stats, int index)
        {
            float v = BitConverter.Int32BitsToSingle(stats[index]);
            return float.IsFinite(v) ? v : 0f;
        }

        static float Cvar(LegacyQcHost? host, string name, float fallback) =>
            host is not null && host.TryCvarFloat(name, out float v) && float.IsFinite(v) ? v : fallback;
    }

    /// <summary>
    /// CL_ClientMovement_Replay (cl_input.c:1615-1697): replays unacknowledged user commands on top of
    /// the server's latest state for <see cref="CsqcClientState.PlayerEntity"/> when engine-side
    /// movement prediction is enabled and applicable.
    /// </summary>
    public void Replay(CsqcClientState state, ILegacyWorld? world)
    {
        state.Velocity = state.MVelocity0;

        if (!state.MovementReplayEnabled)
        {
            state.MovementPredicted = false;
            return;
        }

        if (state.MovementPredicted && !state.MovementReplay)
            return;

        if (world is null || state.NetworkEntities is not { } entities || state.PlayerEntity <= 0 || state.PlayerEntity >= entities.Count)
        {
            state.MovementPredicted = false;
            return;
        }

        ref readonly EntityState player = ref entities.Current(state.PlayerEntity);
        MoveState s = default;
        s.Origin = new QcVector(player.Origin.X, player.Origin.Y, player.Origin.Z);
        s.Velocity = state.MVelocity0;
        s.Crouched = true; // will be updated on first move

        double totalMoveMsec = 0;
        CsqcUserCommand[] cmds = state.MoveCommands;
        uint ackSeq = state.ServerMoveSequence;
        for (int i = 0; i < cmds.Length; i++)
            if (cmds[i].Sequence > ackSeq)
                totalMoveMsec += Math.Max(0.0, cmds[i].FrameTime) * 1000.0;

        bool predicted = totalMoveMsec >= state.MovementMinPing
            && ackSeq != 0
            && state.MovementEnabled
            && !state.IsDemo
            && state.Signon == DpProtocol.Signons
            && state.Stats[CsqcClientState.StatHealth] > 0
            && state.Intermission == 0;
        state.MovementPredicted = predicted;

        if (predicted)
        {
            int count = 0;
            while (count < cmds.Length && cmds[count].Sequence > ackSeq)
                count++;
            // Walk unacknowledged commands in oldest-to-newest order.
            for (int i = count - 1; i >= 0; i--)
            {
                s.Cmd = cmds[i];
                if (i < cmds.Length - 1)
                    s.Cmd.CanJump = cmds[i + 1].CanJump;

                PlayerMoveFrame(ref s, state, world);
                cmds[i].CanJump = s.Cmd.CanJump;
            }
            UpdateStatus(ref s, state, world);
        }
        else
        {
            s.Cmd = cmds[0];
        }

        if (!state.IsDemo)
        {
            state.MovementReplay = false;
            state.MovementOrigin = s.Origin;
            state.Velocity = s.Velocity;
        }

        if (predicted)
            state.OnGround = s.OnGround;
        else if (s.OnGround)
            state.OnGround = true;
    }

    private void PlayerMoveFrame(ref MoveState s, CsqcClientState state, ILegacyWorld world)
    {
        if (s.Cmd.FrameTime > 0.0005f)
        {
            if (s.Cmd.FrameTime > 0.05f)
            {
                s.Cmd.FrameTime *= 0.5f;
                PlayerMove(ref s, state, world);
            }
            PlayerMove(ref s, state, world);
        }
        else if ((s.Cmd.Buttons & 2) == 0)
        {
            s.Cmd.CanJump = true;
        }
    }

    private void PlayerMove(ref MoveState s, CsqcClientState state, ILegacyWorld world)
    {
        if ((s.Cmd.Buttons & 2) == 0)
            s.Cmd.CanJump = true;
        s.WaterJumpTime -= s.Cmd.FrameTime;
        UpdateStatus(ref s, state, world);
        if (s.WaterLevel >= WaterLevelSwimming)
            PhysicsSwim(ref s, state, world);
        else
            PhysicsWalk(ref s, state, world);
    }

    private static bool Unstick(ref MoveState s, CsqcClientState state, ILegacyWorld world)
    {
        for (int i = 0; i < UnstickOffsets.Length; i++)
        {
            QcVector o = UnstickOffsets[i];
            QcVector candidate = new(s.Origin.X + o.X, s.Origin.Y + o.Y, s.Origin.Z + o.Z);
            if (!world.Trace(candidate, state.PlayerCrouchMins, state.PlayerCrouchMaxs, candidate, MoveNormal, 0, MaskUnstick, isLine: false).StartSolid)
            {
                s.Origin = candidate;
                return true;
            }
        }
        return false;
    }

    private static void UpdateStatus(ref MoveState s, CsqcClientState state, ILegacyWorld world)
    {
        Unstick(ref s, state, world);

        if (s.Cmd.Crouch)
        {
            s.Crouched = true;
        }
        else if (s.Crouched)
        {
            LegacyTrace standTrace = world.Trace(s.Origin, state.PlayerStandMins, state.PlayerStandMaxs, s.Origin, MoveNormal, 0, MaskMove, isLine: false);
            if (!standTrace.StartSolid)
                s.Crouched = false;
        }

        if (s.Crouched)
        {
            s.Mins = state.PlayerCrouchMins;
            s.Maxs = state.PlayerCrouchMaxs;
        }
        else
        {
            s.Mins = state.PlayerStandMins;
            s.Maxs = state.PlayerStandMaxs;
        }

        QcVector o1 = new(s.Origin.X, s.Origin.Y, s.Origin.Z + 1f);
        QcVector o2 = new(s.Origin.X, s.Origin.Y, s.Origin.Z - 1f);
        LegacyTrace groundTrace = world.Trace(o1, s.Mins, s.Maxs, o2, MoveNormal, 0, MaskMove, isLine: false);
        if (groundTrace.Fraction < 1f && groundTrace.PlaneNormal.Z > 0.7f)
        {
            s.OnGround = true;
            float f = Dot(s.Velocity, groundTrace.PlaneNormal);
            if (f < 0f)
                s.Velocity = Ma(s.Velocity, -f, groundTrace.PlaneNormal);
        }
        else
        {
            s.OnGround = false;
        }

        // Water type / water level
        QcVector wp = new(s.Origin.X, s.Origin.Y, s.Origin.Z + s.Mins.Z + 1f);
        s.WaterLevel = WaterLevelNone;
        s.WaterType = world.PointSuperContents(wp) & ContentsLiquidsMask;
        if (s.WaterType != 0)
        {
            s.WaterLevel = WaterLevelWetFeet;
            wp.Z = s.Origin.Z + (s.Mins.Z + s.Maxs.Z) * 0.5f;
            if ((world.PointSuperContents(wp) & ContentsLiquidsMask) != 0)
            {
                s.WaterLevel = WaterLevelSwimming;
                wp.Z = s.Origin.Z + 22f;
                if ((world.PointSuperContents(wp) & ContentsLiquidsMask) != 0)
                    s.WaterLevel = WaterLevelSubmerged;
            }
        }

        if (s.OnGround || s.Velocity.Z <= 0f || s.WaterJumpTime <= 0f)
            s.WaterJumpTime = 0f;
    }

    private void Move(ref MoveState s, CsqcClientState state, ILegacyWorld world)
    {
        UpdateStatus(ref s, state, world);
        QcVector primalVelocity = s.Velocity;
        double remaining = s.Cmd.FrameTime;
        for (int bump = 0; bump < 8 && LengthSq(s.Velocity) > 0f; bump++)
        {
            QcVector newOrigin = Ma(s.Origin, (float)remaining, s.Velocity);
            LegacyTrace trace = world.Trace(s.Origin, s.Mins, s.Maxs, newOrigin, MoveNormal, 0, MaskMove, isLine: false);
            if (trace.Fraction < 1f && trace.PlaneNormal.Z == 0f)
            {
                // Possible step: lift by stepheight, sweep forward, drop back down.
                QcVector highStart = new(s.Origin.X, s.Origin.Y, s.Origin.Z + MoveVars.StepHeight);
                QcVector highEnd = new(newOrigin.X, newOrigin.Y, s.Origin.Z + MoveVars.StepHeight);
                LegacyTrace trace2 = world.Trace(highStart, s.Mins, s.Maxs, highEnd, MoveNormal, 0, MaskMove, isLine: false);
                if (!trace2.StartSolid)
                {
                    QcVector dropEnd = new(trace2.EndPos.X, trace2.EndPos.Y, s.Origin.Z);
                    LegacyTrace trace3 = world.Trace(trace2.EndPos, s.Mins, s.Maxs, dropEnd, MoveNormal, 0, MaskMove, isLine: false);
                    if (MathF.Abs(trace3.EndPos.X - trace.EndPos.X) >= 0.03125f
                        || MathF.Abs(trace3.EndPos.Y - trace.EndPos.Y) >= 0.03125f)
                    {
                        trace = trace2;
                        trace.EndPos = trace3.EndPos;
                    }
                }
            }

            if (trace.Fraction >= 0.001f)
                s.Origin = trace.EndPos;
            if (trace.Fraction >= 1f)
                break;

            if (trace.PlaneNormal.Z > 0.7f)
                s.OnGround = true;

            remaining -= remaining * trace.Fraction;
            float into = Dot(s.Velocity, trace.PlaneNormal);
            s.Velocity = Ma(s.Velocity, -into, trace.PlaneNormal);
        }

        if (s.WaterJumpTime > 0f)
            s.Velocity = primalVelocity;
    }

    private void PhysicsSwim(ref MoveState s, CsqcClientState state, ILegacyWorld world)
    {
        bool jump = (s.Cmd.Buttons & 2) != 0;
        if (jump && s.WaterLevel == WaterLevelSwimming && s.Velocity.Z >= -180f)
        {
            QcCoreBuiltins.AngleVectors(new QcVector(0f, s.Cmd.ViewAngles.Y, 0f), out QcVector fwd, out _, out _);
            QcVector spot = new(s.Origin.X + 24f * fwd.X, s.Origin.Y + 24f * fwd.Y, s.Origin.Z + 24f * fwd.Z + 8f);
            if ((world.PointSuperContents(spot) & ContentsSolid) != 0)
            {
                spot.Z += 24f;
                if ((world.PointSuperContents(spot) & ContentsSolid) == 0)
                {
                    s.Velocity = new QcVector(fwd.X * 50f, fwd.Y * 50f, 310f);
                    s.WaterJumpTime = 2f;
                    s.OnGround = false;
                    s.Cmd.CanJump = false;
                }
            }
        }

        QcVector wishVel;
        if (s.Cmd.ForwardMove * s.Cmd.ForwardMove + s.Cmd.SideMove * s.Cmd.SideMove + s.Cmd.UpMove * s.Cmd.UpMove == 0f)
        {
            wishVel = new QcVector(0f, 0f, -60f);
        }
        else
        {
            QcCoreBuiltins.AngleVectors(s.Cmd.ViewAngles, out QcVector forward, out QcVector right, out _);
            wishVel = new QcVector(
                s.Cmd.ForwardMove * forward.X + s.Cmd.SideMove * right.X,
                s.Cmd.ForwardMove * forward.Y + s.Cmd.SideMove * right.Y,
                s.Cmd.ForwardMove * forward.Z + s.Cmd.SideMove * right.Z + s.Cmd.UpMove);
        }

        float wishSpeed = NormalizeLength(wishVel, out QcVector wishDir);
        wishSpeed = MathF.Min(wishSpeed, MoveVars.MaxSpeed) * 0.7f;
        if (s.Crouched) wishSpeed *= 0.5f;

        if (s.WaterJumpTime <= 0f)
        {
            float friction = Math.Clamp(1f - s.Cmd.FrameTime * MoveVars.WaterFriction, 0f, 1f);
            s.Velocity = Scale(s.Velocity, friction);

            float add = wishSpeed - Dot(s.Velocity, wishDir);
            if (add > 0f)
            {
                float accel = MathF.Min(MoveVars.WaterAccelerate * s.Cmd.FrameTime * wishSpeed, add);
                s.Velocity = Ma(s.Velocity, accel, wishDir);
            }

            if (jump)
            {
                if ((s.WaterType & ContentsLava) != 0) s.Velocity.Z = 50f;
                else if ((s.WaterType & ContentsSlime) != 0) s.Velocity.Z = 80f;
                else s.Velocity.Z = 200f;
            }
        }

        Move(ref s, state, world);
    }

    private void PhysicsWalk(ref MoveState s, CsqcClientState state, ILegacyWorld world)
    {
        // CL_ClientMovement_Physics_CheckJump
        bool jump = (s.Cmd.Buttons & 2) != 0;
        if (jump)
        {
            if (s.OnGround && (s.Cmd.CanJump || !state.MovementTrackCanJump))
            {
                s.Velocity.Z += MoveVars.JumpVelocity;
                s.OnGround = false;
                s.Cmd.CanJump = false;
            }
        }
        else
        {
            s.Cmd.CanJump = true;
        }

        QcCoreBuiltins.AngleVectors(new QcVector(0f, s.Cmd.ViewAngles.Y, 0f), out QcVector forward, out QcVector right, out _);
        QcVector wishVel = new(
            s.Cmd.ForwardMove * forward.X + s.Cmd.SideMove * right.X,
            s.Cmd.ForwardMove * forward.Y + s.Cmd.SideMove * right.Y,
            s.Cmd.ForwardMove * forward.Z + s.Cmd.SideMove * right.Z);
        float wishSpeed = NormalizeLength(wishVel, out QcVector wishDir);

        bool noGravOnGround = (MoveVars.MoveFlags & DpMoveVars.MoveFlagNoGravityOnGround) != 0;
        bool gravIndependent = (MoveVars.MoveFlags & DpMoveVars.MoveFlagGravityUnaffectedByTicRate) != 0;

        if (s.OnGround)
        {
            wishSpeed = MathF.Min(wishSpeed, MoveVars.MaxSpeed);
            if (s.Crouched) wishSpeed *= 0.5f;

            float speed = MathF.Sqrt(s.Velocity.X * s.Velocity.X + s.Velocity.Y * s.Velocity.Y);
            if (speed > 0f)
            {
                float friction = MoveVars.Friction;
                if (MoveVars.EdgeFriction != 1f)
                {
                    QcVector edgeStart = new(s.Origin.X + s.Velocity.X * (16f / speed), s.Origin.Y + s.Velocity.Y * (16f / speed), s.Origin.Z + s.Mins.Z);
                    QcVector edgeEnd = new(edgeStart.X, edgeStart.Y, edgeStart.Z - 34f);
                    LegacyTrace edgeTrace = world.Trace(edgeStart, default, default, edgeEnd, MoveNormal, 0, MaskMove, isLine: true);
                    if (edgeTrace.Fraction >= 1f && !edgeTrace.StartSolid)
                        friction *= MoveVars.EdgeFriction;
                }
                float control = speed < MoveVars.StopSpeed ? MoveVars.StopSpeed / speed : 1f;
                float drop = MathF.Max(1f - s.Cmd.FrameTime * friction * control, 0f);
                s.Velocity = Scale(s.Velocity, drop);
            }

            float addSpeed = wishSpeed - Dot(s.Velocity, wishDir);
            if (addSpeed > 0f)
            {
                float accelSpeed = MathF.Min(MoveVars.Accelerate * s.Cmd.FrameTime * wishSpeed, addSpeed);
                s.Velocity = Ma(s.Velocity, accelSpeed, wishDir);
            }

            float gravity = MoveVars.Gravity * MoveVars.EntGravity * s.Cmd.FrameTime;
            if (!noGravOnGround)
                s.Velocity.Z -= gravIndependent ? gravity * 0.5f : gravity;

            if (LengthSq(s.Velocity) > 0f)
                Move(ref s, state, world);

            if ((!noGravOnGround || !s.OnGround) && gravIndependent)
                s.Velocity.Z -= gravity * 0.5f;
        }
        else
        {
            if (s.WaterJumpTime <= 0f)
            {
                float accelQw = MoveVars.AirAccelQw;
                float wishSpeed0 = wishSpeed;
                wishSpeed = MathF.Min(wishSpeed, MoveVars.MaxAirSpeed);
                if (s.Crouched) wishSpeed *= 0.5f;
                float accel = MoveVars.AirAccelerate;
                bool accelerating = Dot(s.Velocity, wishDir) > 0f;
                float wishSpeed2 = wishSpeed;

                if (MoveVars.AirStopAccelerate != 0f)
                {
                    NormalizeLength(new QcVector(s.Velocity.X, s.Velocity.Y, 0f), out QcVector curDir);
                    accel += (MoveVars.AirStopAccelerate - accel) * MathF.Max(0f, -Dot(curDir, wishDir));
                }

                float strafity = IsMoveInDirection(s.Cmd.ForwardMove, s.Cmd.SideMove, -90f)
                    + IsMoveInDirection(s.Cmd.ForwardMove, s.Cmd.SideMove, 90f);
                if (MoveVars.MaxAirStrafeSpeed != 0f)
                    wishSpeed = MathF.Min(wishSpeed, GeomLerp(MoveVars.MaxAirSpeed, strafity, MoveVars.MaxAirStrafeSpeed));
                if (MoveVars.AirStrafeAccelerate != 0f)
                    accel = GeomLerp(MoveVars.AirAccelerate, strafity, MoveVars.AirStrafeAccelerate);
                if (MoveVars.AirStrafeAccelQw != 0f)
                {
                    float sign = (strafity > 0.5f ? MoveVars.AirStrafeAccelQw : MoveVars.AirAccelQw) >= 0f ? 1f : -1f;
                    accelQw = sign * (1f - GeomLerp(1f - MathF.Abs(MoveVars.AirAccelQw), strafity, 1f - MathF.Abs(MoveVars.AirStrafeAccelQw)));
                }

                if (MoveVars.WarsowBunnyTurnAccel != 0f && accelerating && s.Cmd.SideMove == 0f && s.Cmd.ForwardMove != 0f)
                    PhysicsWarsowAirAccelerate(ref s, wishDir, wishSpeed2);
                else
                {
                    float sideFric = MoveVars.MaxAirSpeed != 0f ? MoveVars.AirAccelSidewaysFriction / MoveVars.MaxAirSpeed : 0f;
                    PhysicsPmAccelerate(ref s, wishDir, wishSpeed, wishSpeed0, accel, accelQw,
                        MoveVars.AirAccelQwStretchFactor, sideFric, MoveVars.AirSpeedLimitNonQw);
                }

                if (MoveVars.AirControl != 0f)
                    PhysicsCpmAirControl(ref s, wishDir, wishSpeed2);
            }

            float gravity = MoveVars.Gravity * MoveVars.EntGravity * s.Cmd.FrameTime;
            s.Velocity.Z -= gravIndependent ? gravity * 0.5f : gravity;
            Move(ref s, state, world);
            if ((!noGravOnGround || !s.OnGround) && gravIndependent)
                s.Velocity.Z -= gravity * 0.5f;
        }
    }

    private void PhysicsPmAccelerate(ref MoveState s, QcVector wishDir, float wishSpeed, float wishSpeed0,
        float accel, float accelQw, float stretchFactor, float sideFric, float speedLimit)
    {
        float speedClamp = stretchFactor > 0f ? stretchFactor : accelQw < 0f ? 1f : -1f;
        if (accelQw < 0f) accelQw = -accelQw;
        if ((MoveVars.MoveFlags & DpMoveVars.MoveFlagQ2AirAccelerate) != 0) wishSpeed0 = wishSpeed;

        float velStraight = Dot(s.Velocity, wishDir);
        float velZ = s.Velocity.Z;
        QcVector velXy = new(s.Velocity.X, s.Velocity.Y, 0f);
        QcVector velPerpend = Ma(velXy, -velStraight, wishDir);

        float step = accel * s.Cmd.FrameTime * wishSpeed0;
        float velXyCurrent = MathF.Sqrt(LengthSq(velXy));
        if (speedLimit > 0f)
        {
            float factor = (speedLimit - Math.Clamp(velXyCurrent, wishSpeed, speedLimit)) / MathF.Max(1f, speedLimit - wishSpeed);
            accelQw = (accelQw < 0f ? -1f : 1f) * Math.Clamp(1f - (1f - MathF.Abs(accelQw)) * factor, 0.000001f, 1f);
        }

        float velXyForward = velXyCurrent + Math.Clamp(wishSpeed - velXyCurrent, 0f, step) * accelQw + step * (1f - accelQw);
        float velXyBackward = MathF.Max(0f, velXyCurrent - Math.Clamp(wishSpeed + velXyCurrent, 0f, step) * accelQw - step * (1f - accelQw));
        velStraight += Math.Clamp(wishSpeed - velStraight, 0f, step) * accelQw + step * (1f - accelQw);

        float perpSq = LengthSq(velPerpend);
        if (sideFric < 0f && perpSq > 0f)
        {
            float f = MathF.Max(0f, 1f + s.Cmd.FrameTime * wishSpeed * sideFric);
            float fMin = (velXyBackward * velXyBackward - velStraight * velStraight) / perpSq;
            velPerpend = Scale(velPerpend, fMin <= 0f ? f : MathF.Max(MathF.Sqrt(fMin), f));
        }
        else
        {
            velPerpend = Scale(velPerpend, MathF.Max(0f, 1f - s.Cmd.FrameTime * wishSpeed * sideFric));
        }

        s.Velocity = Ma(velPerpend, velStraight, wishDir);
        if (speedClamp >= 0f)
        {
            float preClamp = MathF.Sqrt(LengthSq(s.Velocity));
            if (preClamp > 0f)
            {
                velXyCurrent += (velXyForward - velXyCurrent) * speedClamp;
                if (velXyCurrent < preClamp)
                    s.Velocity = Scale(s.Velocity, velXyCurrent / preClamp);
            }
        }
        s.Velocity.Z += velZ;
    }

    private void PhysicsWarsowAirAccelerate(ref MoveState s, QcVector wishDir, float wishSpeed)
    {
        if (wishSpeed == 0f) return;
        QcVector curVel = new(s.Velocity.X, s.Velocity.Y, 0f);
        float curSpeed = MathF.Sqrt(LengthSq(curVel));
        if (wishSpeed > curSpeed * 1.01f)
        {
            float fAccel = curSpeed + MoveVars.WarsowBunnyAirForwardAccel * MoveVars.MaxAirSpeed * s.Cmd.FrameTime;
            if (fAccel < wishSpeed) wishSpeed = fAccel;
        }
        else
        {
            float denom = MoveVars.WarsowBunnyTopSpeed - MoveVars.MaxAirSpeed;
            float f = denom != 0f ? MathF.Max(0f, (MoveVars.WarsowBunnyTopSpeed - curSpeed) / denom) : 0f;
            wishSpeed = MathF.Max(curSpeed, MoveVars.MaxAirSpeed) + MoveVars.WarsowBunnyAccel * f * MoveVars.MaxAirSpeed * s.Cmd.FrameTime;
        }

        QcVector wishVel = Scale(wishDir, wishSpeed);
        QcVector accelDir = new(wishVel.X - curVel.X, wishVel.Y - curVel.Y, wishVel.Z - curVel.Z);
        float addSpeed = NormalizeLength(accelDir, out accelDir);
        float accelSpeed = MathF.Min(MoveVars.WarsowBunnyTurnAccel * MoveVars.MaxAirSpeed * s.Cmd.FrameTime, addSpeed);
        if (MoveVars.WarsowBunnyBackToSideRatio < 1f)
        {
            NormalizeLength(curVel, out QcVector curDir);
            float dot = Dot(accelDir, curDir);
            if (dot < 0f)
                accelDir = Ma(accelDir, -(1f - MoveVars.WarsowBunnyBackToSideRatio) * dot, curDir);
        }
        s.Velocity = Ma(s.Velocity, accelSpeed, accelDir);
    }

    private void PhysicsCpmAirControl(ref MoveState s, QcVector wishDir, float wishSpeed)
    {
        float k = 32f * (2f * IsMoveInDirection(s.Cmd.ForwardMove, s.Cmd.SideMove, 0f) - 1f);
        if (k <= 0f || MoveVars.MaxAirSpeed == 0f) return;
        k *= Math.Clamp(wishSpeed / MoveVars.MaxAirSpeed, 0f, 1f);

        float zSpeed = s.Velocity.Z;
        float speed = NormalizeLength(new QcVector(s.Velocity.X, s.Velocity.Y, 0f), out QcVector horiz);
        float dot = Dot(horiz, wishDir);
        if (dot > 0f)
        {
            k *= MathF.Pow(dot, MoveVars.AirControlPower) * s.Cmd.FrameTime;
            speed = MathF.Max(0f, speed - MoveVars.AirControlPenalty * MathF.Sqrt(MathF.Max(0f, 1f - dot * dot)) * k / 32f);
            k *= MoveVars.AirControl;
            NormalizeLength(new QcVector(speed * horiz.X + k * wishDir.X, speed * horiz.Y + k * wishDir.Y, speed * horiz.Z + k * wishDir.Z), out horiz);
        }
        s.Velocity = new QcVector(horiz.X * speed, horiz.Y * speed, zSpeed);
    }

    private static float IsMoveInDirection(float forward, float side, float angle)
    {
        if (forward == 0f && side == 0f) return 0f;
        float a = angle - MathF.Atan2(side, forward) * (180f / MathF.PI);
        a = (((a + 180f) % 360f + 360f) % 360f - 180f) / 45f;
        return a is > 1f or < -1f ? 0f : 1f - MathF.Abs(a);
    }

    private static float GeomLerp(float a, float lerp, float b)
    {
        if (a == 0f) return lerp < 1f ? 0f : b;
        if (b == 0f) return lerp > 0f ? 0f : a;
        return a * MathF.Pow(MathF.Abs(b / a), lerp);
    }

    private static float Dot(QcVector a, QcVector b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    private static float LengthSq(QcVector v) => v.X * v.X + v.Y * v.Y + v.Z * v.Z;
    private static QcVector Scale(QcVector v, float s) => new(v.X * s, v.Y * s, v.Z * s);
    private static QcVector Ma(QcVector a, float s, QcVector b) => new(a.X + s * b.X, a.Y + s * b.Y, a.Z + s * b.Z);

    private static float NormalizeLength(QcVector v, out QcVector unit)
    {
        float len = MathF.Sqrt(LengthSq(v));
        if (len > 0f)
        {
            float inv = 1f / len;
            unit = new QcVector(v.X * inv, v.Y * inv, v.Z * inv);
        }
        else unit = default;
        return len;
    }
}
