using System.Collections.Generic;
using System.Numerics;
using VortexArena.Legacy;
using VortexArena.Legacy.Replay;
using VortexArena.Net.Camera;
using Xunit;

namespace VortexArena.Tests.Legacy;

/// <summary>
/// [T81] The camera override of a legacy recording, headless: the entity sampler over a real playback (the bundled
/// little-bot-orchestra.dem), the world query without a map, and the director host deciding when its pose replaces
/// the program's view. What the renderer does with the pose is GodotLegacyPresentation's (not testable here).
/// </summary>
public class LegacyCameraTests
{
    private static LegacyDemoRig PlayingRig(double seconds)
    {
        LegacyDemoRig rig = new(LegacyDemoRig.BundledDemo("little-bot-orchestra.dem"));
        rig.PlayTo(seconds, draw: true);
        return rig;
    }

    [Fact]
    public void Sampler_ListsTheRecordingsPlayersWithPoses()
    {
        using LegacyDemoRig rig = PlayingRig(20);
        LegacyEntitySampler sampler = new(() => rig.Session);
        Assert.False(sampler.IsTimeAddressable);
        List<CameraEntity> players = new();
        sampler.GetEntities(players);
        Assert.NotEmpty(players);
        Assert.All(players, p => Assert.Equal(CameraEntityKind.Player, p.Kind));
        foreach (CameraEntity player in players)
        {
            Assert.True(sampler.TrySample(player.Id, 0, out EntityPose pose));
            Assert.True(float.IsFinite(pose.Origin.X) && float.IsFinite(pose.Origin.Y) && float.IsFinite(pose.Origin.Z));
        }
        // The recorded player's eye angles are the recording's.
        int me = rig.Session.State.PlayerEntity;
        if (sampler.TrySample(me, 0, out EntityPose mine)) Assert.NotNull(mine.ViewAngles);
        Assert.False(sampler.TrySample(0, 0, out _));
        Assert.False(sampler.TrySample(99999, 0, out _));
        // No session: nothing, and no throw.
        LegacyEntitySampler empty = new(() => null);
        empty.GetEntities(players);
        Assert.Empty(players);
        Assert.False(empty.TrySample(1, 0, out _));
    }

    [Fact]
    public void WorldQuery_WithoutAMap_SeesNothing()
    {
        LegacyWorldQuery world = new(() => null);
        CameraTraceResult trace = world.TraceLine(Vector3.Zero, new Vector3(100, 0, 0));
        Assert.Equal(1f, trace.Fraction);
        Assert.Equal(new Vector3(100, 0, 0), trace.EndPos);
        Assert.Equal(0, world.PointContents(Vector3.Zero));
        Assert.False(world.HasPvs);
        Assert.Equal(-1, world.ClusterAt(Vector3.Zero));
        Assert.True(world.PointsPotentiallyVisible(Vector3.Zero, Vector3.One));
        Assert.True(world.ClustersVisible(-1, 3));
    }

    [Fact]
    public void Override_DrivesOnlyWhileADirectorIsNamed()
    {
        using LegacyDemoRig rig = PlayingRig(20);
        LegacyCameraOverride camera = new(() => rig.Session, new LegacyWorldQuery(() => rig.Session.Presentation.World));
        Assert.Contains(FreeFlyDirector.DirectorName, camera.Core.Names);
        Assert.Contains(FollowDirector.DirectorName, camera.Core.Names);
        ViewPose program = new(new Vector3(10, 20, 30), new Vector3(5, 90, 0));

        // Nothing named, or a name nobody registered: the program's view stays.
        Assert.Null(camera.Frame("", program, 20, 1f / 60, CameraInput.None));
        Assert.False(camera.Driving);
        Assert.Null(camera.Frame("no-such-director", program, 20, 1f / 60, CameraInput.None));
        Assert.False(camera.Driving);

        // Free fly takes over where the recording's eye is - a cut, not a swoop from nowhere.
        ViewPose? taken = camera.Frame("freefly", program, 20, 1f / 60, CameraInput.None);
        Assert.NotNull(taken);
        Assert.True(camera.Driving);
        Assert.True(Vector3.Distance(program.Origin, taken.Value.Origin) < 0.01f);
        // It flies: forward input moves it along its view.
        ViewPose? moved = null;
        for (int i = 0; i < 30; i++)
            moved = camera.Frame("freefly", program, 20, 1f / 60, new CameraInput(0, 0, 1, 0, 0, false, true));
        Assert.True(Vector3.Distance(program.Origin, moved!.Value.Origin) > 1f);

        // Follow watches the recorded player by default (set on the first frame that had one).
        ViewPose? follow = null;
        for (int i = 0; i < 60; i++)
            follow = camera.Frame("follow", program, 20 + i / 60.0, 1f / 60, CameraInput.None);
        Assert.Equal(rig.Session.State.PlayerEntity, camera.Core.FollowedId);
        Assert.NotNull(follow);
        if (camera.Sampler.TrySample(camera.Core.FollowedId, 0, out EntityPose target))
            Assert.True(Vector3.Distance(target.Origin, follow!.Value.Origin) < 500f, $"the chase camera stays near its target ({target.Origin} vs {follow!.Value.Origin})");

        // A seek: the director is told (it cuts rather than glides) and keeps driving.
        camera.TimelineDiscontinuity();
        Assert.NotNull(camera.Frame("follow", program, 40, 1f / 60, CameraInput.None));

        // Cleared: the program's view again.
        Assert.Null(camera.Frame("", program, 40, 1f / 60, CameraInput.None));
        Assert.False(camera.Driving);
    }

    [Fact]
    public void Override_CyclesThroughTheRecordingsPlayers()
    {
        using LegacyDemoRig rig = PlayingRig(20);
        LegacyCameraOverride camera = new(() => rig.Session, new LegacyWorldQuery(() => null));
        List<CameraEntity> players = new();
        camera.Sampler.GetEntities(players);
        HashSet<int> visited = new();
        for (int i = 0; i < players.Count; i++)
            visited.Add(camera.CycleFollow(+1));
        Assert.Equal(players.Count, visited.Count);
        int last = camera.Core.FollowedId;
        camera.CycleFollow(+1);
        Assert.Equal(last, camera.CycleFollow(-1));
    }
}
