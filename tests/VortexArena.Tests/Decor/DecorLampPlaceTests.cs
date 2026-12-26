using System.Numerics;
using VortexArena.Decor;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests.Decor;

/// <summary>Where a lamp has no business: under a platform over the void, on a block in a wall, and under water.</summary>
public class DecorLampPlaceTests
{
    private const string Plain = "textures/exx/base_wall01";

    private static void Box(VmapDocument doc, Vector3 min, Vector3 max, string material = Plain, int contents = 1)
    {
        var b = new VmapBrush { Id = doc.NextBrushId(), ContentFlags = contents };
        foreach (var (n, d) in new[] { (Vector3.UnitX, max.X), (-Vector3.UnitX, -min.X), (Vector3.UnitY, max.Y), (-Vector3.UnitY, -min.Y), (Vector3.UnitZ, max.Z), (-Vector3.UnitZ, -min.Z) })
            b.Faces.Add(new VmapFace { Plane = new VmapPlane(n, d), Material = material, Projection = VmapTexProjection.AxialFor(n), ContentFlags = contents, SurfaceFlags = material.Contains("sky") ? 4 : 0 });
        doc.Brushes.Add(b);
    }

    private static DecorSolution Solve(VmapDocument doc, string theme)
    {
        var e = new VmapEntity { Id = 1, ClassName = "info_player_deathmatch" };
        e.Fields["classname"] = e.ClassName;
        e.SetOrigin(new(160, 160, 32));
        doc.Entities.Add(e);
        var pack = DecorThemeCatalog.LoadFromDirectories([Path.Combine(TestPaths.RepoRoot, "data", "decor", "themes")]).Packs.Single(p => p.Id == theme);
        return DecorSolver.Solve(doc, MapInterpreter.Interpret(doc), pack);
    }

    private static VmapDocument Hall(float width = 1280, float height = 384)
    {
        var doc = new VmapDocument();
        Box(doc, new(-32, -32, -32), new(width + 32, width + 32, 0));
        Box(doc, new(-32, -32, height), new(width + 32, width + 32, height + 32));
        Box(doc, new(-32, -32, 0), new(0, width + 32, height));
        Box(doc, new(width, -32, 0), new(width + 32, width + 32, height));
        Box(doc, new(0, -32, 0), new(width, 0, height));
        Box(doc, new(0, width, 0), new(width, width + 32, height));
        return doc;
    }

    [Fact]
    public void ATorchHangsOnAPostAndNotOnABlockInACornerOrAtAWall()
    {
        var doc = Hall();
        Box(doc, new(608, 608, 0), new(672, 672, 384));
        // A block fills a corner, another is a low step at the wall.
        Box(doc, new(0, 0, 0), new(96, 96, 384));
        Box(doc, new(0, 600, 0), new(64, 664, 112));
        var torches = Solve(doc, "stone_keep").Pieces.Where(p => p.EmitsLight && p.AnchorKey.Contains(":pillar:")).ToArray();
        Assert.NotEmpty(torches);
        Assert.All(torches, t => Assert.InRange(t.AnchorPos.X, 600, 680));
        Assert.Single(torches.Select(t => t.AnchorPos.Z).Distinct());
    }

    [Fact]
    public void NoLampHangsUnderAPlatformOverTheVoid()
    {
        var doc = new VmapDocument();
        const string sky = "textures/skies/calm_sea";
        Box(doc, new(-1032, -1032, -1032), new(2312, 2312, -1000), sky);
        Box(doc, new(-1032, -1032, 1000), new(2312, 2312, 1032), sky);
        Box(doc, new(-1032, -1032, -1000), new(-1000, 2312, 1000), sky);
        Box(doc, new(2280, -1032, -1000), new(2312, 2312, 1000), sky);
        Box(doc, new(-1000, -1032, -1000), new(2280, -1000, 1000), sky);
        Box(doc, new(-1000, 2280, -1000), new(2280, 2312, 1000), sky);
        Box(doc, new(0, 0, -32), new(1280, 1280, 0));
        // A roof above half of it does have a floor to light.
        Box(doc, new(0, 0, 256), new(640, 1280, 288));
        var lamps = Solve(doc, "foundry").Pieces.Where(p => p.EmitsLight && p.AnchorKey.Contains(":ceilingcenter:")).ToArray();
        Assert.NotEmpty(lamps);
        Assert.All(lamps, l => Assert.InRange(l.AnchorPos.Z, 200, 260));
    }

    [Fact]
    public void NoLampHangsUnderWaterOrBehindAFall()
    {
        var dry = Solve(Hall(), "foundry").Pieces.Where(p => p.EmitsLight && MathF.Abs(p.AnchorNormal.Z) < .1f).ToArray();
        Assert.Contains(dry, l => l.AnchorPos.X < 40);
        var doc = Hall();
        Box(doc, new(64, 0, 0), new(80, 1280, 384), "textures/map_solarium/waterfall", 0x20);
        var wet = Solve(doc, "foundry").Pieces.Where(p => p.EmitsLight && MathF.Abs(p.AnchorNormal.Z) < .1f).ToArray();
        Assert.DoesNotContain(wet, l => l.AnchorPos.X < 40 && l.AnchorNormal.X > .9f);
        Assert.NotEmpty(wet);
    }
}
