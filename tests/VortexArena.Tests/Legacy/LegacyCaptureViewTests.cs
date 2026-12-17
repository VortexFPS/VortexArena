using System;
using System.Collections.Generic;
using VortexArena.Legacy.Replay;
using VortexArena.Net.Camera;
using VortexArena.Net.Capture;
using VortexArena.Net.Cinematic;
using Xunit;

namespace VortexArena.Tests.Legacy;

/// <summary>[T65 x T75] A capture job's camera over a .dem (<see cref="LegacyCaptureView"/>).</summary>
public class LegacyCaptureViewTests
{
    private static readonly List<(int Id, string Name)> Players = new() { (3, "Bolt"), (2, "^1Grim") };
    private static readonly Func<string, bool> Known = name => name is "follow" or "freefly" or "action" or "chase" or "campath";

    private static LegacyCaptureViewPlan Plan(CaptureView view)
    {
        Assert.True(LegacyCaptureView.TryPlan(view, Players, Known, out LegacyCaptureViewPlan plan, out string? error), error);
        return plan;
    }

    [Fact]
    public void Auto_Is_The_Recordings_Own_View()
        => Assert.Equal(new LegacyCaptureViewPlan("", 0, null, null), Plan(CaptureView.Auto));

    [Fact]
    public void Follow_Resolves_Scoreboard_Names_And_Entity_Numbers()
    {
        Assert.Equal((FollowDirector.DirectorName, 3), (Plan(new CaptureView(CaptureViewKind.Follow, "bolt")).Director, Plan(new CaptureView(CaptureViewKind.Follow, "bolt")).FollowId));
        Assert.Equal(2, Plan(new CaptureView(CaptureViewKind.Follow, "2")).FollowId);
        Assert.False(LegacyCaptureView.TryPlan(new CaptureView(CaptureViewKind.Follow, "Nobody"), Players, Known, out _, out string? error));
        Assert.NotNull(error);
    }

    [Fact]
    public void Directors_Watch_The_First_Player_And_Unknown_Ones_Are_Refused()
    {
        LegacyCaptureViewPlan action = Plan(new CaptureView(CaptureViewKind.Director, "action"));
        Assert.Equal(("action", 2), (action.Director, action.FollowId));
        Assert.False(LegacyCaptureView.TryPlan(new CaptureView(CaptureViewKind.Director, "orbit"), Players, Known, out _, out string? unknown));
        Assert.Contains("orbit", unknown);
        Assert.False(LegacyCaptureView.TryPlan(new CaptureView(CaptureViewKind.Director, "action"), new List<(int, string)>(), Known, out _, out string? nobody));
        Assert.Contains("needs a player", nobody);
    }

    [Fact]
    public void Free_Fly_Keeps_Its_Pose_And_A_Script_Pins_The_Campath_Director()
    {
        Assert.True(CaptureView.TryParse("freefly:10 20 30 5 90", out CaptureView ff, out _));
        LegacyCaptureViewPlan free = Plan(ff);
        Assert.Equal(FreeFlyDirector.DirectorName, free.Director);
        Assert.NotNull(free.FreeFlyPose);
        Assert.Equal(30f, free.FreeFlyPose!.Value.Origin.Z);

        LegacyCaptureViewPlan script = Plan(new CaptureView(CaptureViewKind.Script, "/s/take.xgcs"));
        Assert.Equal((ScriptedDirector.DirectorName, "/s/take.xgcs"), (script.Director, script.ScriptPath));
    }
}
