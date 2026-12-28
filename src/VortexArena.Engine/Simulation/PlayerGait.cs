using System.Numerics;

namespace VortexArena.Engine.Simulation;

/// <summary>
/// A vertical look for the floor: the first solid between <paramref name="from"/> and <paramref name="to"/>.
/// False when there is none, or when <paramref name="from"/> is already inside something.
/// </summary>
public delegate bool GroundProbe(Vector3 from, Vector3 to, out Vector3 point, out Vector3 normal);

/// <summary>
/// Walks a player's legs without any leg animation. A boot on the ground is nailed to one spot of the world and
/// rolls from heel to toe over it; a boot in the air swings to the spot where the hip will need it next, which
/// is worked out again every frame from the player's speed. Step rate, step length, time on the ground, lift and
/// the movement of the hips all follow the speed, so one set of rules covers a creep, a run, a strafe and a run
/// backwards. Standing still, a boot stays down until the body has turned or moved too far from it.
/// <para>In a jump the pushing leg stays down until it is straight, the other knee drives forward, both fold
/// around the top of the arc, and they reach for the floor before it arrives. The leading leg lands first and the
/// run carries on from there.</para>
/// <para>This class plans in world space and knows nothing of bones; <see cref="PlayerSkeleton"/> fits the leg
/// joints to the result. Runs on frames where the player is not drawn, too, so nobody comes into view
/// mid-stumble. Distances are Quake units, angles radians.</para>
/// </summary>
public sealed class PlayerGait
{
    /// <summary>What the player's body is doing now. Yaw is where it faces, in radians.
    /// Riding is standing on something that moves by itself, such as a lift, whose motion is not in Velocity.</summary>
    public readonly record struct Body(Vector3 Origin, Vector3 Velocity, float Yaw, bool OnGround, bool Ducked, bool Riding = false);

    /// <summary>
    /// A boot. Position is the point of the sole under the foot bone when the boot is flat: pitch then turns the
    /// boot about its heel (toes up) or its ball (heel up), which is what keeps the contact still in a roll.
    /// Load is 1 on the ground and rises to it just before touchdown: how much the hips must respect its reach.
    /// </summary>
    public readonly record struct Boot(Vector3 Position, float Yaw, float Pitch, float Toe, Vector3 Normal, float Load)
    {
        public bool Planted => Load >= 1f;
        /// <summary>1 when only the ankle holds the boot, 0 when the ground does, and soft in between.</summary>
        public float Free { get; init; }
    }

    private enum Mode { Planted, Swing, Air }

    private struct Foot
    {
        public Mode Mode;
        public Boot Out;
        public Vector3 Speed;                       // of Out, for carrying motion across a change of mode
        public float PitchSpeed;
        public Vector3 At, Normal;                  // where it stands, or left the ground
        public float Heading, FromHeading;
        public float Stance;                        // 0 touchdown .. 1 toe-off
        public float Swing, From, Rate;             // progress of the path, where in the swing it began, 1/s
        public float Size;                          // 0..1, how much of a full step this is
        public Vector3 Goal, GoalNormal;
        public float GoalHeading;
        public Spring GoalRise;
        public bool HasGoal, StepUp, Changed;       // Changed: the mode is new, blend from the last pose
        public float Tip;                           // extra pitch to keep a standing boot in reach
        public float Push;                          // seconds left of a take-off push
        public Vector3 Rel, RelSpeed;               // airborne, measured from the soles of the moving body
        public Spring AirPitch, AirHeading;
        public Vector3 Fix, FixSpeed;               // fading difference to the pose before the last change
        public Spring FixPitch, Free;
        public float FixHeading;
    }

    internal struct Spring
    {
        public float Value, Speed;

        // Critically damped, exact for any step.
        public void Step(float target, float rate, float dt)
        {
            float x = Value - target, decay = MathF.Exp(-rate * dt), carry = (Speed + rate * x) * dt;
            Speed = (Speed - rate * carry) * decay;
            Value = target + (x + carry) * decay;
        }
    }

    private const float Gravity = 800f, Tau = MathF.Tau;

    private readonly PlayerLegRig _rig;
    private readonly float _scale;
    private readonly Foot[] _feet = new Foot[2];
    private Body _body;
    private bool _started, _air, _running, _backward;
    private Vector2 _velocity, _acceleration, _travel = Vector2.UnitX;
    private float _phase, _airTime, _fall, _still, _slow, _settle, _arrival;
    private int _lead;                              // the leg in front in a jump
    private Spring _move, _run, _vigor, _duck, _hipYaw, _along, _across, _sag, _bank, _bob, _sway, _roll, _twist, _tilt, _leanX, _leanY, _drop, _pace, _beat, _sit;
    private PlayerPosture.Swing _brace;
    private Vector2 _surge; // tilt and shift of the hips, forward and back twice a cycle
    private float _sagRate = 16f, _stair, _climb;
    private float _launch, _launchTime = float.PositiveInfinity, _launchRise, _launchPart, _launchSpeed;
    private Vector4 _swingFix;                      // bob, sway, roll and twist left over from a phase jump

    internal PlayerGait(PlayerLegRig rig)
    {
        _rig = rig;
        _scale = rig.Scale;
    }

    internal PlayerLegRig Rig => _rig;

    /// <summary>Called each time a boot comes down, from inside <see cref="Advance"/>.</summary>
    public Action<Footfall>? Touchdown { get; set; }

    /// <summary>0 at the left boot's touchdown, 0.5 at the right one's.</summary>
    public float Phase => _phase;
    /// <summary>Cycles of two steps per second at the present speed.</summary>
    public float Rate { get; private set; }
    /// <summary>Share of the cycle each boot spends on the ground at the present speed.</summary>
    public float Duty { get; private set; } = 0.6f;
    public bool Airborne => _air;
    /// <summary>Stepping in rhythm, as against standing or shuffling.</summary>
    public bool Running => _running && !_air;
    public Boot LeftBoot => _feet[0].Out;
    public Boot RightBoot => _feet[1].Out;

    // What the pelvis does. Move goes from the clip's own standing pelvis (0) to one squared to the legs (1).
    internal float Move => _move.Value;
    internal float HipYaw => _hipYaw.Value;
    internal float Crouch => Math.Clamp(_duck.Value, 0f, 1f);
    internal float Twist => _twist.Value;
    internal float Roll => _roll.Value;
    internal float Tilt => _tilt.Value + _surge.X;
    // How far the knees have let the body down, or how far it has yet to follow the origin into a jump.
    private float Sunk => _sag.Value + _brace.Value + _launch;
    internal Vector3 PelvisShift => new(_leanX.Value, _leanY.Value, _bob.Value + Sunk + _sit.Value + _stair);
    internal float Sway => _sway.Value;
    internal float HipHeight { get; private set; }
    internal float PelvisX => _surge.Y + float.Lerp(-1.5f * _scale, _rig.DuckPelvisX, Math.Clamp(_duck.Value, 0, 1));
    internal Body Current => _body;
    internal PlayerPosture Posture { get; } = new();
    /// <summary>What the trunk was last told about the legs.</summary>
    internal PlayerPosture.Drive Drive { get; private set; }

    internal void Reset() => _started = false;

    /// <summary>Advance to where the body is now, <paramref name="dt"/> seconds after the last call.</summary>
    public void Advance(in Body body, float dt, GroundProbe? probe = null)
    {
        Vector3 step = body.Origin - _body.Origin;
        float reach = 40f + 3f * MathF.Max(body.Velocity.Length(), _body.Velocity.Length()) * dt;
        if (!_started || dt > 0.5f)
        {
            Start(body, probe);
            return;
        }
        if (dt <= 0f) { Carry(body); return; }
        if (step.LengthSquared() > reach * reach) Carry(body); // teleported: bring the pose along

        // Short steps keep the springs and the brief contacts of a sprint the same at every frame rate.
        int steps = Math.Clamp((int)MathF.Ceiling(dt / 0.0125f), 1, 16);
        if (_air && !body.OnGround && body.Velocity.Z > 100f && _body.Velocity.Z < -60f && _arrival < dt + 0.05f)
            Bounce(body, dt, probe);
        Body from = _body;
        float turn = Wrap(body.Yaw - from.Yaw);
        for (int i = 1; i <= steps; i++)
        {
            float t = (float)i / steps;
            Step(i == steps ? body : body with
            {
                Origin = Vector3.Lerp(from.Origin, body.Origin, t),
                Velocity = Vector3.Lerp(from.Velocity, body.Velocity, t),
                Yaw = from.Yaw + turn * t,
            }, dt / steps, probe, look: i == steps);
        }
    }

