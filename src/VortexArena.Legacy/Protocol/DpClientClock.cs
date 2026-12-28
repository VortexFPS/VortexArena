// Port of Base/darkplaces/cl_parse.c CL_NetworkTimeReceived (lines 3294-3397) and the two lines of
// cl_main.c CL_Frame that advance the client's clock (2879-2880).
namespace VortexArena.Legacy.Protocol;

/// <summary>
/// cl.time on a live connection: the client's own idea of the server's clock.
///
/// The server stamps every update with its time (svc_time). The client does not jump to those stamps -
/// they arrive with network jitter - but runs its own clock at wall speed and lets each stamp nudge
/// it. Everything timed is derived from this clock: the time written into input commands (which the
/// server uses for lag compensation), the interpolation point between the last two updates, and the
/// <c>time</c> global the client program animates by.
///
/// The clock aims at the <em>previous</em> stamp, not the newest: a client draws one update behind
/// so that it always has two to interpolate between.
///
/// No wall clock in here. The owner calls <see cref="Advance"/> once per frame with the frame's
/// length, then <see cref="NetworkTimeReceived"/> for each svc_time parsed in that frame.
/// </summary>
public sealed class DpClientClock
{
    private const int TimeSyncErrors = 32; // NUM_TS_ERRORS
    private readonly float[] _errors = new float[TimeSyncErrors];
    private int _errorIndex;
    // Pending drift (target - Time) applied smoothly across Advance() frames instead of stepping
    // Time backwards on a single packet frame (which at high FPS collapses frametime to 0 and beats
    // CSQC weapon-sway exponential filters).
    private double _drift;

    /// <summary>cl.time.</summary>
    public double Time { get; private set; }
    /// <summary>cl.oldtime: <see cref="Time"/> before the last <see cref="Advance"/>.</summary>
    public double OldTime { get; private set; }
    /// <summary>The monotonic clock delta applied by the last <see cref="Advance"/> (in server-time seconds).</summary>
    public double FrameDelta { get; private set; }
    /// <summary>
    /// Smooth, non-collapsing frame delta to pass to <c>CSQC_UpdateView</c> (<c>frametime</c>). Uses
    /// <see cref="FrameDelta"/> during live play and normal demos (so packet-time resets never collapse
    /// or spike <c>frametime</c>), and <c>max(0, Time - OldTime)</c> in <see cref="TimeDemo"/> mode.
    /// </summary>
    public double RenderFrameTime => Demo && TimeDemo ? Math.Max(0.0, Time - OldTime) : FrameDelta;
    /// <summary>cl.mtime[0]: the newest stamp.</summary>
    public double ServerTime { get; private set; }
    /// <summary>cl.mtime[1]: the one before, never more than 0.1 s older.</summary>
    public double ServerPrevTime { get; private set; }

    /// <summary>cl_nettimesyncboundmode, 0..7. DarkPlaces defaults to 6; Xonotic's configuration sets 5.</summary>
    public int BoundMode { get; set; } = 6;
    /// <summary>cl_nettimesyncfactor (modes 1-3).</summary>
    public double SyncFactor { get; set; }
    /// <summary>cl_nettimesyncboundtolerance (modes 2 and 3).</summary>
    public double BoundTolerance { get; set; } = 0.25;
    /// <summary>cl.movevars_timescale: the server's slowmo.</summary>
    public double TimeScale { get; set; } = 1;
    /// <summary>
    /// [T81] The CLIENT's own rate on top of <see cref="TimeScale"/>, for demo playback only: the viewer's
    /// <c>slowmo</c> / <c>host_timescale</c> times the replay timeline's speed. DarkPlaces scales the client frame by
    /// host_timescale while a demo plays (that is how Xonotic's demoseeking.cfg fast-forwards); a live connection
    /// must follow the server's clock, so the owner leaves this at 1 there. Applied after the 0.1 s frame clamp, like
    /// <see cref="TimeScale"/>, so 4x on a 20 fps frame still moves 0.4 s rather than 0.1 s.
    /// </summary>
    public double ClientTimeScale { get; set; } = 1;
    /// <summary>cl.movevars_ticrate, or 0 if unknown (mode 7 aims one tick behind the newest stamp).</summary>
    public double TicRate { get; set; }
    /// <summary>cl_lerpexcess: how far past 1.0 interpolation may extrapolate (cl_main.c CL_LerpPoint).</summary>
    public float LerpExcess { get; set; }

    /// <summary>cls.demoplayback: the clock runs free between the recording's time stamps and is only
    /// pulled forward over a gap. <see cref="TimeDemo"/> (cls.timedemo): the clock IS the newest stamp.</summary>
    public bool Demo { get; set; }
    public bool TimeDemo { get; set; }

    public void Reset()
    {
        Time = OldTime = ServerTime = ServerPrevTime = FrameDelta = _drift = 0;
        Array.Clear(_errors);
        _errorIndex = 0;
    }

    /// <summary>The clock put on the newest server stamp, with nothing left to interpolate (a paused recording).</summary>
    public void HoldAtServerTime()
    {
        Time = OldTime = ServerTime;
        FrameDelta = _drift = 0;
    }

    /// <summary>
    /// [T81] Put the clock on <paramref name="time"/> at once, as a demo seek does: the recording is then read up to
    /// that instant (CL_ReadDemoMessage reads while cl.time has passed the newest stamp), which is exactly what
    /// linear play had read when its clock got there. Never used on a live connection.
    /// </summary>
    public void JumpTo(double time)
    {
        if (double.IsFinite(time)) Time = OldTime = time;
    }

