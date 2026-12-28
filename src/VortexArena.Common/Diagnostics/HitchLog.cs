using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using VortexArena.Common.Services;

namespace VortexArena.Common.Diagnostics;

/// <summary>
/// Canonical cvar names, defaults, bounds, and registration for the frame profiler and quiet hitch logger.
/// Kept in <c>VortexArena.Common</c> so unit tests and Developer Settings share a single source of truth.
/// </summary>
public static class HitchProfilerCvars
{
    public const string FrameProfiler = "cl_frameprofiler";
    public const string Expanded = "cl_frameprofiler_expanded";
    public const string HitchMs = "cl_frameprofiler_hitchms";
    public const string HitchFactor = "cl_frameprofiler_hitch_factor";
    public const string HitchWindow = "cl_frameprofiler_hitch_window";
    public const string Watchdog = "cl_frameprofiler_watchdog";
    public const string Alert = "cl_frameprofiler_alert";
    public const string RenderTime = "cl_frameprofiler_rendertime";
    public const string Dump = "cl_frameprofiler_dump";
    public const string HitchDetect = "prof_hitch_detect";
    public const string HitchLog = "prof_hitch_log";
    public const string HitchConsole = "prof_hitch_console";

    public const double DefaultHitchMs = 12.0;
    public const double DefaultHitchFactor = 1.8;
    public const double DefaultHitchWindowSeconds = 1.0;

    /// <summary>Register every frame-profiler and hitch-logging cvar with its default, save flag, and help text.</summary>
    public static void RegisterDefaults(ICvarService cvars)
    {
        if (cvars is null)
            return;

        const CvarFlags save = CvarFlags.Save;
        cvars.Register(FrameProfiler, "0", save,
            "frame profiler overlay and session CSV recording: 0 = off, 1 = overlay + log, 2 = overlay + verbose stream events");
        cvars.Register(Expanded, "0", save,
            "expand the live per-scope timing list under the frame profiler overlay (also toggled with Ctrl+F11)");
        cvars.Register(HitchMs, "12", save,
            "minimum frame duration in milliseconds before a frame can be classified as a hitch (default 12)");
        cvars.Register(HitchFactor, "1.8", save,
            "frame time multiplier above the rolling median required to classify a frame as a hitch (default 1.8)");
        cvars.Register(HitchWindow, "1.0", save,
            "seconds within which consecutive hitches of the same class collapse into a single summary run (default 1.0)");
        cvars.Register(Watchdog, "1", save,
            "run the background sampling watchdog thread to attribute stalls inside unscoped code (default 1)");
        cvars.Register(Alert, "0", save,
            "flash an on-screen HITCH marker over the profiler graph when a severe hitch occurs");
        cvars.Register(RenderTime, "0", save,
            "measure render-thread CPU and GPU timings per frame (syncs the render thread twice per frame; enable for GPU/present attribution)");
        cvars.Register(Dump, "0", CvarFlags.None,
            "transient trigger: set to 1 to dump the 240-frame forensic ring buffer to frameprofile_ring.csv");
        cvars.Register(HitchDetect, "1", save,
            "enable hitch detection (works passively at low overhead even while the profiler overlay is off)");
        cvars.Register(HitchLog, "1", save,
            "record structured hitch events quietly to <userdir>/logs/hitches-latest.jsonl and per-session JSONL");
        cvars.Register(HitchConsole, "0", save,
            "emit [hitch] lines to the in-game console (0 = quiet file-only recording, 1 = also print to console)");
    }

    public static double ReadHitchFloorMs(ICvarService? cvars)
    {
        if (cvars is null)
            return DefaultHitchMs;
        float v = cvars.GetFloat(HitchMs);
        return v > 0f ? System.Math.Clamp(v, 1.0, 1000.0) : DefaultHitchMs;
    }

    public static double ReadHitchFactor(ICvarService? cvars)
    {
        if (cvars is null)
            return DefaultHitchFactor;
        float v = cvars.GetFloat(HitchFactor);
        return v > 1.0f ? System.Math.Clamp(v, 1.05, 10.0) : DefaultHitchFactor;
    }

