using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VortexArena.Legacy.Protocol;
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
    public void Follow_Uses_The_Clip_Start_Roster_Even_When_The_Player_Joins_During_Preroll()
    {
        // Keep a real signon and signed-on frames. Insert a scoreboard update halfway through a one-second
        // pre-roll, then a later change so that reading to the end instead of the clip start also fails.
        string path = Path.GetTempFileName();
        try
        {
            using (var input = File.OpenRead(LegacyDemoRig.BundledDemo("little-bot-orchestra.dem")))
            using (var output = new BinaryWriter(File.Create(path)))
            {
                var reader = new DpDemoReader(input);
                output.Write("-1\n"u8);
                for (int i = 0; i < 420; i++)
                {
                    Assert.True(reader.TryReadMessage(out var message));
                    if (i is 360 or 390)
                    {
                        ReadOnlySpan<byte> name = i == 360 ? "Alice\0"u8 : "Bob\0"u8;
                        output.Write(2 + name.Length);
                        output.Write(0f); output.Write(0f); output.Write(0f);
                        output.Write((byte)Svc.UpdateName);
                        output.Write((byte)0);
                        output.Write(name);
                    }
                    output.Write(message.Data.Length);
                    output.Write(message.ViewAngles.X); output.Write(message.ViewAngles.Y); output.Write(message.ViewAngles.Z);
                    output.Write(message.Data);
                }
            }

            using var rig = new LegacyDemoRig(path, warmupSeconds: 0);
            double start = rig.Timeline.Index.Stamps.Last(s => s.Message <= 375).TimelineSeconds;
            var capture = new LegacyCaptureTimeline(rig.Timeline);
            Assert.True(capture.Position(start - 1));
            Assert.NotEqual("Alice", rig.Session.State.Scores[0].Name);
            var view = new CaptureView(CaptureViewKind.Follow, "Alice");
            Assert.True(LegacyCaptureView.TryPlanAtStart(view, rig.Timeline, start - 1, start, Known, out var plan, out var error), error);
            Assert.Equal(1, plan.FollowId);
            Assert.Equal("Alice", rig.Session.State.Scores[0].Name);
            Assert.True(capture.Seek(start - 1));
            capture.Paused = false;
            capture.AdvanceTo(start);
            Assert.Equal("Alice", rig.Session.State.Scores[plan.FollowId - 1].Name);
        }
        finally
        {
            File.Delete(path);
        }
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
