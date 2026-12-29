using System;

namespace VortexArena.Net;

/// <summary>
/// Server-side real-time movement allowance for a per-frame (variable-dt) client.
///
/// <para>A per-frame client stamps its own <see cref="InputCommand.DeltaTime"/> on each move command, and the
/// server drains up to <c>PerFrameTickBudget</c> (0.25 s) per tick so bursts from jitter or brief hitches clear
/// cleanly. Without a cross-tick allowance compared against real server time, a modified client could send
/// multiple seconds of command time every real second and move proportionally faster than honest players.</para>
///
/// <para>This token bucket refills with elapsed server time at <see cref="RefillRate"/> (1.01× to tolerate minor
/// client crystal skew) up to <see cref="MaxReserve"/> (0.45 s, enough for packet-loss / jitter bursts and brief
/// hitches). A command is accepted whenever the allowance is positive (allowing one command's debt at most so
/// healthy low-fps frames are never sliced mid-command) and rejected once the allowance is exhausted — the caller
/// still acks the rejected command's sequence so client prediction reconciles back instead of replaying speed-hack
/// moves.</para>
/// </summary>
public struct MovementTimeBudget
{
    /// <summary>Starting reserve on connect or reset (matches <c>WeaponTime.MaxLead</c>).</summary>
    public const double InitialReserve = 0.25;

    /// <summary>Maximum burst reserve held for network jitter, packet loss, and brief client hitches.</summary>
    public const double MaxReserve = 0.45;

    /// <summary>
    /// Allowance refilled per second of server time. A 1% margin accommodates real-world crystal oscillator skew
    /// and sub-millisecond rounding across high-fps clients without offering any meaningful speed advantage.
    /// </summary>
    public const double RefillRate = 1.01;

    /// <summary>Hard cap on a single peer's queued per-frame input commands (bounds memory under floods).</summary>
    public const int MaxPerFrameQueuedCommands = 256;

    private double _allowance;
    private double _lastTime;
    private bool _started;

    /// <summary>Total commands whose movement was rejected for exhausting the real-time allowance.</summary>
    public int ThrottledCommands { get; private set; }

    /// <summary>Current remaining allowance in seconds (for diagnostics and tests).</summary>
    public readonly double Allowance => _allowance;

    /// <summary>Advance the bucket to <paramref name="serverTime"/> (in seconds).</summary>
    public void Refill(double serverTime)
    {
        if (!_started || serverTime < _lastTime || serverTime - _lastTime > 2.0)
        {
            _started = true;
            _lastTime = serverTime;
            _allowance = InitialReserve;
            return;
        }
        double elapsed = serverTime - _lastTime;
        _lastTime = serverTime;
        if (elapsed > 0.0)
            _allowance = Math.Min(MaxReserve, _allowance + elapsed * RefillRate);
    }

    /// <summary>
    /// Try to spend <paramref name="commandDt"/> seconds of simulated movement time. Returns true if the command
    /// may be simulated; false if the client has exhausted its real-time allowance plus burst reserve.
    /// </summary>
    public bool TryConsume(float commandDt)
    {
        if (commandDt <= 0f)
            return false;
        if (_allowance <= 0.0)
        {
            ThrottledCommands++;
            return false;
        }
        _allowance -= commandDt;
        return true;
    }

    /// <summary>Clear all state (e.g. on reconnect or match reset).</summary>
    public void Reset()
    {
        _started = false;
        _allowance = 0.0;
        _lastTime = 0.0;
        ThrottledCommands = 0;
    }
}
