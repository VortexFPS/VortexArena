using System.Numerics;
using System.Text;
using VortexArena.Formats.Lighting;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// A baked model cannot be selected, so it has to follow the invisible clip shape that stands for it: when that is
/// copied, moved, saved as a prefab, sent to another mapper, undone, or exported.
/// </summary>
public sealed class VmapMeshCarryTests
{
    private const string Rock = "textures/test/rock";
    private const int Clip = 1, Wall = 2, Door = 3;

    private static VmapBrush Box(int id, Vector3 lo, Vector3 hi, string material, int contents, int submodel = 0)
    {
        var brush = new VmapBrush
        {
            Id = id, ContentFlags = contents, SubmodelIndex = submodel, IsToolBrush = VmapBrush.IsToolMaterial(material),
        };
        for (int axis = 0; axis < 3; axis++)
            foreach (int sign in new[] { 1, -1 })
            {
                Vector3 n = default;
                n[axis] = sign;
                brush.Faces.Add(new VmapFace
                {
                    Plane = new VmapPlane(n, sign > 0 ? hi[axis] : -lo[axis]), Material = material,
                    Projection = VmapTexProjection.AxialFor(n), ContentFlags = contents,
                });
            }
        return brush;
    }

    private static VmapMesh Slope(int id, Vector3 at, int submodel = 0)
    {
        var mesh = new VmapMesh { Id = id, Material = Rock, ContentFlags = 1, SubmodelIndex = submodel };
        mesh.Positions.AddRange([at, at + new Vector3(0, 60, 0), at + new Vector3(60, 0, 60)]);
        Vector3 up = Vector3.Normalize(new Vector3(-1, 0, 1));
        mesh.Normals.AddRange([up, up, up]);
        mesh.Uvs.AddRange([new(0, .25f), new(0, 1), new(1, .25f)]);
        mesh.Indices.AddRange([0, 1, 2]);
        return mesh;
    }

    /// <summary>A rock in its clip shape, a wall with a plant that sticks out of it, and a door with a model on it.</summary>
    private static VmapDocument Map()
    {
        var doc = new VmapDocument();
        doc.Entities.Add(new VmapEntity { Id = 1, ClassName = "worldspawn", Fields = { ["classname"] = "worldspawn" } });
        doc.Brushes.Add(Box(Clip, Vector3.Zero, new Vector3(64), "textures/common/clip", 0x10000));
        doc.Brushes.Add(Box(Wall, new(200, 0, 0), new(264, 64, 64), "textures/test/wall", 1));
        doc.Brushes.Add(Box(Door, new(400, 0, 0), new(464, 64, 64), "textures/test/wall", 1, submodel: 1));
        doc.Entities.Add(new VmapEntity
        {
            Id = 2, ClassName = "func_door", BrushIds = { Door }, Fields = { ["classname"] = "func_door", ["model"] = "*1" },
        });
        doc.Meshes.Add(Slope(1, new(2, 2, 2)));
        doc.Meshes.Add(Slope(2, new(202, 2, 40)));
        doc.Meshes.Add(Slope(3, new(402, 2, 2), submodel: 1));
        return doc;
    }

    private static VmapSelection[] Selected(int id) => [VmapSelection.OfBrush(id)];

    private static void AssertWoundLikeItsNormal(VmapMesh mesh)
    {
        Vector3 a = mesh.Positions[mesh.Indices[0]], b = mesh.Positions[mesh.Indices[1]], c = mesh.Positions[mesh.Indices[2]];
        // Clockwise seen from outside, so the cross product points inwards.
        Assert.True(Vector3.Dot(Vector3.Cross(b - a, c - a), mesh.Normals[0]) < 0, "the triangle faces the other way");
    }

