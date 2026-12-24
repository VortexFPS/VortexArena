using System.Diagnostics;
using System.Globalization;

namespace VortexArena.Net.Capture;

/// <summary>
/// [T65] What the runner needs from the outside world: starting processes and reading demos. Everything else
/// (paths, trimming, the transcode decision) is plain file I/O inside <see cref="CaptureBatchRunner"/>, so the
/// whole flow is tested with a fake host and real temporary files.
/// </summary>
public interface ICaptureRunnerHost
{
    /// <summary>Length of a demo in seconds, or an error (unreadable, an incompatible build).</summary>
    bool TryReadDemo(string demoPath, out double durationSeconds, out string? error);

    /// <summary>The demo's bookmarks (<see cref="DemoTrailerCaptureMarkers"/> in the game; the .xgb sidecar is T63).</summary>
    IReadOnlyList<CaptureMarker> LoadMarkers(string demoPath);

    /// <summary>Run the game binary with <paramref name="args"/> and wait at most <paramref name="timeout"/>; the exit
    /// code (−1 when it could not start, <see cref="CaptureBatchRunner.TimedOutExit"/> when it was stopped for
    /// running over the timeout, <see cref="CaptureBatchRunner.SilentExit"/> when it was stopped for printing nothing
    /// for <see cref="CaptureWatchdog.SilenceLimitSeconds"/>).</summary>
    int RunRenderChild(IReadOnlyList<string> args, IReadOnlyDictionary<string, string> environment, TimeSpan timeout,
        Action<string> log);

    /// <summary>Run ffmpeg and wait; the exit code (−1 when it could not start).</summary>
    int RunFfmpeg(string executable, IReadOnlyList<string> args, Action<string> log);

    /// <summary>The located ffmpeg for a configured name/path, or null.</summary>
    string? LocateFfmpeg(string configured);
}

/// <summary>
/// [T65] The capture runner (video-capture.md §3a/§3b): for each job, resolve its window, launch one render child
/// with Movie Maker on, map the child's reported frames onto the movie, cut the clip out of it, then transcode
/// it when a compressed format was asked for and ffmpeg exists. Jobs run one after another (one game client at a
/// time). A failed job does not stop the batch; the exit code says whether every job succeeded.
/// </summary>
public sealed class CaptureBatchRunner
{
    /// <summary>The exit code a host reports for a render child it stopped at the runner's backstop limit
    /// (<see cref="CaptureWatchdog.ChildWallLimitSeconds"/>).</summary>
    public const int TimedOutExit = -2;

    /// <summary>[T65] The exit code a host reports for a render child it stopped because it went silent (no output,
    /// not even its heartbeat, for <see cref="CaptureWatchdog.SilenceLimitSeconds"/>: a frozen main loop).</summary>
    public const int SilentExit = -3;

    private readonly ICaptureRunnerHost _host;
    private readonly Action<string> _log;

    public CaptureBatchRunner(ICaptureRunnerHost host, Action<string> log)
    {
        _host = host;
        _log = log;
    }

    /// <summary>The parent's arguments, for the child's allow-listed passthrough (<see cref="CaptureLaunch.Passthrough"/>).</summary>
    public IReadOnlyList<string> ParentArgs { get; init; } = Array.Empty<string>();

    /// <summary>The project folder when running from the editor binary; null for an exported build.</summary>
    public string? ProjectPath { get; init; }

    /// <summary>Set from another thread to stop between jobs (the window was closed, the runner is quitting).</summary>
    public volatile bool CancelRequested;

    /// <summary>Per-job outcome, in order.</summary>
    public List<(CaptureJob Job, bool Ok, string Message)> Outcomes { get; } = new();

    /// <summary>Run every job; 0 when all succeeded, 1 otherwise.</summary>
    public int Run(IReadOnlyList<CaptureJob> jobs)
    {
        // Reserve every final path before rendering: even a fallback AVI must not take a later job's name.
        if (CaptureLaunch.CheckOutputs(jobs, out HashSet<string> outputs) is { } conflict)
        {
            foreach (CaptureJob job in jobs)
                Outcomes.Add((job, false, conflict));
            _log($"[capture] FAILED: {conflict}");
            return 1;
        }
        for (int i = 0; i < jobs.Count; i++)
        {
            if (CancelRequested)
            {
                Outcomes.Add((jobs[i], false, "cancelled"));
                continue;
            }
            string tag = $"[capture {i + 1}/{jobs.Count}]";
            bool ok;
            string message;
            try
            {
                (ok, message) = RunOne(jobs[i], tag, outputs);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                           or ArgumentException)
            {
                (ok, message) = (false, ex.Message);
            }
            Outcomes.Add((jobs[i], ok, message));
            _log($"{tag} {(ok ? "done" : "FAILED")}: {message}");
        }
        int failed = Outcomes.Count(o => !o.Ok);
        _log(failed == 0
            ? $"[capture] all {Outcomes.Count} clip(s) written"
            : $"[capture] {failed} of {Outcomes.Count} clip(s) failed");
        return failed == 0 ? 0 : 1;
    }

