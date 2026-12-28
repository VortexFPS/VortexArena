using System;
using System.Collections.Generic;
using System.Linq;
using VortexArena.Common.Config;
using VortexArena.Engine.Simulation;
using VortexArena.Legacy.Protocol;
using VortexArena.Legacy.Replay;
using Xunit;

namespace VortexArena.Tests.Legacy;

/// <summary>
/// [T81] What keeps a recording from steering its own playback, and from leaving its mark on what a backward seek
/// restarts: where a running command came from (<see cref="DpCommandBuffer.ExecutingUntrusted"/>), however it is
/// spelled; the playback commands' refusal built on it; the undo log of the cvars a recording sets
/// (<see cref="LegacyDemoCvarJournal"/>); and the client program's reseedable random numbers.
/// </summary>
public class LegacyDemoSafetyTests
{
    private sealed class Bench
    {
        public readonly CvarService Cvars = new();
        public readonly ConfigInterpreter Interpreter;
        public readonly DpCommandBuffer Buffer;
        public readonly List<(string Args, bool Untrusted)> Probes = new();

        public Bench()
        {
            Interpreter = new ConfigInterpreter(Cvars, _ => null);
            Buffer = new DpCommandBuffer(Interpreter);
            DpCommandBuffer.Handlers(Buffer, _ => { }, out Action<IReadOnlyList<string>> wait, out Action<IReadOnlyList<string>> defer);
            Interpreter.RegisterCommand("wait", wait);
            Interpreter.RegisterCommand("defer", defer);
            Interpreter.RegisterCommand("probe", argv => Probes.Add((string.Join(' ', argv.Skip(1)), Buffer.ExecutingUntrusted)));
        }

        public void Frame(double realTime = 0) => Buffer.Frame(realTime, Interpreter.ExecuteLine);
    }

    [Theory]
    [InlineData("probe a\n")]
    [InlineData("\"probe\" a\n")]                       // a quoted command name
    [InlineData("set t81_word probe; $t81_word a\n")]   // the name from a cvar
    [InlineData("alias t81_alias \"probe a\"; t81_alias\n")]
    [InlineData("echo nothing; /* */ probe a\n")]
    public void UntrustedText_IsKnownAsSuchHoweverItIsSpelled(string text)
    {
        Bench b = new();
        b.Buffer.AddUntrustedText(text);
        b.Frame();
        Assert.NotEmpty(b.Probes);
        Assert.All(b.Probes, p => Assert.True(p.Untrusted, "ran as the player's: " + p.Args));
        Assert.False(b.Buffer.ExecutingUntrusted);
    }

    [Fact]
    public void UntrustedText_StaysUntrustedThroughWaitsDefersAndLinesItBegan()
    {
        Bench b = new();
        // An alias's rest after a wait runs next frame, still the recording's.
        b.Buffer.AddUntrustedText("alias t81_two \"probe one; wait; probe two\"; t81_two\n");
        b.Frame();
        b.Frame();
        // A deferred command fires later, still the recording's.
        b.Buffer.AddUntrustedText("defer 0.5 \"probe deferred\"\n");
        b.Frame(1);
        b.Frame(2);
        // A line the recording began and the player's text completed.
        b.Buffer.AddUntrustedText("probe half");
        b.Buffer.AddText(" line\n");
        b.Frame(3);
        Assert.Equal(new[] { "one", "two", "deferred", "half line" }, b.Probes.Select(p => p.Args));
        Assert.All(b.Probes, p => Assert.True(p.Untrusted, p.Args));

        // The player's own text, alias and defer included, is the player's.
        b.Probes.Clear();
        b.Buffer.AddText("alias t81_mine \"probe mine; wait; probe later\"; t81_mine; defer 0.5 \"probe deferred\"\n");
        b.Frame(4);
        b.Frame(5);
        b.Frame(6);
        Assert.Equal(new[] { "mine", "later", "deferred" }, b.Probes.Select(p => p.Args));
        Assert.All(b.Probes, p => Assert.False(p.Untrusted, p.Args));
    }

