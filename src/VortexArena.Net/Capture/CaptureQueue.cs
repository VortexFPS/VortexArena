using System.Globalization;
using VortexArena.Net.Replay;

namespace VortexArena.Net.Capture;

/// <summary>[T65] What the replay host knows when a <c>capture</c> command runs.</summary>
public readonly record struct CaptureConsoleContext(string Demo, double Playhead, double Duration, CaptureSettings Settings,
    string OutputDir);

/// <summary>
/// [T65] The console <c>capture</c> command set, Godot-free: a queue of clips of the demo being watched, built from
/// commands that work from the console, a cfg, an alias or a <c>demo_at</c> trigger, and handed to the capture
/// runner with <c>capture run</c>. Movie Maker cannot be switched on in a running game, so a clip dump is a job
/// file plus a separate headless runner that renders each clip in a fresh process (video-capture.md §3c is
/// replaced by this; see the spec's "Console clip dumps" note).
/// <code>
/// capture clip &lt;out&gt; &lt;a&gt;-&lt;b&gt; [opts]        a span of demo time (seconds or m:ss)
/// capture here &lt;out&gt; [before] [after] [opts]   around the playhead (defaults demo_bookmark_pre/post)
/// capture bookmark &lt;out&gt; &lt;id|#n|label&gt; [opts]
/// capture demo &lt;out&gt; [opts]               the whole demo
/// capture list | clear | remove &lt;n&gt; | run
/// opts: fps=N size=WxH format=avi|mp4|ogv view=&lt;view&gt; script=&lt;path.xgcs&gt; quality=Q hashes keepavi
/// </code>
/// </summary>
public sealed class CaptureQueue
{
    private readonly List<CaptureJob> _jobs = new();

    public IReadOnlyList<CaptureJob> Jobs => _jobs;

    public const string Usage =
        "capture clip <out> <a>-<b> | here <out> [before] [after] | bookmark <out> <id|#n|label> | demo <out> "
        + "[fps=N size=WxH format=avi|mp4|ogv view=<view> script=<path.xgcs> quality=Q hashes keepavi] | list | clear | remove <n> | run";

