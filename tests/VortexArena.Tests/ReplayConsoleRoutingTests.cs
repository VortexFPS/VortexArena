using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using VortexArena.Common.Config;
using VortexArena.Engine.Console;
using VortexArena.Engine.Simulation;
using VortexArena.Net.Cinematic;
using VortexArena.Net.Demo;
using VortexArena.Net.Replay;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// The demo, camera-path, capture and relay commands are registered on the running world, so a line typed in the
/// console (or run by a replay key or a control-bar button) has to reach it. The interpreter reads an unlisted
/// <c>name value</c> line as a cvar assignment, which silently ate every one of them that took an argument.
/// </summary>
public class ReplayConsoleRoutingTests
{
    private static (string? Routed, bool MintedCvar) Type(string line)
    {
        string? routed = null;
        var cvars = new CvarService();
        var interp = new ConfigInterpreter(cvars, _ => null);
        _ = new ConsoleCommands(interp, cvars, _ => { }, () => { }, l => { routed = l; return ""; }, null);
        interp.ExecuteLine(line);
        return (routed, cvars.Has(line.Split(' ')[0]));
    }

    private static IEnumerable<string> RegisteredNames()
    {
        Assert.NotEqual(TestPaths.Unresolved, TestPaths.RepoRoot);
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach ((string name, _) in ReplayTimelineCommands.All) names.Add(name);
        foreach ((string name, _) in CampathCommands.All) names.Add(name);
        // The ones the game registers one by one.
        int files = 0;
        foreach (string file in Directory.EnumerateFiles(Path.Combine(TestPaths.RepoRoot, "game", "net"), "NetGame.*.cs"))
        {
            files++;
            foreach (Match m in Regex.Matches(File.ReadAllText(file), "\\bcmd\\.Register\\(\"([a-z_0-9]+)\""))
                names.Add(m.Groups[1].Value);
        }
        Assert.True(files > 5, "the game/net scan found no files");
        Assert.Contains("playdemo", names);
        return names;
    }

    [Fact]
    public void Every_Replay_Command_With_An_Argument_Reaches_The_World()
    {
        var eaten = RegisteredNames().Where(n => Type(n + " 17") is var r && (r.Routed != n + " 17" || r.MintedCvar));
        Assert.Empty(eaten);
    }

    [Theory]
    [InlineData("camera_director action")]
    [InlineData("camera_follow next")]
    public void Camera_Commands_Are_Not_Assignments_Before_A_Native_Session(string line)
    {
        Assert.Equal((line, false), Type(line));
        var printed = new List<string>();
        Assert.True(VortexArena.Net.Capture.CapturePlayheadGuard.Refuse(true, line.Split(' ')[0], printed.Add));
        Assert.Equal(VortexArena.Net.Capture.CapturePlayheadGuard.Refusal, Assert.Single(printed));
    }

    [Fact]
    public void Every_Default_Replay_Key_Reaches_The_World()
    {
        var keys = new ReplayKeyLayer().List().Select(kv => kv.Value).Where(c => c.StartsWith("demo_", StringComparison.Ordinal)).ToList();
        Assert.Contains("demo_speed -1", keys);
        Assert.DoesNotContain(keys, line => Type(line).Routed is null);
    }

    [Theory]
    [InlineData("SPACE", "demo_pause")]
    [InlineData("+", "demo_faster")]
    [InlineData("-", "demo_slower")]
    [InlineData("f", "camera_follow free")]
    [InlineData("1", "camera_follow view")]
    public void The_Viewer_Keys_Are_Bound(string key, string command)
        => Assert.Equal(command, new ReplayKeyLayer().Lookup(key));

    [Fact]
    public void Clicking_Through_Players_Wraps_And_Skips_Nobody()
    {
        int[] ids = { 5, 7, 9 };
        Assert.Equal(new[] { 5, 7, 9, 5 }, new[] { 0, 5, 7, 9 }.Select(i => VortexArena.Net.Camera.CameraDirectorCore.CycleFollowId(ids, i, 1)));
        Assert.Equal(new[] { 9, 9, 5, 7 }, new[] { 0, 5, 7, 9 }.Select(i => VortexArena.Net.Camera.CameraDirectorCore.CycleFollowId(ids, i, -1)));
        Assert.Equal(0, VortexArena.Net.Camera.CameraDirectorCore.CycleFollowId(Array.Empty<int>(), 5, 1));
    }

    [Fact]
    public void The_Scoreboard_Key_Can_Outlive_A_Release_Of_The_Other_Buttons()
    {
        BindTable.Reset();
        BindTable.ButtonCommand("+showscores", "TAB");
        BindTable.ButtonCommand("+forward", "w");
        BindTable.ReleaseAll(keepShowScores: true);
        Assert.True(BindTable.ShowScores);
        Assert.Equal(0f, BindTable.Forward);
        BindTable.ReleaseAll();
        Assert.False(BindTable.ShowScores);
    }

    [Fact]
    public void Flying_Fast_With_The_Crouch_Key_Does_Not_Sink()
    {
        BindTable.Reset();
        BindTable.ButtonCommand("+crouch", "SHIFT");
        Assert.Equal(0f, BindTable.FlyUp(fast: true));
        Assert.Equal(-1f, BindTable.FlyUp(fast: false)); // crouch on another key still flies down
        BindTable.ButtonCommand("+jump", "SPACE");
        Assert.Equal(1f, BindTable.FlyUp(fast: true));
        BindTable.Reset();
    }

    [Fact]
    public void A_Demo_Cvar_Is_Still_Assigned()
    {
        (string? routed, bool isCvar) = Type("demo_seek_rebuild_window 2");
        Assert.Null(routed);
        Assert.True(isCvar);
    }
}
