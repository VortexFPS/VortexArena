using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vfs;
using VortexArena.Common.Framework;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Tests the BSP → collision split: worldspawn (<c>Models[0]</c>) goes to the static collision world, while
/// the inline <c>"*N"</c> brush models become per-entity collision geometry registered on the model catalog —
/// so moving SOLID_BSP entities (func_door/plat) clip against real brushes instead of being baked into the
/// static world (the prior bug) or falling back to an AABB.
/// </summary>
public class BspCollisionTests
{
    private static readonly string DataDir = TestPaths.Data;
    private const int Solid = SuperContents.Solid;

    // ---- synthetic two-box BSP: one worldspawn brush + one inline-model brush -----------------------

    /// <summary>Append an axis-aligned box (6 planes/sides + 1 brush) to the lists; returns the brush index.</summary>
    private static int AddBox(List<BspPlane> planes, List<BspBrushSide> sides, List<BspBrush> brushes,
                             Vector3 mn, Vector3 mx)
    {
        int firstSide = sides.Count;
        (Vector3 n, float d)[] faces =
        {
            (new Vector3(1, 0, 0), mx.X), (new Vector3(-1, 0, 0), -mn.X),
            (new Vector3(0, 1, 0), mx.Y), (new Vector3(0, -1, 0), -mn.Y),
            (new Vector3(0, 0, 1), mx.Z), (new Vector3(0, 0, -1), -mn.Z),
        };
        foreach ((Vector3 n, float d) in faces)
        {
            sides.Add(new BspBrushSide(planes.Count, 0, -1));
            planes.Add(new BspPlane(n, d));
        }
        brushes.Add(new BspBrush(firstSide, 6, 0));
        return brushes.Count - 1;
    }

    private static BspData TwoBoxBsp()
    {
        var planes = new List<BspPlane>();
        var sides = new List<BspBrushSide>();
        var brushes = new List<BspBrush>();

        AddBox(planes, sides, brushes, new Vector3(0, 0, 0), new Vector3(64, 64, 64));      // brush 0 — world
        AddBox(planes, sides, brushes, new Vector3(100, 0, 0), new Vector3(164, 64, 64));   // brush 1 — "*1"

        return new BspData
        {
            Planes = planes.ToArray(),
            BrushSides = sides.ToArray(),
            Brushes = brushes.ToArray(),
            Textures = new[] { new BspTexture("common/solid", 0, Solid) },
            Models = new[]
            {
                new BspModel(new Vector3(0, 0, 0), new Vector3(64, 64, 64), 0, 0, 0, 1),       // model 0: brush 0
                new BspModel(new Vector3(100, 0, 0), new Vector3(164, 64, 64), 0, 0, 1, 1),    // model 1 "*1": brush 1
            },
        };
    }

    [Fact]
    public void Build_Puts_Only_Worldspawn_In_The_Static_World()
    {
        BspCollisionBuilder.Result r = BspCollisionBuilder.Build(TwoBoxBsp());

        Assert.Single(r.World.Brushes);                  // only the worldspawn brush, NOT the submodel brush
        Assert.Equal(new Vector3(0, 0, 0), r.World.Brushes[0].Mins);
        Assert.Equal(new Vector3(64, 64, 64), r.World.Brushes[0].Maxs);

        Assert.Single(r.Submodels);
        Assert.Equal("*1", r.Submodels[0].Name);
        Assert.Single(r.Submodels[0].Brushes);           // the inline model carries its own real brush
        Assert.False(r.Submodels[0].Brushes[0].IsAabb);  // a real convex brush, not an AABB box
    }

    [Fact]
    public void Submodel_Brush_Region_Is_Not_Solid_In_The_Static_World()
    {
        // A point inside the worldspawn box is solid; a point inside the submodel box's region is NOT solid in
        // the static world (the brush moved to the inline model), so a closed door isn't permanently baked in.
        BspCollisionBuilder.Result r = BspCollisionBuilder.Build(TwoBoxBsp());
        var services = new EngineServices(r.World);

        Assert.NotEqual(0, services.Trace.PointContents(new Vector3(32, 32, 32)) & Solid);  // inside world box
        Assert.Equal(0, services.Trace.PointContents(new Vector3(132, 32, 32)) & Solid);    // inside "*1" region
    }