    public static double ReadHitchWindowSeconds(ICvarService? cvars)
    {
        if (cvars is null)
            return DefaultHitchWindowSeconds;
        float v = cvars.GetFloat(HitchWindow);
        return v > 0f ? System.Math.Clamp(v, 0.1, 30.0) : DefaultHitchWindowSeconds;
    }

    public static bool IsHitchDetectEnabled(ICvarService? cvars)
        => cvars is null || !cvars.Has(HitchDetect) || cvars.GetFloat(HitchDetect) != 0f;

    public static bool IsHitchLogEnabled(ICvarService? cvars)
        => cvars is null || !cvars.Has(HitchLog) || cvars.GetFloat(HitchLog) != 0f;

    public static bool IsHitchConsoleEnabled(ICvarService? cvars)
        => cvars is not null && cvars.GetFloat(HitchConsole) != 0f;

    /// <summary>Evaluate whether a frame duration qualifies as a hitch under the configured floor and median multiplier.</summary>
    public static bool IsHitchFrame(double frameMs, double medianMs, double floorMs, double factor)
        => frameMs > floorMs && frameMs > System.Math.Max(0.1, medianMs) * factor;
}

/// <summary>One top profiler scope captured on a hitch frame.</summary>
public readonly record struct HitchScopeEntry(string Name, double Ms, double SelfMs, long AllocBytes);

/// <summary>Optional match context attached to quiet hitch logs so agents can immediately see where a hitch occurred.</summary>
public readonly record struct HitchMatchContext(string Map, string Gametype, int Players);

/// <summary>
/// Machine-readable hitch record written as a single JSONL line to <c>&lt;userdir&gt;/logs/hitches-latest.jsonl</c>
/// and <c>&lt;userdir&gt;/logs/hitches-&lt;stem&gt;.jsonl</c>.
/// </summary>
public sealed class HitchRecord
{
    public DateTime TimestampUtc { get; init; }
    public double SessionSeconds { get; init; }
    public ulong FrameId { get; init; }
    public double Ms { get; init; }
    public double MedianMs { get; init; }
    public double Multiplier { get; init; }
    public int DroppedFrames { get; init; }
    public string HitchClass { get; init; } = "MIXED";
    public bool Recovery { get; init; }
    public string Reason { get; init; } = "";
    public double ProcMs { get; init; }
    public double RcpuMs { get; init; }
    public double GpuMs { get; init; }
    public double RestMs { get; init; }
    public double LateMs { get; init; }
    public long AllocBytes { get; init; }
    public int Gc0 { get; init; }
    public int Gc1 { get; init; }
    public int Gc2 { get; init; }
    public double GcPauseMs { get; init; }
    public double DrawCalls { get; init; }
    public long PipeCompiles { get; init; }
    public long PipeSurface { get; init; }
    public long PipeDraw { get; init; }
    public string? WatchdogPhase { get; init; }
    public int WatchdogSamples { get; init; }
    public int WatchdogTotal { get; init; }
    public string Map { get; init; } = "";
    public string Gametype { get; init; } = "";
    public int Players { get; init; }
    public bool DebugBuild { get; init; }
    public bool PassiveMode { get; init; }
    public IReadOnlyList<HitchScopeEntry> TopScopes { get; init; } = Array.Empty<HitchScopeEntry>();

