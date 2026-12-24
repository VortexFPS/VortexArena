using System.Numerics;
using System.Security.Cryptography;
using VortexArena.Formats;
using VortexArena.Formats.Lighting;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests;

/// <summary>The helpers that let decorating and lighting a large map skip work, against the plain way to do the same.</summary>
public sealed class LightReachTests
{
    private static LightTrace.Triangle[] Slab(float x0, float y0, float x1, float y1, float z) =>
    [
        new(new(x0, y0, z), new(x1, y0, z), new(x1, y1, z)),
        new(new(x0, y0, z), new(x1, y1, z), new(x0, y1, z)),
    ];

    private static VmapBrush Box(int id, int submodel = 0, float x = 0)
    {
        var brush = new VmapBrush { Id = id, SubmodelIndex = submodel, ContentFlags = 1 };
        foreach (var n in new[] { Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ })
            brush.Faces.Add(new VmapFace { Material = "textures/test/wall", ContentFlags = 1, Plane = new VmapPlane(n, 32 + n.X * x) });
        return brush;
    }

    private static readonly int[] Quad = [0, 1, 2, 0, 2, 3];
    private static Vector3[] Floor(float x0, float y0, float x1, float y1) => [new(x0, y0, 0), new(x1, y0, 0), new(x1, y1, 0), new(x0, y1, 0)];

    [Fact]
    public void SunFallsOnlyWhereNoRoofIsInTheWay()
    {
        var reach = new LightReach(Slab(-500, -500, 500, 500, 100), new Vector3(0, 0, 3));
        Vector3[] up = [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ];
        Assert.False(reach.Any(Floor(-400, -400, 400, 400), up, Quad), "under the roof");
        Assert.True(reach.Any(Floor(600, 0, 700, 100), up, Quad), "beside it");
        Assert.True(reach.Any(Floor(-400, -400, 560, 400), up, Quad), "only a strip looks out");
        Assert.True(reach.Any([.. Floor(600, 0, 700, 100).Reverse()], up, Quad), "wound the other way");
        Assert.False(reach.Any(Floor(600, 0, 700, 100), [.. up.Select(n => -n)], Quad), "faces away from the light");
        Assert.True(reach.Any(Floor(600, 0, 700, 100), null, Quad), "seen from both sides");
        Assert.False(reach.Any([], null, []));
    }

    [Fact]
    public void ADoorDoesNotKeepTheSunOut()
    {
        var doc = new VmapDocument();
        doc.Brushes.AddRange([Box(1), Box(2, 1, 200)]);
        var walls = LightReach.Walls(doc).ToArray();
        Assert.NotEmpty(walls);
        Assert.All(walls, t => Assert.InRange(t.A.X, -33, 33));
    }

    /// <summary>The floor under a lift was baked black, because the lift at rest stood over it.</summary>
    [Theory]
    [InlineData("func_door", false)]
    [InlineData("func_plat", false)]
    [InlineData("func_wall", true)]
    [InlineData("worldspawn", true)]
    public void OnlyWhatStandsStillCastsABakedShadow(string entity, bool casts)
    {
        var doc = new VmapDocument();
        // One part as an edited map lists it, and one as a compiled map does.
        doc.Brushes.AddRange([Box(1), Box(2, 0, 200), Box(3, 1, 400)]);
        var owner = new VmapEntity { ClassName = entity };
        owner.BrushIds.Add(2);
        owner.Fields["model"] = "*1";
        doc.Entities.Add(owner);
        var world = LightTrace.World(doc).ToArray();
        Assert.Contains(world, t => t.A.X < 100);
        Assert.Equal(casts, world.Any(t => t.A.X is > 100 and < 300));
        Assert.Equal(casts, world.Any(t => t.A.X > 300));
    }