    // ------------------------------------------------------------------------------------------------
    //  Starting, and moving without walking
    // ------------------------------------------------------------------------------------------------

    private void Start(in Body b, GroundProbe? probe)
    {
        _started = true;
        _body = b;
        _air = !b.OnGround;
        _running = _backward = false;
        _velocity = new(b.Velocity.X, b.Velocity.Y);
        _acceleration = default;
        _travel = _velocity.Length() > 20f ? Vector2.Normalize(_velocity) : Facing(b.Yaw);
        Posture.Reset();
        _phase = _airTime = _fall = _still = _slow = _settle = _stair = _climb = 0f;
        _arrival = float.PositiveInfinity;
        _swingFix = default;
        _move = _run = _vigor = _duck = _hipYaw = _along = _across = _sag = _bank = _bob = _sway = _roll = _twist = _tilt = _leanX = _leanY = _drop = _beat = _sit = default;
        _brace = default;
        _launch = _launchSpeed = 0f;
        _launchTime = float.PositiveInfinity;
        _surge = default;
        _duck.Value = b.Ducked ? 1f : 0f;
        _pace.Value = _velocity.Length() / _scale;
        _move.Value = Smooth(25f, 110f, _velocity.Length() / _scale);
        _run.Value = Smooth(90f, 280f, _velocity.Length() / _scale);
        _vigor.Value = Smooth(10f, 120f, _velocity.Length() / _scale);
        for (int i = 0; i < 2; i++)
        {
            ref Foot f = ref _feet[i];
            f = default;
            var (at, heading) = Home(i, b, 0);
            f.At = Floor(at, b, probe, out f.Normal);
            f.Heading = heading;
            f.Stance = 0.4f;
            f.Out = new(f.At, heading, 0, 0, f.Normal, _air ? 0f : 1f);
            if (_air)
            {
                f.Mode = Mode.Air;
                f.Rel = f.At - Soles(b);
                f.AirHeading.Value = heading;
            }
        }
        Step(b, 1e-4f, probe, look: true);
    }

    // Take the pose to another place unchanged.
    private void Carry(in Body b)
    {
        float turn = Wrap(b.Yaw - _body.Yaw);
        Vector3 from = _body.Origin;
        Turned rotate = new(turn);
        Vector3 to = b.Origin;
        Vector3 Bring(Vector3 p) => to + rotate.Apply(p - from);
        for (int i = 0; i < 2; i++)
        {
            ref Foot f = ref _feet[i];
            f.At = Bring(f.At);
            f.Goal = Bring(f.Goal);
            f.Speed = rotate.Apply(f.Speed);
            f.Rel = rotate.Apply(f.Rel);
            f.RelSpeed = rotate.Apply(f.RelSpeed);
            f.Heading += turn;
            f.FromHeading += turn;
            f.GoalHeading += turn;
            f.AirHeading.Value += turn;
            f.Out = f.Out with { Position = Bring(f.Out.Position), Yaw = f.Out.Yaw + turn };
        }
        Vector3 v = rotate.Apply(new(_velocity, 0)), a = rotate.Apply(new(_acceleration, 0)), d = rotate.Apply(new(_travel, 0));
        _velocity = new(v.X, v.Y);
        _acceleration = new(a.X, a.Y);
        _travel = new(d.X, d.Y);
        _body = b;
    }

    private readonly struct Turned(float radians)
    {
        private readonly float _s = MathF.Sin(radians), _c = MathF.Cos(radians);
        public Vector3 Apply(Vector3 p) => new(p.X * _c - p.Y * _s, p.X * _s + p.Y * _c, p.Z);
    }

    // ------------------------------------------------------------------------------------------------
    //  One step
    // ------------------------------------------------------------------------------------------------

    // Look is false on the in-between steps of a long frame: goals are only traced again once a frame.
    private void Step(in Body b, float dt, GroundProbe? probe, bool look)
    {
        // The plan follows a slightly softened velocity, so that a reversal bends the paths of the boots
        // instead of snapping their goals from one side to the other.
        Soften(new Vector2(b.Velocity.X, b.Velocity.Y), dt);
        float speed = _velocity.Length() / _scale;
        if (speed > 15f) _travel = Vector2.Normalize(_velocity);

        // A step down or a slope can lose the floor for a moment without it being a fall.
        _airTime = b.OnGround ? 0f : _airTime + dt;
        bool air = !b.OnGround && (b.Velocity.Z > 100f || _airTime > 0.07f);
        if (air) _fall = MathF.Max(0f, -b.Velocity.Z);
        TrackStairs(b, dt, air);
        if (b.Riding && !air && !_air) Ride(b, dt);

        _duck.Step(b.Ducked ? 1f : 0f, 16f, dt);
        _move.Step(Smooth(25f, 110f, speed), 13f, dt);
        _run.Step(Smooth(90f, 280f, speed), 12f, dt);
        float soon = Ahead(0.16f).Velocity.Length() / _scale;
        _vigor.Step(Smooth(10f, 120f, soon) * Smooth(0.2f, 0.9f, soon / MathF.Max(speed, 1f)), 40f, dt);
        TurnHips(b, speed, dt);

        float duck = Math.Clamp(_duck.Value, 0f, 1f), run = Math.Clamp(_run.Value, 0f, 1f);
        // The rhythm outlasts a sudden stop or reversal, in quick short steps.
        _pace.Step(speed, speed > _pace.Value ? 26f : 8f, dt);
        float pace = MathF.Max(_pace.Value, 1f);
        float rate = float.Lerp(0.75f + 3.0f * pace / (pace + 330f), 1.10f + 3.2f * pace / (pace + 200f), duck);
        float contact = float.Lerp(float.Lerp(34f, 41f, run), 30f, duck);
        // Hips open far to the front and back but hardly to the side. What a step has to cover across them is done
        // in more and shorter ones, or the player would run in the splits.
        float aside = Math.Clamp(_across.Value * _across.Value, 0f, 1f);
        rate *= 1f + 0.55f * aside;
        contact *= 1f - 0.65f * aside;
        Rate = rate;
        Duty = Math.Clamp(contact * rate / pace, 0.12f, 0.62f);

        if (air && !_air) TakeOff(b, speed);
        else if (!air && _air)
        {
            float before = Math.Clamp((_body.Origin.Z - b.Origin.Z) / (MathF.Max(_fall, 1f) * dt), 0f, 1f) * dt;
            Land(b, speed, probe);
            NotBefore(before);
        }
        _air = air;
        Launch(b.Origin.Z - _body.Origin.Z, dt);
        if (_air && look) FindFloor(b, probe);
        else _arrival -= dt;

        if (!_air) Pace(b, speed, rate, dt);
        for (int i = 0; i < 2; i++)
        {
            ref Foot f = ref _feet[i];
            Boot next = f.Mode switch
            {
                Mode.Planted => Stand(ref f, i, b, dt),
                Mode.Swing => Swing(ref f, i, b, rate, contact, dt, probe, look),
                _ => Fly(ref f, i, b, speed, dt),
            };
            if (f.Changed) Blend(ref f, next);
            f.Changed = false;
            Fade(ref f, ref next, dt);
            f.Free.Step(f.Mode switch { Mode.Planted => 0f, Mode.Swing => 1f - Smooth(0.6f, 1f, f.Swing), _ => Smooth(0f, 0.12f, _arrival) }, 45f, dt);
            next = next with { Free = f.Free.Value };
            f.Speed = (next.Position - f.Out.Position) / dt;
            f.PitchSpeed = (next.Pitch - f.Out.Pitch) / dt;
            f.Out = next;
        }
        MoveHips(b, speed, dt);
        CarryTrunk(b, dt);
        _body = b;
    }

