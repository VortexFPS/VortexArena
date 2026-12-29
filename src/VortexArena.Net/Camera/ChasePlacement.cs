// Camera core (T77) — the traced pull-back placement shared by every third-person camera.
//
// Design note. This is the box-trace tail of game/client/ChaseCamera.ApplyEvent/ApplyVehicle (QC view.qc
// View_EventChase: WarpZone_TraceBox(pivot, cl_eventchase_mins, cl_eventchase_maxs, target, MOVE_WORLDONLY)),
// moved here so the live event-chase, the spectator Follow director and the action camera (T79) all place a
// camera with the SAME primitive. ChaseCamera now calls PullBack through a plain (non-warpzone) world query, so
// the live path is byte-identical to before; directors pass a warpzone-aware IWorldQuery and get the far-side
// placement below.
//
// Warpzones. When the sweep from the pivot crosses a warpzone, the camera ends up on the far side of the exit
// portal. Its END POSITION is already in that frame (the trace result says so), and the view direction is
// carried through the accumulated portal transform, so the camera keeps looking back at its subject THROUGH the
// portal — the same result QC gets from WarpZone_TraceBox followed by WarpZone_FixView. The host must therefore
// not run its own warpzone view fix on a director pose (it does not: directors bypass FirstPersonView).
using System.Numerics;

namespace VortexArena.Net.Camera;

/// <summary>[T77] Traced third-person camera placement over an <see cref="IWorldQuery"/>.</summary>
public static class ChasePlacement
{
    /// <summary>QC <c>cl_eventchase_mins</c> "-12 -12 -8" (xonotic-client.cfg:217): the camera's clearance box.</summary>
    public static readonly Vector3 BoxMins = new(-12f, -12f, -8f);

    /// <summary>QC <c>cl_eventchase_maxs</c> "12 12 8" (xonotic-client.cfg:218).</summary>
    public static readonly Vector3 BoxMaxs = new(12f, 12f, 8f);

    /// <summary>
    /// Sweep the camera box from <paramref name="pivot"/> to <paramref name="desired"/> and return where it may
    /// sit. When the box starts in solid (pivot hard against a wall) fall back to a line trace and stop just short
    /// of the surface (QC behaviour, verbatim from ChaseCamera: <c>endpos - forward * mins.z</c>).
    /// <paramref name="forward"/> is the direction the camera will look (the pull-back runs along −forward).
    /// </summary>
    public static CameraTraceResult PullBack(IWorldQuery world, Vector3 pivot, Vector3 desired, Vector3 forward)
    {
        CameraTraceResult tr = world.TraceBox(pivot, BoxMins, BoxMaxs, desired);
        if (!tr.StartSolid)
            return tr;
        CameraTraceResult lt = world.TraceLine(pivot, desired);
        Vector3 dir = lt.ZonesCrossed > 0 ? lt.Transform.TransformDirection(forward) : forward;
        return lt with { EndPos = lt.EndPos - dir * BoxMins.Z };
    }

    /// <summary>
    /// A complete third-person pose: pull back from <paramref name="pivot"/> to <paramref name="desired"/>, then
    /// look along <paramref name="viewAngles"/> — carried through any warpzones the pull-back crossed so the
    /// camera still faces its subject from the far side.
    /// </summary>
    public static ViewPose Place(IWorldQuery world, Vector3 pivot, Vector3 desired, Vector3 viewAngles,
        float fov = 0f)
    {
        var aim = new ViewPose(pivot, viewAngles, fov);
        aim.GetAxes(out Vector3 forward, out _, out Vector3 up);
        CameraTraceResult tr = PullBack(world, pivot, desired, forward);
        if (tr.ZonesCrossed == 0)
            return new ViewPose(tr.EndPos, viewAngles, fov);
        Vector3 f2 = tr.Transform.TransformDirection(forward);
        Vector3 u2 = tr.Transform.TransformDirection(up);
        return new ViewPose(tr.EndPos, ViewPose.AnglesFromForwardUp(f2, u2), fov);
    }
}
