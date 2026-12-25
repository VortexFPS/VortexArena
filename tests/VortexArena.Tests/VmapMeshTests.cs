using System.Numerics;
using VortexArena.Engine.Collision;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// The models q3map2 baked into a compiled map. They come back out of the <c>.bsp</c> as <see cref="VmapMesh"/>,
/// because no brush reproduces them: dropping them took the ground out of Warfare's pits.
/// </summary>
public class VmapMeshTests
{
    private const string Wall = "textures/test/wall", Rock = "textures/test/rock";

    [Fact]
    public void AModelIsKeptAndABrushesOwnFaceIsNot()
    {
        VmapDocument doc = BspToVmap.Import(Compiled(submodel: 0));

        VmapMesh mesh = Assert.Single(doc.Meshes);
        Assert.Equal(Rock, mesh.Material);
        Assert.Equal(0, mesh.SubmodelIndex);
        Assert.True(mesh.IsValid);
        Assert.Equal(3, mesh.Indices.Count);
        Assert.Contains(new Vector3(200, 0, 40), mesh.Positions);
        VmapSurface drawn = Assert.Single(VmapGeometryBuilder.BuildSurfaces(doc), s => s.Material == Rock);
        Assert.Equal(3, drawn.Indices.Count);
    }

    [Fact]
    public void AModelOnADoorTravelsWithTheDoor()
    {
        VmapDocument doc = BspToVmap.Import(Compiled(submodel: 1));
        var separate = MapEntityFilter.SplitEntitySubmodels(doc, null, name => name == "func_door");

        Assert.Equal([1], separate);
        var hidden = new VmapSurfaceOptions { HiddenSubmodels = separate, HiddenPatches = VmapSubmodels.PatchIds(doc, separate) };
        Assert.DoesNotContain(VmapGeometryBuilder.BuildSurfaces(doc, hidden), s => s.Material == Rock);
        (int index, VmapDocument part) = Assert.Single(VmapSubmodels.Extract(doc, separate));
        Assert.Equal(1, index);
        Assert.Contains(VmapGeometryBuilder.BuildSurfaces(part), s => s.Material == Rock);
        Assert.Empty(MapEntityFilter.SplitEntitySubmodels(doc, new HashSet<int> { 1 }, _ => true));
    }

    [Fact]
    public void AMeshSurvivesTheTextFormatAndCountsTowardsTheHash()
    {
        var doc = new VmapDocument();
        string without = VmapBuildCache.ComputeDocumentHash(doc);
        Assert.StartsWith("// vmap 3", VmapText.Write(doc));

        VmapMesh mesh = Grid(9);
        mesh.SubmodelIndex = 2;
        doc.Meshes.Add(mesh);
        string text = VmapText.Write(doc);
        Assert.StartsWith("// vmap 4", text);
        Assert.NotEqual(without, VmapBuildCache.ComputeDocumentHash(doc));

        VmapMesh read = Assert.Single(VmapText.Read(text).Meshes);
        Assert.Equal((mesh.Id, mesh.Material, mesh.SurfaceFlags, mesh.ContentFlags, mesh.SubmodelIndex),
            (read.Id, read.Material, read.SurfaceFlags, read.ContentFlags, read.SubmodelIndex));
        Assert.Equal(mesh.Positions, read.Positions);
        Assert.Equal(mesh.Normals, read.Normals);
        Assert.Equal(mesh.Uvs, read.Uvs);
        Assert.Equal(mesh.Indices, read.Indices);
    }

