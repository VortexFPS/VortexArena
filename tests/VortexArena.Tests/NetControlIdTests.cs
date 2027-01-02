using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using VortexArena.Net;
using VortexArena.Net.Demo;
using VortexArena.Net.Relay;
using VortexArena.Net.Replay;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Every <c>NetControl</c> id is distinct. The enum lives in the Godot project (game/net/NetProtocol.cs), which the
/// test assembly cannot reference, so this reads its source. Written when demo/recorder-gaps (<c>ReplayFollow</c>)
/// and demo/relay-bar (<c>RelayTimeline</c>) both took 42 on parallel branches: C# allows duplicate enum values, so
/// the build stayed green while a client and a server would have read each other's message.
/// </summary>
public class NetControlIdTests
{
    /// <summary>Members defined as a Godot-free mirror constant rather than a literal.</summary>
    private static readonly Dictionary<string, int> KnownConstants = new()
    {
        ["VortexArena.Net.Replay.ReplayDiscontinuityWire.ControlReplayDiscontinuity"] = ReplayDiscontinuityWire.ControlReplayDiscontinuity,
        ["VortexArena.Net.Demo.DemoEventIndex.ControlReplayChat"] = DemoEventIndex.ControlReplayChat,
        ["VortexArena.Net.Replay.ReplayFollowWire.ControlReplayFollow"] = ReplayFollowWire.ControlReplayFollow,
        ["VortexArena.Net.Relay.RelayTimelineWire.Control"] = RelayTimelineWire.Control,
        ["VortexArena.Net.ModeHud.Control"] = ModeHud.Control,
        ["VortexArena.Net.MapPackageWire.Control"] = MapPackageWire.Control,
        ["VortexArena.Net.MovementMutatorBlock.Control"] = MovementMutatorBlock.Control,
    };

    [Fact]
    public void Every_NetControl_Id_Is_Unique()
    {
        Assert.NotEqual(TestPaths.Unresolved, TestPaths.RepoRoot);
        string src = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game", "net", "NetProtocol.cs"));
        int start = src.IndexOf("public enum NetControl", StringComparison.Ordinal);
        Assert.True(start >= 0, "enum NetControl not found");
        int end = src.IndexOf("\n}", start, StringComparison.Ordinal);
        string body = src.Substring(start, end - start);

        var byId = new Dictionary<int, string>();
        int members = 0;
        foreach (Match m in Regex.Matches(body, @"^\s+(\w+)\s*=\s*([\w.]+)\s*,", RegexOptions.Multiline))
        {
            string name = m.Groups[1].Value, expr = m.Groups[2].Value;
            int id = int.TryParse(expr, out int n) ? n
                : KnownConstants.TryGetValue(expr, out int c) ? c
                : throw new Xunit.Sdk.XunitException($"NetControl.{name} = {expr}: add the constant to KnownConstants");
            Assert.False(byId.TryGetValue(id, out string? other), $"NetControl.{name} and NetControl.{other} share id {id}");
            byId[id] = name;
            members++;
        }
        Assert.True(members > 30, $"only {members} NetControl members parsed");
    }

    [Fact]
    public void The_Godot_Free_Mirrors_Match_The_Enum_Source()
    {
        string src = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game", "net", "NetProtocol.cs"));
        Assert.Matches(new Regex(@"\bReplayDiscontinuity = VortexArena\.Net\.Replay\.ReplayDiscontinuityWire\.ControlReplayDiscontinuity,"), src);
        Assert.Matches(new Regex(@"\bReplayChat = VortexArena\.Net\.Demo\.DemoEventIndex\.ControlReplayChat,"), src);
        Assert.Matches(new Regex(@"\bReplayFollow = VortexArena\.Net\.Replay\.ReplayFollowWire\.ControlReplayFollow,"), src);
        Assert.Matches(new Regex(@"\bRelayTimeline = VortexArena\.Net\.Relay\.RelayTimelineWire\.Control,"), src);
        Assert.Matches(new Regex(@"\bModeHud = VortexArena\.Net\.ModeHud\.Control,"), src);
        Assert.Matches(new Regex(@"\bMapPackageInfo = VortexArena\.Net\.MapPackageWire\.Control,"), src);
    }
}