    [Fact]
    public void Registered_Submodel_Resolves_Real_Brushes_For_A_SolidBsp_Entity()
    {
        BspCollisionBuilder.Result r = BspCollisionBuilder.Build(TwoBoxBsp());
        var services = new EngineServices(r.World);
        BspCollisionBuilder.RegisterSubmodels(r.Submodels, services.ModelsImpl);

        var door = services.Entities.Spawn();
        services.Entities.SetModel(door, "*1");
        // setmodel resolved the inline model's bounds onto the entity hull (not zero).
        Assert.Equal(new Vector3(100, 0, 0), door.Mins);
        Assert.Equal(new Vector3(164, 64, 64), door.Maxs);

        bool ok = services.EntityTable.TryGetEntityBrushModel(door, out IReadOnlyList<Brush> brushes, out _);
        Assert.True(ok);
        Assert.Single(brushes);
        // It's the REAL registered brush (reference-identical), not a freshly-built AABB fallback box.
        Assert.Same(r.Submodels[0].Brushes[0], brushes[0]);
    }

    // ---- trace_dphittexturename (TraceResult.DpHitTextureName) ---------------------------------------
    //
    // Port of DP's trace_dphittexturename (prvm_cmds.c:5242 = trace->hittexture->name; set in the SAT sweep
    // Collision_TraceBrushBrushFloat at collision.c:681/688/693 → 732). The faithful consumer is
    // world.qc:1158-1170 MoveToRandomLocationWithinBounds, which rejects a candidate whose sightline hits
    // "common/caulk". These tests prove the field is now truthfully populated from the BSP texture lump's
    // ShaderName, threaded Brush/BrushPlane → SAT sweep → TraceResult.

    /// <summary>Build a one-box static world whose brush carries the named shader (TextureIndex 0).</summary>
    private static BspData OneBoxNamed(string shader, Vector3 mn, Vector3 mx)
    {
        var planes = new List<BspPlane>();
        var sides = new List<BspBrushSide>();
        var brushes = new List<BspBrush>();
        AddBox(planes, sides, brushes, mn, mx);
        return new BspData
        {
            Planes = planes.ToArray(),
            BrushSides = sides.ToArray(),
            Brushes = brushes.ToArray(),
            Textures = new[] { new BspTexture(shader, 0, Solid) },
            Models = new[] { new BspModel(mn, mx, 0, 0, 0, 1) },
        };
    }

    [Fact]
    public void Trace_Reports_HitTextureName_Of_World_Brush()
    {
        // A box brush named "common/caulk"; trace a box from -X into its -X face.
        BspCollisionBuilder.Result r = BspCollisionBuilder.Build(OneBoxNamed("common/caulk",
            new Vector3(0, 0, 0), new Vector3(64, 64, 64)));
        var services = new EngineServices(r.World);

        Vector3 mins = new(-4, -4, -4), maxs = new(4, 4, 4);
        TraceResult tr = services.Trace.Trace(
            new Vector3(-32, 32, 32), mins, maxs, new Vector3(32, 32, 32), MoveFilter.WorldOnly, null);

        Assert.True(tr.Fraction < 1f, "the box trace must hit the wall");
        Assert.False(tr.StartSolid);
        Assert.Equal("common/caulk", tr.DpHitTextureName);
    }

    [Fact]
    public void Trace_Reports_HitTextureName_Differs_Per_Brush()
    {
        // Two independent one-box worlds with distinct shader names; trace into each, assert the correct
        // name on each impact (proves the name is per-brush, not a constant). Two separate BspData keep each
        // box's brushsides pointing at their own (index-0) texture, so the per-side path reports each name.
        var sA = new EngineServices(BspCollisionBuilder.Build(
            OneBoxNamed("a/floor", new Vector3(0, 0, 0), new Vector3(64, 64, 64))).World);
        var sB = new EngineServices(BspCollisionBuilder.Build(
            OneBoxNamed("b/wall", new Vector3(0, 0, 0), new Vector3(64, 64, 64))).World);

        Vector3 mins = new(-4, -4, -4), maxs = new(4, 4, 4);
        TraceResult tA = sA.Trace.Trace(
            new Vector3(-32, 32, 32), mins, maxs, new Vector3(32, 32, 32), MoveFilter.WorldOnly, null);
        TraceResult tB = sB.Trace.Trace(
            new Vector3(-32, 32, 32), mins, maxs, new Vector3(32, 32, 32), MoveFilter.WorldOnly, null);

        Assert.True(tA.Fraction < 1f && tB.Fraction < 1f);
        Assert.Equal("a/floor", tA.DpHitTextureName);
        Assert.Equal("b/wall", tB.DpHitTextureName);
    }

