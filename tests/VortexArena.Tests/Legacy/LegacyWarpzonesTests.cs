using System.Numerics;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Engine.Collision;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Materials;
using VortexArena.Formats.Vfs;
using VortexArena.Legacy.Presentation;
using Xunit;

namespace VortexArena.Tests.Legacy;

/// <summary>The warpzones of a level joined in legacy mode, taken from the map file (there are no native entities).</summary>
[Collection("GlobalState")]
public sealed class LegacyWarpzonesTests
{
    private const string Pair = """
        { "classname" "trigger_warpzone" "model" "*1" "targetname" "there" "killtarget" "left" }
        { "classname" "func_door" "model" "*2" }
        { "classname" "trigger_warpzone" "model" "*3" "target" "there" "killtarget" "right" }
        { "classname" "target_position" "targetname" "left" "origin" "1 2 3" }
        { "classname" "target_position" "targetname" "right" "origin" "4 5 6" "angle" "90" }
        """;

    private static BspData Map(string entities, int models = 4) =>
        new() { Models = new BspModel[models], Entities = EntityLumpParser.Parse(entities) };

    private static VirtualFileSystem? Files(string map)
    {
        var files = new VirtualFileSystem();
        if (TestPaths.HasData && files.MountContentRoot(TestPaths.Data) && files.Exists($"maps/{map}.bsp")) return files;
        Assert.False(File.Exists(Path.Combine(TestPaths.Data, "maps", map + ".pk3")), "the map is installed and was not found");
        return null;
    }

    [Fact]
    public void WindowsAreBuiltWithTheLevelAndEverythingElseWithItsEntity()
    {
        LegacyWarpzones zones = LegacyWarpzones.From(Map(Pair));
        Assert.Equal(new[] { 1, 3 }, zones.WindowModels.Order());
        Assert.Equal(new[] { 2 }, zones.EntityModels(4));
        Assert.True(zones.Any);
    }

    [Theory]
    [InlineData("\"spawnflags\" \"1\" ")]      // a zone that moves
    [InlineData("\"targetname\" \"there\" ")]  // two of one name: no telling which is meant
    public void AWindowWithoutAKnownPartnerStaysWithItsEntity(string extra)
    {
        string entities = Pair.Replace("\"model\" \"*3\" ", "\"model\" \"*3\" " + extra);
        LegacyWarpzones zones = LegacyWarpzones.From(Map(entities));
        Assert.False(zones.Any);
        Assert.Equal(new[] { 1, 2, 3 }, zones.EntityModels(4).Order());
    }

    [Fact]
    public void ALevelWithoutWarpzonesHasNone()
    {
        LegacyWarpzones zones = LegacyWarpzones.From(Map("""{ "classname" "func_door" "model" "*1" }"""));
        Assert.False(zones.Any);
        Assert.Empty(zones.Zones.Zones);
    }

    [Fact]
    public void AGameModeFilterDoesNotHideAWindow()
    {
        string entities = Pair.Replace("\"classname\" \"trigger_warpzone\"", "\"classname\" \"trigger_warpzone\" \"gametypefilter\" \"+ctf\"");
        Assert.Equal(2, LegacyWarpzones.From(Map(entities)).WindowModels.Count);
        Assert.Empty(BspWarpzoneViews.StaticZones(Map(entities), new MapEntityFilter.GametypeContext("dm", false, false),
            new VortexArena.Engine.Simulation.SurfaceService(new VortexArena.Engine.Simulation.ModelService())).Zones);
    }

    [Fact]
    public void AFixedCamerasScreenIsAWindowToo()
    {
        LegacyWarpzones zones = LegacyWarpzones.From(Map("""
            { "classname" "func_camera" "model" "*1" "target" "eye" }
            { "classname" "target_position" "targetname" "eye" "origin" "10 20 30" "angle" "45" }
            """));
        Assert.Equal(new[] { 1 }, zones.WindowModels);
        Assert.Equal(new Vector3(10, 20, 30), zones.Cameras[1].Origin);
    }

