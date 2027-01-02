using System;
using System.Numerics;

namespace VortexArena.Net;

/// <summary>
/// Turns the jerks of walking over steps into a smooth line, for a camera or a drawn player.
///
/// <para>The movement code lifts a player onto a step within one frame. This class tells that lift apart from
/// motion that is smooth already (ramps, jumps, falls, lifts), which passes through with no delay at all, and
/// works the lift off over time. What it returns is an offset to add to the height: negative on the way up,
/// positive on the way down, zero on level floor.</para>
///
/// <para>On a flight of stairs it looks where the next riser is and times the glide to end exactly when the
/// player gets there, at the speed the flight climbs. So the line runs at the angle of the stairs at every speed,
/// is never more than one step behind, and does not fall further behind when the player runs faster. A single
/// step, or the last one, has no riser after it: there the glide eases to a stop within
/// <see cref="EaseTime"/>.</para>
///
/// <para>The glide is a cubic that is worked out again from the present height and speed on every frame. That
/// keeps height and speed continuous whatever the player does, and makes the path the same at every frame
/// rate.</para>
///
/// <para>Hopping up a flight is different: the player is lifted in the air, by uneven amounts at uneven times, and
/// every landing turns a fall into a rise. Easing each lift by itself would leave a view that surges and stalls
/// several times a second. There the drawn height follows the climb as a whole: a damped spring carries it along at
/// the average speed of the climb. Hops that are long compared with the steps still show.</para>
/// </summary>
public sealed class StairSmoother
{
    /// <summary>What the player did since the last call.</summary>
    public readonly record struct Motion(Vector3 Origin, Vector3 Velocity, float Dt, bool OnGround)
    {
        /// <summary>Normal of the floor, when known. Walking downhill does not show in the velocity.</summary>
        public Vector3 GroundNormal { get; init; }
        /// <summary>Standing on a lift or train, which moves the player by itself.</summary>
        public bool OnMover { get; init; }
        public float MoverRise { get; init; }
        /// <summary>A teleport, a spawn or anything else that is not motion.</summary>
        public bool Snap { get; init; }
    }

    /// <summary>Seconds to glide over a single step of 16 units. Zero or less turns the smoothing off.</summary>
    public float EaseTime = 0.22f;
    /// <summary>The highest step (sv_stepheight). A bigger jump in height is no step, and is not smoothed.</summary>
    public float StepHeight = 31f;
    /// <summary>Allow a higher upward discontinuity during a jump without changing walking or drop limits.</summary>
    public float JumpStepHeight;
    /// <summary>How far in seconds the origin may run ahead of or behind the clock.</summary>
    public float ClockSlack = 0.002f;
    /// <summary>Sees the next step, and the floor of a player when <see cref="Motion.GroundNormal"/> is not known.
    /// Without it a flight of stairs keeps the rhythm of the steps before.</summary>
    public StairProbe? Probe;

    private const float SlowestFlight = 0.5f;   // seconds a step: slower than this each step is one by itself
    private const float Steepest = 1.05f;       // rise over run of a floor one can walk on, and a little
    private const float Narrow = 10f;           // units: steps closer than this are one step
    private const float SteepestView = 1.3f;    // rise over run that the view may climb at, if the stairs are not steeper
    private const float Ignore = 0.5f;          // units: too small to see, and too easily a rounding error
    private const float Uneven = 2f;            // units: the floor's own roughness, no step

    private const float HopPull = 14f;          // per second: how hard the view is held to the true height in a hop
    private const float HopMemory = 0.2f;       // seconds over which the speed of the climb is averaged
    private const float HopApart = 0.7f;        // seconds, about one jump on level floor: lifts further apart are no flight
    private const float HopRest = 0.1f;         // seconds on the ground that end the hopping
    private const float Launch = 420f;          // a speed up that no jump gives: a jump pad or a blast, shown as it is

    private enum Plan { Rest, Ease, Flight, Hop }

    private bool _seeded, _restless, _fromGround;
    private Vector3 _from;
    private float _fromRise, _fromSlope;
    private Plan _plan;
    private float _offset, _speed;
    private float _left, _endSpeed;             // Ease: seconds to go, and the speed to end with
    private Vector2 _riser;                     // Flight: its normal, the distance to it, and the slope per unit
    private float _gap, _pitch, _tread;
    private float _drawn, _average, _grounded;  // Hop: the speed of the drawn height and of the climb, time on the ground
    private float _sinceStep = float.PositiveInfinity, _walked, _lastStep;

