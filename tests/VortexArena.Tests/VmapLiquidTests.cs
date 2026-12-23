using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests;

public class VmapLiquidTests
{
    private const int Water = 32, Slime = 16, Lava = 8;

    private static VmapBrush Box(Vector3 min, Vector3 max, int contents)
    {
        var brush = new VmapBrush { ContentFlags = contents };
        foreach (var (normal, distance) in new[]
                 {
                     (Vector3.UnitX, max.X), (-Vector3.UnitX, -min.X), (Vector3.UnitY, max.Y),
                     (-Vector3.UnitY, -min.Y), (Vector3.UnitZ, max.Z), (-Vector3.UnitZ, -min.Z),
                 })
            brush.Faces.Add(new VmapFace { Plane = new VmapPlane(normal, distance), ContentFlags = contents, Projection = VmapTexProjection.AxialFor(normal) });
        return brush;
    }

    private static VmapDocument Document(params VmapBrush[] brushes)
    {
        var doc = new VmapDocument();
        doc.Brushes.AddRange(brushes);
        return doc;
    }

    [Fact]
    public void TouchingBrushesOfOneHeightAreOnePool()
    {
        List<LiquidPool> pools = LiquidPool.Find(Document(
            Box(new(0, 0, -64), new(256, 256, 0), Water),
            Box(new(256, 0, -32), new(512, 128, 0), Water),
            Box(new(512, 0, -32), new(600, 128, 24), Water),
            Box(new(2000, 0, -32), new(2100, 128, 0), Water)));

        Assert.Equal(3, pools.Count);
        Assert.Equal(2, pools[0].Rects.Count);
        Assert.Equal(new Vector3(0, 0, -64), pools[0].Min);
        Assert.Equal(new Vector3(512, 256, 0), pools[0].Max);
    }

    [Fact]
    public void KindFollowsTheContentsAndSolidBrushesAreNoLiquid()
    {
        List<LiquidPool> pools = LiquidPool.Find(Document(
            Box(new(0, 0, 0), new(64, 64, 64), Water),
            Box(new(0, 0, 0), new(64, 64, 64), Slime),
            Box(new(0, 0, 0), new(64, 64, 64), Lava),
            Box(new(0, 0, 0), new(64, 64, 64), Water | 1)));

        Assert.Equal(new[] { LiquidKind.Water, LiquidKind.Slime, LiquidKind.Lava },
            pools.Select(p => p.Kind).OrderBy(k => (int)k));
    }

    [Fact]
    public void RipplesAndCausticsTileWithoutASeam()
    {
        LiquidField field = LiquidField.Shared;
        const int N = LiquidField.Size;
        float Height(int x, int y) => (float)BitConverter.ToHalf(field.Ripples, (y * N + x) * 8 + 4);

        float inside = 0, across = 0;
        for (int i = 0; i < N; i++)
        {
            across = Math.Max(across, Math.Abs(Height(N - 1, i) - Height(0, i)));
            across = Math.Max(across, Math.Abs(Height(i, N - 1) - Height(i, 0)));
            for (int x = 1; x < N; x++) inside = Math.Max(inside, Math.Abs(Height(x, i) - Height(x - 1, i)));
        }
        Assert.InRange(across, 0, inside * 1.05f);
    }

    [Fact]
    public void CausticsMoveLightAroundWithoutMakingAny()
    {
        byte[] light = LiquidField.Shared.Caustics;
        for (int c = 0; c < 3; c++)
        {
            double[] v = Enumerable.Range(0, light.Length / 4).Select(i => light[i * 4 + c] / 63.75).OrderBy(x => x).ToArray();
            double mean = v.Average();
            Assert.InRange(mean, .97, 1.01);                    // what a thread gains, the floor beside it loses
            Assert.True(v[v.Length / 2] < mean - .03);          // most of the floor is dimmer than average
            Assert.InRange(v[v.Length * 99 / 100], 1.7, 3);     // and a few thin threads are far brighter
        }
    }
}