    /// <summary>Run one <c>capture …</c> line (<paramref name="args"/>[0] is "capture"). Returns the reply; sets
    /// <paramref name="run"/> when the caller should hand the queue to <see cref="StartRunner"/>.</summary>
    public string Execute(IReadOnlyList<string> args, in CaptureConsoleContext ctx, out bool run)
    {
        run = false;
        string verb = args.Count > 1 ? args[1].Trim().ToLowerInvariant() : "";
        switch (verb)
        {
            case "" or "help":
                return $"{Usage}\n{_jobs.Count} clip(s) queued";
            case "list":
                if (_jobs.Count == 0)
                    return "no clips queued";
                return string.Join('\n', _jobs.Select((j, i) => $"  {i + 1}. {Describe(j)}"));
            case "clear":
                int n = _jobs.Count;
                _jobs.Clear();
                return $"cleared {n} clip(s)";
            case "remove":
                if (args.Count < 3 || !int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out int idx)
                    || idx < 1 || idx > _jobs.Count)
                    return $"usage: capture remove <1..{_jobs.Count}>";
                _jobs.RemoveAt(idx - 1);
                return $"removed clip {idx}; {_jobs.Count} queued";
            case "run":
                if (_jobs.Count == 0)
                    return "no clips queued (capture clip|here|bookmark|demo <out> …)";
                run = true;
                return $"starting the capture runner for {_jobs.Count} clip(s)";
            case "clip" or "here" or "bookmark" or "demo":
                return Add(verb, args, ctx);
            default:
                return $"unknown capture command '{verb}'\n{Usage}";
        }
    }

    /// <summary>Keep the queue available for another <c>capture run</c> until a runner has taken it over.</summary>
    public string StartRunner(Func<IReadOnlyList<CaptureJob>, (bool Started, string Message)> launch)
    {
        var result = launch(_jobs);
        if (result.Started)
            _jobs.Clear();
        return result.Message;
    }

    private string Add(string verb, IReadOnlyList<string> args, in CaptureConsoleContext ctx)
    {
        if (string.IsNullOrWhiteSpace(ctx.Demo))
            return "capture: not playing a demo";
        if (args.Count < 3)
            return $"usage: {Usage}";
        string output = args[2];
        var positional = new List<string>();
        CaptureSettings s = ctx.Settings.AsDefaults();
        for (int i = 3; i < args.Count; i++)
        {
            string a = args[i];
            int eq = a.IndexOf('=');
            bool isOption = eq > 0 || a.Equals("hashes", StringComparison.OrdinalIgnoreCase)
                                   || a.Equals("keepavi", StringComparison.OrdinalIgnoreCase);
            if (!isOption)
            {
                positional.Add(a);
                continue;
            }
            if (!TryApplyOption(ref s, a, ctx.OutputDir, out string? optionError))
                return $"capture: {optionError}";
        }

        CaptureTimeRange? range = null;
        string? bookmark = null;
        switch (verb)
        {
            case "clip":
                if (positional.Count == 0)
                    return "usage: capture clip <out> <a>-<b> [opts]";
                string spec = positional.Count switch
                {
                    1 => positional[0],
                    2 => positional[0] + "-" + positional[1],
                    _ => "",
                };
                if (!CaptureTimeRange.TryParse(spec, out CaptureTimeRange r, out string? error))
                    return $"capture clip: {error}";
                range = r;
                break;
            case "here":
                double before = s.BookmarkPre, after = s.BookmarkPost;
                if (positional.Count > 0 && !TryNonNegative(positional[0], out before))
                    return "capture here: <before> is seconds (default demo_bookmark_pre)";
                if (positional.Count > 1 && !TryNonNegative(positional[1], out after))
                    return "capture here: <after> is seconds (default demo_bookmark_post)";
                double from = Math.Max(0, ctx.Playhead - before), to = Math.Min(ctx.Duration, ctx.Playhead + after);
                if (!(to > from))
                    return "capture here: the window around the playhead is empty";
                range = new CaptureTimeRange(from, to);
                break;
            case "bookmark":
                if (positional.Count != 1)
                    return "usage: capture bookmark <out> <id|#n|label>";
                bookmark = positional[0];
                break;
            case "demo":
                if (positional.Count != 0)
                    return "usage: capture demo <out> [opts]";
                break;
        }

        string resolved = Path.IsPathRooted(output) ? output : Path.Combine(ctx.OutputDir, output);
        var job = new CaptureJob
        {
            Demo = ctx.Demo,
            Output = Path.GetFullPath(resolved),
            Range = range,
            Bookmark = bookmark,
            Settings = s,
        };
        if (job.Validate() is { } problem)
            return $"capture: {problem}";
        string final = job.FinalPath;
        foreach (CaptureJob queued in _jobs)
            if (CaptureLaunch.OutputComparer.Equals(queued.FinalPath, final))
                return $"capture: duplicate output '{final}'";
        _jobs.Add(job);
        return $"queued clip {_jobs.Count}: {Describe(job)} (capture run to render)";
    }

    private static bool TryApplyOption(ref CaptureSettings s, string option, string baseDir, out string? error)
    {
        error = null;
        int eq = option.IndexOf('=');
        string key = (eq < 0 ? option : option[..eq]).Trim().ToLowerInvariant();
        string value = eq < 0 ? "" : option[(eq + 1)..].Trim();
        switch (key)
        {
            case "hashes":
                s = s with { Hashes = value is "" or "1" or "true" };
                return true;
            case "keepavi":
                s = s with { KeepAvi = value is "" or "1" or "true" };
                return true;
            case "fps":
                if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int fps))
                {
                    s = s with { Fps = fps };
                    return true;
                }
                error = $"fps '{value}' is not a whole number";
                return false;
            case "size":
                if (CaptureSize.TryParse(value, out CaptureSize size, out error))
                {
                    s = s with { Size = size };
                    return true;
                }
                return false;
            case "format":
                if (CaptureFormats.TryParse(value, out CaptureFormat f))
                {
                    s = s with { Format = f };
                    return true;
                }
                error = $"format '{value}' is not avi, mp4 or ogv";
                return false;
            case "view":
                if (CaptureView.TryParse(value, out CaptureView view, out error))
                {
                    s = s with
                    {
                        View = view.Kind == CaptureViewKind.Script
                            ? new CaptureView(CaptureViewKind.Script, Path.GetFullPath(Path.Combine(baseDir, view.Argument)))
                            : view,
                    };
                    return true;
                }
                return false;
            case "script":
                if (CaptureScriptPath.IsValid(value, out error))
                {
                    s = s with { View = new CaptureView(CaptureViewKind.Script, Path.GetFullPath(Path.Combine(baseDir, value))) };
                    return true;
                }
                return false;
            case "quality":
                if (float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float q))
                {
                    s = s with { Quality = q };
                    return true;
                }
                error = $"quality '{value}' is not a number";
                return false;
            default:
                error = $"unknown option '{key}' (fps size format view script quality hashes keepavi)";
                return false;
        }
    }

    private static bool TryNonNegative(string text, out double seconds)
        => ReplayCommandParsing.TryParseTriggerTime(text, out seconds);

    private static string Describe(CaptureJob j)
    {
        string what = j.Range is { } r
            ? $"{ReplayCommandParsing.FormatTime(r.Start)}-{ReplayCommandParsing.FormatTime(r.End)}"
            : j.Bookmark is { } b ? $"bookmark {b}" : "whole demo";
        return $"{Path.GetFileName(j.Output)} ← {what}, {j.Settings.Fps} fps, {j.Settings.Size}, view {j.Settings.View}";
    }
}
