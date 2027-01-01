using System;

namespace VortexArena.Net;

/// <summary>
/// Per-frame (Path A) variable-dt input pacer shared by <c>NetGame</c> and unit tests. Accumulates
/// <c>dt * slowmo</c> and only emits movement commands once at least <see cref="MinCommandDt"/> of simulated time
/// has accrued, splitting long frames into chunks &lt;= <see cref="MaxSubStepDt"/>.
///
/// Why this matters under <c>slowmo</c> (e.g. <c>slowmo 0.1</c> at 240–500 FPS):
/// <list type="bullet">
///   <item><c>ServerNet.ProvideInputPerFrame</c> clamps every untrusted client command's <c>DeltaTime</c> up to
///         <see cref="MinCommandDt"/> (0.5 ms). Without pacing, a high-fps client at <c>slowmo 0.1</c> sent
///         sub-0.5 ms commands (e.g. 0.33 ms @ 300 FPS) that it predicted with 0.33 ms while the server integrated
///         0.5 ms — causing a 50–150% speed mismatch and visible reconciliation jolts every server tick.</item>
///   <item>Accumulating sub-threshold slices caps commands per 1/72 s sim tick at ~28 regardless of display FPS or
///         <c>slowmo</c>, so <see cref="PredictionBuffer.Capacity"/> and <see cref="InputTail.MaxCommands"/> can never
///         overflow even at 1000+ FPS or extreme slow-motion (<c>slowmo 0.0001</c> timeout pause).</item>
///   <item>Any leftover <see cref="Remainder"/> (&lt; 0.5 ms sim time) feeds sub-step view extrapolation so the
///         rendered camera and 3P local body still advance smoothly on every render frame.</item>
/// </list>
/// </summary>
public struct PerFrameInputPacer
{
    /// <summary>Minimum simulated command duration (seconds). Shared with <c>ServerNet</c>'s per-frame clamp so an
    /// honest client's <c>DeltaTime</c> is never altered server-side.</summary>
    public const float MinCommandDt = 0.0005f;

    /// <summary>Maximum simulated time per single movement step (DP splits moves &gt; 0.05 s for collision stability).</summary>
    public const float MaxSubStepDt = 0.05f;

    /// <summary>Spiral-guard cap on simulated time accepted from a single render frame (DP bound 0.1 s).</summary>
    public const float MaxFrameDt = 0.1f;

    /// <summary>Unsimulated sub-threshold simulated time remaining (&lt; <see cref="MinCommandDt"/> after
    /// <see cref="TakeNextStep"/> drains). Feeds sub-step rendered origin extrapolation.</summary>
    public float Remainder { get; private set; }

    /// <summary>Clear any accumulated remainder (e.g. when switching cadence modes or resetting).</summary>
    public void Reset() => Remainder = 0f;

    /// <summary>Feed one render frame's raw <paramref name="rawDt"/> scaled by <paramref name="slowmo"/>.</summary>
    public void Accumulate(float rawDt, float slowmo)
    {
        if (rawDt <= 0f || slowmo <= 0f)
            return;
        float add = rawDt * slowmo;
        if (add > MaxFrameDt)
            add = MaxFrameDt;
        Remainder += add;
        if (Remainder > MaxFrameDt)
            Remainder = MaxFrameDt;
    }

    /// <summary>
    /// Drain the next movement step in [<see cref="MinCommandDt"/>, <see cref="MaxSubStepDt"/>]. Returns false
    /// once the remaining time is below <see cref="MinCommandDt"/> (left in <see cref="Remainder"/> for next frame).
    /// </summary>
    public bool TryTakeStep(out float stepDt)
    {
        if (Remainder < MinCommandDt)
        {
            stepDt = 0f;
            return false;
        }
        stepDt = Remainder > MaxSubStepDt ? MaxSubStepDt : Remainder;
        Remainder -= stepDt;
        if (Remainder < 1e-7f)
            Remainder = 0f;
        return true;
    }
}

/// <summary>
/// Pure Godot-free client interpolation render-clock synchronizer used by <c>NetGame</c> and unit tests.
/// Advances the interpolation sampling clock at <c>dt * slowmo</c> with a bounded rate slew toward
/// <c>latestServerTime - cushion</c>, keeping the clock smoothly inside the two-snapshot interpolation window
/// across normal play, low <c>slowmo</c> (e.g. 0.1), fast-forward, and pause (<c>slowmo 0</c>).
/// </summary>
public struct RenderClockSync
{
    public const float DefaultTickInterval = 1f / 72f;
    public const float ClockSlewGain = 1.5f;
    public const float ClockSlewMax = 0.05f;
    public const float MaxClockResync = 0.25f;
    public const float FixedInterpBias = 0.008f;