    private void Soften(Vector2 target, float dt)
    {
        const float rate = 26f;
        Vector2 x = _velocity - target;
        float decay = MathF.Exp(-rate * dt);
        Vector2 carry = (_acceleration + rate * x) * dt;
        _acceleration = (_acceleration - rate * carry) * decay;
        _velocity = target + (x + carry) * decay;
    }

    // Climbing stairs lifts the origin in jerks. Follow its average climb and let the jerks fade, which leaves
    // the hips on a smooth line while the boots stand on the actual treads.
    private void TrackStairs(in Body b, float dt, bool air)
    {
        float rise = b.Origin.Z - _body.Origin.Z;
        _stair *= MathF.Exp(-11f * dt);
        if (air || _air || b.Riding) { _climb = 0f; return; }
        _stair = Math.Clamp(_stair - (rise - _climb * dt), -16f, 16f);
        _climb += (rise / dt - _climb) * (1f - MathF.Exp(-9f * dt));
        if (MathF.Abs(_climb) < 0.01f) _climb = 0f;
    }

    // On a lift or a train the boots travel with the player, less what the player walks.
    private void Ride(in Body b, float dt)
    {
        Vector3 along = b.Origin - _body.Origin - new Vector3(b.Velocity.X, b.Velocity.Y, 0f) * dt;
        float level = b.Origin.Z - PlayerLegRig.FeetBelowOrigin, settle = 1f - MathF.Exp(-14f * dt);
        for (int i = 0; i < 2; i++)
        {
            ref Foot f = ref _feet[i];
            f.At += along;
            f.At.Z += (level - f.At.Z) * settle;
            f.Goal += along;
            f.Out = f.Out with { Position = f.Out.Position + along };
        }
    }

    // The hips turn toward the way the player runs while the chest keeps the aim, as Quake 3's legs do. Past a
    // right angle they turn the other way and the legs run backwards.
    private const float MostTurn = 0.98f; // reaches some 50 degrees in a pure strafe

    private void TurnHips(in Body b, float speed, float dt)
    {
        float angle = Wrap(MathF.Atan2(_travel.Y, _travel.X) - b.Yaw);
        if (_backward ? MathF.Abs(angle) < 1.48f : MathF.Abs(angle) > 1.83f) _backward = !_backward;
        float toward = _backward ? Wrap(angle + MathF.PI) : angle;
        float turned = MostTurn * MathF.Tanh(toward / 1.15f) * (_backward ? 0.8f : 1f);

        // Standing, the hips give way to half of what the feet have not followed yet.
        float behind = 0f;
        for (int i = 0; i < 2; i++)
            behind += 0.5f * Wrap(_feet[i].Out.Yaw - Home(i, b, 0).Heading);
        behind = Math.Clamp(0.55f * behind, -0.6f, 0.6f);
        float move = Smooth(25f, 90f, speed);
        // A pelvis has weight: changing sides, it comes round over a step or so.
        _hipYaw.Step(float.Lerp(_air ? 0f : behind, turned, move), float.Lerp(14f, 9f, move), dt);

        Vector2 forward = Facing(b.Yaw + _hipYaw.Value), left = new(-forward.Y, forward.X);
        _along.Step(Vector2.Dot(_travel, forward), 18f, dt);
        _across.Step(Vector2.Dot(_travel, left), 18f, dt);
    }

    // ------------------------------------------------------------------------------------------------
    //  Timing: who lifts and who lands
    // ------------------------------------------------------------------------------------------------

    private float LegPhase(int i)
    {
        float c = _phase + 0.5f * i;
        return c - MathF.Floor(c);
    }

    private void Pace(in Body b, float speed, float rate, float dt)
    {
        float now = new Vector2(b.Velocity.X, b.Velocity.Y).Length() / _scale;
        // A reversal passes through zero without being a stop.
        _slow = speed > 22f && (now > 5f || speed > 55f) ? 0f : _slow + dt;
        // The last bit of a stop is no step of a run any more, but one onto the stance.
        var (_, soon) = Ahead(0.1f);
        bool halting = speed < 110f && soon.Length() < 0.35f * _velocity.Length();
        bool running = _running ? _slow < (now > 5f ? 0.1f : 0.03f) && !halting : speed > 38f && now > 20f && !halting;
        if (running && !_running) StartRunning(b);
        _running = running;
        _still = running ? 0f : _still + dt;
        if (!running)
        {
            Shuffle(b, dt);
            return;
        }

        _settle = 1.2f; // whatever stops us, finish on a proper stance
        float before0 = LegPhase(0), before1 = LegPhase(1);
        _phase += rate * dt;
        _phase -= MathF.Floor(_phase);
        for (int i = 0; i < 2; i++)
        {
            ref Foot f = ref _feet[i];
            float c = LegPhase(i), before = i == 0 ? before0 : before1;
            if (f.Mode == Mode.Planted)
            {
                f.Stance = MathF.Max(f.Stance, Math.Clamp(c / Duty, 0f, 1f));
                if (c >= Duty || Overstretched(f, i, b) && f.Stance > 0.3f) Lift(ref f, c > Duty ? (c - Duty) / (1f - Duty) : 0f, 1f);
            }
            if (f.Mode == Mode.Swing)
            {
                float left = 1f - before;
                float was = f.Swing;
                if (c < before || left <= 1e-4f) f.Swing = 1f;
                else f.Swing += (1f - f.Swing) * MathF.Min(1f, (c - before) / left);
                f.Rate = (f.Swing - was) / dt; // to go on with when the rhythm ends
                if (f.Swing >= 0.9999f) Plant(i, 0f);
            }
        }
    }

    // Set off with the boot that is furthest behind; the other one carries the body meanwhile.
    private void StartRunning(in Body b)
    {
        for (int i = 0; i < 2; i++)
            if (_feet[i].Mode == Mode.Swing)
            {
                // Mid-shuffle already. Fit the rhythm around that step.
                SetPhase(Duty + (1f - Duty) * _feet[i].Swing - 0.5f * i);
                return;
            }
        float l = Behind(0, b), r = Behind(1, b);
        int first = l > r ? 0 : 1;
        SetPhase(Duty - 0.5f * first);
        _feet[first].Stance = 1f;
        _feet[1 - first].Stance = 0.3f;
    }

    private float Behind(int i, in Body b)
    {
        Vector3 away = b.Origin - _feet[i].Out.Position;
        return Vector2.Dot(new(away.X, away.Y), _travel);
    }

    // Hip bob and sway are read off the phase. When it jumps, keep them where they were and let the
    // difference fade.
    private void SetPhase(float phase)
    {
        Vector4 before = Rhythm();
        _phase = phase - MathF.Floor(phase);
        _swingFix += before - Rhythm();
    }

    // Standing, a boot steps once the body has moved or turned away from it: late while the player looks around,
    // and until the stance is right again once it has begun.
    private void Shuffle(in Body b, float dt)
    {
        _settle = MathF.Max(0f, _settle - dt);
        for (int i = 0; i < 2; i++)
        {
            ref Foot f = ref _feet[i];
            if (f.Mode == Mode.Planted)
                f.Stance += (0.4f - f.Stance) * (1f - MathF.Exp(-14f * dt)); // let a raised heel down
            else if (f.Mode == Mode.Swing)
            {
                f.Rate += (Math.Clamp(f.Rate, 2.9f, 4.6f) - f.Rate) * (1f - MathF.Exp(-12f * dt));
                f.Swing += f.Rate * dt;
                if (f.Swing >= 1f) { Plant(i, 0.35f); _still = 0f; }
            }
        }
        if (_feet[0].Mode != Mode.Planted || _feet[1].Mode != Mode.Planted || _still < 0.05f) return;

        float far = _settle > 0f ? 2.5f : 9f, wide = _settle > 0f ? 0.16f : 0.62f;
        int worst = -1;
        float most = 1f;
        for (int i = 0; i < 2; i++)
        {
            var (at, heading) = Home(i, b, 0);
            Vector2 off = at + Ahead(1f).Shift - new Vector2(_feet[i].At.X, _feet[i].At.Y);
            float turn = MathF.Abs(Wrap(heading - _feet[i].Heading));
            float need = MathF.Max(off.Length() / (far * _scale), turn / wide);
            if (Overstretched(_feet[i], i, b)) need += 2f;
            if (need > most) { most = need; worst = i; }
        }
        if (worst < 0) return;
        ref Foot w = ref _feet[worst];
        var home = Home(worst, b, 0);
        float distance = (home.At - new Vector2(w.At.X, w.At.Y)).Length() / _scale + 14f * MathF.Abs(Wrap(home.Heading - w.Heading));
        Lift(ref w, 0f, Math.Clamp(0.2f + distance / 45f, 0.25f, 0.7f));
        w.Rate = Math.Clamp(2.9f + 0.035f * distance, 2.9f, 4.6f);
        _settle = MathF.Max(_settle, 0.7f);
    }

