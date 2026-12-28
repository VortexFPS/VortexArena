using Godot;
using VortexArena.Common.Framework;   // MoveFilter
using VortexArena.Common.Math;        // QMath, Coords
using VortexArena.Common.Services;    // Api, TraceResult, PointContents
using VortexArena.Net.Camera;           // ChasePlacement, TraceWorldQuery (T77 camera core)
using VortexArena.Engine.Simulation;  // ChaseCameraRig
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Client;

/// <summary>
/// The third-person cameras of the live view path, placed against the live <see cref="Api.Trace"/> world:
/// <list type="bullet">
/// <item><see cref="UpdateShoulder"/> — the player's own third-person camera (<c>chase_active</c>), driven by the
/// Godot-free <see cref="ChaseCameraRig"/>.</item>
/// <item><see cref="ApplyOverhead"/> — its <c>chase_overhead</c> variant (QC cl_player.qc
/// <c>CSQCPlayer_ApplyChase</c>).</item>
/// <item><see cref="ApplyEvent"/> / <see cref="ApplyVehicle"/> — the death / frozen and the vehicle pull-back
/// (QC view.qc <c>View_EventChase</c>): pivot lifted by the view offset, ceiling-clamped, box-traced.</item>
/// </list>
///
/// <para>All are pure client-side presentation: they read live cvars and the collision world, and no networked
/// field, stat or entity is added or read.</para>
/// </summary>
public static class ChaseCamera
{
    /// <summary>
    /// [T77] The world the LIVE chase cams trace against: <see cref="Api.Trace"/>, world-only, with NO warpzone
    /// recursion — exactly the plain trace these functions always made, so routing them through the shared
    /// <see cref="ChasePlacement"/> changed no live behaviour.
    ///
    /// <para><b>Warpzone gap (documented, not fixed here).</b> QC's View_EventChase uses WarpZone_TraceBox; this does
    /// not. A pull-back that passes a portal plane keeps sweeping against the geometry on the NEAR side of the
    /// portal, and FirstPersonView's WarpzoneFixView then carries the camera across the plane. On a portal with
    /// open space behind its near-side surface the result matches QC; where the near side has a wall right behind
    /// the portal the camera stops short instead of continuing on the far side. The camera directors (spectator
    /// Follow, the action camera) use the warpzone-aware <see cref="TraceWorldQuery"/> instead and do not have the
    /// gap. Switching the live path over is a behaviour change to the player's own death cam and needs its own
    /// parity check, so it is left for a separate change.</para>
    /// </summary>
    private static readonly TraceWorldQuery LivePlainWorld = new(() => Api.Services is null ? null : Api.Trace);

    /// <summary>
    /// The smoothed event-chase state the host carries across frames (QC <c>eventchase_current_distance</c> +
    /// <c>eventchase_running</c>). <see cref="Distance"/> is the current (eased) pull-back distance behind the
    /// pivot; <see cref="Running"/> latches the chase on once death starts so the cl_eventchase_death==2 settle
    /// gate stays engaged until respawn.
    /// </summary>
    public struct EventState
    {
        /// <summary>Current (smoothed) pull-back distance behind the pivot (QC eventchase_current_distance).</summary>
        public float Distance;

        /// <summary>Latches the chase on once death starts (QC eventchase_running).</summary>
        public bool Running;
    }

    /// <summary>The player's <c>chase_*</c> settings, read again only when a cvar has changed.</summary>
    public sealed class SettingsCache
    {
        private ICvarService? _source;
        private int _version;

        public ChaseCameraSettings Rig { get; private set; } = ChaseCameraSettings.Default;
        public bool Front { get; private set; }
        public bool Overhead { get; private set; }
        public bool ZoomFirstPerson { get; private set; }

        public void Refresh(ICvarService? cvars)
        {
            cvars ??= Api.Services?.Cvars;
            if (cvars is null) return;
            int version = cvars.ChangeVersion;
            if (version != 0 && version == _version && ReferenceEquals(cvars, _source)) return;
            (_source, _version) = (cvars, version);
            float Get(string name, float fallback) => FirstPersonView.Cvar(name, fallback, cvars);
            Rig = new ChaseCameraSettings
            {
                Back = Get("chase_back", ChaseCameraSettings.DefaultBack),
                Up = Get("chase_up", ChaseCameraSettings.DefaultUp),
                Right = Get("chase_right", ChaseCameraSettings.DefaultRight),
                Shoulder = Get("chase_shoulder", 1f),
                Smooth = Get("chase_smooth", 1f) != 0f,
                TransitionSpeed = Get("chase_transition_speed", ChaseCameraSettings.DefaultTransitionSpeed),
                Dynamic = Get("chase_dynamic_fov", 1f) != 0f,
                ZoomPullIn = Get("chase_zoom_pullin", 1f) != 0f,
            };
            Front = Get("chase_front", 0f) != 0f;
            Overhead = Get("chase_overhead", 0f) != 0f;
            ZoomFirstPerson = Get("chase_zoom_firstperson", 0f) != 0f;
        }
    }

