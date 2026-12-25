using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Decor;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Lighting;
using VortexArena.Formats.Vmap;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests;

/// <summary>A decorated or edited map is played from its editable document, and its warpzones have to work there
/// as they do on the compiled map.</summary>
[Collection("GlobalState")]
public class VmapWarpzoneTests
{
    private const string Opening = "textures/common/warpzone";

    // A box whose one face, the one towards `front`, is the opening.
    private static VmapBrush Box(int id, Vector3 min, Vector3 max, Vector3 front, string material, string others)
    {
        var brush = new VmapBrush { Id = id, ContentFlags = 1 };
        foreach (var (normal, distance) in new[]
                 {
                     (Vector3.UnitX, max.X), (-Vector3.UnitX, -min.X), (Vector3.UnitY, max.Y),
                     (-Vector3.UnitY, -min.Y), (Vector3.UnitZ, max.Z), (-Vector3.UnitZ, -min.Z),
                 })
            brush.Faces.Add(new VmapFace
            {
                Plane = new VmapPlane(normal, distance), Material = normal == front ? material : others,
                ContentFlags = 1, Projection = VmapTexProjection.AxialFor(normal),
            });
        brush.IsToolBrush = brush.Faces.All(face => VmapBrush.IsToolMaterial(face.Material));
        return brush;
    }

    private static VmapEntity Entity(int id, string name, params (string Key, string Value)[] fields)
    {
        var entity = new VmapEntity { Id = id, ClassName = name };
        entity.Fields["classname"] = name;
        foreach ((string key, string value) in fields) entity.Fields[key] = value;
        return entity;
    }