    [Fact]
    public void AModelBelongsToTheBrushesThatHoldItOrToItsDoor()
    {
        VmapDocument doc = Map();
        AssertWoundLikeItsNormal(doc.Meshes[0]);
        Assert.Equal([1], VmapMeshCarry.CarriedBy(doc, [Clip]).Select(m => m.Id));
        Assert.Empty(VmapMeshCarry.CarriedBy(doc, [Wall]));
        Assert.Equal([3], VmapMeshCarry.CarriedBy(doc, [Door]).Select(m => m.Id));
        Assert.Equal(1, VmapMeshCarry.LeftBehind(doc, [Wall]));
        Assert.Equal(0, VmapMeshCarry.LeftBehind(doc, [Clip]));
        Assert.Equal(1, VmapMeshCarry.LeftBehind(doc, [Clip, Wall, Door]));

        // With a ceiling over it the plant is in the room, and goes with it. A rock between two far walls does not.
        doc.Brushes.Add(Box(4, new(200, 0, 120), new(264, 64, 128), "textures/test/wall", 1));
        Assert.Equal([2], VmapMeshCarry.CarriedBy(doc, [Wall, 4]).Select(m => m.Id));
        doc.Brushes.Add(Box(5, new(-264, 0, 0), new(-200, 64, 64), "textures/test/wall", 1));
        Assert.Equal([2], VmapMeshCarry.CarriedBy(doc, [Wall, 4, 5]).Select(m => m.Id));
        Assert.Equal(1, VmapMeshCarry.LeftBehind(doc, [Wall, 4, 5]));
    }

    [Fact]
    public void EveryWayToMoveAClipShapeMovesItsModelAndUndoPutsItBack()
    {
        var turn = Matrix4x4.CreateRotationZ(MathF.PI / 2);
        var cases = new (string Name, Func<VmapDocument, IVmapOp?> Op, Func<Vector3, Vector3> Moved)[]
        {
            ("move", _ => new TranslateBrushesOp([Clip], new(8, 0, 16)), p => p + new Vector3(8, 0, 16)),
            ("move all", d => new MoveSelectionOp([Clip], [], [], new(8, 0, 16), false, d), p => p + new Vector3(8, 0, 16)),
            ("turn", _ => new RotateBrushesOp([Clip], new(32), Vector3.UnitZ, 90), p => Vector3.Transform(p - new Vector3(32), turn) + new Vector3(32)),
            ("scale", _ => new ScaleSelectionOp([Clip], [], default, new Vector3(2, 1, 1)), p => p * new Vector3(2, 1, 1)),
            ("mirror", d => VmapArrangeOps.BuildMirrorOp(d, Selected(Clip), 0), p => p with { X = 64 - p.X }),
            ("quarter", d => VmapArrangeOps.BuildTurn90Op(d, Selected(Clip), 2, clockwise: false), p => Vector3.Transform(p - new Vector3(32), turn) + new Vector3(32)),
        };
        foreach (var (name, build, moved) in cases)
        {
            var session = new VmapEditSession(Map());
            string before = VmapText.Write(session.Document);
            IVmapOp op = build(session.Document)!;
            // The other mapper gets the op as a line of text.
            VmapDocument peer = Map();
            Assert.True(session.Apply(op), name);
            Assert.True(VmapOpWire.Deserialize(VmapOpWire.SerializeAfterApply(op, session.Document)!, peer)!.Apply(peer), name);

            VmapMesh mesh = session.Document.FindMesh(1)!;
            for (int i = 0; i < 3; i++)
                Assert.True((moved(Map().Meshes[0].Positions[i]) - mesh.Positions[i]).Length() < .001f, $"{name}: vertex {i}");
            AssertWoundLikeItsNormal(mesh);
            Assert.Equal(Map().Meshes[1].Positions, session.Document.FindMesh(2)!.Positions);
            Assert.Equal(VmapText.Write(session.Document), VmapText.Write(peer));

            string after = VmapText.Write(session.Document);
            Assert.True(session.Undo());
            Assert.Contains(1, session.LastRestoredMeshIds);
            Assert.Equal(before, VmapText.Write(session.Document));
            Assert.True(session.Redo());
            Assert.Equal(after, VmapText.Write(session.Document));
        }
    }

    [Fact]
    public void DeletingAClipShapeDeletesItsModel()
    {
        var session = new VmapEditSession(Map());
        Assert.True(session.Apply(new DeleteBrushesOp([Clip])));
        Assert.Equal([2, 3], session.Document.Meshes.Select(m => m.Id));
        Assert.True(session.Undo());
        Assert.NotNull(session.Document.FindMesh(1));
        Assert.True(session.Redo());
        Assert.Null(session.Document.FindMesh(1));
    }