    [Fact]
    public void ErbiumsTwoWindowsLeadToEachOther()
    {
        if (Files("erbium") is not { } files) return;
        BspData bsp = BspReader.Read(files.ReadBytes("maps/erbium.bsp"));
        LegacyWarpzones zones = LegacyWarpzones.From(bsp);

        Assert.Equal(new[] { 6, 7 }, zones.WindowModels.Order());
        Assert.DoesNotContain(6, zones.EntityModels(bsp.Models.Length));
        Assert.Contains(1, zones.EntityModels(bsp.Models.Length));
        Assert.Equal(2, zones.Zones.Zones.Count);

        Warpzone high = zones.Zones.Zones.Single(z => z.Trigger!.Model == "*6"), low = zones.Zones.Zones.Single(z => z.Trigger!.Model == "*7");
        Assert.Same(low, high.Partner);
        Assert.Same(high, low.Partner);
        foreach ((Warpzone zone, int model) in new[] { (high, 6), (low, 7) })
        {
            // The plane lies in the window's own face, and the face carries the shader that asks for a view.
            BspModel range = bsp.Models[model];
            BspFace face = bsp.Faces[range.FirstFace];
            Assert.Equal(1, range.FaceCount);
            Assert.EndsWith("effects_warpzone/wavy", bsp.Textures[face.TextureIndex].ShaderName);
            WarpzoneTransform t = zone.Transform;
            Assert.True(t.Valid);
            for (int i = 0; i < face.VertexCount; i++)
            {
                Vector3 corner = bsp.Vertices[face.FirstVertex + i].Position;
                Assert.InRange(Vector3.Dot(corner - t.InOrigin, t.InForward), -0.5f, 0.5f);
                // Through the window, a corner of one is on the plane of the other.
                Assert.InRange(Vector3.Dot(t.TransformOrigin(corner) - t.OutOrigin, t.OutForward), -0.5f, 0.5f);
            }
            // Someone in front of the window looking in looks out of the other one, away from it.
            Vector3 seen = t.Rotate(-t.InForward);
            Assert.True(Vector3.Distance(seen, t.OutForward) < 0.001f, $"{seen} is not {t.OutForward}");
        }
        // One faces along x and the other along y: the view is turned as well as moved.
        Assert.InRange(MathF.Abs(Vector3.Dot(high.Transform.InForward, low.Transform.InForward)), 0f, 0.01f);
    }

    [Fact]
    public void ErbiumsFarRoomIsVisibleThroughItsWindowOnly()
    {
        if (Files("erbium") is not { } files) return;
        BspData bsp = BspReader.Read(files.ReadBytes("maps/erbium.bsp"));
        var pvs = new BspPvs(bsp);
        Assert.True(pvs.HasVis);
        foreach (Warpzone zone in LegacyWarpzones.From(bsp).Zones.Zones)
        {
            // What PortalRenderer publishes for a window on screen.
            Vector3 exit = zone.Transform.OutOrigin + zone.Transform.OutForward * 8f;
            Vector3 there = zone.Transform.OutOrigin + zone.Transform.OutForward * 64f, box = new(24f);
            var exits = new LegacyExitClusters();
            Assert.False(exits.Sees(pvs, there - box, there + box));
            Assert.True(exits.Update(pvs, new[] { exit }));
            Assert.True(exits.Sees(pvs, there - box, there + box));
            Assert.False(exits.Update(pvs, new[] { exit }));   // nothing changed: the culls keep their answers
            Assert.True(exits.Update(pvs, Array.Empty<Vector3>()));
            Assert.False(exits.Sees(pvs, there - box, there + box));
        }
    }

    [Fact]
    public void TheWindowShaderAsksForACameraView()
    {
        // MapLoader makes a window of a face for this keyword; the look of the face comes from the renderer.
        if (Files("erbium") is not { } files) return;
        ShaderDef? window = null;
        foreach (string path in files.Find("scripts/", ".shader"))
            if (Q3ShaderParser.Parse(files.ReadText(path)).TryGetValue("textures/effects_warpzone/wavy", out ShaderDef? found)) window = found;
        Assert.NotNull(window);
        Assert.True(window.Dp.Camera);
    }

    [Fact]
    public void LegacyModeAttachesTheRendererToTheLevel()
    {
        // The game assembly needs the engine to run, so the wiring is read from its source.
        string folder = Path.Combine(TestPaths.RepoRoot, "game", "legacy");
        string level = File.ReadAllText(Path.Combine(folder, "GodotLegacyPresentation.cs"));
        int build = level.IndexOf("MapLoader.BuildMap(bsp, _assets.Assets, levelName, submodels)", StringComparison.Ordinal);
        int attach = level.IndexOf("AttachWarpzones(bsp, warpzones)", StringComparison.Ordinal);
        Assert.True(build > 0 && attach > build);
        Assert.Contains("warpzones.EntityModels(bsp.Models.Length)", level);
        Assert.Contains("ReleaseWarpzones();", level);

        string frame = File.ReadAllText(Path.Combine(folder, "GodotLegacyPresentation.Colour.cs"));
        int windows = frame.IndexOf("TickWarpzones(delta)", StringComparison.Ordinal);
        Assert.True(windows > 0 && windows < frame.IndexOf("_water.TickFrame(delta)", StringComparison.Ordinal));
    }
}