    private const float HighestHeel = -1.1f, HighestToes = 0.6f;

    // Even on tiptoe, with the hips a little lower, the leg does not get there.
    private bool Overstretched(in Foot f, int i, in Body b) => Stretch(f, i, b, Tiptoe(f, b)) > 1.06f;

    // A boot behind the body reaches further on its toes, one in front of it on its heel.
    private float Tiptoe(in Foot f, in Body b) =>
        Vector2.Dot(new Vector2(f.At.X - b.Origin.X, f.At.Y - b.Origin.Y), Facing(f.Heading)) > 0f ? HighestToes : HighestHeel;

    // Distance from the hip to the ankle of a standing boot, as a share of the leg, with the boot pitched so.
    private float Stretch(in Foot f, int i, in Body b, float pitch)
    {
        PlayerLegRig.Leg leg = i == 0 ? _rig.Left : _rig.Right;
        Vector2 fwd = Facing(b.Yaw + _hipYaw.Value), left = new(-fwd.Y, fwd.X);
        Vector2 hip = new Vector2(b.Origin.X, b.Origin.Y) + fwd * PelvisX + left * (leg.Side * _rig.HipWidth + _sway.Value);
        float height = b.Origin.Z - PlayerLegRig.FeetBelowOrigin + HipHeight + _bob.Value + Sunk + _stair - _drop.Value;
        Vector3 pivot = pitch > 0f ? leg.Heel : leg.Ball;
        Vector3 ankle = pivot + PlayerLegRig.Pitch(pitch).Rotate(leg.Ankle - pivot);
        Vector2 at = new Vector2(f.At.X, f.At.Y) + Facing(f.Heading) * ankle.X;
        return new Vector3(at - hip, f.At.Z + ankle.Z - height).Length() / leg.Length;
    }

    // Tip the boot as far as the leg needs to reach it.
    private float Reaching(in Foot f, int i, in Body b, float pitch)
    {
        const float straight = 0.975f;
        float low = pitch, high = Tiptoe(f, b);
        if (high < 0f ? pitch <= high : pitch >= high) return pitch;
        if (Stretch(f, i, b, pitch) <= straight) return pitch;
        if (Stretch(f, i, b, high) > straight) return Stretch(f, i, b, high) < Stretch(f, i, b, pitch) ? high : pitch;
        for (int k = 0; k < 9; k++)
        {
            float middle = 0.5f * (low + high);
            if (Stretch(f, i, b, middle) > straight) low = middle;
            else high = middle;
        }
        return high;
    }

    private static void Lift(ref Foot f, float from, float size)
    {
        f.Mode = Mode.Swing;
        f.At = f.Out.Position;
        f.FromHeading = f.Out.Yaw;
        f.Swing = 0f;
        f.From = Math.Clamp(from, 0f, 0.8f);
        f.Size = size;
        f.HasGoal = false;
        f.Rate = 3.4f;
        f.Push = f.Tip = 0f;
        f.Changed = true;
    }

    private void Plant(int leg, float stance)
    {
        ref Foot f = ref _feet[leg];
        f.Mode = Mode.Planted;
        f.At = f.Goal;
        f.Normal = f.GoalNormal;
        f.Heading = f.GoalHeading;
        f.Stance = stance;
        f.Push = f.Tip = 0f;
        f.Changed = true;
        Report(leg, _running ? 0.5f + 0.4f * Math.Clamp(_run.Value, 0f, 1f) : 0.4f);
    }

    private void Report(int leg, float strength)
        => Touchdown?.Invoke(new Footfall(leg == 0, _feet[leg].At, _feet[leg].Heading, _feet[leg].Normal, strength));

    // Start from the pose on screen and let the difference to the new plan fade, keeping its speed.
    private static void Blend(ref Foot f, in Boot plan)
    {
        f.Fix = f.Out.Position - plan.Position;
        f.FixSpeed = f.Speed;
        f.FixPitch.Value = f.Out.Pitch - plan.Pitch;
        f.FixPitch.Speed = Math.Clamp(f.PitchSpeed, -10f, 10f);
        f.FixHeading = Wrap(f.Out.Yaw - plan.Yaw);
        if (!plan.Planted) return;
        // On the floor: no sliding on, and not through it.
        f.Fix.Z = MathF.Max(f.Fix.Z, 0f);
        f.FixSpeed = new(0, 0, Math.Clamp(f.Speed.Z, -FixRate * f.Fix.Z, 0f));
        f.FixPitch.Speed = Math.Clamp(f.PitchSpeed, -FixRate * MathF.Abs(f.FixPitch.Value), FixRate * MathF.Abs(f.FixPitch.Value));
    }

    private const float FixRate = 28f;

    private static void Fade(ref Foot f, ref Boot next, float dt)
    {
        const float rate = FixRate;
        float decay = MathF.Exp(-rate * dt);
        Vector3 carry = (f.FixSpeed + rate * f.Fix) * dt;
        f.FixSpeed = (f.FixSpeed - rate * carry) * decay;
        f.Fix = (f.Fix + carry) * decay;
        f.FixPitch.Step(0f, rate, dt);
        f.FixHeading *= decay;
        next = next with
        {
            Position = next.Position + f.Fix, Pitch = next.Pitch + f.FixPitch.Value, Yaw = next.Yaw + f.FixHeading,
        };
    }

    // ------------------------------------------------------------------------------------------------
    //  Boots on the ground and in a step
    // ------------------------------------------------------------------------------------------------

    private Boot Stand(ref Foot f, int i, in Body b, float dt)
    {
        PlayerLegRig.Leg leg = i == 0 ? _rig.Left : _rig.Right;
        if (f.Push > 0f)
        {
            // Pushing off: the heel comes up fast and the leg straightens until it can't reach any more.
            f.Push -= dt;
            f.Stance = MathF.Min(1f, f.Stance + dt * 14f);
            if (f.Push <= 0f || Overstretched(f, i, b)) Leave(ref f, b);
        }
        float pitch = StancePitch(f.Stance);
        float still = 1f - Math.Clamp(_move.Value, 0f, 1f);
        if (still > 0.01f && f.Push <= 0f)
        {
            var stand = float.Lerp(leg.Idle.Pitch, leg.Duck.Pitch, Math.Clamp(_duck.Value, 0f, 1f));
            pitch = float.Lerp(pitch, MathF.Min(pitch, stand), still);
        }
        f.Tip += (Reaching(f, i, b, pitch) - pitch - f.Tip) * (1f - MathF.Exp(-38f * dt));
        pitch += f.Tip;
        return new(f.At, f.Heading, pitch, ToeBend(pitch, 1f), f.Normal, 1f);
    }