    // A window looking along +X at x=0 and its partner looking along -X at x=500, with a wall behind the first.
    private static VmapDocument TwoWindows()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(Box(1, new(-40, -64, -64), new(-8, 64, 64), Vector3.UnitX, "textures/test/backdrop", "textures/test/wall"));
        doc.Brushes.Add(Box(2, new(-8, -16, -16), new(0, 16, 16), Vector3.UnitX, Opening, "textures/common/caulk"));
        doc.Brushes.Add(Box(3, new(500, -16, -16), new(508, 16, 16), -Vector3.UnitX, Opening, "textures/common/caulk"));
        doc.Brushes[1].SubmodelIndex = 1;
        doc.Brushes[2].SubmodelIndex = 2;
        VmapEntity a = Entity(1, "trigger_warpzone", ("model", "*1"), ("targetname", "a"), ("target", "b"));
        VmapEntity b = Entity(2, "trigger_warpzone", ("model", "*2"), ("targetname", "b"), ("target", "a"));
        a.BrushIds.Add(2);
        b.BrushIds.Add(3);
        doc.Entities.AddRange(new[] { a, b });
        return doc;
    }

    private static WarpzoneManager ClientZones(VmapDocument doc, out WarpzoneMap map)
    {
        BspCollisionBuilder.Result built = VmapCollisionBuilder.Build(doc);
        var services = new EngineServices(new CollisionWorld());
        BspCollisionBuilder.RegisterSubmodels(built.Submodels, services.ModelsImpl);
        map = WarpzoneMap.From(doc, built.Submodels);
        return BspWarpzoneViews.StaticZones(map, new MapEntityFilter.GametypeContext("dm", false, false), services.SurfacesImpl);
    }

    [Fact]
    public void AWindowHasASurfaceToFindItsPlaneFrom()
    {
        BspCollisionBuilder.Submodel window = VmapCollisionBuilder.Build(TwoWindows()).Submodels.Single(s => s.Name == "*1");

        ModelSurface surface = Assert.Single(window.Surfaces!);          // the caulked sides are not drawn
        Assert.Equal(Opening, surface.Texture);
        Assert.All(surface.Points, p => Assert.Equal(0f, p.X, 3));
    }

    [Fact]
    public void TheClientLinksTheWindowsOfAnEditableMap()
    {
        WarpzoneManager zones = ClientZones(TwoWindows(), out WarpzoneMap map);

        Assert.True(map.HasWarpzones);
        Assert.Equal(2, zones.Zones.Count);
        Assert.All(zones.Zones, zone => Assert.True(zone.Linked));
        Assert.Equal(0f, zones.Zones[0].InOrigin.X, 3);
        Assert.Equal(500f, zones.Zones[1].InOrigin.X, 3);
    }

    [Fact]
    public void TheServerLinksTheSameWindowsAndTheClientMayPredictThem()
    {
        VmapDocument doc = TwoWindows();
        BspCollisionBuilder.Result built = VmapCollisionBuilder.Build(doc);
        float reach = WeaponFiring.CurrentMaxShotDistance;               // booting fits it to the map
        var world = new GameWorld(built.World, EntityDict.FromVmapDocument(doc)) { MapName = "windows", BrushModels = built.Submodels };
        try
        {
            world.Boot("dm");
            world.Warpzones.InitMapZones();

            Assert.Equal(2, world.Warpzones.Zones.Count);
            Assert.All(world.Warpzones.Zones, zone => Assert.True(zone.Linked));

            string key = BspWarpzoneViews.PredictionKey(world.MapEntityFields, world.Warpzones);
            Assert.NotEmpty(key);
            WarpzoneManager client = ClientZones(TwoWindows(), out WarpzoneMap map);
            Assert.True(BspWarpzoneViews.EnablePrediction(map.Entities, client, key));
        }
        finally
        {
            world.Shutdown();
            WeaponFiring.CurrentMaxShotDistance = reach;
        }
    }

    [Fact]
    public void AWindowIsDrawnAndHidesNothingBehindIt()
    {
        VmapDocument doc = TwoWindows();
        IReadOnlyList<VmapSurface> drawn = VmapGeometryBuilder.BuildSurfaces(doc, new VmapSurfaceOptions { CullOccludedFaces = true });

        Assert.Contains(drawn, s => s.Material == Opening);
        VmapSurface backdrop = Assert.Single(drawn, s => s.Material == "textures/test/backdrop");
        float area = 0;
        for (int i = 0; i + 2 < backdrop.Indices.Count; i += 3)
        {
            Vector3 p = backdrop.Positions[backdrop.Indices[i]];
            area += Vector3.Cross(backdrop.Positions[backdrop.Indices[i + 1]] - p, backdrop.Positions[backdrop.Indices[i + 2]] - p).Length() / 2;
        }
        Assert.Equal(128f * 128f, area, 0);
    }

    [Fact]
    public void AWindowSavedAsAToolBrushIsReadAsAWindow()
    {
        VmapDocument doc = TwoWindows();
        foreach (VmapBrush brush in doc.Brushes.Skip(1)) brush.IsToolBrush = true;       // as older files have it

        VmapDocument read = VmapText.Parse(VmapText.Write(doc));

        Assert.All(read.Brushes, brush => Assert.False(brush.IsToolBrush));
        Assert.True(VmapBrush.IsToolMaterial("textures/common/caulk"));
    }

    /// <summary>The compiler leaves a grate, a decal or a glowing sheet without contents. Players and shots pass it.</summary>
    [Fact]
    public void ABrushWithoutContentsBlocksNothing()
    {
        const int nonsolid = 0x4000;
        VmapDocument doc = TwoWindows();
        doc.Brushes.RemoveRange(1, 2);
        VmapBrush grate = Box(4, new(100, -64, -64), new(104, 64, 64), Vector3.UnitX, "textures/test/grate", "textures/common/nodrawnonsolid");
        foreach (VmapFace face in grate.Faces.Where(face => face.Material != "textures/test/grate"))
            (face.SurfaceFlags, face.ContentFlags) = (nonsolid, 0);
        VmapBrush plain = Box(5, new(200, -64, -64), new(204, 64, 64), Vector3.UnitX, "textures/test/wall", "textures/test/wall");
        grate.ContentFlags = plain.ContentFlags = 0;      // as older files have the first, and nobody set the second
        doc.Brushes.AddRange(new[] { grate, plain });

        VmapDocument read = VmapText.Parse(VmapText.Write(doc));

        Assert.Equal(new[] { 1, VmapBrush.NoContents, 0 }, read.Brushes.Select(brush => brush.ContentFlags));
        var traces = new TraceService(VmapCollisionBuilder.Build(read).World);
        Assert.Equal(1f, traces.Trace(new(50, 0, 0), default, default, new(150, 0, 0), MoveFilter.Normal, null).Fraction);
        Assert.InRange(traces.Trace(new(150, 0, 0), default, default, new(250, 0, 0), MoveFilter.Normal, null).Fraction, 0, .51f);
        // It is not painted as a wall either, and lets light through.
        Assert.DoesNotContain(MapInterpreter.Interpret(read).Surfaces, run => run.SourceFaces.Any(face => face.BrushId == 4));
        Assert.DoesNotContain(LightTrace.World(read), triangle => triangle.A.X is > 99 and < 105);
    }

    /// <summary>Geoplanetary hangs a glowing sheet in front of each opening. It was painted as a wall, and hid the view.</summary>
    [Fact]
    public void TheGlowInFrontOfAWindowIsNoWall()
    {
        VmapDocument doc = TwoWindows();
        foreach (var (min, max) in new (Vector3, Vector3)[]
                 {
                     (new(-40, -160, -160), new(540, 160, -128)), (new(-40, -160, 128), new(540, 160, 160)),
                     (new(-40, -160, -128), new(540, -128, 128)), (new(-40, 128, -128), new(540, 160, 128)),
                     (new(-40, -128, -128), new(-8, 128, 128)), (new(508, -128, -128), new(540, 128, 128)),
                 })
            doc.Brushes.Add(Box(doc.Brushes.Count + 1, min, max, Vector3.Zero, "", "textures/test/wall"));
        VmapEntity start = Entity(3, "info_player_deathmatch");
        start.SetOrigin(new(100, 0, -100));
        doc.Entities.Add(start);
        VmapPatch Sheet(int id, float x, int surface)
        {
            var patch = new VmapPatch { Id = id, Material = "textures/effects_warpzone/blueedge", Width = 3, Height = 3, SurfaceFlags = surface };
            for (int row = 0; row < 3; row++)
                for (int column = 0; column < 3; column++)
                {
                    patch.Controls.Add(new(x, column * 128 - 128, row * 128 - 128));
                    patch.ControlUvs.Add(new(column / 2f, row / 2f));
                }
            return patch;
        }
        doc.Patches.AddRange(new[] { Sheet(1, .5f, 0x4020), Sheet(2, 300, 0) });

        Assert.Equal(new[] { "patch:2" }, MapInterpreter.Interpret(doc).Surfaces.Select(run => run.TargetKey).Where(key => key.StartsWith("patch")));
    }
}