    /// <summary>Serialize this record into a compact single-line JSON object suitable for JSONL logs.</summary>
    public string ToJsonLine()
    {
        using var ms = new MemoryStream(512);
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("ts_utc", TimestampUtc.ToString("O", CultureInfo.InvariantCulture));
            w.WriteNumber("session_s", System.Math.Round(SessionSeconds, 3));
            w.WriteNumber("frame", FrameId);
            w.WriteNumber("ms", System.Math.Round(Ms, 2));
            w.WriteNumber("median_ms", System.Math.Round(MedianMs, 2));
            w.WriteNumber("multiplier", System.Math.Round(Multiplier, 2));
            w.WriteNumber("dropped_frames", DroppedFrames);
            w.WriteString("hitch_class", HitchClass);
            w.WriteBoolean("recovery", Recovery);
            w.WriteString("reason", Reason);
            w.WriteNumber("proc_ms", System.Math.Round(ProcMs, 2));
            w.WriteNumber("rcpu_ms", System.Math.Round(RcpuMs, 2));
            w.WriteNumber("gpu_ms", System.Math.Round(GpuMs, 2));
            w.WriteNumber("rest_ms", System.Math.Round(RestMs, 2));
            w.WriteNumber("late_ms", System.Math.Round(LateMs, 2));
            w.WriteNumber("alloc_bytes", AllocBytes);
            w.WriteNumber("gc0", Gc0);
            w.WriteNumber("gc1", Gc1);
            w.WriteNumber("gc2", Gc2);
            w.WriteNumber("gc_pause_ms", System.Math.Round(GcPauseMs, 2));
            w.WriteNumber("draw_calls", System.Math.Round(DrawCalls, 0));
            w.WriteNumber("pipe_compiles", PipeCompiles);
            w.WriteNumber("pipe_surface", PipeSurface);
            w.WriteNumber("pipe_draw", PipeDraw);
            if (!string.IsNullOrEmpty(WatchdogPhase))
            {
                w.WriteString("watchdog_phase", WatchdogPhase);
                w.WriteNumber("watchdog_samples", WatchdogSamples);
                w.WriteNumber("watchdog_total", WatchdogTotal);
            }
            if (!string.IsNullOrEmpty(Map))
                w.WriteString("map", Map);
            if (!string.IsNullOrEmpty(Gametype))
                w.WriteString("gametype", Gametype);
            if (Players > 0)
                w.WriteNumber("players", Players);
            w.WriteBoolean("debug_build", DebugBuild);
            if (PassiveMode)
                w.WriteBoolean("passive_mode", true);
            w.WriteStartArray("top_scopes");
            for (int i = 0; i < TopScopes.Count; i++)
            {
                HitchScopeEntry s = TopScopes[i];
                w.WriteStartObject();
                w.WriteString("name", s.Name);
                w.WriteNumber("ms", System.Math.Round(s.Ms, 2));
                w.WriteNumber("self_ms", System.Math.Round(s.SelfMs, 2));
                w.WriteNumber("alloc_bytes", s.AllocBytes);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }
}

/// <summary>
/// Quiet structured hitch log writer for agents and offline performance triage.
/// Writes JSONL records to both:
/// <list type="bullet">
///   <item><c>&lt;logsDir&gt;/hitches-latest.jsonl</c> (stable path for the most recent / current run)</item>
///   <item><c>&lt;logsDir&gt;/hitches-&lt;stem&gt;.jsonl</c> (per-session archive, pruned to newest 50)</item>
/// </list>
/// and maintains a compact <c>&lt;logsDir&gt;/hitches-latest-summary.json</c> summary file so any agent can
/// inspect hitch counts, classes, worst frames, and active session paths in a single read without enabling
/// console spam.
/// </summary>
public sealed class HitchLogWriter : IDisposable
{
    public const string LatestJsonlFileName = "hitches-latest.jsonl";
    public const string LatestSummaryFileName = "hitches-latest-summary.json";
    public const int DefaultKeepSessions = 50;

    private readonly object _gate = new();
    private StreamWriter? _sessionWriter;
    private StreamWriter? _latestWriter;
    private string _logsDir = "";
    private string _sessionStem = "";
    private string _sessionJsonlPath = "";
    private string _latestJsonlPath = "";
    private string _summaryPath = "";
    private DateTime _startedUtc;
    private int _pid;
    private bool _debugBuild;
    private long _totalHitches;
    private long _primaryHitches;
    private long _recoveryHitches;
    private double _worstMs;
    private string _lastSummary = "";
    private string _lastMap = "";
    private string _lastGametype = "";
    private readonly Dictionary<string, long> _byClass = new(StringComparer.Ordinal);
    private bool _started;

