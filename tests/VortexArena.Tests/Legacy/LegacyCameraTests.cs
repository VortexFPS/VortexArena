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

    /// <summary>
    /// The renderer decides before the program draws whether a director drives (the viewmodel, the recorded player's
    /// body and PVS culling depend on it). A name nobody registered here - a director only the native client has, a
    /// typo - and a director with nothing to show must leave the program's first-person view with its own settings.
    /// </summary>
    [Fact]
    public void ExpectsToDrive_OnlyForADirectorThatWillShowSomething()
    {
        using LegacyDemoRig rig = PlayingRig(20);
        LegacyCameraOverride camera = new(() => rig.Session, new LegacyWorldQuery(() => null));
        ViewPose program = new(new Vector3(10, 20, 30), new Vector3(5, 90, 0));
        Assert.False(camera.ExpectsToDrive(""));
        Assert.False(camera.ExpectsToDrive("actioncam"));       // not registered in legacy playback
        Assert.False(camera.ExpectsToDrive("no-such-director"));
        for (int i = 0; i < 5; i++)
        {
            Assert.Null(camera.Frame("no-such-director", program, 20, 1f / 60, CameraInput.None));
            Assert.False(camera.ExpectsToDrive("no-such-director"));
        }

        // A registered director is expected to take over, and does.
        Assert.True(camera.ExpectsToDrive("freefly"));
        Assert.NotNull(camera.Frame("freefly", program, 20, 1f / 60, CameraInput.None));
        Assert.True(camera.ExpectsToDrive("freefly"));
        Assert.Null(camera.Frame("", program, 20, 1f / 60, CameraInput.None));
        Assert.False(camera.ExpectsToDrive(""));

        // Follow with nobody to follow declines; from then on it is not expected to drive until it has a pose.
        camera.Core.FollowedId = 99999;
        Assert.True(camera.ExpectsToDrive("follow"));
        Assert.Null(camera.Frame("follow", program, 20, 1f / 60, CameraInput.None));
        Assert.False(camera.ExpectsToDrive("follow"));
        Assert.Null(camera.Frame("follow", program, 20, 1f / 60, CameraInput.None));
        Assert.False(camera.ExpectsToDrive("follow"));
        // Someone to follow again: it takes over (one frame late) and is expected to drive from then on.
        camera.Core.FollowedId = rig.Session.State.PlayerEntity;
        ViewPose? pose = null;
        for (int i = 0; i < 30 && pose is null; i++) pose = camera.Frame("follow", program, 20 + i / 60.0, 1f / 60, CameraInput.None);
        Assert.NotNull(pose);
        Assert.True(camera.ExpectsToDrive("follow"));
        // Another name than the one that declined is expected to take over.
        camera.Core.FollowedId = 99999;
        for (int i = 0; i < 60 && camera.Driving; i++) camera.Frame("follow", program, 21, 1f / 60, CameraInput.None);
        Assert.False(camera.ExpectsToDrive("follow"));
        Assert.True(camera.ExpectsToDrive("freefly"));
    }

    /// <summary>What the renderer does while a director drives, and while one does not (owner decision 2026-12-16).</summary>
    [Fact]
    public void View_HidesTheViewmodelAndHudOnlyWhileADirectorDrives()
    {
        const int viewModel = LegacyCameraView.RfViewModel, body = LegacyCameraView.RfExternalModel;
        // The program's own first-person view: its viewmodel shows, its own body does not, the HUD is drawn, PVS culls.
        Assert.False(LegacyCameraView.HiddenInView(viewModel, cameraDriven: false));
        Assert.True(LegacyCameraView.HiddenInView(body, cameraDriven: false));
        Assert.False(LegacyCameraView.HiddenInView(0, cameraDriven: false));
        Assert.True(LegacyCameraView.ShowsHud(cameraOverridden: false));
        Assert.True(LegacyCameraView.CullsFromProgramView(cameraDriven: false));
        // A director's camera: the viewmodel and the HUD go, the recorded player's body is seen, no culling from the
        // program's eye, and the listener moves to the camera even where the program put it elsewhere.
        Assert.True(LegacyCameraView.HiddenInView(viewModel, cameraDriven: true));
        Assert.False(LegacyCameraView.HiddenInView(body, cameraDriven: true));
        Assert.False(LegacyCameraView.ShowsHud(cameraOverridden: true));
        Assert.False(LegacyCameraView.CullsFromProgramView(cameraDriven: true));
        Assert.True(LegacyCameraView.ListenerAtCamera(listenerOverriddenByProgram: true, cameraOverridden: true));
        Assert.False(LegacyCameraView.ListenerAtCamera(listenerOverriddenByProgram: true, cameraOverridden: false));
        Assert.True(LegacyCameraView.ListenerAtCamera(listenerOverriddenByProgram: false, cameraOverridden: false));
    }

    [Fact]
    public void View_MoveAxesFromXonoticsOwnButtons()
    {
        VortexArena.Legacy.Presentation.LegacyHeldButtons held = default;
        Assert.Equal((0f, 0f, 0f), LegacyCameraView.MoveAxes(held));
        held.Forward = true;
        held.MoveLeft = true;
        held.Jump = true;
        Assert.Equal((1f, -1f, 1f), LegacyCameraView.MoveAxes(held));
        held.Back = true;          // opposite keys cancel
        held.Button5 = true;       // crouch: down
        Assert.Equal((0f, -1f, 0f), LegacyCameraView.MoveAxes(held));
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

    /// <summary>[T79] The action camera is registered for legacy playback and frames the recorded player (here with no
    /// map loaded: every trace misses, so it exercises the trace-flood fallback and the scoring, not the BSP).</summary>
    [Fact]
    public void Override_ActionCameraFramesTheRecordedPlayer()
    {
        using LegacyDemoRig rig = PlayingRig(20);
        LegacyCameraOverride camera = new(() => rig.Session, new LegacyWorldQuery(() => null));
        Assert.True(camera.Core.TryGet(ActionCamDirector.DirectorName, out _));
        ViewPose program = new(new Vector3(10, 20, 30), new Vector3(5, 90, 0));
        Assert.True(camera.ExpectsToDrive(ActionCamDirector.DirectorName));
        ViewPose? pose = null;
        for (int i = 0; i < 30; i++)
            pose = camera.Frame(ActionCamDirector.DirectorName, program, 20 + i / 60.0, 1f / 60, CameraInput.None);
        Assert.NotNull(pose);
        Assert.True(camera.Driving);
        Assert.False(camera.PresentingFirstPerson);
        Assert.True(camera.Sampler.TrySample(camera.Core.FollowedId, 20.5, out EntityPose subject));
        float distance = Vector3.Distance(pose!.Value.Origin, subject.Origin + new Vector3(0, 0, ActionCamDirector.EyeHeight));
        Assert.InRange(distance, ActionCamSettings.Default.MinDistance - 1f, ActionCamSettings.Default.MaxDistance + 1f);
        Assert.Equal(0f, pose.Value.Angles.Z);
    }
}