    /// <summary>The tree gives the same nearest hit as looking at every triangle.</summary>
    [Fact]
    public void TheTreeFindsWhatEveryTriangleWouldGive()
    {
        var dice = new Random(5);
        Vector3 Spot(float size) => new((dice.NextSingle() - .5f) * size, (dice.NextSingle() - .5f) * size, (dice.NextSingle() - .5f) * size);
        var soup = Enumerable.Range(0, 700).Select(i => { var c = Spot(2000); return new LightTrace.Triangle(c, c + Spot(300), c + Spot(300), i); }).ToArray();
        var tree = new LightTrace(soup);
        int hits = 0;
        for (int i = 0; i < 1500; i++)
        {
            Vector3 from = Spot(2400), way = Vector3.Normalize(Spot(2));
            float far = 200 + 2000 * dice.NextSingle(), nearest = far;
            foreach (var t in soup)
                if (Meet(from, way, t) is { } d && d > .01f && d < nearest) nearest = d;
            bool found = tree.Trace(from, way, far, out var hit);
            // Hits at the very ends of the ray are a matter of rounding.
            if (nearest is < .1f || far - nearest is > 0 and < .1f) continue;
            Assert.Equal(nearest < far, found);
            Assert.Equal(found, tree.Blocked(from, way, far));
            if (!found) continue;
            Assert.InRange(hit.Distance, nearest - .05f, nearest + .05f);
            hits++;
        }
        Assert.InRange(hits, 100, 1400);

        static float? Meet(Vector3 from, Vector3 way, LightTrace.Triangle t)
        {
            Vector3 u = t.B - t.A, v = t.C - t.A, p = Vector3.Cross(way, v);
            double det = Vector3.Dot(u, p);
            if (Math.Abs(det) < 1e-6) return null;
            Vector3 s = from - t.A, q = Vector3.Cross(s, u);
            double a = Vector3.Dot(s, p) / det, b = Vector3.Dot(way, q) / det;
            return a < 0 || b < 0 || a + b > 1 ? null : (float)(Vector3.Dot(v, q) / det);
        }
    }

    [Fact]
    public void ManySmallValuesHashLikeOneLongOne()
    {
        var dice = new Random(3);
        using var gathered = new BufferedHash();
        for (int round = 0; round < 2; round++)
        {
            var all = new List<byte>();
            foreach (int size in new[] { 1, 4, 8191, 2, 0, 8192, 8193, 30_000, 5 }.Concat(Enumerable.Repeat(12, 3000)))
            {
                var part = new byte[size];
                dice.NextBytes(part);
                gathered.AppendData(part);
                all.AddRange(part);
            }
            Assert.Equal(SHA256.HashData([.. all]), gathered.GetHashAndReset());
        }
    }

    /// <summary>A brush keeps its outline until one of its planes changes, and nobody can spoil the kept one.</summary>
    [Fact]
    public void ABrushRedrawsItsOutlineAfterAnEdit()
    {
        VmapBrush brush = Box(1);
        static float Top(Vector3[][] outline) => outline.SelectMany(f => f).Max(p => p.Z);
        var first = VmapWinding.BuildBrushWindings(brush);
        Assert.Equal(32, Top(first), 3);
        first[4][0] = new(9999);
        Assert.Equal(32, Top(VmapWinding.BuildBrushWindings(brush)), 3);
        VmapWinding.BuildFaceWinding(brush, 4)[0] = new(9999);
        Assert.Equal(32, Top(VmapWinding.BuildBrushWindings(brush)), 3);

        brush.Faces[4].Plane = new VmapPlane(Vector3.UnitZ, 50);
        Assert.Equal(50, Top(VmapWinding.BuildBrushWindings(brush)), 3);
        Assert.Equal(50, Top([VmapWinding.BuildFaceWinding(brush, 4)]), 3);
        brush.Faces.Add(new VmapFace { Material = "m", Plane = new VmapPlane(Vector3.UnitZ, 40) });
        Assert.Equal(40, Top(VmapWinding.BuildBrushWindings(brush)), 3);
    }
}