    public bool Active => _started;
    public string SessionJsonlPath => _sessionJsonlPath;
    public string LatestJsonlPath => _latestJsonlPath;
    public string SummaryPath => _summaryPath;
    public long TotalHitches { get { lock (_gate) return _totalHitches; } }

    /// <summary>
    /// Open per-session and latest JSONL hitch logs under <paramref name="logsDir"/> and write an initial
    /// summary file. Safe to call multiple times (no-op once active).
    /// </summary>
    public bool Start(string logsDir, DateTime launchWall, int processId, bool debugBuild, int keepSessions = DefaultKeepSessions)
    {
        lock (_gate)
        {
            if (_started)
                return true;
            if (string.IsNullOrWhiteSpace(logsDir))
                return false;

            try
            {
                Directory.CreateDirectory(logsDir);
                _logsDir = logsDir;
                _startedUtc = launchWall.ToUniversalTime();
                _pid = processId;
                _debugBuild = debugBuild;
                _sessionStem = SessionLogNaming.BuildStem(launchWall, processId);
                _sessionJsonlPath = Path.Combine(logsDir, $"hitches-{_sessionStem}.jsonl");
                _latestJsonlPath = Path.Combine(logsDir, LatestJsonlFileName);
                _summaryPath = Path.Combine(logsDir, LatestSummaryFileName);

                var utf8 = new UTF8Encoding(false);
                _sessionWriter = new StreamWriter(
                    new FileStream(_sessionJsonlPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), utf8);
                _latestWriter = new StreamWriter(
                    new FileStream(_latestJsonlPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), utf8);

                _totalHitches = 0;
                _primaryHitches = 0;
                _recoveryHitches = 0;
                _worstMs = 0.0;
                _lastSummary = "";
                _lastMap = "";
                _lastGametype = "";
                _byClass.Clear();
                _started = true;

                PruneOldHitchLogsLocked(keepSessions);
                WriteSummaryLocked();
                return true;
            }
            catch
            {
                CloseWritersLocked();
                _started = false;
                return false;
            }
        }
    }

    /// <summary>Append a structured hitch record to the session and latest JSONL files and update summary stats.</summary>
    public void Record(HitchRecord record, bool flushNow = false)
    {
        if (record is null)
            return;

        string jsonLine = record.ToJsonLine();
        lock (_gate)
        {
            if (!_started)
                return;

            try
            {
                _sessionWriter?.WriteLine(jsonLine);
                _latestWriter?.WriteLine(jsonLine);

                _totalHitches++;
                if (record.Recovery)
                {
                    _recoveryHitches++;
                }
                else
                {
                    _primaryHitches++;
                    _byClass.TryGetValue(record.HitchClass, out long c);
                    _byClass[record.HitchClass] = c + 1;
                }
                if (record.Ms > _worstMs)
                    _worstMs = record.Ms;
                if (!string.IsNullOrEmpty(record.Map))
                    _lastMap = record.Map;
                if (!string.IsNullOrEmpty(record.Gametype))
                    _lastGametype = record.Gametype;
                _lastSummary = $"{record.Ms:0.0}ms {record.HitchClass} ({record.Reason})";

                if (flushNow)
                {
                    _sessionWriter?.Flush();
                    _latestWriter?.Flush();
                    WriteSummaryLocked();
                }
            }
            catch
            {
                // Best-effort diagnostics: never throw onto the game loop.
            }
        }
    }

    /// <summary>Flush both JSONL writers and refresh <c>hitches-latest-summary.json</c>.</summary>
    public void Flush()
    {
        lock (_gate)
        {
            if (!_started)
                return;
            try
            {
                _sessionWriter?.Flush();
                _latestWriter?.Flush();
                WriteSummaryLocked();
            }
            catch
            {
                // Best-effort flush.
            }
        }
    }

