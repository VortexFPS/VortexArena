using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests.Vmap;

/// <summary>
/// Unit tests for Phase 1 Map Editor QoL tools T13–T16:
/// <list type="bullet">
///   <item>T13: <see cref="VmapArrangeOps"/> (array, mirror with convex outward winding checks, turn 90°, drop to floor, align, distribute).</item>
///   <item>T14: <see cref="VmapSelectionQueries"/> (touching, inside, by material, by entity class) and <see cref="VmapVisibility"/> kind filters.</item>
///   <item>T15: <see cref="VmapEntityLinks"/> (directed links, ballistic jump-pad arc matching <see cref="Jumppads.CalculateVelocity"/>, ceiling/wall obstruction, single-op re-aim).</item>
///   <item>T16: <see cref="VmapTexTools"/> (copy/paste texture stamp + layers, align to edge, fit tiles, hide unseen buried faces).</item>
/// </list>
/// </summary>
public sealed class EditorToolsT13T16Tests
{
    private static VmapBrush MakeBox(
        Vector3 mins,
        Vector3 maxs,
        int id = 1,
        string material = "textures/test/wall",
        bool isDetail = false,
        int contentFlags = 1)
    {
        var b = new VmapBrush
        {
            Id = id,
            IsDetail = isDetail,
            ContentFlags = contentFlags,
        };
        void AddFace(Vector3 n, float d) => b.Faces.Add(new VmapFace
        {
            Plane = new VmapPlane(n, d),
            Material = material,
            Projection = VmapTexProjection.AxialFor(n),
            ContentFlags = contentFlags,
        });

        AddFace(new Vector3(1, 0, 0), maxs.X);
        AddFace(new Vector3(-1, 0, 0), -mins.X);
        AddFace(new Vector3(0, 1, 0), maxs.Y);
        AddFace(new Vector3(0, -1, 0), -mins.Y);
        AddFace(new Vector3(0, 0, 1), maxs.Z);
        AddFace(new Vector3(0, 0, -1), -mins.Z);
        b.IsToolBrush = b.ClassifyToolBrush();
        return b;
    }

    private static VmapBrush MakeWedge(Vector3 mins, Vector3 maxs, int id = 1, string material = "textures/test/ramp")
    {
        // Box with a diagonal bevel slicing off the (+X, +Z) upper corner so it is asymmetric along X and Z.
        VmapBrush b = MakeBox(mins, maxs, id, material);
        Vector3 diagNormal = Vector3.Normalize(new Vector3(1f, 0f, 1f));
        Vector3 mid = (mins + maxs) * 0.5f;
        b.Faces.Add(new VmapFace
        {
            Plane = new VmapPlane(diagNormal, Vector3.Dot(mid, diagNormal)),
            Material = material,
            Projection = VmapTexProjection.AxialFor(diagNormal),
            ContentFlags = 1,
        });
        return b;
    }

    private static VmapPatch MakePatch(int id, Vector3 center, float half = 32f, string material = "textures/test/curve")
    {
        var p = new VmapPatch { Id = id, Width = 3, Height = 3, Material = material };
        for (int row = 0; row < 3; row++)
        for (int col = 0; col < 3; col++)
        {
            float dx = (col - 1) * half;
            float dy = (row - 1) * half;
            // Slight arch on +X so mirroring is measurably asymmetric.
            float dz = col == 2 ? 16f : 0f;
            p.Controls.Add(center + new Vector3(dx, dy, dz));
            p.ControlUvs.Add(new Vector2(col * 0.5f, row * 0.5f));
        }
        return p;
    }

    private static VmapEntity MakePointEntity(int id, string className, Vector3 origin, float? angle = null)
    {
        var e = new VmapEntity { Id = id, ClassName = className };
        e.Fields["classname"] = className;
        e.SetOrigin(origin);
        if (angle.HasValue)
            e.Fields["angle"] = angle.Value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        return e;
    }

    private static void AssertAllWindingsOutwardCCW(VmapBrush brush)
    {
        Assert.True(VmapWinding.IsClosedConvex(brush), $"Brush #{brush.Id} must be closed convex.");
        Vector3[][] windings = VmapWinding.BuildBrushWindings(brush);
        int contributing = 0;
        for (int i = 0; i < windings.Length; i++)
        {
            Vector3[] w = windings[i];
            if (w.Length < 3)
                continue;
            contributing++;

            // Verify Newell normal of the polygon agrees with the face's outward plane normal.
            Assert.True(VmapEdit.TryFitPlane(w, out VmapPlane fitted));
            float dot = Vector3.Dot(fitted.Normal, brush.Faces[i].Plane.Normal);
            Assert.True(dot > 0.99f, $"Face {i} winding normal inverted (dot={dot:F4}).");
        }
        Assert.True(contributing >= 4);
    }

    // =============================================================================================
    //  T13 — Repeat & Arrange
    // =============================================================================================

    [Fact]
    public void T13_BuildArrayOp_CreatesGridCopiesWithFreshIdsAndSingleUndo()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(MakeBox(Vector3.Zero, new Vector3(32, 32, 32), id: 1));
        doc.Patches.Add(MakePatch(id: 1, center: new Vector3(16, 16, 48), half: 16f));
        doc.Entities.Add(MakePointEntity(id: 1, "light", new Vector3(16, 16, 64)));

        var doorBrush = MakeBox(new Vector3(0, 64, 0), new Vector3(32, 96, 64), id: 2);
        doc.Brushes.Add(doorBrush);
        var doorEnt = new VmapEntity { Id = 2, ClassName = "func_door" };
        doorEnt.Fields["classname"] = "func_door";
        doorEnt.BrushIds.Add(2);
        doc.Entities.Add(doorEnt);

        var session = new VmapEditSession(doc);
        var selection = new[]
        {
            VmapSelection.OfBrush(1),
            VmapSelection.OfPatch(1),
            VmapSelection.OfEntity(1),
            VmapSelection.OfBrush(2),
        };

