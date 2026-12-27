using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using VortexArena.Common;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Vfs;
using VortexArena.Legacy.Csqc;
using VortexArena.Legacy.Server;
using VortexArena.Net;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests;

[Collection("GlobalState")]
public sealed class FuncAndMapModelFixesTests
{
    private const string WheelObjText = """
        # 80x80x16 flat cogwheel (X: -40..40, Y: -40..40, Z: -8..8)
        v -40 -40 -8
        v  40 -40 -8
        v  40  40 -8
        v -40  40 -8
        v -40 -40  8
        v  40 -40  8
        v  40  40  8
        v -40  40  8
        usemtl textures/industrial/wheel
        f 1 2 3 4
        f 5 8 7 6
        f 1 5 6 2
        f 2 6 7 3
        f 3 7 8 4
        f 4 8 5 1
        """;

    private const string AsymmetricObjText = """
        # Asymmetric box: X: -20..20, Y: -20..20, Z: -10..30
        v -20 -20 -10
        v  20 -20 -10
        v  20  20 -10
        v -20  20 -10
        v -20 -20  30
        v  20 -20  30
        v  20  20  30
        v -20  20  30
        usemtl textures/props/box
        f 1 2 3 4
        f 5 8 7 6
        f 1 5 6 2
        f 2 6 7 3
        f 3 7 8 4
        f 4 8 5 1
        """;

    private static void AssertNear(Vector3 expected, Vector3 actual, float tol = 1e-3f)
        => Assert.True(Vector3.Distance(expected, actual) < tol, $"Expected {expected}, got {actual}");

    [Fact]
    public void ObjMiscGamemodel_PitchConsistency_MatchesMapperPitchStandaloneAndAttached()
    {
        var mapperAngles = new Vector3(-25f, 45f, 10f);

        var parentDict = new EntityDict("func_rotating", new Vector3(100, 0, 0));
        parentDict.Fields["targetname"] = "gear_axle";

        var propDict = new EntityDict("misc_gamemodel", new Vector3(100, 0, 0), mapperAngles);
        propDict.Fields["targetname"] = "gear_obj";
        propDict.Fields["model"] = "models/industrial/cogwheel1.obj";

        var followDict = new EntityDict("misc_follow");
        followDict.Fields["killtarget"] = "gear_axle";
        followDict.Fields["target"] = "gear_obj";
        followDict.Fields["spawnflags"] = Follow.Attach.ToString();

        var world = new GameWorld(new CollisionWorld(), new[] { parentDict, propDict, followDict });
        world.Boot("dm");

        Entity parent = Api.Entities.FindByClass("func_rotating").Single();
        Entity prop = Api.Entities.FindByClass("misc_gamemodel").Single();

        // Spawnfunc flips pitch (-25 -> +25) matching Xonotic models.qc.
        Assert.Equal(-mapperAngles.X, prop.Angles.X, 3);
        Assert.True(EntityRenderAxes.ReversesPitch(prop.Model));

        // Standalone rendered axes must reconstruct the mapper's exact pitch/yaw/roll.
        EntityRenderAxes.Axes(mapperAngles, reversePitch: false, out Vector3 mF, out Vector3 mL, out Vector3 mU);
        EntityRenderAxes.Axes(prop.Angles, EntityRenderAxes.ReversesPitch(prop.Model), out Vector3 rF, out Vector3 rL, out Vector3 rU);
        AssertNear(mF, rF);
        AssertNear(mL, rL);
        AssertNear(mU, rU);

        // Attached at rest: RenderPose -> EntityRenderAxes must still reconstruct the mapper's exact basis.
        var (orig0, ang0) = Follow.RenderPose(prop);
        AssertNear(new Vector3(100, 0, 0), orig0);
        EntityRenderAxes.Axes(ang0, EntityRenderAxes.ReversesPitch(prop.Model), out Vector3 aF, out Vector3 aL, out Vector3 aU);
        AssertNear(mF, aF);
        AssertNear(mL, aL);
        AssertNear(mU, aU);

        // Rotate parent +90° in yaw (X -> +Y, Y -> -X, Z -> Z): prop basis must rotate by +90° about Z.
        parent.Angles = new Vector3(0f, 90f, 0f);
        var (_, ang90) = Follow.RenderPose(prop);
        EntityRenderAxes.Axes(ang90, EntityRenderAxes.ReversesPitch(prop.Model), out Vector3 rotF, out Vector3 rotL, out Vector3 rotU);
        static Vector3 RotZ90(Vector3 v) => new(-v.Y, v.X, v.Z);
        AssertNear(RotZ90(mF), rotF);
        AssertNear(RotZ90(mL), rotL);
        AssertNear(RotZ90(mU), rotU);
    }