    [Theory]
    [InlineData("v 0 0 0 0 0 1 0 0\n", "outside a mesh")]
    [InlineData("t 0 1 2\n", "outside a mesh")]
    [InlineData("mat 0 \"a\"\nm 1 0 0 0 0\nv 0 0 0 0 0 1 0 0\nt 0 0\n", "three corners")]
    [InlineData("mat 0 \"a\"\nm 1 0 0 0 0\nv 0 0 0 0 0 1 0 0\nt 0 0 1\n", "not a vertex")]
    public void ABrokenMeshSaysWhatIsWrong(string records, string reason)
    {
        var ex = Assert.Throws<VortexArena.Formats.AssetParseException>(() => VmapText.Read("// vmap 4\n" + records));
        Assert.Contains(reason, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>An edit rebuilds only the cells it touched. They must hold the same triangles as a full build.</summary>
    [Fact]
    public void CellsTogetherHoldTheWholeMesh()
    {
        const float cell = 64f;
        var doc = new VmapDocument();
        doc.Meshes.Add(Grid(9));
        var whole = Triangles(VmapGeometryBuilder.BuildSurfaces(doc), _ => true);
        Assert.Equal(128, whole.Count);

        var cells = whole.Select(t => At((t.A + t.B + t.C) / 3f)).ToHashSet();
        Assert.True(cells.Count > 4);
        int seen = 0;
        foreach (var key in cells)
        {
            var part = Triangles(VmapGeometryBuilder.BuildSurfacesForCells(doc, new VmapSurfaceOptions(),
                new HashSet<(int X, int Y, int Z)> { key }, cell), _ => true);
            Assert.Equal(whole.Where(t => At((t.A + t.B + t.C) / 3f) == key).ToHashSet(), part.ToHashSet());
            seen += part.Count;
        }
        Assert.Equal(whole.Count, seen);

        static (int X, int Y, int Z) At(Vector3 p)
            => ((int)MathF.Floor(p.X / cell), (int)MathF.Floor(p.Y / cell), (int)MathF.Floor(p.Z / cell));
    }

    [Fact]
    public void AMapSavedWithoutItsModelsGetsThemBackOnce()
    {
        BspData bsp = Compiled(submodel: 0);
        VmapDocument saved = BspToVmap.Import(bsp, "test", "maps/test.bsp", "aa");
        saved.Meshes.Clear();
        saved.FormatVersion = 3;
        saved.Brushes.RemoveAll(b => b.Faces.Exists(f => f.Material == Wall)); // the mapper deleted the wall

        Assert.False(BspToVmap.RestoreMeshes(saved, bsp, "bb"), "a different build of the map");
        Assert.True(BspToVmap.RestoreMeshes(saved, bsp, "aa"));
        Assert.Equal(Rock, Assert.Single(saved.Meshes).Material); // and no ghost of the deleted wall

        saved.Meshes.Clear();
        VmapDocument reread = VmapText.Read(VmapText.Write(saved));
        Assert.False(BspToVmap.RestoreMeshes(reread, bsp), "models removed on purpose stay away");
        Assert.False(BspToVmap.NeedsMeshes(new VmapDocument { FormatVersion = 3 }), "never came from a .bsp");
    }

    [Fact]
    public void AnAutosaveCopyOfTheDocumentKeepsItsMeshes()
    {
        var doc = new VmapDocument();
        doc.Meshes.Add(Grid(4));
        VmapDocument copy = doc.Clone();
        Assert.Equal(VmapText.Write(doc), VmapText.Write(copy));
        copy.Meshes[0].Positions[0] += Vector3.One;
        Assert.NotEqual(doc.Meshes[0].Positions[0], copy.Meshes[0].Positions[0]);
    }

    private static List<(Vector3 A, Vector3 B, Vector3 C)> Triangles(IReadOnlyList<VmapSurface> surfaces, Func<VmapSurface, bool> pick)
    {
        var all = new List<(Vector3, Vector3, Vector3)>();
        foreach (VmapSurface s in surfaces.Where(pick))
            for (int i = 0; i + 2 < s.Indices.Count; i += 3)
                all.Add((s.Positions[s.Indices[i]], s.Positions[s.Indices[i + 1]], s.Positions[s.Indices[i + 2]]));
        return all;
    }

    private static VmapMesh Grid(int side)
    {
        var mesh = new VmapMesh { Id = 1, Material = Rock, SurfaceFlags = 8, ContentFlags = 1 };
        for (int y = 0; y < side; y++)
        for (int x = 0; x < side; x++)
        {
            mesh.Positions.Add(new Vector3(x * 24.5f, y * 24.5f, MathF.Sin(x + y) * 9f));
            mesh.Normals.Add(Vector3.UnitZ);
            mesh.Uvs.Add(new Vector2(x / 3f, y / 3f));
        }
        for (int y = 0; y + 1 < side; y++)
        for (int x = 0; x + 1 < side; x++)
        {
            int a = y * side + x;
            mesh.Indices.AddRange([a, a + side, a + 1, a + 1, a + side, a + side + 1]);
        }
        return mesh;
    }

    /// <summary>A 64-unit block with its top face compiled, and one loose triangle beside it.</summary>
    private static BspData Compiled(int submodel)
    {
        Vector3[] normals = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ];
        BspVertex V(float x, float y, float z) => new(new Vector3(x, y, z), default, default, Vector3.UnitZ, default);
        var model = new BspModel(new Vector3(-32), new Vector3(300), 0, 2, 0, 1);
        return new BspData
        {
            Textures = [new BspTexture(Wall, 0, 1), new BspTexture(Rock, 0, 1)],
            Planes = [.. normals.Select(n => new BspPlane(n, 32))],
            BrushSides = [.. normals.Select((_, i) => new BspBrushSide(i, 0, -1))],
            Brushes = [new BspBrush(0, 6, 0)],
            Vertices =
            [
                V(-32, -32, 32), V(-32, 32, 32), V(32, 32, 32), V(32, -32, 32),
                V(200, 0, 40), V(200, 60, 50), V(260, 0, 60),
            ],
            Triangles = [0, 1, 2, 0, 2, 3, 0, 1, 2],
            Faces =
            [
                new BspFace(0, -1, BspFaceType.Flat, 0, 4, 0, 6, -1, 0, 0),
                new BspFace(1, -1, BspFaceType.Mesh, 4, 3, 6, 3, -1, 0, 0),
            ],
            Models = submodel == 0 ? [model] : [new BspModel(default, default, 0, 0, 0, 0), model],
            Entities = submodel == 0 ? [new Dictionary<string, string> { ["classname"] = "worldspawn" }]
                : [new Dictionary<string, string> { ["classname"] = "worldspawn" },
                    new Dictionary<string, string> { ["classname"] = "func_door", ["model"] = "*1" }],
        };
    }
}