    private (bool Ok, string Message) RunOne(CaptureJob job, string tag, HashSet<string> outputs)
    {
        if (job.Validate() is { } invalid)
            return (false, invalid);
        if (!File.Exists(job.Demo))
            return (false, $"demo '{job.Demo}' not found");
        if (!_host.TryReadDemo(job.Demo, out double duration, out string? demoError))
            return (false, demoError ?? "unreadable demo");
        CaptureSettings s = job.Settings;
        if (s.View.Kind == CaptureViewKind.Script && !File.Exists(s.View.Argument))
            return (false, $"capture script '{s.View.Argument}' not found");
        // Refuse here rather than in the child: the child would cost a full game-client launch and a map load
        // before ApplyCaptureView reached the same answer.
        if (s.View.Kind == CaptureViewKind.Script && CaptureCameraSeam.ScriptDirectorFactory is null)
            return (false, CaptureCameraSeam.ScriptsUnavailable);
        IReadOnlyList<CaptureMarker> markers = job.Bookmark is null ? Array.Empty<CaptureMarker>() : _host.LoadMarkers(job.Demo);
        // [T75] A script with no range or bookmark renders the script, not the whole demo (video-capture.md §11.4).
        CaptureTimeRange? range = job.Range;
        if (range is null && job.Bookmark is null && s.View.Kind == CaptureViewKind.Script
            && CaptureCameraSeam.ScriptSpanResolver?.Invoke(s.View.Argument) is { } span)
        {
            range = span;
            _log($"{tag} the script covers {span.Start:0.###}-{span.End:0.###}s; capturing that");
        }
        if (!CaptureWindow.Resolve(range, job.Bookmark, duration, markers, s.BookmarkPre, s.BookmarkPost,
                out CaptureTimeRange window, out string? windowError))
        {
            if (job.Bookmark is not null && markers.Count == 0)
                windowError += " (bookmarks come from the demo's format v3 marker trailer: demo_bookmark while recording; "
                               + "a v2 or crash-truncated demo has none, and the .xgb sidecar is not implemented yet)";
            return (false, windowError!);
        }

        CaptureFormat format = job.Format;
        CaptureFiles files = CaptureLaunch.FilesFor(job.Output, format);
        Directory.CreateDirectory(Path.GetDirectoryName(files.Final) ?? ".");

        var renderJob = new CaptureRenderJob
        {
            Demo = job.Demo,
            Start = window.Start,
            End = window.End,
            Fps = s.Fps,
            View = s.View,
            WarmupFrames = s.WarmupFrames,
            PrerollSeconds = s.PrerollSeconds,
            ResultPath = files.Result,
        };
        File.WriteAllText(files.Job, renderJob.ToJson());
        _log($"{tag} {Path.GetFileName(job.Demo)} {CaptureTrim.Describe(window, s.Fps)} view {s.View} -> {files.Final}");

        List<string> args = CaptureLaunch.RenderChildArgs(ParentArgs, ProjectPath, job.Demo, files.RawAvi, s.Fps, s.Size, files.Job);
        var limit = TimeSpan.FromSeconds(CaptureWatchdog.ChildWallLimitSeconds(window, s.Fps, s.WarmupFrames, s.PrerollSeconds, renderJob.Rehearse));
        var watch = Stopwatch.StartNew();
        int exit = _host.RunRenderChild(args, CaptureLaunch.ChildEnvironment, limit, line => _log($"{tag}   {line}"));
        watch.Stop();
        if (exit == TimedOutExit)
            return (false, $"the render child ran past the {limit.TotalMinutes:0.#} min limit and was stopped "
                           + $"(raw movie kept: {files.RawAvi}; job: {files.Job})");
        if (exit == SilentExit)
            return (false, $"the render child printed nothing for {CaptureWatchdog.SilenceLimitSeconds:0} s (a frozen main "
                           + $"loop?) and was stopped (raw movie kept: {files.RawAvi}; job: {files.Job})");

        string? resultJson = File.Exists(files.Result) ? File.ReadAllText(files.Result) : null;
        if (resultJson is null || !CaptureRenderResult.TryParse(resultJson, out CaptureRenderResult result))
            return (false, $"the render child exited with code {exit} and left no result (raw movie kept: {files.RawAvi}; job: {files.Job})");
        if (!result.Ok)
        {
            TryDelete(files.RawAvi);
            return (false, $"render failed: {result.Error}");
        }
        if (!File.Exists(files.RawAvi))
            return (false, $"the render child reported success but wrote no movie at {files.RawAvi} (was it started with --write-movie?)");

        AviClip.Result clip;
        try
        {
            clip = AviClip.TrimCapture(files.RawAvi, files.ClipAvi, result, s.Size, s.Hashes, out long offset);
            if (offset != 0)
                _log($"{tag} note: movie frame numbering is offset by {offset} from the engine's frame counter (calibrated from the quit frame)");
        }
        catch (InvalidDataException ex)
        {
            return (false, $"{ex.Message} (raw movie kept: {files.RawAvi})");
        }
        TryDelete(files.RawAvi);
        TryDelete(files.Job);
        TryDelete(files.Result);
        string rendered = string.Create(CultureInfo.InvariantCulture,
            $"{clip.KeptFrames} frames in {watch.Elapsed.TotalSeconds:0.0}s wall");

        string KeepFallback() => KeepAvi(files, outputs, s.Hashes ? AviClip.FormatHashes(clip.Hashes) : null);

        string note = "";
        if (format == CaptureFormat.Avi)
            File.Move(files.ClipAvi, files.Final, overwrite: true);
        else if (_host.LocateFfmpeg(s.Ffmpeg) is not { } ffmpeg)
        {
            string avi = KeepFallback();
            _log($"{tag} {FfmpegCommand.MissingNote(format, s.Ffmpeg, avi)}");
            return (true, $"{avi} ({rendered}); AVI kept, no ffmpeg");
        }
        else
        {
            string encoded = Path.ChangeExtension(files.ClipAvi, CaptureFormats.Extension(format));
            IReadOnlyList<string> ffArgs = FfmpegCommand.Build(format, files.ClipAvi, encoded, s.Quality);
            int ffExit = _host.RunFfmpeg(ffmpeg, ffArgs, line => _log($"{tag}   ffmpeg: {line}"));
            if (ffExit != 0 || !File.Exists(encoded))
            {
                TryDelete(encoded);
                return (false, $"ffmpeg exited with code {ffExit}; the clip is kept as {KeepFallback()}");
            }
            File.Move(encoded, files.Final, overwrite: true);
            if (s.KeepAvi)
                note = $"; AVI kept at {KeepAvi(files, outputs)}";
            else
                TryDelete(files.ClipAvi);
        }
        if (s.Hashes)
            File.WriteAllText(files.Hashes, AviClip.FormatHashes(clip.Hashes));
        return (true, $"{files.Final} ({rendered}){note}");
    }