    /// <summary>Current interpolation sampling time (in server sim-time units).</summary>
    public float Clock;

    /// <summary>Most recently observed <c>LatestServerTime</c> (&lt; 0 before first snapshot).</summary>
    public float LastSeenServerTime;

    /// <summary>Measured spacing between consecutive snapshots (sim seconds).</summary>
    public float SnapInterval;

    /// <summary>Simulated time elapsed since the last snapshot arrived (removes the per-snapshot sawtooth from
    /// the slew target so steady-state slew is 0 instead of constantly braking below <c>prevSnap.Time</c>).</summary>
    private float _elapsedSinceSnapSim;

    /// <summary>Most recent playback-rate slew applied during <see cref="Step"/> (diagnostics).</summary>
    public float LastSlew;

    public static RenderClockSync Create() => new()
    {
        Clock = 0f,
        LastSeenServerTime = -1f,
        SnapInterval = DefaultTickInterval,
    };

    /// <summary>Target lag behind <c>latestServerTime</c> so the sampling clock stays inside the multi-segment
    /// interpolation window with 0.25-tick jitter headroom (~3.5 ms at 72 Hz) instead of touching the <c>f = 1</c>
    /// upper clamp edge when a snapshot lands slightly late or across a <c>slowmo</c> transition.</summary>
    public readonly float Cushion(bool dynamicCushion)
        => dynamicCushion ? SnapInterval * 1.25f : FixedInterpBias;

    /// <summary>
    /// Advance the render clock by one render frame (<paramref name="rawDt"/> real seconds at
    /// <paramref name="slowmo"/>) and reconcile against <paramref name="latestServerTime"/>. Returns true on the
    /// very first snapshot.
    /// </summary>
    public bool Step(
        float rawDt,
        float slowmo,
        float latestServerTime,
        bool smooth = true,
        bool dp5 = false,
        bool dynamicCushion = true)
    {
        if (slowmo < 0f || !float.IsFinite(slowmo))
            slowmo = 0f;
        float cushion = Cushion(dynamicCushion);
        bool useDp5 = dp5 && smooth;

        float slew = 0f;
        if (LastSeenServerTime >= 0f && smooth && !useDp5 && slowmo > 0f)
        {
            // Ideal clock glides continuously from (latestServerTime - cushion) at snapshot arrival up to
            // latestServerTime as the next snapshot becomes due. Tracking _elapsedSinceSnapSim removes the
            // per-snapshot sawtooth so in-sync playback slews at 0% instead of constantly braking behind prevSnap.
            float ideal = MathF.Min(latestServerTime, (latestServerTime - cushion) + _elapsedSinceSnapSim);
            float realErr = (ideal - Clock) / MathF.Max(slowmo, 0.05f);
            slew = Math.Clamp(realErr * ClockSlewGain, -ClockSlewMax, ClockSlewMax);
        }

        LastSlew = slew;
        float simAdvance = rawDt * slowmo;
        Clock += simAdvance * (1f + slew);
        if (LastSeenServerTime >= 0f)
            _elapsedSinceSnapSim = MathF.Min(_elapsedSinceSnapSim + simAdvance, cushion + DefaultTickInterval);

        // Hard upper bound: never sample past the newest snapshot (which clamps two-snapshot lerp at f=1).
        if (LastSeenServerTime >= 0f && Clock > latestServerTime)
            Clock = latestServerTime;

        bool firstSnapshot = false;
        if (latestServerTime != LastSeenServerTime)
        {
            firstSnapshot = LastSeenServerTime < 0f;
            if (!firstSnapshot)
                SnapInterval = Math.Clamp(latestServerTime - LastSeenServerTime, DefaultTickInterval, 0.1f);
            LastSeenServerTime = latestServerTime;
            _elapsedSinceSnapSim = 0f;
            cushion = Cushion(dynamicCushion);

            float target = MathF.Max(0f, latestServerTime - cushion);
            float err = latestServerTime - Clock;

            if (firstSnapshot || !smooth)
            {
                // Initialize on the cushioned target when smooth interpolation is active so the very first
                // snapshots interpolate smoothly from f=0..1 instead of riding the f=1 clamp edge.
                Clock = smooth ? target : latestServerTime;
            }
            else if (useDp5)
            {
                float terr = Clock - target;
                if (MathF.Abs(terr) > 0.5f)
                    Clock = target;
                else if (MathF.Abs(terr) > 0.1f)
                    Clock += 0.5f * (target - Clock);
                else
                    Clock = Math.Clamp(target, Clock - 0.002f * slowmo, Clock + 0.001f * slowmo);
            }
            else if (MathF.Abs(err) > MaxClockResync)
            {
                Clock = target;
            }
        }

        return firstSnapshot;
    }
}