        AddObjectsOp? op = VmapArrangeOps.BuildArrayOp(doc, selection, 2, 2, 1, new Vector3(128, 256, 0));
        Assert.NotNull(op);
        Assert.True(session.Apply(op!));

        // 2x2x1 = 4 total cells -> 3 new copies of each object.
        Assert.Equal(2 + 6, doc.Brushes.Count);
        Assert.Equal(1 + 3, doc.Patches.Count);
        Assert.Equal(2 + 6, doc.Entities.Count);

        // All IDs are unique.
        Assert.Equal(doc.Brushes.Count, doc.Brushes.Select(b => b.Id).Distinct().Count());
        Assert.Equal(doc.Patches.Count, doc.Patches.Select(p => p.Id).Distinct().Count());
        Assert.Equal(doc.Entities.Count, doc.Entities.Select(e => e.Id).Distinct().Count());

        // Check far corner (1, 1, 0) light origin = (16+128, 16+256, 64) = (144, 272, 64).
        Assert.Contains(doc.Entities, e => e.ClassName == "light"
            && (e.Origin() - new Vector3(144, 272, 64)).Length() < 0.01f);

        // Each cloned func_door owns a brand-new brush id distinct from brush #2.
        List<VmapEntity> clonedDoors = doc.Entities.Where(e => e.ClassName == "func_door" && e.Id != 2).ToList();
        Assert.Equal(3, clonedDoors.Count);
        foreach (VmapEntity cd in clonedDoors)
        {
            int ownedId = Assert.Single(cd.BrushIds);
            Assert.NotEqual(2, ownedId);
            Assert.NotNull(doc.FindBrush(ownedId));
        }