    [Fact]
    public void Trace_Miss_Leaves_HitTextureName_Null()
    {
        BspCollisionBuilder.Result r = BspCollisionBuilder.Build(OneBoxNamed("common/caulk",
            new Vector3(0, 0, 0), new Vector3(64, 64, 64)));
        var services = new EngineServices(r.World);

        // Trace well above the box — no contact.
        Vector3 mins = new(-4, -4, -4), maxs = new(4, 4, 4);
        TraceResult tr = services.Trace.Trace(
            new Vector3(-32, 32, 300), mins, maxs, new Vector3(32, 32, 300), MoveFilter.WorldOnly, null);

        Assert.Equal(1f, tr.Fraction);
        Assert.False(tr.StartSolid);
        Assert.Null(tr.DpHitTextureName);   // DP sets trace_dphittexturename = 0/string_null on a miss
    }

    [Fact]
    public void Trace_PureStartSolid_Leaves_HitTextureName_Null()
    {
        // FAITHFUL CORRECTION (vs recon §A.5 test #4): trace_dphittexturename reads trace->hittexture ONLY
        // (prvm_cmds.c:5242), which is set exclusively on an ENTER event (collision.c:732). A pure startsolid
        // (started inside, no enter event) stores the texture in the SEPARATE trace->starttexture field
        // (collision.c:753) that has NO QC accessor — so trace_dphittexturename stays NULL. We mirror that:
        // a started-inside trace reports DpHitTextureName == null even though StartSolid is true.
        BspCollisionBuilder.Result r = BspCollisionBuilder.Build(OneBoxNamed("common/caulk",
            new Vector3(0, 0, 0), new Vector3(64, 64, 64)));
        var services = new EngineServices(r.World);

        Vector3 mins = new(-4, -4, -4), maxs = new(4, 4, 4);
        // Start AND end inside the box → startsolid, no enter event.
        TraceResult tr = services.Trace.Trace(
            new Vector3(32, 32, 32), mins, maxs, new Vector3(40, 32, 32), MoveFilter.WorldOnly, null);

        Assert.True(tr.StartSolid);
        Assert.Null(tr.DpHitTextureName);
    }

    [Fact]
    public void Trace_Reports_HitTextureName_Of_Patch()
    {
        // A single flat bezier patch (3x3 control grid, all coplanar at z=0) named "mapname/grate" with SOLID
        // contents → the builder tessellates it into walkable floor slabs that must carry the patch shader, so a
        // box dropped onto it reports DpHitTextureName == that shader (DP's BIH_COLLISIONTRIANGLE → texture->name).
        BspData bsp = FlatPatchNamed("mapname/grate");
        BspCollisionBuilder.Result r = BspCollisionBuilder.Build(bsp);
        var services = new EngineServices(r.World);
        Assert.NotEmpty(r.World.Brushes);   // the patch tessellated into collision slabs

        Vector3 mins = new(-4, -4, -4), maxs = new(4, 4, 4);
        // Drop straight down onto the patch plane (z=0) from above.
        TraceResult tr = services.Trace.Trace(
            new Vector3(32, 32, 40), mins, maxs, new Vector3(32, 32, -8), MoveFilter.WorldOnly, null);

        Assert.True(tr.Fraction < 1f, "the box must land on the patch");
        Assert.Equal("mapname/grate", tr.DpHitTextureName);
    }

