using System.Numerics;
using VortexArena.Decor;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests.Decor;

/// <summary>Water lights the room it lies in, and a teleporter behind a sheet of water stays in sight.</summary>
public sealed class DecorWaterTests
{
    private const int Solid = 1, Water = 32, Sky = 4, NoDraw = 128;
    private const string Wall = "textures/exx/base_wall01", Rock = "textures/map/cliff_rock";

    private static VmapBrush Add(VmapDocument doc, int contents, string material, int flags, params (Vector3 Normal, float Dist)[] sides)
    {
        var b = new VmapBrush { Id = doc.NextBrushId(), ContentFlags = contents };
        foreach (var (n, d) in sides)
            b.Faces.Add(new VmapFace { Plane = new VmapPlane(n, d), Material = material, SurfaceFlags = flags, Projection = VmapTexProjection.AxialFor(n), ContentFlags = contents });
        doc.Brushes.Add(b);
        return b;
    }

    private static VmapBrush Box(VmapDocument doc, Vector3 min, Vector3 max, string material = Wall, int contents = Solid, int flags = 0) => Add(doc, contents, material, flags,
        (Vector3.UnitX, max.X), (-Vector3.UnitX, -min.X), (Vector3.UnitY, max.Y), (-Vector3.UnitY, -min.Y), (Vector3.UnitZ, max.Z), (-Vector3.UnitZ, -min.Z));

    /// <summary>A hall of 1024 by 768, 320 high, with a pool of 512 by 384 in its floor.</summary>
    private static VmapDocument Hall(bool open = false, string floor = Wall)
    {
        var doc = new VmapDocument();
        Box(doc, new(-32, -32, 320), new(1056, 800, 352), open ? "textures/skies/sky" : Wall, Solid, open ? Sky : 0);
        Box(doc, new(-32, -32, -128), new(0, 800, 320));
        Box(doc, new(1024, -32, -128), new(1056, 800, 320));
        Box(doc, new(0, -32, -128), new(1024, 0, 320));
        Box(doc, new(0, 768, -128), new(1024, 800, 320));
        Box(doc, new(0, 0, -128), new(1024, 768, -96), floor);
        Box(doc, new(0, 0, -96), new(1024, 192, 0), floor);
        Box(doc, new(0, 576, -96), new(1024, 768, 0), floor);
        Box(doc, new(0, 192, -96), new(256, 576, 0), floor);
        Box(doc, new(768, 192, -96), new(1024, 576, 0), floor);
        Box(doc, new(256, 192, -96), new(768, 576, -16), "textures/liquids_water/water1", Water);
        var start = new VmapEntity { Id = 1, ClassName = "info_player_deathmatch" };
        start.Fields["classname"] = start.ClassName;
        start.SetOrigin(new(100, 100, 40));
        doc.Entities.Add(start);
        return doc;
    }

    private static DecorSolution Solve(VmapDocument doc) => DecorSolver.Solve(doc, MapInterpreter.Interpret(doc), DecorThemeCatalog
        .LoadFromDirectories([Path.Combine(TestPaths.RepoRoot, "data", "decor", "themes")]).Packs.Single(p => p.Id == "cathedral"));

    [Fact]
    public void ASheetStandsUprightAndAPoolDoesNot()
    {
        var doc = Hall();
        Assert.Empty(DecorSolver.FindSheets(doc));
        var sheet = Box(doc, new(448, 740, 0), new(576, 752, 144), "textures/liquids_water/water1", Water);
        Assert.Equal([new(0, 1, 0), new(0, -1, 0)], DecorSolver.FindSheets(doc).Select(s => s.Out));
        // Only the front of it is drawn.
        foreach (var face in sheet.Faces) if (face.Plane.Normal.Y > -.5f) face.SurfaceFlags = NoDraw;
        var front = Assert.Single(DecorSolver.FindSheets(doc));
        Assert.Equal(new(0, -1, 0), front.Out);
        Assert.True(front.Holds(new(480, 752, 10), new(520, 768, 120)));
        // A frame around the sheet, and a pillar that runs past it, may stay.
        Assert.False(front.Holds(new(420, 752, 0), new(448, 768, 160)));
        Assert.False(front.Holds(new(480, 752, 0), new(520, 768, 320)));
    }

    [Fact]
    public void NothingIsPutUpBehindASheetOfWater()
    {
        var bare = Solve(Hall());
        var doc = Hall();
        Box(doc, new(448, 740, 0), new(576, 752, 144), "textures/liquids_water/water1", Water);
        var sheets = DecorSolver.FindSheets(doc);
        var solved = Solve(doc);
        Assert.NotEmpty(bare.Pieces);
        Assert.DoesNotContain(solved.Pieces, p => sheets.Any(s => s.Holds(p.BoundsMin, p.BoundsMax)));
        var light = Assert.Single(solved.Lights, l => l.LightId.StartsWith("light:sheet:"));
        Assert.Equal(DecorLightSourceKind.Liquid, light.SourceKind);
        Assert.InRange(light.Position.Y, 700, 740);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APoolLightsAHallButNotACourtyard(bool open)
    {
        var lights = Solve(Hall(open)).Lights.Where(l => l.SourceKind == DecorLightSourceKind.Liquid).ToArray();
        if (open) { Assert.Empty(lights); return; }
        Assert.InRange(lights.Length, 2, 8);
        Assert.All(lights, l =>
        {
            Assert.InRange(l.Position.X, 256, 768);
            Assert.InRange(l.Position.Y, 192, 576);
            Assert.InRange(l.Position.Z, -16, 40);
            Assert.InRange(l.Intensity, .3f, 2);
        });
        foreach (var a in lights)
            foreach (var b in lights)
                Assert.True(a == b || Vector3.Distance(a.Position, b.Position) >= 240, "two lights of one pool stand too close");
    }

    [Fact]
    public void WaterShinesInItsOwnColour()
    {
        var teal = DecorSolver.WaterLight(default);
        Assert.True(teal.Z > teal.X && teal.Y > teal.X);
        var red = DecorSolver.WaterLight(new(.2f, .02f, .02f));
        Assert.True(red.X > red.Y && red.X > .99f);
        // Pale enough that a grey rock beside it does not turn into a coloured one.
        Assert.True(red.Y > .4f);
    }

    /// <summary>A mapper sets a plain box of rock into a cave where a ledge is wanted. It was paved like a floor.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ABoxOfRockInACaveIsRock(bool cave)
    {
        var doc = Hall();
        // A leaning rock face along the wall, and a square block that stands in it or alone in the hall.
        var lean = Vector3.Normalize(new Vector3(.2f, -1, .5f));
        if (cave) Add(doc, Solid, Rock, 0, (Vector3.UnitX, 700), (-Vector3.UnitX, -300), (Vector3.UnitY, 768), (Vector3.UnitZ, 256), (-Vector3.UnitZ, 0), (lean, Vector3.Dot(lean, new(490, 640, 0))));
        Box(doc, new(420, 596, 0), new(560, 700, 60), Rock);
        var map = MapInterpreter.Interpret(doc);
        var top = Assert.Single(map.Surfaces, r => r.DominantMaterial == Rock && r.Normal.Z > .99f && MathF.Abs(r.BoundsMax.Z - 60) < 1);
        Assert.Equal(cave ? DecorMaterialSet.Rock : DecorMaterialSet.None, top.Ground);
    }
}
