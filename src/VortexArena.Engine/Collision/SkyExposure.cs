// Which places of a map lie open to the sky, as a height map seen from above. Rain, puddles, snow cover and the
// sound of weather all read this one map, so they agree on where a roof is.
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace VortexArena.Engine.Collision;

/// <summary>
/// For every column of the map: the height of the first solid thing below the sky. A point is out in the open when
/// it is not lower than that. Built from brushes, not from drawn surfaces, because the upper side of most ceilings
/// is never drawn.
/// </summary>
public sealed class SkyExposure
{
    /// <summary>Height of a column with nothing in it.</summary>
    public const float Nothing = -65536f;

    private SkyExposure(int width, int height, float cell, Vector2 origin)
    {
        Width = width;
        Height = height;
        Cell = cell;
        Origin = origin;
        Top = new float[width * height];
        Low = new byte[width * height];
    }

    public int Width { get; }
    public int Height { get; }

    /// <summary>Units per column.</summary>
    public float Cell { get; }

    /// <summary>Lowest x and y of the map.</summary>
    public Vector2 Origin { get; }

    /// <summary>Row by row: the height of the open ground, or of the roof over an indoor place.</summary>
    public float[] Top { get; }

    /// <summary>128 on level ground, more where water would collect, less where it would run off.</summary>
    public byte[] Low { get; }

    /// <summary>Height that nearly all open ground lies above. Ground fog starts here.</summary>
    public float Floor { get; private set; }

    /// <summary>Units per place of <see cref="Ground"/>.</summary>
    public const float GroundCell = 160f;

    /// <summary>A soft, coarse height map of the open ground. Mist lies on this, so that it follows high and low places.</summary>
    public float[] Ground { get; private set; } = [];

    public int GroundWidth { get; private set; }
    public int GroundHeight { get; private set; }

    /// <summary>Share of the columns that have sky above them and ground below it.</summary>
    public float OpenShare { get; private set; }

    /// <summary>Height of the open ground at a place. <see cref="Nothing"/> outside the map.</summary>
    public float TopAt(float x, float y)
    {
        int cx = (int)MathF.Floor((x - Origin.X) / Cell), cy = (int)MathF.Floor((y - Origin.Y) / Cell);
        return (uint)cx < (uint)Width && (uint)cy < (uint)Height ? Top[cy * Width + cx] : Nothing;
    }

    public bool IsOpen(Vector3 p) => p.Z > TopAt(p.X, p.Y) - 1f;

    /// <summary>Share of the ground within a distance that lies open, from 0 to 1. Used for the loudness of rain.</summary>
    public float OpenAround(Vector3 p, float radius)
    {
        int open = 0, all = 0;
        for (int ring = 0; ring < 3; ring++)
            for (int i = 0; i < 8; i++)
            {
                float a = (i + ring * 0.5f) * (MathF.PI / 4f), r = radius * (ring + 0.3f) / 2.3f;
                all++;
                if (p.Z + 48f > TopAt(p.X + MathF.Cos(a) * r, p.Y + MathF.Sin(a) * r))
                    open++;
            }
        return (float)open / all;
    }

