using System.Numerics;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests;

/// <summary>When a decorated or edited map may still use the visibility of the compiled map it came from.</summary>
public sealed class VmapCompiledVisibilityTests
{
    private const int Solid = 1, Water = 32, Translucent = 0x2000_0000;

    /// <summary>One box per entry of <paramref name="contents"/>, side by side.</summary>
    private static BspData Boxes(params int[] contents)
    {
        Vector3[] normals = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ];
        float Dist(int box, int side) => side == 0 ? box * 100 + 32.123456f : side == 1 ? 32.123456f - box * 100 : 32;
        return new BspData
        {
            Textures = [.. contents.Select((c, i) => new BspTexture($"textures/test/m{i}", 0, c))],
            Planes = [.. contents.SelectMany((_, b) => normals.Select((n, s) => new BspPlane(n, Dist(b, s))))],
            BrushSides = [.. contents.SelectMany((_, b) => normals.Select((_, s) => new BspBrushSide(b * 6 + s, b, -1)))],
            Brushes = [.. contents.Select((_, b) => new BspBrush(b * 6, 6, b))],
            Models = [new BspModel(new(-32), new(1000), 0, 0, 0, contents.Length)],
            Entities = [new Dictionary<string, string> { ["classname"] = "worldspawn" }],
        };
    }

    private static VmapDocument Import(BspData bsp) => BspToVmap.Import(bsp, "test", "maps/test.bsp", "aa");

    [Fact]
    public void PaintLampsAndNewBrushesOpenNoLineOfSight()
    {
        BspData bsp = Boxes(Solid, Solid);
        VmapDocument doc = VmapText.Read(VmapText.Write(Import(bsp)));
        Assert.True(VmapCompiledVisibility.StillHolds(doc, bsp), "read back from its file");

        foreach (VmapBrush brush in doc.Brushes)
            foreach (VmapFace face in brush.Faces)
                face.Material = "textures/decor/other";
        doc.Entities.Add(new VmapEntity { Id = 900, ClassName = "light" });
        VmapBrush added = VmapText.Read(VmapText.Write(doc)).Brushes[0];
        added.Id = 5000;
        doc.Brushes.Add(added);
        Assert.True(VmapCompiledVisibility.StillHolds(doc, bsp, _ => false));
    }

    [Fact]
    public void AWallThatWasMovedCutOrRemovedDoes()
    {
        BspData bsp = Boxes(Solid, Solid);

        VmapDocument removed = Import(bsp);
        removed.Brushes.RemoveAt(1);
        Assert.False(VmapCompiledVisibility.StillHolds(removed, bsp));

        VmapDocument moved = Import(bsp);
        VmapFace side = moved.Brushes[1].Faces[0];
        side.Plane = new VmapPlane(side.Plane.Normal, side.Plane.Dist - 1);
        Assert.False(VmapCompiledVisibility.StillHolds(moved, bsp));

        VmapDocument cut = Import(bsp);
        cut.Brushes[0].Faces.Add(new VmapFace { Material = "m", Plane = new VmapPlane(Vector3.Normalize(Vector3.One), 10) });
        Assert.False(VmapCompiledVisibility.StillHolds(cut, bsp));
    }

    [Fact]
    public void AWallThatBecameGlassPassableOrADoorDoesToo()
    {
        BspData bsp = Boxes(Solid, Solid);

        VmapDocument glass = Import(bsp);
        glass.Brushes[1].Faces[0].Material = "textures/test/glass";
        Assert.False(VmapCompiledVisibility.StillHolds(glass, bsp, m => m.EndsWith("glass")));
        Assert.True(VmapCompiledVisibility.StillHolds(glass, bsp, _ => false));
        Assert.False(VmapCompiledVisibility.StillHolds(glass, bsp), "nobody to ask");

        foreach (int contents in new[] { Water, Solid | Translucent, VmapBrush.NoContents })
        {
            VmapDocument passable = Import(bsp);
            passable.Brushes[1].ContentFlags = contents;
            Assert.False(VmapCompiledVisibility.StillHolds(passable, bsp));
        }

        VmapDocument door = Import(bsp);
        door.Entities.Add(new VmapEntity { Id = 900, ClassName = "func_door", BrushIds = { 2 } });
        Assert.False(VmapCompiledVisibility.StillHolds(door, bsp));
    }

    /// <summary>The compiler never counted on water or glass to block a view.</summary>
    [Fact]
    public void WaterAndGlassMayGo()
    {
        BspData bsp = Boxes(Solid, Water, Solid | Translucent);
        VmapDocument doc = Import(bsp);
        doc.Brushes.RemoveAll(b => b.Id != 1);
        Assert.True(VmapCompiledVisibility.StillHolds(doc, bsp));
    }

    [Fact]
    public void AMapDrawnFromScratchHasNone()
        => Assert.False(VmapCompiledVisibility.StillHolds(new VmapDocument(), Boxes(Solid)));
}