    /// <summary>A worldspawn BSP with one flat PATCH face (3x3 coplanar grid at z=0) carrying the named shader.</summary>
    private static BspData FlatPatchNamed(string shader)
    {
        // 3x3 control grid spanning [0,64]x[0,64] at z=0. A flat patch tessellates to coplanar triangles.
        var verts = new List<BspVertex>();
        for (int gy = 0; gy < 3; gy++)
        for (int gx = 0; gx < 3; gx++)
        {
            verts.Add(new BspVertex(
                new Vector3(gx * 32f, gy * 32f, 0f),
                new Vector2(gx * 0.5f, gy * 0.5f),
                new Vector2(gx * 0.5f, gy * 0.5f),
                new Vector3(0, 0, 1),
                new BspColor(255, 255, 255, 255)));
        }

        var face = new BspFace(
            TextureIndex: 0, EffectIndex: -1, Type: BspFaceType.Patch,
            FirstVertex: 0, VertexCount: 9, FirstIndex: 0, IndexCount: 0,
            LightmapIndex: -1, PatchWidth: 3, PatchHeight: 3);

        return new BspData
        {
            Vertices = verts.ToArray(),
            Faces = new[] { face },
            Textures = new[] { new BspTexture(shader, 0, Solid) },
            // Worldspawn model owns the one patch face (and no brushes).
            Models = new[] { new BspModel(new Vector3(0, 0, -32), new Vector3(64, 64, 8), 0, 1, 0, 0) },
        };
    }

    // ---- real data: parse the Models lump + build collision from a shipped map ----------------------

    [Fact]
    public void Real_Bsp_Models_Lump_Parses_And_Splits_Worldspawn()
    {
        if (!Directory.Exists(DataDir)) return;
        using var vfs = new VirtualFileSystem();
        if (!vfs.MountContentRoot(DataDir)) return;
        string? bspPath = vfs.Find("maps/", "bsp").FirstOrDefault();
        if (bspPath is null) return;

        BspData bsp = BspReader.Read(vfs.ReadBytes(bspPath));
        Assert.True(bsp.Models.Length >= 1, "every IBSP has at least the worldspawn model");

        // Model 0 owns a contiguous brush range starting at 0 (the standard Q3 layout).
        Assert.Equal(0, bsp.Models[0].FirstBrush);
        Assert.True(bsp.Models[0].BrushCount <= bsp.Brushes.Length);

        BspCollisionBuilder.Result r = BspCollisionBuilder.Build(bsp);
        Assert.Equal(bsp.Models.Length - 1, r.Submodels.Count);             // one submodel per inline model

        // The static world holds worldspawn brushes PLUS the tessellated slabs of worldspawn bezier patches
        // (patches carry no brushes in the BSP, so the builder tessellates them — see BspPatchCollisionTests),
        // and so it can exceed the worldspawn BRUSH count. The precise "no submodel brush leaks into the world"
        // guarantee is covered by the synthetic TwoBoxBsp tests above; here we just confirm the split produced a
        // non-empty world alongside the right number of submodels.
        Assert.NotEmpty(r.World.Brushes);
    }

    // ---- real data: the lightgrid lump (playtest r12 #41 — DP's per-position model lighting source) -----

    [Fact]
    public void Real_Bsp_LightGrid_Parses_And_Samples_NonBlack()
    {
        if (!Directory.Exists(DataDir)) return;
        using var vfs = new VirtualFileSystem();
        if (!vfs.MountContentRoot(DataDir)) return;
        string? bspPath = vfs.Find("maps/", "bsp").FirstOrDefault(p => p.Contains("stormkeep"));
        if (bspPath is null) return;

        BspData bsp = BspReader.Read(vfs.ReadBytes(bspPath));
        Assert.NotNull(bsp.LightGrid); // stock q3map2-compiled maps always ship lump 15
        LightGridData grid = bsp.LightGrid!;
        Assert.True(grid.Nx > 1 && grid.Ny > 1 && grid.Nz > 1, $"degenerate grid {grid.Nx}x{grid.Ny}x{grid.Nz}");

        // A sample at the world model's center must return SOME light (0..255 scale) — a fully black grid
        // would mean the dims/indexing are off (every playable spot on stormkeep is lit).
        var mid = (bsp.Models[0].Mins + bsp.Models[0].Maxs) * 0.5f;
        grid.Sample(mid, out var ambient, out var directed, out _);
        Assert.True(ambient.X + ambient.Y + ambient.Z + directed.X + directed.Y + directed.Z > 0f,
            $"black sample at world center {mid} (ambient={ambient}, directed={directed})");
    }

    // ---- brushless / non-solid inline BSP submodels (runningmanctf lower megahealth healpod) --------

