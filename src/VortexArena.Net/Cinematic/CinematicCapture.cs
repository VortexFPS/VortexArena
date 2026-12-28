// Camera paths (T75) — the video-capture seam: `--capture-script <file.xgcs>` renders a script deterministically.
//
// Design note. T65 left CaptureCameraSeam.ScriptDirectorFactory for this work to fill (video-capture.md §11.4). The
// capture refuses any binding that is not CameraDirectorCore.CanEvaluateDeterministically — a time-pure director
// over a time-addressable sampler — because two renders of one script must be identical. The binding built here is
// exactly that: a ScriptedDirector (pure in demo time) over a DemoTimeEntitySampler, a private, time-addressable
// view of the same .xgd that carries the format-v3 recorded view angles (so a first-person Follow shot looks where
// the player looked). The director maps the camera host's clock (the snapshot stamp being drawn) back to the demo
// time that snapshot shows (DemoPlayback.DemoSecondsAtReplayTime), so the camera and the drawn models are on the
// same instant in every frame of the clip.
//
// Install runs at process start (Main), in the runner as well as the render child: the runner needs the span
// resolver (a script capture with no --capture-range covers the script, not the whole demo) and checks the factory
// is present before it spends a game-client launch on a script job.
using System;
using System.IO;
using VortexArena.Net.Capture;
using VortexArena.Net.Demo;

namespace VortexArena.Net.Cinematic;

/// <summary>[T75] Fills <see cref="CaptureCameraSeam"/> for camera-path scripts.</summary>
public static class CinematicCapture
{
    /// <summary>Assign the capture seam's script factory and span resolver. <paramref name="log"/> receives load
    /// errors and binding warnings (the render child prints them to its log).</summary>
    public static void Install(Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(log);
        CaptureCameraSeam.ScriptDirectorFactory = request => Bind(request, log);
        CaptureCameraSeam.ScriptSpanResolver = Span;
    }

    /// <summary>The demo-time span of the script at <paramref name="path"/>, or null (unreadable or empty).</summary>
    public static CaptureTimeRange? Span(string path)
    {
        CinematicLoadResult r = CinematicScriptIo.ReadFile(path);
        if (!r.Ok || r.Script!.Shots.Count == 0)
            return null;
        return new CaptureTimeRange(r.Script.StartTime, r.Script.EndTime);
    }

    /// <summary>The binding of a demo the native replay plays, as a script records it.</summary>
    public static CinematicDemoBinding BindingFor(string demoPath, DemoHeaderInfo header, double durationSeconds)
    {
        double rate = header.TickRate > 0 ? header.TickRate : 72.0;
        return new CinematicDemoBinding
        {
            File = Path.GetFileName(demoPath),
            Kind = "xgd",
            BuildParity = header.BuildParity,
            DurationSeconds = durationSeconds,
            DurationTicks = (long)Math.Round(durationSeconds * rate),
        };
    }

    /// <summary>
    /// Build the capture binding for <paramref name="request"/>, or null (with the reasons logged) when the script
    /// cannot be loaded. A request without a readable demo path still returns a director, over the live sampler,
    /// which the capture then refuses as non-deterministic — with the message saying why.
    /// </summary>
    public static CaptureScriptBinding? Bind(CaptureScriptRequest request, Action<string> log)
    {
        CinematicLoadResult r = CinematicScriptIo.ReadFile(request.ScriptPath);
        if (!r.Ok)
        {
            foreach (string e in r.Errors)
                log($"[capture] script {request.ScriptPath}: {e}");
            return null;
        }
        CinematicScript script = r.Script!;
        foreach (string w in r.Warnings)
            log($"[capture] script warning: {w}");
        if (script.Shots.Count == 0)
        {
            log($"[capture] script {request.ScriptPath} has no shots");
            return null;
        }

        var playback = request.Timeline as DemoPlayback;
        if (playback is not null && request.DemoPath.Length > 0)
            foreach (string w in CinematicScriptIo.CheckBinding(script, BindingFor(request.DemoPath, playback.Header, playback.Duration)))
                log($"[capture] script warning: {w}");

        var director = new ScriptedDirector(() => script)
        {
            DemoTimeOf = playback is null ? null : t => playback.DemoSecondsAtReplayTime((float)t),
        };
        if (request.DemoPath.Length == 0 || !File.Exists(request.DemoPath))
        {
            log("[capture] no demo file to sample camera subjects from; the script would follow the live view only");
            director.Environment = new CinematicEnvironment { MapId = DemoPlayback.RemapId };
            return new CaptureScriptBinding(director, null);
        }

        DemoTimeEntitySampler sampler;
        try
        {
            sampler = DemoTimeEntitySampler.Open(request.DemoPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            log($"[capture] could not open {request.DemoPath} for the script camera: {ex.Message}");
            return null;
        }
        // The sampler lives as long as the render child (it quits after the clip), so it is not disposed here.
        director.DemoSampler = sampler;
        director.Environment = new CinematicEnvironment { MapId = DemoPlayback.RemapId, TickSeconds = sampler.TickSeconds };
        log($"[capture] camera script '{CinematicScriptIo.Printable(script.Name)}': {script.Shots.Count} shot(s), "
            + $"{script.StartTime:0.###}-{script.EndTime:0.###}s");
        return new CaptureScriptBinding(director, sampler);
    }
}
