using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Bsp;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

[Collection("GlobalState")]
public sealed class WarpzoneRemoteViewsTests
{
    private const string Camera = """
        { "classname" "func_camera" "model" "*1" "target" "camera_target" }
        """;
    private const string Target = """
        { "classname" "target_position" "targetname" "camera_target" "origin" "1280 -384 404" "angle" "-44.451908" }
        """;
    private static readonly WarpzoneCamera.Pose CourtfunPose = new(new(1280, -384, 404), new(0, -44.451908f, 0));
    private static readonly MapEntityFilter.GametypeContext Deathmatch = new("dm", false, false);

    [Fact]
    public void UsesEmbeddedPassiveTargetWhenServerReplacesEntities()
    {
        var bsp = new BspData
        {
            Models = new BspModel[2],
            Entities = EntityLumpParser.Parse(Camera + Target.Replace("-44.451908", "90")),
            EmbeddedEntities = EntityLumpParser.Parse(Camera + Target),
        };

        Assert.Equal(CourtfunPose, BspWarpzoneViews.StaticCameras(bsp, Deathmatch)[1]);
    }

    [Theory]
    [InlineData("ambiguous")]
    [InlineData("moving")]
    [InlineData("mover target")]
    [InlineData("filtered target")]
    public void ServerSelectedTargetsHaveNoStaticPose(string scenario)
    {
        string camera = scenario == "moving" ? Camera.Replace("\"target\" ", "\"spawnflags\" \"1\" \"target\" ") : Camera;
        string target = scenario switch
        {
            "ambiguous" => Target + Target,
            "mover target" => Target.Replace("target_position", "func_train"),
            "filtered target" => Target.Replace("\"origin\"", "\"gametypefilter\" \"+ctf\" \"origin\""),
            _ => Target,
        };
        var bsp = new BspData { Models = new BspModel[2], Entities = EntityLumpParser.Parse(camera + target) };
        Assert.Empty(BspWarpzoneViews.StaticCameras(bsp, Deathmatch));
    }

    [Fact]
    public void StaticZonesLinkAnAsymmetricPairWithoutInstallingGameplayEdicts()
    {
        const string entities = """
            { "classname" "trigger_warpzone" "model" "*1" "targetname" "destination" "killtarget" "left" }
            { "classname" "trigger_warpzone" "model" "*2" "target" "destination" "killtarget" "right" }
            { "classname" "target_position" "targetname" "left" "origin" "1 2 3" }
            { "classname" "target_position" "targetname" "right" "origin" "4 5 6" "angle" "90" }
            """;
        var bsp = new BspData { Models = new BspModel[3], Entities = EntityLumpParser.Parse(entities) };
        var zones = BspWarpzoneViews.StaticZones(bsp, Deathmatch, new SurfaceService(new ModelService()));
        Assert.Equal(2, zones.Zones.Count);
        Assert.All(zones.Zones, zone =>
        {
            Assert.True(zone.Linked);
            Assert.Null(zone.Trigger!.Touch);
        });
        Assert.Equal(new Vector3(4, 5, 6), zones.Zones[0].OutOrigin);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("trigger_warpzone_reconnect", false)]
    [InlineData("target_warpzone_reconnect", false)]
    public void RemotePredictionRequiresMatchingStaticGeometry(string extraClass, bool predictable)
    {
        BspData Map(string entrance) => new()
        {
            Models = new BspModel[3],
            Entities = EntityLumpParser.Parse($$"""
                { "classname" "trigger_warpzone" "model" "*1" "targetname" "destination" "killtarget" "left"
                  "mins" "-8 -32 -32" "maxs" "{{entrance}}" }
                { "classname" "trigger_warpzone" "model" "*2" "target" "destination" "killtarget" "right" }
                { "classname" "target_position" "targetname" "left" "origin" "1 2 3" }
                { "classname" "target_position" "targetname" "right" "origin" "4 5 6" "angle" "90" }
                { "classname" "{{extraClass}}" }
                """),
        };
        var surfaces = new SurfaceService(new ModelService());
        BspData original = Map("8 32 32");
        BspData changed = Map("10 32 32");
        var client = BspWarpzoneViews.StaticZones(original, Deathmatch, surfaces);
        var server = BspWarpzoneViews.StaticZones(original, Deathmatch, surfaces);
        var different = BspWarpzoneViews.StaticZones(changed, Deathmatch, surfaces);
        string key = BspWarpzoneViews.PredictionKey(original, server);

        Assert.False(BspWarpzoneViews.EnablePrediction(original, client, ""));
        Assert.False(BspWarpzoneViews.EnablePrediction(changed, different, key));
        Assert.Equal(Solid.Not, different.Zones[0].Trigger!.Solid);
        Assert.Equal(predictable, BspWarpzoneViews.EnablePrediction(original, client, key));
        Assert.Equal(predictable ? Solid.Trigger : Solid.Not, client.Zones[0].Trigger!.Solid);
        Assert.Null(client.Zones[0].Trigger!.Touch);
        Assert.Equal(predictable, BspWarpzoneViews.EnablePrediction(original, client, key));
        Assert.Equal(2, client.Zones.Count);
        if (predictable)
        {
            server.Zones[0].Moving = true;
            Assert.Empty(BspWarpzoneViews.PredictionKey(original, server));
        }
    }

