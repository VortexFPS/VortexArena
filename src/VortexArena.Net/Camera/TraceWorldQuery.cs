// Camera core (T77) — IWorldQuery over the engine's collision world (ITraceService) + the map's BSP PVS.
//
// Design note. Every input is a provider, read per call, not a captured reference: the client swaps its
// collision world and PVS on a map change (NetGame.LoadClientMapFromServer), and Api.Services itself can be
// replaced, so a captured reference would quietly trace against the previous map. A null provider result means
// "this world has none": traces then miss, contents read empty, and PVS degrades to visible — exactly the
// .vmap / unvised-map behaviour the contract promises.
//
// Traces are MOVE_WORLDONLY (cameras ignore players and projectiles) and warpzone-aware through
// WarpzoneTrace.TraceWarpzone when a warpzone manager is supplied. Pass no zone provider to get the plain trace
// the live ChaseCamera has always used (see ChasePlacement's note).
using System;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Formats.Bsp;

namespace VortexArena.Net.Camera;

/// <summary>[T77] <see cref="IWorldQuery"/> over an <see cref="ITraceService"/>, a <see cref="BspPvs"/> and the
/// map's warpzones, each supplied lazily.</summary>
public sealed class TraceWorldQuery : IWorldQuery
{
    private readonly Func<ITraceService?> _trace;
    private readonly Func<BspPvs?> _pvs;
    private readonly Func<WarpzoneManager?> _zones;

    public TraceWorldQuery(Func<ITraceService?> trace, Func<BspPvs?>? pvs = null,
        Func<WarpzoneManager?>? zones = null)
    {
        _trace = trace ?? throw new ArgumentNullException(nameof(trace));
        _pvs = pvs ?? (static () => null);
        _zones = zones ?? (static () => null);
    }

    public CameraTraceResult TraceLine(Vector3 start, Vector3 end)
        => TraceBox(start, Vector3.Zero, Vector3.Zero, end);

    public CameraTraceResult TraceBox(Vector3 start, Vector3 mins, Vector3 maxs, Vector3 end)
    {
        ITraceService? trace = _trace();
        if (trace is null)
            return CameraTraceResult.Miss(end);
        WarpzoneTraceResult wr = WarpzoneTrace.TraceWarpzone(trace, _zones(), start, mins, maxs, end,
            MoveFilter.WorldOnly, null);
        TraceResult tr = wr.Trace;
        return new CameraTraceResult(tr.Fraction, tr.EndPos, tr.Fraction < 1f ? tr.PlaneNormal : Vector3.Zero,
            tr.StartSolid, tr.AllSolid, wr.ZonesCrossed, wr.Transform);
    }

    public int PointContents(Vector3 point) => _trace()?.PointContents(point) ?? 0;

    public bool HasPvs => _pvs() is { HasVis: true };

    public int LeafAt(Vector3 point) => _pvs()?.FindLeaf(point) ?? -1;

    public int ClusterAt(Vector3 point)
    {
        BspPvs? pvs = _pvs();
        if (pvs is not { HasVis: true })
            return -1;
        return pvs.LeafCluster(pvs.FindLeaf(point));
    }

    public bool ClustersVisible(int from, int to)
    {
        BspPvs? pvs = _pvs();
        if (pvs is not { HasVis: true } || from < 0 || to < 0)
            return true;
        return pvs.ClustersVisible(from, to);
    }

    public bool PointsPotentiallyVisible(Vector3 a, Vector3 b) => _pvs()?.IsInPvs(a, b) ?? true;
}
