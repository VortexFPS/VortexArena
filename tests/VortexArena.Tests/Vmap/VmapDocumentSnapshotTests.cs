using System.Numerics;
using VortexArena.Decor;
using VortexArena.Engine.Collision;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests.Vmap;

public sealed class VmapDocumentSnapshotTests
{
    [Fact]
    public void CaptureAndHydrate_RoundTripsAllDocumentDataIndependently()
    {
        var doc = new VmapDocument
        {
            FormatVersion = 3,
            Manifest = new VmapManifest
            {
                Name = "snap_test",
                Title = "Snapshot Test",
                SourceKind = "bsp",
                SourcePath = "maps/snap_test.bsp",
                SourceHash = "abcdef012345",
            },
        };

        var brush = new VmapBrush
        {
            Id = 42,
            IsDetail = true,
            ContentFlags = 0x100,
            SubmodelIndex = 2,
            IsToolBrush = false,
            GroupId = 7,
        };
        var face = new VmapFace
        {
            Plane = new VmapPlane(Vector3.UnitZ, 64f),
            Material = "textures/base/wall",
            Projection = new VmapTexProjection(Vector3.UnitX * 0.015625f, Vector3.UnitY * 0.015625f, 0.25f, 0.5f),
            SurfaceFlags = 0x10,
            ContentFlags = 0x1,
            BlendMapId = 3,
        };
        face.Layers.Add(new VmapFaceLayer
        {
            Material = "textures/base/moss",
            Projection = new VmapTexProjection(Vector3.UnitX * 0.03125f, Vector3.UnitY * 0.03125f, 0f, 0f),
            Blend = VmapBlend.Vertex,
            WeightChannel = 1,
        });
        brush.Faces.Add(face);
        doc.Brushes.Add(brush);

        var patch = new VmapPatch
        {
            Id = 9,
            Material = "textures/base/arch",
            Width = 3,
            Height = 3,
            SurfaceFlags = 0x4,
            ContentFlags = 0x2,
            GroupId = 7,
        };
        for (int i = 0; i < 9; i++)
        {
            patch.Controls.Add(new Vector3(i * 16f, i * 8f, 32f));
            patch.ControlUvs.Add(new Vector2(i * 0.1f, i * 0.2f));
        }
        doc.Patches.Add(patch);

        var ent = new VmapEntity { Id = 1, ClassName = "func_door", GroupId = 7 };
        ent.Fields["classname"] = "func_door";
        ent.Fields["angle"] = "90";
        ent.BrushIds.Add(42);
        ent.PatchIds.Add(9);
        doc.Entities.Add(ent);

        doc.Groups.Add(new VmapGroup { Id = 7, Name = "Trim", Hidden = true });
        doc.BlendMaps.Add(new VmapBlendMap
        {
            Id = 3,
            Width = 2,
            Height = 2,
            UnitsPerTexel = 8f,
            Texels = new byte[] { 255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 128, 128, 128, 255 },
        });
        doc.Decor.Recipe.ThemeId = "test_theme";
        doc.Decor.Recipe.Seed = 1337;

        VmapDocumentSnapshot snap = VmapDocumentSnapshot.Capture(doc);

        // Mutate live document after capture to prove snapshot isolation.
        doc.Brushes[0].Faces[0].Material = "textures/mutated";
        doc.Brushes[0].Faces[0].Layers[1].Material = "textures/mutated_overlay";
        doc.Patches[0].Controls[0] = new Vector3(999f, 999f, 999f);
        doc.Entities[0].Fields["angle"] = "180";
        doc.BlendMaps[0].Texels[0] = 0;
        doc.Groups[0].Hidden = false;
        doc.Decor.Recipe.Seed = 0;

        VmapDocument hydrated = snap.Hydrate();

        Assert.Equal(3, hydrated.FormatVersion);
        Assert.Equal("snap_test", hydrated.Manifest.Name);
        Assert.Single(hydrated.Brushes);
        Assert.Equal(42, hydrated.Brushes[0].Id);
        Assert.True(hydrated.Brushes[0].IsDetail);
        Assert.Equal(2, hydrated.Brushes[0].SubmodelIndex);
        Assert.Equal(7, hydrated.Brushes[0].GroupId);
        Assert.Single(hydrated.Brushes[0].Faces);
        Assert.Equal("textures/base/wall", hydrated.Brushes[0].Faces[0].Material);
        Assert.Equal(2, hydrated.Brushes[0].Faces[0].Layers.Count);
        Assert.Equal("textures/base/moss", hydrated.Brushes[0].Faces[0].Layers[1].Material);
        Assert.Equal(VmapBlend.Vertex, hydrated.Brushes[0].Faces[0].Layers[1].Blend);
        Assert.Equal(1, hydrated.Brushes[0].Faces[0].Layers[1].WeightChannel);
        Assert.Equal(3, hydrated.Brushes[0].Faces[0].BlendMapId);

        Assert.Single(hydrated.Patches);
        Assert.Equal(9, hydrated.Patches[0].Controls.Count);
        Assert.Equal(new Vector3(0f, 0f, 32f), hydrated.Patches[0].Controls[0]);

        Assert.Single(hydrated.Entities);
        Assert.Equal("90", hydrated.Entities[0].Fields["angle"]);
        Assert.Equal(new[] { 42 }, hydrated.Entities[0].BrushIds);
        Assert.Equal(new[] { 9 }, hydrated.Entities[0].PatchIds);

        Assert.Single(hydrated.Groups);
        Assert.True(hydrated.Groups[0].Hidden);
        Assert.Single(hydrated.BlendMaps);
        Assert.Equal(255, hydrated.BlendMaps[0].Texels[0]);
        Assert.Equal("test_theme", hydrated.Decor.Recipe.ThemeId);
        Assert.Equal(1337, hydrated.Decor.Recipe.Seed);
    }