    /// <summary>What to add to the true height.</summary>
    public float Offset => _offset;
    /// <summary>How fast the offset changes, in units per second.</summary>
    public float Speed => _speed;

    /// <summary>Hopping up a flight: the view climbs evenly, and shows neither the jumps nor the landings.</summary>
    public bool Hopping => _plan == Plan.Hop;
    /// <summary>How fast the drawn height rises, in units per second.</summary>
    public float DrawnRise => _drawn;

    /// <summary>Forget everything: the next height is taken as it is.</summary>
    public void Reset()
    {
        _seeded = false;
        Settle();
        _sinceStep = float.PositiveInfinity;
        _drawn = _average = _grounded = 0f;
    }

    /// <summary>The player went through a warpzone: take the next origin as it is, but finish the glide.</summary>
    public void CrossWarp()
    {
        _seeded = false;
        if (_plan is Plan.Flight or Plan.Hop) Ease();
    }

    /// <summary>Advance to where the player is now and return the offset to draw with.</summary>
    public float Advance(in Motion m)
    {
        if (EaseTime <= 0f || m.Snap || !float.IsFinite(m.Origin.Z))
        {
            Reset();
            if (float.IsFinite(m.Origin.Z)) Remember(m);
            return 0f;
        }
        float dt = Math.Clamp(m.Dt, 0f, 0.1f);
        if (!_seeded)
        {
            Glide(m, dt, 0f);
            Remember(m);
            return _offset;
        }

        Vector3 moved = m.Origin - _from;
        if (moved.X * moved.X + moved.Y * moved.Y > 256f * 256f) // nothing walks that far in a frame
        {
            Reset();
            Remember(m);
            return 0f;
        }
        Vector2 run = new(moved.X, moved.Y);
        bool ground = _fromGround;
        float step = StepIn(m, moved.Z, run.Length(), dt, out float slope);

        _sinceStep += dt;
        _gap += Vector2.Dot(run, _riser);
        _walked += run.Length();
        _grounded = m.OnGround ? _grounded + dt : 0f;
        float was = _offset, rate = dt > 0f ? (moved.Z - step) / dt : 0f;
        if (dt > 0f) _average += (moved.Z / dt - _average) * (1f - MathF.Exp(-dt / HopMemory));
        if (_plan == Plan.Hop && (_sinceStep > HopApart || _grounded > HopRest || m.Velocity.Z > Launch))
        {
            _speed = _drawn - rate;
            Ease();
            if (_grounded > HopRest) Look(m);
        }
        if (_plan == Plan.Hop) Hop(rate, dt);
        else Glide(m, dt, run.Length());
        if (dt > 0f && _plan != Plan.Hop) _drawn = rate + (_offset - was) / dt;
        Remember(m);
        _fromSlope = slope;
        if (MathF.Abs(step) < Uneven && !float.IsNaN(slope))
        {
            _offset -= step;
            step = 0f;
        }

        if (step != 0f)
        {
            float limit = step > 0f && !(ground && m.OnGround) ? MathF.Max(StepHeight, JumpStepHeight) : StepHeight;
            if (MathF.Abs(step) > limit + 8f)
            {
                Reset();
                Remember(m);
                return 0f;
            }
            bool hop = step > 0f && !(m.OnGround && ground) && m.Velocity.Z <= Launch
                && (_lastStep > 0f && _sinceStep < HopApart || MoreAhead(m));
            _offset = Math.Clamp(_offset - step, -1.5f * StepHeight, 1.5f * StepHeight);
            if (hop || _plan == Plan.Hop && step > 0f)
            {
                _plan = Plan.Hop;
                _sinceStep = _walked = 0f;
                _lastStep = step;
            }
            else
            {
                if (_plan == Plan.Hop) _speed = _drawn - rate;
                Stepped(m, step, run.Length());
            }
        }
        return _offset;
    }

    private void Remember(in Motion m)
    {
        _seeded = true;
        _from = m.Origin;
        _fromRise = m.Velocity.Z;
        _fromSlope = Slope(m);
        _fromGround = m.OnGround;
    }

    // How fast the floor carries the player up or down. Not a number when the floor is unknown.
    private static float Slope(in Motion m) => m.OnGround ? Slope(m.GroundNormal, m.Velocity) : 0f;

