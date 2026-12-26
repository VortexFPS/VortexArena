using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>What a liquid is made of. It follows the map's contents, never a theme: players read danger from it.</summary>
public enum LiquidKind { None, Water, Slime, Lava }

/// <summary>One body of liquid: brushes of the same kind that touch and share a surface height.</summary>
public sealed class LiquidPool
{
    private const int Lava = 8, Slime = 16, Water = 32, Solid = 1;

    public required LiquidKind Kind { get; init; }
    /// <summary>Height of the surface, in map units.</summary>
    public required float Top { get; init; }
    /// <summary>Bounds of each brush, largest first.</summary>
    public required IReadOnlyList<(Vector3 Min, Vector3 Max)> Rects { get; init; }
    public Vector3 Min => Rects.Aggregate(new Vector3(float.MaxValue), (v, r) => Vector3.Min(v, r.Min));
    public Vector3 Max => Rects.Aggregate(new Vector3(float.MinValue), (v, r) => Vector3.Max(v, r.Max));
    public float Area => Rects.Sum(r => (r.Max.X - r.Min.X) * (r.Max.Y - r.Min.Y));

    public static LiquidKind KindOf(int contents)
        => (contents & Solid) != 0 ? LiquidKind.None : (contents & Lava) != 0 ? LiquidKind.Lava
            : (contents & Slime) != 0 ? LiquidKind.Slime : (contents & Water) != 0 ? LiquidKind.Water : LiquidKind.None;

    public static List<LiquidPool> Find(VmapDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var brushes = new List<(LiquidKind Kind, Vector3 Min, Vector3 Max)>();
        foreach (VmapBrush brush in doc.Brushes)
        {
            LiquidKind kind = KindOf(brush.ContentFlags);
            if (kind == LiquidKind.None || brush.Faces.Count < 4) continue;
            Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
            foreach (Vector3[] winding in VmapWinding.BuildBrushWindings(brush))
            foreach (Vector3 p in winding)
            {
                lo = Vector3.Min(lo, p);
                hi = Vector3.Max(hi, p);
            }
            if (hi.X - lo.X > 1 && hi.Y - lo.Y > 1 && hi.Z - lo.Z > 1) brushes.Add((kind, lo, hi));
        }

        var parent = Enumerable.Range(0, brushes.Count).ToArray();
        int Root(int i) { while (parent[i] != i) i = parent[i]; return i; }
        for (int i = 0; i < brushes.Count; i++)
        for (int j = i + 1; j < brushes.Count; j++)
        {
            var (a, b) = (brushes[i], brushes[j]);
            if (a.Kind == b.Kind && Math.Abs(a.Max.Z - b.Max.Z) < 2 && a.Min.X <= b.Max.X + 2 && b.Min.X <= a.Max.X + 2 &&
                a.Min.Y <= b.Max.Y + 2 && b.Min.Y <= a.Max.Y + 2)
                parent[Root(j)] = Root(i);
        }
        return Enumerable.Range(0, brushes.Count).GroupBy(Root).Select(g => new LiquidPool
        {
            Kind = brushes[g.Key].Kind,
            Top = g.Max(i => brushes[i].Max.Z),
            Rects = g.Select(i => (brushes[i].Min, brushes[i].Max))
                .OrderByDescending(r => (r.Max.X - r.Min.X) * (r.Max.Y - r.Min.Y)).ToList(),
        }).OrderByDescending(p => p.Area).ToList();
    }
}