    /// <summary>Flush and close all open hitch log streams.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            if (!_started)
                return;
            try
            {
                _sessionWriter?.Flush();
                _latestWriter?.Flush();
                WriteSummaryLocked();
            }
            catch
            {
                // Best-effort shutdown flush.
            }
            CloseWritersLocked();
            _started = false;
        }
    }

    public void Dispose() => Stop();

    /// <summary>
    /// Route a hitch event according to <paramref name="cvars"/>: writes quietly to <see cref="HitchLogWriter"/>
    /// when <c>prof_hitch_log != 0</c>, and emits <paramref name="consoleLine"/> to <paramref name="consoleSink"/>
    /// ONLY when <c>prof_hitch_console != 0</c>.
    /// </summary>
    public void Dispatch(ICvarService? cvars, HitchRecord record, string consoleLine, Action<string>? consoleSink, bool flushNow = false)
    {
        if (HitchProfilerCvars.IsHitchLogEnabled(cvars))
            Record(record, flushNow);
        if (HitchProfilerCvars.IsHitchConsoleEnabled(cvars) && !string.IsNullOrEmpty(consoleLine))
            consoleSink?.Invoke(consoleLine);
    }

    /// <summary>Select oldest <c>hitches-session-*.jsonl</c> files beyond <paramref name="keepSessions"/> for pruning.</summary>
    public static IReadOnlyList<string> SelectHitchFilesToPrune(IEnumerable<string> filePaths, int keepSessions)
    {
        if (keepSessions < 0)
            keepSessions = 0;

        var sorted = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string path in filePaths)
        {
            string name = Path.GetFileName(path);
            if (!name.StartsWith("hitches-session-", StringComparison.Ordinal) ||
                !name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
                continue;
            sorted.Add(path);
        }

        if (sorted.Count <= keepSessions)
            return Array.Empty<string>();

        int toDelete = sorted.Count - keepSessions;
        var result = new List<string>(toDelete);
        foreach (string p in sorted)
        {
            if (result.Count >= toDelete)
                break;
            result.Add(p);
        }
        return result;
    }

    private void PruneOldHitchLogsLocked(int keepSessions)
    {
        try
        {
            IReadOnlyList<string> stale = SelectHitchFilesToPrune(
                Directory.EnumerateFiles(_logsDir, "hitches-session-*.jsonl"), keepSessions);
            for (int i = 0; i < stale.Count; i++)
            {
                try { File.Delete(stale[i]); } catch { /* best-effort */ }
            }
        }
        catch
        {
            // Retention never blocks startup.
        }
    }

    private void WriteSummaryLocked()
    {
        if (string.IsNullOrEmpty(_summaryPath))
            return;
        try
        {
            using var ms = new MemoryStream(512);
            using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            {
                w.WriteStartObject();
                w.WriteString("session_started_utc", _startedUtc.ToString("O", CultureInfo.InvariantCulture));
                w.WriteString("updated_utc", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                w.WriteNumber("pid", _pid);
                w.WriteString("session_stem", _sessionStem);
                w.WriteString("session_jsonl", _sessionJsonlPath.Replace('\\', '/'));
                w.WriteString("latest_jsonl", _latestJsonlPath.Replace('\\', '/'));
                w.WriteBoolean("debug_build", _debugBuild);
                w.WriteNumber("total_hitches", _totalHitches);
                w.WriteNumber("primary_hitches", _primaryHitches);
                w.WriteNumber("recovery_hitches", _recoveryHitches);
                w.WriteNumber("worst_ms", System.Math.Round(_worstMs, 2));
                w.WriteString("last_hitch", _lastSummary);
                if (!string.IsNullOrEmpty(_lastMap))
                    w.WriteString("map", _lastMap);
                if (!string.IsNullOrEmpty(_lastGametype))
                    w.WriteString("gametype", _lastGametype);
                w.WriteStartObject("by_class");
                foreach (KeyValuePair<string, long> kv in _byClass)
                    w.WriteNumber(kv.Key, kv.Value);
                w.WriteEndObject();
                w.WriteEndObject();
            }
            File.WriteAllBytes(_summaryPath, ms.ToArray());
        }
        catch
        {
            // Best-effort summary write.
        }
    }

    private void CloseWritersLocked()
    {
        try { _sessionWriter?.Dispose(); } catch { }
        try { _latestWriter?.Dispose(); } catch { }
        _sessionWriter = null;
        _latestWriter = null;
    }
}