    /// <summary>
    /// Synthetic BSP mirroring runningmanctf's lower megahealth alcove: worldspawn floor plus an inline
    /// "*1" submodel carrying 0 brushes and a single SURF_NONSOLID + CONTENTS_TRANSLUCENT curved patch.
    /// </summary>
    private static BspData NonSolidPatchSubmodelBsp()
    {
        var planes = new List<BspPlane>();
        var sides = new List<BspBrushSide>();
        var brushes = new List<BspBrush>();
        AddBox(planes, sides, brushes, new Vector3(-256, -256, -64), new Vector3(256, 256, 0));

        var verts = new List<BspVertex>();
        for (int gy = 0; gy < 3; gy++)
        for (int gx = 0; gx < 3; gx++)
        {
            verts.Add(new BspVertex(
                new Vector3(-40f + gx * 40f, -40f + gy * 40f, -48f + gy * 32f),
                new Vector2(gx * 0.5f, gy * 0.5f),
                new Vector2(gx * 0.5f, gy * 0.5f),
                new Vector3(0, 0, 1),
                new BspColor(255, 255, 255, 255)));
        }

        var patchFace = new BspFace(
            TextureIndex: 1, EffectIndex: -1, Type: BspFaceType.Patch,
            FirstVertex: 0, VertexCount: 9, FirstIndex: 0, IndexCount: 0,
            LightmapIndex: -1, PatchWidth: 3, PatchHeight: 3);

        return new BspData
        {
            Planes = planes.ToArray(),
            BrushSides = sides.ToArray(),
            Brushes = brushes.ToArray(),
            Vertices = verts.ToArray(),
            Faces = new[] { patchFace },
            Textures = new[]
            {
                new BspTexture("textures/common/solid", 0, Q3Contents.Solid),
                new BspTexture("textures/effects_healpod/healpod1_d",
                    Q3SurfaceFlags.NonSolid | Q3SurfaceFlags.NoMarks, Q3Contents.Translucent),
            },
            Models = new[]
            {
                new BspModel(new Vector3(-256, -256, -64), new Vector3(256, 256, 0), 0, 0, 0, 1),
                new BspModel(new Vector3(-40, -40, -48), new Vector3(40, 40, 16), 0, 1, 1, 0),
            },
        };
    }

    [Theory]
    [InlineData(PatchCollisionMode.DarkPlacesTriangles, true)]
    [InlineData(PatchCollisionMode.Slabs, false)]
    public void Brushless_NonSolid_Submodel_Does_Not_Synthesize_Solid_Aabb(PatchCollisionMode patchMode, bool dpArithmetic)
    {
        var opts = patchMode == PatchCollisionMode.DarkPlacesTriangles
            ? BspCollisionOptions.DarkPlaces
            : new BspCollisionOptions { PatchCollision = PatchCollisionMode.Slabs, DarkPlacesArithmetic = dpArithmetic };

        BspCollisionBuilder.Result r = BspCollisionBuilder.Build(NonSolidPatchSubmodelBsp(), options: opts);
        Assert.Single(r.Submodels);
        Assert.Empty(r.Submodels[0].Brushes);

        var services = new EngineServices(r.World);
        services.TraceImpl.DarkPlacesArithmetic = dpArithmetic;
        BspCollisionBuilder.RegisterSubmodels(r.Submodels, services.ModelsImpl);

        Entity healpod = services.Entities.Spawn();
        healpod.ClassName = "func_rotating";
        healpod.Solid = VortexArena.Common.Framework.Solid.Bsp;
        healpod.MoveType = MoveType.Push;
        services.Entities.SetModel(healpod, "*1");
        services.Entities.SetOrigin(healpod, new Vector3(0, 0, 48));

        // Loaded empty submodel must report true with 0 brushes so TraceService does not fall back to AABB.
        Assert.True(services.EntityTable.TryGetEntityBrushModel(healpod, out IReadOnlyList<Brush> brushes, out _));
        Assert.Empty(brushes);

        Entity player = services.Entities.Spawn();
        player.Solid = VortexArena.Common.Framework.Solid.SlideBox;
        player.Mins = new Vector3(-16, -16, -24);
        player.Maxs = new Vector3(16, 16, 45);
        services.Entities.SetOrigin(player, new Vector3(0, 0, 24));

        // Dropping straight down from above the healpod must pass through it and hit the world floor at z = 0
        // (player origin z = 24), NOT land on top of the healpod's AABB at z = 64 + 24 = 88.
        TraceResult drop = services.Trace.Trace(
            new Vector3(0, 0, 140), player.Mins, player.Maxs, new Vector3(0, 0, 10), MoveFilter.Normal, player);
        Assert.Null(drop.Ent);
        Assert.InRange(drop.EndPos.Z, 23.9f, 24.2f);

        // Walking horizontally through the healpod must not be blocked.
        TraceResult walk = services.Trace.Trace(
            new Vector3(-96, 0, 24), player.Mins, player.Maxs, new Vector3(96, 0, 24), MoveFilter.Normal, player);
        Assert.Equal(1f, walk.Fraction);
        Assert.False(walk.StartSolid);
        Assert.Null(walk.Ent);

        // MOVE_NOMONSTERS (hitscan / projectile / spawn checks) must also pass clean through.
        TraceResult ray = services.Trace.Trace(
            new Vector3(-96, 0, 48), Vector3.Zero, Vector3.Zero, new Vector3(96, 0, 48), MoveFilter.NoMonsters, null);
        Assert.Equal(1f, ray.Fraction);
        Assert.Null(ray.Ent);

        Assert.Equal(0, services.Trace.PointContents(new Vector3(0, 0, 48)) & SuperContents.Solid);
        Assert.False(services.Trace.BoxTouchesBrushModel(healpod, player, player.Mins, player.Maxs, quake3Compat: false));
    }

