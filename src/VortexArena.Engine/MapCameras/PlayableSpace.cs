using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using VortexArena.Common.MapCameras;
using VortexArena.Common.Services;

namespace VortexArena.Engine.MapCameras;

/// <summary>
/// The floor players can reach, found by walking outward from the spawn points and items in steps of one cell. The
/// compiled map's own box is of little use for a minimap: it also holds the sky box and scenery nobody gets to.
/// </summary>
public sealed class PlayableSpace
{
    /// <summary>Room above the floor that belongs to the player standing on it.</summary>
    public const float Headroom = 160f;

    private const int MaxCells = 60000;
    private static readonly Vector3 HullMins = new(-14f, -14f, 0f), HullMaxs = new(14f, 14f, 44f);

    private readonly float[] _top;   // per column: the highest reachable floor nearby
    private readonly int _width, _height;

    private PlayableSpace(List<Vector3> floor, float cell, Vector3 worldMins, int width, int height)
    {
        Floor = floor;
        Cell = cell;
        _origin = new Vector2(worldMins.X, worldMins.Y);
        _width = width;
        _height = height;
        _top = new float[width * height];
        Array.Fill(_top, float.NegativeInfinity);

        Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
        var heights = new List<float>(floor.Count);
        foreach (Vector3 p in floor)
        {
            lo = Vector3.Min(lo, p);
            hi = Vector3.Max(hi, p);
            heights.Add(p.Z);
            // A wall stands beside the floor, not on it, so a floor speaks for the columns around it too.
            int cx = Column(p.X - _origin.X, _width), cy = Column(p.Y - _origin.Y, _height);
            for (int y = Math.Max(0, cy - 2); y <= Math.Min(_height - 1, cy + 2); y++)
                for (int x = Math.Max(0, cx - 2); x <= Math.Min(_width - 1, cx + 2); x++)
                    _top[y * _width + x] = MathF.Max(_top[y * _width + x], p.Z);
        }
        heights.Sort();
        ReferenceZ = heights[heights.Count / 2];
        float side = MathF.Max(cell, 64f);
        Mins = new Vector3(lo.X - side, lo.Y - side, lo.Z);
        Maxs = new Vector3(hi.X + side, hi.Y + side, hi.Z + Headroom);
    }

    private readonly Vector2 _origin;

    /// <summary>Points on the floor, one per cell and storey.</summary>
    public IReadOnlyList<Vector3> Floor { get; }
    public float Cell { get; }

    /// <summary>The box around the floor, with the space above it.</summary>
    public Vector3 Mins { get; }
    public Vector3 Maxs { get; }

    /// <summary>The height half of the floor lies below.</summary>
    public float ReferenceZ { get; }

    /// <summary>The height above which geometry at this place is roof: nobody can stand on it or see it from below in a
    /// view from above. Infinite where no floor is near.</summary>
    public float RoofAbove(float x, float y)
    {
        float fx = (x - _origin.X) / Cell, fy = (y - _origin.Y) / Cell;
        if (fx < 0f || fy < 0f || fx >= _width || fy >= _height) return float.PositiveInfinity;
        float top = _top[(int)fy * _width + (int)fx];
        return float.IsNegativeInfinity(top) ? float.PositiveInfinity : top + Headroom;
    }

    public MinimapProjection Minimap(string map, float tilt = MinimapProjection.DefaultTilt, int imageSize = 1024) =>
        MinimapProjection.Fit(map, Mins, Maxs, ReferenceZ, tilt, imageSize);

    /// <summary>Walk the map. Null when it has no place to start from.</summary>
    public static PlayableSpace? Build(MapSpace space, CancellationToken cancel = default)
    {
        Vector3 size = space.Maxs - space.Mins;
        if (!(size.X > 0f && size.Y > 0f)) return null;
        float cell = MathF.Max(64f, MathF.Sqrt(size.X * size.Y / 20000f));
        int width = (int)(size.X / cell) + 1, height = (int)(size.Y / cell) + 1;

        var floor = new List<Vector3>();
        var seen = new HashSet<(int, int, int)>();
        var open = new Queue<Vector3>();

        void Reach(Vector3 at)
        {
            float gx = (at.X - space.Mins.X) / cell, gy = (at.Y - space.Mins.Y) / cell;
            if (gx < 0f || gy < 0f || gx >= width || gy >= height || floor.Count >= MaxCells) return;
            // Two visits to one column are the same floor when they are less than a player's height apart.
            int storey = (int)MathF.Floor(at.Z / 48f);
            var key = ((int)gx, (int)gy, storey);
            if (seen.Contains(key) || seen.Contains((key.Item1, key.Item2, storey - 1)) || seen.Contains((key.Item1, key.Item2, storey + 1))) return;
            seen.Add(key);
            floor.Add(at);
            open.Enqueue(at);
        }

        // Drop onto the floor below; no floor when the fall kills or ends in the sky.
        Vector3? Drop(Vector3 from)
        {
            TraceResult hit = space.Move(from, HullMins, HullMaxs, from - new Vector3(0f, 0f, size.Z + 64f));
            if (hit.StartSolid || hit.Fraction >= 1f || hit.PlaneNormal.Z < 0.7f
                || (hit.DpHitQ3SurfaceFlags & Collision.Q3SurfaceFlags.Sky) != 0
                || space.Deadly(hit.EndPos + new Vector3(0f, 0f, 8f)))
                return null;
            return hit.EndPos;
        }

        foreach (MapInterest i in space.Interests)
            if (i.Floor && Drop(i.Position) is { } at) Reach(at);
        foreach (Vector3 landing in space.Landings)
            if (Drop(landing) is { } at) Reach(at);

        ReadOnlySpan<Vector3> steps = [new(cell, 0f, 0f), new(-cell, 0f, 0f), new(0f, cell, 0f), new(0f, -cell, 0f)];
        while (open.TryDequeue(out Vector3 here))
        {
            cancel.ThrowIfCancellationRequested();
            foreach (Vector3 step in steps)
            {
                // First as a walker takes stairs, then as a jumper, who also clears the ramp a cell long.
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    float rise = attempt == 0 ? 24f : MathF.Max(72f, cell);
                    Vector3 low = here + new Vector3(0f, 0f, 1f), up = low + new Vector3(0f, 0f, rise);
                    TraceResult lift = space.Move(low, HullMins, HullMaxs, up);
                    if (lift.StartSolid) break;
                    TraceResult go = space.Move(lift.EndPos, HullMins, HullMaxs, lift.EndPos + step);
                    if (go.StartSolid || go.Fraction < 1f) continue;
                    if (Drop(go.EndPos) is { } at) Reach(at);
                    break;
                }
            }
        }
        return floor.Count == 0 ? null : new PlayableSpace(floor, cell, space.Mins, width, height);
    }

    private int Column(float offset, int count) => Math.Clamp((int)(offset / Cell), 0, count - 1);
}
