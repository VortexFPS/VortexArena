using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Text;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Menu;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vfs;
using VortexArena.Formats.Vmap;
using VortexArena.Server;
using Xunit;
using MapInfo = VortexArena.Common.Menu.MapInfo;

namespace VortexArena.Tests;

/// <summary>
/// Unit tests for backlog items <b>P6 [Two-tier .vmap build cache keyed on document hash]</b> and
/// <b>P5 [Boot a .vmap directly in normal game modes outside the editor gametype]</b>.
/// </summary>
[Collection("GlobalState")]
public sealed class VmapBuildCacheTests : IDisposable
{
    private readonly string _tempRoot = Directory.CreateTempSubdirectory("vortex-p6p5-").FullName;

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Best-effort cleanup of temp directory.
        }
    }

    // =========================================================================
    //  Helpers — sample .vmap documents
    // =========================================================================

    private static VmapBrush MakeBox(
        int id,
        Vector3 mins,
        Vector3 maxs,
        string material = "textures/test/wall",
        int contentFlags = 1,
        int submodelIndex = 0)
    {
        var b = new VmapBrush
        {
            Id = id,
            ContentFlags = contentFlags,
            SubmodelIndex = submodelIndex,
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
        return b;
    }

    private static VmapPatch MakeFlatPatch(int id, string material = "textures/test/trim")
    {
        var patch = new VmapPatch
        {
            Id = id,
            Material = material,
            Width = 3,
            Height = 3,
            ContentFlags = 1,
        };
        for (int y = 0; y < 3; y++)
        for (int x = 0; x < 3; x++)
        {
            patch.Controls.Add(new Vector3(128f + x * 32f, 128f + y * 32f, 16f));
            patch.ControlUvs.Add(new Vector2(x * 0.5f, y * 0.5f));
        }
        return patch;
    }

    private static VmapDocument MakeRichDocument()
    {
        var doc = new VmapDocument
        {
            Manifest = new VmapManifest
            {
                Name = "cache_arena",
                Title = "Cache Arena",
                SourceKind = "native",
            },
        };

        VmapBrush floor = MakeBox(1, new Vector3(-256, -256, -32), new Vector3(256, 256, 0), "textures/test/floor");
        VmapFace topFace = floor.Faces[4]; // +Z face
        topFace.Layers.Add(new VmapFaceLayer
        {
            Material = "textures/test/moss",
            Projection = VmapTexProjection.AxialFor(Vector3.UnitZ, 1f / 32f),
            Blend = VmapBlend.Vertex,
            WeightChannel = 0,
        });
        topFace.BlendMapId = 1;
        doc.Brushes.Add(floor);

        doc.Brushes.Add(MakeBox(2, new Vector3(-256, -256, 0), new Vector3(-224, 256, 128), "textures/test/wall"));
        doc.Patches.Add(MakeFlatPatch(1));

        var bm = new VmapBlendMap
        {
            Id = 1,
            Width = 8,
            Height = 8,
            UnitsPerTexel = 8f,
            Projection = new VmapTexProjection(
                new Vector3(1f / 512f, 0f, 0f),
                new Vector3(0f, 1f / 512f, 0f),
                0.5f, 0.5f),
            Texels = new byte[8 * 8 * 4],
        };
        bm.Texels[0] = 200;
        bm.Texels[1] = 64;
        bm.Texels[3] = 255;
        doc.BlendMaps.Add(bm);

        var ws = new VmapEntity { Id = 1, ClassName = "worldspawn" };
        ws.Fields["classname"] = "worldspawn";
        ws.Fields["message"] = "Cache Arena";
        ws.Fields["author"] = "Tester";
        doc.Entities.Add(ws);

        var spawn = new VmapEntity { Id = 2, ClassName = "info_player_deathmatch" };
        spawn.Fields["classname"] = "info_player_deathmatch";
        spawn.Fields["origin"] = "0 0 32";
        spawn.Fields["angle"] = "90";
        doc.Entities.Add(spawn);

        return doc;
    }

    private static VmapDocument MakePlayableDmArena()
    {
        var doc = new VmapDocument
        {
            Manifest = new VmapManifest
            {
                Name = "dm_vmap_test",
                Title = "DM Vmap Test Arena",
            },
        };

        // Floor slab: z in [-32, 0]
        doc.Brushes.Add(MakeBox(1, new Vector3(-512, -512, -32), new Vector3(512, 512, 0), "textures/test/floor"));
        // North wall
        doc.Brushes.Add(MakeBox(2, new Vector3(-512, 480, 0), new Vector3(512, 512, 256), "textures/test/wall"));
        // Brush entity 1: a func_door owned by entity id 5 (no pre-assigned "*N" model key!)
        doc.Brushes.Add(MakeBox(3, new Vector3(192, -64, 0), new Vector3(224, 64, 128), "textures/test/door"));
        // Brush entity 2: a CTF-only barrier (submodel *2) right at (0, 128, 0..128) — dropped in DM!
        doc.Brushes.Add(MakeBox(4, new Vector3(-64, 112, 0), new Vector3(64, 144, 128),
            "textures/test/barrier", contentFlags: 1, submodelIndex: 2));

        var ws = new VmapEntity { Id = 1, ClassName = "worldspawn" };
        ws.Fields["classname"] = "worldspawn";
        ws.Fields["message"] = "DM Vmap Test Arena";
        ws.Fields["author"] = "VmapAuthor";
        doc.Entities.Add(ws);

        var spawn1 = new VmapEntity { Id = 2, ClassName = "info_player_deathmatch" };
        spawn1.Fields["classname"] = "info_player_deathmatch";
        spawn1.Fields["origin"] = "-128 0 48";
        spawn1.Fields["angle"] = "0";
        doc.Entities.Add(spawn1);

        var spawn2 = new VmapEntity { Id = 3, ClassName = "info_player_deathmatch" };
        spawn2.Fields["classname"] = "info_player_deathmatch";
        spawn2.Fields["origin"] = "128 0 48";
        spawn2.Fields["angle"] = "180";
        doc.Entities.Add(spawn2);

        var weapon = new VmapEntity { Id = 4, ClassName = "weapon_vortex" };
        weapon.Fields["classname"] = "weapon_vortex";
        weapon.Fields["origin"] = "0 -128 24";
        doc.Entities.Add(weapon);

        var door = new VmapEntity { Id = 5, ClassName = "func_door" };
        door.Fields["classname"] = "func_door";
        door.Fields["angle"] = "90";
        door.BrushIds.Add(3);
        doc.Entities.Add(door);

        var ctfBarrier = new VmapEntity { Id = 6, ClassName = "func_wall" };
        ctfBarrier.Fields["classname"] = "func_wall";
        ctfBarrier.Fields["model"] = "*2";
        ctfBarrier.Fields["gametypefilter"] = "+ctf";
        ctfBarrier.BrushIds.Add(4);
        doc.Entities.Add(ctfBarrier);

        return doc;
    }

    private static void WriteMinimalFakeBsp(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Minimal placeholder bytes — only existence is checked for resolution precedence tests.
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes("IBSP"));
    }

    private static void AssertSurfacesEqual(
        IReadOnlyList<VmapSurface> expected, IReadOnlyList<VmapSurface> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            VmapSurface e = expected[i];
            VmapSurface a = actual[i];
            Assert.Equal(e.Material, a.Material);
            Assert.Equal(e.StackKey, a.StackKey);
            Assert.Equal(e.SurfaceFlags, a.SurfaceFlags);
            Assert.Equal(e.BlendAtlasPage, a.BlendAtlasPage);

            Assert.Equal(e.ExtraLayers.Count, a.ExtraLayers.Count);
            for (int l = 0; l < e.ExtraLayers.Count; l++)
            {
                VmapFaceLayer el = e.ExtraLayers[l];
                VmapFaceLayer al = a.ExtraLayers[l];
                Assert.Equal(el.Material, al.Material);
                Assert.Equal(el.Blend, al.Blend);
                Assert.Equal(el.WeightChannel, al.WeightChannel);
                Assert.Equal(el.Projection.AxisU, al.Projection.AxisU);
                Assert.Equal(el.Projection.AxisV, al.Projection.AxisV);
                Assert.Equal(el.Projection.OffsetU, al.Projection.OffsetU);
                Assert.Equal(el.Projection.OffsetV, al.Projection.OffsetV);
            }

            Assert.Equal(e.Positions, a.Positions);
            Assert.Equal(e.Normals, a.Normals);
            Assert.Equal(e.Uvs, a.Uvs);
            Assert.Equal(e.BlendUvs, a.BlendUvs);
            Assert.Equal(e.Indices, a.Indices);
        }
    }

    // =========================================================================
    //  P6 — Canonical Document Hash
    // =========================================================================

    [Fact]
    public void ComputeDocumentHash_IsDeterministicAcrossRunsAndRoundTrips()
    {
        VmapDocument doc = MakeRichDocument();

        string hash1 = VmapBuildCache.ComputeDocumentHash(doc);
        string hash2 = VmapBuildCache.ComputeDocumentHash(doc);

        Assert.Equal(64, hash1.Length);
        Assert.Matches("^[0-9a-f]{64}$", hash1);
        Assert.Equal(hash1, hash2);

        // Save to disk and reload via VmapPackage -> identical canonical hash.
        string vmapPath = Path.Combine(_tempRoot, "roundtrip.vmap");
        VmapPackage.Write(doc, vmapPath);
        VmapDocument reloaded = VmapPackage.Read(vmapPath);

        Assert.Equal(hash1, VmapBuildCache.ComputeDocumentHash(reloaded));
    }

    [Fact]
    public void ComputeDocumentHash_IsSensitiveToBrushFaceEntityLayerAndBlendEdits()
    {
        VmapDocument baselineDoc = MakeRichDocument();
        string baseline = VmapBuildCache.ComputeDocumentHash(baselineDoc);

        // 1. Brush plane edit
        VmapDocument brushEdited = MakeRichDocument();
        brushEdited.Brushes[0].Faces[0].Plane = new VmapPlane(new Vector3(1, 0, 0), 300f);
        Assert.NotEqual(baseline, VmapBuildCache.ComputeDocumentHash(brushEdited));

        // 2. Face material edit
        VmapDocument faceEdited = MakeRichDocument();
        faceEdited.Brushes[1].Faces[0].Material = "textures/test/brick";
        Assert.NotEqual(baseline, VmapBuildCache.ComputeDocumentHash(faceEdited));

        // 3. Entity field edit
        VmapDocument entityEdited = MakeRichDocument();
        entityEdited.Entities[1].Fields["origin"] = "64 0 32";
        Assert.NotEqual(baseline, VmapBuildCache.ComputeDocumentHash(entityEdited));

        // 4. Extra face layer edit
        VmapDocument layerEdited = MakeRichDocument();
        layerEdited.Brushes[0].Faces[4].Layers[1].WeightChannel = 2;
        Assert.NotEqual(baseline, VmapBuildCache.ComputeDocumentHash(layerEdited));

        // 5. Blend map single-texel edit
        VmapDocument blendEdited = MakeRichDocument();
        blendEdited.BlendMaps[0].Texels[12] = 123;
        Assert.NotEqual(baseline, VmapBuildCache.ComputeDocumentHash(blendEdited));
    }

    [Fact]
    public void ComputeDocumentHash_SortsBlendMapsByIdDeterministically()
    {
        VmapDocument a = MakeRichDocument();
        var bm2 = new VmapBlendMap
        {
            Id = 2,
            Width = 4,
            Height = 4,
            UnitsPerTexel = 4f,
            Projection = VmapTexProjection.AxialFor(Vector3.UnitX),
            Texels = Enumerable.Repeat((byte)77, 4 * 4 * 4).ToArray(),
        };
        a.BlendMaps.Add(bm2);

        VmapDocument b = MakeRichDocument();
        b.BlendMaps.Insert(0, bm2.Clone()); // reversed list order: [id=2, id=1]

        Assert.Equal(
            VmapBuildCache.ComputeDocumentHash(a),
            VmapBuildCache.ComputeDocumentHash(b));
    }

    [Fact]
    public void CacheDirFor_ReturnsSidecarCacheDirectoryBesideVmap()
    {
        Assert.Equal("/maps/arena.vmap.cache", VmapBuildCache.CacheDirFor("/maps/arena.vmap"));
        Assert.Equal("/maps/arena.vmap.cache", VmapBuildCache.CacheDirFor("/maps/arena.vmap/"));
    }

    // =========================================================================
    //  P6 — Tier 1 Derived Cache (derived.vcache)
    // =========================================================================

    [Fact]
    public void Tier1Derived_RoundTripsSurfacesAndBrushSummariesExactly()
    {
        VmapDocument doc = MakeRichDocument();
        var options = new VmapSurfaceOptions { CullOccludedFaces = true };
        string docHash = VmapBuildCache.ComputeDocumentHash(doc);
        string optionsKey = VmapBuildCache.ComputeOptionsKey(options);
        string cacheDir = VmapBuildCache.CacheDirFor(Path.Combine(_tempRoot, "rich.vmap"));

        IReadOnlyList<VmapSurface> expected = VmapGeometryBuilder.BuildSurfaces(doc, options);
        IReadOnlyList<VmapCachedBrushSummary> expectedBrushes = VmapBuildCache.BuildBrushSummaries(doc);

        Assert.Contains(expected, s => s.ExtraLayers.Count > 0 && s.BlendAtlasPage >= 0 && s.BlendUvs.Count == s.Positions.Count);
        Assert.Equal(2, expectedBrushes.Count);

        VmapBuildCache.SaveDerived(cacheDir, docHash, optionsKey, expected, expectedBrushes);
        Assert.True(File.Exists(VmapBuildCache.DerivedPath(cacheDir)));

        bool hit = VmapBuildCache.TryLoadDerived(
            cacheDir, docHash, optionsKey,
            out IReadOnlyList<VmapSurface> loaded,
            out IReadOnlyList<VmapCachedBrushSummary> loadedBrushes);

        Assert.True(hit);
        AssertSurfacesEqual(expected, loaded);

        Assert.Equal(expectedBrushes.Count, loadedBrushes.Count);
        for (int i = 0; i < expectedBrushes.Count; i++)
        {
            Assert.Equal(expectedBrushes[i].BrushId, loadedBrushes[i].BrushId);
            Assert.Equal(expectedBrushes[i].SubmodelIndex, loadedBrushes[i].SubmodelIndex);
            Assert.Equal(expectedBrushes[i].ContentFlags, loadedBrushes[i].ContentFlags);
            Assert.Equal(expectedBrushes[i].Mins, loadedBrushes[i].Mins);
            Assert.Equal(expectedBrushes[i].Maxs, loadedBrushes[i].Maxs);
            Assert.Equal(expectedBrushes[i].Planes, loadedBrushes[i].Planes);
        }
    }

    [Fact]
    public void Tier1Derived_GetOrBuildSurfaces_HitsOnRepeat_InvalidatesOnEditOrOptionsChange_AndRecoversAfterDelete()
    {
        VmapDocument doc = MakeRichDocument();
        var options = new VmapSurfaceOptions { CullOccludedFaces = true, PatchSubdivisions = 6 };
        string cacheDir = VmapBuildCache.CacheDirFor(Path.Combine(_tempRoot, "arena.vmap"));

        // 1. Cold build -> MISS, saves derived.vcache
        IReadOnlyList<VmapSurface> first = VmapBuildCache.GetOrBuildSurfaces(doc, options, cacheDir, out bool hit1);
        Assert.False(hit1);
        Assert.True(File.Exists(VmapBuildCache.DerivedPath(cacheDir)));

        // 2. Warm load -> HIT, exact match
        IReadOnlyList<VmapSurface> second = VmapBuildCache.GetOrBuildSurfaces(doc, options, cacheDir, out bool hit2);
        Assert.True(hit2);
        AssertSurfacesEqual(first, second);

        // 3. Options change -> MISS (staleness impossible!)
        var differentOptions = new VmapSurfaceOptions { CullOccludedFaces = false, PatchSubdivisions = 6 };
        Assert.NotEqual(
            VmapBuildCache.ComputeOptionsKey(options),
            VmapBuildCache.ComputeOptionsKey(differentOptions));
        Assert.False(VmapBuildCache.TryLoadDerived(
            cacheDir,
            VmapBuildCache.ComputeDocumentHash(doc),
            VmapBuildCache.ComputeOptionsKey(differentOptions),
            out _));

        // 4. Document edit -> hash mismatch -> MISS, silently rebuilds & saves
        doc.Brushes[1].Faces[0].Material = "textures/test/metal";
        IReadOnlyList<VmapSurface> rebuilt = VmapBuildCache.GetOrBuildSurfaces(doc, options, cacheDir, out bool hitAfterEdit);
        Assert.False(hitAfterEdit);
        Assert.Contains(rebuilt, s => s.Material == "textures/test/metal");

        IReadOnlyList<VmapSurface> warmAfterEdit = VmapBuildCache.GetOrBuildSurfaces(doc, options, cacheDir, out bool hitAgain);
        Assert.True(hitAgain);
        AssertSurfacesEqual(rebuilt, warmAfterEdit);

        // 5. Deleting cache folder costs only rebuild time, never correctness
        Directory.Delete(cacheDir, recursive: true);
        Assert.False(Directory.Exists(cacheDir));

        IReadOnlyList<VmapSurface> afterDelete = VmapBuildCache.GetOrBuildSurfaces(doc, options, cacheDir, out bool hitAfterDelete);
        Assert.False(hitAfterDelete);
        AssertSurfacesEqual(rebuilt, afterDelete);
        Assert.True(File.Exists(VmapBuildCache.DerivedPath(cacheDir)));
    }

    [Fact]
    public void Tier1Derived_RejectsCorruptTruncatedAndVersionMismatchedFiles()
    {
        VmapDocument doc = MakeRichDocument();
        var options = new VmapSurfaceOptions { CullOccludedFaces = true };
        string docHash = VmapBuildCache.ComputeDocumentHash(doc);
        string optionsKey = VmapBuildCache.ComputeOptionsKey(options);
        string cacheDir = VmapBuildCache.CacheDirFor(Path.Combine(_tempRoot, "corrupt.vmap"));

        IReadOnlyList<VmapSurface> built = VmapBuildCache.GetOrBuildSurfaces(doc, options, cacheDir, out _);
        string path = VmapBuildCache.DerivedPath(cacheDir);
        byte[] valid = File.ReadAllBytes(path);

        // Single flipped byte inside payload -> checksum fails -> returns false
        byte[] flipped = (byte[])valid.Clone();
        flipped[valid.Length / 2] ^= 0xFF;
        File.WriteAllBytes(path, flipped);
        Assert.False(VmapBuildCache.TryLoadDerived(cacheDir, docHash, optionsKey, out _));

        // Truncated file -> returns false
        File.WriteAllBytes(path, valid[..Math.Min(16, valid.Length)]);
        Assert.False(VmapBuildCache.TryLoadDerived(cacheDir, docHash, optionsKey, out _));

        // Version mismatch (with recomputed checksum!) -> returns false
        byte[] badVer = (byte[])valid.Clone();
        badVer[4] = 99;
        var sha = System.Security.Cryptography.SHA256.HashData(badVer.AsSpan(0, badVer.Length - 32));
        sha.CopyTo(badVer.AsSpan(badVer.Length - 32));
        File.WriteAllBytes(path, badVer);
        Assert.False(VmapBuildCache.TryLoadDerived(cacheDir, docHash, optionsKey, out _));

        // GetOrBuildSurfaces recovers cleanly from corrupt cache file
        IReadOnlyList<VmapSurface> recovered = VmapBuildCache.GetOrBuildSurfaces(doc, options, cacheDir, out bool hit);
        Assert.False(hit);
        AssertSurfacesEqual(built, recovered);
    }

    // =========================================================================
    //  P6 — Tier 2 Baked Cache (baked.vcache)
    // =========================================================================

    [Fact]
    public void Tier2Baked_RoundTripsNamedBlobs_AndRefusesStaleHashesWithClearReason()
    {
        VmapDocument doc = MakeRichDocument();
        string docHash = VmapBuildCache.ComputeDocumentHash(doc);
        string cacheDir = VmapBuildCache.CacheDirFor(Path.Combine(_tempRoot, "baked_arena.vmap"));

        // Missing file -> returns false with clear reason
        Assert.False(VmapBuildCache.TryLoadBaked(cacheDir, docHash, out VmapBakedCache? missing, out string? missingReason));
        Assert.Null(missing);
        Assert.False(string.IsNullOrWhiteSpace(missingReason));

        // Encode sample blobs for lightmaps, occluders, decor
        byte[] lightmapBytes = new byte[] { 10, 20, 30, 40, 50 };
        byte[] occluderBytes = VmapBuildCache.EncodeOccluderBlob(
            new[] { new Vector3(0, 0, 0), new Vector3(64, 0, 0), new Vector3(64, 64, 0) },
            new[] { 0, 1, 2 });
        byte[] decorBytes = Encoding.UTF8.GetBytes("decor-v1-payload");

        var toSave = new VmapBakedCache
        {
            DocumentHash = docHash,
            RecipeHash = "recipe-abc123",
        };
        toSave.SetBlob(VmapBakedCache.LightmapsBlob, lightmapBytes, version: 2);
        toSave.SetBlob(VmapBakedCache.OccludersBlob, occluderBytes, version: 1);
        toSave.SetBlob(VmapBakedCache.DecorBlob, decorBytes, version: 3);

        VmapBuildCache.SaveBaked(cacheDir, docHash, toSave);
        Assert.True(File.Exists(VmapBuildCache.BakedPath(cacheDir)));

        // Exact hit
        Assert.True(VmapBuildCache.TryLoadBaked(cacheDir, docHash, "recipe-abc123", out VmapBakedCache? loaded, out string? reason));
        Assert.Null(reason);
        Assert.NotNull(loaded);
        Assert.Equal(docHash, loaded!.DocumentHash);
        Assert.Equal("recipe-abc123", loaded.RecipeHash);
        Assert.True(loaded.TryGetBlob(VmapBakedCache.LightmapsBlob, out byte[]? lm));
        Assert.Equal(lightmapBytes, lm);
        Assert.Equal(2, loaded.GetBlobVersion(VmapBakedCache.LightmapsBlob));
        Assert.True(loaded.TryGetBlob(VmapBakedCache.OccludersBlob, out byte[]? occ));
        Assert.Equal(occluderBytes, occ);
        Assert.True(loaded.TryGetBlob(VmapBakedCache.DecorBlob, out byte[]? dec));
        Assert.Equal(decorBytes, dec);
        Assert.Equal(3, loaded.GetBlobVersion(VmapBakedCache.DecorBlob));

        // Decode occluder blob back into exact triangle mesh
        Assert.True(VmapBuildCache.TryDecodeOccluderBlob(occ!, out Vector3[] verts, out int[] indices));
        Assert.Equal(3, verts.Length);
        Assert.Equal(new[] { 0, 1, 2 }, indices);

        // Recipe hash mismatch -> refuses stale baked data with clear reason
        Assert.False(VmapBuildCache.TryLoadBaked(cacheDir, docHash, "recipe-changed", out VmapBakedCache? wrongRecipe, out string? recipeMiss));
        Assert.Null(wrongRecipe);
        Assert.Contains("recipe", recipeMiss!, StringComparison.OrdinalIgnoreCase);

        // Document edit -> document hash mismatch -> NEVER silently uses stale baked data!
        doc.Brushes[0].Faces[0].Material = "textures/test/edited";
        string editedHash = VmapBuildCache.ComputeDocumentHash(doc);
        Assert.False(VmapBuildCache.TryLoadBaked(cacheDir, editedHash, out VmapBakedCache? stale, out string? hashMiss));
        Assert.Null(stale);
        Assert.Contains("hash mismatch", hashMiss!, StringComparison.OrdinalIgnoreCase);

        // Corruption -> returns false with non-empty reason
        string bakedPath = VmapBuildCache.BakedPath(cacheDir);
        byte[] bytes = File.ReadAllBytes(bakedPath);
        bytes[^5] ^= 0xAA;
        File.WriteAllBytes(bakedPath, bytes);
        Assert.False(VmapBuildCache.TryLoadBaked(cacheDir, docHash, out VmapBakedCache? corrupt, out string? corruptReason));
        Assert.Null(corrupt);
        Assert.Contains("corrupt", corruptReason!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Tier2Baked_LoadsFromShippedPk3InVfs()
    {
        VmapDocument doc = MakeRichDocument();
        string docHash = VmapBuildCache.ComputeDocumentHash(doc);

        string staging = Path.Combine(_tempRoot, "pk3_stage");
        string vmapFile = Path.Combine(staging, "maps", "shipped.vmap");
        VmapPackage.Write(doc, vmapFile);

        var baked = new VmapBakedCache { DocumentHash = docHash };
        baked.SetBlob(VmapBakedCache.OccludersBlob, VmapBuildCache.EncodeOccluderBlob(
            new[] { Vector3.Zero, Vector3.UnitX * 64f, Vector3.UnitY * 64f },
            new[] { 0, 1, 2 }));
        VmapBuildCache.SaveBaked(VmapBuildCache.CacheDirFor(vmapFile), docHash, baked);

        string pk3Path = Path.Combine(_tempRoot, "shipped_vmap.pk3");
        ZipFile.CreateFromDirectory(staging, pk3Path);

        using var vfs = new VirtualFileSystem();
        Assert.True(vfs.Mount(pk3Path));

        ResolvedMap resolved = VmapMapSource.Resolve("shipped", vfs);
        Assert.Equal(ResolvedMapKind.Vmap, resolved.Kind);
        Assert.False(resolved.IsFileSystemPath);

        VmapDocument fromPk3 = VmapMapSource.Read(resolved, vfs);
        Assert.Equal(docHash, VmapBuildCache.ComputeDocumentHash(fromPk3));

        Assert.True(VmapBuildCache.TryLoadBakedFromVfs(vfs, resolved.Path, docHash, out VmapBakedCache? loaded, out string? miss));
        Assert.Null(miss);
        Assert.True(loaded!.TryGetBlob(VmapBakedCache.OccludersBlob, out byte[]? occ));
        Assert.True(VmapBuildCache.TryDecodeOccluderBlob(occ!, out Vector3[] verts, out int[] indices));
        Assert.Equal(3, verts.Length);
        Assert.Equal(3, indices.Length);

        // Inside a pk3, ResolveCacheDir falls back to the local writable cache root.
        string fallbackRoot = Path.Combine(_tempRoot, "local_cache");
        string? cacheDir = VmapMapSource.ResolveCacheDir(resolved, vfs, fallbackRoot);
        Assert.Equal(Path.Combine(fallbackRoot, "shipped.vmap.cache"), cacheDir);
    }

    // =========================================================================
    //  P5 — Map Discovery, Resolution Precedence & Normal DM Boot from .vmap
    // =========================================================================

    [Fact]
    public void MapDiscoveryAndResolution_PrefersBspWhenPresent_FallsBackToVmap_AndDeduplicates()
    {
        string gameRoot = Path.Combine(_tempRoot, "gamedir");
        string mapsDir = Path.Combine(gameRoot, "maps");
        Directory.CreateDirectory(mapsDir);

        // Map with BOTH .bsp and .vmap
        WriteMinimalFakeBsp(Path.Combine(mapsDir, "dual.bsp"));
        VmapPackage.Write(MakePlayableDmArena(), Path.Combine(mapsDir, "dual.vmap"));

        // Map with ONLY .bsp
        WriteMinimalFakeBsp(Path.Combine(mapsDir, "bsponly.bsp"));

        // Map with ONLY .vmap
        VmapPackage.Write(MakePlayableDmArena(), Path.Combine(mapsDir, "vmaponly.vmap"));

        // Non-playable entries that must be excluded
        VmapPackage.Write(MakePlayableDmArena(), Path.Combine(mapsDir, "b_prefab.vmap"));
        VmapPackage.Write(MakePlayableDmArena(), Path.Combine(mapsDir, "nested", "hidden.vmap"));

        using var vfs = new VirtualFileSystem();
        Assert.True(vfs.MountGameDir(gameRoot));

        // Discovery: includes bsponly, dual (once!), vmaponly; excludes b_prefab and nested/hidden.
        IReadOnlyList<string> discovered = VmapMapSource.DiscoverInstalledMaps(vfs);
        Assert.Equal(new[] { "bsponly", "dual", "vmaponly" }, discovered);

        // InstalledMaps helpers
        Assert.Equal("vmaponly", InstalledMaps.VmapName("maps/vmaponly.vmap"));
        Assert.Equal("vmaponly", InstalledMaps.MapName("maps/vmaponly.vmap"));
        Assert.Null(InstalledMaps.VmapName("maps/nested/hidden.vmap"));
        Assert.Null(InstalledMaps.VmapName("maps/b_prefab.vmap"));
        Assert.Equal("vmaponly", InstalledMaps.Stem("maps/vmaponly.vmap"));
        Assert.Equal("vmaponly", InstalledMaps.Stem("vmaponly.vmap"));

        // Bare name on dual map -> prefers .bsp!
        ResolvedMap dualBare = VmapMapSource.Resolve("dual", vfs);
        Assert.Equal(ResolvedMapKind.Bsp, dualBare.Kind);
        Assert.Equal("dual", dualBare.Stem);
        Assert.Equal("maps/dual.bsp", dualBare.Path);

        // Explicit .vmap request on dual map -> resolves .vmap!
        ResolvedMap dualVmap = VmapMapSource.Resolve("dual.vmap", vfs);
        Assert.Equal(ResolvedMapKind.Vmap, dualVmap.Kind);
        Assert.Equal("dual", dualVmap.Stem);
        Assert.Equal("maps/dual.vmap", dualVmap.Path);

        // Bare name on .vmap-only map -> resolves .vmap!
        ResolvedMap vmapOnly = VmapMapSource.Resolve("vmaponly", vfs);
        Assert.Equal(ResolvedMapKind.Vmap, vmapOnly.Kind);
        Assert.Equal("vmaponly", vmapOnly.Stem);
        Assert.Equal("maps/vmaponly.vmap", vmapOnly.Path);
        Assert.False(vmapOnly.IsFileSystemPath);

        // Loose VFS .vmap resolves its sidecar cache dir right beside the on-disk .vmap!
        string? looseCacheDir = VmapMapSource.ResolveCacheDir(vmapOnly, vfs);
        Assert.Equal(
            VmapBuildCache.CacheDirFor(Path.GetFullPath(Path.Combine(mapsDir, "vmaponly.vmap"))),
            looseCacheDir);

        // Direct filesystem path to a .vmap outside VFS
        string externalPath = Path.Combine(_tempRoot, "standalone.vmap");
        VmapPackage.Write(MakePlayableDmArena(), externalPath);
        ResolvedMap direct = VmapMapSource.Resolve(externalPath, vfs);
        Assert.Equal(ResolvedMapKind.Vmap, direct.Kind);
        Assert.True(direct.IsFileSystemPath);
        Assert.Equal("standalone", direct.Stem);

        // MapInfoCatalog generates metadata for a .vmap-only map with no .mapinfo and no .bsp!
        var catalog = new MapInfoCatalog(vfs);
        MapInfo info = catalog.Get("vmaponly");
        Assert.True(info.Generated);
        Assert.Equal("DM Vmap Test Arena", info.Title);
        Assert.Equal("VmapAuthor", info.Author);
        Assert.Contains("dm", info.SupportedGametypes);
        Assert.True((info.Features & MapFeatures.Weapons) != 0);
    }

    [Fact]
    public void VmapOnlyMap_BootsCleanlyInNormalDmMatchWithCollisionAndEntities()
    {
        string gameRoot = Path.Combine(_tempRoot, "dm_gamedir");
        string vmapFile = Path.Combine(gameRoot, "maps", "dm_vmap_test.vmap");
        VmapPackage.Write(MakePlayableDmArena(), vmapFile);

        using var vfs = new VirtualFileSystem();
        Assert.True(vfs.MountGameDir(gameRoot));

        // 1. Resolve and read purely from VFS (no .bsp exists anywhere!)
        ResolvedMap resolved = VmapMapSource.Resolve("dm_vmap_test", vfs);
        Assert.Equal(ResolvedMapKind.Vmap, resolved.Kind);

        VmapDocument doc = VmapMapSource.Read(resolved, vfs);
        string docHash = VmapBuildCache.ComputeDocumentHash(doc);
        Assert.Equal(64, docHash.Length);

        // 2. Gametype filter drops the CTF-only barrier (*2) in DM
        var dmCtx = new MapEntityFilter.GametypeContext("dm", TeamPlay: false, HaveTeamSpawns: false);
        HashSet<int> dropped = MapEntityFilter.DroppedSubmodels(doc, dmCtx);
        Assert.Contains(2, dropped);

        // 3. Build collision from VmapCollisionBuilder (dropping CTF-only submodel)
        BspCollisionBuilder.Result built = VmapCollisionBuilder.Build(doc, dropped);
        Assert.NotNull(built.World);

        // func_door brush entity was converted to an inline submodel and received a "*N" model key
        BspCollisionBuilder.Submodel doorSubmodel = Assert.Single(built.Submodels);
        Assert.StartsWith("*", doorSubmodel.Name, StringComparison.Ordinal);

        // 4. Build entities and boot a normal DM GameWorld (outside editor gametype!)
        List<EntityDict> entities = EntityDict.FromVmapDocument(doc);
        Assert.Contains(entities, e => e.ClassName == "info_player_deathmatch");
        Assert.Contains(entities, e => e.ClassName == "weapon_vortex");
        Assert.Contains(entities, e => e.ClassName == "func_door" && e.Fields.TryGetValue("model", out string? m) && m == doorSubmodel.Name);

        var world = new GameWorld(built.World, entities)
        {
            MapName = resolved.Stem,
            BrushModels = built.Submodels,
        };
        world.Boot("dm");

        Assert.NotNull(world.GameType);
        Assert.Equal("dm", world.GameType!.NetName);
        Assert.Null(world.MapBsp); // no .bsp required!

        // Floor trace from (0, 0, 64) down to (0, 0, -64) hits solid floor at z = 0
        TraceResult floorHit = world.Services.Trace.Trace(
            new Vector3(0, 0, 64),
            new Vector3(-16, -16, -24), new Vector3(16, 16, 45),
            new Vector3(0, 0, -64),
            MoveFilter.WorldOnly, null);
        Assert.True(floorHit.Fraction < 1f, "Expected player hull trace to collide with .vmap floor");
        Assert.InRange(floorHit.EndPos.Z, 23.5f, 24.5f); // bottom of box (-24) rests on z = 0

        // CTF-only barrier at y in [112, 144] must NOT block in DM
        TraceResult ctfGap = world.Services.Trace.Trace(
            new Vector3(0, 64, 64),
            new Vector3(-8, -8, -8), new Vector3(8, 8, 8),
            new Vector3(0, 200, 64),
            MoveFilter.WorldOnly, null);
        Assert.Equal(1f, ctfGap.Fraction);

        // Spawn points and map entities actually spawned in GameWorld
        var spawnedEntities = world.Services.EntityTable.All.Where(e => e is not null && !e.IsFreed).ToList();
        Assert.True(spawnedEntities.Count(e => e.ClassName == "info_player_deathmatch") >= 2,
            "Expected both DM spawn points to spawn from .vmap");

        // Join a player, spawn them, and step the match — player lands cleanly on the .vmap floor!
        Player player = world.Clients.ClientConnect(netName: "VmapTester").Player;
        Assert.True(world.Clients.Join(player));
        Assert.True(world.Clients.Spawn(player));
        for (int t = 0; t < 40; t++)
            world.Frame(1f / 72f);

        Assert.True(player.Origin.Z >= 0f && player.Origin.Z < 200f,
            $"Player should stand on .vmap floor, got Z={player.Origin.Z}");
    }

    [Fact]
    public void VmapOnlyMap_RespectsGametypeFilterAcrossCtfAndTdm()
    {
        VmapDocument doc = MakePlayableDmArena();

        // In CTF, the "+ctf" func_wall (*2) MUST NOT be dropped!
        var ctfCtx = new MapEntityFilter.GametypeContext("ctf", TeamPlay: true, HaveTeamSpawns: false);
        HashSet<int> ctfDropped = MapEntityFilter.DroppedSubmodels(doc, ctfCtx);
        Assert.DoesNotContain(2, ctfDropped);

        BspCollisionBuilder.Result ctfBuilt = VmapCollisionBuilder.Build(doc, ctfDropped);
        Assert.Equal(2, ctfBuilt.Submodels.Count); // both func_door and CTF-only func_wall (*2)

        // In TDM, the "+ctf" func_wall (*2) IS dropped!
        var tdmCtx = new MapEntityFilter.GametypeContext("tdm", TeamPlay: true, HaveTeamSpawns: false);
        HashSet<int> tdmDropped = MapEntityFilter.DroppedSubmodels(doc, tdmCtx);
        Assert.Contains(2, tdmDropped);

        BspCollisionBuilder.Result tdmBuilt = VmapCollisionBuilder.Build(doc, tdmDropped);
        Assert.Single(tdmBuilt.Submodels);
    }

    [Fact]
    public void OptionsKey_ReflectsVisibilityRegionAndHiddenSets()
    {
        var visA = new VmapVisibility();
        var optA = new VmapSurfaceOptions { Visibility = visA };
        string keyBaseline = VmapBuildCache.ComputeOptionsKey(optA);

        visA.HiddenBrushIds.Add(42);
        string keyHiddenBrush = VmapBuildCache.ComputeOptionsKey(optA);
        Assert.NotEqual(keyBaseline, keyHiddenBrush);

        visA.SetRegion(new Vector3(-128, -128, -64), new Vector3(128, 128, 64));
        string keyWithRegion = VmapBuildCache.ComputeOptionsKey(optA);
        Assert.NotEqual(keyHiddenBrush, keyWithRegion);

        // Set iteration order does not affect HiddenSubmodels signature
        var optOrder1 = new VmapSurfaceOptions { HiddenSubmodels = new HashSet<int> { 1, 5, 3 } };
        var optOrder2 = new VmapSurfaceOptions { HiddenSubmodels = new HashSet<int> { 5, 3, 1 } };
        Assert.Equal(VmapBuildCache.ComputeOptionsKey(optOrder1), VmapBuildCache.ComputeOptionsKey(optOrder2));
    }

    [Fact]
    public void UserVmapLookup_SkyboxAndBounds_AndCorruptOccluderBlobRejection()
    {
        // User-saved .vmap lookup when absent from VFS
        string savedPath = Path.Combine(_tempRoot, "saved_by_editor.vmap");
        VmapDocument doc = MakePlayableDmArena();
        doc.Worldspawn()!.Fields["sky"] = "env/test_sky";
        VmapPackage.Write(doc, savedPath);

        using var emptyVfs = new VirtualFileSystem();
        ResolvedMap fromUser = VmapMapSource.Resolve("saved_by_editor", emptyVfs,
            stem => stem == "saved_by_editor" ? savedPath : null);
        Assert.Equal(ResolvedMapKind.Vmap, fromUser.Kind);
        Assert.True(fromUser.IsFileSystemPath);
        Assert.Equal(savedPath, fromUser.Path);
        Assert.True(VmapMapSource.MapExists("saved_by_editor", emptyVfs,
            stem => stem == "saved_by_editor" ? savedPath : null));

        // Skybox resolution on VmapDocument
        Assert.Equal("env/test_sky", VortexArena.Formats.Materials.SkyboxPaths.ResolveName(doc, _ => null));

        // Bounds computation on VmapDocument
        Assert.True(VmapMapSource.TryComputeBounds(doc, out Vector3 mins, out Vector3 maxs));
        Assert.Equal(new Vector3(-512, -512, -32), mins);
        Assert.Equal(new Vector3(512, 512, 256), maxs);

        // Corrupt occluder blob rejection
        Assert.False(VmapBuildCache.TryDecodeOccluderBlob(ReadOnlySpan<byte>.Empty, out _, out _));
        Assert.False(VmapBuildCache.TryDecodeOccluderBlob(Encoding.ASCII.GetBytes("NOPE123456789012"), out _, out _));

        byte[] goodOcc = VmapBuildCache.EncodeOccluderBlob(
            new[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitY },
            new[] { 0, 1, 2 });
        byte[] badIndexOcc = (byte[])goodOcc.Clone();
        // Overwrite last index (2) with out-of-bounds index 99
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(badIndexOcc.AsSpan(badIndexOcc.Length - 4), 99);
        Assert.False(VmapBuildCache.TryDecodeOccluderBlob(badIndexOcc, out _, out _));
    }

    /// <summary>Hiding the parts of a wall that decoration covers needs to know which face each triangle came from, also from the cache.</summary>
    [Fact]
    public void EveryVertexKnowsItsFaceAlsoFromTheCache()
    {
        var doc = new VmapDocument();
        for (int i = 0; i < 4; i++)
            doc.Brushes.Add(MakeBox(i + 1, new Vector3(i * 100, 0, 0), new Vector3(i * 100 + 64, 64, 64)));
        IReadOnlyList<VmapSurface> built = VmapGeometryBuilder.BuildSurfaces(doc);
        Assert.NotEmpty(built);
        Check(built);

        VmapBuildCache.SaveDerived(_tempRoot, "hash", "key", built);
        Assert.True(VmapBuildCache.TryLoadDerived(_tempRoot, "hash", "key", out IReadOnlyList<VmapSurface> loaded));
        Assert.Equal(built.Select(s => s.Sources.Count), loaded.Select(s => s.Sources.Count));
        Check(loaded);

        void Check(IReadOnlyList<VmapSurface> surfaces)
        {
            var seen = new HashSet<(int, int)>();
            foreach (VmapSurface s in surfaces)
                for (int v = 0; v < s.VertexCount; v++)
                {
                    (int id, int face) = s.SourceOf(v);
                    VmapFace from = doc.Brushes.Single(b => b.Id == id).Faces[face];
                    Assert.Equal(from.Plane.Normal, s.Normals[v]);
                    Assert.InRange(Vector3.Dot(from.Plane.Normal, s.Positions[v]) - from.Plane.Dist, -.01f, .01f);
                    seen.Add((id, face));
                }
            Assert.Equal(4 * 6, seen.Count);
        }
    }

    [Fact]
    public void VmapOccluderBaker_TryBakeToCache_IncludesStaticOpaqueWorldBrushes_ExcludesMovingLiquidsTransparentAndSmallDetail()
    {
        var doc = new VmapDocument();
        doc.Entities.Add(new VmapEntity { Id = 1, ClassName = "worldspawn" });

        // 1. Large static opaque solid wall (256x32x256 -> face area 65,536 qu^2 >= 512) -> INCLUDED.
        VmapBrush staticWall = MakeBox(1, new Vector3(0, 0, 0), new Vector3(256, 32, 256), "textures/stone/wall01");
        staticWall.ContentFlags = 0x1; // CONTENTS_SOLID
        doc.Brushes.Add(staticWall);

        // 2. Editor-authored solid wall with ContentFlags == 0 (unset -> solid by default) -> INCLUDED.
        VmapBrush editorWall = MakeBox(2, new Vector3(512, 0, 0), new Vector3(768, 32, 256), "textures/concrete/wall02");
        editorWall.ContentFlags = 0;
        doc.Brushes.Add(editorWall);

        // 3. Moving door submodel (SubmodelIndex > 0) -> EXCLUDED (never occlude behind moving doors).
        VmapBrush door = MakeBox(3, new Vector3(1024, 0, 0), new Vector3(1280, 32, 256), "textures/metal/door01");
        door.SubmodelIndex = 1;
        door.ContentFlags = 0x1;
        doc.Brushes.Add(door);

        // 4. Non-worldspawn entity brush (SubmodelIndex == 0, owned by func_wall) -> EXCLUDED.
        VmapBrush funcWall = MakeBox(4, new Vector3(1536, 0, 0), new Vector3(1792, 32, 256), "textures/stone/wall01");
        funcWall.ContentFlags = 0x1;
        doc.Brushes.Add(funcWall);
        doc.Entities.Add(new VmapEntity { Id = 2, ClassName = "func_wall", BrushIds = { 4 } });

        // 5. Water volume (CONTENTS_WATER) -> EXCLUDED.
        VmapBrush water = MakeBox(5, new Vector3(2048, 0, 0), new Vector3(2304, 256, 64), "textures/liquids_water/pool");
        water.ContentFlags = 0x20;
        doc.Brushes.Add(water);

        // 6. Warpzone window brush -> EXCLUDED.
        VmapBrush warp = MakeBox(6, new Vector3(2560, 0, 0), new Vector3(2816, 32, 256), "textures/common/warpzone");
        warp.ContentFlags = 0x1;
        doc.Brushes.Add(warp);

        // 7. Glass/grate transparent wall -> EXCLUDED by headless conservative filter.
        VmapBrush glass = MakeBox(7, new Vector3(3072, 0, 0), new Vector3(3328, 32, 256), "textures/facility/glass_window");
        glass.ContentFlags = 0x1;
        doc.Brushes.Add(glass);

        // 8. Tiny detail brush (16x16x16 -> triangle area 128 qu^2 < 512 threshold) -> EXCLUDED.
        VmapBrush tiny = MakeBox(8, new Vector3(3584, 0, 0), new Vector3(3600, 16, 16), "textures/stone/wall01");
        tiny.ContentFlags = 0x1;
        doc.Brushes.Add(tiny);

        var opts = new VmapOccluderBakeOptions { MinTriangleArea = 512f };
        var cache1 = new VmapBakedCache { DocumentHash = "occ_hash" };
        var cache2 = new VmapBakedCache { DocumentHash = "occ_hash" };
        Assert.True(VmapOccluderBaker.TryBakeToCache(doc, cache1, opts));
        Assert.True(VmapOccluderBaker.TryBakeToCache(doc, cache2, opts));

        Assert.True(cache1.TryGetBlob(VmapBakedCache.OccludersBlob, out byte[]? blob1));
        Assert.True(cache2.TryGetBlob(VmapBakedCache.OccludersBlob, out byte[]? blob2));
        Assert.Equal(blob1, blob2); // Deterministic encoding.

        Assert.True(VmapBuildCache.TryDecodeOccluderBlob(blob1!, out Vector3[] verts, out int[] indices));
        Assert.True(indices.Length > 0 && indices.Length % 3 == 0);

        // Every emitted vertex must come ONLY from brush 1 (x in [0, 256]) or brush 2 (x in [512, 768]).
        Assert.All(verts, v => Assert.True(
            (v.X >= -0.01f && v.X <= 256.01f) || (v.X >= 512f - 0.01f && v.X <= 768.01f),
            $"Unexpected occluder vertex from excluded brush at X={v.X}"));
        Assert.Contains(verts, v => v.X <= 256.01f);
        Assert.Contains(verts, v => v.X >= 511.99f && v.X <= 768.01f);

        // Explicit shader predicate overrides name heuristic cleanly.
        var customCache = new VmapBakedCache { DocumentHash = "occ_hash" };
        Assert.True(VmapOccluderBaker.TryBakeToCache(doc, customCache, new VmapOccluderBakeOptions
        {
            MinTriangleArea = 512f,
            IsOpaqueMaterial = mat => mat.Contains("wall01", StringComparison.Ordinal),
        }));
        Assert.True(customCache.TryGetBlob(VmapBakedCache.OccludersBlob, out byte[]? customBlob));
        Assert.True(VmapBuildCache.TryDecodeOccluderBlob(customBlob!, out Vector3[] customVerts, out _));
        Assert.All(customVerts, v => Assert.InRange(v.X, -0.01f, 256.01f));

        // Re-baking an empty document clears any stale occluder blob and reports modification once.
        Assert.True(VmapOccluderBaker.TryBakeToCache(new VmapDocument(), customCache, opts));
        Assert.False(customCache.TryGetBlob(VmapBakedCache.OccludersBlob, out _));
        Assert.False(VmapOccluderBaker.TryBakeToCache(new VmapDocument(), customCache, opts));
    }
}