    [Fact]
    public void BackwardSeek_RebindsWaitAndDeferToTheNewSession()
    {
        using LegacyDemoRig rig = new(LegacyDemoRig.BundledDemo("little-bot-orchestra.dem"), warmupSeconds: 0);
        Assert.True(rig.Timeline.Seek(3));
        Assert.True(rig.Timeline.Seek(1));
        Assert.True(rig.Timeline.LastSeek.Restarted);
        var console = rig.Session.Console;
        List<string> ran = new();
        rig.Interpreter.RegisterCommand("t81_probe", argv => ran.Add(argv[1]));
        console.NewFrame(0);
        console.AddUntrustedText("t81_probe first; wait; t81_probe next; defer 0.5 \"t81_probe deferred\"\n");
        console.Execute();
        Assert.Equal(new[] { "first" }, ran);
        console.NewFrame(0.1);
        console.Execute();
        Assert.Equal(new[] { "first", "next" }, ran);
        console.NewFrame(0.7);
        console.Execute();
        Assert.Equal(new[] { "first", "next", "deferred" }, ran);
    }

    /// <summary>The playback commands refuse the recording's text and the program's, and run the player's.</summary>
    [Fact]
    public void PlaybackCommands_RefuseTheRecordingButNotThePlayer()
    {
        using LegacyDemoRig rig = new(LegacyDemoRig.BundledDemo("little-bot-orchestra.dem"));
        rig.PlayTo(5);
        List<bool> refused = new();
        rig.Interpreter.RegisterCommand("demo_t81probe", _ => refused.Add(rig.Session.RefusesPlaybackCommand("demo_t81probe")));
        foreach (string spelled in new[] { "demo_t81probe 0\n", "\"demo_t81probe\" 0\n", "set t81_x demo_t81probe; $t81_x 0\n", "alias t81_a demo_t81probe; t81_a\n" })
        {
            rig.Session.Console.AddUntrustedText(spelled);
            rig.Session.Console.Execute();
        }
        Assert.Equal(new[] { true, true, true, true }, refused);
        refused.Clear();
        rig.Session.Console.AddText("demo_t81probe 0\n");
        rig.Session.Console.Execute();
        rig.Session.Console.Interpreter.ExecuteLine("demo_t81probe 0");   // the owner's own call, outside any buffer
        Assert.Equal(new[] { false, false }, refused);
        Assert.Contains(rig.Events, e => e.Contains("refused", StringComparison.Ordinal));
    }

    [Fact]
    public void DeveloperCameraCommands_KeepTheirPlaceAndArgumentsAmongSessionCommands()
    {
        using LegacyDemoRig rig = new(LegacyDemoRig.BundledDemo("little-bot-orchestra.dem"), warmupSeconds: 0);
        CvarService player = new();
        ConfigInterpreter developer = new(player, _ => null);
        Queue<Action> end = new();
        List<string[]> ran = new();
        using LegacyDemoControls controls = new(() => rig.Session, null, end, ran.Add, rig.Cvars, player, developer);
        var console = rig.Session.Console;
        developer.UnknownCommandHandler = (_, argv) => console.AddText(string.Join(' ', argv) + "\n");
        developer.RegisterCommand("camera_director", controls.FromDeveloper);
        developer.RegisterCommand("camera_follow", controls.FromDeveloper);
        rig.Interpreter.RegisterCommand("campath_play", controls.FromSession);
        rig.Interpreter.RegisterCommand("camera_director", controls.FromSession);

        console.AddUntrustedText("alias override \"camera_director action\"; override\n");
        developer.ExecuteLine("campath_play; camera_director none; camera_follow \"a; // $$x \\\"b\\\"\" \"\"");
        console.Execute();
        while (end.Count != 0) end.Dequeue()();
        Assert.Collection(ran,
            argv => Assert.Equal(new[] { "campath_play" }, argv),
            argv => Assert.Equal(new[] { "camera_director", "none" }, argv),
            argv => Assert.Equal(new[] { "camera_follow", "a; // $x \"b\"", "" }, argv));
    }

    [Fact]
    public void RepeatedDeveloperAssignments_OverrideSessionChoicesWithoutWritingThemBack()
    {
        using LegacyDemoRig rig = new(LegacyDemoRig.BundledDemo("little-bot-orchestra.dem"), warmupSeconds: 0);
        CvarService player = new();
        ConfigInterpreter developer = new(player, _ => null);
        Queue<Action> end = new();
        const string director = LegacyDemoControls.DirectorCvar;
        using LegacyDemoControls controls = new(() => rig.Session, null, end,
            _ => rig.Cvars.Set(director, ""), rig.Cvars, player, developer);
        developer.RegisterCommand("camera_director", controls.FromDeveloper);
        void Type(string line)
        {
            developer.ExecuteLine(line);
            rig.Session.Console.Execute();
            while (end.Count != 0) end.Dequeue()();
        }

        rig.Cvars.Set(director, "follow");
        Type("cl_camera_director \"\"");
        Assert.Equal("", rig.Cvars.GetString(director));
        Type("cl_camera_director action");
        Assert.Equal("action", rig.Cvars.GetString(director));
        Type("camera_director none");
        Assert.Equal("", rig.Cvars.GetString(director));
        Assert.Equal("action", player.GetString(director));
        Type("cl_camera_director action");
        Assert.Equal("action", rig.Cvars.GetString(director));

        rig.Session.Console.AddUntrustedText("set cl_camera_director follow\n");
        rig.Session.Console.Execute();
        Assert.Equal("follow", rig.Cvars.GetString(director));
        Assert.Equal("action", player.GetString(director));
        Type("camera_director none; set cl_camera_director action");
        Assert.Equal("action", rig.Cvars.GetString(director));
        Type("cl_camera_director follow; camera_director none");
        Assert.Equal("", rig.Cvars.GetString(director));
    }

