using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using VortexArena.Common.Atmosphere;
using VortexArena.Decor;
using VortexArena.Engine.Collision;
using VortexArena.Formats.Vmap;
using VortexArena.Formats.Lighting;
using Xunit;

namespace VortexArena.Tests.Decor;

/// <summary>
/// Comprehensive test suite for Phase 5 D20:
/// <list type="bullet">
///   <item><see cref="DecorRuntimePolicy"/> O5-B enforcement (map recipe decides, zero player override,
///         greybox/<c>none</c> returns null, missing theme degrades with warning).</item>
///   <item>P6 <see cref="VmapBakedCache"/> (<c>"decor"</c> blob) hit/miss/invalidation across seed, style,
///         variant, dial, geometry, and theme content hash changes, plus multi-blob preservation.</item>
///   <item><see cref="DecorHeadlessRunner"/> end-to-end <c>.vmap</c> / <c>.map</c> / <c>.bsp</c> intake,
///         <c>--out</c>, <c>--in-place</c>, <c>--bake-cache</c>, <c>--bake-materials</c>, <c>--list-styles</c>,
///         and error handling.</item>
///   <item>S2 / O5-B audit of <see cref="EditorCvarRegistry"/> ensuring no player-override decoration cvar exists.</item>
/// </list>
/// </summary>
public sealed class DecorCliAndPolicyTests
{
    private const int Q3ContentsSolid = 0x00000001;

    private static string ShippedThemesDir
    {
        get
        {
            Assert.NotEqual(TestPaths.Unresolved, TestPaths.RepoRoot);
            return Path.Combine(TestPaths.RepoRoot, "data", "decor", "themes");
        }
    }

    private static DecorThemeCatalog LoadShippedCatalog()
    {
        DecorThemeCatalog catalog = DecorThemeCatalog.LoadFromDirectories([ShippedThemesDir]);
        Assert.Empty(catalog.LoadErrors);
        Assert.Equal(41, catalog.Packs.Count);
        return catalog;
    }

    // =============================================================================================
    //  Hermetic Test Map Builders (.vmap, .map, minimal IBSP v46)
    // =============================================================================================

    private static VmapBrush MakeBox(int id, Vector3 min, Vector3 max, string material = "textures/exx/base_wall01")
    {
        var b = new VmapBrush { Id = id, ContentFlags = Q3ContentsSolid };
        void Face(Vector3 n, float d) => b.Faces.Add(new VmapFace
        {
            Plane = new VmapPlane(n, d),
            Material = material,
            Projection = VmapTexProjection.AxialFor(n),
            ContentFlags = Q3ContentsSolid,
        });

        Face(new Vector3(1, 0, 0), max.X);
        Face(new Vector3(-1, 0, 0), -min.X);
        Face(new Vector3(0, 1, 0), max.Y);
        Face(new Vector3(0, -1, 0), -min.Y);
        Face(new Vector3(0, 0, 1), max.Z);
        Face(new Vector3(0, 0, -1), -min.Z);
        b.IsToolBrush = b.ClassifyToolBrush();
        return b;
    }

    private static VmapEntity MakePointEntity(int id, string className, Vector3 origin)
    {
        var e = new VmapEntity { Id = id, ClassName = className };
        e.Fields["classname"] = className;
        e.SetOrigin(origin);
        return e;
    }

