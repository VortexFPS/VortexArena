using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Covers co-editing (phase E6): the op wire format and the server-authoritative apply path with per-brush
/// locks (design doc §11.7).
///
/// The property that matters is that an op means the same thing on both ends. A drag encoded on one machine
/// and applied on another must produce identical geometry — otherwise two mappers in a session slowly diverge
/// and neither can tell which one is looking at the real map.
/// </summary>
public class VmapCoEditTests
{
    private static VmapBrush Box(Vector3 mins, Vector3 maxs, int id = 1)
    {
        var b = new VmapBrush { Id = id, ContentFlags = 1 };
        void Face(Vector3 n, float d) => b.Faces.Add(new VmapFace
        {
            Plane = new VmapPlane(n, d),
            Material = "textures/test/wall",
            Projection = VmapTexProjection.AxialFor(n),
        });
        Face(new Vector3(1, 0, 0), maxs.X);
        Face(new Vector3(-1, 0, 0), -mins.X);
        Face(new Vector3(0, 1, 0), maxs.Y);
        Face(new Vector3(0, -1, 0), -mins.Y);
        Face(new Vector3(0, 0, 1), maxs.Z);
        Face(new Vector3(0, 0, -1), -mins.Z);
        return b;
    }

    private static VmapDocument DocWithBox(Vector3 mins, Vector3 maxs, int id = 1)
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(Box(mins, maxs, id));
        return doc;
    }

    private static VmapPatch FlatPatch(int id = 1, float half = 32f)
    {
        var p = new VmapPatch { Id = id, Width = 3, Height = 3, Material = "textures/test/curve" };
        for (int row = 0; row < 3; row++)
            for (int col = 0; col < 3; col++)
            {
                p.Controls.Add(new Vector3((col - 1) * half, (row - 1) * half, 0f));
                p.ControlUvs.Add(new Vector2(col * 0.5f, row * 0.5f));
            }
        return p;
    }

    // ---------------------------------------------------------------- wire round-trip

    /// <summary>
    /// One entry per replicable op. Re-encoding a decoded op has to give back the identical line: any field
    /// the codec forgot, truncated or rounded shows up as a mismatch here rather than as two mappers watching
    /// different maps.
    /// </summary>
    public static TheoryData<IVmapOp> WiredOps() => new()
    {
        new TranslateBrushesOp(new[] { 1, 7 }, new Vector3(64f, -32.5f, 8f)),
        new MoveFaceOp(3, 2, -17.25f),
        new MoveVerticesOp(5, new[] { new Vector3(1, 2, 3), new Vector3(4, 5, 6) }, new Vector3(0, 0, -12f)),
        new RotateBrushesOp(new[] { 2 }, new Vector3(16, 16, 0), new Vector3(0, 0, 1), 37.5f),
        new DeleteBrushesOp(new[] { 9, 10 }),
        new ScaleSelectionOp(new[] { 1, 2 }, new[] { 4 }, new Vector3(8, 8, 8), new Vector3(2f, 0.5f, 1.25f),
            textureLock: true, entityIds: new[] { 6 }),
        new RotateSelectionOp(new[] { 1 }, new[] { 3, 4 }, Vector3.Zero, new Vector3(0, 0, 1), -90f),
        new TranslatePatchesOp(new[] { 3 }, new Vector3(0f, 0f, 12.75f)),
        new DeletePatchesOp(new[] { 3, 5 }),
        new MovePatchControlOp(2, 4, new Vector3(0f, 0f, 33.5f)),
        new ModifyPatchOp(2, PatchOperation.InsertRows),
        new SetFaceMaterialOp(1, 2, "textures/exx/floor01"),
        new SetFaceProjectionOp(1, 0, new VmapTexProjection(
            new Vector3(0.015625f, 0f, 0f), new Vector3(0f, -0.015625f, 0f), 3.5f, -7.25f)),
        new SetFaceFlagsOp(1, 3, 0x4, 0x1),
        new BevelEdgeOp(1, new Vector3(0, 0, 64), new Vector3(64, 0, 64), 8f),
        new SnapBrushToGridOp(new[] { 1, 2, 3 }, 16f),
        new SetEntityKeyOp(5, "target", "door_1"),
        new MoveEntitiesOp(new[] { 5, 6 }, new Vector3(0f, 128f, 0f)),
        new MoveEntitiesOp(new[] { 5 }, new Vector3(0f, 64f, 0f), doc: null, textureLock: true),
        new TranslateBrushesOp(new[] { 1 }, new Vector3(8f, 0f, 0f), textureLock: true),
        new RotateBrushesOp(new[] { 2 }, new Vector3(16, 16, 0), new Vector3(0, 0, 1), 90f,
            textureLock: true),
        new RotateEntitiesOp(new[] { 5 }, new Vector3(64, 64, 0), 45f),
        new DeleteEntitiesOp(new[] { 7 }),
        new CreateBoxBrushOp(Vector3.Zero, new Vector3(64, 64, 64), "textures/test/wall"),
        new CreatePatchOp(PatchPrimitive.Cylinder, Vector3.Zero, new Vector3(64, 64, 128), "textures/test/curve", 9, 3),
        new CreateEntityOp("info_player_deathmatch", new Vector3(0, 0, 24)),
        new CreateBrushEntityOp("func_door", new[] { 1, 2 }, new[] { 3 },
            new Dictionary<string, string> { ["speed"] = "100", ["targetname"] = "big door" }),
        new DissolveBrushEntityOp(new[] { 4, 5 }),
        new ExtrudeFaceOp(1, 4, 32f),
        new ClipSelectionOp(new[] { 1, 2 }, new VmapPlane(new Vector3(1, 0, 0), 32f), ClipKeep.Both),
        new SubtractBrushesOp(3, new[] { 1, 2 }),
        new HollowBrushesOp(new[] { 1 }, 8f, outward: false),
        new HollowBrushesOp(new[] { 1, 2 }, 12.5f, outward: true),
        new MergeBrushesOp(new[] { 1, 2 }),
        new SetGroupOp("north wing", hidden: false, new[] { 1, 2 }, new[] { 3 }, new[] { 4 },
            doc: null, forcedId: 7),
        new SetGroupOp("hidden set", hidden: true, Array.Empty<int>(), Array.Empty<int>(),
            Array.Empty<int>(), doc: null, forcedId: 9),
        new CreateBlendMapOp(1, 4, 4f, forcedId: 3),
        new PaintBlendOp(3, 2, VmapPaintMode.Add,
            new[] { new Vector2(0.25f, 0.5f), new Vector2(0.375f, 0.625f) }, 0.125f, 0.75f, 0.5f),
        new SetBlendRegionOp(
            new[] { new VmapBlendRegion(3, 1, 2, 2, 2) }, new[] { new byte[2 * 2 * 4] }),
        new FreezeDecorPieceOp("room:1/module/3", "buttress", new AddObjectsOp(
            [Box(new Vector3(0, 0, 0), new Vector3(8, 16, 64), id: 9)], [], [])),
    };

    [Theory]
    [MemberData(nameof(WiredOps))]
    public void EveryWiredOp_RoundTripsThroughTheWire(IVmapOp op)
    {
        string? line = VmapOpWire.Serialize(op);
        Assert.NotNull(line);

        IVmapOp? decoded = VmapOpWire.Deserialize(line!);
        Assert.NotNull(decoded);
        Assert.Equal(op.GetType(), decoded!.GetType());
        Assert.Equal(op.Describe(), decoded.Describe());
        Assert.Equal(line, VmapOpWire.Serialize(decoded));
    }

    [Fact]
    public void AnEncodedDrag_AppliesIdenticallyOnAnotherDocument()
    {
        // The real co-editing invariant: same op, same starting geometry, same result on both machines.
        VmapDocument local = DocWithBox(new Vector3(0, 0, 0), new Vector3(64, 64, 64));
        VmapDocument remote = DocWithBox(new Vector3(0, 0, 0), new Vector3(64, 64, 64));

        var op = new MoveVerticesOp(1, new[] { new Vector3(64, 64, 64) }, new Vector3(-8f, 0f, -19.5f));
        Assert.True(op.Apply(local));

        IVmapOp? decoded = VmapOpWire.Deserialize(VmapOpWire.Serialize(op)!);
        Assert.True(decoded!.Apply(remote));

        Vector3[] a = VmapWinding.BrushPoints(local.Brushes[0]).OrderBy(Key).ToArray();
        Vector3[] b = VmapWinding.BrushPoints(remote.Brushes[0]).OrderBy(Key).ToArray();
        Assert.Equal(a.Length, b.Length);
        for (int i = 0; i < a.Length; i++)
            Assert.True((a[i] - b[i]).Length() < 1e-4f, $"geometry diverged at vertex {i}: {a[i]} vs {b[i]}");

        static float Key(Vector3 v) => v.X * 1e6f + v.Y * 1e3f + v.Z;
    }

    [Fact]
    public void MalformedAndUnknownLines_DecodeToNullRatherThanThrowing()
    {
        // A peer can send anything. Rejecting the op must never fault the session.
        foreach (string line in new[]
                 {
                     "", "   ", "face", "face 1", "wobble 1 2 3",
                     "move 2 1", "move notanumber 1 2 3", "verts 1 -5 0 0 0",
                     "rotate 1 1 0 0 0 0 0 1 notanangle",
                     "mkent 0 0 0 0", "mkent 0 0 0 0 cls 3 a b", "add 2 1 6",
                     "mkbent", "mkbent 0", "mkbent 0 1 1", "mkbent 0 1 1 0 cls", "entdissolve",
                     "csgsub", "csgsub 1", "csgsub 1 1", "csgsub 1 2 1", "csghollow",
                     "csghollow 1 1 8", "csghollow 1 1 notanumber 0 0", "csgmerge", "csgmerge 1",
                     "group", "group 1", "group 1 0", "group 1 0 name", "group 1 0 name 0 0",
                     "blendnew", "blendnew 1 1", "paint", "paint 1 0 0 1 1 1", "paint 1 9 0 1 1 1 0",
                     "paint 1 0 0 1 1 1 2 0.5", "blendset", "blendset 1", "blendset 1 3 0 0 2 2",
                     "add 1 1 1 1 0 0 0", "clip 1 1 1 0 0 0 0",
                 })
        {
            Assert.Null(VmapOpWire.Deserialize(line));
        }
    }

    [Fact]
    public void AHugeDeclaredCount_IsRejectedRatherThanAllocated()
    {
        // Every one of these declares a list far longer than the line that carries it. The obvious bounds
        // check — `at + count * stride > tok.Length` — OVERFLOWS for a large count, wraps negative, and sails
        // through the comparison, after which the count is used to size an array. A peer that picks the number
        // gets an out-of-memory abort out of it, which is a remote kill on the editing session.
        foreach (string line in new[]
                 {
                     "move 2147483647 1 2 3",                       // TryReadIds
                     "delete 2147483647",                           // TryReadIds
                     "verts 1 715827883 0 0 0 0 0 0",               // vertex array
                     "mkent 0 0 0 0 cls 1073741824 k v",            // entity field pairs
                     "add 2147483647",                              // brush list
                     "add 0 2147483647",                            // patch list
                     "add 0 0 2147483647",                          // entity list
                     "set 0 0 2147483647",                          // entity list
                     "add 0 1 1 2147483647 2147483647 0 0 t",       // patch cell count (Width*Height overflow)
                     "clip 2147483647 1 0 0 0 0",                   // touched-id list
                     "mkbent 0 2147483647",                         // brush list of a brush entity
                     "mkbent 0 0 2147483647",                       // its patch list
                     "mkbent 0 0 0 cls 1073741824 k v",             // its field pairs
                     "entdissolve 2147483647",                      // dissolve id list
                     "csgsub 1 2147483647",                         // carve target list
                     "csgsub 1 0 2147483647",                       // carve piece list
                     "csghollow 2147483647",                        // hollow source list
                     "csghollow 1 1 8 0 2147483647",                // hollow wall list
                     "csgmerge 2147483647",                         // merge id list
                     "group 1 0 n 2147483647",                      // group brush list
                     "group 1 0 n 0 2147483647",                    // group patch list
                     "group 1 0 n 0 0 2147483647",                  // group entity list
                     "paint 1 0 0 1 1 1 1073741824 0.5 0.5",        // paint sample pairs
                     "blendset 1073741824 3 0 0 1 1 AAAAAA==",      // blend region blocks
                     "blendset 1 3 0 0 65536 65536 AAAAAA==",
                 })
        {
            Assert.Null(VmapOpWire.Deserialize(line));
        }
    }

    [Fact]
    public void StringsWithSpacesAndEmptyValues_SurviveTheWire()
    {
        // Shader names and spawn values are user text. A space would split into two tokens and shift every
        // field after it; an empty value would vanish entirely, which is exactly what CLEARING a key is.
        var mat = new SetFaceMaterialOp(1, 0, "textures/my map/wall 01");
        var decodedMat = (SetFaceMaterialOp)VmapOpWire.Deserialize(VmapOpWire.Serialize(mat)!)!;
        Assert.Equal("textures/my map/wall 01", decodedMat.Material);

        var clear = new SetEntityKeyOp(5, "message", "");
        var decodedClear = (SetEntityKeyOp)VmapOpWire.Deserialize(VmapOpWire.Serialize(clear)!)!;
        Assert.Equal("message", decodedClear.Key);
        Assert.Equal("", decodedClear.Value);

        // A literal backslash must not decode as an escape of whatever follows it.
        var slash = new SetEntityKeyOp(5, "message", @"a\sb c");
        var decodedSlash = (SetEntityKeyOp)VmapOpWire.Deserialize(VmapOpWire.Serialize(slash)!)!;
        Assert.Equal(@"a\sb c", decodedSlash.Value);
    }

    // ---------------------------------------------------------------- the id handshake

    [Fact]
    public void ACreate_CarriesTheServerAssignedIdInItsEcho()
    {
        // A client asks for "a brush" (id 0). The server mints one and re-encodes; the echoed line names the
        // id, so every peer replaying it numbers the brush the same way.
        VmapDocument server = DocWithBox(Vector3.Zero, new Vector3(64, 64, 64));
        VmapDocument peer = DocWithBox(Vector3.Zero, new Vector3(64, 64, 64));

        string request = VmapOpWire.Serialize(
            new CreateBoxBrushOp(new Vector3(128, 0, 0), new Vector3(192, 64, 64), "textures/test/wall"))!;
        Assert.Contains("mkbrush 0 ", request);

        var op = (CreateBoxBrushOp)VmapOpWire.Deserialize(request)!;
        Assert.True(op.Apply(server));
        Assert.NotEqual(0, op.CreatedBrushId);

        string echo = VmapOpWire.SerializeAfterApply(op, server)!;
        Assert.Contains($"mkbrush {op.CreatedBrushId} ", echo);

        Assert.True(VmapOpWire.Deserialize(echo)!.Apply(peer));
        Assert.Equal(server.Brushes.Select(b => b.Id), peer.Brushes.Select(b => b.Id));
    }

    [Fact]
    public void ACreateReplayedTwice_LandsTheSameIdBothTimes()
    {
        // Undo then redo of a replicated create must not renumber the brush: an id that moved would leave every
        // later op in the journal pointing at the wrong solid.
        VmapDocument doc = DocWithBox(Vector3.Zero, new Vector3(64, 64, 64));
        var op = (CreateBoxBrushOp)VmapOpWire.Deserialize(
            "mkbrush 42 128 0 0 192 64 64 textures/test/wall")!;

        Assert.True(op.Apply(doc));
        Assert.Equal(42, op.CreatedBrushId);

        doc.Brushes.RemoveAll(b => b.Id == 42);
        Assert.True(op.Apply(doc));
        Assert.Equal(42, op.CreatedBrushId);
    }

    [Fact]
    public void ASplit_CarriesTheOffCutIdsSoBothSidesNumberThemAlike()
    {
        var server = new VmapDocument();
        server.Brushes.Add(Box(Vector3.Zero, new Vector3(64, 64, 64), id: 1));
        server.Brushes.Add(Box(new Vector3(0, 128, 0), new Vector3(64, 192, 64), id: 2));

        var peer = new VmapDocument();
        peer.Brushes.Add(Box(Vector3.Zero, new Vector3(64, 64, 64), id: 1));
        peer.Brushes.Add(Box(new Vector3(0, 128, 0), new Vector3(64, 192, 64), id: 2));

        var op = new ClipSelectionOp(new[] { 1, 2 }, new VmapPlane(new Vector3(1, 0, 0), 32f), ClipKeep.Both);
        Assert.True(op.Apply(server));
        Assert.Equal(2, op.CreatedBrushIds.Count);

        Assert.True(VmapOpWire.Deserialize(VmapOpWire.SerializeAfterApply(op, server)!)!.Apply(peer));
        Assert.Equal(server.Brushes.Select(b => b.Id).Order(), peer.Brushes.Select(b => b.Id).Order());
    }

    /// <summary>
    /// A carve mints one id per extra piece, and both machines have to number them identically or a later op
    /// naming "brush 7" means a different solid on each. Same handshake as a split; the piece count is just
    /// larger.
    /// </summary>
    [Fact]
    public void ACarve_CarriesThePieceIdsSoBothSidesNumberThemAlike()
    {
        static VmapDocument Fresh()
        {
            var d = new VmapDocument();
            d.Brushes.Add(Box(Vector3.Zero, new Vector3(64, 64, 64), id: 1));
            d.Brushes.Add(Box(new Vector3(16, 16, 16), new Vector3(48, 48, 48), id: 2));
            return d;
        }

        VmapDocument server = Fresh(), peer = Fresh();

        var op = new SubtractBrushesOp(2, new[] { 1 });
        Assert.True(op.Apply(server));
        Assert.NotEmpty(op.CreatedBrushIds);

        Assert.True(VmapOpWire.Deserialize(VmapOpWire.SerializeAfterApply(op, server)!)!.Apply(peer));
        Assert.Equal(server.Brushes.Select(b => b.Id).Order(), peer.Brushes.Select(b => b.Id).Order());
    }

    /// <summary>The same for a hollow, whose walls are minted the same way.</summary>
    [Fact]
    public void AHollow_CarriesTheWallIdsSoBothSidesNumberThemAlike()
    {
        static VmapDocument Fresh()
        {
            var d = new VmapDocument();
            d.Brushes.Add(Box(Vector3.Zero, new Vector3(64, 64, 64), id: 1));
            return d;
        }

        VmapDocument server = Fresh(), peer = Fresh();

        var op = new HollowBrushesOp(new[] { 1 }, 8f);
        Assert.True(op.Apply(server));
        Assert.Equal(5, op.CreatedBrushIds.Count);

        Assert.True(VmapOpWire.Deserialize(VmapOpWire.SerializeAfterApply(op, server)!)!.Apply(peer));
        Assert.Equal(server.Brushes.Select(b => b.Id).Order(), peer.Brushes.Select(b => b.Id).Order());
    }

    // ---------------------------------------------------------------- paste, as an add

    [Fact]
    public void APaste_ReplicatesAsItsResultRatherThanAsTheGesture()
    {
        // A paste's output is an arbitrary pile of geometry with freshly minted ids, so what crosses the wire
        // is the RESULT — these solids, these ids — not "run my clipboard against your document".
        var source = new VmapDocument();
        source.Brushes.Add(Box(Vector3.Zero, new Vector3(64, 64, 64), id: 1));
        source.Patches.Add(FlatPatch(id: 1));
        var door = new VmapEntity { Id = 1, ClassName = "func_door" };
        door.Fields["classname"] = "func_door";
        door.Fields["message"] = "the big door";
        door.BrushIds.Add(1);
        door.PatchIds.Add(1);
        source.Entities.Add(door);

        var clip = new VmapClipboard();
        Assert.Equal(3, clip.CopyFrom(source, new[]
        {
            VmapSelection.OfBrush(1), VmapSelection.OfPatch(1), VmapSelection.OfEntity(1),
        }));

        VmapDocument server = DocWithBox(new Vector3(-256, -256, -256), new Vector3(-192, -192, -192), id: 9);
        VmapDocument peer = DocWithBox(new Vector3(-256, -256, -256), new Vector3(-192, -192, -192), id: 9);

        var paste = new PasteOp(clip, new Vector3(512, 0, 0));
        Assert.True(paste.Apply(server));

        string echo = VmapOpWire.SerializeAfterApply(paste, server)!;
        Assert.StartsWith("add ", echo);
        Assert.True(VmapOpWire.Deserialize(echo)!.Apply(peer));

        Assert.Equal(server.Brushes.Select(b => b.Id), peer.Brushes.Select(b => b.Id));
        Assert.Equal(server.Patches.Select(p => p.Id), peer.Patches.Select(p => p.Id));
        Assert.Equal(server.Entities.Select(e => e.Id), peer.Entities.Select(e => e.Id));

        // Ownership travelled as indices, so the pasted door owns the PASTED geometry on both machines.
        VmapEntity pastedHere = server.Entities[^1], pastedThere = peer.Entities[^1];
        Assert.Equal(pastedHere.BrushIds, pastedThere.BrushIds);
        Assert.Equal(pastedHere.PatchIds, pastedThere.PatchIds);
        Assert.Equal("the big door", pastedThere.Fields["message"]);
        Assert.Equal("func_door", pastedThere.ClassName);

        // And the geometry itself, not just the numbering.
        Assert.True(VmapWinding.TryGetBounds(server.Brushes[^1], out Vector3 aMins, out _));
        Assert.True(VmapWinding.TryGetBounds(peer.Brushes[^1], out Vector3 bMins, out _));
        Assert.True((aMins - bMins).Length() < 1e-3f);
        Assert.Equal(server.Patches[^1].Controls, peer.Patches[^1].Controls);
    }

    [Fact]
    public void AGuestPaste_TravelsAsItsClipboardWithIdsLeftForTheServer()
    {
        // A guest has applied nothing, so it cannot capture a result out of its document the way the host does.
        // It describes the clipboard instead, ids at zero. Without this a guest simply cannot paste — PasteOp
        // has no wire verb of its own.
        var source = new VmapDocument();
        source.Brushes.Add(Box(Vector3.Zero, new Vector3(64, 64, 64), id: 1));
        source.Patches.Add(FlatPatch(id: 1));
        var door = new VmapEntity { Id = 1, ClassName = "func_door" };
        door.Fields["classname"] = "func_door";
        door.BrushIds.Add(1);
        door.PatchIds.Add(1);
        source.Entities.Add(door);

        var clip = new VmapClipboard();
        clip.CopyFrom(source, new[]
        {
            VmapSelection.OfBrush(1), VmapSelection.OfPatch(1), VmapSelection.OfEntity(1),
        });

        AddObjectsOp submitted = clip.ToAddObjects(new Vector3(512, 0, 0));
        Assert.All(submitted.Brushes, b => Assert.Equal(0, b.Id));
        Assert.All(submitted.Patches, p => Assert.Equal(0, p.Id));
        Assert.All(submitted.Entities, e => Assert.Equal(0, e.Id));

        // It survives the wire, and the SERVER's apply is what names everything.
        var decoded = (AddObjectsOp)VmapOpWire.Deserialize(VmapOpWire.Serialize(submitted)!)!;
        VmapDocument server = DocWithBox(Vector3.Zero, new Vector3(64, 64, 64), id: 9);
        Assert.True(decoded.Apply(server));

        Assert.Equal(2, server.Brushes.Count);
        Assert.NotEqual(0, server.Brushes[^1].Id);
        Assert.Single(server.Entities);

        // Ownership survived as indices.
        Assert.Equal(new[] { server.Brushes[^1].Id }, server.Entities[0].BrushIds);
        Assert.Equal(new[] { server.Patches[^1].Id }, server.Entities[0].PatchIds);

        // And it landed exactly where a host-side paste of the same clipboard would have put it — the property
        // that matters, and the one a hand-computed coordinate gets wrong (the pivot averages the box AND the
        // patch, not just the box).
        VmapDocument host = DocWithBox(Vector3.Zero, new Vector3(64, 64, 64), id: 9);
        Assert.True(new PasteOp(clip, new Vector3(512, 0, 0)).Apply(host));

        Assert.True(VmapWinding.TryGetBounds(server.Brushes[^1], out Vector3 guestMins, out _));
        Assert.True(VmapWinding.TryGetBounds(host.Brushes[^1], out Vector3 hostMins, out _));
        Assert.True((guestMins - hostMins).Length() < 1e-3f, $"{guestMins} vs {hostMins}");
        Assert.Equal(host.Patches[^1].Controls, server.Patches[^1].Controls);
    }

    [Fact]
    public void AnAddOp_RoundTripsEveryFaceAndControlPoint()
    {
        var doc = new VmapDocument();
        VmapBrush brush = Box(Vector3.Zero, new Vector3(64, 64, 64), id: 3);
        brush.Faces[0].SurfaceFlags = 0x8;
        brush.Faces[0].ContentFlags = 0x2;
        brush.Faces[0].Material = "textures/spaced name/wall";
        doc.Brushes.Add(brush);
        doc.Patches.Add(FlatPatch(id: 4));

        var add = AddObjectsOp.Capture(doc, new[] { 3 }, new[] { 4 }, Array.Empty<int>());
        var decoded = (AddObjectsOp)VmapOpWire.Deserialize(VmapOpWire.Serialize(add)!)!;

        Assert.Equal(VmapOpWire.Serialize(add), VmapOpWire.Serialize(decoded));
        Assert.Equal(0x8, decoded.Brushes[0].Faces[0].SurfaceFlags);
        Assert.Equal(0x2, decoded.Brushes[0].Faces[0].ContentFlags);
        Assert.Equal("textures/spaced name/wall", decoded.Brushes[0].Faces[0].Material);
        Assert.Equal(doc.Patches[0].Controls, decoded.Patches[0].Controls);
        Assert.Equal(doc.Patches[0].ControlUvs, decoded.Patches[0].ControlUvs);
    }

    // ---------------------------------------------------------------- undo, as a restored state

    [Fact]
    public void AnUndo_ReplicatesAsTheStateItPutBack()
    {
        // Undo restores a snapshot rather than replaying an inverse gesture, so there is no op to send. What
        // has to cross the wire is the outcome — or a co-editing session diverges the first time anyone
        // presses Ctrl+Z, which in a map editor is within the first minute.
        VmapDocument server = DocWithBox(Vector3.Zero, new Vector3(64, 64, 64));
        VmapDocument peer = DocWithBox(Vector3.Zero, new Vector3(64, 64, 64));

        var session = new VmapEditSession(server);
        SetObjectsOp? captured = null;
        session.Restored += (b, p, e, _) => captured = SetObjectsOp.Capture(server, b, p, e);

        var move = new TranslateBrushesOp(new[] { 1 }, new Vector3(0, 0, 128f));
        Assert.True(session.Apply(move));
        Assert.True(VmapOpWire.Deserialize(VmapOpWire.Serialize(move)!)!.Apply(peer));

        Assert.True(session.Undo());
        Assert.NotNull(captured);
        Assert.True(VmapOpWire.Deserialize(VmapOpWire.Serialize(captured!)!)!.Apply(peer));

        Assert.True(VmapWinding.TryGetBounds(server.Brushes[0], out Vector3 a, out _));
        Assert.True(VmapWinding.TryGetBounds(peer.Brushes[0], out Vector3 b2, out _));
        Assert.True((a - b2).Length() < 1e-3f, $"undo did not replicate: {a} vs {b2}");
    }

    [Fact]
    public void UndoingACreate_RemovesTheBrushOnTheReceiverToo()
    {
        // The other half of a restore: an id that no longer exists must be named, or the peer keeps a solid
        // the author has already taken back.
        VmapDocument server = DocWithBox(Vector3.Zero, new Vector3(64, 64, 64));
        VmapDocument peer = DocWithBox(Vector3.Zero, new Vector3(64, 64, 64));

        var session = new VmapEditSession(server);
        SetObjectsOp? captured = null;
        session.Restored += (b, p, e, _) => captured = SetObjectsOp.Capture(server, b, p, e);

        var create = new CreateBoxBrushOp(new Vector3(128, 0, 0), new Vector3(192, 64, 64), "t");
        Assert.True(session.Apply(create));
        Assert.True(VmapOpWire.Deserialize(VmapOpWire.SerializeAfterApply(create, server)!)!.Apply(peer));
        Assert.Equal(2, peer.Brushes.Count);

        Assert.True(session.Undo());
        Assert.True(VmapOpWire.Deserialize(VmapOpWire.Serialize(captured!)!)!.Apply(peer));

        Assert.Equal(server.Brushes.Select(x => x.Id), peer.Brushes.Select(x => x.Id));
        Assert.Single(peer.Brushes);
    }

    [Fact]
    public void ARestore_CarriesEntityFieldsAndOwnership()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(Box(Vector3.Zero, new Vector3(64, 64, 64), id: 1));
        doc.Patches.Add(FlatPatch(id: 2));
        var door = new VmapEntity { Id = 3, ClassName = "func_door" };
        door.Fields["classname"] = "func_door";
        door.Fields["message"] = "mind the gap";
        door.BrushIds.Add(1);
        door.PatchIds.Add(2);
        doc.Entities.Add(door);

        var op = SetObjectsOp.Capture(doc, new[] { 1 }, new[] { 2 }, new[] { 3, 99 });
        var decoded = (SetObjectsOp)VmapOpWire.Deserialize(VmapOpWire.Serialize(op)!)!;

        Assert.Equal(VmapOpWire.Serialize(op), VmapOpWire.Serialize(decoded));
        Assert.Equal(new[] { 99 }, decoded.RemovedEntityIds);       // id 99 was never in the document
        Assert.Equal("mind the gap", decoded.Entities[0].Fields["message"]);
        Assert.Equal(new[] { 1 }, decoded.Entities[0].BrushIds);
        Assert.Equal(new[] { 2 }, decoded.Entities[0].PatchIds);

        // And it applies onto a document that has drifted, putting every field back.
        var target = new VmapDocument();
        target.Brushes.Add(Box(new Vector3(500, 500, 500), new Vector3(564, 564, 564), id: 1));
        Assert.True(decoded.Apply(target));
        Assert.True(VmapWinding.TryGetBounds(target.Brushes[0], out Vector3 mins, out _));
        Assert.True(mins.Length() < 1e-3f);
        Assert.Single(target.Entities);
        Assert.Equal("func_door", target.Entities[0].ClassName);
    }

    // ---------------------------------------------------------------- locks

    [Fact]
    public void Locks_AreAllOrNothingAcrossTheTouchedSet()
    {
        var locks = new VmapEditLocks();

        Assert.True(locks.TryAcquire(clientId: 1, new[] { 10, 11 }));

        // Client 2 wants 11 and 12; 11 is taken, so it must get NEITHER — a partially-locked op could begin
        // and then be blocked halfway through its own touched set.
        Assert.False(locks.TryAcquire(clientId: 2, new[] { 11, 12 }));
        Assert.Null(locks.OwnerOf(12));

        Assert.True(locks.TryAcquire(clientId: 2, new[] { 12 }));
        Assert.Equal(2, locks.OwnerOf(12));
    }

    [Fact]
    public void Locks_AreReentrantForTheSameClientAndReleasedOnDisconnect()
    {
        var locks = new VmapEditLocks();

        Assert.True(locks.TryAcquire(1, new[] { 10 }));
        Assert.True(locks.TryAcquire(1, new[] { 10, 11 }));   // extending your own lock is fine
        Assert.True(locks.IsLockedByOther(clientId: 2, brushId: 10));
        Assert.False(locks.IsLockedByOther(clientId: 1, brushId: 10));

        locks.ReleaseAll(1);
        Assert.Equal(0, locks.LockedCount);
        Assert.True(locks.TryAcquire(2, new[] { 10, 11 }));
    }

    // ---------------------------------------------------------------- authoritative apply

    [Fact]
    public void Server_AppliesAValidOpAndReleasesTheLock()
    {
        VmapDocument doc = DocWithBox(new Vector3(0, 0, 0), new Vector3(64, 64, 64));
        var server = new VmapEditServer(new VmapEditSession(doc));

        Assert.Equal(VmapEditServer.Result.Applied,
            server.Submit(clientId: 1, VmapOpWire.Serialize(new MoveFaceOp(1, 0, 32f))!, out string? echo));
        Assert.NotNull(echo);

        Assert.True(VmapWinding.TryGetBounds(doc.Brushes[0], out _, out Vector3 maxs));
        Assert.Equal(96f, maxs.X, 3);

        // The lock is scoped to the edit it guarded; holding it past the commit would let a client that never
        // sends an explicit release own a brush forever.
        Assert.Equal(0, server.Locks.LockedCount);
    }

    [Fact]
    public void Server_RefusesAnOpOnABrushAnotherClientHolds()
    {
        VmapDocument doc = DocWithBox(new Vector3(0, 0, 0), new Vector3(64, 64, 64));
        var server = new VmapEditServer(new VmapEditSession(doc));

        Assert.True(server.Locks.TryAcquire(clientId: 2, new[] { 1 }));   // client 2 is mid-drag

        Assert.Equal(VmapEditServer.Result.Locked,
            server.Submit(clientId: 1, new MoveFaceOp(1, 0, 32f), out string? echo));
        Assert.Null(echo);
        Assert.True(VmapWinding.TryGetBounds(doc.Brushes[0], out _, out Vector3 maxs));
        Assert.Equal(64f, maxs.X, 3);   // untouched
    }

    [Fact]
    public void Server_ReportsRejectedForWellFormedButInvalidGeometry()
    {
        // A push that collapses the solid is not malformed and not locked — it is simply invalid, and the
        // sender needs to know the difference so it can roll back its optimistic local preview.
        VmapDocument doc = DocWithBox(new Vector3(0, 0, 0), new Vector3(64, 64, 64));
        var server = new VmapEditServer(new VmapEditSession(doc));

        Assert.Equal(VmapEditServer.Result.Rejected,
            server.Submit(clientId: 1, new MoveFaceOp(1, 0, -256f), out string? echo));
        Assert.Null(echo);
        Assert.Equal(0, server.Locks.LockedCount);
    }

    [Fact]
    public void Server_ReportsMalformedForGarbage()
    {
        VmapDocument doc = DocWithBox(new Vector3(0, 0, 0), new Vector3(64, 64, 64));
        var server = new VmapEditServer(new VmapEditSession(doc));

        Assert.Equal(VmapEditServer.Result.Malformed, server.Submit(clientId: 1, "not-an-op 1 2 3", out _));
    }

    [Fact]
    public void TwoClientsEditingDifferentBrushes_BothSucceed()
    {
        var doc = DocWithBox(new Vector3(0, 0, 0), new Vector3(64, 64, 64));
        VmapDocument second = DocWithBox(new Vector3(128, 0, 0), new Vector3(192, 64, 64), id: 2);
        doc.Brushes.Add(second.Brushes[0]);

        var server = new VmapEditServer(new VmapEditSession(doc));

        Assert.Equal(VmapEditServer.Result.Applied, server.Submit(1, new MoveFaceOp(1, 0, 16f), out _));
        Assert.Equal(VmapEditServer.Result.Applied, server.Submit(2, new MoveFaceOp(2, 0, 16f), out _));
    }

    [Fact]
    public void AReplicatedBrushEntityMove_IsUndoableOnTheReceiver()
    {
        // MoveEntitiesOp has to know which brushes an entity owns BEFORE it runs, so the journal can snapshot
        // them. Only the document knows that, so a decode without one applies the move and then cannot undo
        // the geometry half of it.
        var doc = new VmapDocument();
        doc.Brushes.Add(Box(Vector3.Zero, new Vector3(64, 64, 64), id: 1));
        var door = new VmapEntity { Id = 1, ClassName = "func_door" };
        door.Fields["classname"] = "func_door";
        door.BrushIds.Add(1);
        doc.Entities.Add(door);

        var session = new VmapEditSession(doc);
        IVmapOp? op = VmapOpWire.Deserialize(
            VmapOpWire.Serialize(new MoveEntitiesOp(new[] { 1 }, new Vector3(0, 0, 64f), doc))!, doc);

        Assert.True(session.Apply(op!));
        Assert.True(VmapWinding.TryGetBounds(doc.Brushes[0], out Vector3 moved, out _));
        Assert.Equal(64f, moved.Z, 3);

        Assert.True(session.Undo());
        Assert.True(VmapWinding.TryGetBounds(doc.Brushes[0], out Vector3 back, out _));
        Assert.Equal(0f, back.Z, 3);
    }

    // ---------------------------------------------------------------- join-time document snapshot handshake

    [Fact]
    public void VmapSnapshotWire_RoundTripsFullDocumentWithIdsDecorBlocksAndBlendMaps()
    {
        var doc = new VmapDocument();
        doc.Manifest.Name = "custom_coedit_arena";
        doc.Groups.Add(new VmapGroup { Id = 4, Name = "trims", Hidden = true });
        var b1 = Box(new Vector3(0, 0, 0), new Vector3(64, 64, 64), id: 10);
        b1.GroupId = 4;
        var b2 = Box(new Vector3(128, 0, 0), new Vector3(192, 64, 64), id: 42);
        doc.Brushes.Add(b1);
        doc.Brushes.Add(b2);
        doc.Patches.Add(FlatPatch(id: 7));

        var world = new VmapEntity { Id = 1, ClassName = "worldspawn" };
        world.Fields["classname"] = "worldspawn";
        world.Fields["message"] = "Snapshot Handshake Arena";
        var door = new VmapEntity { Id = 9, ClassName = "func_door" };
        door.Fields["classname"] = "func_door";
        door.BrushIds.Add(42);
        doc.Entities.Add(world);
        doc.Entities.Add(door);

        var blend = new VmapBlendMap
        {
            Id = 5,
            Width = 2,
            Height = 2,
            UnitsPerTexel = 8f,
            Texels = new byte[] { 10, 20, 30, 40, 50, 60, 70, 80, 90, 100, 110, 120, 130, 140, 150, 160 },
        };
        doc.BlendMaps.Add(blend);
        b1.Faces[0].BlendMapId = 5;

        ushort stone = doc.Blocks.InternMaterial("stone");
        doc.Blocks.SetCell(1, 2, 3, new BlockCell(stone, BlockShape.Pillar, 1));

        doc.Decor.Recipe.ThemeId = "brassworks";
        doc.Decor.Recipe.Seed = 77;
        doc.Decor.Recipe.PieceOverrides.Add(new DecorPieceOverride
        {
            PieceId = "room:6/trim/1",
            Removed = true,
        });
        doc.Decor.Recipe.PlacedPieces.Add(new DecorPlacedPiece
        {
            Id = "hand:1",
            KitId = "hanging_vines",
            Position = new Vector3(32, 32, 48),
            Normal = new Vector3(0, 0, -1),
            YawDeg = 45f,
            Scale = 1.25f,
            Seed = 9,
        });

        byte[] encoded = VmapSnapshotWire.Encode(doc);
        Assert.NotEmpty(encoded);

        VmapDocument? decoded = VmapSnapshotWire.Decode(encoded, out string? error);
        Assert.Null(error);
        Assert.NotNull(decoded);

        Assert.Equal("custom_coedit_arena", decoded!.Manifest.Name);
        Assert.Equal(new[] { 10, 42 }, decoded.Brushes.Select(b => b.Id).ToArray());
        Assert.Equal(43, decoded.NextBrushId());
        Assert.Equal(4, decoded.FindBrush(10)!.GroupId);
        Assert.Equal(5, decoded.FindBrush(10)!.Faces[0].BlendMapId);
        Assert.Equal(7, Assert.Single(decoded.Patches).Id);
        Assert.Equal(new[] { 1, 9 }, decoded.Entities.Select(e => e.Id).ToArray());
        Assert.Equal("Snapshot Handshake Arena", decoded.Entities[0].Fields["message"]);
        Assert.Equal(42, Assert.Single(decoded.Entities[1].BrushIds));
        Assert.Equal("trims", Assert.Single(decoded.Groups).Name);
        Assert.True(decoded.Groups[0].Hidden);
        Assert.Equal(blend.Texels, Assert.Single(decoded.BlendMaps).Texels);
        Assert.Equal("stone", decoded.Blocks.GetSnapshot(new BlockCoord(1, 2, 3)).Material);
        Assert.Equal(BlockShape.Pillar, decoded.Blocks.GetCell(1, 2, 3).Shape);
        Assert.Equal("brassworks", decoded.Decor.Recipe.ThemeId);
        Assert.Equal(77, decoded.Decor.Recipe.Seed);
        Assert.True(Assert.Single(decoded.Decor.Recipe.PieceOverrides).Removed);
        Assert.Equal("hanging_vines", Assert.Single(decoded.Decor.Recipe.PlacedPieces).KitId);
        Assert.Equal(1.25f, decoded.Decor.Recipe.PlacedPieces[0].Scale, 3);
    }

    [Fact]
    public void VmapSnapshotWire_MultiChunkAndSingleChunkReassembly_Succeeds()
    {
        var doc = new VmapDocument();
        for (int i = 1; i <= 25; i++)
            doc.Brushes.Add(Box(new Vector3(i * 96, 0, 0), new Vector3(i * 96 + 64, 64, 64), id: i));

        byte[] encoded = VmapSnapshotWire.Encode(doc);

        // Multi-chunk transfer (force small chunk size so we exercise first, middle, and final frames).
        var multi = new VmapSnapshotWire.Reassembler();
        byte[]? completed = null;
        int chunkCount = 0;
        foreach ((byte flags, int total, ReadOnlyMemory<byte> chunk) in VmapSnapshotWire.SplitChunks(encoded, chunkBytes: 64))
        {
            chunkCount++;
            Assert.True(multi.Feed(flags, total, chunk.Span, out completed, out string? feedError), feedError);
            if ((flags & VmapSnapshotWire.FlagMore) != 0)
            {
                Assert.Null(completed);
                Assert.True(multi.IsReceiving);
            }
        }
        Assert.True(chunkCount >= 3, $"expected multi-chunk transfer, got {chunkCount} chunk(s)");
        Assert.False(multi.IsReceiving);
        Assert.Equal(encoded, completed);

        VmapDocument? decoded = VmapSnapshotWire.Decode(completed!, out string? decodeError);
        Assert.Null(decodeError);
        Assert.Equal(25, decoded!.Brushes.Count);

        // Single-chunk transfer (FlagFirst only, no FlagMore).
        var single = new VmapSnapshotWire.Reassembler();
        (byte singleFlags, int singleTotal, ReadOnlyMemory<byte> singleChunk) =
            Assert.Single(VmapSnapshotWire.SplitChunks(encoded, chunkBytes: Math.Max(encoded.Length, 16)));
        Assert.Equal(VmapSnapshotWire.FlagFirst, singleFlags);
        Assert.True(single.Feed(singleFlags, singleTotal, singleChunk.Span, out byte[]? singleCompleted, out string? singleError), singleError);
        Assert.False(single.IsReceiving);
        Assert.Equal(encoded, singleCompleted);
    }

    [Fact]
    public void VmapSnapshotWire_MalformedAndOversizedStreams_AreRejectedCleanly()
    {
        var r = new VmapSnapshotWire.Reassembler();

        // Orphaned continuation chunk before any FlagFirst.
        Assert.False(r.Feed(0, 0, new byte[] { 1, 2 }, out _, out string? err));
        Assert.NotNull(err);
        Assert.False(r.IsReceiving);

        // Zero, negative, or oversized total size.
        Assert.False(r.Feed(VmapSnapshotWire.FlagFirst, 0, new byte[] { 1 }, out _, out _));
        Assert.False(r.Feed(VmapSnapshotWire.FlagFirst, -10, new byte[] { 1 }, out _, out _));
        Assert.False(r.Feed(VmapSnapshotWire.FlagFirst, VmapSnapshotWire.MaxCompressedBytes + 1, new byte[] { 1 }, out _, out _));

        // Empty chunk.
        Assert.False(r.Feed(VmapSnapshotWire.FlagFirst, 4, ReadOnlySpan<byte>.Empty, out _, out _));

        // Truncated stream (FlagMore cleared before declared total reached).
        Assert.False(r.Feed(VmapSnapshotWire.FlagFirst, 10, new byte[] { 1, 2, 3 }, out _, out _));
        Assert.False(r.IsReceiving);

        // FlagMore still set after exact declared total received.
        Assert.False(r.Feed((byte)(VmapSnapshotWire.FlagFirst | VmapSnapshotWire.FlagMore), 3, new byte[] { 1, 2, 3 }, out _, out _));
        Assert.False(r.IsReceiving);

        // Overflow past declared total on continuation chunk.
        Assert.True(r.Feed((byte)(VmapSnapshotWire.FlagFirst | VmapSnapshotWire.FlagMore), 4, new byte[] { 1, 2 }, out _, out _));
        Assert.False(r.Feed(0, 0, new byte[] { 3, 4, 5 }, out _, out _));
        Assert.False(r.IsReceiving);

        // Decode rejects empty and corrupt gzip payloads cleanly without throwing.
        Assert.Null(VmapSnapshotWire.Decode(ReadOnlySpan<byte>.Empty, out string? emptyErr));
        Assert.NotNull(emptyErr);
        Assert.Null(VmapSnapshotWire.Decode(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }, out string? corruptErr));
        Assert.NotNull(corruptErr);
    }

    [Fact]
    public void VmapSnapshotWire_MidSessionJoinWithTrailingOps_MatchesHostDocument()
    {
        // Simulate a host that already applied a style and converted a piece before a guest connects, then
        // applies two more edits while the snapshot is encoding off-thread. The guest decodes the snapshot
        // and replays the trailing ops: both documents must converge to identical IDs, bounds, and decor state.
        VmapDocument host = DocWithBox(Vector3.Zero, new Vector3(64, 64, 64), id: 1);
        var hostSession = new VmapEditSession(host);
        var hostServer = new VmapEditServer(hostSession);

        var preJoinCreate = new CreateBoxBrushOp(new Vector3(128, 0, 0), new Vector3(192, 64, 64), "textures/test/wall");
        Assert.Equal(VmapEditServer.Result.Applied, hostServer.Submit(1, preJoinCreate, out _));
        var preJoinFreeze = new FreezeDecorPieceOp("room:6/trim/1", "trim", new AddObjectsOp(
            [Box(new Vector3(256, 0, 0), new Vector3(272, 16, 64), id: 0)], [], []));
        Assert.Equal(VmapEditServer.Result.Applied, hostServer.Submit(1, preJoinFreeze, out _));

        // Capture snapshot at join time.
        byte[] snapshotBytes = VmapSnapshotWire.Encode(host);

        // Host performs concurrent edits while the snapshot encodes (recorded as trailingOps).
        var trailingOps = new List<string>();
        Assert.Equal(VmapEditServer.Result.Applied, hostServer.Submit(
            1, new CreateBoxBrushOp(new Vector3(320, 0, 0), new Vector3(384, 64, 64), "textures/test/wall"), out string? echo1));
        trailingOps.Add(echo1!);
        Assert.Equal(VmapEditServer.Result.Applied, hostServer.Submit(
            1, new TranslateBrushesOp(new[] { preJoinCreate.CreatedBrushId }, new Vector3(0, 32, 0)), out string? echo2));
        trailingOps.Add(echo2!);

        // Guest decodes snapshot and replays trailing ops in order.
        VmapDocument guest = VmapSnapshotWire.Decode(snapshotBytes, out string? decodeErr)!;
        Assert.Null(decodeErr);
        Assert.NotNull(guest);
        var guestSession = new VmapEditSession(guest);
        foreach (string line in trailingOps)
        {
            IVmapOp? op = VmapOpWire.Deserialize(line, guest);
            Assert.NotNull(op);
            Assert.True(guestSession.Apply(op!));
        }

        Assert.Equal(host.Brushes.Select(b => b.Id).Order(), guest.Brushes.Select(b => b.Id).Order());
        Assert.Equal(host.NextBrushId(), guest.NextBrushId());
        Assert.True(VmapWinding.TryGetBounds(host.FindBrush(preJoinCreate.CreatedBrushId)!, out Vector3 hMin, out Vector3 hMax));
        Assert.True(VmapWinding.TryGetBounds(guest.FindBrush(preJoinCreate.CreatedBrushId)!, out Vector3 gMin, out Vector3 gMax));
        Assert.True((hMin - gMin).Length() < 1e-4f);
        Assert.True((hMax - gMax).Length() < 1e-4f);
        Assert.Equal(
            host.Decor.Recipe.PieceOverrides.Select(o => (o.PieceId, o.Removed)),
            guest.Decor.Recipe.PieceOverrides.Select(o => (o.PieceId, o.Removed)));
    }

    // ---------------------------------------------------------------- guest-local undo / redo

    [Fact]
    public void GuestLocalUndo_UndoesOnlyThatGuestsEditsWithoutAffectingHostOrOtherGuests()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(Box(Vector3.Zero, new Vector3(64, 64, 64), id: 1));
        var session = new VmapEditSession(doc);
        using var server = new VmapEditServer(session);

        // Host moves brush 1 locally.
        Assert.True(session.Apply(new TranslateBrushesOp(new[] { 1 }, new Vector3(0, 0, 32))));

        // Guest 101 creates brush A and translates it.
        var g1Create = new CreateBoxBrushOp(new Vector3(128, 0, 0), new Vector3(192, 64, 64), "textures/test/wall");
        Assert.Equal(VmapEditServer.Result.Applied, server.Submit(101, g1Create, out _));
        int g1BrushId = g1Create.CreatedBrushId;
        Assert.Equal(VmapEditServer.Result.Applied,
            server.Submit(101, new TranslateBrushesOp(new[] { g1BrushId }, new Vector3(0, 64, 0)), out _));

        // Guest 202 creates brush B and translates it.
        var g2Create = new CreateBoxBrushOp(new Vector3(256, 0, 0), new Vector3(320, 64, 64), "textures/test/wall");
        Assert.Equal(VmapEditServer.Result.Applied, server.Submit(202, g2Create, out _));
        int g2BrushId = g2Create.CreatedBrushId;
        Assert.Equal(VmapEditServer.Result.Applied,
            server.Submit(202, new TranslateBrushesOp(new[] { g2BrushId }, new Vector3(0, -64, 0)), out _));

        // Host's own undo stack contains ONLY Host's edit (guests' ops did not pollute Host's stack).
        Assert.Equal(1, session.HistoryPosition);

        // Guest 101 undoes its translate, then its create — Host's brush 1 and Guest 202's brush B stay untouched.
        Assert.Equal(VmapEditServer.UndoResult.Applied, server.Undo(101, out _));
        Assert.True(VmapWinding.TryGetBounds(doc.FindBrush(g1BrushId)!, out Vector3 g1MinAfterUndo1, out _));
        Assert.Equal(0f, g1MinAfterUndo1.Y, 3);

        Assert.Equal(VmapEditServer.UndoResult.Applied, server.Undo(101, out _));
        Assert.Null(doc.FindBrush(g1BrushId));
        Assert.Equal(VmapEditServer.UndoResult.Empty, server.Undo(101, out _));

        // Host's brush 1 is still at Z=32 and Guest 202's brush B is still at Y=-64.
        Assert.True(VmapWinding.TryGetBounds(doc.FindBrush(1)!, out Vector3 b1Min, out _));
        Assert.Equal(32f, b1Min.Z, 3);
        Assert.True(VmapWinding.TryGetBounds(doc.FindBrush(g2BrushId)!, out Vector3 b2Min, out _));
        Assert.Equal(-64f, b2Min.Y, 3);

        // Guest 101 redoes both steps and gets brush A back at Y=64.
        Assert.Equal(VmapEditServer.UndoResult.Applied, server.Redo(101, out _));
        Assert.NotNull(doc.FindBrush(g1BrushId));
        Assert.Equal(VmapEditServer.UndoResult.Applied, server.Redo(101, out _));
        Assert.True(VmapWinding.TryGetBounds(doc.FindBrush(g1BrushId)!, out Vector3 g1MinAfterRedo2, out _));
        Assert.Equal(64f, g1MinAfterRedo2.Y, 3);
    }

    [Fact]
    public void GuestLocalUndo_ReplicatesRestoredStateToPeersAcrossUndoAndRedo()
    {
        VmapDocument hostDoc = DocWithBox(Vector3.Zero, new Vector3(64, 64, 64), id: 1);
        VmapDocument peerDoc = DocWithBox(Vector3.Zero, new Vector3(64, 64, 64), id: 1);

        var hostSession = new VmapEditSession(hostDoc);
        var peerSession = new VmapEditSession(peerDoc);
        using var server = new VmapEditServer(hostSession);

        var broadcasts = new List<string>();
        hostSession.Applied += op =>
        {
            if (VmapOpWire.SerializeAfterApply(op, hostDoc) is { } line)
                broadcasts.Add(line);
        };
        hostSession.Restored += (b, p, e, _) =>
        {
            var set = SetObjectsOp.Capture(hostDoc, b, p, e, hostSession.LastRestoredMeshIds);
            if (!set.IsEmpty && VmapOpWire.Serialize(set) is { } line)
                broadcasts.Add(line);
        };
        hostSession.DecorRestored += _ =>
        {
            var dec = new SetDecorStateOp(hostDoc.Decor);
            if (VmapOpWire.Serialize(dec) is { } line)
                broadcasts.Add(line);
        };

        void FlushToPeer()
        {
            foreach (string line in broadcasts)
            {
                IVmapOp? op = VmapOpWire.Deserialize(line, peerDoc);
                Assert.NotNull(op);
                Assert.True(peerSession.Apply(op!, recordInUndo: false));
            }
            broadcasts.Clear();
        }

        // Guest queues a box creation and a decoration freeze via the deferred queue.
        string createWire = VmapOpWire.Serialize(
            new CreateBoxBrushOp(new Vector3(128, 0, 0), new Vector3(192, 64, 64), "textures/test/wall"))!;
        string freezeWire = VmapOpWire.Serialize(new FreezeDecorPieceOp("room:6/trim/1", "trim",
            new AddObjectsOp([Box(new Vector3(256, 0, 0), new Vector3(272, 16, 64), id: 0)], [], [])))!;

        server.Enqueue(101, createWire);
        server.Enqueue(101, freezeWire);
        Assert.Equal(2, server.Drain());
        FlushToPeer();

        Assert.Equal(3, hostDoc.Brushes.Count);
        Assert.Equal(hostDoc.Brushes.Select(b => b.Id).Order(), peerDoc.Brushes.Select(b => b.Id).Order());
        Assert.Single(peerDoc.Decor.Recipe.PieceOverrides);
        Assert.False(peerSession.CanUndo);

        // Guest undoes the freeze, then redoes it via EnqueueUndo/EnqueueRedo.
        server.EnqueueUndo(101);
        Assert.Equal(1, server.Drain());
        FlushToPeer();
        Assert.Equal(2, hostDoc.Brushes.Count);
        Assert.Equal(hostDoc.Brushes.Select(b => b.Id).Order(), peerDoc.Brushes.Select(b => b.Id).Order());
        Assert.Empty(peerDoc.Decor.Recipe.PieceOverrides);

        server.EnqueueRedo(101);
        Assert.Equal(1, server.Drain());
        FlushToPeer();
        Assert.Equal(3, hostDoc.Brushes.Count);
        Assert.Equal(hostDoc.Brushes.Select(b => b.Id).Order(), peerDoc.Brushes.Select(b => b.Id).Order());
        Assert.Single(peerDoc.Decor.Recipe.PieceOverrides);
        Assert.False(peerSession.CanUndo);
    }

    [Fact]
    public void GuestLocalUndo_DetectsConflictWhenAnotherEditorModifiesSameObject()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(Box(Vector3.Zero, new Vector3(64, 64, 64), id: 1));
        doc.Brushes.Add(Box(new Vector3(128, 0, 0), new Vector3(192, 64, 64), id: 2));
        var session = new VmapEditSession(doc);
        using var server = new VmapEditServer(session);

        // Guest 101 moves brush 2 (earlier step), then moves brush 1 (top step).
        Assert.Equal(VmapEditServer.Result.Applied,
            server.Submit(101, new TranslateBrushesOp(new[] { 2 }, new Vector3(0, 32, 0)), out _));
        Assert.Equal(VmapEditServer.Result.Applied,
            server.Submit(101, new TranslateBrushesOp(new[] { 1 }, new Vector3(64, 0, 0)), out _));

        // Host now edits brush 1 locally.
        Assert.True(session.Apply(new TranslateBrushesOp(new[] { 1 }, new Vector3(128, 0, 0))));

        // Guest 101's undo of brush 1 must be refused as Conflict so Host's edit is never clobbered.
        string? notice = null;
        server.ClientNotice += (_, msg) => notice = msg;
        server.EnqueueUndo(101);
        Assert.Equal(0, server.Drain());
        Assert.NotNull(notice);
        Assert.Contains("another editor modified", notice!);

        Assert.True(VmapWinding.TryGetBounds(doc.FindBrush(1)!, out Vector3 b1Min, out _));
        Assert.Equal(192f, b1Min.X, 3);

        // Because the conflicted top step was dropped, Guest 101 can still undo its earlier non-conflicting edit on brush 2.
        Assert.Equal(VmapEditServer.UndoResult.Applied, server.Undo(101, out _));
        Assert.True(VmapWinding.TryGetBounds(doc.FindBrush(2)!, out Vector3 b2Min, out _));
        Assert.Equal(0f, b2Min.Y, 3);

        // Interleaved case: Guest edits brush 2 -> Host edits brush 2 -> Guest edits brush 2 again.
        // Guest can undo its latest edit (back to Host's position), then attempting to undo past Host's edit conflicts.
        Assert.Equal(VmapEditServer.Result.Applied,
            server.Submit(101, new TranslateBrushesOp(new[] { 2 }, new Vector3(0, 16, 0)), out _));
        Assert.True(session.Apply(new TranslateBrushesOp(new[] { 2 }, new Vector3(0, 32, 0))));
        Assert.Equal(VmapEditServer.Result.Applied,
            server.Submit(101, new TranslateBrushesOp(new[] { 2 }, new Vector3(0, 64, 0)), out _));

        Assert.Equal(VmapEditServer.UndoResult.Applied, server.Undo(101, out _));
        Assert.True(VmapWinding.TryGetBounds(doc.FindBrush(2)!, out Vector3 afterInterleavedUndo, out _));
        Assert.Equal(48f, afterInterleavedUndo.Y, 3); // 16 + 32 (Host's edit preserved!)

        Assert.Equal(VmapEditServer.UndoResult.Conflict, server.Undo(101, out _));
        Assert.True(VmapWinding.TryGetBounds(doc.FindBrush(2)!, out Vector3 stillHost, out _));
        Assert.Equal(48f, stillHost.Y, 3);
    }

    [Fact]
    public void GuestLocalUndo_RefusesLockedBrushWithoutDroppingStep()
    {
        VmapDocument doc = DocWithBox(Vector3.Zero, new Vector3(64, 64, 64), id: 1);
        var session = new VmapEditSession(doc);
        using var server = new VmapEditServer(session);

        Assert.Equal(VmapEditServer.Result.Applied,
            server.Submit(101, new TranslateBrushesOp(new[] { 1 }, new Vector3(64, 0, 0)), out _));

        Assert.True(server.Locks.TryAcquire(202, new[] { 1 }));
        Assert.Equal(VmapEditServer.UndoResult.Locked, server.Undo(101, out _));
        Assert.True(server.GetClientUndoState(101).CanUndo);

        server.Locks.ReleaseAll(202);
        Assert.Equal(VmapEditServer.UndoResult.Applied, server.Undo(101, out _));
        Assert.True(VmapWinding.TryGetBounds(doc.FindBrush(1)!, out Vector3 b1Min, out _));
        Assert.Equal(0f, b1Min.X, 3);
    }

    [Fact]
    public void GuestLocalUndo_BlocksOnDisjointCellsUndoIndependentlyWhileSameCellConflicts()
    {
        var doc = new VmapDocument();
        var session = new VmapEditSession(doc);
        using var server = new VmapEditServer(session);

        var c1 = new BlockCoord(1, 1, 1);
        var c2 = new BlockCoord(5, 5, 5);
        var c3 = new BlockCoord(2, 2, 2);

        Assert.Equal(VmapEditServer.Result.Applied,
            server.Submit(101, new SetBlockOp(c1, "stone", BlockShape.Block, 0), out _));
        Assert.True(session.Apply(new SetBlockOp(c2, "wood", BlockShape.Block, 0)));

        // Disjoint cell: Guest 101 undoes c1 cleanly while Host's c2 remains untouched.
        Assert.Equal(VmapEditServer.UndoResult.Applied, server.Undo(101, out _));
        Assert.True(doc.Blocks.GetCell(c1).IsEmpty);
        Assert.Equal("wood", doc.Blocks.GetSnapshot(c2).Material);

        // Same cell overwritten by Host: Guest 101's undo reports Conflict and preserves Host's block.
        Assert.Equal(VmapEditServer.Result.Applied,
            server.Submit(101, new SetBlockOp(c3, "stone", BlockShape.Block, 0), out _));
        Assert.True(session.Apply(new SetBlockOp(c3, "metal", BlockShape.Block, 0)));
        Assert.Equal(VmapEditServer.UndoResult.Conflict, server.Undo(101, out _));
        Assert.Equal("metal", doc.Blocks.GetSnapshot(c3).Material);
    }

    [Fact]
    public void GuestLocalUndo_EmitsClientUndoStateAndCleansUpOnRemoveClient()
    {
        VmapDocument doc = DocWithBox(Vector3.Zero, new Vector3(64, 64, 64), id: 1);
        var session = new VmapEditSession(doc);
        using var server = new VmapEditServer(session);

        var states = new List<VmapClientUndoState>();
        server.ClientUndoStateChanged += (cid, st) =>
        {
            if (cid == 101) states.Add(st);
        };

        Assert.Equal(VmapEditServer.Result.Applied,
            server.Submit(101, new TranslateBrushesOp(new[] { 1 }, new Vector3(32, 0, 0)), out _));
        Assert.Single(states);
        Assert.True(states[^1].CanUndo);
        Assert.False(states[^1].CanRedo);
        Assert.False(string.IsNullOrEmpty(states[^1].UndoLabel));

        Assert.Equal(VmapEditServer.UndoResult.Applied, server.Undo(101, out _));
        Assert.False(states[^1].CanUndo);
        Assert.True(states[^1].CanRedo);
        Assert.False(string.IsNullOrEmpty(states[^1].RedoLabel));

        server.EnqueueRemoveClient(101);
        server.Drain();
        VmapClientUndoState afterRemove = server.GetClientUndoState(101);
        Assert.False(afterRemove.CanUndo);
        Assert.False(afterRemove.CanRedo);

        Assert.True(VortexArena.Server.ClientCommandRegistry.IsClientCallable("editor_op"));
        Assert.True(VortexArena.Server.ClientCommandRegistry.IsClientCallable("editor_undo"));
        Assert.True(VortexArena.Server.ClientCommandRegistry.IsClientCallable("editor_redo"));
    }
}