    [Fact]
    public void AnArrayRepeatsTheModel()
    {
        VmapDocument doc = Map();
        IVmapOp op = VmapArrangeOps.BuildArrayOp(doc, Selected(Clip), 3, 1, 1, new Vector3(100, 0, 0))!;
        Assert.True(op.Apply(doc));
        Assert.Equal([1, 2, 3, 4, 5], doc.Meshes.Select(m => m.Id));
        Assert.Equal(new Vector3(102, 2, 2), doc.Meshes[3].Positions[0]);
        Assert.Equal(new Vector3(202, 2, 2), doc.Meshes[4].Positions[0]);
    }

    /// <summary>The clipboard is also what a prefab is made of.</summary>
    [Fact]
    public void APasteBringsTheModelAndReachesTheOtherMapper()
    {
        var session = new VmapEditSession(Map());
        VmapDocument peer = Map();
        var clip = new VmapClipboard();
        Assert.Equal(1, clip.CopyFrom(session.Document, Selected(Clip)));
        Assert.Single(clip.Meshes);

        var op = new PasteOp(clip, clip.Pivot + new Vector3(0, 500, 0));
        Assert.True(session.Apply(op));
        int id = Assert.Single(op.CreatedMeshIds);
        Assert.Equal(4, id);
        Assert.Equal(new Vector3(2, 502, 2), session.Document.FindMesh(id)!.Positions[0]);
        Assert.True(VmapOpWire.Deserialize(VmapOpWire.SerializeAfterApply(op, session.Document)!, peer)!.Apply(peer));
        Assert.Equal(VmapText.Write(session.Document), VmapText.Write(peer));

        Assert.True(session.Undo());
        Assert.Null(session.Document.FindMesh(id));
        // An undo is sent as the state it led to.
        string line = VmapOpWire.Serialize(SetObjectsOp.Capture(session.Document, op.CreatedBrushIds, [], [], session.LastRestoredMeshIds))!;
        Assert.True(VmapOpWire.Deserialize(line, peer)!.Apply(peer));
        Assert.Equal(VmapText.Write(session.Document), VmapText.Write(peer));

        clip.CopyFrom(session.Document, Selected(Wall));
        Assert.Empty(clip.Meshes);
    }

    [Fact]
    public void ALineWithoutModelsReadsAsItDidBefore()
    {
        var op = new SetObjectsOp([], [], [], [4], [], []);
        string line = VmapOpWire.Serialize(op)!;
        Assert.DoesNotContain("meshes", line);
        Assert.Empty(((SetObjectsOp)VmapOpWire.Deserialize(line)!).Meshes);
    }

    [Fact]
    public void AnExportWritesTheModelsBesideTheMap()
    {
        VmapDocument doc = Map();
        Assert.Throws<InvalidDataException>(() => Q3MapSource.Export(doc));

        Q3MapSource.Result export = Q3MapSource.Export(doc, "pit");
        string map = Encoding.UTF8.GetString(export.Map);
        Assert.Equal(["maps/pit/world.ase", "maps/pit/part1.ase"], export.Models.Select(m => m.Path));
        Assert.Contains("\"model\" \"maps/pit/world.ase\"", map);
        Assert.Contains("func_door", Assert.Single(export.Warnings));
        Assert.DoesNotContain("\"target\"", map);

        string model = Encoding.UTF8.GetString(export.Models[0].Data);
        Assert.Contains("*MATERIAL_NAME \"textures/test/rock\"", model);
        Assert.Contains("*MESH_VERTEX 2 62 2 62\n", model);
        // q3map2 turns both round again as it reads: the corners of a triangle and the rows of a texture.
        Assert.Contains("*MESH_FACE 0: A: 2 B: 1 C: 0 ", model);
        Assert.Contains("*MESH_TVERT 0 0 0.75 0\n", model);
        Assert.Equal(2, model.Split("*GEOMOBJECT").Length - 1);
        Assert.Equal(model.Count(c => c == '{'), model.Count(c => c == '}'));

        doc.Entities[1].Fields["targetname"] = "gate";
        export = Q3MapSource.Export(doc, "pit");
        Assert.Empty(export.Warnings);
        Assert.Contains("\"target\" \"gate\"", Encoding.UTF8.GetString(export.Map));

        Assert.Throws<InvalidDataException>(() => Q3MapSource.Export(doc, new string('x', 60)));
    }
}