    /// <summary>The level as the camera rig sees it, or null while there is none (the camera is then unobstructed).
    /// World only, like QC's chase cameras: players and doors never push the view around.</summary>
    internal static CameraSweep? WorldSweep => Api.Services is null ? null : s_worldSweep;

    private static readonly CameraSweep s_worldSweep = static (start, mins, maxs, end) =>
    {
        TraceResult tr = Api.Trace.Trace(start, mins, maxs, end, MoveFilter.WorldOnly, null);
        return new CameraHit(tr.EndPos, tr.Fraction, tr.StartSolid, tr.PlaneNormal);
    };

    /// <summary>
    /// One frame of the over-the-shoulder camera. With <paramref name="front"/> (QC <c>chase_front</c>, honoured only
    /// while following another player) the camera stands before the player and looks back at them, centred, and
    /// <paramref name="viewAnglesQuake"/> is turned to match.
    /// </summary>
    public static ChaseCameraPose UpdateShoulder(ChaseCameraRig rig, ChaseCameraSettings settings,
        ChaseCameraFrame frame, bool front, ref NVec3 viewAnglesQuake)
    {
        if (front)
        {
            viewAnglesQuake.X = -viewAnglesQuake.X;
            viewAnglesQuake.Y += 180f;
            settings.Right = 0f;
        }
        frame.Angles = viewAnglesQuake;
        return rig.Update(settings, frame, WorldSweep);
    }

    /// <summary>
    /// The <c>chase_overhead</c> camera — the overhead branch of <c>CSQCPlayer_ApplyChase</c> (cl_player.qc:453):
    /// flatten the pitch, sample a 5×5 grid of overhead destinations and keep the lowest ceiling hit. Sets the view
    /// pitch to <c>chase_pitchangle</c>. <paramref name="eyeQuake"/> is QC's vieworg after smoothing.
    /// </summary>
    public static NVec3 ApplyOverhead(NVec3 eyeQuake, ref NVec3 viewAnglesQuake, float back, float up,
        ICvarService? clientCvars = null)
    {
        viewAnglesQuake.X = 0f;
        QMath.AngleVectors(viewAnglesQuake, out NVec3 forward, out _, out NVec3 upDir);
        NVec3 destination = eyeQuake - forward * back + upDir * up;

        NVec3 best = TraceEnd(eyeQuake, destination);
        for (float ox = -16f; ox <= 16f; ox += 8f)
            for (float oy = -16f; oy <= 16f; oy += 8f)
            {
                NVec3 end = TraceEnd(eyeQuake, destination + new NVec3(ox, oy, 0f));
                if (best.Z > end.Z) best.Z = end.Z;
            }
        best.Z -= 8f;
        viewAnglesQuake.X = FirstPersonView.Cvar("chase_pitchangle", 0f, clientCvars);
        return best;
    }

    /// <summary>
    /// The death / event-chase camera — port of view.qc <c>View_EventChase</c>. Pull the camera back along
    /// <c>-forward</c> from a pivot at the RAW player origin lifted by <c>cl_eventchase_viewoffset</c> (NOT the
    /// eye — view.qc:807,823-828), growing the distance smoothly (QC <c>eventchase_current_distance</c>, carried in
    /// <paramref name="state"/>) and box-tracing against the world so the camera stops short of geometry rather than
    /// clipping through it.
    /// </summary>
    public static NVec3 ApplyEvent(NVec3 originQuake, NVec3 forwardQuake, float dt, ref EventState state,
        NVec3? offsetOverride = null, float? distanceOverride = null, ICvarService? clientCvars = null)
        => PullBack(originQuake, forwardQuake, dt, ref state,
            offsetOverride ?? EventChaseSettings.Vector(CvarString("cl_eventchase_viewoffset", clientCvars),
                EventChaseSettings.DefaultViewOffset),
            distanceOverride ?? FirstPersonView.Cvar("cl_eventchase_distance", 140f, clientCvars), clientCvars);