    private Boot Swing(ref Foot f, int i, in Body b, float rate, float contact, float dt, GroundProbe? probe, bool look)
    {
        float s = f.Swing, q = f.From + (1f - f.From) * s;
        float remaining = _running ? (1f - LegPhase(i)) / rate : (1f - s) / MathF.Max(f.Rate, 1f);
        var (at, heading) = Landing(i, b, remaining, contact);
        Vector3 normal = f.GoalNormal, ground = new(at, f.Goal.Z);
        if (look || !f.HasGoal) ground = Tread(ref f, s, at, heading, b, probe, out normal);
        // A goal that jumps, as at the edge of a stair, is approached over a few frames.
        float ease = f.HasGoal ? 1f - MathF.Exp(-32f * dt) : 1f;
        f.GoalRise = f.HasGoal ? f.GoalRise : default;
        f.GoalRise.Value = f.HasGoal ? f.Goal.Z : ground.Z;
        f.GoalRise.Step(ground.Z, 24f, dt);
        f.Goal = Vector3.Lerp(f.Goal, ground, ease) with { Z = f.GoalRise.Value };
        f.GoalNormal = Vector3.Normalize(Vector3.Lerp(f.HasGoal ? f.GoalNormal : normal, normal, ease));
        f.GoalHeading = f.HasGoal ? f.GoalHeading + Wrap(heading - f.GoalHeading) * ease : heading;
        f.HasGoal = true;

        float along = s * s * (3f - 2f * s);
        // Going sideways the boot travels evenly until it brakes for the ground, so that it neither trails far behind
        // nor shoots out in front.
        const float brake = 0.7f, even = 2f / (1f + brake);
        float evenly = s < brake ? even * s : 1f - even * (1f - s) * (1f - s) / (2f * (1f - brake));
        along = float.Lerp(along, evenly, Math.Clamp(1.7f * _across.Value * _across.Value, 0f, 1f));
        float size = f.Size < 1f ? f.Size : float.Lerp(0.4f, 1f, Vigor);
        float climb = f.Goal.Z - f.At.Z;
        // The hips climb steadily, so the boot does too: early on it only has to be over the edge ahead of it.
        float steep = Math.Clamp(MathF.Abs(climb) / (40f * _scale), 0f, 1f);
        float up = climb > 0f ? Smooth(0f, float.Lerp(0.6f, 0.85f, steep), s) : float.Lerp(s, along, 0.5f);
        // Pass the other leg on the outside instead of through it.
        Vector2 side = Facing(b.Yaw + _hipYaw.Value);
        side = new Vector2(-side.Y, side.X) * (i == 0 ? 1f : -1f);
        float clear = 4f * q * (1f - q) * _scale * (1.2f + 1.2f * MathF.Abs(_across.Value)) * MathF.Max(0.3f, _move.Value);
        Vector3 position = new(
            float.Lerp(f.At.X, f.Goal.X, along) + side.X * clear,
            float.Lerp(f.At.Y, f.Goal.Y, along) + side.Y * clear,
            f.At.Z + climb * up + StepLift(q) * size * (1f - 0.5f * steep));
        if (climb > 0f) position.Z += 0.4f * climb * (1f - steep) * s * (1f - s);
        float pitch = SwingPitch(q) * size * (1f - 0.25f * steep);
        return new(position, f.FromHeading + Wrap(f.GoalHeading - f.FromHeading) * along, pitch,
            ToeBend(pitch, 1f - Smooth(0f, 0.3f, q)), Vector3.Normalize(Vector3.Lerp(f.Normal == default ? Vector3.UnitZ : f.Normal, f.GoalNormal, along)), 0.98f * Smooth(0.72f, 1f, s));
    }

    /// <summary>The boot's place in the standing pose, <paramref name="ahead"/> seconds from now.</summary>
    private (Vector2 At, float Heading) Home(int i, in Body b, float ahead)
    {
        PlayerLegRig.Leg leg = i == 0 ? _rig.Left : _rig.Right;
        float duck = Math.Clamp(_duck.Value, 0f, 1f);
        Vector2 at = Vector2.Lerp(leg.Idle.At, leg.Duck.At, duck), fwd = Facing(b.Yaw);
        return (new Vector2(b.Origin.X, b.Origin.Y) + (ahead > 0f ? Ahead(ahead).Shift : default) + fwd * at.X + new Vector2(-fwd.Y, fwd.X) * at.Y,
            b.Yaw + float.Lerp(leg.Idle.Yaw, leg.Duck.Yaw, duck));
    }

    // Where to put the boot down: under the hip at that moment, plus the share of the ground contact that lies
    // ahead of it. Sprinters land closer under the body than walkers and push off further behind it.
    private (Vector2 At, float Heading) Landing(int i, in Body b, float remaining, float contact)
    {
        var (shift, velocity) = Ahead(remaining);
        float speed = velocity.Length() / _scale, move = Smooth(18f, 80f, speed);
        // Coming to a stop, the stance is taken up where the body will stand.
        var home = Home(i, b, speed < 0.8f * _velocity.Length() / _scale ? 1f : remaining);
        if (move <= 0f) return home;
        PlayerLegRig.Leg leg = i == 0 ? _rig.Left : _rig.Right;
        float run = Math.Clamp(_run.Value, 0f, 1f), yaw = b.Yaw + _hipYaw.Value;
        float width = float.Lerp(0.95f, 0.55f, run) * _rig.HipWidth + (0.2f * MathF.Abs(_across.Value) + 0.4f * _duck.Value) * _rig.HipWidth;
        float ahead = MathF.Min(contact, Duty * speed / Rate) * float.Lerp(0.50f, 0.36f, run);
        if (_along.Value < 0f) ahead *= 1f - 0.15f * _along.Value;
        Vector2 fwd = Facing(yaw), left = new(-fwd.Y, fwd.X);
        // The sole reaches further ahead of the ankle than behind it.
        Vector2 at = new Vector2(b.Origin.X, b.Origin.Y) + shift + fwd * (PelvisX - 1.5f * _scale)
            + left * (leg.Side * width) + _travel * (ahead * _scale);
        float heading = yaw + leg.Side * float.Lerp(0.16f, 0.05f, run) + 0.25f * _across.Value * MathF.Max(0f, _along.Value + 0.3f);
        return (Vector2.Lerp(home.At, at, move), home.Heading + Wrap(heading - home.Heading) * move);
    }

    private static Vector3 Soles(in Body b) => b.Origin with { Z = b.Origin.Z - PlayerLegRig.FeetBelowOrigin };

    // The floor for a whole boot: with a step right in front of the toes, the boot goes on top of the step.
    // Which of the two it will be is settled while there is still time to steer.
    private Vector3 Tread(ref Foot f, float s, Vector2 at, float heading, in Body b, GroundProbe? probe, out Vector3 normal)
    {
        Vector3 floor = Floor(at, b, probe, out normal);
        if (!f.HasGoal) f.StepUp = false;
        bool settled = s > 0.6f && f.HasGoal;
        if (probe == null || !_running || settled && !f.StepUp) return floor;
        Vector2 toes = Facing(heading) * (8f * _scale);
        Vector3 front = Floor(at + toes, b, probe, out Vector3 other);
        float slope = -(normal.X * toes.X + normal.Y * toes.Y) / normal.Z;
        if (!settled) f.StepUp = front.Z - floor.Z - slope > 4f;
        if (!f.StepUp) return floor;
        normal = other;
        return front;
    }

    private Vector3 Floor(Vector2 at, in Body b, GroundProbe? probe, out Vector3 normal)
    {
        float level = b.Origin.Z - PlayerLegRig.FeetBelowOrigin;
        normal = Vector3.UnitZ;
        if (probe != null && probe(new(at, level + 38f), new(at, level - 30f), out Vector3 point, out Vector3 n) && n.Z > 0.6f)
        {
            normal = n;
            return new(at, point.Z);
        }
        return new(at, level);
    }

    // ------------------------------------------------------------------------------------------------
    //  Shapes of a step
    // ------------------------------------------------------------------------------------------------

    private const float Deg = MathF.PI / 180f;

    // Weights of running forward, backward and sideways, from the way the boots point against the way they go.
    private (float Forward, float Back, float Side) Ways()
    {
        float f = Math.Clamp(_along.Value, -1f, 1f);
        float side = 1f - f * f;
        return f > 0 ? (f * f, 0f, side) : (0f, f * f, side);
    }

    private float StancePitch(float p)
    {
        var (forward, back, side) = Ways();
        float run = Math.Clamp(_run.Value, 0f, 1f), duck = 1f - 0.45f * Math.Clamp(_duck.Value, 0f, 1f);
        float strike = (forward * float.Lerp(20f, 7f, run) - back * 24f - side * 6f) * Vigor;
        float push = (forward * float.Lerp(38f, 52f, run) + side * 26f - back * 9f) * Vigor;
        float down = 1f - Smooth(0f, back > 0.5f ? 0.45f : 0.24f, p);
        float off = MathF.Max(0f, (p - 0.42f) / 0.58f);
        return (strike * down - push * off * off) * duck * Deg;
    }