        // Single undo removes all arrayed copies cleanly.
        Assert.True(session.Undo());
        Assert.Equal(2, doc.Brushes.Count);
        Assert.Single(doc.Patches);
        Assert.Equal(2, doc.Entities.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void T13_BuildMirrorOp_PreservesConvexOutwardWindingsVolumeAndMirrorsFacing(int axis)
    {
        var doc = new VmapDocument();
        VmapBrush wedge = MakeWedge(new Vector3(0, 0, 0), new Vector3(64, 48, 64), id: 1);
        float origVolume = VmapWinding.Volume(wedge);
        doc.Brushes.Add(wedge);
        doc.Patches.Add(MakePatch(id: 1, center: new Vector3(32, 24, 0), half: 16f));
        doc.Entities.Add(MakePointEntity(id: 1, "info_player_deathmatch", new Vector3(48, 12, 24), angle: 30f));

        var session = new VmapEditSession(doc);
        var sel = new[]
        {
            VmapSelection.OfBrush(1),
            VmapSelection.OfPatch(1),
            VmapSelection.OfEntity(1),
        };

        SetObjectsOp? op = VmapArrangeOps.BuildMirrorOp(doc, sel, axis);
        Assert.NotNull(op);
        Assert.True(session.Apply(op!));

        VmapBrush mirrored = doc.FindBrush(1)!;
        AssertAllWindingsOutwardCCW(mirrored);
        // BaseWindingForPlane clips a 128k-unit quad in float32, so check tight relative volume parity (< 0.05%).
        Assert.InRange(MathF.Abs(VmapWinding.Volume(mirrored) - origVolume) / origVolume, 0f, 5e-4f);

        // Patch stays valid and its outward surface normal reflects (Z normal remains upward for X/Y mirror).
        VmapPatch mp = doc.FindPatch(1)!;
        Assert.True(mp.IsValid);
        Vector3 du = mp.Controls[1] - mp.Controls[0];
        Vector3 dv = mp.Controls[3] - mp.Controls[0];
        Vector3 patchNormal = Vector3.Cross(du, dv);
        if (axis is 0 or 1)
            Assert.True(patchNormal.Z > 0f, "Patch normal should stay upward after X/Y mirror.");

        // Entity angle reflected properly on X (180 - 30 = 150) and Y (360 - 30 = 330).
        VmapEntity me = doc.FindEntity(1)!;
        float newAngle = float.Parse(me.Fields["angle"], System.Globalization.CultureInfo.InvariantCulture);
        if (axis == 0) Assert.InRange(MathF.Abs(newAngle - 150f), 0f, 0.01f);
        if (axis == 1) Assert.InRange(MathF.Abs(newAngle - 330f), 0f, 0.01f);

        // Undo restores exact pre-mirror state.
        Assert.True(session.Undo());
        Assert.Equal("30", doc.FindEntity(1)!.Fields["angle"]);
        Assert.InRange(MathF.Abs(VmapWinding.Volume(doc.FindBrush(1)!) - origVolume), 0f, 1f);
    }

    [Fact]
    public void T13_BuildTurn90Op_RotatesBrushesPatchesAndEntityAnglesExactly()
    {
        var doc = new VmapDocument();
        // 128 wide along X, 32 deep along Y, 64 tall along Z.
        doc.Brushes.Add(MakeBox(new Vector3(0, 0, 0), new Vector3(128, 32, 64), id: 1));
        doc.Entities.Add(MakePointEntity(id: 1, "info_player_deathmatch", new Vector3(112, 16, 32), angle: 0f));

        var session = new VmapEditSession(doc);
        var sel = new[] { VmapSelection.OfBrush(1), VmapSelection.OfEntity(1) };

        SetObjectsOp? op = VmapArrangeOps.BuildTurn90Op(doc, sel, axis: 2, clockwise: true);
        Assert.NotNull(op);
        Assert.True(session.Apply(op!));

        VmapBrush rotated = doc.FindBrush(1)!;
        AssertAllWindingsOutwardCCW(rotated);
        Assert.True(VmapWinding.TryGetBounds(rotated, out Vector3 mins, out Vector3 maxs));
        Vector3 size = maxs - mins;
        // Swapped X/Y dimensions: 32 along X, 128 along Y, 64 along Z.
        Assert.InRange(MathF.Abs(size.X - 32f), 0f, 0.01f);
        Assert.InRange(MathF.Abs(size.Y - 128f), 0f, 0.01f);
        Assert.InRange(MathF.Abs(size.Z - 64f), 0f, 0.01f);

        // Angle 0° turned 90° CW around Z becomes 270°.
        Assert.Equal("270", doc.FindEntity(1)!.Fields["angle"]);

        // Three more CW turns complete a full 360° cycle back to 0° and original dimensions.
        for (int i = 0; i < 3; i++)
            Assert.True(session.Apply(VmapArrangeOps.BuildTurn90Op(doc, sel, axis: 2, clockwise: true)!));

        Assert.Equal("0", doc.FindEntity(1)!.Fields["angle"]);
        Assert.True(VmapWinding.TryGetBounds(doc.FindBrush(1)!, out mins, out maxs));
        Assert.InRange(MathF.Abs((maxs.X - mins.X) - 128f), 0f, 0.01f);
        Assert.InRange(MathF.Abs((maxs.Y - mins.Y) - 32f), 0f, 0.01f);
    }

    [Fact]
    public void T13_BuildDropToFloorOp_DropsBrushesAndEntitiesOntoHighestFloorIgnoringAdjacentWalls()
    {
        var doc = new VmapDocument();
        // Low floor: z in [-16, 0]
        doc.Brushes.Add(MakeBox(new Vector3(-256, -256, -16), new Vector3(256, 256, 0), id: 1));
        // Raised platform under crate #3: z in [0, 64]
        doc.Brushes.Add(MakeBox(new Vector3(0, 0, 0), new Vector3(96, 96, 64), id: 2));
        // Tall adjacent wall touching crate #3's -X edge (x in [-32, 0], z up to 300) — must NOT snag!
        doc.Brushes.Add(MakeBox(new Vector3(-32, 0, 0), new Vector3(0, 96, 300), id: 3));

        // Floating crate over raised platform: x in [0, 64], y in [16, 80], z in [200, 264]
        doc.Brushes.Add(MakeBox(new Vector3(0, 16, 200), new Vector3(64, 80, 264), id: 4));
        // Floating entity over low floor at (-128, -128, 150) — default DrawMins.Z = -8 so bottom is 142
        doc.Entities.Add(MakePointEntity(id: 1, "item_health_medium", new Vector3(-128, -128, 150)));

        var session = new VmapEditSession(doc);
        var sel = new[] { VmapSelection.OfBrush(4), VmapSelection.OfEntity(1) };

        SetObjectsOp? op = VmapArrangeOps.BuildDropToFloorOp(doc, sel);
        Assert.NotNull(op);
        Assert.True(session.Apply(op!));

        // Crate #4 should land on top of raised platform at z = 64 (not floor z = 0, not snagged on wall z = 300).
        Assert.True(VmapWinding.TryGetBounds(doc.FindBrush(4)!, out Vector3 lo, out Vector3 hi));
        Assert.InRange(MathF.Abs(lo.Z - 64f), 0f, 0.01f);
        Assert.InRange(MathF.Abs(hi.Z - 128f), 0f, 0.01f);

        // Entity #1 bottom (-8 relative to origin) lands on z = 0 => origin.Z == 8.
        Assert.InRange(MathF.Abs(doc.FindEntity(1)!.Origin().Z - 8f), 0f, 0.01f);

        // Undo restores floating heights.
        Assert.True(session.Undo());
        Assert.True(VmapWinding.TryGetBounds(doc.FindBrush(4)!, out lo, out _));
        Assert.InRange(MathF.Abs(lo.Z - 200f), 0f, 0.01f);
        Assert.InRange(MathF.Abs(doc.FindEntity(1)!.Origin().Z - 150f), 0f, 0.01f);
    }

    [Fact]
    public void T13_BuildAlignAndDistributeOps_AlignAndSpaceObjectsCleanly()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(MakeBox(new Vector3(0, 0, 0), new Vector3(32, 32, 32), id: 1));      // center X = 16, Y in [0..32]
        doc.Brushes.Add(MakeBox(new Vector3(40, 100, 0), new Vector3(72, 132, 32), id: 2)); // center X = 56, Y in [100..132]
        doc.Brushes.Add(MakeBox(new Vector3(300, 40, 0), new Vector3(332, 72, 32), id: 3)); // center X = 316, Y in [40..72]

        var session = new VmapEditSession(doc);
        var sel = new[] { VmapSelection.OfBrush(1), VmapSelection.OfBrush(2), VmapSelection.OfBrush(3) };

        // Align Y Min -> all brushes land at Y.min == 0.
        SetObjectsOp? alignMin = VmapArrangeOps.BuildAlignOp(doc, sel, axis: 1, AlignMode.Min);
        Assert.NotNull(alignMin);
        Assert.True(session.Apply(alignMin!));
        foreach (int id in new[] { 1, 2, 3 })
        {
            Assert.True(VmapWinding.TryGetBounds(doc.FindBrush(id)!, out Vector3 lo, out _));
            Assert.InRange(MathF.Abs(lo.Y - 0f), 0f, 0.01f);
        }

        // Distribute along X -> outer centers 16 and 316 stay fixed; middle brush #2 moves to center 166 ([150..182]).
        SetObjectsOp? dist = VmapArrangeOps.BuildDistributeOp(doc, sel, axis: 0);
        Assert.NotNull(dist);
        Assert.True(session.Apply(dist!));

        Assert.True(VmapWinding.TryGetBounds(doc.FindBrush(1)!, out Vector3 lo1, out Vector3 hi1));
        Assert.True(VmapWinding.TryGetBounds(doc.FindBrush(2)!, out Vector3 lo2, out Vector3 hi2));
        Assert.True(VmapWinding.TryGetBounds(doc.FindBrush(3)!, out Vector3 lo3, out Vector3 hi3));
        Assert.InRange(MathF.Abs((lo1.X + hi1.X) * 0.5f - 16f), 0f, 0.01f);
        Assert.InRange(MathF.Abs((lo2.X + hi2.X) * 0.5f - 166f), 0f, 0.01f);
        Assert.InRange(MathF.Abs((lo3.X + hi3.X) * 0.5f - 316f), 0f, 0.01f);
    }

    // =============================================================================================
    //  T14 — Smarter Selecting & Kind Visibility Filters
    // =============================================================================================