    // Only an explicitly requested final can replace an existing file. For a secondary or fallback
    // AVI, publish under the first free sibling name, without a check-then-overwrite race.
    private static string KeepAvi(CaptureFiles files, HashSet<string> outputs, string? hashes = null)
    {
        string stem = Path.ChangeExtension(files.Final, null);
        for (int i = 1; ; i++)
        {
            string path = i == 1 ? stem + ".avi" : $"{stem}_{i}.avi";
            if (outputs.Contains(path) || Path.Exists(path))
                continue;

            // Claim the sidecar before publishing the AVI. An old sidecar can outlive its movie.
            FileStream? sidecar = null;
            if (hashes is not null)
            {
                string hashPath = (files with { Final = path }).Hashes;
                try
                {
                    sidecar = File.Open(hashPath, FileMode.CreateNew, FileAccess.Write);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && Path.Exists(hashPath))
                {
                    continue;
                }
            }
            try
            {
                File.Move(files.ClipAvi, path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // If another writer won the AVI name, release only our own reservation and try the next pair.
                if (sidecar is not null)
                {
                    sidecar.Dispose();
                    File.Delete(sidecar.Name);
                }
                if (Path.Exists(path))
                    continue;
                throw;
            }
            if (sidecar is not null)
            {
                using var writer = new StreamWriter(sidecar);
                writer.Write(hashes);
            }
            return path;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Failure to clean up a working file is not worth failing a finished clip for.
        }
    }
}

/// <summary>
/// [T65] The real <see cref="ICaptureRunnerHost"/> process half: starts the game binary and ffmpeg with argument
/// lists (no shell, so no quoting bugs), streams their output into the log, and waits. The demo half is supplied
/// by the caller (the Godot side checks build parity, which lives in the game assembly).
/// </summary>
public sealed class ProcessCaptureRunnerHost : ICaptureRunnerHost
{
    private readonly string _executable;
    private readonly Func<string, (bool Ok, double Duration, string? Error)> _readDemo;
    private readonly ICaptureMarkerSource _markers;