    private float SwingPitch(float q)
    {
        var (forward, back, side) = Ways();
        float run = Math.Clamp(_run.Value, 0f, 1f), duck = 1f - 0.45f * Math.Clamp(_duck.Value, 0f, 1f);
        float strike = (forward * float.Lerp(20f, 7f, run) - back * 24f - side * 6f) * Vigor;
        float push = forward * float.Lerp(38f, 52f, run) + side * 26f - back * 9f;
        float fold = forward * float.Lerp(46f, 80f, run) + side * float.Lerp(28f, 42f, run) + back * float.Lerp(14f, 40f, run);
        float when = float.Lerp(0.20f, 0.30f, run) * (forward + side) + 0.5f * back;
        float value;
        if (q < when)
        {
            // Leave with the speed the push had, without shooting past the fold.
            float gap = fold - push, start = MathF.Min(2f * push / 0.58f * (1f - Duty) / Duty * when, 2.5f * MathF.Max(gap, 0f));
            float t = q / when;
            value = -(push + Hermite(t, 0f, start, gap, 0f));
        }
        else
        {
            float t = (q - when) / (1f - when);
            value = Hermite(t, -fold, 0f, strike, 0f);
            // Toes up a little before the heel comes down.
            value += (forward * 6f * Vigor) * Smooth(0.45f, 0.8f, t) * (1f - Smooth(0.8f, 1f, t));
        }
        return value * duck * Deg;
    }

    private float StepLift(float q)
    {
        var (forward, back, side) = Ways();
        float run = Math.Clamp(_run.Value, 0f, 1f), fast = Smooth(280f, 600f, _velocity.Length() / _scale);
        float height = forward * (float.Lerp(4.2f, 12.5f, run) + 2.5f * fast) + back * float.Lerp(4f, 9f, run) + side * float.Lerp(4f, 7.5f, run);
        height *= 1f - 0.35f * Math.Clamp(_duck.Value, 0f, 1f);
        float a = 1.25f, z = float.Lerp(1.6f, 1.55f, run), peak = a / (a + z);
        return _scale * height * MathF.Pow(q, a) * MathF.Pow(1f - q, z) / (MathF.Pow(peak, a) * MathF.Pow(1f - peak, z));
    }

    // While the ball of the foot carries weight the toes stay flat under a rising heel.
    private static float ToeBend(float pitch, float weight) => Math.Clamp(-pitch, 0f, 0.8f) * weight;

    private static float Hermite(float t, float a, float ta, float b, float tb)
    {
        float t2 = t * t, t3 = t2 * t;
        return (2 * t3 - 3 * t2 + 1) * a + (t3 - 2 * t2 + t) * ta + (3 * t2 - 2 * t3) * b + (t3 - t2) * tb;
    }

    // ------------------------------------------------------------------------------------------------
    //  Jumping
    // ------------------------------------------------------------------------------------------------

    private const float PushTime = 0.12f, LaunchTime = 0.15f;

    private void TakeOff(in Body b, float speed)
    {
        bool jump = b.Velocity.Z > 100f, rolling = speed > 60f;
        bool left = _feet[0].Mode == Mode.Planted, right = _feet[1].Mode == Mode.Planted;
        int trail;
        if (left && right) trail = rolling ? (Behind(0, b) > Behind(1, b) ? 0 : 1) : _lead;
        else if (left || right) trail = left ? 0 : 1;
        else trail = _feet[0].Swing < _feet[1].Swing ? 0 : 1;
        _lead = 1 - trail;
        if (jump)
        {
            // The knees give a little first. Straight out of a landing they are still taking the fall, and carry on
            // doing so.
            float falling = Smooth(-60f, -160f, _sag.Speed);
            _sagRate = float.Lerp(26f, 19f, falling);
            _sag.Speed -= float.Lerp(0.9f, 0.6f, falling) * MathF.Min(b.Velocity.Z, 400f);
            (_launchTime, _launchRise) = (0f, 0f);
            _launchPart = float.Lerp(float.Lerp(1f, 0.85f, Smooth(60f, 260f, speed)), 0.35f, falling);
            _launchSpeed = -_launchPart * MathF.Min(b.Velocity.Z, 300f * _scale);
        }
        for (int i = 0; i < 2; i++)
        {
            ref Foot f = ref _feet[i];
            if (jump && f.Mode == Mode.Planted && (i == trail || !rolling)) f.Push = PushTime;
            else Leave(ref f, b);
        }
        _running = false;
    }

    // The origin leaves the ground at full speed, which no legs could give it. The body is left behind at first and
    // catches up within LaunchTime, so it is seen to be pushed up, by boots that are still on the ground.
    private void Launch(float rise, float dt)
    {
        _launchTime += dt;
        if (_launchTime >= LaunchTime) { _launch = _launchSpeed = 0f; return; }
        float before = _launch;
        _launchRise += Math.Clamp(rise, 0f, 300f * _scale * dt);
        _launch = -_launchPart * _launchRise * (1f - Smooth(0f, LaunchTime, _launchTime));
        _launchSpeed = (_launch - before) / dt;
    }

    // A jump on the very moment of landing is never seen standing. Touch down and push off with the leg that
    // landed all the same, so a row of hops is run from one leg to the other.
    private void Bounce(in Body b, float dt, GroundProbe? probe)
    {
        float fall = -_body.Velocity.Z, rise = b.Velocity.Z;
        float before = dt * Math.Clamp((rise - (b.Origin.Z - _body.Origin.Z) / dt) / (rise + fall), 0f, 1f);
        _body = _body with { Velocity = b.Velocity };
        float speed = new Vector2(b.Velocity.X, b.Velocity.Y).Length() / _scale;
        Land(_body, speed, probe);
        TakeOff(_body, speed);
        NotBefore(before);
        _arrival = float.PositiveInfinity;
    }

    // A touchdown happens somewhere within a frame; the knees only bend from then on.
    private void NotBefore(float seconds)
    {
        _sag.Value -= _sag.Speed * seconds;
        _brace.Value -= _brace.Speed * seconds;
    }

    // From here on the boot hangs under the body, along with what that has yet to catch up.
    private void Leave(ref Foot f, in Body b)
    {
        f.Mode = Mode.Air;
        f.Push = 0f;
        f.Rel = f.Out.Position - Soles(b) - new Vector3(0f, 0f, _launch);
        f.RelSpeed = f.Speed - b.Velocity - new Vector3(0f, 0f, _launchSpeed);
        f.AirPitch = new Spring { Value = f.Out.Pitch, Speed = f.PitchSpeed };
        f.AirHeading = new Spring { Value = f.Out.Yaw };
        f.Fix = f.FixSpeed = default;
        f.FixPitch = default;
        f.FixHeading = 0f;
    }

    // How long until a falling player lands.
    private void FindFloor(in Body b, GroundProbe? probe)
    {
        const float notice = 0.24f;
        _arrival = float.PositiveInfinity;
        if (b.Velocity.Z >= 0f || probe == null) return;
        float v = -b.Velocity.Z, level = b.Origin.Z - PlayerLegRig.FeetBelowOrigin;
        float down = MathF.Min(400f, v * notice + 0.5f * Gravity * notice * notice);
        if (!probe(b.Origin, new(b.Origin.X, b.Origin.Y, level - down), out Vector3 floor, out _)) return;
        float gap = MathF.Max(0f, level - floor.Z);
        _arrival = (MathF.Sqrt(v * v + 2f * Gravity * gap) - v) / Gravity;
    }

