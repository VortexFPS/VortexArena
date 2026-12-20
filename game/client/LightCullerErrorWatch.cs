using System;
using System.Text;
using System.Threading;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Math;

namespace VortexArena.Game.Client;

/// <summary>
/// Always-on watch for Godot's <c>ERROR: Condition "!res" is true. Returning: false</c> at
/// <c>RenderingLightCuller::prepare_camera</c> (rendering_light_culler.cpp:544): when the engine logs it, the
/// next frame lists every camera in the scene, with its viewport, projection and the same frustum-corner test
/// the light culler runs (<see cref="FrustumCornerCheck"/>), and gives any camera that fails the test the full
/// <see cref="FrustumProbe"/> report. The engine's message names no camera, and an hour of play with
/// <c>r_debug_frustum_probe 1</c> on 2026-12-20 saw no error at all, so this catches it in whatever session it
/// does happen in, without anyone having to switch a probe on first.
///
/// <para>How: a <see cref="Logger"/> registered with <see cref="OS.AddLogger"/>. Godot calls it from any thread
/// (this error comes from the render thread under thread_model=2), so the hook only counts matches and keeps
/// the first one's text, with no Godot calls; the camera walk happens here on the main thread, one frame after
/// the error. Cameras are read then, not at the moment of the error, so a camera that was degenerate for only
/// one frame can look fine in the report; the report says which frame it read them in. Only
/// <see cref="Logger._LogError"/> is overridden, so ordinary prints never cross into C#.</para>
///
/// <para>Throttled by <see cref="ErrorBurstThrottle"/>: full reports for the first <see cref="FullReports"/>
/// frames that saw new errors, then one count line every <see cref="SummaryEvery"/> errors. Per-frame cost when
/// nothing happened: one atomic read, no profiler scope; the report itself runs inside the
/// <c>lightcullerwatch</c> scope.</para>
/// </summary>
public partial class LightCullerErrorWatch : Node
{
    /// <summary>Frames with new errors that get a full camera listing.</summary>
    public const int FullReports = 5;

    /// <summary>After the full reports, one line per this many further errors.</summary>
    public const long SummaryEvery = 500;

    /// <summary>Cap on cameras listed per report; the rest are counted.</summary>
    private const int MaxCamerasListed = 32;

    private Hook? _hook;
    private readonly ErrorBurstThrottle _throttle = new(FullReports, SummaryEvery);
    private readonly System.Numerics.Vector3[] _normals = new System.Numerics.Vector3[6];
    private int _mainThreadId;

    public override void _EnterTree()
    {
        ProcessMode = ProcessModeEnum.Always;   // report during the pause menu too
        _mainThreadId = System.Environment.CurrentManagedThreadId;
        _hook = new Hook();
        OS.AddLogger(_hook);
    }

    public override void _ExitTree()
    {
        Hook? hook = _hook;
        if (hook is null) return;
        _hook = null;
        OS.RemoveLogger(hook);
        long total = Interlocked.Read(ref hook.Total);
        if (total > 0)
            GD.Print($"[lightculler] {total} prepare_camera error(s) this session");
        hook.Dispose();
    }

    public override void _Process(double delta)
    {
        Hook? hook = _hook;
        if (hook is null) return;
        long total = Interlocked.Read(ref hook.Total);
        if (total == _throttle.Seen) return;

        using var _prof = FrameProfiler.Scope("lightcullerwatch");
        long before = _throttle.Seen;
        string first = hook.TakeFirst() ?? "(no detail)";
        switch (_throttle.Next(total))
        {
            case ErrorBurstThrottle.Decision.Full:
                GD.Print(Report(total - before, total, first));
                break;
            case ErrorBurstThrottle.Decision.Summary:
                GD.Print($"[lightculler] {total} prepare_camera error(s) so far; latest: {first}");
                break;
        }
    }

    private string Report(long fresh, long total, string first)
    {
        var sb = new StringBuilder(1024);
        sb.Append("[lightculler] Godot logged ").Append(fresh).Append(" light-culler prepare_camera error(s) (")
          .Append(total).Append(" this session; report ").Append(_throttle.FullReports).Append(" of ")
          .Append(FullReports).Append("). First: ").Append(first)
          .Append(" (main thread is ").Append(_mainThreadId).Append(")\n");

        Godot.Collections.Array<Node> found = GetTree().Root.FindChildren("*", "Camera3D", true, false);
        sb.Append("  cameras at frame ").Append(Godot.Engine.GetProcessFrames()).Append(" (one frame after the error): ")
          .Append(found.Count).Append('\n');
        int listed = 0;
        foreach (Node n in found)
        {
            if (n is not Camera3D cam || !cam.IsInsideTree()) continue;
            if (listed++ >= MaxCamerasListed) continue;

            Godot.Collections.Array<Plane> planes = cam.GetFrustum();
            int corner = -1;
            float denom = 0f;
            if (planes.Count >= 6)
            {
                for (int i = 0; i < 6; i++)
                {
                    Vector3 nn = planes[i].Normal;
                    _normals[i] = new System.Numerics.Vector3(nn.X, nn.Y, nn.Z);
                }
                corner = FrustumCornerCheck.FirstDegenerateCorner(_normals, out denom);
            }

            Viewport vp = cam.GetViewport();
            sb.Append("  ").Append(cam.GetPath())
              .Append(cam.Current ? " CURRENT" : " -")
              .Append(" viewport=").Append(vp.GetPath()).Append(' ').Append(vp.GetVisibleRect().Size)
              .Append(" proj=").Append(cam.Projection)
              .Append(" fov=").Append(cam.Fov.ToString("0.###"))
              .Append(" near=").Append(cam.Near.ToString("G6"))
              .Append(" far=").Append(cam.Far.ToString("G6"))
              .Append(" frustum=")
              .Append(planes.Count < 6 ? "n/a" : corner < 0 ? "ok" : "NO " + FrustumCornerCheck.CornerName(corner) + " CORNER")
              .Append('\n');
            if (corner >= 0)
                sb.Append(FrustumProbe.Describe(cam, planes, corner, denom, 1, "[lightculler]")).Append('\n');
        }
        if (listed > MaxCamerasListed)
            sb.Append("  ... and ").Append(listed - MaxCamerasListed).Append(" more\n");
        return sb.ToString().TrimEnd('\n');
    }

    /// <summary>
    /// The registered logger. Runs on whatever thread logged the error, possibly several at once, so it touches
    /// no Godot API: an atomic count and, for the first match since the last report, a line of text.
    /// </summary>
    private sealed partial class Hook : Logger
    {
        public long Total;
        private string? _first;

        public string? TakeFirst() => Interlocked.Exchange(ref _first, null);

        public override void _LogError(string function, string file, int line, string code, string rationale,
            bool editorNotify, int errorType, Godot.Collections.Array<ScriptBacktrace> scriptBacktraces)
        {
            if (!LightCullerErrorMatch.IsPrepareCameraError(function, file)) return;
            Interlocked.Increment(ref Total);
            if (Volatile.Read(ref _first) is not null) return;
            string what = string.IsNullOrEmpty(rationale) ? code : rationale;
            Interlocked.CompareExchange(ref _first,
                $"{function} ({file}:{line}) \"{what}\" on managed thread {System.Environment.CurrentManagedThreadId}", null);
        }
    }
}
