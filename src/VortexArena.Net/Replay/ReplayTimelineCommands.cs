using System;
using System.Collections.Generic;
using System.Globalization;

namespace VortexArena.Net.Replay;

/// <summary>
/// [T76/T81] The replay time-control console commands, once, for every timeline: <c>demo_pause</c>,
/// <c>demo_seek</c>, <c>demo_speed</c>, <c>demo_slower</c>/<c>demo_faster</c>, <c>demo_step</c>, <c>demo_time</c>,
/// <c>demo_at</c> and <c>demo_at_clear</c>. The native replay (NetGame, over its server command table) and the legacy
/// <c>.dem</c> playback (LegacyGame, over the Xonotic session's console) register the same names and both call
/// <see cref="Run"/> with whichever <see cref="IReplayTimeline"/> is playing, so a bind, an alias or a
/// <c>demo_at</c> script means the same thing over either. Godot-free so every reply is unit-tested.
/// </summary>
public static class ReplayTimelineCommands
{
    /// <summary>Every command <see cref="Run"/> answers, with its one-line help.</summary>
    public static readonly IReadOnlyList<(string Name, string Help)> All = new[]
    {
        ("demo_pause", "demo_pause — toggle demo playback pause (resuming from a rewind plays forward)"),
        ("demo_seek", "demo_seek <seconds|m:ss|+rel|-rel|pct%> — jump the demo playhead (e.g. 90, 1:30, -5, +10, 50%)"),
        ("demo_speed", "demo_speed <factor> — play at a rate (0.25–4; negative rewinds smoothly; 0 pauses)"),
        ("demo_slower", "demo_slower — one rung down the 0.25/0.5/1/2/4× speed ladder (forward)"),
        ("demo_faster", "demo_faster — one rung up the 0.25/0.5/1/2/4× speed ladder (forward)"),
        ("demo_step", "demo_step [ticks] — pause and step the demo by recorded ticks (default 1; negative steps back)"),
        ("demo_time", "demo_time — print the demo playhead, length, speed and state"),
        ("demo_at", "demo_at <seconds|m:ss> <command…> — run a command when the demo playhead crosses that time going forward"),
        ("demo_at_clear", "demo_at_clear [seconds] — remove every demo_at trigger, or those at one time"),
    };

    /// <summary>
    /// Run one replay time-control command. <paramref name="argv"/>[0] is the command name; <paramref name="tail"/>
    /// returns the raw text from argument <c>n</c> on (what <c>demo_at</c> schedules, quotes intact).
    /// <paramref name="timeline"/> is the playing timeline, or null (the commands then answer "not playing a demo";
    /// <c>demo_at</c> still schedules, so a cfg can set triggers before the demo starts). Returns false when
    /// <paramref name="argv"/>[0] is not one of <see cref="All"/>.
    /// </summary>
    public static bool Run(IReadOnlyList<string> argv, Func<int, string> tail, IReplayTimeline? timeline,
        ReplayTriggerSchedule triggers, Action<string> print)
        => Run(argv, tail, timeline, triggers, print, seekRefusal: null);