    /// <summary>CL_Frame: the clock runs on by one frame. <paramref name="frameTime"/> is wall time,
    /// which the C limits to 0.1 s ("networking assumes at least 10fps") and scales by slowmo.
    /// Pending drift from bounded network sync is slewed smoothly proportional to <paramref name="frameTime"/>
    /// so <see cref="Time"/> never reverses and <see cref="FrameDelta"/> never collapses to 0 on high-FPS
    /// packet frames.</summary>
    public void Advance(double frameTime, bool paused = false)
    {
        OldTime = Time;
        if (paused)
        {
            FrameDelta = 0;
            return;
        }
        double speedScale = double.IsFinite(ClientTimeScale) && ClientTimeScale > 0 ? ClientTimeScale : 1;
        double baseDelta = Math.Clamp(frameTime, 0, 0.1) * TimeScale * speedScale;
        double delta = baseDelta;
        if (baseDelta > 0 && _drift != 0 && !Demo)
        {
            bool fast = Math.Abs(_drift) > 0.1;
            double maxSlow = (fast ? 0.5 : 0.15) * baseDelta;
            double maxFast = (fast ? 0.5 : 0.10) * baseDelta;
            double want = _drift * Math.Min(1.0, baseDelta * 10.0);
            double step = Bound(-maxSlow, want, maxFast);
            if (_drift > 0 && step > _drift) step = _drift;
            else if (_drift < 0 && step < _drift) step = _drift;
            delta = baseDelta + step;
            _drift -= step;
            if (Math.Abs(_drift) < 1e-9) _drift = 0;
        }
        Time += delta;
        FrameDelta = delta;
    }

    /// <summary>
    /// CL_NetworkTimeReceived: a svc_time arrived.
    /// </summary>
    /// <param name="signedOn">cls.signon == SIGNONS. Until then the clock simply is the server's.</param>
    public void NetworkTimeReceived(double newTime, bool signedOn)
    {
        ServerPrevTime = ServerTime;
        ServerTime = newTime;
        if (ServerPrevTime == ServerTime || !signedOn || (Demo && TimeDemo))
        {
            Time = ServerPrevTime = newTime;
            _drift = 0;
            return;
        }
        if (Demo)
        {
            // "when time falls behind during demo playback it means the cl.mtime[1] was altered due to a
            // large time gap, so treat it as an instant change in time"
            if (Time < newTime - 0.1) ServerPrevTime = Time = newTime;
            _drift = 0;
            return;
        }

        ServerPrevTime = Math.Max(ServerPrevTime, ServerTime - 0.1);
        double m0 = ServerTime, m1 = ServerPrevTime;
        // An unknown mode is reset to the default by the C before it switches on it.
        int mode = BoundMode is >= 0 and <= 7 ? BoundMode : 6;
        switch (mode)
        {
            case 0:
                _drift = 0;
                break;
            case 1:
            case 2:
            case 3:
            {
                _drift = 0;
                Time += (m1 - Time) * Math.Clamp(SyncFactor, 0, 1);
                double timeHigh = m1 + (m0 - m1) * BoundTolerance;
                if (mode == 1)
                    Time = Bound(m1, Time, m0);
                else if (mode == 2)
                {
                    if (Time < m1 || Time > timeHigh) Time = m1;
                }
                else if ((Time < m1 && OldTime < m1) || (Time > timeHigh && OldTime > timeHigh))
                    Time = m1;
                break;
            }
            case 4:
            case 5:
            case 6:
                // Smooth bounded sync: only snap on explicit large jumps (>0.5 s); otherwise record
                // residual drift and slew it continuously inside Advance() so Time never moves backwards
                // on a single packet frame at high FPS.
                if (Math.Abs(Time - m1) > 0.5)
                {
                    Time = m1;
                    _drift = 0;
                }
                else
                {
                    _drift = m1 - Time;
                }
                break;
            case 7:
            {
                // "the rolling harmonic mean gives large time error outliers low significance;
                // correction rate is dynamic and gradual (max 10% of mean error per tic)"
                // in event of packet loss, cl.mtime[1] could be very old, so avoid if possible
                double target = TicRate > 0 ? m0 - TicRate : m1;
                if (Math.Abs(Time - target) > 0.5)
                {
                    Time = target;
                    _drift = 0;
                    break;
                }
                _errors[_errorIndex] = 1.0f / Math.Max((float)Math.Abs(Time - target), 1.17549435e-38f); // FLT_MIN
                _errorIndex = (_errorIndex + 1) % TimeSyncErrors;
                float error = 0;
                for (int i = 0; i < TimeSyncErrors; i++) error += _errors[i];
                error = 0.1f / (error / TimeSyncErrors);
                double limit = error * 6.0;
                _drift = Bound(-limit, target - Time, limit);
                break;
            }
        }
    }

    /// <summary>
    /// CL_LerpPoint (cl_main.c:763-779): fraction between <see cref="ServerPrevTime"/> and
    /// <see cref="ServerTime"/> at which interpolated client state is evaluated for the current frame.
    /// </summary>
    public float LerpPoint(float? excessOverride = null)
    {
        if (BoundMode == 1)
            Time = Bound(ServerPrevTime, Time, ServerTime);

        // LadyHavoc: lerp in listen games as the server is being capped below the client (usually)
        if (ServerTime <= ServerPrevTime)
        {
            Time = ServerTime;
            return 1f;
        }

        float rawExcess = excessOverride ?? LerpExcess;
        double excess = float.IsFinite(rawExcess) ? Math.Max(0.0, rawExcess) : 0.0;
        double f = (Time - ServerPrevTime) / (ServerTime - ServerPrevTime);
        return (float)Bound(0.0, f, 1.0 + excess);
    }

    // mathlib.h bound(): min is tested first, which is what decides a reversed interval.
    private static double Bound(double min, double value, double max) => value < min ? min : value > max ? max : value;
}