    [Fact]
    public void T14_SelectionQueries_TouchingInsideMaterialAndClassWorkAccurately()
    {
        var doc = new VmapDocument();
        // Worldspawn
        var world = new VmapEntity { Id = 100, ClassName = "worldspawn" };
        world.Fields["classname"] = "worldspawn";
        doc.Entities.Add(world);

        // Container box [0..256]^3
        doc.Brushes.Add(MakeBox(Vector3.Zero, new Vector3(256, 256, 256), id: 1, material: "textures/base/steel"));
        // Completely inside [32..96]^3
        doc.Brushes.Add(MakeBox(new Vector3(32, 32, 32), new Vector3(96, 96, 96), id: 2, material: "textures/base/brick"));
        // Partially overlapping [200..300]
        doc.Brushes.Add(MakeBox(new Vector3(200, 32, 32), new Vector3(300, 96, 96), id: 3, material: "textures/base/brick"));
        // Completely outside [500..600]
        doc.Brushes.Add(MakeBox(new Vector3(500, 500, 0), new Vector3(600, 600, 64), id: 4, material: "textures/base/steel"));

        // Patch completely inside
        doc.Patches.Add(MakePatch(id: 1, center: new Vector3(128, 128, 128), half: 16f, material: "textures/base/brick"));
        // Entities: one inside, one outside
        doc.Entities.Add(MakePointEntity(id: 1, "weapon_vortex", new Vector3(128, 128, 64)));
        doc.Entities.Add(MakePointEntity(id: 2, "weapon_devastator", new Vector3(550, 550, 32)));
        doc.Entities.Add(MakePointEntity(id: 3, "info_player_deathmatch", new Vector3(550, 500, 32)));

        var seed = new[] { VmapSelection.OfBrush(1) };

        // Touching includes 1, 2, 3, patch 1, entity 1 — excludes brush 4 and entities 2, 3.
        List<VmapSelection> touching = VmapSelectionQueries.SelectTouching(doc, seed);
        Assert.Contains(touching, s => s.Kind == VmapSelectionKind.Brush && s.BrushId == 2);
        Assert.Contains(touching, s => s.Kind == VmapSelectionKind.Brush && s.BrushId == 3);
        Assert.Contains(touching, s => s.Kind == VmapSelectionKind.Patch && s.PatchId == 1);
        Assert.Contains(touching, s => s.Kind == VmapSelectionKind.Entity && s.EntityId == 1);
        Assert.DoesNotContain(touching, s => s.Kind == VmapSelectionKind.Brush && s.BrushId == 4);
        Assert.DoesNotContain(touching, s => s.Kind == VmapSelectionKind.Entity && s.EntityId == 2);

        // Inside includes 1, 2, patch 1, entity 1 — excludes partially overlapping brush 3 and outside brush 4.
        List<VmapSelection> inside = VmapSelectionQueries.SelectInside(doc, seed);
        Assert.Contains(inside, s => s.Kind == VmapSelectionKind.Brush && s.BrushId == 2);
        Assert.Contains(inside, s => s.Kind == VmapSelectionKind.Patch && s.PatchId == 1);
        Assert.Contains(inside, s => s.Kind == VmapSelectionKind.Entity && s.EntityId == 1);
        Assert.DoesNotContain(inside, s => s.Kind == VmapSelectionKind.Brush && s.BrushId == 3);
        Assert.DoesNotContain(inside, s => s.Kind == VmapSelectionKind.Brush && s.BrushId == 4);

        // By material (objects): brick matches brushes 2 & 3 + patch 1.
        List<VmapSelection> byMat = VmapSelectionQueries.SelectByMaterial(doc, "TEXTURES/BASE/BRICK");
        Assert.Equal(2, byMat.Count(s => s.Kind == VmapSelectionKind.Brush));
        Assert.Single(byMat, s => s.Kind == VmapSelectionKind.Patch && s.PatchId == 1);

        // By material (face refs): 6 faces on brush 2 + 6 faces on brush 3 = 12 faces.
        List<VmapSelection> byFace = VmapSelectionQueries.SelectByMaterial(doc, "textures/base/brick", selectFaces: true);
        Assert.Equal(12, byFace.Count);
        Assert.All(byFace, s => Assert.Equal(VmapSelectionKind.Face, s.Kind));

        // By entity class: exact & wildcard.
        List<VmapSelection> spawns = VmapSelectionQueries.SelectByEntityClass(doc, "info_player_deathmatch");
        Assert.Single(spawns);
        Assert.Equal(3, spawns[0].EntityId);

        List<VmapSelection> weapons = VmapSelectionQueries.SelectByEntityClass(doc, "weapon_*");
        Assert.Equal(2, weapons.Count);
    }