    public ProcessCaptureRunnerHost(string executable, Func<string, (bool Ok, double Duration, string? Error)> readDemo,
        ICaptureMarkerSource? markers = null)
    {
        _executable = executable;
        _readDemo = readDemo;
        _markers = markers ?? NoCaptureMarkers.Instance;
    }

    /// <summary>The child currently running, so a quitting runner can stop it rather than orphan a game window.</summary>
    public Process? Current { get; private set; }

    public bool TryReadDemo(string demoPath, out double durationSeconds, out string? error)
    {
        (bool ok, double duration, string? e) = _readDemo(demoPath);
        durationSeconds = duration;
        error = e;
        return ok;
    }

    public IReadOnlyList<CaptureMarker> LoadMarkers(string demoPath) => _markers.Load(demoPath);

    public int RunRenderChild(IReadOnlyList<string> args, IReadOnlyDictionary<string, string> environment, TimeSpan timeout,
        Action<string> log)
        => Run(_executable, args, environment, timeout, log, watchSilence: true);

    public int RunFfmpeg(string executable, IReadOnlyList<string> args, Action<string> log)
        => Run(executable, args, null, Timeout.InfiniteTimeSpan, log, watchSilence: false);

    public string? LocateFfmpeg(string configured)
        => FfmpegCommand.Locate(configured, Environment.GetEnvironmentVariable("PATH"), OperatingSystem.IsWindows(), File.Exists);

    private int Run(string exe, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? env, TimeSpan timeout,
        Action<string> log, bool watchSilence)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (string a in args)
            psi.ArgumentList.Add(a);
        if (env is not null)
            foreach (var (k, v) in env)
                psi.Environment[k] = v;
        try
        {
            using Process p = new() { StartInfo = psi };
            // [T65] The last output, for the silence watchdog (the render child prints a heartbeat).
            var clock = Stopwatch.StartNew();
            long lastOutputTicks = 0;
            void Heard() => Interlocked.Exchange(ref lastOutputTicks, clock.ElapsedTicks);
            p.OutputDataReceived += (_, e) => { if (e.Data is { Length: > 0 } line) { Heard(); log(line); } };
            p.ErrorDataReceived += (_, e) => { if (e.Data is { Length: > 0 } line) { Heard(); log(line); } };
            if (!p.Start())
                return -1;
            Current = p;
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            bool exited = false, silent = false;
            while (!exited)
            {
                TimeSpan left = timeout == Timeout.InfiniteTimeSpan ? TimeSpan.FromSeconds(1) : timeout - clock.Elapsed;
                if (left <= TimeSpan.Zero)
                    break;
                exited = p.WaitForExit(left < TimeSpan.FromSeconds(1) ? left : TimeSpan.FromSeconds(1));
                double last = Interlocked.Read(ref lastOutputTicks) / (double)Stopwatch.Frequency;
                if (!exited && watchSilence && CaptureWatchdog.IsSilent(clock.Elapsed.TotalSeconds, last))
                {
                    silent = true;
                    break;
                }
            }
            if (!exited)
            {
                // The backstops: a child whose own watchdog could not fire (a frozen main loop goes silent; anything
                // else runs out the wall limit). Stop it and its children rather than let Movie Maker keep writing,
                // and leave the runner free for the next job.
                log(silent
                    ? $"{Path.GetFileName(exe)} printed nothing for {CaptureWatchdog.SilenceLimitSeconds:0} s; stopping it"
                    : $"{Path.GetFileName(exe)} ran past {timeout.TotalSeconds:0} s; stopping it");
                try
                {
                    p.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // It exited between the timeout and the kill.
                }
                p.WaitForExit();
                Current = null;
                return silent ? CaptureBatchRunner.SilentExit : CaptureBatchRunner.TimedOutExit;
            }
            p.WaitForExit(); // flush the redirected output
            Current = null;
            return p.ExitCode;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            log($"could not start {exe}: {ex.Message}");
            Current = null;
            return -1;
        }
    }
}
