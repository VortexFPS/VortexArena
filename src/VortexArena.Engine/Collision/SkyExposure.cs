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
        _liquid = new bool[width * height];
        Gap = new Half[width * height * 2];
        Array.Fill(Gap, NoGap);
    }

    public int Width { get; }
    public int Height { get; }

    /// <summary>Units per column.</summary>
    public float Cell { get; }

    /// <summary>Lowest x and y of the map.</summary>
    public Vector2 Origin { get; }

    /// <summary>Row by row: the height of the open ground, or of the roof over an indoor place.</summary>
    public float[] Top { get; }

    /// <summary>128 on level ground, more where water would collect, less where it would run off, but not less than
    /// <see cref="LeastLow"/>. 0 is open water, slime or lava, on which no puddle and no snow lies.</summary>
    public byte[] Low { get; }

    private bool[] _liquid;   // the topmost thing is water, slime or lava; only while the map is built

    /// <summary>Two heights per column: the lower side of whatever carries <see cref="Top"/>, and the next solid thing
    /// below that. The space between them is a room under a roof, or the opening of a door or a window.</summary>
    public Half[] Gap { get; }

    /// <summary>Stands for minus infinity in <see cref="Gap"/>.</summary>
    public static readonly Half NoGap = (Half)(-60000f);

    /// <summary>Smaller and smaller versions of <see cref="Top"/>, one after another, where each place holds the highest
    /// of those it stands for. The layout is that of a texture's mipmaps, without the full-size one.</summary>
    public float[] Peaks { get; private set; } = [];

    private (int Start, int Width, int Height)[] _levels = [];

    public const byte LeastLow = 64;

    /// <summary>True where the topmost thing is water, slime or lava.</summary>
    public bool IsLiquid(float x, float y) => ColumnAt(new Vector2(x, y)) is >= 0 and var at && Low[at] == 0;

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
        // From the top down, so that Pile meets the parts of a column in order.
        solids.Sort((a, b) => b.Maxs.Z.CompareTo(a.Maxs.Z));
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
                bool liquid = (b.Contents & SuperContents.Solid) == 0;
                map.Fill(b, from, to, (at, bottom, top) =>
                {
                    if (bottom < under[at])
                        map.Pile(at, bottom, MathF.Min(top, under[at]), liquid);
                });
            }
        });
        map.FindPeaks();
        map.FindLowGround(cancel);
        map._liquid = [];
        map.Measure(under, skies.Count > 0);
        map.FindGround(under);
        return map;
    }

    // Solid parts closer together than this count as one piece.
    private const float Seam = 2f;

    // Add one solid part to a column.
    private void Pile(int at, float bottom, float top, bool liquid)
    {
        float was = Top[at], none = (float)NoGap, eave = (float)Gap[at * 2], sill = (float)Gap[at * 2 + 1];
        if (was <= Nothing)
            eave = bottom;
        else if (bottom > was + Seam)
            (eave, sill) = (bottom, was);   // a new roof over everything so far
        else if (top >= eave - Seam)
            eave = MathF.Min(eave, bottom);
        else
            sill = MathF.Max(sill, top);
        // The roof has grown down to the floor of the gap: what lies below that floor is not known any more.
        if (sill > none && sill >= eave - Seam)
            eave = sill = none;
        Gap[at * 2] = (Half)MathF.Max(eave, none);
        Gap[at * 2 + 1] = (Half)MathF.Max(sill, none);
        // A solid floor exactly at the surface of the water is dry land.
        if (top > was || top == was && !liquid)
            _liquid[at] = liquid;
        Top[at] = MathF.Max(was, top);
    }

    private void FindPeaks()
    {
        var levels = new List<(int Start, int Width, int Height)>();
        int total = 0;
        for (int w = Width, h = Height; w > 1 || h > 1;)
        {
            w = System.Math.Max(1, w / 2);
            h = System.Math.Max(1, h / 2);
            levels.Add((total, w, h));
            total += w * h;
        }
        _levels = [.. levels];
        Peaks = new float[total];
        Array.Fill(Peaks, Nothing);
        ReadOnlySpan<float> from = Top;
        int fromWidth = Width, fromHeight = Height;
        foreach ((int start, int w, int h) in _levels)
        {
            Span<float> to = Peaks.AsSpan(start, w * h);
            for (int y = 0; y < fromHeight; y++)
            {
                // An odd last row or column joins the one before it.
                int row = System.Math.Min(y / 2, h - 1) * w;
                for (int x = 0; x < fromWidth; x++)
                {
                    ref float peak = ref to[row + System.Math.Min(x / 2, w - 1)];
                    peak = MathF.Max(peak, from[y * fromWidth + x]);
                }
            }
            from = to;
            (fromWidth, fromHeight) = (w, h);
        }
    }

    // The column at a place, or -1 outside the map.
    private int ColumnAt(Vector2 p)
    {
        int cx = (int)MathF.Floor((p.X - Origin.X) / Cell), cy = (int)MathF.Floor((p.Y - Origin.Y) / Cell);
        return (uint)cx < (uint)Width && (uint)cy < (uint)Height ? cy * Width + cx : -1;
    }

    // The highest point near a place. Level 0 is the column itself, and every further level is twice as wide.
    private float PeakAt(Vector2 p, int level)
    {
        int at = ColumnAt(p);
        if (at < 0)
            return Nothing;
        level = System.Math.Clamp(level, 0, _levels.Length);
        if (level == 0)
            return Top[at];
        (int start, int w, int h) = _levels[level - 1];
        return Peaks[start + System.Math.Min((at / Width) >> level, h - 1) * w + System.Math.Min((at % Width) >> level, w - 1)];
    }

    // How the path of slanted rain is followed. The shaders have the same numbers in weather_map.glsl.inc.
    internal const float ReachStraight = 0.04f, ReachNear = 8f, ReachFar = 640f, ReachIn = 10f;

    /// <summary>
    /// How much of the rain that falls at a slant arrives at a point, from 0 to 1. The path is followed back towards the
    /// wind: a wall or a roof in the way shelters the point, and rain that blows in under an eave or through a door
    /// reaches a little way inside. Without wind only the point's own column counts.
    /// </summary>
    /// <param name="slant">Units moved sideways for each unit fallen, in the direction the wind blows.</param>
    /// <param name="steps">Places looked at on the way. More of them find thin walls from farther away.</param>
    /// <param name="bias">Height that does not count as an obstacle.</param>
    public float RainReach(Vector3 p, Vector2 slant, int steps, float bias = 2f)
    {
        float slope = slant.Length();
        int own = ColumnAt(new Vector2(p.X, p.Y));
        // Close under a thin roof the slack would reach through it.
        bool covered = own >= 0 && (Top[own] > p.Z + bias || p.Z < (float)Gap[own * 2]);
        if (slope < ReachStraight)
            return covered ? 0f : 1f;
        Vector2 at = new(p.X, p.Y), upwind = slant / -slope;
        float lift = 1f / slope, reach = 1f, start = 0f;
        if (covered)
        {
            // Look for the way out from under the roof.
            float stride = MathF.Max(Cell, ReachIn);
            for (int i = 0; ; i++)
            {
                if (i > steps)
                    return 0f;
                start = stride * i;
                Vector2 q = at + upwind * start;
                float z = p.Z + start * lift;
                int column = ColumnAt(q);
                // Only open ground may stand a little higher. The same slack on a thin roof would let the rain through.
                if (column < 0 || Top[column] <= z + (Gap[column * 2] > NoGap ? 0f : bias))
                    break;
                reach = MathF.Min(reach, Smooth(0f, 6f, (float)Gap[column * 2] - z));
                if (reach < 0.01f || z < (float)Gap[column * 2 + 1] - bias)
                    return 0f;
            }
            reach *= 1f - Smooth(0.4f, 1f, start / (stride * steps));
        }
        float before = start, along = ReachNear, ratio = MathF.Pow(ReachFar / ReachNear, 1f / (steps - 1));
        for (int i = 0; i < steps; i++, along *= ratio)
        {
            float d = start + along, part = (d - before) * 0.25f, foot = p.Z + bias;
            if (Peaks.Length > 0 && foot + before * lift > Peaks[^1])
                break;
            // The blocks at both ends are as long as the step, so they miss nothing. Where they find something, short
            // steps say where it is.
            int level = (int)MathF.Ceiling(MathF.Log2(MathF.Max(part * 4f / Cell, 1f)));
            Vector2 next = at + upwind * d;
            bool leaves = ColumnAt(next) < 0;
            if (leaves || MathF.Max(PeakAt(next, level), PeakAt(at + upwind * before, level)) > foot + before * lift)
            {
                float over = Nothing;
                for (int k = 0; k <= 4; k++)
                {
                    float e = before + part * k;
                    over = MathF.Max(over, PeakAt(at + upwind * e, System.Math.Max(level - 2, 0)) - foot - e * lift);
                }
                reach = MathF.Min(reach, 1f - Smooth(0f, 3f + 0.15f * d * lift, over));
                if (reach < 0.01f)
                    return 0f;
            }
            if (leaves)
                break;
            before = d;
        }
        return reach;
    }

    internal static float Smooth(float from, float to, float x)
    {
        float t = System.Math.Clamp((x - from) / (to - from), 0f, 1f);
        return t * t * (3f - 2f * t);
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
                if (_liquid[y * Width + x])
                    continue;   // stays 0
                float here = Top[y * Width + x], sum = 0f;
                foreach ((int dx, int dy) in at)
                {
                    int nx = System.Math.Clamp(x + dx, 0, Width - 1), ny = System.Math.Clamp(y + dy, 0, Height - 1);
                    sum += System.Math.Clamp(Top[ny * Width + nx] - here, -20f, 20f);
                }
                Low[y * Width + x] = (byte)System.Math.Clamp(128f + sum * (127f / (16f * 12f)), LeastLow, 255f);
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