    private static VmapBrush MakeBox(Vector3 mins, Vector3 maxs, string material, int id)
    {
        var b = new VmapBrush { Id = id, ContentFlags = 1 };
        void AddFace(Vector3 n, float d) => b.Faces.Add(new VmapFace
        {
            Plane = new VmapPlane(n, d),
            Material = material,
            Projection = VmapTexProjection.AxialFor(n),
            ContentFlags = 1,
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

    [Fact]
    public void SurfaceSnapshotCaptureForCells_MatchesFullDocumentBuildSurfacesForCells_IncludingCrossCellOcclusion()
    {
        var doc = new VmapDocument();
        // Target brush inside cell (0,0,0) touching x = 512 boundary, with a blend-mapped top face.
        VmapBrush targetBrush = MakeBox(new Vector3(448f, 0f, 0f), new Vector3(512f, 128f, 128f), "textures/base/wall", id: 1);
        targetBrush.Faces[4].BlendMapId = 1;
        targetBrush.Faces[4].Layers.Add(new VmapFaceLayer
        {
            Material = "textures/base/moss",
            Projection = VmapTexProjection.AxialFor(Vector3.UnitZ),
            Blend = VmapBlend.Vertex,
            WeightChannel = 0,
        });
        doc.Brushes.Add(targetBrush);
        doc.BlendMaps.Add(new VmapBlendMap
        {
            Id = 1,
            Width = 2,
            Height = 2,
            UnitsPerTexel = 32f,
            Texels = new byte[] { 255, 0, 0, 255, 128, 0, 0, 255, 64, 0, 0, 255, 0, 0, 0, 255 },
        });
        // Occluder neighbor in adjacent cell (1,0,0) flush against x = 512 (must still cull brush 1's +X face).
        doc.Brushes.Add(MakeBox(new Vector3(512f, 0f, 0f), new Vector3(576f, 128f, 128f), "textures/base/wall", id: 2));
        // Visible patch inside cell (0,0,0) and distant excluded patch in cell (8,0,0).
        var nearPatch = new VmapPatch { Id = 1, Material = "textures/base/arch", Width = 3, Height = 3 };
        var farPatch = new VmapPatch { Id = 2, Material = "textures/base/arch", Width = 3, Height = 3 };
        for (int r = 0; r < 3; r++)
        for (int c = 0; c < 3; c++)
        {
            nearPatch.Controls.Add(new Vector3(64f + c * 32f, 64f + r * 32f, 48f));
            nearPatch.ControlUvs.Add(new Vector2(c * 0.5f, r * 0.5f));
            farPatch.Controls.Add(new Vector3(4096f + c * 32f, 64f + r * 32f, 48f));
            farPatch.ControlUvs.Add(new Vector2(c * 0.5f, r * 0.5f));
        }
        doc.Patches.Add(nearPatch);
        doc.Patches.Add(farPatch);
        // Far unrelated brushes in distant cells (must be excluded by CaptureForCells).
        for (int i = 0; i < 40; i++)
        {
            float ox = 2048f + i * 256f;
            doc.Brushes.Add(MakeBox(new Vector3(ox, 0f, 0f), new Vector3(ox + 64f, 64f, 64f), "textures/base/wall", id: 100 + i));
        }

        // Pre-warm bounds cache on all brushes like the live editor does.
        for (int i = 0; i < doc.Brushes.Count; i++)
            VmapWinding.TryGetBounds(doc.Brushes[i], out _, out _);

        var options = new VmapSurfaceOptions { CullOccludedFaces = true };
        var targetCells = new HashSet<(int X, int Y, int Z)> { (0, 0, 0) };
        const float cellSize = 512f;

        VmapSurfaceSnapshot scopedSnap = VmapSurfaceSnapshot.CaptureForCells(doc, options, targetCells, cellSize);
        Assert.Equal(2, scopedSnap.BrushCount);

        var incCap = new VmapSurfaceSnapshot.IncrementalCellCapture(doc, options, targetCells, cellSize);
        int incSteps = 0;
        while (!incCap.Step(brushBudget: 16))
            incSteps++;
        Assert.True(incSteps >= 1);
        Assert.True(incCap.IsCompleted);
        Assert.Equal(scopedSnap.BrushCount, incCap.Result!.BrushCount);

        VmapDocument hydrated = scopedSnap.Hydrate();
        VmapDocument incHydrated = incCap.Result!.Hydrate();
        Assert.Single(incHydrated.Patches);
        Assert.Equal(1, incHydrated.Patches[0].Id);
        Assert.Single(incHydrated.BlendMaps);
        var expected = VmapGeometryBuilder.BuildSurfacesForCells(doc, options, targetCells, cellSize);
        var actual = VmapGeometryBuilder.BuildSurfacesForCells(hydrated, options, targetCells, cellSize);
        var incActual = VmapGeometryBuilder.BuildSurfacesForCells(incHydrated, options, targetCells, cellSize);

        Assert.Equal(expected.Count, actual.Count);
        Assert.Equal(expected.Count, incActual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].Material, actual[i].Material);
            Assert.Equal(expected[i].Positions, actual[i].Positions);
            Assert.Equal(expected[i].Normals, actual[i].Normals);
            Assert.Equal(expected[i].Uvs, actual[i].Uvs);
            Assert.Equal(expected[i].BlendUvs, actual[i].BlendUvs);
            Assert.Equal(expected[i].Indices, actual[i].Indices);

            Assert.Equal(expected[i].Material, incActual[i].Material);
            Assert.Equal(expected[i].Positions, incActual[i].Positions);
            Assert.Equal(expected[i].Normals, incActual[i].Normals);
            Assert.Equal(expected[i].Uvs, incActual[i].Uvs);
            Assert.Equal(expected[i].BlendUvs, incActual[i].BlendUvs);
            Assert.Equal(expected[i].Indices, incActual[i].Indices);
        }

        // Mutate a distant brush into cell (0,0,0) WITHOUT refreshing CachedBounds to verify PlaneHash invalidation.
        VmapBrush moved = doc.Brushes[2];
        moved.Faces[0].Plane = new VmapPlane(new Vector3(1, 0, 0), 128f);
        moved.Faces[1].Plane = new VmapPlane(new Vector3(-1, 0, 0), -64f);
        VmapSurfaceSnapshot movedSnap = VmapSurfaceSnapshot.CaptureForCells(doc, options, targetCells, cellSize);
        Assert.Equal(3, movedSnap.BrushCount);
    }

    [Fact]
    public void MapCheckJob_ZeroHydrationFlatCheck_MatchesDirectCheckIdentically()
    {
        var doc = new VmapDocument();
        // Floor + tall step + narrow gap + buried face + light inside solid + jump pad.
        doc.Brushes.Add(MakeBox(new Vector3(0, 0, 0), new Vector3(256, 256, 32), "textures/base/floor", id: 1));
        doc.Brushes.Add(MakeBox(new Vector3(256, 0, 0), new Vector3(512, 256, 80), "textures/base/floor", id: 2));
        doc.Brushes.Add(MakeBox(new Vector3(64, 64, 32), new Vector3(128, 128, 128), "textures/base/wall", id: 3));
        doc.Brushes.Add(MakeBox(new Vector3(144, 64, 32), new Vector3(208, 128, 128), "textures/base/wall", id: 4));

        var light = new VmapEntity { Id = 10, ClassName = "light" };
        light.Fields["classname"] = "light";
        light.Fields["origin"] = "96 96 80"; // buried inside brush #3
        doc.Entities.Add(light);

        var padBrush = MakeBox(new Vector3(0, 0, 32), new Vector3(32, 32, 48), "common/trigger", id: 5);
        padBrush.ContentFlags = 0;
        doc.Brushes.Add(padBrush);
        var pad = new VmapEntity { Id = 11, ClassName = "trigger_push" };
        pad.Fields["classname"] = "trigger_push";
        pad.Fields["target"] = "missing_target";
        pad.BrushIds.Add(5);
        doc.Entities.Add(pad);

        // Warm windings cache via direct check, then verify background flat job matches identically.
        var direct = VmapMapChecker.Check(doc);
        var job = new VmapMapCheckJob(doc);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!job.IsCompleted && sw.ElapsedMilliseconds < 5000)
            System.Threading.Thread.Sleep(5);
        Assert.True(job.IsCompleted);
        Assert.True(job.TryTake(out var flat));

        Assert.Equal(direct.Count, flat.Count);
        for (int i = 0; i < direct.Count; i++)
            Assert.Equal(direct[i], flat[i]);

        // Incremental chunked capture (2 brushes per step) must produce the exact same result.
        var inc = new VmapMapCheckJob.IncrementalCapture(doc);
        int steps = 0;
        while (!inc.Step(brushBudget: 2))
            steps++;
        Assert.True(steps >= 2);
        var incJob = new VmapMapCheckJob(inc);
        sw.Restart();
        while (!incJob.IsCompleted && sw.ElapsedMilliseconds < 5000)
            System.Threading.Thread.Sleep(5);
        Assert.True(incJob.IsCompleted);
        Assert.True(incJob.TryTake(out var incFlat));
        Assert.Equal(direct.Count, incFlat.Count);
        for (int i = 0; i < direct.Count; i++)
            Assert.Equal(direct[i], incFlat[i]);
    }