    [Fact]
    public void ReplayingACrossingSequenceDoesNotPublishAnotherCameraPulse()
    {
        var services = Api.Services;
        int budget = TriggerTouch.PredictedWarpBudget;
        uint sequence = TriggerTouch.PredictionSeq;
        uint lastSequence = TriggerTouch.LastPredictedWarpSeq;
        var lastTransform = TriggerTouch.LastPredictedWarpTransform;
        try
        {
            Api.Services = new EngineServices(new CollisionWorld());
            var manager = new WarpzoneManager();
            Vector3 exit = new(100, 0, 0);
            var entrance = manager.Spawn(Vector3.Zero, Vector3.Zero, "left", "right", new(-8), new(8));
            manager.Spawn(exit, new(0, 180, 0), "right", "left", new(-8), new(8));
            manager.Link();
            var mover = new Entity { Origin = new(-1, 0, 0) };
            TriggerTouch.LastPredictedWarpSeq = 0;
            TriggerTouch.PredictionSeq = 1;
            TriggerTouch.PredictedWarpBudget = 1;
            TriggerTouch.PredictWarpzones(mover, manager);
            Assert.True(Vector3.Distance(entrance.Transform.TransformOrigin(new(-1, 0, 0)), mover.Origin) < 0.001f);

            // Replay the same command from the other side. It can update the replayed position,
            // but the already-consumed sequence must not replace the camera's crossing pulse.
            mover.Origin = exit + Vector3.UnitX;
            TriggerTouch.PredictedWarpBudget = 1;
            TriggerTouch.PredictWarpzones(mover, manager);
            Assert.True(Vector3.Distance(Vector3.UnitX, mover.Origin) < 0.001f);
            Assert.Equal(1u, TriggerTouch.LastPredictedWarpSeq);
            Assert.Equal(Vector3.Zero, TriggerTouch.LastPredictedWarpTransform.InOrigin);
        }
        finally
        {
            Api.Services = services;
            TriggerTouch.PredictedWarpBudget = budget;
            TriggerTouch.PredictionSeq = sequence;
            TriggerTouch.LastPredictedWarpSeq = lastSequence;
            TriggerTouch.LastPredictedWarpTransform = lastTransform;
        }
    }

    [Fact]
    public void CameraPacketDecodesAnOverrideAndAnExplicitlyHiddenMonitor()
    {
        var receiver = new WarpzoneCameraWire.Receiver();
        Assert.True(Receive(receiver, [new(7, CourtfunPose), new(19, null)]));
        Assert.Equal(CourtfunPose, receiver.Poses[7]);
        Assert.Null(receiver.Poses[19]);
    }

    [Fact]
    public void CameraChunksApplyFortyNineEntriesAtomicallyAndSupportAnExplicitClear()
    {
        var receiver = new WarpzoneCameraWire.Receiver();
        Assert.True(Receive(receiver, [new(77, CourtfunPose)]));

        var entries = Enumerable.Range(1, 49)
            .Select(model => new WarpzoneCameraWire.Entry(model, CourtfunPose)).ToArray();
        Assert.True(Receive(receiver, entries, 0));
        Assert.Single(receiver.Poses);
        Assert.True(receiver.Poses.ContainsKey(77));

        Assert.True(Receive(receiver, entries, WarpzoneCameraWire.EntriesPerChunk));
        Assert.Equal(49, receiver.Poses.Count);
        Assert.Equal(CourtfunPose, receiver.Poses[49]);

        Assert.True(Receive(receiver, []));
        Assert.Empty(receiver.Poses);
    }

    [Fact]
    public void InvalidChunksDoNotReplaceAnAppliedOverlay()
    {
        var receiver = new WarpzoneCameraWire.Receiver();
        Assert.True(Receive(receiver, [new(7, CourtfunPose)]));
        Assert.False(Receive(receiver, [new(7, CourtfunPose), new(7, null)]));
        Assert.False(Receive(receiver, [new(19, new WarpzoneCamera.Pose(Vector3.One, new(float.NaN, 0, 0)))]));
        Assert.False(Receive(receiver, [new(0, null)]));
        var entries = Enumerable.Range(1, 49)
            .Select(model => new WarpzoneCameraWire.Entry(model, CourtfunPose)).ToArray();
        Assert.False(Receive(receiver, entries, WarpzoneCameraWire.EntriesPerChunk));
        Assert.True(Receive(receiver, entries));
        entries[^1] = new(48, CourtfunPose);
        Assert.False(Receive(receiver, entries, WarpzoneCameraWire.EntriesPerChunk));
        Assert.Equal(CourtfunPose, receiver.Poses[7]);
        Assert.Single(receiver.Poses);
    }

    [Fact]
    public void RejectsTruncationOverflowAndTrailingData()
    {
        var receiver = new WarpzoneCameraWire.Receiver();
        var writer = new BitWriter();
        WarpzoneCameraWire.WriteChunk(writer, [new(7, CourtfunPose)], 0);
        for (int i = 0; i < writer.WrittenSpan.Length; ++i)
        {
            var reader = new BitReader(writer.WrittenSpan[..i]);
            Assert.False(receiver.Receive(ref reader));
        }

        writer.WriteByte(0);
        var trailing = new BitReader(writer.WrittenSpan);
        Assert.False(receiver.Receive(ref trailing));

        var overflow = new BitReader(new byte[] { 3, WarpzoneCameraWire.EntriesPerChunk + 1 });
        Assert.False(receiver.Receive(ref overflow));
    }

    private static bool Receive(WarpzoneCameraWire.Receiver receiver, WarpzoneCameraWire.Entry[] entries, int start = 0)
    {
        var writer = new BitWriter();
        WarpzoneCameraWire.WriteChunk(writer, entries, start);
        var reader = new BitReader(writer.WrittenSpan);
        return receiver.Receive(ref reader);
    }
}