    private static float Slope(Vector3 n, Vector3 velocity)
        => n.Z > 0.1f ? -(n.X * velocity.X + n.Y * velocity.Y) / n.Z : float.NaN;

    // The part of a change in height that no speed explains.
    private float StepIn(in Motion m, float rise, float run, float dt, out float slope)
    {
        slope = Slope(m);
        float low = MathF.Min(m.Velocity.Z, _fromRise), high = MathF.Max(m.Velocity.Z, _fromRise);
        bool mover = m.OnMover;
        if (mover)
        {
            low = MathF.Min(low, m.MoverRise);
            high = MathF.Max(high, m.MoverRise);
        }
        float extra = Beyond(rise, low * dt, high * dt);
        if (MathF.Abs(extra) > Ignore && float.IsNaN(slope) && Probe is not null
            && Probe.Floor(m.Origin, out Vector3 normal, out bool moving))
        {
            slope = Slope(normal, m.Velocity);
            mover |= moving;
        }
        // Where the floor was not asked about, it explained nothing that the speed did not.
        float from = float.IsNaN(_fromSlope) && !float.IsNaN(slope) ? slope : _fromSlope;
        bool unknown = float.IsNaN(slope) || float.IsNaN(from);
        float slack = Ignore + ClockSlack * MathF.Max(MathF.Abs(low), MathF.Abs(high));
        if (!unknown && !mover)
        {
            float least = MathF.Min(slope, from), most = MathF.Max(slope, from);
            if (m.OnGround && _fromGround)
            {
                // Walking, the floor says it better than the speed: the movement code follows a slope in hops.
                (low, high) = (least, most);
                slack = ClockSlack * MathF.Max(MathF.Abs(low), MathF.Abs(high));
            }
            else
                (low, high) = (MathF.Min(low, least), MathF.Max(high, most));
            extra = Beyond(rise, low * dt, high * dt);
        }
        if (MathF.Abs(extra) <= slack)
        {
            _restless = false;
            return 0f;
        }
        // A lift moves in the jerks of its own clock.
        if (mover && (MathF.Abs(extra) < 6f || MathF.Abs(extra) < 400f * dt)) return 0f;
        // A floor of unknown slope: a step is over at once, a ramp goes on.
        bool ramp = unknown && _restless && MathF.Abs(extra) <= Steepest * run + Ignore;
        _restless = true;
        return ramp ? 0f : extra;
    }

    private static float Beyond(float value, float least, float most)
        => value < least ? value - least : value > most ? value - most : 0f;

    private void Stepped(in Motion m, float step, float run)
    {
        float since = _sinceStep, before = _lastStep;
        bool same = before * step > 0f && since < SlowestFlight;
        float apart = _walked;
        // The riser was somewhere within this frame, and a flight knows where.
        _walked = _plan == Plan.Flight ? Math.Clamp(-_gap, 0f, run) : 0.5f * run;
        _sinceStep = 0f;
        _lastStep = step;
        Ease();
        // The steps come faster than the glide ends, though nobody saw them coming. Keep their rhythm.
        if (same && apart > Narrow && MathF.Abs(_offset) > MathF.Abs(step) + 1f && MathF.Abs(_offset) < SteepestView * apart)
        {
            _left = MathF.Min(_left, since);
            _endSpeed = step / since;
        }
        Look(m);
    }

    // Jumped onto a step: is it one of a flight, or a crate?
    private bool MoreAhead(in Motion m)
    {
        Vector2 velocity = new(m.Velocity.X, m.Velocity.Y);
        float speed = velocity.Length();
        return Probe is not null && speed >= 40f
            && Probe.Look(m.Origin, velocity / speed, Math.Clamp(speed * 0.5f * HopApart, 24f, 160f), true, out _, out _, out _);
    }