    /// <summary>
    /// The same, with <paramref name="seekRefusal"/>: [T80] why the timeline's owner refused the last seek (a relay's
    /// own reason: its DVR is full, the delay has not elapsed), taken once and printed in place of the generic
    /// refused-seek line, as <see cref="VortexArena.Net.Demo.DemoBookmarkJump"/> does. Only when it has no reason does a
    /// relay viewer get the buffer-bounds line: printing both put a "the relay holds …" line, which reads as "your
    /// target is out of range", in front of a reason that says otherwise.
    /// </summary>
    public static bool Run(IReadOnlyList<string> argv, Func<int, string> tail, IReplayTimeline? timeline,
        ReplayTriggerSchedule triggers, Action<string> print, Func<string?>? seekRefusal)
    {
        ArgumentNullException.ThrowIfNull(argv);
        ArgumentNullException.ThrowIfNull(tail);
        ArgumentNullException.ThrowIfNull(triggers);
        ArgumentNullException.ThrowIfNull(print);
        if (argv.Count == 0)
            return false;
        string arg1 = argv.Count > 1 ? argv[1] : "";
        switch (argv[0].ToLowerInvariant())
        {
            case "demo_pause":
            {
                if (Timeline(timeline, print) is not { } tl) return true;
                if (tl.Paused)
                    tl.SetSpeed(Math.Abs(tl.Speed)); // resume FORWARD: pause, then pause again, means "play"
                else
                    tl.Paused = true;
                print(tl.Paused ? $"demo paused at {ReplayCommandParsing.FormatTime(tl.Time)}" : "demo resumed");
                return true;
            }
            case "demo_seek":
            {
                if (Timeline(timeline, print) is not { } tl) return true;
                if (!ReplayCommandParsing.TryParseSeek(arg1, tl.Time, tl.Duration, out double target))
                {
                    print($"usage: demo_seek <seconds|m:ss|+rel|-rel|pct%> (demo at {Clock(tl)})");
                    return true;
                }
                if (!tl.Seek(target))
                    print(seekRefusal?.Invoke() is { Length: > 0 } why
                        ? why // [T80] the relay's own reason, alone
                        : tl is IReplayLiveWindow window // [T80] a relay viewer: where they are and what the relay holds
                            ? ReplayLiveWindowText.SeekRefused("demo_seek", tl, window, target)
                            : "demo_seek: this demo has no seekable frame");
                print($"demo at {Clock(tl)}");
                return true;
            }
            case "demo_speed":
            {
                if (Timeline(timeline, print) is not { } tl) return true;
                if (argv.Count < 2 || !ReplayCommandParsing.TryParseSpeed(arg1, out float factor))
                {
                    print($"demo speed is {tl.Speed:0.##}×{(tl.Paused ? " (paused)" : "")} — usage: demo_speed <factor>");
                    return true;
                }
                tl.SetSpeed(factor);
                if (factor < 0f && tl.Speed > 0f)
                    print($"this demo cannot rewind smoothly; demo speed stays {tl.Speed:0.##}× (demo_seek -5 jumps back)");
                else
                    print(factor == 0f ? "demo paused" : $"demo speed {tl.Speed:0.##}×");
                return true;
            }
            case "demo_slower":
                return StepLadder(timeline, -1, print);
            case "demo_faster":
                return StepLadder(timeline, +1, print);
            case "demo_step":
            {
                if (Timeline(timeline, print) is not { } tl) return true;
                if (!ReplayCommandParsing.TryParseStep(argv.Count > 1 ? arg1 : null, out int ticks))
                {
                    print("usage: demo_step [ticks] (integer; negative steps back)");
                    return true;
                }
                tl.Step(ticks);
                print($"demo at {Clock(tl)} (paused)");
                return true;
            }
            case "demo_time":
            {
                if (Timeline(timeline, print) is not { } tl) return true;
                string state = tl.Paused ? "paused" : tl.EndReached ? "at end" : tl.Speed < 0f ? "rewinding" : "playing";
                print(string.Create(CultureInfo.InvariantCulture,
                    $"demo at {tl.Time:0.000}s ({Clock(tl)}), speed {tl.Speed:0.##}×, {state}"));
                return true;
            }
            case "demo_at":
            {
                if (argv.Count == 1)
                {
                    int n = 0;
                    foreach ((double t, string command, bool armed) in triggers.List())
                    {
                        print($"  {ReplayCommandParsing.FormatTime(t)}  {(armed ? " " : "*")} {command}");
                        n++;
                    }
                    print(n == 0 ? "no demo_at triggers" : $"{n} demo_at trigger(s) (* = already fired; re-arms on seeking back)");
                    return true;
                }
                if (!ReplayCommandParsing.TryParseTriggerTime(arg1, out double at) || argv.Count < 3
                    || !triggers.Add(at, tail(2)))
                    print("usage: demo_at <seconds|m:ss> <command…>   (demo_at alone lists, demo_at_clear removes all)");
                return true;
            }
            case "demo_at_clear":
            {
                if (argv.Count > 1 && ReplayCommandParsing.TryParseTriggerTime(arg1, out double at))
                    print($"removed {triggers.RemoveAt(at)} trigger(s)");
                else
                    triggers.Clear();
                return true;
            }
            default:
                return false;
        }
    }

    /// <summary>"m:ss.s / m:ss.s" — the playhead over the length, as the control bar shows them.</summary>
    public static string Clock(IReplayTimeline tl)
        => $"{ReplayCommandParsing.FormatTime(tl.Time)} / {ReplayCommandParsing.FormatTime(tl.Duration)}";

    /// <summary>
    /// <paramref name="argv"/> from argument <paramref name="first"/> on, joined with spaces - what the native command
    /// table's <c>ArgTail</c> gives, for a console whose commands receive split arguments (the Xonotic session's). So
    /// <c>demo_at 30 "echo hi; demo_pause"</c> schedules the line <c>echo hi; demo_pause</c> over either console.
    /// </summary>
    public static string JoinTail(IReadOnlyList<string> argv, int first)
    {
        ArgumentNullException.ThrowIfNull(argv);
        if (first >= argv.Count) return "";
        System.Text.StringBuilder line = new();
        for (int i = Math.Max(0, first); i < argv.Count; i++)
        {
            if (line.Length > 0) line.Append(' ');
            line.Append(argv[i]);
        }
        return line.ToString();
    }

    private static IReplayTimeline? Timeline(IReplayTimeline? timeline, Action<string> print)
    {
        if (timeline is null)
            print("not playing a demo");
        return timeline;
    }

    private static bool StepLadder(IReplayTimeline? timeline, int direction, Action<string> print)
    {
        if (Timeline(timeline, print) is not { } tl) return true;
        bool wasPaused = tl.Paused;
        tl.SetSpeed(ReplaySpeedLadder.Next(tl.Speed, direction));
        if (wasPaused)
            tl.Paused = true; // the ladder changes the rate, not the pause state
        print($"demo speed {tl.Speed:0.##}×");
        return true;
    }
}
