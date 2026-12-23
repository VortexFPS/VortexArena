using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Gameplay;
using VortexArena.Net.Camera;

namespace VortexArena.Tests.Camera;

// [T79] Test worlds for the action camera: open space is a union of axis-aligned boxes (rooms, doorways, the
// four slabs around a pillar), everything else is solid. Traces are exact for such a world: a point (or a box's
// centre, against the open boxes shrunk by the box) walks from open box to overlapping open box until it can go
// no further. Optional "PVS": each open box may carry a cluster number.

/// <summary>[T79] A world of open axis-aligned boxes; solid everywhere else.</summary>
internal sealed class BoxWorld : IWorldQuery
{
    private readonly List<(Vector3 Min, Vector3 Max, int Cluster)> _open = new();

    /// <summary>When true the boxes' clusters are the PVS (ClusterAt/ClustersVisible answer from them).</summary>
    public bool Pvs { get; set; }

    /// <summary>Cluster visibility when <see cref="Pvs"/> is on (default: everything sees everything).</summary>
    public Func<int, int, bool> ClusterVisibility { get; set; } = static (_, _) => true;

    /// <summary>Line traces whose segment this returns true for are blocked at their start (a test hook: a door
    /// shutting, a crowd). Box traces are not affected.</summary>
    public Func<Vector3, Vector3, bool>? BlockLine { get; set; }

    public int Traces { get; private set; }

    public BoxWorld Add(Vector3 min, Vector3 max, int cluster = -1)
    {
        _open.Add((min, max, cluster));
        return this;
    }

    public bool IsOpen(Vector3 p) => Contains(p, Vector3.Zero, Vector3.Zero, out _);

    public CameraTraceResult TraceLine(Vector3 start, Vector3 end)
    {
        if (BlockLine is { } block && block(start, end))
        {
            Traces++;
            return new CameraTraceResult(0f, start, Vector3.Zero, false, false, 0, WarpzoneTransformChain.Identity);
        }
        return TraceBox(start, Vector3.Zero, Vector3.Zero, end);
    }

    public CameraTraceResult TraceBox(Vector3 start, Vector3 mins, Vector3 maxs, Vector3 end)
    {
        Traces++;
        if (!Contains(start, mins, maxs, out _))
            return new CameraTraceResult(0f, start, Vector3.Zero, true, true, 0, WarpzoneTransformChain.Identity);
        Vector3 d = end - start;
        float t = 0f;
        for (int guard = 0; guard < 256; guard++)
        {
            float best = t;
            Vector3 p = start + d * t;
            foreach (var (min, max, _) in _open)
            {
                Vector3 lo = min - mins, hi = max - maxs;
                if (!InBox(p, lo, hi))
                    continue;
                best = Math.Max(best, Exit(start, d, lo, hi));
            }
            if (best >= 1f)
                return CameraTraceResult.Miss(end);
            if (best <= t + 1e-6f)
                break;
            t = best;
        }
        // Stop just short of the wall, as the engine's DIST_EPSILON does.
        float len = d.Length();
        float back = len > 0f ? Math.Min(t, 0.03125f / len) : 0f;
        float frac = Math.Max(0f, t - back);
        Vector3 normal = len > 0f ? -d / len : Vector3.Zero;
        return new CameraTraceResult(frac, start + d * frac, normal, false, false, 0, WarpzoneTransformChain.Identity);
    }

    public int PointContents(Vector3 point) => IsOpen(point) ? 0 : ActionCamRooms.ContentsSolid;

    public bool HasPvs => Pvs;

    public int LeafAt(Vector3 point) => ClusterAt(point);

    public int ClusterAt(Vector3 point)
    {
        if (!Pvs)
            return -1;
        foreach (var (min, max, cluster) in _open)
            if (cluster >= 0 && InBox(point, min, max))
                return cluster;
        return -1;
    }

    public bool ClustersVisible(int from, int to) => !Pvs || from < 0 || to < 0 || ClusterVisibility(from, to);

    public bool PointsPotentiallyVisible(Vector3 a, Vector3 b) => ClustersVisible(ClusterAt(a), ClusterAt(b));