    /// <summary>
    /// A backward seek restarts the playback but the cvar store is the game's: what the recording set (an existing
    /// cvar changed, a new one created) is put back before the restarted playback begins; what the player set stays.
    /// </summary>
    [Fact]
    public void BackwardSeek_UndoesTheRecordingsCvarsAndKeepsThePlayers()
    {
        using LegacyDemoRig rig = new(LegacyDemoRig.BundledDemo("little-bot-orchestra.dem"), warmupSeconds: 0);
        rig.PlayTo(10);
        string developerBefore = rig.Cvars.GetString("developer");
        rig.Session.Console.AddUntrustedText("set t81_created 1; set developer 7; set t81_both 1\n");
        rig.Session.Console.Execute();
        rig.Session.Console.AddText("set t81_player 5; set t81_both 2\n");
        rig.Session.Console.Execute();
        Assert.Equal("7", rig.Cvars.GetString("developer"));
        Assert.Contains("t81_created", rig.Journal.Changed);
        Assert.DoesNotContain("t81_both", rig.Journal.Changed);   // the player's change after the recording's wins
        rig.PlayTo(20);

        Assert.True(rig.Timeline.Seek(5));
        Assert.True(rig.Timeline.LastSeek.Restarted);
        Assert.False(rig.Cvars.Has("t81_created"));
        Assert.Equal(developerBefore, rig.Cvars.GetString("developer"));
        Assert.Equal("5", rig.Cvars.GetString("t81_player"));
        Assert.Equal("2", rig.Cvars.GetString("t81_both"));
        // What the restarted playback's own program has set since is journaled afresh; nothing of the test's is left.
        Assert.DoesNotContain(rig.Journal.Changed, name => name.StartsWith("t81_", StringComparison.Ordinal) || name == "developer");
    }

    [Fact]
    public void CvarJournal_ACvarDeclaredSinceTheSnapshotGoesBackToItsDefault()
    {
        CvarService cvars = new();
        using LegacyDemoCvarJournal journal = new(cvars);
        cvars.Register("t81_declared", "4");                 // code declared it later, without a change event
        journal.AttributeAllToRecording = true;
        cvars.Set("t81_declared", "9");
        cvars.Set("t81_allocated", "1");
        journal.AttributeAllToRecording = false;
        Assert.Equal(2, journal.Restore());
        Assert.Equal("4", cvars.GetString("t81_declared"));
        Assert.False(cvars.Has("t81_allocated"));
    }

    [Fact]
    public void ReseedableRandom_RepeatsASeedAndReseedsWithoutAllocating()
    {
        ReseedableRandom random = new(42);
        int[] first = Enumerable.Range(0, 16).Select(_ => random.Next()).ToArray();
        random.Reseed(42);
        Assert.Equal(first, Enumerable.Range(0, 16).Select(_ => random.Next()).ToArray());
        random.Reseed(43);
        Assert.NotEqual(first, Enumerable.Range(0, 16).Select(_ => random.Next()).ToArray());
        Assert.All(Enumerable.Range(0, 1000).Select(_ => random.Next()), v => Assert.InRange(v, 0, int.MaxValue - 1));
        Assert.All(Enumerable.Range(0, 1000).Select(_ => random.NextDouble()), v => Assert.InRange(v, 0.0, 0.9999999999));

        random.Reseed(1);
        random.Next();
        long before = GC.GetAllocatedBytesForCurrentThread();
        long sum = 0;
        for (int i = 0; i < 10_000; i++)
        {
            random.Reseed(i);
            sum += random.Next();
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.NotEqual(0, sum);
    }
}