    [Theory]
    [InlineData(false)] // 0-brush non-solid patch submodel (runningmanctf)
    [InlineData(true)]  // nodraw/translucent-only brush submodel (darkzone/erbium/glowplant/techassault/xoylent)
    public void PushMove_Does_Not_Push_Or_Spin_Player_Inside_NonSolid_Brush_Pusher(bool withNodrawBrush)
    {
        BspData bsp;
        if (!withNodrawBrush)
        {
            bsp = NonSolidPatchSubmodelBsp();
        }
        else
        {
            var planes = new List<BspPlane>();
            var sides = new List<BspBrushSide>();
            var brushes = new List<BspBrush>();
            AddBox(planes, sides, brushes, new Vector3(-256, -256, -64), new Vector3(256, 256, 0));
            // Brush 1: nodraw translucent brush (0 solid contents) inside "*1"
            int firstSide = sides.Count;
            (Vector3 n, float d)[] faces =
            {
                (new Vector3(1, 0, 0), 40), (new Vector3(-1, 0, 0), 40),
                (new Vector3(0, 1, 0), 40), (new Vector3(0, -1, 0), 40),
                (new Vector3(0, 0, 1), 16), (new Vector3(0, 0, -1), 48),
            };
            foreach ((Vector3 n, float d) in faces)
            {
                sides.Add(new BspBrushSide(planes.Count, 1, -1));
                planes.Add(new BspPlane(n, d));
            }
            brushes.Add(new BspBrush(firstSide, 6, 1));
            bsp = new BspData
            {
                Planes = planes.ToArray(),
                BrushSides = sides.ToArray(),
                Brushes = brushes.ToArray(),
                Textures = new[]
                {
                    new BspTexture("textures/common/solid", 0, Q3Contents.Solid),
                    new BspTexture("textures/common/nodraw", Q3SurfaceFlags.NonSolid | Q3SurfaceFlags.NoDraw, Q3Contents.Translucent),
                },
                Models = new[]
                {
                    new BspModel(new Vector3(-256, -256, -64), new Vector3(256, 256, 0), 0, 0, 0, 1),
                    new BspModel(new Vector3(-40, -40, -48), new Vector3(40, 40, 16), 0, 0, 1, 1),
                },
            };
        }

        BspCollisionBuilder.Result r = BspCollisionBuilder.Build(bsp);
        var services = new EngineServices(r.World);
        BspCollisionBuilder.RegisterSubmodels(r.Submodels, services.ModelsImpl);

        Entity rotator = services.Entities.Spawn();
        rotator.ClassName = "func_rotating";
        rotator.Solid = VortexArena.Common.Framework.Solid.Bsp;
        rotator.MoveType = MoveType.Push;
        rotator.AVelocity = new Vector3(0, 100f, 0);
        services.Entities.SetModel(rotator, "*1");
        services.Entities.SetOrigin(rotator, new Vector3(0, 0, 48));

        Entity player = services.Entities.Spawn();
        player.Solid = VortexArena.Common.Framework.Solid.SlideBox;
        player.MoveType = MoveType.Walk;
        player.Mins = new Vector3(-16, -16, -24);
        player.Maxs = new Vector3(16, 16, 45);
        Vector3 startOrigin = new(16, 0, 24);
        Vector3 startAngles = new(0, 45f, 0);
        player.Angles = startAngles;
        services.Entities.SetOrigin(player, startOrigin);

        var ctx = new PhysicsContext(services.Trace, services.EntityTable.LinkEdict)
        {
            Entities = () => services.EntityTable.All,
            EntitiesInBox = services.EntityTable.EntitiesInBox,
            FrameTime = 0.1f,
        };

        ctx.PushMove(rotator, 0.1f);

        Assert.Equal(10f, rotator.Angles.Y, 3);
        Assert.Equal(startOrigin, player.Origin);
        Assert.Equal(startAngles, player.Angles);
    }