    private bool Contains(Vector3 p, Vector3 mins, Vector3 maxs, out int index)
    {
        for (int i = 0; i < _open.Count; i++)
        {
            if (InBox(p, _open[i].Min - mins, _open[i].Max - maxs))
            {
                index = i;
                return true;
            }
        }
        index = -1;
        return false;
    }

    private static bool InBox(Vector3 p, Vector3 lo, Vector3 hi)
    {
        const float eps = 1e-3f;
        return p.X >= lo.X - eps && p.X <= hi.X + eps && p.Y >= lo.Y - eps && p.Y <= hi.Y + eps
               && p.Z >= lo.Z - eps && p.Z <= hi.Z + eps;
    }

    // The segment parameter at which start + d·u leaves [lo, hi] (the point is inside).
    private static float Exit(Vector3 s, Vector3 d, Vector3 lo, Vector3 hi)
    {
        float u = float.PositiveInfinity;
        Axis(s.X, d.X, lo.X, hi.X, ref u);
        Axis(s.Y, d.Y, lo.Y, hi.Y, ref u);
        Axis(s.Z, d.Z, lo.Z, hi.Z, ref u);
        return u;

        static void Axis(float s, float d, float lo, float hi, ref float u)
        {
            if (d > 0f) u = Math.Min(u, (hi - s) / d);
            else if (d < 0f) u = Math.Min(u, (lo - s) / d);
        }
    }

    /// <summary>
    /// Two 512×512×256 rooms side by side along +X with a wall (x 512..600) between them, joined by a doorway
    /// <paramref name="doorWidth"/> wide and <paramref name="doorHeight"/> high centred on y = 256. Clusters: room A
    /// 0, room B 1, the doorway 2.
    /// </summary>
    public static BoxWorld TwoRooms(float doorWidth = 64f, float doorHeight = 128f, bool pvs = true)
    {
        float half = doorWidth / 2f;
        return new BoxWorld { Pvs = pvs }
            .Add(new Vector3(0f, 0f, 0f), new Vector3(512f, 512f, 256f), 0)
            .Add(new Vector3(600f, 0f, 0f), new Vector3(1112f, 512f, 256f), 1)
            .Add(new Vector3(500f, 256f - half, 0f), new Vector3(612f, 256f + half, doorHeight), 2);
    }

    /// <summary>
    /// One open 1024×1024×256 hall the "map compiler" split into two PVS clusters at x = 512 (0 west, 3 east), as
    /// q3map2 splits most large rooms. The last box is the whole hall (no cluster), so traces cross the line.
    /// </summary>
    public static BoxWorld SplitHall()
        => new BoxWorld { Pvs = true }
            .Add(new Vector3(0f, 0f, 0f), new Vector3(512f, 1024f, 256f), 0)
            .Add(new Vector3(512f, 0f, 0f), new Vector3(1024f, 1024f, 256f), 3)
            .Add(new Vector3(0f, 0f, 0f), new Vector3(1024f, 1024f, 256f));

    /// <summary>An open box <paramref name="size"/> wide and <paramref name="height"/> high with no PVS (an outdoor
    /// .vmap): one component far larger than <see cref="ActionCamRooms.MaxFloodCells"/>.</summary>
    public static BoxWorld OpenField(float size, float height = 512f)
        => new BoxWorld().Add(Vector3.Zero, new Vector3(size, size, height));

    /// <summary>A 1024×1024×256 room with a 256×256 solid pillar in its middle (four open slabs around it).</summary>
    public static BoxWorld PillarRoom(bool pvs = true)
        => new BoxWorld { Pvs = pvs }
            .Add(new Vector3(0f, 0f, 0f), new Vector3(384f, 1024f, 256f), 0)
            .Add(new Vector3(640f, 0f, 0f), new Vector3(1024f, 1024f, 256f), 0)
            .Add(new Vector3(0f, 0f, 0f), new Vector3(1024f, 384f, 256f), 0)
            .Add(new Vector3(0f, 640f, 0f), new Vector3(1024f, 1024f, 256f), 0);
}

/// <summary>[T79] A player moving along a scripted path (origin = feet + 24, as a Xonotic player's).</summary>
internal sealed class PathSampler : IEntitySampler
{
    private readonly Func<double, (Vector3 Origin, Vector3? View)?> _path;