    private void Look(in Motion m)
    {
        if (Probe is null || !m.OnGround) return;
        Vector2 velocity = new(m.Velocity.X, m.Velocity.Y);
        float speed = velocity.Length();
        if (speed < 40f) return;
        float range = Math.Clamp(speed * SlowestFlight, 24f, 160f);
        bool up = _lastStep > 0f;
        Vector3 at = m.Origin;
        // A step right behind this one, like a lip on its edge, leaves no room for a glide. Aim at the one after it.
        for (int i = 0; i < 3; i++)
        {
            if (!Probe.Look(at, velocity / speed, range, up, out Vector2 riser, out float gap, out Vector3 beyond)) return;
            gap -= (at.X - m.Origin.X) * riser.X + (at.Y - m.Origin.Y) * riser.Y;
            float closing = -Vector2.Dot(velocity, riser), tread = gap + _walked, pitch = (beyond.Z - m.Origin.Z) / tread;
            if (closing < 20f || tread / closing > SlowestFlight) return;
            // How steep the glide would be halfway, where a cubic that starts from rest is steepest.
            float steep = MathF.Abs(1.5f * _offset / gap + 0.25f * (_speed / closing + pitch));
            if (tread > Narrow && gap > 0.1f && steep < MathF.Max(SteepestView, 1.2f * MathF.Abs(pitch)))
            {
                _plan = Plan.Flight;
                _riser = riser;
                _gap = gap;
                _tread = tread;
                _pitch = pitch;
                return;
            }
            at = beyond;
        }
    }

    private void Glide(in Motion m, float dt, float run)
    {
        if (dt <= 0f) return;
        if (_plan == Plan.Rest)
        {
            _offset *= MathF.Exp(-12f * dt);
            if (MathF.Abs(_offset) < 0.005f) _offset = 0f;
            return;
        }
        float left = _left, end = _endSpeed;
        if (_plan == Plan.Flight)
        {
            float closing = -(m.Velocity.X * _riser.X + m.Velocity.Y * _riser.Y);
            // Turning or slowing down puts the riser off. The speed the glide has by now would carry it past the end.
            bool early = _offset * _speed < 0f && _gap / MathF.Max(closing, 1f) > 3f * MathF.Abs(_offset / _speed) + 0.03f;
            // Stopped, turned away, jumped, or the riser was not there after all.
            if (!m.OnGround || early || closing < 20f || _gap < -2f - run || _gap > closing * SlowestFlight)
            {
                Ease();
                (left, end) = (_left, _endSpeed);
            }
            else
            {
                // Measured from the start of this frame, as the player's own motion is.
                left = _gap / closing + dt;
                // A slow flight is climbed step by step, with a rest on each: no speed to hand over.
                end = _pitch * closing * Math.Clamp((SlowestFlight - _tread / closing) / 0.15f, 0f, 1f);
            }
        }
        if (left <= dt)
        {
            _offset = end * (dt - left);
            _speed = end;
            if (_plan == Plan.Flight) return;
            if (end == 0f) Settle();
            else Ease(); // the step that was due did not come
            return;
        }
        // The cubic from here to no offset at the end speed.
        float s = dt / left, x = _offset, a = _speed * left, b = end * left;
        float c2 = -3f * x - 2f * a - b, c3 = 2f * x + a + b;
        _offset = x + s * (a + s * (c2 + s * c3));
        _speed = (a + s * (2f * c2 + 3f * s * c3)) / left;
        if (_plan == Plan.Ease) _left = left - dt;
    }

    // The drawn height on a spring to the true one, at the speed of the climb. That way it is not left behind on a
    // steady climb, and the turn from falling to rising at every landing is no jerk.
    private void Hop(float rate, float dt)
    {
        // With no step for a while the flight is over. Take up the player's own motion by and by.
        float over = Math.Clamp((_sinceStep - 0.15f) / 0.2f, 0f, 1f), climb = _average + (rate - _average) * over;
        int parts = Math.Max(1, (int)MathF.Ceiling(dt / 0.002f));
        float h = dt / parts;
        for (int i = 0; i < parts; i++)
        {
            float far = _offset / 24f, pull = HopPull * (1f + 0.5f * far * far); // firmer towards the limit
            _drawn = (_drawn + h * (2f * pull * climb - pull * pull * _offset)) / (1f + 2f * pull * h);
            _offset += h * (_drawn - rate);
        }
        _speed = _drawn - rate;
    }

    // Come to rest, in a time that suits the distance. Started fast, a long time would swing past the end.
    private void Ease()
    {
        float far = MathF.Abs(_offset), fast = MathF.Abs(_speed);
        _plan = Plan.Ease;
        _endSpeed = 0f;
        _left = EaseTime * Math.Clamp(MathF.Sqrt(far / 16f), 0.6f, 1.25f);
        if (_offset * _speed < 0f) _left = MathF.Min(_left, 3f * far / fast);
        _left = MathF.Max(_left, 0.06f);
    }

    private void Settle()
    {
        _plan = Plan.Rest;
        _offset = _speed = _left = _endSpeed = _gap = 0f;
        _restless = false;
    }
}
