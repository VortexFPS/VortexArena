using System.Numerics;
using VortexArena.Common.Config;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Materials;
using VortexArena.Formats.Vfs;
using VortexArena.Legacy.Csqc;
using VortexArena.Legacy.Presentation;
using VortexArena.Legacy.Protocol;
using VortexArena.QuakeC;
using VortexArena.Tests.QuakeC;
using Xunit;

namespace VortexArena.Tests.Legacy;

/// <summary>The warpzones of a level joined in legacy mode: static BSP pairs plus dynamic CSQC <c>camera_transform</c>.</summary>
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

    private static BspData TwoPortalBsp(string entityText)
    {
        var verts = new List<BspVertex>();
        var tris = new List<int>();
        var faces = new List<BspFace>();
        var models = new List<BspModel> { new(Vector3.Zero, Vector3.Zero, 0, 0, 0, 0) };

        void AddQuad(Vector3[] q, Vector3 normal, int[] winding)
        {
            int firstVert = verts.Count, firstTri = tris.Count;
            foreach (Vector3 p in q)
                verts.Add(new BspVertex(p, default, default, normal, new BspColor(255, 255, 255, 255)));
            tris.AddRange(winding);
            int faceIdx = faces.Count;
            faces.Add(new BspFace(0, -1, BspFaceType.Flat, firstVert, 4, firstTri, 6, -1, 0, 0));
            Vector3 mn = q[0], mx = q[0];
            for (int i = 1; i < q.Length; i++) { mn = Vector3.Min(mn, q[i]); mx = Vector3.Max(mx, q[i]); }
            models.Add(new BspModel(mn, mx, faceIdx, 1, 0, 0));
        }

        // *1: centered at (0, 0, 0), facing +X
        AddQuad([new(0, -64, -64), new(0, 64, -64), new(0, 64, 64), new(0, -64, 64)], new(1, 0, 0), [0, 2, 1, 0, 3, 2]);
        // *2: centered at (500, 0, 48), facing -X
        AddQuad([new(500, -64, -16), new(500, 64, -16), new(500, 64, 112), new(500, -64, 112)], new(-1, 0, 0), [0, 1, 2, 0, 2, 3]);
        // *3: func_door / spare inline brush
        AddQuad([new(100, 100, 0), new(164, 100, 0), new(164, 164, 0), new(100, 164, 0)], new(0, 0, 1), [0, 1, 2, 0, 2, 3]);

        return new BspData
        {
            Textures = [new BspTexture("textures/effects_warpzone/wavy", 0, SuperContents.Solid)],
            Vertices = verts.ToArray(),
            Triangles = tris.ToArray(),
            Faces = faces.ToArray(),
            Models = models.ToArray(),
            Entities = EntityLumpParser.Parse(entityText),
        };
    }

    private static VirtualFileSystem? Files(string map)
    {
        var files = new VirtualFileSystem();
        if (TestPaths.HasData && files.MountContentRoot(TestPaths.Data) && files.Exists($"maps/{map}.bsp")) return files;
        Assert.False(File.Exists(Path.Combine(TestPaths.Data, "maps", map + ".pk3")), "the map is installed and was not found");
        return null;
    }

    private static void Near(Vector3 expected, Vector3 actual, float tol = 0.05f) =>
        Assert.True(Vector3.Distance(expected, actual) <= tol, $"expected {expected}, got {actual} (tol {tol})");

    [Fact]
    public void WindowsAreBuiltWithTheLevelAndEverythingElseWithItsEntity()
    {
        LegacyWarpzones zones = LegacyWarpzones.From(Map(Pair));
        Assert.Equal(new[] { 1, 3 }, zones.WindowModels.Order());
        Assert.Empty(zones.DynamicWindowModels);
        Assert.False(zones.HasDynamicWindows);
        Assert.Equal(new[] { 2 }, zones.EntityModels(4));
        Assert.True(zones.Any);
    }

    [Theory]
    [InlineData("\"spawnflags\" \"1\" ")]      // a zone that moves
    [InlineData("\"targetname\" \"there\" ")]  // two of one name: no telling which is meant
    public void MovingOrAmbiguousWindowsAreRegisteredAsDynamicAndStartUnlinked(string extra)
    {
        string entities = Pair.Replace("\"model\" \"*3\" ", "\"model\" \"*3\" " + extra);
        LegacyWarpzones zones = LegacyWarpzones.From(Map(entities));
        Assert.True(zones.Any);
        Assert.True(zones.HasDynamicWindows);
        Assert.Equal(new[] { 1, 3 }, zones.WindowModels.Order());
        Assert.Equal(new[] { 1, 3 }, zones.DynamicWindowModels.Order());
        Assert.Equal(new[] { 2 }, zones.EntityModels(4));
        // Neither zone has a static partner yet, so PortalRenderer keeps their placeholder until CSQC runs.
        Assert.All(zones.Zones.Zones, z => Assert.False(z.Linked));
    }

    [Fact]
    public void ALevelWithoutWarpzonesHasNone()
    {
        LegacyWarpzones zones = LegacyWarpzones.From(Map("""{ "classname" "func_door" "model" "*1" }"""));
        Assert.False(zones.Any);
        Assert.False(zones.HasDynamicWindows);
        Assert.Empty(zones.Zones.Zones);
    }

    [Fact]
    public void AGameModeFilterDoesNotHideAWindow()
    {
        string entities = Pair.Replace("\"classname\" \"trigger_warpzone\"", "\"classname\" \"trigger_warpzone\" \"gametypefilter\" \"+ctf\"");
        Assert.Equal(2, LegacyWarpzones.From(Map(entities)).WindowModels.Count);
        Assert.Empty(BspWarpzoneViews.StaticZones(Map(entities), new MapEntityFilter.GametypeContext("dm", false, false),
            new SurfaceService(new ModelService())).Zones);
    }

    [Fact]
    public void AFixedCamerasScreenIsAWindowToo()
    {
        LegacyWarpzones zones = LegacyWarpzones.From(Map("""
            { "classname" "func_camera" "model" "*1" "target" "eye" }
            { "classname" "target_position" "targetname" "eye" "origin" "10 20 30" "angle" "45" }
            """));
        Assert.Equal(new[] { 1 }, zones.WindowModels);
        Assert.Equal(new[] { 1 }, zones.CameraModels);
        Assert.False(zones.HasDynamicWindows);
        Assert.Equal(new Vector3(10, 20, 30), zones.Cameras[1].Origin);
        Assert.Equal(new Vector3(10, 20, 30), zones.GetCameraPose(1)!.Origin);
    }

    [Fact]
    public void ErbiumsTwoWindowsLeadToEachOther()
    {
        if (Files("erbium") is not { } files) return;
        BspData bsp = BspReader.Read(files.ReadBytes("maps/erbium.bsp"));
        LegacyWarpzones zones = LegacyWarpzones.From(bsp);

        Assert.Equal(new[] { 6, 7 }, zones.WindowModels.Order());
        Assert.False(zones.HasDynamicWindows);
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

        string wz = File.ReadAllText(Path.Combine(folder, "GodotLegacyPresentation.Warpzones.cs"));
        Assert.Contains("Prof.Sample(\"legacy.warpzones\")", wz);
        Assert.Contains("zones.SyncFromCsqc(", wz);
        Assert.Contains("zones.GetCameraPose(", wz);
    }

    // ---- Real QuakeC camera_transform tests -----------------------------------------------------------

    /// <summary>Minimal CSQC rig that runs a real compiled QuakeC program and captures submitted windows.</summary>
    private sealed class WarpzoneQcRig : IDisposable
    {
        public readonly CvarService Cvars = new();
        public readonly VirtualFileSystem Vfs = new();
        public readonly LegacyQcHost Services;
        public readonly CsqcConsole Console;
        public readonly NullLegacyPresentation Presentation = new();
        public readonly CsqcClientState State = new();
        public readonly CsqcHost Host;
        public readonly int GSelf, GOther, GTime, GVForward, GVRight, GVUp, GTraceEndPos;
        public readonly int GTargetOrg, GOutFwd, GOutRight, GOutUp, GEnabled, GCallCount, GLastArgOrg, GLastArgAng, GLastInFwd;
        public readonly int FnWarpzoneCb, FnCameraCb;

        public WarpzoneQcRig()
        {
            ProgsBuilder b = new();
            GSelf = b.Int(0, "self", QcType.Entity);
            GOther = b.Int(0, "other", QcType.Entity);
            GTime = b.Float(0, "time");
            GVForward = b.Vector(0, 0, 0, "v_forward");
            GVRight = b.Vector(0, 0, 0, "v_right");
            GVUp = b.Vector(0, 0, 0, "v_up");
            GTraceEndPos = b.Vector(0, 0, 0, "trace_endpos");

            // Test-controlled globals that the real QuakeC camera_transform callbacks read and write.
            GTargetOrg = b.Vector(0, 0, 0, "test_target_org");
            GOutFwd = b.Vector(1, 0, 0, "test_out_fwd");
            GOutRight = b.Vector(0, -1, 0, "test_out_right");
            GOutUp = b.Vector(0, 0, 1, "test_out_up");
            GEnabled = b.Float(1, "test_enabled");
            GCallCount = b.Float(0, "test_calls");
            GLastArgOrg = b.Vector(0, 0, 0, "test_last_org");
            GLastArgAng = b.Vector(0, 0, 0, "test_last_ang");
            GLastInFwd = b.Vector(0, 0, 0, "test_last_in_fwd");
            int one = b.Float(1);
            int tmp = b.Float(0);

            b.Function("CSQC_UpdateView");
            b.Emit(QcOp.Done);

            // Real QuakeC WarpZone_camera_transform(vector org, vector ang):
            // Records received args & v_forward, increments call count.
            // When test_enabled == 0 (faded/unlinked), returns org unchanged and leaves v_forward/right/up alone.
            // When test_enabled != 0, writes v_forward = test_out_fwd, v_right = test_out_right, v_up = test_out_up,
            // trace_endpos = test_target_org, and returns test_target_org.
            int wzParmOrg = b.Vector(0, 0, 0);
            int wzParmAng = b.Vector(0, 0, 0);
            b.Function("WarpZone_camera_transform", wzParmOrg, 6, 3, 3);
            b.Emit(QcOp.AddF, GCallCount, one, tmp);
            b.Emit(QcOp.StoreF, tmp, GCallCount);
            b.Emit(QcOp.StoreV, wzParmOrg, GLastArgOrg);
            b.Emit(QcOp.StoreV, wzParmAng, GLastArgAng);
            b.Emit(QcOp.StoreV, GVForward, GLastInFwd);
            int skipBranch = b.Emit(QcOp.IfNot, GEnabled, 0);
            b.Emit(QcOp.StoreV, GOutFwd, GVForward);
            b.Emit(QcOp.StoreV, GOutRight, GVRight);
            b.Emit(QcOp.StoreV, GOutUp, GVUp);
            b.Emit(QcOp.StoreV, GTargetOrg, GTraceEndPos);
            b.Emit(QcOp.Return, GTargetOrg);
            b.PatchJump(skipBranch, b.NextStatement);
            b.Emit(QcOp.Return, wzParmOrg);
            b.Emit(QcOp.Done);

            // Real QuakeC WarpZone_Camera_camera_transform(vector org, vector ang) for fixed/moving monitors.
            int camParmOrg = b.Vector(0, 0, 0);
            int camParmAng = b.Vector(0, 0, 0);
            b.Function("WarpZone_Camera_camera_transform", camParmOrg, 6, 3, 3);
            b.Emit(QcOp.AddF, GCallCount, one, tmp);
            b.Emit(QcOp.StoreF, tmp, GCallCount);
            int camSkip = b.Emit(QcOp.IfNot, GEnabled, 0);
            b.Emit(QcOp.StoreV, GOutFwd, GVForward);
            b.Emit(QcOp.StoreV, GOutRight, GVRight);
            b.Emit(QcOp.StoreV, GOutUp, GVUp);
            b.Emit(QcOp.StoreV, GTargetOrg, GTraceEndPos);
            b.Emit(QcOp.Return, GTargetOrg);
            b.PatchJump(camSkip, b.NextStatement);
            b.Emit(QcOp.Return, camParmOrg);
            b.Emit(QcOp.Done);

            byte[] bytes = b.Build();
            ConfigInterpreter interp = new(Cvars, _ => null);
            Services = new LegacyQcHost(Cvars, Vfs);
            Console = new CsqcConsole(interp, Services);
            State.Time = 12.5;
            Host = new CsqcHost(bytes, bytes.Length, Crc16.Block(bytes), Services, Console, Presentation, State);
            FnWarpzoneCb = Host.Vm.FindFunction("WarpZone_camera_transform");
            FnCameraCb = Host.Vm.FindFunction("WarpZone_Camera_camera_transform");
        }

        public int SpawnBrushEdict(string model, int callbackFn, Vector3 origin = default, Vector3 angles = default)
        {
            int e = Host.Vm.AllocEdict();
            Host.Vm.FieldInt(e, Host.Fields.Model) = Host.Vm.EngineString(model);
            Host.Vm.FieldVector(e, Host.Fields.Origin) = new QcVector(origin.X, origin.Y, origin.Z);
            Host.Vm.FieldVector(e, Host.Fields.Angles) = new QcVector(angles.X, angles.Y, angles.Z);
            Host.Vm.FieldInt(e, Host.Fields.CameraTransform) = callbackFn;
            return e;
        }

        public void SetWarpExit(Vector3 outOrigin, Vector3 outAngles, bool enabled = true)
        {
            QMath.AngleVectors(outAngles, out Vector3 outFwd, out Vector3 outRight, out Vector3 outUp);
            // WarpZone_camera_transform maps IN basis to 180-deg-flipped OUT basis: (-outFwd, -outRight, +outUp).
            Host.Vm.GlobalVector(GTargetOrg) = new QcVector(outOrigin.X, outOrigin.Y, outOrigin.Z);
            Host.Vm.GlobalVector(GOutFwd) = new QcVector(-outFwd.X, -outFwd.Y, -outFwd.Z);
            Host.Vm.GlobalVector(GOutRight) = new QcVector(-outRight.X, -outRight.Y, -outRight.Z);
            Host.Vm.GlobalVector(GOutUp) = new QcVector(outUp.X, outUp.Y, outUp.Z);
            Host.Vm.GlobalFloat(GEnabled) = enabled ? 1f : 0f;
        }

        public void SetCameraView(Vector3 camOrigin, Vector3 camAngles, bool enabled = true)
        {
            QMath.AngleVectors(camAngles, out Vector3 fwd, out Vector3 right, out Vector3 up);
            Host.Vm.GlobalVector(GTargetOrg) = new QcVector(camOrigin.X, camOrigin.Y, camOrigin.Z);
            Host.Vm.GlobalVector(GOutFwd) = new QcVector(fwd.X, fwd.Y, fwd.Z);
            Host.Vm.GlobalVector(GOutRight) = new QcVector(right.X, right.Y, right.Z);
            Host.Vm.GlobalVector(GOutUp) = new QcVector(up.X, up.Y, up.Z);
            Host.Vm.GlobalFloat(GEnabled) = enabled ? 1f : 0f;
        }

        public int CallCount => (int)Host.Vm.GlobalFloat(GCallCount);

        public void Dispose() => Host.Dispose();
    }

    [Fact]
    public void CsqcHost_TryCameraTransform_FollowsDarkPlacesContractAndRestoresGlobals()
    {
        using WarpzoneQcRig rig = new();
        int edict = rig.SpawnBrushEdict("*1", rig.FnWarpzoneCb);
        rig.SetWarpExit(new Vector3(500, 0, 48), new Vector3(0, 180, 0));

        // Seed caller globals that must be preserved across TryCameraTransform.
        rig.Host.Vm.GlobalInt(rig.GSelf) = 7;
        rig.Host.Vm.GlobalInt(rig.GOther) = 3;
        rig.Host.Vm.GlobalVector(rig.GVForward) = new QcVector(9, 8, 7);
        rig.Host.Vm.GlobalVector(rig.GVRight) = new QcVector(6, 5, 4);
        rig.Host.Vm.GlobalVector(rig.GVUp) = new QcVector(3, 2, 1);
        rig.Host.Vm.GlobalVector(rig.GTraceEndPos) = new QcVector(11, 22, 33);

        Assert.True(rig.Host.TryCameraTransform(edict, new QcVector(10, 20, 30), new QcVector(0, 90, 0), out var res));
        Assert.Equal(1, rig.CallCount);
        Assert.Equal(new QcVector(10, 20, 30), rig.Host.Vm.GlobalVector(rig.GLastArgOrg));
        Assert.Equal(new QcVector(0, 90, 0), rig.Host.Vm.GlobalVector(rig.GLastArgAng));
        // v_forward passed into camera_transform must be AngleVectors((0,90,0)).forward = (0, 1, 0).
        Near(new Vector3(0, 1, 0), new Vector3(rig.Host.Vm.GlobalVector(rig.GLastInFwd).X, rig.Host.Vm.GlobalVector(rig.GLastInFwd).Y, rig.Host.Vm.GlobalVector(rig.GLastInFwd).Z));

        // Outputs reflect the transformed exit origin, basis, and trace_endpos.
        Assert.Equal(new QcVector(500, 0, 48), res.Origin);
        Assert.Equal(new QcVector(500, 0, 48), res.TraceEndPos);
        Near(new Vector3(1, 0, 0), new Vector3(res.Forward.X, res.Forward.Y, res.Forward.Z));
        Near(new Vector3(0, 0, 1), new Vector3(res.Up.X, res.Up.Y, res.Up.Z));

        // Caller globals must be restored untouched.
        Assert.Equal(7, rig.Host.Vm.GlobalInt(rig.GSelf));
        Assert.Equal(3, rig.Host.Vm.GlobalInt(rig.GOther));
        Assert.Equal(new QcVector(9, 8, 7), rig.Host.Vm.GlobalVector(rig.GVForward));
        Assert.Equal(new QcVector(6, 5, 4), rig.Host.Vm.GlobalVector(rig.GVRight));
        Assert.Equal(new QcVector(3, 2, 1), rig.Host.Vm.GlobalVector(rig.GVUp));
        Assert.Equal(new QcVector(11, 22, 33), rig.Host.Vm.GlobalVector(rig.GTraceEndPos));
    }

    [Fact]
    public void StaticWarpzonesFastPathSkipsQuakeCVmCalls()
    {
        BspData bsp = TwoPortalBsp("""
            { "classname" "trigger_warpzone" "model" "*1" "targetname" "wzA" "target" "wzB" }
            { "classname" "trigger_warpzone" "model" "*2" "targetname" "wzB" "target" "wzA" }
            { "classname" "func_door" "model" "*3" }
            """);
        LegacyWarpzones zones = LegacyWarpzones.From(bsp);
        Assert.False(zones.HasDynamicWindows);
        Assert.All(zones.Zones.Zones, z => Assert.True(z.Linked));

        using WarpzoneQcRig rig = new();
        int e1 = rig.SpawnBrushEdict("*1", rig.FnWarpzoneCb);
        int e2 = rig.SpawnBrushEdict("*2", rig.FnWarpzoneCb);
        LegacyWarpzones.SubmittedWindow[] submitted =
        [
            new(e1, 1, Vector3.Zero, Vector3.Zero, rig.FnWarpzoneCb),
            new(e2, 2, Vector3.Zero, Vector3.Zero, rig.FnWarpzoneCb),
        ];

        // Frame 1 binds the static entities without invoking camera_transform; subsequent frames short-circuit NeedsSync.
        Assert.True(zones.NeedsSync(rig.Host, submitted));
        Assert.False(zones.SyncFromCsqc(rig.Host, submitted));
        Assert.Equal(0, zones.CameraTransformCalls);
        Assert.Equal(0, rig.CallCount);
        Assert.False(zones.NeedsSync(rig.Host, submitted));
        Assert.False(zones.SyncFromCsqc(rig.Host, submitted));
        Assert.Equal(0, zones.CameraTransformCalls);
        Assert.Equal(0, rig.CallCount);
    }

    [Fact]
    public void MovingWarpzoneUpdatesTransformAcrossTranslationAndRotationViaQuakeC()
    {
        BspData bsp = TwoPortalBsp("""
            { "classname" "trigger_warpzone" "model" "*1" "targetname" "wzA" "target" "wzB" "spawnflags" "1" }
            { "classname" "trigger_warpzone" "model" "*2" "targetname" "wzB" "target" "wzA" "spawnflags" "1" }
            { "classname" "func_door" "model" "*3" }
            """);
        LegacyWarpzones zones = LegacyWarpzones.From(bsp);
        Assert.True(zones.HasDynamicWindows);
        Assert.Equal(new[] { 1, 2 }, zones.DynamicWindowModels.Order());
        Warpzone wzA = zones.Zones.Zones.Single(z => z.Trigger!.Model == "*1");
        Assert.False(wzA.Linked);

        using WarpzoneQcRig rig = new();
        int e1 = rig.SpawnBrushEdict("*1", rig.FnWarpzoneCb);

        // Frame 1: initial pose at (0,0,0) facing +X -> links to (500, 0, 48) facing -X.
        rig.SetWarpExit(new Vector3(500, 0, 48), new Vector3(0, 180, 0));
        LegacyWarpzones.SubmittedWindow[] frame1 = [new(e1, 1, Vector3.Zero, Vector3.Zero, rig.FnWarpzoneCb)];
        Assert.True(zones.SyncFromCsqc(rig.Host, frame1));
        Assert.True(wzA.Linked);
        Assert.Equal(1, zones.CameraTransformCalls);
        Near(new Vector3(0, 0, 0), wzA.Transform.InOrigin);
        Near(new Vector3(1, 0, 0), wzA.Transform.InForward);
        Near(new Vector3(500, 0, 48), wzA.Transform.OutOrigin);
        Near(new Vector3(-1, 0, 0), wzA.Transform.OutForward);
        // Eye 10u in front of A (+10, 0, 0) maps to 10u behind B (510, 0, 48), looking straight out of B (-X).
        Near(new Vector3(510, 0, 48), wzA.Transform.TransformOrigin(new Vector3(10, 0, 0)));
        Near(new Vector3(-1, 0, 0), wzA.Transform.Rotate(new Vector3(-1, 0, 0)));

        // Frame 2: brush *1 translates to (20, 40, 0) and rotates +90 deg yaw (now facing +Y), targeting (200, 600, 96) facing -Y.
        Vector3 movedOrg = new(20, 40, 0), movedAng = new(0, 90, 0);
        rig.SetWarpExit(new Vector3(200, 600, 96), new Vector3(0, -90, 0));
        LegacyWarpzones.SubmittedWindow[] frame2 = [new(e1, 1, movedOrg, movedAng, rig.FnWarpzoneCb)];
        Assert.True(zones.SyncFromCsqc(rig.Host, frame2));
        Assert.True(wzA.Linked);
        Assert.Equal(movedOrg, wzA.Trigger!.Origin);
        Assert.Equal(movedAng, wzA.Trigger!.Angles);
        Near(movedOrg, wzA.Transform.InOrigin);
        Near(new Vector3(0, 1, 0), wzA.Transform.InForward);
        Near(new Vector3(200, 600, 96), wzA.Transform.OutOrigin);
        Near(new Vector3(0, -1, 0), wzA.Transform.OutForward);
        // Entering rotated A along -Y emerges from exit along -Y (+OutForward).
        Near(new Vector3(0, -1, 0), wzA.Transform.Rotate(new Vector3(0, -1, 0)));
        // Eye 16u in front of rotated A (20, 56, 0) maps to 16u behind exit (200, 616, 96).
        Near(new Vector3(200, 616, 96), wzA.Transform.TransformOrigin(new Vector3(20, 56, 0)));
    }

    [Fact]
    public void ReconnectableWarpzoneSwitchesPartnerRespectsVisibilityAndUnlinksWhenFadedOrRemoved()
    {
        BspData bsp = TwoPortalBsp("""
            { "classname" "trigger_warpzone" "model" "*1" "targetname" "wzA" "target" "wzB" }
            { "classname" "trigger_warpzone" "model" "*2" "targetname" "wzB" "target" "wzA" }
            { "classname" "trigger_warpzone_reconnect" "targetname" "switch" }
            """);
        LegacyWarpzones zones = LegacyWarpzones.From(bsp);
        Assert.True(zones.HasDynamicWindows);
        Assert.Equal(new[] { 1, 2 }, zones.DynamicWindowModels.Order());
        Warpzone wzA = zones.Zones.Zones.Single(z => z.Trigger!.Model == "*1");

        using WarpzoneQcRig rig = new();
        int e1 = rig.SpawnBrushEdict("*1", rig.FnWarpzoneCb);
        LegacyWarpzones.SubmittedWindow[] frame = [new(e1, 1, Vector3.Zero, Vector3.Zero, rig.FnWarpzoneCb)];

        // Reconnect 1: point wzA to Room C at (200, 600, 96) facing -Y.
        rig.SetWarpExit(new Vector3(200, 600, 96), new Vector3(0, -90, 0));
        Assert.True(zones.SyncFromCsqc(rig.Host, frame, isVisible: _ => true));
        Assert.True(wzA.Linked);
        Near(new Vector3(200, 600, 96), wzA.Transform.OutOrigin);
        Near(new Vector3(0, -1, 0), wzA.Transform.OutForward);
        long callsAfterReconnect1 = zones.CameraTransformCalls;

        // Occluded frame: visibility gate skips camera_transform while wzA is off-screen/out of PVS.
        Assert.False(zones.SyncFromCsqc(rig.Host, frame, isVisible: _ => false));
        Assert.Equal(callsAfterReconnect1, zones.CameraTransformCalls);

        // Reconnect 2: re-target wzA to Room D at (900, 200, 16) facing +X with 25-deg roll.
        rig.SetWarpExit(new Vector3(900, 200, 16), new Vector3(0, 0, 25));
        Assert.True(zones.SyncFromCsqc(rig.Host, frame, isVisible: _ => true));
        Near(new Vector3(900, 200, 16), wzA.Transform.OutOrigin);
        Near(new Vector3(1, 0, 0), wzA.Transform.OutForward);
        QMath.AngleVectors(new Vector3(0, 0, 25), out _, out _, out Vector3 expectedRollUp);
        Near(expectedRollUp, wzA.Transform.OutUp);

        // Faded / disabled in QuakeC (camera_transform returns org unchanged): unlinks cleanly to placeholder.
        rig.SetWarpExit(default, default, enabled: false);
        Assert.True(zones.SyncFromCsqc(rig.Host, frame, isVisible: _ => true));
        Assert.False(wzA.Linked);

        // Re-enabled, then CSQC stops submitting the entity: unlinks cleanly rather than freezing stale exit view.
        rig.SetWarpExit(new Vector3(500, 0, 48), new Vector3(0, 180, 0), enabled: true);
        Assert.True(zones.SyncFromCsqc(rig.Host, frame, isVisible: _ => true));
        Assert.True(wzA.Linked);
        Assert.True(zones.SyncFromCsqc(rig.Host, ReadOnlySpan<LegacyWarpzones.SubmittedWindow>.Empty));
        Assert.False(wzA.Linked);
    }

    [Fact]
    public void DynamicFixedCameraUpdatesAndDisablesViaQuakeCCameraTransform()
    {
        BspData bsp = Map("""
            { "classname" "func_camera" "model" "*1" "spawnflags" "1" }
            { "classname" "func_door" "model" "*2" }
            """, models: 3);
        LegacyWarpzones zones = LegacyWarpzones.From(bsp);
        Assert.Equal(new[] { 1 }, zones.WindowModels);
        Assert.Equal(new[] { 1 }, zones.CameraModels);
        Assert.Equal(new[] { 1 }, zones.DynamicWindowModels);
        Assert.Null(zones.GetCameraPose(1));

        using WarpzoneQcRig rig = new();
        int e1 = rig.SpawnBrushEdict("*1", rig.FnCameraCb);
        LegacyWarpzones.SubmittedWindow[] frame = [new(e1, 1, Vector3.Zero, Vector3.Zero, rig.FnCameraCb)];

        rig.SetCameraView(new Vector3(120, -40, 88), new Vector3(15, 90, 0));
        Assert.True(zones.SyncFromCsqc(rig.Host, frame));
        WarpzoneCamera.Pose? pose1 = zones.GetCameraPose(1);
        Assert.NotNull(pose1);
        Near(new Vector3(120, -40, 88), pose1.Origin);
        QMath.AngleVectors(new Vector3(15, 90, 0), out Vector3 wantFwd1, out _, out Vector3 wantUp1);
        QMath.AngleVectors(pose1.Angles, out Vector3 gotFwd1, out _, out Vector3 gotUp1);
        Near(wantFwd1, gotFwd1);
        Near(wantUp1, gotUp1);

        // Camera pans/moves to a new vantage point.
        rig.SetCameraView(new Vector3(-300, 500, 128), new Vector3(-20, 210, 0));
        Assert.True(zones.SyncFromCsqc(rig.Host, frame));
        WarpzoneCamera.Pose? pose2 = zones.GetCameraPose(1);
        Assert.NotNull(pose2);
        Near(new Vector3(-300, 500, 128), pose2.Origin);
        QMath.AngleVectors(new Vector3(-20, 210, 0), out Vector3 wantFwd2, out _, out Vector3 wantUp2);
        QMath.AngleVectors(pose2.Angles, out Vector3 gotFwd2, out _, out Vector3 gotUp2);
        Near(wantFwd2, gotFwd2);
        Near(wantUp2, gotUp2);

        // Disabled camera returns input origin unchanged -> reverts cleanly to null/placeholder.
        rig.SetCameraView(default, default, enabled: false);
        Assert.True(zones.SyncFromCsqc(rig.Host, frame));
        Assert.Null(zones.GetCameraPose(1));
    }
}