    private Boot Fly(ref Foot f, int i, in Body b, float speed, float dt)
    {
        PlayerLegRig.Leg leg = i == 0 ? _rig.Left : _rig.Right;
        bool lead = i == _lead;
        float up = Math.Clamp(b.Velocity.Z / 260f, -1f, 1f), run = Smooth(60f, 260f, speed);
        var (forward, back, side) = Ways();

        // Rising, at the top, falling. Never at rest in between, so no pose is held.
        float Arc(float rise, float top, float fall) => float.Lerp(top, up > 0f ? rise : fall, MathF.Abs(up));

        // A jump on the spot: push long, tuck, reach down.
        Vector3 still = lead
            ? new(Arc(3f, 7f, 3f), leg.Side * Arc(6f, 7f, 7f), Arc(0f, 13f, 0f))
            : new(Arc(-4f, -7f, -4f), leg.Side * Arc(6f, 7f, 7f), Arc(-1f, 12f, 1f));
        float stillPitch = lead ? Arc(-38f, -20f, -8f) : Arc(-50f, -46f, -16f);

        // A running jump is one long stride along the way we go.
        float along = lead ? Arc(11f, 18f, 13f) : Arc(-22f, -20f, -5f), high = lead ? Arc(17f, 15f, 2f) : Arc(3f, 15f, 12f);
        float pitch = forward * (lead ? Arc(-26f, 0f, 14f) : Arc(-62f, -80f, -44f))
            + back * (lead ? Arc(-34f, -40f, -26f) : Arc(8f, 6f, -4f))
            + side * (lead ? Arc(-16f, -8f, -4f) : Arc(-40f, -46f, -26f));
        along *= forward + 0.75f * back + 0.7f * side;
        high *= forward + 0.75f * back + 0.8f * side;
        Vector2 fwd = Facing(b.Yaw + _hipYaw.Value), across = new(-fwd.Y, fwd.X);
        float width = _rig.HipWidth * float.Lerp(0.85f, 1.3f, side);
        Vector2 runAt = _travel * along * _scale + across * leg.Side * width + fwd * (PelvisX - 1f)
            - across * (6f * _bank.Value * _scale); // swung out of the turn
        // Around the spot the standing pose is built on, which is not quite under the origin.
        Vector2 stand = 0.5f * (Home(0, b, 0).At + Home(1, b, 0).At) - new Vector2(b.Origin.X, b.Origin.Y);
        Vector2 stillAt = (fwd * still.X + across * still.Y) * _scale + Vector2.Lerp(fwd * PelvisX, stand, 0.6f);
        Vector2 at = Vector2.Lerp(stillAt, runAt, run);
        float height = float.Lerp(still.Z, high, run) * _scale;
        pitch = float.Lerp(stillPitch, pitch, run) * Deg;
        float heading = b.Yaw + _hipYaw.Value + leg.Side * float.Lerp(0.2f, 0.08f, run);

        // Long falls: the legs tread air.
        float falling = Smooth(420f, 900f, -b.Velocity.Z);
        if (falling > 0f)
        {
            float wave = MathF.Sin(_airTime * 9f + (lead ? 0f : MathF.PI));
            at += fwd * (5f * falling * wave * _scale);
            height += (4f + 3f * MathF.Cos(_airTime * 9f + (lead ? 0f : MathF.PI))) * falling * _scale;
        }

        // The floor is coming: be in the landing pose when it gets here.
        float rate = 15f, near = 1f - Smooth(0.02f, 0.22f, _arrival);
        if (near > 0f)
        {
            Vector2 landAt;
            float landHeight, landPitch;
            var home = Home(i, b, 0);
            Vector2 homeAt = home.At - new Vector2(b.Origin.X, b.Origin.Y);
            if (lead)
            {
                var step = Landing(i, b, 0f, 40f);
                landAt = Vector2.Lerp(homeAt, step.At - new Vector2(b.Origin.X, b.Origin.Y), run);
                (landHeight, landPitch) = (0f, float.Lerp(-10f * Deg, StancePitch(0f), run));
                heading = Mix(home.Heading, step.Heading, run);
            }
            else
            {
                landAt = Vector2.Lerp(homeAt, _travel * -4f * _scale + across * leg.Side * width, run);
                landHeight = 10f * run * _scale;
                landPitch = float.Lerp(-10f * Deg, pitch, run);
                heading = Mix(home.Heading, heading, run);
            }
            at = Vector2.Lerp(at, landAt, near);
            height = float.Lerp(height, landHeight, near);
            pitch = float.Lerp(pitch, landPitch, near);
            rate += 13f * near;
        }

        Vector3 target = new(at, height), x = f.Rel - target;
        float decay = MathF.Exp(-rate * dt);
        Vector3 carry = (f.RelSpeed + rate * x) * dt;
        f.RelSpeed = (f.RelSpeed - rate * carry) * decay;
        f.Rel = target + (x + carry) * decay;
        f.AirPitch.Step(pitch, rate + 3f, dt);
        f.AirHeading.Step(f.AirHeading.Value + Wrap(heading - f.AirHeading.Value), rate, dt);
        return new(Soles(b) + f.Rel + new Vector3(0f, 0f, _launch), f.AirHeading.Value, f.AirPitch.Value, 0.35f * ToeBend(f.AirPitch.Value, 1f), Vector3.UnitZ, 0f);
    }

    private static float Mix(float a, float b, float t) => a + Wrap(b - a) * t;

    // A kick of 1 takes a spring of this damping BracePeak / BraceRate far.
    private const float BraceRate = 9.5f, BraceDamping = 0.55f, BracePeak = 0.52f;

    private void Land(in Body b, float speed, GroundProbe? probe)
    {
        // The body keeps falling for a moment after the origin has stopped; the legs take it up.
        float impact = MathF.Min(_fall, 900f), run = Smooth(60f, 260f, speed);
        if (impact > 40f)
        {
            float depth = float.Lerp(11f, 6.5f, run) * _scale * (1f - 0.5f * Math.Clamp(_duck.Value, 0f, 1f));
            _sagRate = MathF.Max(float.Lerp(13f, 19f, run), impact / (MathF.E * depth));
            _sag.Speed = -impact;
        }
        // Then they push the body back up, a touch too far, and it settles.
        float hit = impact < 120f ? 0f : MathF.Min(impact / 270f, 1.7f);
        _brace.Speed -= float.Lerp(5.5f, 4f, run) * hit * _scale * (1f - 0.6f * Math.Clamp(_duck.Value, 0f, 1f)) * (BraceRate / BracePeak);
        _fall = 0f;
        float level = b.Origin.Z - PlayerLegRig.FeetBelowOrigin;
        bool rolling = speed > 60f;
        for (int i = 0; i < 2; i++)
        {
            ref Foot f = ref _feet[i];
            if (f.Mode == Mode.Planted) { f.Push = 0f; continue; }
            if (rolling && i != _lead) { Lift(ref f, 0.42f, 1f); f.Normal = Vector3.UnitZ; continue; }
            f.Mode = Mode.Planted;
            f.At = Floor(new(f.Out.Position.X, f.Out.Position.Y), b, probe, out f.Normal);
            f.Heading = f.Out.Yaw;
            f.Stance = rolling ? 0f : 0.35f;
            f.HasGoal = false;
            f.Tip = 0f;
            f.Changed = true;
            Report(i, Footfall.OfLanding(impact));
        }
        if (rolling)
        {
            ref Foot back = ref _feet[1 - _lead];
            SetPhase(-0.5f * _lead);
            _running = true;
            // Carry the trailing leg on from where it hangs.
            back.At = back.Out.Position with { Z = level };
        }
        else
        {
            _running = false;
            _still = -0.12f; // take the landing first, then sort out the feet
            _settle = 1f;
        }
    }

    // ------------------------------------------------------------------------------------------------
    //  Hips
    // ------------------------------------------------------------------------------------------------

    // Bob, sway, roll and twist of the pelvis at this point of the cycle.
    private Vector4 Rhythm()
    {
        float run = Math.Clamp(_run.Value, 0f, 1f), duck = Math.Clamp(_duck.Value, 0f, 1f);
        float middle = _phase - 0.5f * Duty; // 0 when the left leg stands straight under the body
        // A walker vaults over the standing leg. A runner sinks onto it and flies between steps.
        float bob = -float.Lerp(-0.6f, 1.0f, run) * MathF.Cos(2f * Tau * middle);
        float side = MathF.Cos(Tau * middle);
        float reach = MathF.Cos(Tau * (_phase + 0.03f));
        float calm = 1f - 0.5f * duck;
        // The free hip drops as soon as the other leg takes the weight, and is level again before it lands.
        float drop = side + 0.16f * MathF.Cos(3f * Tau * middle - 0.9f);
        return new Vector4(bob * _scale, float.Lerp(2.3f, 1.5f, run) * side * _scale,
            float.Lerp(5.5f, 8f, run) * Deg * drop, -float.Lerp(9f, 14f, run) * Deg * reach * _along.Value) * calm;
    }