    [Fact]
    public void CaptureForCells_DegenerateBrushDoesNotWidenToFullMap()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(MakeBox(new Vector3(0, 0, 0), new Vector3(128, 128, 64), "textures/base/wall", id: 1));
        doc.Brushes.Add(MakeBox(new Vector3(4096, 4096, 0), new Vector3(4224, 4224, 64), "textures/base/wall", id: 2));
        // Degenerate 2-face brush with zero volume — must not force capture of distant brush #2.
        var degen = new VmapBrush { Id = 3, ContentFlags = 1 };
        degen.Faces.Add(new VmapFace { Plane = new VmapPlane(Vector3.UnitX, 16f), Material = "textures/base/wall" });
        degen.Faces.Add(new VmapFace { Plane = new VmapPlane(-Vector3.UnitX, -32f), Material = "textures/base/wall" });
        doc.Brushes.Add(degen);

        var options = new VmapSurfaceOptions { CullOccludedFaces = true };
        var targetCells = new HashSet<(int X, int Y, int Z)> { (0, 0, 0) };
        VmapSurfaceSnapshot snap = VmapSurfaceSnapshot.CaptureForCells(doc, options, targetCells, 512f);

        // Distant brush #2 at (4096,4096) must not be dragged into the scoped snapshot.
        VmapDocument hydrated = snap.Hydrate();
        Assert.DoesNotContain(hydrated.Brushes, b => b.Id == 2);
        Assert.Contains(hydrated.Brushes, b => b.Id == 1);
    }

    [Fact]
    public void ComputeAllJumpPadArcs_MatchesSinglePadArcIdentically()
    {
        var doc = new VmapDocument();
        // Low ceiling blocking pad 1; distant wall far away from pad 2.
        doc.Brushes.Add(MakeBox(new Vector3(-128, -128, 120), new Vector3(512, 128, 152), "textures/base/ceil", id: 1));
        doc.Brushes.Add(MakeBox(new Vector3(4096, 4096, 0), new Vector3(4224, 4224, 256), "textures/base/wall", id: 2));

        var pad1 = new VmapEntity { Id = 10, ClassName = "trigger_push" };
        pad1.Fields["classname"] = "trigger_push";
        pad1.Fields["origin"] = "0 0 16";
        pad1.Fields["target"] = "t1";
        doc.Entities.Add(pad1);
        var tgt1 = new VmapEntity { Id = 11, ClassName = "target_position" };
        tgt1.Fields["classname"] = "target_position";
        tgt1.Fields["targetname"] = "t1";
        tgt1.Fields["origin"] = "256 0 256";
        doc.Entities.Add(tgt1);

        var pad2 = new VmapEntity { Id = 12, ClassName = "trigger_push" };
        pad2.Fields["classname"] = "trigger_push";
        pad2.Fields["origin"] = "0 1024 16";
        pad2.Fields["target"] = "t2";
        doc.Entities.Add(pad2);
        var tgt2 = new VmapEntity { Id = 13, ClassName = "target_position" };
        tgt2.Fields["classname"] = "target_position";
        tgt2.Fields["targetname"] = "t2";
        tgt2.Fields["origin"] = "256 1024 128";
        doc.Entities.Add(tgt2);

        var all = VmapEntityLinks.ComputeAllJumpPadArcs(doc);
        Assert.Equal(2, all.Count);
        var single1 = VmapEntityLinks.ComputeJumpPadArc(doc, pad1);
        var single2 = VmapEntityLinks.ComputeJumpPadArc(doc, pad2);
        Assert.NotNull(single1);
        Assert.NotNull(single2);
        Assert.True(all[0].HitsCeiling);
        Assert.False(all[1].HitsCeiling);
        Assert.Equal(single1!.LandingPos, all[0].LandingPos);
        Assert.Equal(single1.Points.Length, all[0].Points.Length);
        Assert.Equal(single2!.LandingPos, all[1].LandingPos);
        Assert.Equal(single2.Points.Length, all[1].Points.Length);
    }

    [Fact]
    public void DocumentSnapshotIncrementalCapture_MatchesAtomicCaptureIdentically()
    {
        var doc = new VmapDocument();
        for (int i = 0; i < 600; i++)
        {
            float ox = (i % 30) * 96f;
            float oy = (i / 30) * 96f;
            doc.Brushes.Add(MakeBox(new Vector3(ox, oy, 0f), new Vector3(ox + 64f, oy + 64f, 64f), "textures/base/wall", id: i + 1));
        }
        var ent = new VmapEntity { Id = 1000, ClassName = "info_player_deathmatch" };
        ent.Fields["classname"] = "info_player_deathmatch";
        ent.Fields["origin"] = "64 64 96";
        doc.Entities.Add(ent);

        VmapDocument atomicDoc = VmapDocumentSnapshot.Capture(doc).Hydrate();
        var inc = new VmapDocumentSnapshot.IncrementalCapture(doc);
        int steps = 0;
        while (!inc.Step(brushBudget: 256))
            steps++;
        Assert.True(steps >= 2);
        Assert.True(inc.IsCompleted);
        VmapDocument incDoc = inc.Result!.Hydrate();

        Assert.Equal(VmapBuildCache.ComputeDocumentHash(atomicDoc), VmapBuildCache.ComputeDocumentHash(incDoc));
        Assert.Equal(atomicDoc.Brushes.Count, incDoc.Brushes.Count);
        Assert.Equal(atomicDoc.Entities.Count, incDoc.Entities.Count);
    }

    [Fact]
    public void PickIndexIncrementalGridPatch_MatchesFreshRebuildAcrossCreateModifyUndo()
    {
        var doc = new VmapDocument();
        // > 256 brushes so VmapPicking.Pick activates the VmapCellGrid broadphase.
        for (int i = 0; i < 320; i++)
        {
            float ox = (i % 20) * 128f;
            float oy = (i / 20) * 128f;
            doc.Brushes.Add(MakeBox(new Vector3(ox, oy, 0f), new Vector3(ox + 64f, oy + 64f, 64f), "textures/base/wall", id: i + 1));
        }

        var index = new VmapPickIndex();
        index.EnsureBuilt(doc, version: 1);
        // Prime _brushGrid via an initial pick.
        VmapPickResult initHit = VmapPicking.Pick(index, new Vector3(32f, 32f, 200f), -Vector3.UnitZ);
        Assert.True(initHit.Hit);
        Assert.Equal(1, initHit.Selection.BrushId);

        // 1. Add a new brush floating directly above brush #1 (simulates editor_brush_create).
        var added = MakeBox(new Vector3(16f, 16f, 96f), new Vector3(48f, 48f, 128f), "textures/base/wall", id: 999);
        doc.Brushes.Add(added);
        index.EnsureBuilt(doc, version: 2);
        VmapPickResult hitAdded = VmapPicking.Pick(index, new Vector3(32f, 32f, 200f), -Vector3.UnitZ);
        Assert.True(hitAdded.Hit);
        Assert.Equal(999, hitAdded.Selection.BrushId);

        // 2. Move the added brush laterally out of the ray and verify pick falls back to brush #1,
        // and hits brush #999 at its new position (not its old cell!).
        added.Faces[0].Plane = new VmapPlane(Vector3.UnitX, 176f);
        added.Faces[1].Plane = new VmapPlane(-Vector3.UnitX, -144f);
        index.EnsureBuilt(doc, version: 3);
        VmapPickResult hitOriginal = VmapPicking.Pick(index, new Vector3(32f, 32f, 200f), -Vector3.UnitZ);
        Assert.True(hitOriginal.Hit);
        Assert.Equal(1, hitOriginal.Selection.BrushId);
        VmapPickResult hitMoved = VmapPicking.Pick(index, new Vector3(160f, 32f, 200f), -Vector3.UnitZ);
        Assert.True(hitMoved.Hit);
        Assert.Equal(999, hitMoved.Selection.BrushId);

        // 3. Undo creation (remove tail brush) and verify pick cleanly drops brush #999 without OOB.
        doc.Brushes.RemoveAt(doc.Brushes.Count - 1);
        index.EnsureBuilt(doc, version: 4);
        VmapPickResult hitAfterUndo = VmapPicking.Pick(index, new Vector3(160f, 32f, 200f), -Vector3.UnitZ);
        Assert.True(hitAfterUndo.Hit);
        Assert.Equal(2, hitAfterUndo.Selection.BrushId);
    }

    [Fact]
    public void CaptureForCells_LargeSpanningBrush_ProducesIdenticalSurfacesToFullDocument()
    {
        var doc = new VmapDocument();
        // Huge 4096-unit floor brush spanning cells (0..3, 0, 0) whose +X end is far from cell (0,0,0).
        doc.Brushes.Add(MakeBox(new Vector3(0f, 0f, -32f), new Vector3(4096f, 128f, 0f), "textures/base/floor", id: 1));
        // Local box sitting on the floor in cell (0,0,0).
        doc.Brushes.Add(MakeBox(new Vector3(64f, 16f, 0f), new Vector3(192f, 112f, 64f), "textures/base/wall", id: 2));
        // Distant unrelated wall in cell (0, 6, 0) far from the floor and cell (0,0,0).
        doc.Brushes.Add(MakeBox(new Vector3(64f, 3200f, 0f), new Vector3(192f, 3328f, 64f), "textures/base/wall", id: 3));

        for (int i = 0; i < doc.Brushes.Count; i++)
            VmapWinding.TryGetBounds(doc.Brushes[i], out _, out _);

        var options = new VmapSurfaceOptions { CullOccludedFaces = true };
        var targetCells = new HashSet<(int X, int Y, int Z)> { (0, 0, 0) };
        VmapSurfaceSnapshot snap = VmapSurfaceSnapshot.CaptureForCells(doc, options, targetCells, 1024f);
        VmapDocument hydrated = snap.Hydrate();

        Assert.DoesNotContain(hydrated.Brushes, b => b.Id == 3);
        var expected = VmapGeometryBuilder.BuildSurfacesForCells(doc, options, targetCells, 1024f);
        var actual = VmapGeometryBuilder.BuildSurfacesForCells(hydrated, options, targetCells, 1024f);
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].Material, actual[i].Material);
            Assert.Equal(expected[i].Positions.Count, actual[i].Positions.Count);
            Assert.Equal(expected[i].Indices.Count, actual[i].Indices.Count);
        }
    }

    [Fact]
    public void CollisionIncrementalSnapshot_MatchesDirectVmapCollisionBuilder()
    {
        var doc = new VmapDocument();
        for (int i = 0; i < 600; i++)
        {
            float ox = (i % 30) * 96f;
            float oy = (i / 30) * 96f;
            doc.Brushes.Add(MakeBox(new Vector3(ox, oy, 0f), new Vector3(ox + 64f, oy + 64f, 64f), "textures/base/wall", id: i + 1));
        }
        var door = new VmapEntity { Id = 2000, ClassName = "func_door" };
        door.Fields["classname"] = "func_door";
        door.BrushIds.Add(1);
        doc.Entities.Add(door);

        var direct = VortexArena.Engine.Collision.VmapCollisionBuilder.Build(doc, droppedSubmodels: null);
        var inc = new VortexArena.Engine.Collision.VmapCollisionBuilder.IncrementalSnapshot(doc, droppedSubmodels: null);
        int steps = 0;
        while (!inc.Step(brushBudget: 256))
            steps++;
        Assert.True(steps >= 2);
        var asyncRes = inc.BuildResultOffThread();

        Assert.Equal(direct.Submodels.Count, asyncRes.Submodels.Count);
        Assert.Equal(direct.Submodels[0].Name, asyncRes.Submodels[0].Name);
        Assert.Equal(direct.Submodels[0].Brushes.Length, asyncRes.Submodels[0].Brushes.Length);
        Assert.Equal(direct.World.Brushes.Count, asyncRes.World.Brushes.Count);
        var qDirect = new List<VortexArena.Engine.Collision.Brush>();
        var qAsync = new List<VortexArena.Engine.Collision.Brush>();
        direct.World.Query(new Vector3(96f, 0f, -10f), new Vector3(160f, 64f, 80f), qDirect);
        asyncRes.World.Query(new Vector3(96f, 0f, -10f), new Vector3(160f, 64f, 80f), qAsync);
        Assert.Equal(qDirect.Count, qAsync.Count);
        Assert.True(qDirect.Count > 0);
        for (int i = 0; i < qDirect.Count; i++)
            Assert.Same(qDirect[i], qAsync[i]);
    }

    [Fact]
    public void VmapDocumentLookupCaches_InvalidateOnInteriorReplacementAndOwnershipTransfer()
    {
        var doc = new VmapDocument();
        for (int i = 1; i <= 10; i++)
            doc.Brushes.Add(MakeBox(new Vector3(i * 64f, 0f, 0f), new Vector3(i * 64f + 32f, 32f, 32f), "textures/base/wall", id: i));

        var entA = new VmapEntity { Id = 100, ClassName = "func_door" };
        entA.BrushIds.Add(5);
        var entB = new VmapEntity { Id = 200, ClassName = "func_plat" };
        doc.Entities.Add(entA);
        doc.Entities.Add(entB);

        // Prime both FindBrush and OwnerOfBrush caches.
        Assert.Same(doc.Brushes[4], doc.FindBrush(5));
        Assert.Same(entA, doc.OwnerOfBrush(5));

        // 1. Replace an interior brush in-place (count and first/last endpoints unchanged, new id 999).
        var replacement = MakeBox(new Vector3(500f, 0f, 0f), new Vector3(532f, 32f, 32f), "textures/base/wall", id: 999);
        doc.Brushes[4] = replacement;
        Assert.Null(doc.FindBrush(5));
        Assert.Same(replacement, doc.FindBrush(999));

        // 2. Transfer brush 5 ownership from entA to entB (total BrushIds count unchanged!).
        entA.BrushIds.Remove(5);
        entB.BrushIds.Add(5);
        Assert.Same(entB, doc.OwnerOfBrush(5));

        // 3. Replace an interior entity preserving entity count and endpoints.
        var entC = new VmapEntity { Id = 150, ClassName = "func_button" };
        doc.Entities.Add(new VmapEntity { Id = 300, ClassName = "light" });
        Assert.Same(entB, doc.FindEntity(200));
        doc.Entities[1] = entC;
        Assert.Null(doc.FindEntity(200));
        Assert.Same(entC, doc.FindEntity(150));
    }

    [Fact]
    public void VmapPicking_GridThresholdAndMaxDistanceBoundary_MatchLinearScan()
    {
        var doc = new VmapDocument();
        // 280 brushes (> 256 grid activation threshold).
        for (int i = 0; i < 280; i++)
        {
            float ox = (i % 20) * 128f;
            float oy = (i / 20) * 128f;
            doc.Brushes.Add(MakeBox(new Vector3(ox, oy, 0f), new Vector3(ox + 64f, oy + 64f, 64f), "textures/base/wall", id: i + 1));
        }
        // Place one far brush beyond 1e6 units (elevated in Z above the 280 foreground brushes) to verify
        // finite maxDistance > 1e6 is not silently clamped.
        doc.Brushes.Add(MakeBox(new Vector3(1_500_000f, 0f, 168f), new Vector3(1_500_064f, 64f, 232f), "textures/base/wall", id: 9001));

        var index = new VmapPickIndex();
        index.EnsureBuilt(doc, version: 1);

        // Ray straight down from z=200 onto brush #1 top face at z=64 (distance = 136).
        VmapPickResult exactMiss = VmapPicking.Pick(index, new Vector3(32f, 32f, 200f), -Vector3.UnitZ, maxDistance: 136f);
        Assert.False(exactMiss.Hit);
        VmapPickResult justHit = VmapPicking.Pick(index, new Vector3(32f, 32f, 200f), -Vector3.UnitZ, maxDistance: 136.5f);
        Assert.True(justHit.Hit);
        Assert.Equal(1, justHit.Selection.BrushId);

        // Far finite ray with maxDistance = 2e6 starting at origin (true ~1.5e6 unit distance!) must still hit brush 9001.
        VmapPickResult farHit = VmapPicking.Pick(index, new Vector3(0f, 32f, 200f), Vector3.UnitX, maxDistance: 2_000_000f);
        Assert.True(farHit.Hit);
        Assert.Equal(9001, farHit.Selection.BrushId);
        Assert.True(farHit.Distance > 1_400_000f);
    }

    [Fact]
    public void PickIndex_MiddleDeletionAndReplacement_MatchesFreshIndex()
    {
        var doc = new VmapDocument();
        for (int i = 0; i < 300; i++)
        {
            float ox = (i % 20) * 128f;
            float oy = (i / 20) * 128f;
            doc.Brushes.Add(MakeBox(new Vector3(ox, oy, 0f), new Vector3(ox + 64f, oy + 64f, 64f), "textures/base/wall", id: i + 1));
        }

        var inc = new VmapPickIndex();
        inc.EnsureBuilt(doc, version: 1);
        // Prime grid.
        Assert.True(VmapPicking.Pick(inc, new Vector3(32f, 32f, 200f), -Vector3.UnitZ).Hit);

        // Delete middle brush (index 50) and replace another middle brush (index 10).
        doc.Brushes.RemoveAt(50);
        doc.Brushes[10] = MakeBox(new Vector3(10 * 128f, 0f, 128f), new Vector3(10 * 128f + 64f, 64f, 192f), "textures/base/wall", id: 7777);
        inc.EnsureBuilt(doc, version: 2);

        var fresh = new VmapPickIndex();
        fresh.EnsureBuilt(doc, version: 2);

        for (int i = 0; i < 60; i++)
        {
            float ox = (i % 20) * 128f + 32f;
            float oy = (i / 20) * 128f + 32f;
            var rInc = VmapPicking.Pick(inc, new Vector3(ox, oy, 300f), -Vector3.UnitZ);
            var rFresh = VmapPicking.Pick(fresh, new Vector3(ox, oy, 300f), -Vector3.UnitZ);
            Assert.Equal(rFresh.Hit, rInc.Hit);
            Assert.Equal(rFresh.Selection.BrushId, rInc.Selection.BrushId);
        }
    }

    [Fact]
    public void PickIndexBoundSessionFastPath_MatchesFreshIndexAcrossCreateMoveUndoRedoDeleteAndDirectMutation()
    {
        var doc = new VmapDocument();
        for (int i = 0; i < 300; i++)
        {
            float ox = (i % 20) * 128f;
            float oy = (i / 20) * 128f;
            doc.Brushes.Add(MakeBox(new Vector3(ox, oy, 0f), new Vector3(ox + 64f, oy + 64f, 64f), "textures/base/wall", id: i + 1));
        }

        var session = new VmapEditSession(doc);
        var bound = new VmapPickIndex();
        bound.BindSession(session);
        int ver = 1;
        bound.EnsureBuilt(doc, ver);
        // Prime grid.
        Assert.Equal(1, VmapPicking.Pick(bound, new Vector3(32f, 32f, 300f), -Vector3.UnitZ).Selection.BrushId);

        void AssertParity(int v)
        {
            bound.EnsureBuilt(doc, v);
            var fresh = new VmapPickIndex();
            fresh.EnsureBuilt(doc, v);
            Assert.Equal(fresh.Entries.Count, bound.Entries.Count);
            for (int i = 0; i < fresh.Entries.Count; i++)
                Assert.Same(fresh.Entries[i].Brush, bound.Entries[i].Brush);

            for (int i = 0; i < 40; i++)
            {
                float ox = (i % 20) * 128f + 32f;
                float oy = (i / 20) * 128f + 32f;
                var rb = VmapPicking.Pick(bound, new Vector3(ox, oy, 300f), -Vector3.UnitZ);
                var rf = VmapPicking.Pick(fresh, new Vector3(ox, oy, 300f), -Vector3.UnitZ);
                Assert.Equal(rf.Hit, rb.Hit);
                Assert.Equal(rf.Selection.BrushId, rb.Selection.BrushId);
            }
        }

        // 1. Tail create via CreateBoxBrushOp (O(1) fast path).
        var createOp = new CreateBoxBrushOp(new Vector3(16f, 16f, 128f), new Vector3(48f, 48f, 160f), "textures/base/wall");
        Assert.True(session.Apply(createOp));
        AssertParity(++ver);
        Assert.Equal(createOp.CreatedBrushId, VmapPicking.Pick(bound, new Vector3(32f, 32f, 300f), -Vector3.UnitZ).Selection.BrushId);

        // 2. In-place move via TranslateBrushesOp (O(1) fast path).
        Assert.True(session.Apply(new TranslateBrushesOp(new[] { createOp.CreatedBrushId }, new Vector3(128f, 0f, 0f))));
        AssertParity(++ver);
        Assert.Equal(1, VmapPicking.Pick(bound, new Vector3(32f, 32f, 300f), -Vector3.UnitZ).Selection.BrushId);
        Assert.Equal(createOp.CreatedBrushId, VmapPicking.Pick(bound, new Vector3(160f, 32f, 300f), -Vector3.UnitZ).Selection.BrushId);

        // 3. Undo move + undo create (tail removal fast path).
        Assert.True(session.Undo());
        AssertParity(++ver);
        Assert.True(session.Undo());
        AssertParity(++ver);

        // 4. Redo create (tail re-append fast path).
        Assert.True(session.Redo());
        AssertParity(++ver);

        // 5. Interior deletion (graceful fallback to full scan preserving exact document order).
        Assert.True(session.Apply(new DeleteBrushesOp(new[] { 10 })));
        AssertParity(++ver);

        // 6. Out-of-band direct mutation without session op (graceful fallback, never stale).
        doc.Brushes.Add(MakeBox(new Vector3(256f + 16f, 16f, 128f), new Vector3(256f + 48f, 48f, 160f), "textures/base/wall", id: 99999));
        AssertParity(++ver);
        Assert.Equal(99999, VmapPicking.Pick(bound, new Vector3(256f + 32f, 32f, 300f), -Vector3.UnitZ).Selection.BrushId);

        // 7. Mixed direct in-place mutation of brush #2 combined with a session edit of brush #3
        //    must still invalidate via NotifyExternalMutation (same count, dirty delta present).
        doc.Brushes[1] = MakeBox(new Vector3(128f, 0f, 192f), new Vector3(192f, 64f, 256f), "textures/base/wall", id: 88888);
        bound.NotifyExternalMutation();
        Assert.True(session.Apply(new TranslateBrushesOp(new[] { 3 }, new Vector3(0f, 0f, 16f))));
        AssertParity(++ver);
        Assert.Equal(88888, VmapPicking.Pick(bound, new Vector3(160f, 32f, 350f), -Vector3.UnitZ).Selection.BrushId);

        // 8. NotifyExternalMutation alone must still force EnsureBuilt to refresh even when called with the SAME version.
        doc.Brushes[1] = MakeBox(new Vector3(128f, 0f, 224f), new Vector3(192f, 64f, 288f), "textures/base/wall", id: 77777);
        bound.NotifyExternalMutation();
        bound.EnsureBuilt(doc, ver);
        Assert.Equal(77777, VmapPicking.Pick(bound, new Vector3(160f, 32f, 350f), -Vector3.UnitZ).Selection.BrushId);
    }

    [Fact]
    public void Wave27Regressions_ForcedId_OwnerClone_PatchFlags_BlockIncarnation_SelfTargetPad()
    {
        // F6: CreateBoxBrushOp must reject duplicate forced brush IDs before mutating doc.Brushes.
        var doc = new VmapDocument();
        var existing = MakeBox(new Vector3(0, 0, 0), new Vector3(64, 64, 64), "textures/base/wall", id: 7);
        doc.Brushes.Add(existing);
        var session = new VmapEditSession(doc);
        var dupOp = new CreateBoxBrushOp(new Vector3(128, 0, 0), new Vector3(192, 64, 64), "textures/base/wall", forcedId: 7);
        Assert.False(session.Apply(dupOp));
        Assert.Single(doc.Brushes);
        Assert.Same(existing, doc.Brushes[0]);

        // F8: OwnerOfBrush must return the live entity instance after replacing an owner with a same-ID clone.
        var owner = new VmapEntity { Id = 50, ClassName = "func_door" };
        owner.BrushIds.Add(7);
        doc.Entities.Add(owner);
        Assert.Same(owner, doc.OwnerOfBrush(7));
        var ownerClone = owner.Clone();
        doc.Entities[0] = ownerClone;
        Assert.Same(ownerClone, doc.OwnerOfBrush(7));

        // F10: Toggling SurfaceNoDraw on a patch must invalidate VmapPickIndex cached patch triangles.
        var patch = new VmapPatch
        {
            Id = 1,
            Material = "textures/base/wall",
            Width = 3,
            Height = 3,
            SurfaceFlags = 0,
        };
        for (int r = 0; r < 3; r++)
        for (int c = 0; c < 3; c++)
        {
            patch.Controls.Add(new Vector3(256f + c * 32f, r * 32f, 32f));
            patch.ControlUvs.Add(new Vector2(c * 0.5f, r * 0.5f));
        }
        doc.Patches.Add(patch);
        var pickIndex = new VmapPickIndex();
        pickIndex.EnsureBuilt(doc, version: 1);
        Assert.True(VmapPicking.Pick(pickIndex, new Vector3(288f, 32f, 128f), -Vector3.UnitZ).Hit);
        patch.SurfaceFlags |= VmapGeometryBuilder.SurfaceNoDraw;
        pickIndex.EnsureBuilt(doc, version: 2);
        Assert.False(VmapPicking.Pick(pickIndex, new Vector3(288f, 32f, 128f), -Vector3.UnitZ).Hit);

        // F2: Recreating an emptied block chunk must yield a distinct ChunkStamp (monotonic Incarnation).
        var blocks = new VmapBlockLayer();
        blocks.SetCell(new BlockCoord(1, 1, 1), "brick");
        var coord = new ChunkCoord(0, 0, 0);
        Assert.True(blocks.Chunks.TryGetValue(coord, out VmapBlockChunk? firstChunk));
        ulong firstStamp = firstChunk!.ChunkStamp;
        blocks.SetCell(new BlockCoord(1, 1, 1), BlockCell.Empty);
        Assert.False(blocks.Chunks.ContainsKey(coord));
        blocks.SetCell(new BlockCoord(1, 1, 1), "brick");
        Assert.True(blocks.Chunks.TryGetValue(coord, out VmapBlockChunk? secondChunk));
        Assert.NotEqual(firstStamp, secondChunk!.ChunkStamp);

        // F23: ComputeAllJumpPadArcs resolves a second matching targetname when the first is the pad itself.
        var padDoc = new VmapDocument();
        var selfPad = new VmapEntity { Id = 1, ClassName = "trigger_push" };
        selfPad.Fields["classname"] = "trigger_push";
        selfPad.Fields["origin"] = "0 0 16";
        selfPad.Fields["targetname"] = "shared_name";
        selfPad.Fields["target"] = "shared_name";
        var realTarget = new VmapEntity { Id = 2, ClassName = "target_position" };
        realTarget.Fields["classname"] = "target_position";
        realTarget.Fields["origin"] = "256 0 192";
        realTarget.Fields["targetname"] = "shared_name";
        padDoc.Entities.Add(selfPad);
        padDoc.Entities.Add(realTarget);
        var singleArc = VmapEntityLinks.ComputeJumpPadArc(padDoc, selfPad);
        var allArcs = VmapEntityLinks.ComputeAllJumpPadArcs(padDoc);
        Assert.NotNull(singleArc);
        Assert.Single(allArcs);
        Assert.Equal(singleArc!.LandingPos, allArcs[0].LandingPos);
    }

    [Fact]
    public void Wave31Regressions_IncrementalCollisionSurfaces_DecorRecaptureMeshes()
    {
        // Finding 1: VmapCollisionBuilder.IncrementalSnapshot must populate Submodel.Surfaces
        // identically to VmapCollisionBuilder.Build so trigger_warpzone planes stay intact.
        var doc = new VmapDocument();
        var worldBrush = MakeBox(new Vector3(0, 0, -64), new Vector3(256, 256, 0), "textures/base/wall", id: 1);
        // Realistic trigger_warpzone brush: 5 nodraw backing faces + 1 drawn portal face so the derived
        // warpzone plane normal does not cancel to zero (Warpzone.cs:612-630).
        var warpBrush = MakeBox(new Vector3(64, 64, 0), new Vector3(128, 72, 128), "textures/common/nodraw", id: 2);
        warpBrush.Faces[0].Material = "textures/warpzone/portal";
        warpBrush.SubmodelIndex = 1;
        doc.Brushes.Add(worldBrush);
        doc.Brushes.Add(warpBrush);
        var warpEntity = new VmapEntity { Id = 10, ClassName = "trigger_warpzone" };
        warpEntity.Fields["classname"] = "trigger_warpzone";
        warpEntity.Fields["model"] = "*1";
        warpEntity.BrushIds.Add(2);
        doc.Entities.Add(warpEntity);

        var syncResult = VmapCollisionBuilder.Build(doc);
        var inc = new VmapCollisionBuilder.IncrementalSnapshot(doc, droppedSubmodels: null);
        while (!inc.Step(256)) { }
        var incResult = inc.BuildResultOffThread();

        Assert.Single(syncResult.Submodels);
        Assert.Single(incResult.Submodels);
        Assert.NotNull(syncResult.Submodels[0].Surfaces);
        Assert.NotNull(incResult.Submodels[0].Surfaces);
        Assert.Single(syncResult.Submodels[0].Surfaces!);
        Assert.Single(incResult.Submodels[0].Surfaces!);
        Assert.Equal(syncResult.Submodels[0].Surfaces![0].Texture, incResult.Submodels[0].Surfaces![0].Texture);
        Assert.Equal(syncResult.Submodels[0].Surfaces![0].Points.Length, incResult.Submodels[0].Surfaces![0].Points.Length);
        Assert.Equal(syncResult.Submodels[0].Surfaces![0].PlaneNormal, incResult.Submodels[0].Surfaces![0].PlaneNormal);
        Assert.True(incResult.Submodels[0].Surfaces![0].PlaneNormal.Length() > 0.5f);

        // Finding 5b: DecorInterpretJob.Recapture must preserve earlier.Meshes.
        var earlier = new VmapDocument();
        var mesh = new VmapMesh { Id = 77, Material = "textures/base/rock" };
        mesh.Positions.Add(new Vector3(0, 0, 0));
        mesh.Positions.Add(new Vector3(16, 0, 0));
        mesh.Positions.Add(new Vector3(0, 16, 0));
        earlier.Meshes.Add(mesh);
        var source = new VmapDocument();
        source.Brushes.Add(worldBrush.Clone());

        VmapDocument recaptured = DecorInterpretJob.Recapture(earlier, source);
        Assert.Single(recaptured.Meshes);
        Assert.Same(mesh, recaptured.Meshes[0]);
    }

    [Fact]
    public void IncrementalFullCapture_MatchesDirectCaptureAcrossPhasesAndMutation()
    {
        var doc = new VmapDocument();
        for (int i = 0; i < 120; i++)
        {
            float ox = (i % 12) * 96f;
            float oy = (i / 12) * 96f;
            VmapBrush b = MakeBox(new Vector3(ox, oy, 0f), new Vector3(ox + 64f, oy + 64f, 64f), "textures/base/wall", id: i + 1);
            if (i % 7 == 0)
                b.IsToolBrush = true;
            if (i % 5 == 0)
                b.Faces[0].Layers.Add(new VmapFaceLayer { Material = "textures/base/grime", Blend = VmapBlend.Alpha });
            doc.Brushes.Add(b);
        }
        var patch = new VmapPatch { Id = 500, Width = 3, Height = 3, Material = "textures/base/arch" };
        for (int y = 0; y < 3; y++)
            for (int x = 0; x < 3; x++)
                patch.Controls.Add(new Vector3(x * 32f, y * 32f, 128f));
        doc.Patches.Add(patch);
        var mesh = new VmapMesh { Id = 600, Material = "textures/base/rock" };
        mesh.Positions.Add(new Vector3(0, 0, 256));
        mesh.Positions.Add(new Vector3(32, 0, 256));
        mesh.Positions.Add(new Vector3(0, 32, 256));
        mesh.Indices.Add(0);
        mesh.Indices.Add(1);
        mesh.Indices.Add(2);
        doc.Meshes.Add(mesh);
        doc.BlendMaps.Add(new VmapBlendMap { Id = 1, Width = 4, Height = 4, UnitsPerTexel = 8f, Texels = new byte[4 * 4 * 4] });

        var options = new VmapSurfaceOptions { IncludeToolBrushes = false, CullOccludedFaces = true };
        VmapSurfaceSnapshot direct = VmapSurfaceSnapshot.Capture(doc, options);
        var inc = new VmapSurfaceSnapshot.IncrementalFullCapture(doc, options);
        int steps = 0;
        while (!inc.Step(brushBudget: 16, maxMillis: 100.0))
            steps++;
        Assert.True(steps >= 4);
        Assert.NotNull(inc.Result);

        VmapDocument directDoc = direct.Hydrate();
        VmapDocument incDoc = inc.Result!.Hydrate();
        Assert.Equal(directDoc.Brushes.Count, incDoc.Brushes.Count);
        Assert.Equal(directDoc.Patches.Count, incDoc.Patches.Count);
        Assert.Equal(directDoc.Meshes.Count, incDoc.Meshes.Count);
        Assert.Equal(directDoc.BlendMaps.Count, incDoc.BlendMaps.Count);

        IReadOnlyList<VmapSurface> expectedSurfs = VmapGeometryBuilder.BuildSurfaces(directDoc, options with { IncludeToolBrushes = true });
        IReadOnlyList<VmapSurface> actualSurfs = VmapGeometryBuilder.BuildSurfaces(incDoc, options with { IncludeToolBrushes = true });
        Assert.Equal(expectedSurfs.Count, actualSurfs.Count);
        for (int i = 0; i < expectedSurfs.Count; i++)
        {
            Assert.Equal(expectedSurfs[i].Material, actualSurfs[i].Material);
            Assert.Equal(expectedSurfs[i].Positions.Count, actualSurfs[i].Positions.Count);
            Assert.Equal(expectedSurfs[i].Indices.Count, actualSurfs[i].Indices.Count);
        }

        // Mid-capture append restarts cleanly and captures the added brush incrementally.
        int rev = 1;
        var mutCap = new VmapSurfaceSnapshot.IncrementalFullCapture(doc, options, () => rev);
        Assert.False(mutCap.Step(brushBudget: 16, maxMillis: 100.0));
        doc.Brushes.Add(MakeBox(new Vector3(2000f, 0f, 0f), new Vector3(2064f, 64f, 64f), "textures/base/wall", id: 999));
        while (!mutCap.Step(brushBudget: 16, maxMillis: 100.0)) { }
        Assert.Equal(directDoc.Brushes.Count + 1, mutCap.Result!.BrushCount);

        // Same-count replacement detected via revision bump restarts cleanly and picks up the replaced material.
        var revCap = new VmapSurfaceSnapshot.IncrementalFullCapture(doc, options, () => rev);
        Assert.False(revCap.Step(brushBudget: 16, maxMillis: 100.0));
        doc.Brushes[1] = MakeBox(new Vector3(500f, 500f, 0f), new Vector3(564f, 564f, 64f), "textures/base/replaced", id: 2);
        rev++;
        while (!revCap.Step(brushBudget: 16, maxMillis: 100.0)) { }
        VmapDocument revHydrated = revCap.Result!.Hydrate();
        Assert.Contains(revHydrated.Brushes, b => b.Id == 2 && b.Faces[0].Material == "textures/base/replaced");

        // Blend-map shrink during phase 2 restarts cleanly without publishing null entries.
        doc.BlendMaps.Add(new VmapBlendMap { Id = 2, Width = 4, Height = 4, UnitsPerTexel = 8f, Texels = new byte[4 * 4 * 4] });
        doc.BlendMaps.Add(new VmapBlendMap { Id = 3, Width = 4, Height = 4, UnitsPerTexel = 8f, Texels = new byte[4 * 4 * 4] });
        var shrinkCap = new VmapSurfaceSnapshot.IncrementalFullCapture(doc, options, () => rev);
        for (int s = 0; s < 16 && !shrinkCap.IsCompleted; s++)
            shrinkCap.Step(brushBudget: 16, maxMillis: 100.0);
        doc.BlendMaps.RemoveAt(doc.BlendMaps.Count - 1);
        while (!shrinkCap.Step(brushBudget: 16, maxMillis: 100.0)) { }
        VmapDocument shrinkHydrated = shrinkCap.Result!.Hydrate();
        Assert.Equal(doc.BlendMaps.Count, shrinkHydrated.BlendMaps.Count);
        Assert.All(shrinkHydrated.BlendMaps, bm => Assert.NotNull(bm));
    }
}
