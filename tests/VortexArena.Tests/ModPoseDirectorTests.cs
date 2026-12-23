using System.Numerics;
using VortexArena.Net.Camera;
using VortexArena.Net.Cinematic;
using Xunit;

namespace VortexArena.Tests;

/// <summary>[T75] The host-owned "mod" director that presents the pose a mod set with camera_set_pose.</summary>
public class ModPoseDirectorTests
{
    private static CameraContext Ctx(float dt = 0.1f) =>
        new(0, dt, EmptyEntitySampler.Instance, NullWorldQuery.Instance);

    private static ViewPose At(float x) => new(new Vector3(x, 0, 0), new Vector3(0, 90, 0), 90);

    [Fact]
    public void HoldsWhatWasOnScreenUntilTheFirstPose_ThenPresentsTheLastPose()
    {
        var d = new ModPoseDirector();
        d.Enter(Ctx(), At(5));
        Assert.Equal(At(5), d.Evaluate(Ctx()));
        d.Present(At(10), cut: false);
        d.Present(At(20), cut: false);
        Assert.Equal(At(20), d.Evaluate(Ctx()));
        Assert.False(d.WantsCut);
        Assert.False(d.IsTimePure); // mod state, not a function of time: scripts and capture refuse it
        Assert.False(d.IsFirstPerson);
    }

    [Fact]
    public void ACutRequest_IsOneWantsCut_ThenNone()
    {
        var d = new ModPoseDirector();
        d.Present(At(1), cut: true);
        d.Evaluate(Ctx());
        Assert.True(d.WantsCut);
        d.Evaluate(Ctx());
        Assert.False(d.WantsCut);
    }

    [Fact]
    public void Clear_ForgetsThePose_AndATimelineJumpChangesNothing()
    {
        var d = new ModPoseDirector();
        d.Present(At(1), cut: false);
        d.OnTimelineDiscontinuity();
        Assert.Equal(At(1), d.Evaluate(Ctx()));
        d.Clear();
        Assert.False(d.HasPose);
        Assert.Null(d.Evaluate(Ctx()));
    }

    [Fact]
    public void InTheCore_ACutPoseRaisesTheCut_AndABlendGlides()
    {
        var core = new CameraDirectorCore();
        var d = new ModPoseDirector();
        core.Register(d);
        d.Present(At(0), cut: true);
        Assert.True(core.Activate(ModPoseDirector.DirectorName, CameraTransition.Cut, Ctx()));
        Assert.Equal(At(0), core.Update(Ctx()));
        Assert.True(core.CutThisFrame);

        // What NetGame's backend does for a blended pose while the mod director is already active.
        d.Present(At(100), cut: false);
        core.StartBlend(1f);
        ViewPose mid = core.Update(Ctx(0.5f))!.Value;
        Assert.False(core.CutThisFrame);
        Assert.InRange(mid.Origin.X, 1f, 99f);
        core.Update(Ctx(0.6f));
        Assert.Equal(At(100), core.Pose);

        // A cut pose mid-blend cancels the blend.
        d.Present(At(0), cut: false);
        core.StartBlend(1f);
        d.Present(At(-50), cut: true);
        Assert.Equal(At(-50), core.Update(Ctx(0.1f)));
        Assert.True(core.CutThisFrame);
    }
}
