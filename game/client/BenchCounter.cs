using System;
using System.Diagnostics;
using System.Globalization;
using Godot;

namespace VortexArena.Game.Client;

/// <summary>
/// The frame-time record of an unattended run (<c>--quit-after-seconds</c>): one clock read a frame into a
/// preallocated array, and one line of percentiles written to a file when the run quits.
///
/// <para>It exists because the frame profiler cannot answer "how fast is the game for someone who is not
/// profiling it". The profiler is the instrument for WHERE a frame goes: it opens a few hundred timing
/// scopes a frame, reads engine monitors, and with <c>cl_frameprofiler_rendertime 1</c> waits for the
/// render thread - all of which is in the frame it reports. This counter is the instrument for HOW LONG:
/// it works with <c>cl_frameprofiler 0</c>, costs a timestamp, and is the same code in the native game and
/// in legacy compatibility mode, so the two can be compared on one number.</para>
///
/// <para>A file rather than a line on stdout, because the engine buffers stdout when it is redirected and
/// a run that ends badly loses the tail of the buffer - the tail being exactly where this line would be.</para>
///
/// <para>Flags: <c>--bench-after &lt;seconds&gt;</c> (default 20) leaves out loading and the first seconds of
/// play; <c>--bench-out &lt;file&gt;</c> names the file (default <c>&lt;user dir&gt;/logs/bench-last.txt</c>).</para>
/// </summary>
public partial class BenchCounter : Node
{
    // 2^19 frames: a quarter of an hour at 600 fps. A run that outlasts it keeps its first 2^19 frames.
    private const int Capacity = 1 << 19;

    private readonly float[] _ms = new float[Capacity];
    private readonly double _msPerTick = 1000.0 / Stopwatch.Frequency; // capture-audit: benchmark counter: measures cost, never decides what is drawn
    private readonly long _began = Stopwatch.GetTimestamp(); // capture-audit: benchmark counter start
    private readonly long _afterTicks;
    private readonly string _outPath;
    private long _last;
    private long _firstCounted, _lastCounted;
    private int _count;
    // Native load can outlast --bench-after on a cold system. Keep that original
    // measurement intact. A second range starts at the first actual game frame,
    // even when it precedes the settling threshold.
    internal static long PlayableTicks { get; private set; }
    internal static void MarkPlayable() => PlayableTicks = Stopwatch.GetTimestamp(); // capture-audit: benchmark time-to-playable measurement
    private long _firstPlayable;
    private int _playStart = -1, _settledStart = -1;

    public BenchCounter(double afterSeconds, string? outPath)
    {
        Name = "BenchCounter";
        PlayableTicks = 0;
        ProcessMode = ProcessModeEnum.Always;   // a paused tree still draws frames, and still quits
        _afterTicks = (long)(Math.Max(0.0, afterSeconds) * Stopwatch.Frequency); // capture-audit: benchmark counter warm-up span
        _outPath = string.IsNullOrWhiteSpace(outPath)
            ? System.IO.Path.Combine(UserPaths.BaseDir, "logs", "bench-last.txt")
            : outPath;
    }

    /// <summary>Reads <c>--bench-after</c> and <c>--bench-out</c> from the command line.</summary>
    public static BenchCounter FromArgs(string[] args)
    {
        double after = 20.0;
        string? outPath = null;
        int a = Array.IndexOf(args, "--bench-after");
        if (a >= 0 && a + 1 < args.Length
            && double.TryParse(args[a + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
            after = v;
        int o = Array.IndexOf(args, "--bench-out");
        if (o >= 0 && o + 1 < args.Length)
            outPath = args[o + 1];
        return new BenchCounter(after, outPath);
    }

    public override void _Process(double delta)
    {
        using var _prof = FrameProfiler.Scope("bench");
        long now = Stopwatch.GetTimestamp(); // capture-audit: benchmark counter sample
        long last = _last;
        _last = now;
        if (last == 0 || _count >= Capacity) return;
        if (PlayableTicks > 0 && _firstPlayable == 0)
        {
            _firstPlayable = now;
            _playStart = _count + 1;
        }
        if (now - _began >= _afterTicks && _firstCounted == 0)
        {
            _firstCounted = now;
            _settledStart = _count + 1;
        }
        // Each range excludes the interval straddling its first timestamp.
        _ms[_count++] = (float)((now - last) * _msPerTick);
        _lastCounted = now;
    }

    /// <summary>Writes the summary. Call it before the tree quits; safe to call when nothing was counted.</summary>
    public void Report()
    {
        try
        {
            string line = Summarise(_settledStart, _firstCounted);
            string? dir = System.IO.Path.GetDirectoryName(_outPath);
            if (!string.IsNullOrEmpty(dir))
                System.IO.Directory.CreateDirectory(dir);
            System.IO.File.WriteAllText(_outPath, line + "\n");
            GD.Print("[bench] " + line);
            if (_playStart >= 0)
            {
                string play = Summarise(_playStart, _firstPlayable);
                GD.Print(FormattableString.Invariant($"[bench] first-playable={(_firstPlayable - _began) * _msPerTick:F1}ms {play}"));
                System.IO.File.WriteAllText(_outPath + ".play", play + "\n");
            }
        }
        catch (Exception e)
        {
            GD.PrintErr($"[bench] could not write {_outPath}: {e.Message}");
        }
    }

    private string Summarise(int start, long first)
    {
        int n = _count - start;
        if (start < 0 || n <= 0)
            return "frames=0";
        float[] sorted = new float[n];
        Array.Copy(_ms, start, sorted, 0, n);
        Array.Sort(sorted);
        double seconds = (_lastCounted - first) / (double)Stopwatch.Frequency; // capture-audit: benchmark counter rate
        double mean = seconds * 1000.0 / n;
        float At(double q) => sorted[Math.Min(n - 1, (int)(q * n))];
        // "1% low": the mean rate of the slowest hundredth of the frames, the figure players quote.
        int tail = Math.Max(1, n / 100);
        double tailSum = 0.0;
        for (int i = n - tail; i < n; i++) tailSum += sorted[i];
        double low1 = 1000.0 / (tailSum / tail);
        return string.Create(CultureInfo.InvariantCulture,
            $"frames={n} seconds={seconds:0.00} fps={n / seconds:0.0} mean_ms={mean:0.000} p50_ms={At(0.50):0.000} " +
            $"p95_ms={At(0.95):0.000} p99_ms={At(0.99):0.000} p999_ms={At(0.999):0.000} max_ms={sorted[n - 1]:0.000} " +
            $"low1_fps={low1:0.0}");
    }
}