    [Fact]
    public void NonSolidExternalObjModel_PopulatesScaledBounds_FixesFloorDropAndPreservesTriggerHulls()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"va_obj_bounds_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempDir, "models", "props"));
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "models", "props", "box.obj"), AsymmetricObjText, Encoding.UTF8);
            using var vfs = new VirtualFileSystem();
            vfs.Mount(tempDir);

            var cw = new CollisionWorld();
            cw.AddBrush(Brush.FromBox(new Vector3(-512, -512, -32), new Vector3(512, 512, 0), SuperContents.Solid)); // floor at z=0
            cw.BuildBroadphase();

            var services = new EngineServices(cw);
            services.EntityTable.MeshModels = new ModelCollisionCache(vfs);
            GameInit.Boot(services);

            // Verify ModelCollisionCache loads .obj directly.
            CollisionMesh? mesh = services.EntityTable.MeshModels.Get("models/props/box.obj");
            Assert.NotNull(mesh);
            AssertNear(new Vector3(-20, -20, -10), mesh!.Mins);
            AssertNear(new Vector3(20, 20, 30), mesh.Maxs);

            // 1) ALIGN_BOTTOM (spawnflags 2) with scale=2 -> mins.z = -20, so bottom rests flush at z=0 => origin.z == 20.
            Entity propBottom = Api.Entities.Spawn();
            propBottom.Model = "models/props/box.obj";
            propBottom.ScaleFactor = 2f;
            propBottom.SpawnFlags = 2; // ALIGN_BOTTOM
            propBottom.Origin = new Vector3(0, 0, 200);
            MapModels.GameModelSetup(propBottom);

            Assert.Equal(Solid.Not, propBottom.Solid);
            AssertNear(new Vector3(-40, -40, -20), propBottom.Mins);
            AssertNear(new Vector3(40, 40, 60), propBottom.Maxs);
            // Trace stops DIST_EPSILON (1/32 = 0.03125) above the floor at z=0.
            Assert.InRange(propBottom.Origin.Z, 19.99f, 20.1f);

            // 2) ALIGN_ORIGIN | ALIGN_BOTTOM (spawnflags 3) with scale=1.5 -> mins.z = -15 => origin.z ~= 15 + 1/32.
            Entity propOriginBottom = Api.Entities.Spawn();
            propOriginBottom.Model = "models/props/box.obj";
            propOriginBottom.ScaleFactor = 1.5f;
            propOriginBottom.SpawnFlags = 3; // ALIGN_ORIGIN | ALIGN_BOTTOM
            propOriginBottom.Origin = new Vector3(128, 0, 200);
            MapModels.GameModelSetup(propOriginBottom);

            Assert.Equal(Solid.Not, propOriginBottom.Solid);
            AssertNear(new Vector3(-30, -30, -15), propOriginBottom.Mins);
            Assert.InRange(propOriginBottom.Origin.Z, 14.99f, 15.1f);

            // 3) Solid.Trigger and Solid.Corpse explicit hulls must NOT be clobbered by SetModel.
            Entity trig = Api.Entities.Spawn();
            trig.Solid = Solid.Trigger;
            Api.Entities.SetSize(trig, new Vector3(-8, -8, -8), new Vector3(8, 8, 8));
            Api.Entities.SetModel(trig, "models/props/box.obj");
            AssertNear(new Vector3(-8, -8, -8), trig.Mins);
            AssertNear(new Vector3(8, 8, 8), trig.Maxs);

            Entity corpse = Api.Entities.Spawn();
            corpse.Solid = Solid.Corpse;
            Api.Entities.SetSize(corpse, new Vector3(-4, -4, -4), new Vector3(4, 4, 4));
            Api.Entities.SetModel(corpse, "models/props/box.obj");
            AssertNear(new Vector3(-4, -4, -4), corpse.Mins);
            AssertNear(new Vector3(4, 4, 4), corpse.Maxs);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NestedFollowAttachChain_ThreeLevelsMovesAndRotatesRigidly_AndGuardsCycles(bool childFollowFirst)
    {
        var gp = new EntityDict("func_rotating", new Vector3(100, 0, 0));
        gp.Fields["targetname"] = "gp";

        var mid = new EntityDict("misc_gamemodel", new Vector3(150, 0, 0));
        mid.Fields["targetname"] = "mid";
        mid.Fields["model"] = "models/test/mid.obj";

        var leaf = new EntityDict("misc_gamemodel", new Vector3(150, 30, 0));
        leaf.Fields["targetname"] = "leaf";
        leaf.Fields["model"] = "models/test/leaf.obj";

        var f1 = new EntityDict("misc_follow");
        f1.Fields["killtarget"] = "gp";
        f1.Fields["target"] = "mid";
        f1.Fields["spawnflags"] = Follow.Attach.ToString();

        var f2 = new EntityDict("misc_follow");
        f2.Fields["killtarget"] = "mid";
        f2.Fields["target"] = "leaf";
        f2.Fields["spawnflags"] = Follow.Attach.ToString();

        var dicts = childFollowFirst
            ? new[] { gp, mid, leaf, f2, f1 }
            : new[] { gp, mid, leaf, f1, f2 };

        var world = new GameWorld(new CollisionWorld(), dicts);
        world.Boot("dm");

        Entity gpEnt = MapMover.FindByTargetName("gp").Single();
        Entity midEnt = MapMover.FindByTargetName("mid").Single();
        Entity leafEnt = MapMover.FindByTargetName("leaf").Single();

        // At rest: leaf stays at (150, 30, 0).
        var (leafOrg0, _) = Follow.RenderPose(leafEnt);
        AssertNear(new Vector3(150, 30, 0), leafOrg0);

        // Rotate grandparent +90° yaw about (100, 0, 0):
        // mid offset (+50, 0, 0) -> (0, +50, 0) => (100, 50, 0)
        // leaf offset (+50, +30, 0) -> (-30, +50, 0) => (70, 50, 0)
        gpEnt.Angles = new Vector3(0, 90, 0);
        var (midOrg90, _) = Follow.RenderPose(midEnt);
        var (leafOrg90, leafAng90) = Follow.RenderPose(leafEnt);
        AssertNear(new Vector3(100, 50, 0), midOrg90);
        AssertNear(new Vector3(70, 50, 0), leafOrg90);
        Assert.Equal(90f, leafAng90.Y, 2);

        // Cycle guard: mutual cycle A <-> B and self-cycle C -> C must terminate cleanly without stack overflow.
        midEnt.Aiment = leafEnt;
        var (cycleOrg, _) = Follow.RenderPose(leafEnt);
        Assert.True(float.IsFinite(cycleOrg.LengthSquared()));

        Entity selfLoop = Api.Entities.Spawn();
        selfLoop.Origin = new Vector3(1, 2, 3);
        selfLoop.Aiment = selfLoop;
        selfLoop.MapAttachment = new Entity.Attachment("", BoneMatrix.Identity);
        var (selfOrg, _) = Follow.RenderPose(selfLoop);
        AssertNear(new Vector3(1, 2, 3), selfOrg);
    }

    [Fact]
    public void MiscModelSingular_FlipsPitchRespectsClipmodelAndDoesNotDropToFloor()
    {
        var cw = new CollisionWorld();
        cw.AddBrush(Brush.FromBox(new Vector3(-512, -512, -32), new Vector3(512, 512, 0), SuperContents.Solid));
        cw.BuildBroadphase();

        var clipModel = new EntityDict("misc_model", new Vector3(0, 0, 200), new Vector3(-20, 90, 0));
        clipModel.Fields["targetname"] = "m_clip";
        clipModel.Fields["model"] = "models/props/pillar.obj";
        clipModel.Fields["modelscale"] = "1.5";
        clipModel.Fields["spawnflags"] = "2"; // Q3Map2 CLIPMODEL — must NOT trigger ALIGN_BOTTOM floor drop!

        var nonSolidModel = new EntityDict("misc_model", new Vector3(64, 0, 200), new Vector3(15, 0, 0));
        nonSolidModel.Fields["targetname"] = "m_nonsolid";
        nonSolidModel.Fields["model"] = "models/props/lamp.obj";

        var world = new GameWorld(cw, new[] { clipModel, nonSolidModel });
        world.Boot("dm");

        Entity eClip = MapMover.FindByTargetName("m_clip").Single();
        Assert.Equal("misc_model", eClip.ClassName);
        Assert.Equal(Solid.Bsp, eClip.Solid);
        Assert.Equal(20f, eClip.Angles.X, 3);
        Assert.Equal(1.5f, eClip.ScaleFactor, 3);
        Assert.Equal(200f, eClip.Origin.Z, 2); // must stay suspended, not dropped to z=0

        Entity eNonSolid = MapMover.FindByTargetName("m_nonsolid").Single();
        Assert.Equal("misc_model", eNonSolid.ClassName);
        Assert.Equal(Solid.Not, eNonSolid.Solid);
        Assert.Equal(-15f, eNonSolid.Angles.X, 3);
    }

    [Theory]
    [InlineData("func_bobbing")]
    [InlineData("func_pendulum")]
    [InlineData("func_train")]
    [InlineData("func_plat")]
    [InlineData("plat")]
    [InlineData("func_button")]
    [InlineData("button")]
    [InlineData("func_door")]
    [InlineData("door")]
    [InlineData("func_door_rotating")]
    [InlineData("door_rotating")]
    [InlineData("func_door_secret")]
    [InlineData("door_secret")]
    [InlineData("func_fourier")]
    [InlineData("func_vectormamamam")]
    [InlineData("func_conveyor")]
    [InlineData("misc_model")]
    public void BrushSnapshot_AllowsNonSolidMoversAndDecorations(string className)
    {
        var e = new Entity
        {
            ClassName = className,
            Model = "*3",
            Solid = Solid.Not,
            Origin = new Vector3(10, 20, 30),
        };
        bool ok = BrushSnapshot.TryCreate(500, e, out NetEntityState state);
        Assert.True(ok, $"Expected BrushSnapshot.TryCreate to draw non-solid {className}");
        Assert.Equal(NetEntityKind.BrushCollider, state.Kind);
        Assert.True((state.Flags & NetEntityFlags.NonSolidBrush) != 0);
        Assert.Equal("*3", state.Model);
    }

    [Fact]
    public void BreakableWreckModel_StaysInSnapshotWithMdlDeadAndRestoresLiveModel()
    {
        var withWreck = new EntityDict("func_breakable");
        withWreck.Fields["targetname"] = "brk_wreck";
        withWreck.Fields["model"] = "*4";
        withWreck.Fields["mdl_dead"] = "*9";
        withWreck.Fields["health"] = "50";

        var withoutWreck = new EntityDict("func_breakable");
        withoutWreck.Fields["targetname"] = "brk_plain";
        withoutWreck.Fields["model"] = "*5";
        withoutWreck.Fields["health"] = "50";

        var noneWreck = new EntityDict("misc_breakablemodel");
        noneWreck.Fields["targetname"] = "brk_none";
        noneWreck.Fields["model"] = "*6";
        noneWreck.Fields["mdl_dead"] = "none";
        noneWreck.Fields["health"] = "50";

        var world = new GameWorld(new CollisionWorld(), new[] { withWreck, withoutWreck, noneWreck });
        world.Boot("dm");

        Entity eWreck = MapMover.FindByTargetName("brk_wreck").Single();
        Entity ePlain = MapMover.FindByTargetName("brk_plain").Single();
        Entity eNone = MapMover.FindByTargetName("brk_none").Single();

        Assert.Equal("*9", eWreck.MdlDead);
        Assert.Equal("*4", eWreck.Model);

        // Break all three.
        Breakable.BreakableDestroy(eWreck, null, Vector3.Zero);
        Breakable.BreakableDestroy(ePlain, null, Vector3.Zero);
        Breakable.BreakableDestroy(eNone, null, Vector3.Zero);

        // With valid mdl_dead: non-solid, model swapped to *9, still drawn in BrushSnapshot.
        Assert.Equal(Solid.Not, eWreck.Solid);
        Assert.Equal("*9", eWreck.Model);
        Assert.True(BrushSnapshot.TryCreate(601, eWreck, out NetEntityState wreckSnap));
        Assert.Equal("*9", wreckSnap.Model);
        Assert.True((wreckSnap.Flags & NetEntityFlags.NonSolidBrush) != 0);

        // Without mdl_dead or with "none": dropped from BrushSnapshot.
        Assert.False(BrushSnapshot.TryCreate(602, ePlain, out _));
        Assert.False(BrushSnapshot.TryCreate(603, eNone, out _));

        // Reset restores live model and Solid.Bsp.
        Breakable.BreakableReset(eWreck);
        Assert.Equal(Solid.Bsp, eWreck.Solid);
        Assert.Equal("*4", eWreck.Model);
    }

    [Fact]
    public void WallDistanceFade_EvaluatesNormalInvertedAndVerticalOffset()
    {
        // Missing fade keys -> TryParse returns false.
        Assert.False(WallDistanceFade.TryParse(new Dictionary<string, string>(), out _));

        // Normal fade-out: alpha_max 0 defaults to 100%, alpha_min 20 -> [0.2 .. 1.0].
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["fade_start"] = "200",
            ["fade_end"] = "600",
            ["alpha_max"] = "0",
            ["alpha_min"] = "20",
            ["fade_vertical_offset"] = "50",
        };
        Assert.True(WallDistanceFade.TryParse(fields, out WallDistanceFade fadeOut));
        var wallCenter = new Vector3(0, 0, 0);
        // Effective wall target is (0, 0, 50) due to fade_vertical_offset.
        Assert.Equal(1.0f, fadeOut.Evaluate(new Vector3(100, 0, 50), wallCenter), 3);
        Assert.Equal(0.6f, fadeOut.Evaluate(new Vector3(400, 0, 50), wallCenter), 3);
        Assert.Equal(0.2f, fadeOut.Evaluate(new Vector3(700, 0, 50), wallCenter), 3);

        // Inverted fade-in: fade_start=600 > fade_end=200, alpha_max=80, alpha_min=0 -> invisible close, 0.8 far.
        var fadeIn = new WallDistanceFade(600f, 200f, 80f, 0f, 0f);
        Assert.Equal(0.0f, fadeIn.Evaluate(new Vector3(100, 0, 0), wallCenter), 3);
        Assert.Equal(0.4f, fadeIn.Evaluate(new Vector3(400, 0, 0), wallCenter), 3);
        Assert.Equal(0.8f, fadeIn.Evaluate(new Vector3(700, 0, 0), wallCenter), 3);
    }

    [Fact]
    public void LegacyObj_DefaultOrientationMatchesObjReaderAndLegacyModelComputesBounds()
    {
        byte[] wheelBytes = Encoding.UTF8.GetBytes(WheelObjText);

        // 1) SvqcHost.TryComputeObjBounds: unset mod_obj_orientation defaults to 0 (no Y/Z swap).
        var cvars = new CvarService();
        Assert.True(SvqcHost.TryComputeObjBounds(wheelBytes, cvars, out Vector3 loDefault, out Vector3 hiDefault));
        AssertNear(new Vector3(-40, -40, -8), loDefault);
        AssertNear(new Vector3(40, 40, 8), hiDefault);

        // Explicit mod_obj_orientation 1 swaps Y and Z.
        cvars.Set("mod_obj_orientation", "1");
        Assert.True(SvqcHost.TryComputeObjBounds(wheelBytes, cvars, out Vector3 loSwapped, out Vector3 hiSwapped));
        AssertNear(new Vector3(-40, -8, -40), loSwapped);
        AssertNear(new Vector3(40, 8, 40), hiSwapped);

        // 2) LegacyModelLoader.Load computes non-zero NormalMins/NormalMaxs/YawRadius/Radius for .obj.
        LegacyModel? lm = LegacyModelLoader.Load("models/industrial/cogwheel2.obj", wheelBytes, frameGroups: null);
        Assert.NotNull(lm);
        Assert.Equal(LegacyModelKind.Alias, lm!.Kind);
        Assert.Equal("obj", lm.Format);
        Assert.Equal(1, lm.NumPoses);
        AssertNear(new Vector3(-40, -40, -8), lm.NormalMins);
        AssertNear(new Vector3(40, 40, 8), lm.NormalMaxs);
        Assert.Equal(MathF.Sqrt(40f * 40f + 40f * 40f), lm.YawRadius, 2);
        Assert.Equal(MathF.Sqrt(40f * 40f + 40f * 40f + 8f * 8f), lm.Radius, 2);
    }
}