    [Fact]
    public void Real_RunningmanCtf_Lower_Megahealth_Healpods_Are_Not_Solid()
    {
        if (!Directory.Exists(DataDir)) return;
        using var vfs = new VirtualFileSystem();
        if (!vfs.MountContentRoot(DataDir)) return;
        string? bspPath = vfs.Find("maps/", "bsp").FirstOrDefault(p => p.EndsWith("/runningmanctf.bsp") || p == "maps/runningmanctf.bsp");
        if (bspPath is null) return;

        BspData bsp = BspReader.Read(vfs.ReadBytes(bspPath));
        BspCollisionBuilder.Result r = BspCollisionBuilder.Build(bsp);
        var services = new EngineServices(r.World);
        BspCollisionBuilder.RegisterSubmodels(r.Submodels, services.ModelsImpl);

        // Spawn both lower megahealth func_rotating healpod entities (*13 and *14).
        (string model, Vector3 rotOrigin, Vector3 megaOrigin)[] pods =
        {
            ("*13", new Vector3(-1280f, 2032f, -208f), new Vector3(-1280f, 2032f, -244f)),
            ("*14", new Vector3(368f, 384f, -208f), new Vector3(368f, 384f, -244f)),
        };

        var rotators = new List<Entity>();
        foreach (var (model, rotOrigin, _) in pods)
        {
            Entity rot = services.Entities.Spawn();
            rot.ClassName = "func_rotating";
            rot.Solid = VortexArena.Common.Framework.Solid.Bsp;
            rot.MoveType = MoveType.Push;
            services.Entities.SetModel(rot, model);
            services.Entities.SetOrigin(rot, rotOrigin);
            rotators.Add(rot);
        }

        Entity player = services.Entities.Spawn();
        player.Solid = VortexArena.Common.Framework.Solid.SlideBox;
        player.Mins = new Vector3(-16, -16, -24);
        player.Maxs = new Vector3(16, 16, 45);

        for (int i = 0; i < pods.Length; i++)
        {
            Vector3 mega = pods[i].megaOrigin;
            // Dropping from above the healpod's top (z = -192; player feet at -180, head at -111, below ceiling)
            // must pass straight through the healpod and land on the real floor at z = -256 (player origin z = -232),
            // NOT stand on top of the healpod AABB at z = -168.
            TraceResult drop = services.Trace.Trace(
                mega + new Vector3(0, 0, 88), player.Mins, player.Maxs, mega, MoveFilter.Normal, player);
            Assert.NotEqual(rotators[i], drop.Ent);
            Assert.False(drop.StartSolid);
            Assert.InRange(drop.EndPos.Z, -233f, -231f);

            // Sweeping horizontally through the megahealth must not hit the healpod.
            TraceResult across = services.Trace.Trace(
                mega + new Vector3(-64, 0, 16), player.Mins, player.Maxs, mega + new Vector3(64, 0, 16), MoveFilter.Normal, player);
            Assert.NotEqual(rotators[i], across.Ent);
            Assert.False(across.StartSolid);
        }
    }
}