    [Fact]
    public void T14_VisibilityKindFilters_HideEachKindAndResetRestoresAll()
    {
        var doc = new VmapDocument();
        VmapBrush worldBrush = MakeBox(Vector3.Zero, new Vector3(64, 64, 64), id: 1, isDetail: false);
        VmapBrush detailBrush = MakeBox(new Vector3(100, 0, 0), new Vector3(164, 64, 64), id: 2, isDetail: true);
        VmapBrush triggerBrush = MakeBox(new Vector3(200, 0, 0), new Vector3(264, 64, 64), id: 3, material: "common/trigger");
        VmapBrush doorBrush = MakeBox(new Vector3(300, 0, 0), new Vector3(364, 64, 64), id: 4);
        VmapBrush blockBrush = MakeBox(new Vector3(400, 0, 0), new Vector3(464, 64, 64), id: 5);
        VmapPatch curve = MakePatch(id: 1, center: Vector3.Zero);

        VmapEntity light = MakePointEntity(id: 1, "light", new Vector3(0, 0, 64));
        VmapEntity triggerEnt = new() { Id = 2, ClassName = "trigger_push" };
        triggerEnt.Fields["classname"] = "trigger_push";
        triggerEnt.BrushIds.Add(3);
        VmapEntity doorEnt = new() { Id = 3, ClassName = "func_door" };
        doorEnt.Fields["classname"] = "func_door";
        doorEnt.BrushIds.Add(4);
        VmapEntity spawn = MakePointEntity(id: 4, "info_player_deathmatch", new Vector3(32, 32, 32));

        doc.Brushes.AddRange(new[] { worldBrush, detailBrush, triggerBrush, doorBrush, blockBrush });
        doc.Patches.Add(curve);
        doc.Entities.AddRange(new[] { light, triggerEnt, doorEnt, spawn });

        var vis = new VmapVisibility { IncludeToolBrushes = true };
        vis.SyncDocumentKinds(doc);
        vis.BlockBrushIds.Add(5);

        // Baseline: all visible.
        Assert.False(vis.IsBrushHidden(worldBrush));
        Assert.False(vis.IsBrushHidden(detailBrush));
        Assert.False(vis.IsBrushHidden(triggerBrush));
        Assert.False(vis.IsBrushHidden(doorBrush));
        Assert.False(vis.IsBrushHidden(blockBrush));
        Assert.False(vis.IsPatchHidden(curve));
        Assert.False(vis.IsEntityHidden(light));
        Assert.False(vis.IsEntityHidden(triggerEnt));
        Assert.False(vis.IsEntityHidden(spawn));

        // HideCurves
        vis.HideCurves = true;
        Assert.True(vis.IsPatchHidden(curve));
        Assert.False(vis.IsBrushHidden(worldBrush));

        // HideDetail
        vis.HideDetail = true;
        Assert.True(vis.IsBrushHidden(detailBrush));
        Assert.False(vis.IsBrushHidden(worldBrush));

        // HideTriggers
        vis.HideTriggers = true;
        Assert.True(vis.IsBrushHidden(triggerBrush));
        Assert.True(vis.IsEntityHidden(triggerEnt));
        Assert.False(vis.IsEntityHidden(spawn));

        // HideLights
        vis.HideLights = true;
        Assert.True(vis.IsEntityHidden(light));
        Assert.False(vis.IsEntityHidden(spawn));

        // HideWorld
        vis.HideWorld = true;
        Assert.True(vis.IsBrushHidden(worldBrush));
        Assert.False(vis.IsBrushHidden(doorBrush));

        // HideEntities
        vis.HideEntities = true;
        Assert.True(vis.IsEntityHidden(spawn));
        Assert.True(vis.IsBrushHidden(doorBrush));

        // HideBlocks
        vis.HideBlocks = true;
        Assert.True(vis.IsBrushHidden(blockBrush));
        Assert.Equal(7, vis.ActiveKindFilterCount);

        int verBeforeReset = vis.Version;
        vis.ResetKindFilters();
        Assert.True(vis.Version > verBeforeReset);
        Assert.False(vis.HasKindFilters);
        Assert.False(vis.IsBrushHidden(worldBrush));
        Assert.False(vis.IsBrushHidden(detailBrush));
        Assert.False(vis.IsBrushHidden(triggerBrush));
        Assert.False(vis.IsBrushHidden(doorBrush));
        Assert.False(vis.IsBrushHidden(blockBrush));
        Assert.False(vis.IsPatchHidden(curve));
        Assert.False(vis.IsEntityHidden(light));
        Assert.False(vis.IsEntityHidden(triggerEnt));
        Assert.False(vis.IsEntityHidden(spawn));
    }

    // =============================================================================================
    //  T15 — Entity Links & Jump-Pad Arcs
    // =============================================================================================

    [Fact]
    public void T15_ResolveLinks_ClassifiesTriggersJumpPadsTeleportersAndGenericLinks()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(MakeBox(new Vector3(0, 0, 0), new Vector3(64, 64, 16), id: 1, material: "common/trigger"));

        var pad = new VmapEntity { Id = 1, ClassName = "trigger_push" };
        pad.Fields["classname"] = "trigger_push";
        pad.Fields["target"] = "jp_dest";
        pad.BrushIds.Add(1);

        var padTarget = MakePointEntity(id: 2, "target_position", new Vector3(512, 32, 192));
        padTarget.Fields["targetname"] = "jp_dest";

        var tele = MakePointEntity(id: 3, "trigger_teleport", new Vector3(100, 0, 0));
        tele.Fields["target"] = "tele_dest";
        var teleDest = MakePointEntity(id: 4, "misc_teleporter_dest", new Vector3(-200, 0, 64));
        teleDest.Fields["targetname"] = "tele_dest";

        var btn = MakePointEntity(id: 5, "trigger_multiple", new Vector3(0, 200, 0));
        btn.Fields["target"] = "door1";
        var door = MakePointEntity(id: 6, "func_door", new Vector3(0, 300, 0));
        door.Fields["targetname"] = "door1";

        var spot = MakePointEntity(id: 7, "light", new Vector3(0, 0, 256));
        spot.Fields["target"] = "spot_aim";
        var spotAim = MakePointEntity(id: 8, "info_null", new Vector3(0, 0, 0));
        spotAim.Fields["targetname"] = "spot_aim";

        doc.Entities.AddRange(new[] { pad, padTarget, tele, teleDest, btn, door, spot, spotAim });

        List<VmapEntityLink> links = VmapEntityLinks.ResolveLinks(doc);
        Assert.Equal(4, links.Count);

        VmapEntityLink jpLink = Assert.Single(links, l => l.SourceEntityId == 1);
        Assert.Equal(EntityLinkKind.JumpPad, jpLink.LinkKind);
        Assert.Equal(2, jpLink.TargetEntityId);
        // Brush entity position is the center of brush #1: (32, 32, 8).
        Assert.InRange((jpLink.SourcePos - new Vector3(32, 32, 8)).Length(), 0f, 0.01f);