    public PathSampler(Func<double, (Vector3 Origin, Vector3? View)?> path, int id = 1, bool addressable = true)
    {
        _path = path;
        Id = id;
        IsTimeAddressable = addressable;
    }

    public int Id { get; }
    public bool IsTimeAddressable { get; }
    public int Samples { get; private set; }

    public void GetEntities(List<CameraEntity> into)
    {
        into.Clear();
        into.Add(new CameraEntity(Id, CameraEntityKind.Player, 0, false));
    }

    public bool TrySample(int id, double time, out EntityPose pose)
    {
        Samples++;
        if (id == Id && _path(time) is { } at)
        {
            pose = new EntityPose(at.Origin, new Vector3(0f, at.View?.Y ?? 0f, 0f), at.View);
            return true;
        }
        pose = default;
        return false;
    }

    /// <summary>Walk between waypoints (time, point) linearly; hold the ends.</summary>
    public static Vector3 Walk(double t, params (double T, Vector3 P)[] keys)
    {
        if (t <= keys[0].T)
            return keys[0].P;
        for (int i = 1; i < keys.Length; i++)
        {
            if (t <= keys[i].T)
            {
                float u = (float)((t - keys[i - 1].T) / (keys[i].T - keys[i - 1].T));
                return Vector3.Lerp(keys[i - 1].P, keys[i].P, u);
            }
        }
        return keys[^1].P;
    }
}

/// <summary>
/// [T79] The live adapter's shape: like the client's interpolated entity table, it only knows "now" — a time
/// before the window comes back clamped to the oldest snapshot it holds, a time after it to "now". The test moves
/// <see cref="Now"/> forward as frames go by.
/// </summary>
internal sealed class NowOnlySampler : IEntitySampler
{
    private readonly PathSampler _inner;

    public NowOnlySampler(PathSampler inner) => _inner = inner;

    public double Now { get; set; }

    /// <summary>How far back the window reaches: the previous and the current snapshot, as the real
    /// InterpolatedEntitySampler (a 30 Hz snapshot interval). A decision tick is taken on the first frame at or after
    /// its time, so at 60 fps its sample is at most one frame (17 ms) old: inside this window.</summary>
    public double Window { get; set; } = 1.0 / 30.0;

    public bool IsTimeAddressable => false;

    public void GetEntities(List<CameraEntity> into) => _inner.GetEntities(into);

    public bool TrySample(int id, double time, out EntityPose pose)
        => _inner.TrySample(id, Math.Clamp(time, Now - Window, Now), out pose);
}

/// <summary>
/// [T79] A world wrapper with a warpzone: any trace that crosses the plane x = <see cref="PlaneX"/> reports a zone
/// crossed (and ends on the far side, as a real warpzone trace does after the transform).
/// </summary>
internal sealed class WarpPlaneWorld : IWorldQuery
{
    private readonly BoxWorld _inner;

    public WarpPlaneWorld(BoxWorld inner, float planeX)
    {
        _inner = inner;
        PlaneX = planeX;
    }

    public float PlaneX { get; }

    private bool Crosses(Vector3 a, Vector3 b) => (a.X - PlaneX) * (b.X - PlaneX) < 0f;

    public CameraTraceResult TraceLine(Vector3 start, Vector3 end)
        => Crosses(start, end) ? new CameraTraceResult(1f, end, Vector3.Zero, false, false, 1, WarpzoneTransformChain.Identity)
            : _inner.TraceLine(start, end);

    public CameraTraceResult TraceBox(Vector3 start, Vector3 mins, Vector3 maxs, Vector3 end)
        => Crosses(start, end) ? new CameraTraceResult(1f, end, Vector3.Zero, false, false, 1, WarpzoneTransformChain.Identity)
            : _inner.TraceBox(start, mins, maxs, end);

    public int PointContents(Vector3 point) => _inner.PointContents(point);
    public bool HasPvs => _inner.HasPvs;
    public int LeafAt(Vector3 point) => _inner.LeafAt(point);
    public int ClusterAt(Vector3 point) => _inner.ClusterAt(point);
    public bool ClustersVisible(int from, int to) => _inner.ClustersVisible(from, to);
    public bool PointsPotentiallyVisible(Vector3 a, Vector3 b) => _inner.PointsPotentiallyVisible(a, b);
}