    /// <summary>
    /// The vehicle pull-back camera — the realisation of <c>SVC_SETVIEWPORT(vehicle_viewport)</c> +
    /// <c>cl_eventchase_vehicle</c> (Xonotic's seated-vehicle third-person cam; xonotic-client.cfg:221-223).
    /// Structurally identical to <see cref="ApplyEvent"/> — pull the camera back along <c>-forward</c> from a
    /// ceiling-clamped, box-traced pivot, easing the distance out — but the pivot is the RAW vehicle/seated origin
    /// (<paramref name="pivotOriginQuake"/>, NOT lifted to the eye) and it reads the VEHICLE cvars:
    /// <list type="bullet">
    /// <item><c>cl_eventchase_vehicle_viewoffset</c> "0 0 80" (xonotic-client.cfg:222) — the ceiling-clamped pivot
    /// lift, same trace logic as <see cref="ApplyEvent"/>'s "0 0 20".</item>
    /// <item><c>cl_eventchase_vehicle_distance</c> 250 (:223) — the pull-back distance.</item>
    /// <item><c>cl_eventchase_speed</c> 1.3 — the shared ease.</item>
    /// </list>
    /// Same box-trace mins/maxs "-12 -12 -8"/"12 12 8" MOVE_WORLDONLY and the same StartSolid line-trace fallback.
    /// </summary>
    public static NVec3 ApplyVehicle(NVec3 pivotOriginQuake, NVec3 forwardQuake, float dt, ref EventState state,
        ICvarService? clientCvars = null)
        => PullBack(pivotOriginQuake, forwardQuake, dt, ref state,
            EventChaseSettings.Vector(CvarString("cl_eventchase_vehicle_viewoffset", clientCvars),
                EventChaseSettings.DefaultVehicleViewOffset),
            FirstPersonView.Cvar("cl_eventchase_vehicle_distance", 250f, clientCvars), clientCvars);

    private static string? CvarString(string name, ICvarService? cvars)
        => (cvars ?? Api.Services?.Cvars)?.GetString(name);

    private static NVec3 PullBack(NVec3 originQuake, NVec3 forwardQuake, float dt, ref EventState state,
        NVec3 viewOffset, float chaseDistance, ICvarService? clientCvars)
    {
        state.Running = true;

        // QC cl_eventchase_mins/maxs: both the viewoffset ceiling clamp (maxs.z) and the pull-back box use them.
        (_, NVec3 maxs) = EventChaseSettings.Box(
            CvarString("cl_eventchase_mins", clientCvars), CvarString("cl_eventchase_maxs", clientCvars));

        // QC view.qc:807,812,823-828: the pivot is the raw origin lifted by the view offset, not the eye. The lift
        // is ceiling-aware: clamp the rise so the camera box (height maxs.z) stays below a blocking surface.
        NVec3 pivot = originQuake;
        if (viewOffset != NVec3.Zero && Api.Services is not null)
        {
            NVec3 ceilTo = pivot + viewOffset + new NVec3(0f, 0f, maxs.Z);
            TraceResult ct = Api.Trace.Trace(pivot, NVec3.Zero, NVec3.Zero, ceilTo, MoveFilter.WorldOnly, null);
            if (ct.Fraction == 1f)
                pivot += viewOffset;
            else
                pivot.Z += Mathf.Max(0f, (ct.EndPos.Z - pivot.Z) - maxs.Z);
        }
        else
        {
            pivot += viewOffset;
        }

        float chaseSpeed = FirstPersonView.Cvar("cl_eventchase_speed", 1.3f, clientCvars);

        // ease the distance out (slow down the further back we get) — QC eventchase_current_distance integration.
        // A frametime-scaled exponential approach, as in QC.
        float frametime = dt > 0f ? dt : 0.0166667f;
        if (chaseSpeed != 0f && state.Distance < chaseDistance)
            state.Distance += chaseSpeed * (chaseDistance - state.Distance) * frametime;
        else if (!Mathf.IsEqualApprox(state.Distance, chaseDistance))
            state.Distance = chaseDistance;

        NVec3 target = pivot - forwardQuake * state.Distance;

        // Box-trace from the pivot to the target against the world only (QC WarpZone_TraceBox MOVE_WORLDONLY): a
        // small box so the camera keeps a little clearance from walls (QC cl_eventchase_mins/maxs). The sweep is
        // the shared T77 primitive (ChasePlacement.PullBack) over a PLAIN world query — see LivePlainWorld for the
        // warpzone gap this deliberately keeps.
        return ChasePlacement.PullBack(LivePlainWorld, pivot, target, forwardQuake).EndPos;
    }

    /// <summary>QC <c>traceline(start, end, MOVE_NOMONSTERS, NULL)</c> → trace_endpos; world-only line trace.</summary>
    private static NVec3 TraceEnd(NVec3 start, NVec3 end)
    {
        if (Api.Services is null) return end;
        return Api.Trace.Trace(start, NVec3.Zero, NVec3.Zero, end, MoveFilter.WorldOnly, null).EndPos;
    }
}
