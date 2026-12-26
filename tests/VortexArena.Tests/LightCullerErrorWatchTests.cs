using VortexArena.Common.Diagnostics;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// The Godot-free half of game/client/LightCullerErrorWatch.cs: which logged engine errors it reacts to
/// (<see cref="LightCullerErrorMatch"/>) and how a burst of them becomes a few reports
/// (<see cref="ErrorBurstThrottle"/>).
/// </summary>
public class LightCullerErrorWatchTests
{
    [Theory]
    // MSVC's __FUNCTION__ carries the class, GCC/Clang's does not; Windows and POSIX path separators.
    [InlineData("RenderingLightCuller::prepare_camera", @"servers\rendering\rendering_light_culler.cpp", true)]
    [InlineData("prepare_camera", "servers/rendering/rendering_light_culler.cpp", true)]
    [InlineData("prepare_camera", "", true)]
    [InlineData("prepare_camera", null, true)]
    // Same function name elsewhere in the engine, other light-culler functions, unrelated errors.
    [InlineData("SomethingElse::prepare_camera", "servers/xr/xr_interface.cpp", false)]
    [InlineData("RenderingLightCuller::cull_regular_light", "servers/rendering/rendering_light_culler.cpp", false)]
    [InlineData("Skeleton3D::add_bone", @"scene\3d\skeleton_3d.cpp", false)]
    [InlineData("not_prepare_camera", "servers/rendering/rendering_light_culler.cpp", false)]
    [InlineData("", "servers/rendering/rendering_light_culler.cpp", false)]
    [InlineData(null, null, false)]
    public void Matches_only_the_light_culler_prepare_camera_error(string? function, string? file, bool expected)
    {
        Assert.Equal(expected, LightCullerErrorMatch.IsPrepareCameraError(function, file));
    }

    [Fact]
    public void Throttle_reports_nothing_until_a_new_error_arrives()
    {
        var t = new ErrorBurstThrottle(fullReports: 2, summaryEvery: 100);
        Assert.Equal(ErrorBurstThrottle.Decision.None, t.Next(0));
        Assert.Equal(ErrorBurstThrottle.Decision.Full, t.Next(3));
        Assert.Equal(ErrorBurstThrottle.Decision.None, t.Next(3));   // same total next frame: quiet
        Assert.Equal(3, t.Seen);
    }

    [Fact]
    public void Throttle_gives_full_reports_then_one_summary_per_multiple()
    {
        var t = new ErrorBurstThrottle(fullReports: 2, summaryEvery: 100);
        Assert.Equal(ErrorBurstThrottle.Decision.Full, t.Next(40));      // full report 1
        Assert.Equal(ErrorBurstThrottle.Decision.Full, t.Next(41));      // full report 2
        Assert.Equal(2, t.FullReports);
        Assert.Equal(ErrorBurstThrottle.Decision.None, t.Next(99));      // quiet stretch
        Assert.Equal(ErrorBurstThrottle.Decision.Summary, t.Next(100));  // crossed 100
        Assert.Equal(ErrorBurstThrottle.Decision.None, t.Next(150));
        Assert.Equal(ErrorBurstThrottle.Decision.Summary, t.Next(420));  // crossed 200..400 in one poll: one line
        Assert.Equal(ErrorBurstThrottle.Decision.None, t.Next(420));
    }

    [Fact]
    public void Throttle_with_no_full_reports_goes_straight_to_summaries()
    {
        var t = new ErrorBurstThrottle(fullReports: 0, summaryEvery: 10);
        Assert.Equal(ErrorBurstThrottle.Decision.None, t.Next(9));
        Assert.Equal(ErrorBurstThrottle.Decision.Summary, t.Next(10));
    }
}