    /// <summary>
    /// Build a compact sealed two-room arena (Main Hall + Doorway + Side Room + Pillar + Spawns)
    /// that interprets, solves, and passes D14 fairness quickly and deterministically.
    /// </summary>
    private static VmapDocument BuildTwoRoomArena(string name = "test_d20_arena")
    {
        const float wall = 32f;
        var doc = new VmapDocument { Manifest = new VmapManifest { Name = name, Title = name } };
        doc.Entities.Add(new VmapEntity { Id = 1, ClassName = "worldspawn" });

        // Floor & Ceiling across X in [0, 768], Y in [0, 384], Z in [0, 224]
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(-wall, -wall, -wall), new Vector3(768f + wall, 384f + wall, 0f), "textures/trak5x/base/base_base1b"));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(-wall, -wall, 224f), new Vector3(768f + wall, 384f + wall, 224f + wall), "textures/trak5x/base/base_base1c"));

        // Perimeter walls
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(-wall, 0f, 0f), new Vector3(0f, 384f, 224f)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(768f, 0f, 0f), new Vector3(768f + wall, 384f, 224f)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(-wall, -wall, 0f), new Vector3(768f + wall, 0f, 224f)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(-wall, 384f, 0f), new Vector3(768f + wall, 384f + wall, 224f)));

        // Partition wall at X in [384, 416] with doorway at Y in [128, 256], Z in [0, 128]
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(384f, 0f, 0f), new Vector3(416f, 128f, 224f)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(384f, 256f, 0f), new Vector3(416f, 384f, 224f)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(384f, 128f, 128f), new Vector3(416f, 256f, 224f)));

        // Center pillar in Room A
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(176f, 176f, 0f), new Vector3(208f, 208f, 224f)));

        // Spawns in both rooms
        doc.Entities.Add(MakePointEntity(doc.NextEntityId(), "info_player_deathmatch", new Vector3(96f, 192f, 24f)));
        doc.Entities.Add(MakePointEntity(doc.NextEntityId(), "info_player_deathmatch", new Vector3(608f, 192f, 24f)));

        return doc;
    }

    [Fact]
    public void MapLighting_SealedWallStopsDirectAndIndirectButDoorwayTransmits()
    {
        var doc = BuildTwoRoomArena();
        var light = MakePointEntity(doc.NextEntityId(), "light", new(320, 192, 72));
        light.Fields["_color"] = "1 0 0";
        doc.Entities.Add(light);
        var fields = doc.Worldspawn()!.Fields;
        fields[MapLighting.Key] = "q3map2";
        Assert.Throws<ArgumentException>(() => new MapBake(doc));
        var emitter = MapEmitter.Read(doc).Single();
        Vector3 Direct(Vector3 point, Vector3 normal)
        {
            Vector3 direction = default;
            return emitter.Sample(point + normal * .4f, normal, new LightTrace(LightTrace.World(doc)), ref direction);
        }
        Assert.True(Direct(new(480, 192, 0), Vector3.UnitZ).X > .1f);
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new(384, 128, 0), new(416, 256, 128)));
        Assert.Equal(Vector3.Zero, Direct(new(480, 192, 0), Vector3.UnitZ));
        fields[MapLighting.Key] = "enhanced 32 32 0 0";
        var closed = new MapBake(doc);
        var dark = closed.Sample(new(480, 192, 0), Vector3.UnitZ).Light;
        Assert.Equal(dark.X, dark.Y);
        Assert.InRange(dark.X, .01f, .06f);
        // The pillar hides the red source from this wall, but the ceiling can relay light.
        Vector3 behind = new(0, 192, 96);
        Assert.Equal(Vector3.Zero, Direct(behind, Vector3.UnitX));
        var indirect = closed.Sample(behind, Vector3.UnitX).Light;
        Assert.True(indirect.X > indirect.Y);
    }

    [Fact]
    public void MapLighting_CacheRejectsLightGeometrySettingsAndOldBlobChanges()
    {
        var doc = BuildTwoRoomArena();
        var fields = doc.Worldspawn()!.Fields;
        fields[MapLighting.Key] = "enhanced 32 3 2 1";
        var light = MakePointEntity(doc.NextEntityId(), "light", new(320, 192, 72));
        doc.Entities.Add(light);
        string hash = VmapBuildCache.ComputeDocumentHash(doc);
        var atlas = new MapBake(doc).Bake(doc);
        var cache = new VmapBakedCache { DocumentHash = hash };
        var bytes = atlas.Serialize();
        cache.SetBlob(VmapBakedCache.LightmapsBlob, bytes);
        VmapLightmapAtlas? Load() => MapBake.Cached(cache, VmapBuildCache.ComputeDocumentHash(doc), MapLighting.Read(doc));
        Assert.Null(Load());
        cache.SetBlob(VmapBakedCache.LightmapsBlob, bytes, MapBake.BlobVersion);
        Assert.Equal(bytes, Load()!.Serialize());
        Assert.Equal(bytes, new MapBake(doc).Bake(doc).Serialize());
        cache.SetBlob(VmapBakedCache.LightmapsBlob, bytes, 3);
        Assert.Null(Load()); // retired compiler projections are never accepted
        cache.SetBlob(VmapBakedCache.LightmapsBlob, [1, 2, 3], MapBake.BlobVersion);
        Assert.Null(Load());
        cache.SetBlob(VmapBakedCache.LightmapsBlob, bytes, MapBake.BlobVersion);
        fields["_vx_light_source"] = "another-bsp";
        Assert.Null(Load());
        fields.Remove("_vx_light_source");
        light.Fields["light"] = "450";
        Assert.Null(Load());
        light.Fields.Remove("light");
        fields[MapLighting.Key] = "enhanced 32 3 2 1 2";
        Assert.Null(Load());
        fields[MapLighting.Key] = "enhanced 32 3 2 0";
        Assert.Null(Load());
        fields[MapLighting.Key] = "enhanced 32 3 2 1";
        doc.Brushes.RemoveAt(0);
        Assert.Null(Load());
    }

    // The two rooms with an opening to the sky over the side room.
    private static VmapDocument BuildOpenArena(string sky)
    {
        var doc = BuildTwoRoomArena();
        doc.Brushes.RemoveAll(b => b.Faces.Any(f => f.Plane.Normal.Z < 0 && f.Plane.Dist == -224f));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new(-32, -32, 224), new(416, 416, 256)));
        var open = MakeBox(doc.NextBrushId(), new(416, -32, 224), new(800, 416, 256), "textures/skies/test");
        foreach (var face in open.Faces) face.SurfaceFlags |= VmapGeometryBuilder.SurfaceSky;
        doc.Brushes.Add(open);
        doc.Worldspawn()!.Fields[AtmoKeys.Sky] = sky;
        return doc;
    }

    [Fact]
    public void MapLighting_SkyLightsOpenGroundAndCastsShadows()
    {
        // The sun stands to the east at half height, so the 224 unit wall shades the eastern half of the side room.
        var doc = BuildOpenArena("clear_noon sun_az=0 sun_el=45");
        var fields = doc.Worldspawn()!.Fields;
        foreach (string settings in new[] { "enhanced 32 32 0 0", "enhanced 32 0 0 0 0" })
        {
            fields[MapLighting.Key] = settings;
            var bake = new MapBake(doc);
            float Floor(float x) => bake.Sample(new(x, 192, 0), Vector3.UnitZ).Light.X;
            float sunny = Floor(480), shaded = Floor(700), indoors = Floor(96);
            Assert.True(sunny > shaded * 1.4f && shaded > indoors * 2f, $"{settings}: {sunny} {shaded} {indoors}");
            Assert.InRange(sunny, .3f, 1.2f);
            fields[AtmoKeys.Light] = SkyLighting.KeepMapLight;
            Assert.True(new MapBake(doc).Sample(new(480, 192, 0), Vector3.UnitZ).Light.X < shaded);
            fields.Remove(AtmoKeys.Light);
        }
    }

    [Fact]
    public void DecorationTakesItsDaylightFromTheProceduralSky()
    {
        var doc = BuildOpenArena("clear_noon sun_az=0 sun_el=45");
        var catalog = LoadShippedCatalog();
        Assert.True(catalog.TryGetById("jungle_ruin", out var theme));
        DecorReviewSettings.Configure(doc, theme);
        var map = MapInterpreter.Interpret(doc);
        var noon = DecorSolver.Solve(doc, map, theme!).EffectiveVariant;
        Assert.InRange(Vector3.Distance(noon.SunDirection, SkyRadiance.Direction(0, 45)), 0, .001f);
        doc.Worldspawn()!.Fields[AtmoKeys.Sky] = "clear_noon sun_az=0 sun_el=2";
        var dusk = DecorSolver.Solve(doc, map, theme!).EffectiveVariant;
        Assert.True(dusk.SunColor.X / dusk.SunColor.Z > noon.SunColor.X / noon.SunColor.Z);
        doc.Worldspawn()!.Fields[AtmoKeys.Light] = SkyLighting.KeepMapLight;
        var own = DecorSolver.Solve(doc, map, theme!).EffectiveVariant;
        doc.Worldspawn()!.Fields.Remove(AtmoKeys.Sky);
        Assert.Equal(DecorSolver.Solve(doc, map, theme!).EffectiveVariant.SunColor, own.SunColor);
        Assert.NotEqual(noon.SunDirection, own.SunDirection);
    }

    [Fact]
    public void MapLighting_ThemeCacheRebuildsAfterBudgetChange()
    {
        var doc = BuildTwoRoomArena();
        var catalog = LoadShippedCatalog();
        Assert.True(catalog.TryGetById("jungle_ruin", out var theme));
        DecorReviewSettings.Configure(doc, theme);
        var fields = doc.Worldspawn()!.Fields;
        fields[MapLighting.Key] = "enhanced 24 8 4 1";
        var cache = new VmapBakedCache();
        var first = DecorRuntimePolicy.ResolveForRuntime(doc, catalog, out var cold, cache);
        Assert.NotNull(first);
        Assert.False(cold.CacheHit);
        var second = DecorRuntimePolicy.ResolveForRuntime(doc, catalog, out var warm, cache);
        Assert.True(warm.CacheHit);
        Assert.Equal(first.SolutionFingerprint, second!.SolutionFingerprint);
        cache.SetBlob(VmapBakedCache.LightmapsBlob, [1, 2, 3], MapBake.BlobVersion);
        fields[MapLighting.Key] = "enhanced 24 0 0 0";
        var third = DecorRuntimePolicy.ResolveForRuntime(doc, catalog, out var changed, cache);
        Assert.False(changed.CacheHit);
        Assert.False(cache.TryGetBlob(VmapBakedCache.LightmapsBlob, out _));
        Assert.NotEqual(first.SolutionFingerprint, third!.SolutionFingerprint);
    }

    private static string BuildMinimalQuakeMapText()
    {
        var sb = new StringBuilder();
        sb.AppendLine("{");
        sb.AppendLine("\"classname\" \"worldspawn\"");
        AppendMapBox(sb, -32, -32, -32, 352, 352, 0);     // floor
        AppendMapBox(sb, -32, -32, 192, 352, 352, 224);   // ceiling
        AppendMapBox(sb, -32, 0, 0, 0, 320, 192);         // west
        AppendMapBox(sb, 320, 0, 0, 352, 320, 192);       // east
        AppendMapBox(sb, -32, -32, 0, 352, 0, 192);       // south
        AppendMapBox(sb, -32, 320, 0, 352, 352, 192);     // north
        sb.AppendLine("}");
        sb.AppendLine("{");
        sb.AppendLine("\"classname\" \"info_player_deathmatch\"");
        sb.AppendLine("\"origin\" \"160 160 32\"");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static void AppendMapBox(StringBuilder sb, int x0, int y0, int z0, int x1, int y1, int z1)
    {
        // Quake .map planes use clockwise winding when viewed from outside the brush (outward normal).
        sb.AppendLine("{");
        sb.AppendLine($"( {x1} {y0} {z0} ) ( {x1} {y0} {z1} ) ( {x1} {y1} {z1} ) textures/exx/base_wall01 0 0 0 1 1"); // +X
        sb.AppendLine($"( {x0} {y1} {z0} ) ( {x0} {y1} {z1} ) ( {x0} {y0} {z1} ) textures/exx/base_wall01 0 0 0 1 1"); // -X
        sb.AppendLine($"( {x1} {y1} {z0} ) ( {x1} {y1} {z1} ) ( {x0} {y1} {z1} ) textures/exx/base_wall01 0 0 0 1 1"); // +Y
        sb.AppendLine($"( {x0} {y0} {z0} ) ( {x0} {y0} {z1} ) ( {x1} {y0} {z1} ) textures/exx/base_wall01 0 0 0 1 1"); // -Y
        sb.AppendLine($"( {x0} {y0} {z1} ) ( {x0} {y1} {z1} ) ( {x1} {y1} {z1} ) textures/exx/base_wall01 0 0 0 1 1"); // +Z
        sb.AppendLine($"( {x0} {y1} {z0} ) ( {x0} {y0} {z0} ) ( {x1} {y0} {z0} ) textures/exx/base_wall01 0 0 0 1 1"); // -Z
        sb.AppendLine("}");
    }

    /// <summary>Build a minimal valid IBSP v46 binary buffer containing a sealed 6-brush room + player spawn.</summary>
    private static byte[] BuildMinimalIbsp46Bytes()
    {
        var boxes = new (Vector3 Min, Vector3 Max)[]
        {
            (new(-32, -32, -32), new(352, 352, 0)),
            (new(-32, -32, 192), new(352, 352, 224)),
            (new(-32, 0, 0), new(0, 320, 192)),
            (new(320, 0, 0), new(352, 320, 192)),
            (new(-32, -32, 0), new(352, 0, 192)),
            (new(-32, 320, 0), new(352, 352, 192)),
        };

        string entitiesText =
            "{\n\"classname\" \"worldspawn\"\n}\n" +
            "{\n\"classname\" \"info_player_deathmatch\"\n\"origin\" \"160 160 32\"\n}\n\0";
        byte[] entBytes = Encoding.ASCII.GetBytes(entitiesText);

        // Textures lump: 1 entry (72 bytes: name[64] + surfaceFlags + contentFlags)
        byte[] texBytes = new byte[72];
        byte[] texName = Encoding.ASCII.GetBytes("textures/exx/base_wall01");
        Buffer.BlockCopy(texName, 0, texBytes, 0, texName.Length);
        BitConverter.TryWriteBytes(texBytes.AsSpan(64, 4), 0);
        BitConverter.TryWriteBytes(texBytes.AsSpan(68, 4), Q3ContentsSolid);

        // Planes (16 bytes each) + BrushSides (8 bytes each) + Brushes (12 bytes each)
        var planeList = new List<(Vector3 N, float D)>();
        var sideList = new List<(int PlaneIdx, int TexIdx)>();
        var brushList = new List<(int FirstSide, int NumSides, int TexIdx)>();

        foreach ((Vector3 min, Vector3 max) in boxes)
        {
            int firstSide = sideList.Count;
            (Vector3 N, float D)[] faces =
            [
                (new Vector3(1, 0, 0), max.X),
                (new Vector3(-1, 0, 0), -min.X),
                (new Vector3(0, 1, 0), max.Y),
                (new Vector3(0, -1, 0), -min.Y),
                (new Vector3(0, 0, 1), max.Z),
                (new Vector3(0, 0, -1), -min.Z),
            ];
            foreach ((Vector3 n, float d) in faces)
            {
                int pi = planeList.Count;
                planeList.Add((n, d));
                sideList.Add((pi, 0));
            }
            brushList.Add((firstSide, 6, 0));
        }

        byte[] planeBytes = new byte[planeList.Count * 16];
        for (int i = 0; i < planeList.Count; i++)
        {
            int off = i * 16;
            BitConverter.TryWriteBytes(planeBytes.AsSpan(off + 0, 4), planeList[i].N.X);
            BitConverter.TryWriteBytes(planeBytes.AsSpan(off + 4, 4), planeList[i].N.Y);
            BitConverter.TryWriteBytes(planeBytes.AsSpan(off + 8, 4), planeList[i].N.Z);
            BitConverter.TryWriteBytes(planeBytes.AsSpan(off + 12, 4), planeList[i].D);
        }

        byte[] brushBytes = new byte[brushList.Count * 12];
        for (int i = 0; i < brushList.Count; i++)
        {
            int off = i * 12;
            BitConverter.TryWriteBytes(brushBytes.AsSpan(off + 0, 4), brushList[i].FirstSide);
            BitConverter.TryWriteBytes(brushBytes.AsSpan(off + 4, 4), brushList[i].NumSides);
            BitConverter.TryWriteBytes(brushBytes.AsSpan(off + 8, 4), brushList[i].TexIdx);
        }

        byte[] sideBytes = new byte[sideList.Count * 8];
        for (int i = 0; i < sideList.Count; i++)
        {
            int off = i * 8;
            BitConverter.TryWriteBytes(sideBytes.AsSpan(off + 0, 4), sideList[i].PlaneIdx);
            BitConverter.TryWriteBytes(sideBytes.AsSpan(off + 4, 4), sideList[i].TexIdx);
        }

        // Models lump (1 world model, 40 bytes: mins[3], maxs[3], firstFace, numFaces, firstBrush, numBrushes)
        byte[] modelBytes = new byte[40];
        BitConverter.TryWriteBytes(modelBytes.AsSpan(0, 4), -32f);
        BitConverter.TryWriteBytes(modelBytes.AsSpan(4, 4), -32f);
        BitConverter.TryWriteBytes(modelBytes.AsSpan(8, 4), -32f);
        BitConverter.TryWriteBytes(modelBytes.AsSpan(12, 4), 352f);
        BitConverter.TryWriteBytes(modelBytes.AsSpan(16, 4), 352f);
        BitConverter.TryWriteBytes(modelBytes.AsSpan(20, 4), 224f);
        BitConverter.TryWriteBytes(modelBytes.AsSpan(32, 4), 0);
        BitConverter.TryWriteBytes(modelBytes.AsSpan(36, 4), brushList.Count);

        byte[][] lumps = new byte[17][];
        for (int i = 0; i < 17; i++) lumps[i] = Array.Empty<byte>();
        lumps[0] = entBytes;   // Entities
        lumps[1] = texBytes;   // Textures
        lumps[2] = planeBytes; // Planes
        lumps[7] = modelBytes; // Models
        lumps[8] = brushBytes; // Brushes
        lumps[9] = sideBytes;  // BrushSides

        const int headerSize = 8 + 17 * 8;
        int totalSize = headerSize + lumps.Sum(static l => l.Length);
        byte[] bsp = new byte[totalSize];
        Encoding.ASCII.GetBytes("IBSP", bsp.AsSpan(0, 4));
        BitConverter.TryWriteBytes(bsp.AsSpan(4, 4), 46);

        int cursor = headerSize;
        for (int i = 0; i < 17; i++)
        {
            BitConverter.TryWriteBytes(bsp.AsSpan(8 + i * 8, 4), cursor);
            BitConverter.TryWriteBytes(bsp.AsSpan(8 + i * 8 + 4, 4), lumps[i].Length);
            if (lumps[i].Length > 0)
            {
                Buffer.BlockCopy(lumps[i], 0, bsp, cursor, lumps[i].Length);
                cursor += lumps[i].Length;
            }
        }

        return bsp;
    }

    private static string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"va-d20-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    // =============================================================================================
    //  1. DecorRuntimePolicy (O5-B Enforcement)
    // =============================================================================================

    [Fact]
    public void RuntimeBakedDecoration_SurvivesCollisionAssigningInlineModelNames()
    {
        var catalog = LoadShippedCatalog();
        var doc = BuildTwoRoomArena();
        var door = MakePointEntity(doc.NextEntityId(), "func_door", new Vector3(60,80,24));
        door.BrushIds.Add(doc.Brushes.Last().Id);
        doc.Entities.Add(door);
        doc.Decor.Recipe.ThemeId = "stone_keep";
        var cache = new VmapBakedCache();
        var initial = DecorRuntimePolicy.ResolveForRuntime(doc, catalog, out var cold, bakedCache: cache);
        Assert.NotNull(initial);
        Assert.True(cold.CachePopulated);
        VmapCollisionBuilder.Build(doc);
        Assert.StartsWith("*", door.Fields["model"]);
        Assert.NotEqual(cold.MapHash, VmapBuildCache.ComputeDocumentHash(doc));
        var loaded = DecorRuntimePolicy.ResolveForRuntime(doc, catalog, out var warm, bakedCache: cache,
            documentHashBeforeCollision: cold.MapHash);
        Assert.True(warm.CacheHit);
        Assert.Equal(initial.SolutionFingerprint, loaded!.SolutionFingerprint);
        Assert.Equal(initial.Surfaces.Select(s => s.Finish), loaded.Surfaces.Select(s => s.Finish));
    }

    /// <summary>A match reads the stored decoration on another thread while collision still names the moving parts of the map.</summary>
    [Fact]
    public void StoredDecorationIsReadAheadFromACopy()
    {
        var catalog = LoadShippedCatalog();
        var doc = BuildTwoRoomArena();
        doc.Decor.Recipe.ThemeId = "stone_keep";
        var cache = new VmapBakedCache { DocumentHash = VmapBuildCache.ComputeDocumentHash(doc) };
        cache.SetBlob("other", [1, 2, 3], 7);
        var copy = cache.Copy();
        int waited = 0;
        var solved = DecorRuntimePolicy.ResolveForRuntime(doc, catalog, out var cold, bakedCache: copy, beforeSolving: () => waited++);
        // Solving reads the whole map, so it waits for the collision. What it found went into the copy alone.
        Assert.Equal((1, false, true), (waited, cold.CacheHit, cold.CachePopulated));
        Assert.Equal(["other"], cache.Blobs.Keys);
        Assert.Equal((cache.DocumentHash, 7), (copy.DocumentHash, copy.GetBlobVersion("other")));
        var read = DecorRuntimePolicy.ResolveForRuntime(doc, catalog, out var warm, bakedCache: copy.Copy(), beforeSolving: () => waited++);
        Assert.Equal((1, true), (waited, warm.CacheHit));
        Assert.Equal(solved!.SolutionFingerprint, read!.SolutionFingerprint);
    }

    [Fact]
    public void DecorRuntimePolicy_EnforcesO5B_NoPlayerOverride_AndNoneOrEmptyReturnsNull()
    {
        Assert.Equal("O5-B", DecorRuntimePolicy.PolicyId);
        Assert.False(DecorRuntimePolicy.AllowPlayerOverride);

        DecorThemeCatalog catalog = LoadShippedCatalog();

        // Null document -> false
        Assert.False(DecorRuntimePolicy.ShouldRenderDecoration(null));

        // Undecorated plain map -> HasActiveRecipe false, ShouldRenderDecoration false, ResolveForRuntime returns null
        VmapDocument plainDoc = BuildTwoRoomArena("plain_map");
        Assert.False(plainDoc.Decor.HasActiveRecipe);
        Assert.False(DecorRuntimePolicy.ShouldRenderDecoration(plainDoc));
        DecorSolution? plainSol = DecorRuntimePolicy.ResolveForRuntime(plainDoc, catalog, out DecorRuntimeResolveInfo plainInfo);
        Assert.Null(plainSol);
        Assert.False(plainInfo.ShouldRender);
        Assert.Null(plainInfo.Warning);

        // Explicit "none" / "NONE" greybox recipe -> HasActiveRecipe true, ShouldRenderDecoration false, returns null
        plainDoc.Decor.Recipe.ThemeId = "none";
        Assert.True(plainDoc.Decor.HasActiveRecipe);
        Assert.False(DecorRuntimePolicy.ShouldRenderDecoration(plainDoc));
        Assert.Null(DecorRuntimePolicy.ResolveForRuntime(plainDoc, catalog, out DecorRuntimeResolveInfo noneInfo));
        Assert.False(noneInfo.ShouldRender);

        plainDoc.Decor.Recipe.ThemeId = "  NONE  ";
        Assert.False(DecorRuntimePolicy.ShouldRenderDecoration(plainDoc));

        // Active decorated recipe -> ShouldRenderDecoration true, ResolveForRuntime produces deterministic solution
        plainDoc.Decor.Recipe.ThemeId = "cathedral";
        plainDoc.Decor.Recipe.VariantId = "sanctified";
        plainDoc.Decor.Recipe.Seed = 42;
        Assert.True(plainDoc.Decor.HasActiveRecipe);
        Assert.True(DecorRuntimePolicy.ShouldRenderDecoration(plainDoc));

        DecorSolution? solved = DecorRuntimePolicy.ResolveForRuntime(plainDoc, catalog, out DecorRuntimeResolveInfo activeInfo);
        Assert.NotNull(solved);
        Assert.True(activeInfo.ShouldRender);
        Assert.False(activeInfo.CacheHit);
        Assert.Equal("cathedral", solved!.ThemeId);
        Assert.Equal("sanctified", solved.VariantId);
        Assert.Equal(42, solved.Seed);
        Assert.True(solved.Fairness.Passed);
        Assert.NotEmpty(solved.SolutionFingerprint);
    }

    [Fact]
    public void DecorRuntimePolicy_MissingThemeDegradesGracefullyWithDiagnosticWarning()
    {
        DecorThemeCatalog catalog = LoadShippedCatalog();
        VmapDocument doc = BuildTwoRoomArena("missing_theme_map");
        doc.Decor.Recipe.ThemeId = "nonexistent_theme_xyz";

        Assert.True(DecorRuntimePolicy.ShouldRenderDecoration(doc));

        var capturedWarnings = new List<string>();
        DecorSolution? result = DecorRuntimePolicy.ResolveForRuntime(
            doc, catalog, out DecorRuntimeResolveInfo info, mapKey: "missing_theme_map", warn: capturedWarnings.Add);

        Assert.Null(result);
        Assert.True(info.ShouldRender);
        Assert.False(info.CacheHit);
        Assert.NotNull(info.Warning);
        Assert.Contains("nonexistent_theme_xyz", info.Warning!, StringComparison.Ordinal);
        Assert.Single(capturedWarnings);
        Assert.Contains("missing_theme_map", capturedWarnings[0], StringComparison.Ordinal);
    }

    [Fact]
    public void EditorCvarRegistry_HasNoPlayerOverrideDecorCvar_AndAllDecorCvarsAreEditorOnly()
    {
        // Under O5-B, every decoration cvar in EditorCvarRegistry must be strictly editor-only (cl_editor_decor_*).
        IReadOnlyList<EditorCvarSpec> decorSpecs = EditorCvarRegistry.ForPage(EditorSettingsPage.Decorate);
        Assert.NotEmpty(decorSpecs);

        foreach (EditorCvarSpec spec in decorSpecs)
        {
            Assert.StartsWith("cl_editor_decor_", spec.Name, StringComparison.Ordinal);
            Assert.DoesNotContain("override", spec.Name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("plain_look", spec.Name, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Editor-only", spec.Help, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("O5-B", EditorSettingsPageInfo.Description(EditorSettingsPage.Decorate), StringComparison.Ordinal);
    }

    // =============================================================================================
    //  2. P6 VmapBakedCache Integration & Invalidation
    // =============================================================================================

    [Fact]
    public void DecorRuntimePolicy_InMemoryBakedCache_HitsIdentically_AndInvalidatesOnSeedStyleVariantDialOrThemeChange()
    {
        DecorThemeCatalog catalog = LoadShippedCatalog();
        VmapDocument doc = BuildTwoRoomArena("cache_test_map");
        doc.Decor.Recipe.ThemeId = "stone_keep";
        doc.Decor.Recipe.VariantId = "garrison";
        doc.Decor.Recipe.Seed = 7;
        doc.Decor.Recipe.Detail = 0.6f;

        var baked = new VmapBakedCache();

        // 1. Cold miss -> solves and populates VmapBakedCache.DecorBlob
        DecorSolution? cold = DecorRuntimePolicy.ResolveForRuntime(
            doc, catalog, out DecorRuntimeResolveInfo coldInfo, bakedCache: baked);
        Assert.NotNull(cold);
        Assert.False(coldInfo.CacheHit);
        Assert.True(coldInfo.CachePopulated);
        Assert.True(baked.TryGetBlob(VmapBakedCache.DecorBlob, out byte[]? blob) && blob!.Length > 0);

        // 2. Warm hit -> returns byte-identical SolutionFingerprint without re-interpreting
        DecorSolution? warm = DecorRuntimePolicy.ResolveForRuntime(
            doc, catalog, out DecorRuntimeResolveInfo warmInfo, bakedCache: baked);
        Assert.NotNull(warm);
        Assert.True(warmInfo.CacheHit);
        Assert.Null(warmInfo.InterpretedMap);
        Assert.Equal(cold!.SolutionFingerprint, warm!.SolutionFingerprint);
        Assert.Equal(cold.Pieces.Count, warm.Pieces.Count);
        Assert.Equal(cold.Lights.Count, warm.Lights.Count);
        Assert.Equal(cold.Surfaces.Count, warm.Surfaces.Count);

        // 3. Mutate seed -> cache invalidates (miss) and updates cache
        doc.Decor.Recipe.Seed = 99;
        DecorSolution? afterSeed = DecorRuntimePolicy.ResolveForRuntime(
            doc, catalog, out DecorRuntimeResolveInfo seedInfo, bakedCache: baked);
        Assert.NotNull(afterSeed);
        Assert.False(seedInfo.CacheHit);
        Assert.Equal(99, afterSeed!.Seed);
        Assert.NotEqual(cold.SolutionFingerprint, afterSeed.SolutionFingerprint);

        // Next call with seed=99 hits again
        DecorSolution? afterSeedHit = DecorRuntimePolicy.ResolveForRuntime(
            doc, catalog, out DecorRuntimeResolveInfo seedHitInfo, bakedCache: baked);
        Assert.True(seedHitInfo.CacheHit);
        Assert.Equal(afterSeed.SolutionFingerprint, afterSeedHit!.SolutionFingerprint);

        // 4. Mutate style -> cache invalidates (miss)
        doc.Decor.Recipe.ThemeId = "foundry";
        doc.Decor.Recipe.VariantId = "working";
        DecorSolution? afterStyle = DecorRuntimePolicy.ResolveForRuntime(
            doc, catalog, out DecorRuntimeResolveInfo styleInfo, bakedCache: baked);
        Assert.NotNull(afterStyle);
        Assert.False(styleInfo.CacheHit);
        Assert.Equal("foundry", afterStyle!.ThemeId);
        Assert.NotEqual(afterSeed.SolutionFingerprint, afterStyle.SolutionFingerprint);

        // 5. Mutate variant -> cache invalidates (miss)
        doc.Decor.Recipe.VariantId = "abandoned";
        DecorSolution? afterVariant = DecorRuntimePolicy.ResolveForRuntime(
            doc, catalog, out DecorRuntimeResolveInfo varInfo, bakedCache: baked);
        Assert.NotNull(afterVariant);
        Assert.False(varInfo.CacheHit);
        Assert.Equal("abandoned", afterVariant!.VariantId);

        // 6. Mutate dial -> cache invalidates (miss)
        doc.Decor.Recipe.Detail = 0.2f;
        DecorSolution? afterDial = DecorRuntimePolicy.ResolveForRuntime(
            doc, catalog, out DecorRuntimeResolveInfo dialInfo, bakedCache: baked);
        Assert.NotNull(afterDial);
        Assert.False(dialInfo.CacheHit);

        // 7. Mutate theme pack content hash while doc stays identical -> cache invalidates (miss)
        string foundryText = File.ReadAllText(Path.Combine(ShippedThemesDir, "foundry.vtheme"));
        string modifiedText = foundryText.Replace("Heavy steelworks", "Modified heavy steelworks", StringComparison.Ordinal);
        Assert.NotEqual(foundryText, modifiedText);
        DecorThemeCatalog modifiedCatalog = DecorThemeCatalog.LoadFromStrings([("foundry.vtheme", modifiedText)]);
        Assert.Empty(modifiedCatalog.LoadErrors);

        DecorSolution? afterThemeEdit = DecorRuntimePolicy.ResolveForRuntime(
            doc, modifiedCatalog, out DecorRuntimeResolveInfo themeEditInfo, bakedCache: baked);
        Assert.NotNull(afterThemeEdit);
        Assert.False(themeEditInfo.CacheHit);
        Assert.NotEqual(afterDial!.ThemeContentHash, afterThemeEdit!.ThemeContentHash);
    }

    [Fact]
    public void DecorRuntimePolicy_DiskBakedCache_PreservesOtherBlobsAndHitsAcrossReload()
    {
        DecorThemeCatalog catalog = LoadShippedCatalog();
        VmapDocument doc = BuildTwoRoomArena("disk_cache_map");
        doc.Decor.Recipe.ThemeId = "installation";
        doc.Decor.Recipe.VariantId = "pristine";
        doc.Decor.Recipe.Seed = 11;

        string tempDir = CreateTempDir("diskcache");
        try
        {
            string docHash = VmapBuildCache.ComputeDocumentHash(doc);

            // Seed an existing baked.vcache containing a P4 occluders blob (simulating prior bake)
            byte[] occluderPayload = VmapBuildCache.EncodeOccluderBlob(
                [new Vector3(0, 0, 0), new Vector3(64, 0, 0), new Vector3(0, 64, 0)],
                [0, 1, 2]);
            var existing = new VmapBakedCache { DocumentHash = docHash };
            existing.SetBlob(VmapBakedCache.OccludersBlob, occluderPayload, VmapBuildCache.OccluderBlobVersion);
            VmapBuildCache.SaveBaked(tempDir, docHash, existing);

            // First runtime resolve: miss on DecorBlob -> solves -> writes DecorBlob while preserving OccludersBlob
            DecorSolution? first = DecorRuntimePolicy.ResolveForRuntime(
                doc, catalog, out DecorRuntimeResolveInfo firstInfo, cacheDir: tempDir);
            Assert.NotNull(first);
            Assert.False(firstInfo.CacheHit);
            Assert.True(firstInfo.CachePopulated);

            // Confirm both blobs coexist in baked.vcache on disk
            Assert.True(VmapBuildCache.TryLoadBaked(tempDir, docHash, out VmapBakedCache? onDisk, out string? missReason), missReason);
            Assert.True(onDisk!.TryGetBlob(VmapBakedCache.OccludersBlob, out byte[]? keptOcc));
            Assert.Equal(occluderPayload, keptOcc);
            Assert.True(onDisk.TryGetBlob(VmapBakedCache.DecorBlob, out _));

            // Second runtime resolve using only cacheDir -> immediate disk cache HIT with identical fingerprint
            DecorSolution? second = DecorRuntimePolicy.ResolveForRuntime(
                doc, catalog, out DecorRuntimeResolveInfo secondInfo, cacheDir: tempDir);
            Assert.NotNull(second);
            Assert.True(secondInfo.CacheHit);
            Assert.Equal(first!.SolutionFingerprint, second!.SolutionFingerprint);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    // =============================================================================================
    //  3. DecorHeadlessRunner (Full .vmap / .map / .bsp Pipeline, Bake Cache, List Styles, Errors)
    // =============================================================================================

    [Fact]
    public void DecorHeadlessRunner_ListStyles_ReturnsAll41ShippedThemes()
    {
        DecorHeadlessResult res = DecorHeadlessRunner.Run(new DecorHeadlessOptions
        {
            ListStyles = true,
            ThemesDir = ShippedThemesDir,
        });

        Assert.True(res.Success);
        Assert.Equal(0, res.ExitCode);
        Assert.True(res.IsListStyles);
        Assert.Empty(res.CatalogLoadErrors);
        Assert.Equal(41, res.Styles.Count);
        Assert.Contains(res.Styles, s => s.Id == "cathedral");
        Assert.Contains(res.Styles, s => s.Id == "installation");
        Assert.Contains(res.Styles, s => s.Id == "foundry");
        Assert.Contains(res.Styles, s => s.Id == "stone_keep");
        Assert.Contains(res.Styles, s => s.Id == "hive");
        Assert.Contains(res.Styles, s => s.Id == "none");
    }

    [Fact]
    public void DecorHeadlessRunner_VmapEndToEnd_WritesUpdatedVmapAndBakedCache_AndReloadHitsCache()
    {
        string tempDir = CreateTempDir("vmap-e2e");
        try
        {
            string inputVmap = Path.Combine(tempDir, "arena_greybox.vmap");
            string outVmap = Path.Combine(tempDir, "arena_cathedral.vmap");
            string cacheDir = Path.Combine(tempDir, "baked_cache");

            VmapDocument source = BuildTwoRoomArena("arena_greybox");
            VmapPackage.Write(source, inputVmap);

            DecorHeadlessResult run1 = DecorHeadlessRunner.Run(new DecorHeadlessOptions
            {
                InputPath = inputVmap,
                StyleId = "cathedral",
                VariantId = "ruined",
                Seed = 1337,
                Detail = 0.8f,
                Wear = 0.65f,
                Clutter = 0.5f,
                Greenery = 0.45f,
                LightWarmth = 0.25f,
                Brightness = 1.15f,
                KeepItems = true,
                KeepCustomTextures = false,
                KeepCustomLights = true,
                OutPath = outVmap,
                BakedCacheDir = cacheDir,
                ThemesDir = ShippedThemesDir,
            });

            Assert.True(run1.Success, run1.ErrorMessage);
            Assert.Equal(0, run1.ExitCode);
            Assert.Equal("vmap", run1.InputKind);
            Assert.Equal("cathedral", run1.ThemeId);
            Assert.Equal("ruined", run1.VariantId);
            Assert.Equal(1337, run1.Seed);
            Assert.True(run1.RoomCount >= 2);
            Assert.True(run1.SurfaceCount > 0);
            Assert.True(run1.SolvedSurfaceCount > 0);
            Assert.True(run1.PieceCount > 0);
            Assert.True(run1.LightCount > 0);
            Assert.True(run1.FairnessPassed);
            Assert.NotEmpty(run1.SolutionFingerprint);
            Assert.NotEmpty(run1.DocumentHash);
            Assert.Equal(outVmap, run1.WrittenVmapPath);
            Assert.Equal(VmapBuildCache.BakedPath(cacheDir), run1.WrittenBakedCachePath);
            Assert.Equal(2, run1.WrittenFiles.Count);
            Assert.True(File.Exists(outVmap));
            Assert.True(File.Exists(run1.WrittenBakedCachePath!));

            // Reload written .vmap and verify saved recipe persisted cleanly
            VmapDocument reloaded = VmapPackage.Read(outVmap);
            Assert.True(reloaded.Decor.HasActiveRecipe);
            Assert.True(DecorRuntimePolicy.ShouldRenderDecoration(reloaded));
            Assert.Equal("cathedral", reloaded.Decor.Recipe.ThemeId);
            Assert.Equal("ruined", reloaded.Decor.Recipe.VariantId);
            Assert.Equal(1337, reloaded.Decor.Recipe.Seed);
            Assert.Equal(0.8f, reloaded.Decor.Recipe.Detail, 3);
            Assert.Equal(0.65f, reloaded.Decor.Recipe.Wear, 3);
            Assert.Equal(0.5f, reloaded.Decor.Recipe.Clutter, 3);
            Assert.Equal(0.45f, reloaded.Decor.Recipe.Greenery, 3);
            Assert.Equal(0.25f, reloaded.Decor.Recipe.LightWarmth, 3);
            Assert.Equal(1.15f, reloaded.Decor.Recipe.Brightness, 3);
            Assert.True(reloaded.Decor.Recipe.KeepItems);
            Assert.False(reloaded.Decor.Recipe.KeepCustomTextures);
            Assert.True(reloaded.Decor.Recipe.KeepCustomLights);

            // Runtime boot against reloaded .vmap + --bake-cache directory MUST get an immediate P6 cache HIT!
            DecorThemeCatalog catalog = LoadShippedCatalog();
            DecorSolution? runtimeSol = DecorRuntimePolicy.ResolveForRuntime(
                reloaded, catalog, out DecorRuntimeResolveInfo runtimeInfo, cacheDir: cacheDir);

            Assert.NotNull(runtimeSol);
            Assert.True(runtimeInfo.CacheHit);
            Assert.Equal(run1.SolutionFingerprint, runtimeSol!.SolutionFingerprint);

            // Second independent headless run must produce byte-identical fingerprints
            DecorHeadlessResult run2 = DecorHeadlessRunner.Run(new DecorHeadlessOptions
            {
                InputPath = inputVmap,
                StyleId = "cathedral",
                VariantId = "ruined",
                Seed = 1337,
                Detail = 0.8f,
                Wear = 0.65f,
                Clutter = 0.5f,
                Greenery = 0.45f,
                LightWarmth = 0.25f,
                Brightness = 1.15f,
                KeepItems = true,
                KeepCustomTextures = false,
                KeepCustomLights = true,
                ThemesDir = ShippedThemesDir,
            });
            Assert.True(run2.Success);
            Assert.Equal(run1.SolutionFingerprint, run2.SolutionFingerprint);
            Assert.Equal(run1.DocumentHash, run2.DocumentHash);
            Assert.Empty(run2.WrittenFiles); // dry-run when neither OutPath, InPlace, nor BakedCacheDir set
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void DecorHeadlessRunner_InPlaceAndBakeMaterials_RoundTripAndHitBakedCache()
    {
        string tempDir = CreateTempDir("inplace-bakemat");
        try
        {
            string mapPath = Path.Combine(tempDir, "inplace_arena.vmap");
            VmapPackage.Write(BuildTwoRoomArena("inplace_arena"), mapPath);

            DecorHeadlessResult res = DecorHeadlessRunner.Run(new DecorHeadlessOptions
            {
                InputPath = mapPath,
                StyleId = "hive",
                VariantId = "awake",
                Seed = 5,
                InPlace = true,
                BakeMaterialsToFaces = true,
                WriteBakedCache = true, // defaults to <mapPath>.cache
                ThemesDir = ShippedThemesDir,
            });

            Assert.True(res.Success, res.ErrorMessage);
            Assert.Equal(0, res.ExitCode);
            Assert.Equal(mapPath, res.WrittenVmapPath);
            Assert.True(res.BakedFaceCount > 0);
            Assert.True(res.OccluderVertexCount > 0);
            Assert.True(res.OccluderTriangleCount > 0);
            Assert.Equal(VmapBuildCache.BakedPath(VmapBuildCache.CacheDirFor(mapPath)), res.WrittenBakedCachePath);
            Assert.True(File.Exists(res.WrittenBakedCachePath!));

            // Reload and confirm baked materials & P6 baked.vcache STILL match and hit after reload (both decor + P4 occluders)
            VmapDocument reloaded = VmapPackage.Read(mapPath);
            Assert.Equal("hive", reloaded.Decor.Recipe.ThemeId);
            Assert.Equal("awake", reloaded.Decor.Recipe.VariantId);

            string cacheDir = VmapBuildCache.CacheDirFor(mapPath);
            string reloadedHash = VmapBuildCache.ComputeDocumentHash(reloaded);
            Assert.True(VmapBuildCache.TryLoadBaked(cacheDir, reloadedHash, out VmapBakedCache? loadedBaked, out _));
            Assert.NotNull(loadedBaked);
            Assert.True(loadedBaked!.TryGetBlob(VmapBakedCache.OccludersBlob, out byte[]? occBlob));
            Assert.True(VmapBuildCache.TryDecodeOccluderBlob(occBlob!, out _, out int[] occIndices));
            Assert.Equal(res.OccluderTriangleCount * 3, occIndices.Length);

            DecorThemeCatalog catalog = LoadShippedCatalog();
            DecorSolution? runtimeSol = DecorRuntimePolicy.ResolveForRuntime(
                reloaded, catalog, out DecorRuntimeResolveInfo info, cacheDir: cacheDir);
            Assert.NotNull(runtimeSol);
            Assert.True(info.CacheHit);
            Assert.Equal(res.SolutionFingerprint, runtimeSol!.SolutionFingerprint);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void DecorHeadlessRunner_ImportsDotMapAndDotBspInputsCleanly()
    {
        string tempDir = CreateTempDir("import-map-bsp");
        try
        {
            // 1. .map intake via MapSourceReader
            string mapFile = Path.Combine(tempDir, "box_room.map");
            string mapOutVmap = Path.Combine(tempDir, "box_room_decorated.vmap");
            File.WriteAllText(mapFile, BuildMinimalQuakeMapText(), Encoding.UTF8);

            DecorHeadlessResult mapRes = DecorHeadlessRunner.Run(new DecorHeadlessOptions
            {
                InputPath = mapFile,
                StyleId = "dojo",
                VariantId = "lantern",
                Seed = 3,
                OutPath = mapOutVmap,
                ThemesDir = ShippedThemesDir,
            });

            Assert.True(mapRes.Success, mapRes.ErrorMessage);
            Assert.Equal(0, mapRes.ExitCode);
            Assert.Equal("map", mapRes.InputKind);
            Assert.True(mapRes.RoomCount >= 1);
            Assert.True(File.Exists(mapOutVmap));
            VmapDocument fromMap = VmapPackage.Read(mapOutVmap);
            Assert.Equal("dojo", fromMap.Decor.Recipe.ThemeId);
            Assert.Equal("lantern", fromMap.Decor.Recipe.VariantId);

            // 2. .bsp intake via BspReader + BspToVmap
            string bspFile = Path.Combine(tempDir, "box_room.bsp");
            string bspOutVmap = Path.Combine(tempDir, "box_room_bsp_decorated.vmap");
            File.WriteAllBytes(bspFile, BuildMinimalIbsp46Bytes());

            DecorHeadlessResult bspRes = DecorHeadlessRunner.Run(new DecorHeadlessOptions
            {
                InputPath = bspFile,
                StyleId = "infernal",
                Seed = 12,
                OutPath = bspOutVmap,
                ThemesDir = ShippedThemesDir,
            });

            Assert.True(bspRes.Success, bspRes.ErrorMessage);
            Assert.Equal(0, bspRes.ExitCode);
            Assert.Equal("bsp", bspRes.InputKind);
            Assert.True(bspRes.RoomCount >= 1);
            Assert.True(File.Exists(bspOutVmap));
            VmapDocument fromBsp = VmapPackage.Read(bspOutVmap);
            Assert.Equal("infernal", fromBsp.Decor.Recipe.ThemeId);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void DecorHeadlessRunner_WritesHowTheMapIsDivided()
    {
        string tempDir = CreateTempDir("districts");
        try
        {
            string input = Path.Combine(tempDir, "in.vmap"), output = Path.Combine(tempDir, "out.vmap");
            VmapPackage.Write(BuildTwoRoomArena("divided"), input);
            DecorHeadlessResult made = DecorHeadlessRunner.Run(new DecorHeadlessOptions
            {
                InputPath = input, OutPath = output, StyleId = "cathedral", ThemesDir = ShippedThemesDir,
                Districts = DecorDistrictMode.Room, TeamColours = .3f,
            });
            Assert.True(made.Success, made.ErrorMessage);
            var recipe = VmapPackage.Read(output).Decor.Recipe;
            Assert.Equal((DecorDistrictMode.Room, .3f), (recipe.Districts, recipe.TeamColours));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void DecorHeadlessRunner_RejectsUnknownStyleUnknownVariantMissingFileAndBadArgs()
    {
        string tempDir = CreateTempDir("errors");
        try
        {
            string validVmap = Path.Combine(tempDir, "valid.vmap");
            VmapPackage.Write(BuildTwoRoomArena("valid"), validVmap);

            // Missing input file
            DecorHeadlessResult missing = DecorHeadlessRunner.Run(new DecorHeadlessOptions
            {
                InputPath = Path.Combine(tempDir, "does_not_exist.vmap"),
                StyleId = "cathedral",
                ThemesDir = ShippedThemesDir,
            });
            Assert.False(missing.Success);
            Assert.NotEqual(0, missing.ExitCode);
            Assert.Contains("Failed to load", missing.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

            // Unknown style
            DecorHeadlessResult badStyle = DecorHeadlessRunner.Run(new DecorHeadlessOptions
            {
                InputPath = validVmap,
                StyleId = "no_such_style_123",
                ThemesDir = ShippedThemesDir,
            });
            Assert.False(badStyle.Success);
            Assert.NotEqual(0, badStyle.ExitCode);
            Assert.Contains("no_such_style_123", badStyle.ErrorMessage!, StringComparison.Ordinal);
            Assert.Contains("cathedral", badStyle.ErrorMessage!, StringComparison.Ordinal);

            // Unknown variant
            DecorHeadlessResult badVariant = DecorHeadlessRunner.Run(new DecorHeadlessOptions
            {
                InputPath = validVmap,
                StyleId = "cathedral",
                VariantId = "not_a_variant",
                ThemesDir = ShippedThemesDir,
            });
            Assert.False(badVariant.Success);
            Assert.NotEqual(0, badVariant.ExitCode);
            Assert.Contains("not_a_variant", badVariant.ErrorMessage!, StringComparison.Ordinal);

            // Out-of-range dial
            DecorHeadlessResult badDial = DecorHeadlessRunner.Run(new DecorHeadlessOptions
            {
                InputPath = validVmap,
                StyleId = "cathedral",
                Detail = 5.0f,
                ThemesDir = ShippedThemesDir,
            });
            Assert.False(badDial.Success);
            Assert.Equal(2, badDial.ExitCode);

            // More team colour than there is
            DecorHeadlessResult badTint = DecorHeadlessRunner.Run(new DecorHeadlessOptions
            {
                InputPath = validVmap,
                StyleId = "cathedral",
                TeamColours = 2,
                ThemesDir = ShippedThemesDir,
            });
            Assert.False(badTint.Success);
            Assert.Equal(2, badTint.ExitCode);

            // Conflicting --in-place and --out
            DecorHeadlessResult conflict = DecorHeadlessRunner.Run(new DecorHeadlessOptions
            {
                InputPath = validVmap,
                StyleId = "cathedral",
                InPlace = true,
                OutPath = Path.Combine(tempDir, "other.vmap"),
                ThemesDir = ShippedThemesDir,
            });
            Assert.False(conflict.Success);
            Assert.Equal(2, conflict.ExitCode);

            // --in-place on .map rejected cleanly
            string mapFile = Path.Combine(tempDir, "room.map");
            File.WriteAllText(mapFile, BuildMinimalQuakeMapText(), Encoding.UTF8);
            DecorHeadlessResult mapInPlace = DecorHeadlessRunner.Run(new DecorHeadlessOptions
            {
                InputPath = mapFile,
                StyleId = "cathedral",
                InPlace = true,
                ThemesDir = ShippedThemesDir,
            });
            Assert.False(mapInPlace.Success);
            Assert.Equal(2, mapInPlace.ExitCode);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ResolveForRuntime_CacheMiss_PopulatesDecorAndRadiance_AndDiskHitMirrorsBoth()
    {
        DecorThemeCatalog catalog = LoadShippedCatalog();
        VmapDocument doc = BuildTwoRoomArena("radiance_runtime_cache");
        doc.Decor.Recipe.ThemeId = "foundry";
        doc.Decor.Recipe.VariantId = "smelter";
        doc.Decor.Recipe.Seed = 29;
        doc.Worldspawn()!.Fields[VortexArena.Formats.Lighting.MapLighting.Key] = "enhanced 24 8 6 2 1";

        string tempDir = CreateTempDir("radcache");
        try
        {
            string docHash = VmapBuildCache.ComputeDocumentHash(doc);
            var memCache = new VmapBakedCache { DocumentHash = docHash };

            // Cold miss populates BOTH decor and decor.radiance into memory cache and disk baked.vcache.
            DecorSolution? first = DecorRuntimePolicy.ResolveForRuntime(
                doc, catalog, out DecorRuntimeResolveInfo firstInfo, bakedCache: memCache, cacheDir: tempDir);
            Assert.NotNull(first);
            Assert.False(firstInfo.CacheHit);
            Assert.True(firstInfo.CachePopulated);
            Assert.True(memCache.TryGetBlob(VmapBakedCache.DecorBlob, out _));
            Assert.True(memCache.TryGetBlob(DecorRadiance.Blob, out byte[]? memRad) && memRad!.Length > 0);

            Assert.True(VmapBuildCache.TryLoadBaked(tempDir, docHash, out VmapBakedCache? onDisk, out string? missReason), missReason);
            Assert.True(onDisk!.TryGetBlob(VmapBakedCache.DecorBlob, out _));
            Assert.True(onDisk.TryGetBlob(DecorRadiance.Blob, out byte[]? diskRad));
            Assert.Equal(memRad, diskRad);

            DecorSkinBatch[] skins = DecorSkinBatcher.Build(doc, first!.Surfaces).ToArray();
            DecorRadiance? readRad = DecorRadiance.Read(onDisk, skins, first, quality: 1);
            Assert.NotNull(readRad);
            Assert.True(readRad!.Sites.Count > 0);

            // Second resolve with a fresh empty in-memory cache hits disk and mirrors BOTH blobs into memory.
            var mirroredMem = new VmapBakedCache { DocumentHash = docHash };
            DecorSolution? second = DecorRuntimePolicy.ResolveForRuntime(
                doc, catalog, out DecorRuntimeResolveInfo secondInfo, bakedCache: mirroredMem, cacheDir: tempDir);
            Assert.NotNull(second);
            Assert.True(secondInfo.CacheHit);
            Assert.True(secondInfo.CachePopulated);
            Assert.Equal(first.SolutionFingerprint, second!.SolutionFingerprint);
            Assert.True(mirroredMem.TryGetBlob(DecorRadiance.Blob, out byte[]? mirroredRad));
            Assert.Equal(diskRad, mirroredRad);
            Assert.NotNull(DecorRadiance.Read(mirroredMem, skins, second, quality: 1));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void TryPopulateBakedCache_PersistsEditorSolutionAndPrecomputedRadiance_AndRejectsMismatch()
    {
        DecorThemeCatalog catalog = LoadShippedCatalog();
        VmapDocument doc = BuildTwoRoomArena("editor_save_cache");
        doc.Decor.Recipe.ThemeId = "stone_keep";
        doc.Decor.Recipe.VariantId = "weathered";
        doc.Decor.Recipe.Seed = 17;
        doc.Worldspawn()!.Fields[VortexArena.Formats.Lighting.MapLighting.Key] = "enhanced 24 8 6 2 1";

        string tempDir = CreateTempDir("edsave");
        try
        {
            string docHash = VmapBuildCache.ComputeDocumentHash(doc);
            DecorSolution solved = DecorRuntimePolicy.ResolveForRuntime(doc, catalog, populateCache: false)!;
            DecorSkinBatch[] skins = DecorSkinBatcher.Build(doc, solved.Surfaces).ToArray();
            DecorRadiance? precomputed = DecorRadiance.Build(skins, solved, quality: 1);
            Assert.NotNull(precomputed);

            // Preserve sibling blobs (e.g. occluders) when persisting editor solution + precomputed radiance.
            var cache = new VmapBakedCache { DocumentHash = docHash };
            Assert.True(VmapOccluderBuilder.TryBakeToCache(doc, cache));
            Assert.True(DecorRuntimePolicy.TryPopulateBakedCache(
                cache, doc, catalog, solved, docHash, precomputedRadiance: precomputed, skins: skins));

            VmapBuildCache.SaveBaked(tempDir, docHash, cache);
            Assert.True(VmapBuildCache.TryLoadBaked(tempDir, docHash, out VmapBakedCache? loaded, out string? err), err);
            Assert.True(loaded!.TryGetBlob(VmapBakedCache.DecorBlob, out _));
            Assert.True(loaded.TryGetBlob(DecorRadiance.Blob, out _));
            Assert.True(loaded.TryGetBlob(VmapBakedCache.OccludersBlob, out _));

            DecorSolution? hit = DecorRuntimePolicy.ResolveForRuntime(doc, catalog, out DecorRuntimeResolveInfo hitInfo, bakedCache: loaded);
            Assert.NotNull(hit);
            Assert.True(hitInfo.CacheHit);
            Assert.Equal(solved.SolutionFingerprint, hit!.SolutionFingerprint);
            Assert.NotNull(DecorRadiance.Read(loaded, skins, hit, quality: 1));

            // Changing seed makes the prior solution mismatch and TryPopulateBakedCache refuses to write stale data.
            doc.Decor.Recipe.Seed = 999;
            Assert.False(DecorRuntimePolicy.TryPopulateBakedCache(
                new VmapBakedCache { DocumentHash = docHash }, doc, catalog, solved, docHash));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void DecorHeadlessRunner_BakeCache_WritesDecorRadianceAndOccludersBlobs()
    {
        VmapDocument doc = BuildTwoRoomArena("headless_all_blobs");
        doc.Worldspawn()!.Fields[VortexArena.Formats.Lighting.MapLighting.Key] = "enhanced 24 8 6 2 1";
        string tempDir = CreateTempDir("headlessocc");
        try
        {
            string inVmap = Path.Combine(tempDir, "in.vmap");
            string outVmap = Path.Combine(tempDir, "out.vmap");
            VmapPackage.Write(doc, inVmap);

            DecorHeadlessResult res = DecorHeadlessRunner.Run(new DecorHeadlessOptions
            {
                InputPath = inVmap,
                OutPath = outVmap,
                StyleId = "foundry",
                WriteBakedCache = true,
                ThemesDir = ShippedThemesDir,
            });
            Assert.True(res.Success, res.ErrorMessage);
            Assert.NotNull(res.WrittenBakedCachePath);
            Assert.True(File.Exists(res.WrittenBakedCachePath!));

            string cacheDir = Path.GetDirectoryName(res.WrittenBakedCachePath!)!;
            Assert.True(VmapBuildCache.TryLoadBaked(cacheDir, res.DocumentHash, out VmapBakedCache? baked, out string? miss), miss);
            Assert.True(baked!.TryGetBlob(VmapBakedCache.DecorBlob, out _));
            Assert.True(baked.TryGetBlob(DecorRadiance.Blob, out _));
            Assert.True(baked.TryGetBlob(VmapBakedCache.OccludersBlob, out byte[]? occBytes));
            Assert.True(VmapBuildCache.TryDecodeOccluderBlob(occBytes!, out Vector3[] verts, out int[] indices));
            Assert.True(verts.Length >= 4 && indices.Length >= 6);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