    private void MoveHips(in Body b, float speed, float dt)
    {
        _swingFix *= MathF.Exp(-13f * dt);
        Vector4 rhythm = _air || !_running ? default : (Rhythm() + _swingFix) * Math.Clamp(_move.Value, 0f, 1f);
        // Follow closely enough to keep the rhythm, and softly enough to enter and leave it.
        float rate = _air || !_running ? 14f : 60f;
        _bob.Step(rhythm.X, rate, dt);
        // Standing, the weight drifts from one leg to the other.
        float rest = _air || _running ? 0f : Posture.Rest;
        _sway.Step(rhythm.Y + 2.1f * _scale * rest, float.Lerp(rate, 5f, MathF.Abs(rest)), dt);
        // Off the ground the hips go with the legs: the raised knee takes its side up and forward.
        float open = 0f, raised = 0f, top = 0f;
        // Turning in the air, the body lies into the curve like a motorcycle.
        Vector2 west = new(-MathF.Sin(b.Yaw), MathF.Cos(b.Yaw));
        _bank.Step(_air ? MathF.Tanh(Vector2.Dot(_acceleration, west) / (700f * _scale)) : 0f, 9f, dt);
        if (_air)
        {
            Vector3 apart = (_feet[0].Out.Position - _feet[1].Out.Position) / _scale;
            Vector2 ahead = Facing(b.Yaw + _hipYaw.Value);
            open = -11f * Deg * MathF.Tanh((apart.X * ahead.X + apart.Y * ahead.Y) / 18f);
            raised = 6f * Deg * MathF.Tanh(apart.Z / 10f);
            top = 1f - MathF.Min(1f, MathF.Abs(b.Velocity.Z) / 260f);
        }
        _roll.Step(rhythm.Z + 3f * Deg * rest + raised - 8f * Deg * _bank.Value, float.Lerp(rate, 5f, MathF.Abs(rest)), dt);
        _twist.Step(rhythm.W - 2.5f * Deg * rest + open, float.Lerp(rate, 5f, MathF.Abs(rest)), dt);

        // Pushing off tips the hips forward, taking the next step tucks them under again.
        float beat = _beat.Value * Math.Clamp(_move.Value, 0f, 1f) * _along.Value;
        float twice = 2f * Tau * (_phase - 0.5f * Duty), pace = Math.Clamp(_run.Value, 0f, 1f);
        _surge = new Vector2(float.Lerp(2f, 4f, pace) * Deg * MathF.Cos(twice - 1.3f), float.Lerp(0.6f, 0.9f, pace) * _scale * MathF.Cos(twice + 1.2f)) * beat;

        // Starts, stops and sharp turns are taken from the knees.
        float hard = _air ? 0f : MathF.Tanh(_acceleration.Length() / (2400f * _scale));
        if (Vector2.Dot(_acceleration, _velocity) > 0f) hard *= 0.6f;
        _sit.Step(-2.6f * _scale * hard, 11f, dt);

        _sagRate += (17f - _sagRate) * (1f - MathF.Exp(-2f * dt));
        _sag.Step(0f, _sagRate, dt);
        _sag.Value = Math.Clamp(_sag.Value, -0.55f * _rig.HipHeight, 0.15f * _rig.HipHeight);
        _brace.Step(0f, _air ? 12f : BraceRate, BraceDamping, dt);
        _tilt.Step(((_air ? 2f : 5f) * _run.Value * _along.Value - 8f * top) * Deg, 12f, dt);

        // On the spot, the weight goes where the feet are.
        Vector2 off = default;
        if (!_air)
            for (int i = 0; i < 2; i++)
            {
                Vector3 p = _feet[i].Out.Position;
                off += 0.5f * (new Vector2(p.X, p.Y) - Home(i, b, 0).At);
            }
        Vector2 fwd = Facing(b.Yaw);
        off *= 0.5f * (1f - Math.Clamp(_move.Value, 0f, 1f));
        if (off.Length() > 5f * _scale) off *= 5f * _scale / off.Length();
        _leanX.Step(Vector2.Dot(off, fwd), 12f, dt);
        _leanY.Step(Vector2.Dot(off, new(-fwd.Y, fwd.X)), 12f, dt);

        float run = Math.Clamp(_run.Value, 0f, 1f);
        HipHeight = float.Lerp(_rig.HipHeight * float.Lerp(0.955f, 0.92f, run), _rig.DuckHipHeight, Math.Clamp(_duck.Value, 0f, 1f));
        _drop.Step(_need, _need > _drop.Value ? 45f : 11f, dt);
    }

    // Hand the trunk what it has to balance.
    private void CarryTrunk(in Body b, float dt)
    {
        Vector2 fwd = Facing(b.Yaw), left = new(-fwd.Y, fwd.X);
        float beat = _air || !_running ? 0f : 1f, middle = Tau * (_phase - 0.5f * Duty), run = Math.Clamp(_run.Value, 0f, 1f);
        _beat.Step(beat, 14f, dt);
        // A little behind the hips, as a chest hanging on a soft waist is.
        var rhythm = new Vector3(MathF.Cos(Tau * (_phase - 0.02f)) * _along.Value, MathF.Cos(middle - 0.25f), MathF.Cos(2f * middle - 0.6f));
        Drive = new(
            new Vector2(Vector2.Dot(_velocity, fwd), Vector2.Dot(_velocity, left)) / _scale,
            new Vector2(Vector2.Dot(_acceleration, fwd), Vector2.Dot(_acceleration, left)) / _scale,
            Wrap(b.Yaw - _body.Yaw) / dt, run, Math.Clamp(_move.Value, 0f, 1f), Math.Clamp(_duck.Value, 0f, 1f),
            _air, b.Velocity.Z, Sunk / _scale, (b.Origin.Z + _bob.Value + Sunk + _stair) / _scale,
            rhythm * (_beat.Value * Math.Clamp(_move.Value, 0f, 1f)), _hipYaw.Value * Math.Clamp(_move.Value, 0f, 1f));
        Posture.Advance(Drive, dt);
    }

    private float _need;

    /// <summary>
    /// How far the hips are lowered to keep the boots on the ground in reach. <paramref name="need"/> is what the
    /// pose of this frame asks for; it is met quickly and let go of slowly, or the hips would buzz as each leg
    /// straightens.
    /// </summary>
    internal float Drop(float need)
    {
        _need = Math.Clamp(need, 0f, 0.4f * _rig.HipHeight);
        return MathF.Max(0f, _drop.Value);
    }

    private static Vector2 Facing(float yaw) => new(MathF.Cos(yaw), MathF.Sin(yaw));

    // How far the body goes in the next moments, and its speed then. A player who lets go of the keys brakes to a
    // stop on ground friction, fast at first and evenly over the last bit; anyone else is taken to keep his speed.
    private (Vector2 Shift, Vector2 Velocity) Ahead(float time)
    {
        float speed = _velocity.Length(), brake = speed > 1f ? -Vector2.Dot(_acceleration, _velocity) / speed : 0f;
        if (brake < 60f) return (_velocity * time, _velocity);
        const float even = 100f;
        float rate = brake / MathF.Max(speed, even), way = 0f, now = speed;
        if (now > even)
        {
            float t = MathF.Min(time, MathF.Log(now / even) / rate), then = now * MathF.Exp(-rate * t);
            way = (now - then) / rate;
            now = then;
            time -= t;
        }
        float last = MathF.Min(MathF.Max(time, 0f), now / (rate * even));
        way += now * last - 0.5f * rate * even * last * last;
        now -= rate * even * last;
        return (_velocity * (way / speed), _velocity * (MathF.Max(0f, now) / speed));
    }

    // How much a step is a stride, as against setting a boot down next to the other one. Nobody pushes off while
    // braking, so it goes by the speed the body is about to have.
    private float Vigor => Math.Clamp(_vigor.Value, 0f, 1f);

    private static float Smooth(float from, float to, float x)
    {
        float t = Math.Clamp((x - from) / (to - from), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    internal static float Wrap(float a) => a - Tau * MathF.Floor((a + MathF.PI) / Tau);
}