    /// <summary>Build the map from the brushes of a level. Safe to call on a background thread.</summary>
    /// <param name="maxSize">Most columns along one side. Columns are never narrower than four units.</param>
    public static SkyExposure? Build(IReadOnlyList<Brush> brushes, int maxSize = 2048, CancellationToken cancel = default)
    {
        const int wanted = SuperContents.Solid | SuperContents.LiquidsMask;
        Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
        var solids = new List<Brush>();
        var skies = new List<Brush>();
        foreach (Brush b in brushes)
        {
            bool sky = IsSky(b);
            if (!sky && ((b.Contents & wanted) == 0 || IsInvisible(b)) || b.Points.Length < 3)
                continue;
            (sky ? skies : solids).Add(b);
            lo = Vector3.Min(lo, b.Mins);
            hi = Vector3.Max(hi, b.Maxs);
        }
        if (solids.Count == 0)
            return null;
        float cell = MathF.Max(4f, MathF.Max(hi.X - lo.X, hi.Y - lo.Y) / maxSize);
        int w = System.Math.Clamp((int)MathF.Ceiling((hi.X - lo.X) / cell), 1, maxSize);
        int h = System.Math.Clamp((int)MathF.Ceiling((hi.Y - lo.Y) / cell), 1, maxSize);
        var map = new SkyExposure(w, h, cell, new Vector2(lo.X, lo.Y));

        // The lower side of the highest sky in each column. Anything that starts above it is outside the level.
        var under = new float[w * h];
        Array.Fill(under, float.MaxValue);
        Array.Fill(map.Top, Nothing);
        var crown = new float[w * h];
        Array.Fill(crown, float.MinValue);
        // Bands of rows are independent, so they can run side by side.
        int bands = System.Math.Clamp(System.Environment.ProcessorCount / 2, 1, 8);
        Parallel.For(0, bands, new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = bands }, band =>
        {
            int from = h * band / bands, to = h * (band + 1) / bands;
            foreach (Brush b in skies)
            {
                cancel.ThrowIfCancellationRequested();
                map.Fill(b, from, to, (at, bottom, top) =>
                {
                    if (top <= crown[at])
                        return;
                    crown[at] = top;
                    under[at] = bottom;
                });
            }
            foreach (Brush b in solids)
            {
                cancel.ThrowIfCancellationRequested();
                map.Fill(b, from, to, (at, bottom, top) =>
                {
                    if (bottom < under[at])
                        map.Top[at] = MathF.Max(map.Top[at], MathF.Min(top, under[at]));
                });
            }
        });
        map.FindLowGround(cancel);
        map.Measure(under, skies.Count > 0);
        map.FindGround(under);
        return map;
    }

    // Weapon clip and the like: solid, but nothing to see. The game code knows them by the same three signs.
    private static bool IsInvisible(Brush b)
    {
        if ((b.Contents & (SuperContents.Opaque | SuperContents.LiquidsMask)) != 0 || b.IsTriangle || b.Sides.Length == 0)
            return false;
        foreach (BrushPlane side in b.Sides)
            if ((side.SurfaceFlags & Q3SurfaceFlags.NoDraw) == 0)
                return false;
        return true;
    }

    private static bool IsSky(Brush b)
    {
        if (((b.SurfaceFlags & Q3SurfaceFlags.Sky) | (b.Contents & SuperContents.Sky)) != 0)
            return true;
        foreach (BrushPlane side in b.Sides)
            if ((side.SurfaceFlags & Q3SurfaceFlags.Sky) != 0)
                return true;
        return false;
    }

    // Visit the columns a brush covers with the heights where the column enters and leaves it.
    private void Fill(Brush b, int fromRow, int toRow, Action<int, float, float> visit)
    {
        int x0 = System.Math.Max(0, (int)MathF.Floor((b.Mins.X - Origin.X) / Cell - 0.5f));
        int x1 = System.Math.Min(Width - 1, (int)MathF.Ceiling((b.Maxs.X - Origin.X) / Cell));
        int y0 = System.Math.Max(fromRow, (int)MathF.Floor((b.Mins.Y - Origin.Y) / Cell - 0.5f));
        int y1 = System.Math.Min(toRow - 1, (int)MathF.Ceiling((b.Maxs.Y - Origin.Y) / Cell));
        for (int cy = y0; cy <= y1; cy++)
        {
            float y = Origin.Y + (cy + 0.5f) * Cell;
            for (int cx = x0; cx <= x1; cx++)
            {
                float x = Origin.X + (cx + 0.5f) * Cell, top = b.Maxs.Z, bottom = b.Mins.Z;
                if (b.IsTriangle)
                {
                    if (!TriangleHeight(b.Points, x, y, out top))
                        continue;
                    bottom = top - 1f;
                }
                else
                {
                    bool inside = true;
                    foreach (BrushPlane s in b.Sides)
                    {
                        float left = s.Dist - s.Normal.X * x - s.Normal.Y * y;
                        if (s.Normal.Z > 1e-4f)
                            top = MathF.Min(top, left / s.Normal.Z);
                        else if (s.Normal.Z < -1e-4f)
                            bottom = MathF.Max(bottom, left / s.Normal.Z);
                        else if (left < -0.01f)
                        {
                            inside = false;
                            break;
                        }
                    }
                    if (!inside || top <= bottom)
                        continue;
                }
                visit(cy * Width + cx, bottom, top);
            }
        }
    }

    private static bool TriangleHeight(Vector3[] p, float x, float y, out float z)
    {
        z = 0f;
        float d = (p[1].Y - p[2].Y) * (p[0].X - p[2].X) + (p[2].X - p[1].X) * (p[0].Y - p[2].Y);
        if (MathF.Abs(d) < 1e-6f)
            return false;
        float a = ((p[1].Y - p[2].Y) * (x - p[2].X) + (p[2].X - p[1].X) * (y - p[2].Y)) / d;
        float b = ((p[2].Y - p[0].Y) * (x - p[2].X) + (p[0].X - p[2].X) * (y - p[2].Y)) / d;
        float c = 1f - a - b;
        if (a < 0f || b < 0f || c < 0f)
            return false;
        z = a * p[0].Z + b * p[1].Z + c * p[2].Z;
        return true;
    }

    // Compare each column with the ground around it. A wall beside it counts as higher, a drop as lower.
    private void FindLowGround(CancellationToken cancel)
    {
        Span<(int X, int Y)> ring = stackalloc (int, int)[16];
        for (int i = 0; i < 16; i++)
        {
            float a = i * (MathF.Tau / 16f), r = (i % 2 == 0 ? 44f : 104f) / Cell;
            ring[i] = ((int)MathF.Round(MathF.Cos(a) * r), (int)MathF.Round(MathF.Sin(a) * r));
        }
        (int X, int Y)[] at = ring.ToArray();
        Parallel.For(0, Height, new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = System.Math.Clamp(System.Environment.ProcessorCount / 2, 1, 8) }, y =>
        {
            for (int x = 0; x < Width; x++)
            {
                float here = Top[y * Width + x], sum = 0f;
                foreach ((int dx, int dy) in at)
                {
                    int nx = System.Math.Clamp(x + dx, 0, Width - 1), ny = System.Math.Clamp(y + dy, 0, Height - 1);
                    sum += System.Math.Clamp(Top[ny * Width + nx] - here, -20f, 20f);
                }
                Low[y * Width + x] = (byte)System.Math.Clamp(128f + sum * (127f / (16f * 12f)), 0f, 255f);
            }
        });
    }

    // For each coarse place the height that a quarter of its open columns lie below. Then the empty places take over
    // from their neighbours, and everything is made smooth.
    private void FindGround(float[] under)
    {
        int w = GroundWidth = System.Math.Max(2, (int)MathF.Ceiling(Width * Cell / GroundCell));
        int h = GroundHeight = System.Math.Max(2, (int)MathF.Ceiling(Height * Cell / GroundCell));
        var grid = new float[w * h];
        var heights = new List<float>();
        int step = System.Math.Max(1, (int)(GroundCell / Cell / 12f));
        for (int gy = 0; gy < h; gy++)
            for (int gx = 0; gx < w; gx++)
            {
                heights.Clear();
                int x1 = System.Math.Min(Width, (int)((gx + 1) * GroundCell / Cell)), y1 = System.Math.Min(Height, (int)((gy + 1) * GroundCell / Cell));
                for (int y = (int)(gy * GroundCell / Cell); y < y1; y += step)
                    for (int x = (int)(gx * GroundCell / Cell); x < x1; x += step)
                    {
                        float top = Top[y * Width + x];
                        // A wall that reaches the sky is no ground.
                        if (top > Nothing && top < under[y * Width + x] - 1f)
                            heights.Add(top);
                    }
                heights.Sort();
                grid[gy * w + gx] = heights.Count >= 6 ? heights[heights.Count / 4] : float.NaN;
            }
        var next = new float[w * h];
        for (int round = 0; round < w + h; round++)
        {
            bool missing = false;
            for (int i = 0; i < grid.Length; i++)
            {
                next[i] = grid[i];
                if (!float.IsNaN(grid[i]))
                    continue;
                float mean = Around(grid, w, h, i, 0f);
                missing |= float.IsNaN(mean);
                next[i] = mean;
            }
            (grid, next) = (next, grid);
            if (!missing)
                break;
        }
        for (int round = 0; round < 3; round++)
        {
            for (int i = 0; i < grid.Length; i++)
                next[i] = Around(grid, w, h, i, 2f);
            (grid, next) = (next, grid);
        }
        for (int i = 0; i < grid.Length; i++)
            if (float.IsNaN(grid[i]))
                grid[i] = Floor;
        Ground = grid;
    }

    // The mean of a place and the eight around it that are known.
    private static float Around(float[] grid, int w, int h, int i, float own)
    {
        float sum = 0f, weight = 0f;
        int cx = i % w, cy = i / w;
        for (int y = System.Math.Max(0, cy - 1); y <= System.Math.Min(h - 1, cy + 1); y++)
            for (int x = System.Math.Max(0, cx - 1); x <= System.Math.Min(w - 1, cx + 1); x++)
            {
                float v = grid[y * w + x], k = x == cx && y == cy ? own : 1f;
                if (float.IsNaN(v) || k == 0f)
                    continue;
                sum += v * k;
                weight += k;
            }
        return weight > 0f ? sum / weight : float.NaN;
    }

    private void Measure(float[] under, bool hasSky)
    {
        var heights = new List<float>();
        int all = 0, open = 0;
        for (int i = 0; i < Top.Length; i += 7)
        {
            all++;
            if (Top[i] <= Nothing || hasSky && under[i] == float.MaxValue)
                continue;
            open++;
            heights.Add(Top[i]);
        }
        heights.Sort();
        Floor = heights.Count > 0 ? heights[heights.Count / 12] : 0f;
        OpenShare = all > 0 ? (float)open / all : 0f;
    }
}
