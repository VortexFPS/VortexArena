using System;
using System.Numerics;

namespace VortexArena.Engine.Console;

/// <summary>What the host knows about the running match, for the inspector and the watch strip.</summary>
/// <param name="PingMs">Round trip in milliseconds, or -1 when unknown.</param>
/// <param name="LossPercent">Packet loss 0..100, or -1 when unknown.</param>
/// <param name="BytesIn">Payload bytes received since the connection began, or -1 when unknown.</param>
/// <param name="BytesOut">Payload bytes sent since the connection began, or -1 when unknown.</param>
/// <param name="Position">The local player in Quake units, null when there is none.</param>
public readonly record struct ConsoleLiveStats(
    bool InMatch, int PingMs, float LossPercent, long BytesIn, long BytesOut,
    string Server, string Map, string Mode, Vector3? Position, Vector3? Velocity)
{
    /// <summary>At the menu: nothing to report.</summary>
    public static readonly ConsoleLiveStats None = new(false, -1, -1f, -1, -1, "", "", "", null, null);
}

/// <summary>Turns two growing byte counters into kilobits per second.</summary>
public sealed class ConsoleRateMeter
{
    private double _time = double.NaN;
    private long _in, _out;

    /// <summary>Kilobits per second over the last window; -1 until two samples of a known counter exist.</summary>
    public double InKbps { get; private set; } = -1;
    public double OutKbps { get; private set; } = -1;

    /// <summary>How long one window is. Shorter ones jump about with every snapshot.</summary>
    public const double WindowSeconds = 1.0;

    public void Update(double now, long bytesIn, long bytesOut)
    {
        // Unknown, or a new connection whose counters started again: begin a new window.
        if (bytesIn < 0 || bytesOut < 0 || double.IsNaN(_time) || bytesIn < _in || bytesOut < _out || now < _time)
        {
            Reset();
            if (bytesIn < 0 || bytesOut < 0)
                return;
            (_time, _in, _out) = (now, bytesIn, bytesOut);
            return;
        }
        double elapsed = now - _time;
        if (elapsed < WindowSeconds)
            return;
        InKbps = (bytesIn - _in) * 8 / 1000.0 / elapsed;
        OutKbps = (bytesOut - _out) * 8 / 1000.0 / elapsed;
        (_time, _in, _out) = (now, bytesIn, bytesOut);
    }

    public void Reset()
    {
        _time = double.NaN;
        InKbps = OutKbps = -1;
    }
}

/// <summary>The last frame times, and the numbers the inspector shows about them. Adding a frame allocates nothing.</summary>
public sealed class ConsoleFrameStats
{
    public const int Capacity = 600;

    private readonly float[] _ring = new float[Capacity];
    private readonly float[] _sorted = new float[Capacity];
    private int _head;

    public int Count { get; private set; }

    public float LastMs { get; private set; }

    public void Add(double ms)
    {
        if (!(ms > 0) || double.IsInfinity(ms))
            return;
        LastMs = (float)ms;
        _ring[_head] = LastMs;
        _head = (_head + 1) % Capacity;
        if (Count < Capacity)
            Count++;
    }

    public void Clear()
    {
        _head = Count = 0;
        LastMs = 0;
    }

    /// <summary>The frame time <paramref name="age"/> frames ago (0 = the newest).</summary>
    public float At(int age) => _ring[(_head - 1 - age + Capacity * 2) % Capacity];

    /// <summary>
    /// Frames per second over about the last half second, the average frame time, the worst frame, and the
    /// "1% low": the frame rate of the slowest hundredth of the frames held.
    /// </summary>
    public (float Fps, float MeanMs, float WorstMs, float OnePercentLowFps) Summarise()
    {
        if (Count == 0)
            return default;
        float total = 0, recent = 0;
        int recentFrames = 0;
        for (int i = 0; i < Count; i++)
        {
            float ms = At(i);
            total += ms;
            if (recent < 500f)
            {
                recent += ms;
                recentFrames++;
            }
            _sorted[i] = ms;
        }
        Array.Sort(_sorted, 0, Count);
        int slowest = Math.Max(1, Count / 100);
        float slow = 0;
        for (int i = Count - slowest; i < Count; i++)
            slow += _sorted[i];
        return (recentFrames * 1000f / recent, total / Count, _sorted[Count - 1], slowest * 1000f / slow);
    }
}

/// <summary>Lets something happen at most every <c>interval</c> seconds.</summary>
public sealed class ConsoleThrottle
{
    private readonly double _interval;
    private double _next = double.NegativeInfinity;

    public ConsoleThrottle(double interval) => _interval = interval;

    /// <summary>True when it is time again; the next time is then set.</summary>
    public bool Due(double now)
    {
        if (now < _next)
            return false;
        _next = now + _interval;
        return true;
    }

    /// <summary>Make the next <see cref="Due"/> succeed.</summary>
    public void Reset() => _next = double.NegativeInfinity;
}

/// <summary>The inspector's pages.</summary>
public enum ConsoleInspectorTab { Perf, Net, Cvars }

/// <summary>
/// Whether the inspector does any work: only while the console is down AND the pane is showing. Otherwise its
/// node does not run at all, and <see cref="Tick"/> answers no should anything ask.
/// </summary>
public sealed class ConsoleInspectorState
{
    public const double RefreshSeconds = 0.1;

    private readonly ConsoleThrottle _throttle = new(RefreshSeconds);
    private bool _consoleOpen, _shown;

    public ConsoleInspectorTab Tab { get; private set; }

    public bool IsActive => _consoleOpen && _shown;

    /// <summary>True when this switched the pane between working and idle.</summary>
    public bool Update(bool consoleOpen, bool shown)
    {
        bool before = IsActive;
        _consoleOpen = consoleOpen;
        _shown = shown;
        if (IsActive == before)
            return false;
        _throttle.Reset();              // opening shows current numbers at once
        return true;
    }

    public void Select(ConsoleInspectorTab tab)
    {
        Tab = tab;
        _throttle.Reset();
    }

    /// <summary>True when the pane should redraw now, about ten times a second.</summary>
    public bool Tick(double now) => IsActive && _throttle.Due(now);

    /// <summary>
    /// The pane's width in a console <paramref name="consoleWidth"/> pixels wide, given one character's width: about
    /// 40 characters, never more than two fifths of the console, and 0 (no room) when that leaves under 24.
    /// </summary>
    public static float Width(float consoleWidth, float charWidth)
    {
        float width = MathF.Min(charWidth * 40f, consoleWidth * 0.4f);
        return width < charWidth * 24f ? 0f : MathF.Round(width);
    }
}