        Assert.Equal(EntityLinkKind.Teleporter, Assert.Single(links, l => l.SourceEntityId == 3).LinkKind);
        Assert.Equal(EntityLinkKind.Trigger, Assert.Single(links, l => l.SourceEntityId == 5).LinkKind);
        Assert.Equal(EntityLinkKind.Generic, Assert.Single(links, l => l.SourceEntityId == 7).LinkKind);
    }

    [Fact]
    public void T15_ComputeJumpPadArc_MatchesGamePhysicsVelocityAndDetectsObstructions()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(MakeBox(new Vector3(-32, -32, 0), new Vector3(32, 32, 16), id: 1, material: "common/trigger"));

        var pad = new VmapEntity { Id = 1, ClassName = "trigger_push" };
        pad.Fields["classname"] = "trigger_push";
        pad.Fields["target"] = "landing";
        pad.Fields["height"] = "64";
        pad.BrushIds.Add(1);

        var targetPos = new Vector3(512, 0, 128);
        var target = MakePointEntity(id: 2, "target_position", targetPos);
        target.Fields["targetname"] = "landing";

        doc.Entities.Add(pad);
        doc.Entities.Add(target);

        JumpPadArc? arc = VmapEntityLinks.ComputeJumpPadArc(doc, pad, gravity: 800f);
        Assert.NotNull(arc);

        // Compare directly against the real game's Jumppads.CalculateVelocity!
        Vector3 startPos = new(0, 0, 8);
        var gameTarget = new Entity { Origin = targetPos, Mins = Vector3.Zero, Maxs = Vector3.Zero };
        var gamePlayer = new Entity { Gravity = 0f };
        Vector3 realGameVel = Jumppads.CalculateVelocity(startPos, gameTarget, 64f, gamePlayer);

        Assert.InRange((arc!.LaunchVelocity - realGameVel).Length(), 0f, 0.05f);
        Assert.InRange((arc.LandingPos - targetPos).Length(), 0f, 0.05f);
        Assert.InRange((arc.Points[^1] - targetPos).Length(), 0f, 0.05f);
        // Apex Z should be TargetPos.Z + height = 128 + 64 = 192.
        Assert.InRange(MathF.Abs(arc.Apex.Z - 192f), 0f, 0.25f);
        Assert.True(arc.FlightTimeSeconds > 0.5f);
        Assert.False(arc.HitsCeiling);
        Assert.False(arc.MissesTarget);

        // Add a low ceiling brush blocking the arc at Z in [150, 170] -> must flag HitsCeiling and MissesTarget!
        doc.Brushes.Add(MakeBox(new Vector3(-64, -64, 150), new Vector3(600, 64, 170), id: 2));
        JumpPadArc? blockedArc = VmapEntityLinks.ComputeJumpPadArc(doc, pad, gravity: 800f);
        Assert.NotNull(blockedArc);
        Assert.True(blockedArc!.HitsCeiling);
        Assert.True(blockedArc.MissesTarget);
        Assert.InRange(MathF.Abs(blockedArc.LandingPos.Z - 150f), 0f, 2f);
    }

    [Fact]
    public void T15_BuildReaimJumpPadOp_MovesExistingOrCreatesTargetInOneUndoableOp()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(MakeBox(new Vector3(-32, -32, 0), new Vector3(32, 32, 16), id: 1, material: "common/trigger"));
        var pad = new VmapEntity { Id = 1, ClassName = "trigger_push" };
        pad.Fields["classname"] = "trigger_push";
        pad.BrushIds.Add(1);
        doc.Entities.Add(pad);

        var session = new VmapEditSession(doc);

        // Case 1: Pad has no target yet -> creates target_position and links it in one undoable op.
        var aimA = new Vector3(256, 128, 160);
        SetObjectsOp? opCreate = VmapEntityLinks.BuildReaimJumpPadOp(doc, pad.Id, aimA);
        Assert.NotNull(opCreate);
        Assert.True(session.Apply(opCreate!));

        Assert.Equal(2, doc.Entities.Count);
        JumpPadArc? arcA = VmapEntityLinks.ComputeJumpPadArc(doc, doc.FindEntity(1)!);
        Assert.NotNull(arcA);
        Assert.InRange((arcA!.LandingPos - aimA).Length(), 0f, 0.05f);

        // Case 2: Pad now has an existing target -> moves that target in one undoable op without creating duplicates.
        var aimB = new Vector3(-320, 64, 96);
        SetObjectsOp? opMove = VmapEntityLinks.BuildReaimJumpPadOp(doc, pad.Id, aimB);
        Assert.NotNull(opMove);
        Assert.True(session.Apply(opMove!));

        Assert.Equal(2, doc.Entities.Count);
        JumpPadArc? arcB = VmapEntityLinks.ComputeJumpPadArc(doc, doc.FindEntity(1)!);
        Assert.NotNull(arcB);
        Assert.InRange((arcB!.LandingPos - aimB).Length(), 0f, 0.05f);

        // Undo step 2 restores aimA; undo step 1 removes created target_position and unlinks pad.
        Assert.True(session.Undo());
        Assert.InRange((VmapEntityLinks.ComputeJumpPadArc(doc, doc.FindEntity(1)!)!.LandingPos - aimA).Length(), 0f, 0.05f);

        Assert.True(session.Undo());
        Assert.Single(doc.Entities);
        Assert.False(doc.FindEntity(1)!.Fields.ContainsKey("target"));
    }

    // =============================================================================================
    //  T16 — Texture Copy/Paste, Align to Edge, Fit, Hide Unseen Faces
    // =============================================================================================

    [Fact]
    public void T16_CopyAndPasteFaceTexture_CopiesMaterialAlignmentAndLayersAcrossOrientations()
    {
        var doc = new VmapDocument();
        VmapBrush srcBrush = MakeBox(Vector3.Zero, new Vector3(128, 128, 128), id: 1, material: "textures/exx/base");
        VmapBrush dstBrush = MakeBox(new Vector3(256, 0, 0), new Vector3(384, 128, 128), id: 2, material: "textures/old/stone");
        doc.Brushes.Add(srcBrush);
        doc.Brushes.Add(dstBrush);

        // Customize source top face (index 4, normal +Z): scale 32x64, shift, 45° rotation, plus a blend layer.
        VmapFace srcTop = srcBrush.Faces[4];
        srcTop.Projection = VmapTexAlign.Rotate(
            VmapTexAlign.Shift(
                VmapTexAlign.Scale(VmapTexProjection.AxialFor(srcTop.Plane.Normal), 0.5f, 1f, Vector3.Zero),
                0.25f, -0.5f),
            srcTop.Plane.Normal, 45f, Vector3.Zero);
        srcTop.Layers.Add(new VmapFaceLayer
        {
            Material = "textures/exx/moss",
            Projection = VmapTexProjection.AxialFor(srcTop.Plane.Normal, 1f / 128f),
            Blend = VmapBlend.Vertex,
            WeightChannel = 0,
        });

        FaceTextureStamp stamp = VmapTexTools.CopyFaceTexture(srcTop);
        Assert.Equal("textures/exx/base", stamp.Material);
        Assert.InRange(MathF.Abs(stamp.ScaleX - 32f), 0f, 0.1f);
        Assert.InRange(MathF.Abs(stamp.ScaleY - 64f), 0f, 0.1f);
        Assert.Equal(2, stamp.Layers.Count);

        var session = new VmapEditSession(doc);

        // Paste onto coplanar top face (index 4) AND perpendicular +X wall face (index 0) in ONE op.
        SetObjectsOp? pasteWithAlign = VmapTexTools.BuildPasteFaceTextureOp(
            doc, new[] { (2, 4), (2, 0) }, stamp, includeAlignment: true);
        Assert.NotNull(pasteWithAlign);
        Assert.True(session.Apply(pasteWithAlign!));

        VmapFace pastedTop = doc.FindBrush(2)!.Faces[4];
        VmapFace pastedWall = doc.FindBrush(2)!.Faces[0];
        Assert.Equal("textures/exx/base", pastedTop.Material);
        Assert.Equal(2, pastedTop.Layers.Count);
        Assert.Equal("textures/exx/moss", pastedTop.Layers[1].Material);
        Assert.Equal(stamp.Projection, pastedTop.Projection);

        // Perpendicular wall received valid re-projected axes with matching scale.
        Assert.Equal("textures/exx/base", pastedWall.Material);
        Assert.True(pastedWall.Projection.IsValid);
        Vector2 wallScale = VmapTexAlign.ScaleOf(pastedWall.Projection);
        Assert.InRange(MathF.Abs(wallScale.X - 32f), 0f, 0.2f);
        Assert.InRange(MathF.Abs(wallScale.Y - 64f), 0f, 0.2f);

        // Undo restores original stone material and single layer on both faces in one step.
        Assert.True(session.Undo());
        Assert.Equal("textures/old/stone", doc.FindBrush(2)!.Faces[4].Material);
        Assert.Single(doc.FindBrush(2)!.Faces[4].Layers);
        Assert.Equal("textures/old/stone", doc.FindBrush(2)!.Faces[0].Material);

        // Paste material only (includeAlignment: false) preserves target projection.
        VmapTexProjection originalWallProj = doc.FindBrush(2)!.Faces[0].Projection;
        SetObjectsOp? pasteMatOnly = VmapTexTools.BuildPasteFaceTextureOp(
            doc, new[] { (2, 0) }, stamp, includeAlignment: false);
        Assert.NotNull(pasteMatOnly);
        Assert.True(session.Apply(pasteMatOnly!));
        Assert.Equal("textures/exx/base", doc.FindBrush(2)!.Faces[0].Material);
        Assert.Equal(originalWallProj, doc.FindBrush(2)!.Faces[0].Projection);
    }

    [Fact]
    public void T16_AlignTextureToEdgeAndFitTexture_AlignAndFitAccurately()
    {
        var doc = new VmapDocument();
        // Sloped wedge so face 6 is a tilted ramp face with non-axial edges.
        VmapBrush wedge = MakeWedge(new Vector3(0, 0, 0), new Vector3(128, 64, 128), id: 1);
        doc.Brushes.Add(wedge);

        var session = new VmapEditSession(doc);
        int rampFaceIdx = 6;
        Vector3[] winding = VmapWinding.BuildFaceWinding(wedge, rampFaceIdx);
        Assert.True(winding.Length >= 3);

        // Align texture to edge 1 of the sloped face.
        SetFaceProjectionOp? alignOp = VmapTexTools.BuildAlignTextureToEdgeOp(doc, 1, rampFaceIdx, edgeIndex: 1);
        Assert.NotNull(alignOp);
        Assert.True(session.Apply(alignOp!));

        VmapTexProjection aligned = doc.FindBrush(1)!.Faces[rampFaceIdx].Projection;
        Vector3 p0 = winding[1];
        Vector3 p1 = winding[2 % winding.Length];
        Vector2 uv0 = aligned.Evaluate(p0);
        Vector2 uv1 = aligned.Evaluate(p1);
        Assert.InRange(MathF.Abs(uv0.X), 0f, 1e-4f);
        Assert.InRange(MathF.Abs(uv0.Y), 0f, 1e-4f);
        Assert.InRange(MathF.Abs(uv1.Y), 0f, 1e-4f);
        Assert.True(uv1.X > 0.1f);

        // Fit 3 x 2 tiles across the sloped face.
        SetFaceProjectionOp? fitOp = VmapTexTools.BuildFitTextureOp(doc, 1, rampFaceIdx, tilesU: 3f, tilesV: 2f);
        Assert.NotNull(fitOp);
        Assert.True(session.Apply(fitOp!));

        VmapTexProjection fitted = doc.FindBrush(1)!.Faces[rampFaceIdx].Projection;
        float minU = float.MaxValue, maxU = float.MinValue, minV = float.MaxValue, maxV = float.MinValue;
        foreach (Vector3 v in winding)
        {
            Vector2 uv = fitted.Evaluate(v);
            minU = MathF.Min(minU, uv.X);
            maxU = MathF.Max(maxU, uv.X);
            minV = MathF.Min(minV, uv.Y);
            maxV = MathF.Max(maxV, uv.Y);
        }
        Assert.InRange(MathF.Abs(minU - 0f), 0f, 1e-3f);
        Assert.InRange(MathF.Abs(maxU - 3f), 0f, 1e-3f);
        Assert.InRange(MathF.Abs(minV - 0f), 0f, 1e-3f);
        Assert.InRange(MathF.Abs(maxV - 2f), 0f, 1e-3f);
    }

    [Fact]
    public void T16_BuildHideUnseenFacesOp_MarksBuriedAndFlushFacesAsCaulkInSingleUndoableOp()
    {
        var doc = new VmapDocument();
        // Two flush adjacent solid cubes sharing the x = 64 plane:
        //   Brush 1's +X face (index 0) is completely occluded by Brush 2.
        //   Brush 2's -X face (index 1) is completely occluded by Brush 1.
        //   All 10 exterior faces remain visible!
        doc.Brushes.Add(MakeBox(new Vector3(0, 0, 0), new Vector3(64, 64, 64), id: 1, material: "textures/base/wall"));
        doc.Brushes.Add(MakeBox(new Vector3(64, 0, 0), new Vector3(128, 64, 64), id: 2, material: "textures/base/wall"));
        // Third brush completely buried inside Brush 1 -> all 6 of its faces are unseen!
        doc.Brushes.Add(MakeBox(new Vector3(16, 16, 16), new Vector3(48, 48, 48), id: 3, material: "textures/base/wall"));

        var session = new VmapEditSession(doc);
        (IVmapOp? op, int hiddenCount) = VmapTexTools.BuildHideUnseenFacesOp(doc);

        Assert.NotNull(op);
        Assert.Equal(8, hiddenCount); // 2 flush seam faces + 6 buried cube faces
        Assert.True(session.Apply(op!));

        // Buried seam faces are now common/caulk; exterior faces keep their material.
        Assert.Equal("common/caulk", doc.FindBrush(1)!.Faces[0].Material);
        Assert.Equal("textures/base/wall", doc.FindBrush(1)!.Faces[1].Material);
        Assert.Equal("common/caulk", doc.FindBrush(2)!.Faces[1].Material);
        Assert.Equal("textures/base/wall", doc.FindBrush(2)!.Faces[0].Material);
        Assert.All(doc.FindBrush(3)!.Faces, f => Assert.Equal("common/caulk", f.Material));

        // Running a second time finds zero remaining unseen faces.
        (IVmapOp? secondOp, int secondCount) = VmapTexTools.BuildHideUnseenFacesOp(doc);
        Assert.Null(secondOp);
        Assert.Equal(0, secondCount);

        // Single undo restores every caulked face back to its original wall material.
        Assert.True(session.Undo());
        Assert.Equal("textures/base/wall", doc.FindBrush(1)!.Faces[0].Material);
        Assert.Equal("textures/base/wall", doc.FindBrush(2)!.Faces[1].Material);
        Assert.All(doc.FindBrush(3)!.Faces, f => Assert.Equal("textures/base/wall", f.Material));
    }

    [Fact]
    public void T14_SelectionQueries_RespectVisibilityKindFilters()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(MakeBox(Vector3.Zero, new Vector3(256, 256, 256), id: 1, material: "textures/test/mat"));
        doc.Brushes.Add(MakeBox(new Vector3(32, 32, 32), new Vector3(96, 96, 96), id: 2, material: "textures/test/mat", isDetail: true));
        doc.Patches.Add(MakePatch(id: 1, center: new Vector3(128, 128, 128), half: 16f, material: "textures/test/mat"));
        doc.Entities.Add(MakePointEntity(id: 1, "light", new Vector3(128, 128, 128)));

        var vis = new VmapVisibility
        {
            HideDetail = true,
            HideCurves = true,
            HideLights = true,
        };

        List<VmapSelection> inside = VmapSelectionQueries.SelectInside(doc, new[] { VmapSelection.OfBrush(1) }, vis);
        Assert.Single(inside);
        Assert.Equal(1, inside[0].BrushId);

        List<VmapSelection> byMat = VmapSelectionQueries.SelectByMaterial(doc, "textures/test/mat", visibility: vis);
        Assert.Single(byMat);
        Assert.Equal(1, byMat[0].BrushId);

        Assert.Empty(VmapSelectionQueries.SelectByEntityClass(doc, "light", vis));
    }

    [Fact]
    public void T15_ComputeJumpPadArc_DownJumpAndWallObstruction()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(MakeBox(new Vector3(-16, -16, 192), new Vector3(16, 16, 208), id: 1, material: "common/trigger"));

        var pad = new VmapEntity { Id = 1, ClassName = "trigger_push" };
        pad.Fields["classname"] = "trigger_push";
        pad.Fields["target"] = "low_dest";
        pad.Fields["height"] = "32";
        pad.BrushIds.Add(1);

        var targetPos = new Vector3(400, 0, 0);
        var target = MakePointEntity(id: 2, "target_position", targetPos);
        target.Fields["targetname"] = "low_dest";

        doc.Entities.Add(pad);
        doc.Entities.Add(target);

        JumpPadArc? clearArc = VmapEntityLinks.ComputeJumpPadArc(doc, pad, gravity: 800f);
        Assert.NotNull(clearArc);
        Assert.False(clearArc!.HitsCeiling);
        Assert.False(clearArc.MissesTarget);
        Assert.InRange((clearArc.LandingPos - targetPos).Length(), 0f, 0.05f);
        Assert.InRange(MathF.Abs(clearArc.Apex.Z - 232f), 0f, 0.25f); // start Z=200 + height 32 = 232

        // Add a tall vertical wall at x in [180..220] -> blocks mid-flight horizontally (not a ceiling).
        doc.Brushes.Add(MakeBox(new Vector3(180, -128, -64), new Vector3(220, 128, 400), id: 2));
        JumpPadArc? wallBlocked = VmapEntityLinks.ComputeJumpPadArc(doc, pad, gravity: 800f);
        Assert.NotNull(wallBlocked);
        Assert.False(wallBlocked!.HitsCeiling);
        Assert.True(wallBlocked.MissesTarget);
        Assert.InRange(MathF.Abs(wallBlocked.LandingPos.X - 180f), 0f, 2f);
    }
}
