using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Formats.Iqm;
using VortexArena.Formats.Sidecars;
using A = VortexArena.Common.Gameplay.AnimDecide.AnimUpperAction;
using L = VortexArena.Engine.Simulation.LocomotionBlend.DirLocomotion;

namespace VortexArena.Engine.Simulation;

/// <summary>Per-model clip resolution and playback, following animdecide_setframes in common/animdecide.qc.</summary>
public sealed class PlayerAnimation
{
    private readonly FrameGroup[] _legClips = new FrameGroup[(int)L.DuckJump + 1];
    private readonly FrameGroup[] _actionClips = new FrameGroup[(int)A.Die2 + 1];
    private readonly bool _splitBody;
    private L _lastLoco = (L)(-1);
    private float _legsTime;

    private readonly Track _lower, _upper;
    private readonly FootPair[]?[] _footprints = new FootPair[(int)L.DuckJump + 1][];
    private int _master, _ankleLeft, _ankleRight;
    private float _fallSpeed, _impact, _landingTime;
    private Vector3 _leanDriver;
    public float Compression { get; private set; }
    public Vector3 Lean { get; private set; }
    /// <summary>The procedural legs, when they are what moves this player now.</summary>
    public PlayerGait? Gait { get; private set; }
    private readonly PlayerGait? _gait;

    /// <summary>Called each time a boot of the procedural legs comes down.</summary>
    public Action<Footfall>? Touchdown
    {
        get => _gait?.Touchdown;
        set { if (_gait is not null) _gait.Touchdown = value; }
    }
    internal RagdollRig? RagdollRig { get; }
    private readonly float[] _clipPhase = new float[(int)L.DuckJump + 1];
    private float _standTime;
    internal int IdleFrame => _legClips[(int)L.Idle].FirstFrame;
    internal double Clock { get; private set; }
    internal double LastReset { get; private set; }
    internal float Support { get; private set; }
    internal WeaponGrip Grip { get; private set; }
    /// <summary>Size of the guns players hold, against the size of their models. The hands close around that size;
    /// whoever draws the gun has to scale it the same.</summary>
    public static float HeldWeaponScale { get; set; } = 0.75f;
    internal float LowerWeapon { get; private set; }
    /// <summary>How far the left hand has let go of the gun during a weapon change.</summary>
    internal float FreeHand { get; private set; }
    internal PlayerCarriage Carriage { get; } = new();
    private bool _lowering;
    internal A Action { get; private set; }
    internal L Locomotion => _lastLoco;
    internal bool ChangingStride => _lower.Fading && Striding(_lastLoco);
    /// <summary>True when a dead player's death clip has finished playing and both tracks have settled on the
    /// final static corpse frame (pose matrices will not change until respawn).</summary>
    public bool DeadPoseSettled { get; private set; }
    private float _stanceWeight;
    internal float GroundStride { get; private set; }
    private int StanceFrame => _legClips[(int)(_lastLoco >= L.DuckIdle ? L.DuckIdle : L.Idle)].FirstFrame;

    /// <summary>Shared exterior switch timing for rigged arms and the fallback mesh offset.</summary>
    public static float AdvanceWeaponDip(float current, byte phase, float dt) =>
        Math.Clamp(current + (phase == 2 ? dt / 0.17f : -dt / 0.24f), 0f, 1f);

    private void UpdateSupport(bool grip, float dt)
    {
        // Ease the hand off the weapon for authored gestures and back onto
        // the foregrip on recovery. A new life has no previous hand target.
        // Weapons change in the right hand alone: the left one lets go as the
        // old gun goes down and takes hold once the new one is nearly up.
        bool change = Gait != null && LowerWeapon > (_lowering ? 0.02f : 0.42f);
        float target = grip && !change ? 1f : 0f, follow = Clock == LastReset ? 1f : 1f - MathF.Exp(-(change ? 26f : 18f) * dt);
        if (Gait == null && Clock != LastReset) follow = 1f - MathF.Exp(-32f * dt);
        Support = float.Lerp(Support, target, follow);
        FreeHand = float.Lerp(FreeHand, change ? 1f : 0f, follow);
    }

    private static bool Striding(L l) => l is >= L.Run and <= L.BackRight
        or >= L.DuckWalk and <= L.DuckWalkBackLeft;

    private float StrideRate(L loco, Vector3 velocity, float dt)
    {
        // The stock set has no standing walk. Reduce both cadence and excursion
        // below running speed. Their product follows travel speed, so a small
        // shuffle doesn't play a full sprint in slow motion.
        if (Striding(loco) && _footprints[(int)loco] != null)
        {
            float speed = new Vector2(velocity.X, velocity.Y).Length();
            float fraction = MathF.Min(1f, speed / (loco >= L.DuckIdle ? 160f : 320f));
            float rate = float.Lerp(0.55f, 1f, fraction);
            float stance = 1f - fraction / rate;
            _stanceWeight = Striding(_lastLoco) && dt > 0
                ? float.Lerp(_stanceWeight, stance, 1f - MathF.Exp(-28f * dt)) : stance;
            if (_stanceWeight < 0.001f) _stanceWeight = 0f;
            return rate;
        }
        _stanceWeight = 0f;
        return 1f;
    }

    // Runs even on culled frames. A short critically damped response absorbs a landing
    // once, with peak compression at 60 ms. No accumulated forces across lives or freezes.
    private void UpdateMotion(Entity e, float dt, bool reset, bool interpolate)
    {
        if (reset)
        {
            _fallSpeed = _impact = Compression = 0;
            Lean = _leanDriver = default;
            return;
        }

        Vector3 target = QMath.AnglesTransformNormalize(e.LeanAngles);
        // Carry lean velocity through a reversal. A single exponential changes
        // velocity instantly and amplifies the kick at the end of a long gun.
        if (interpolate)
        {
            float x = 46f * dt, decay = MathF.Exp(-x);
            Lean = target + (Lean - target + x * (_leanDriver - target)) * decay;
            _leanDriver = Vector3.Lerp(target, _leanDriver, decay);
            if (Lean.LengthSquared() + _leanDriver.LengthSquared() < 0.0001f)
                Lean = _leanDriver = default;
        }
        else
            Lean = _leanDriver = target;

        if (!e.OnGround)
            _fallSpeed = MathF.Max(0, -e.Velocity.Z);
        else if (_fallSpeed > 0)
        {
            _impact = Math.Clamp((_fallSpeed - 100f) / 150f, 0f, 3.5f);
            _landingTime = 0;
            _fallSpeed = 0;
        }

        if (_impact == 0)
        {
            Compression = 0;
            return;
        }
        _landingTime += dt;
        float t = _landingTime / 0.06f;
        if (t >= 10f)
            _impact = Compression = 0;
        else
            Compression = _impact * t * MathF.Exp(1f - t);
    }

    private readonly record struct FootPair(Vector3 Left, Vector3 Right)
    {
        public float Cost(in FootPair other)
            => Vector3.DistanceSquared(Left, other.Left) + Vector3.DistanceSquared(Right, other.Right);

        public static FootPair Lerp(in FootPair a, in FootPair b, float t)
            => new(Vector3.Lerp(a.Left, b.Left, t), Vector3.Lerp(a.Right, b.Right, t));
    }

    // The master bone rotates between clips. Compare ankle positions in model
    // space so a left step in one clip can flow into the same step in another.
    private void FindFootprints(IqmData iqm)
    {
        int left = Array.FindIndex(iqm.Joints, j => j.Name == "leg_L");
        int right = Array.FindIndex(iqm.Joints, j => j.Name == "leg_R");
        if (left < 0 || right < 0 || iqm.Joints[left].Parent != iqm.Joints[right].Parent) return;
        int root = iqm.Joints[left].Parent;
        if (root < 0 || iqm.Joints[root].Parent >= 0) return;
        (_master, _ankleLeft, _ankleRight) = (root, left, right);
        for (int i = (int)L.Idle; i < _legClips.Length; i++)
        {
            FrameGroup g = _legClips[i];
            if (g.FrameCount is <= 0 or > 256 || g.FirstFrame < 0 || g.FirstFrame > iqm.Frames.Length - g.FrameCount)
                continue;
            var pairs = new FootPair[g.FrameCount];
            for (int j = 0; j < pairs.Length; j++)
            {
                var bones = iqm.Frames[g.FirstFrame + j].Bones;
                if (bones.Length <= Math.Max(left, right)) return;
                var master = bones[root];
                var m = BoneMatrix.FromTRS(master.Translate, master.Rotate, master.Scale);
                pairs[j] = new(m.Transform(bones[left].Translate), m.Transform(bones[right].Translate));
            }
            _footprints[i] = pairs;
            // Where in the clip the left boot is highest, from the first harmonic of the height difference.
            float x = 0f, y = 0f;
            for (int j = 0; j < pairs.Length; j++)
            {
                var (s, c) = MathF.SinCos(MathF.Tau * j / pairs.Length);
                x += (pairs[j].Left.Z - pairs[j].Right.Z) * c;
                y += (pairs[j].Left.Z - pairs[j].Right.Z) * s;
            }
            _clipPhase[i] = MathF.Atan2(y, x) / MathF.Tau;
        }
    }

    // Keep the clip of a run in step with the procedural legs, so the shoulders swing against the right hip. The
    // clip only ever plays forward: it hurries or waits instead of jumping.
    private float FollowGait(PlayerGait gait, L loco, float dt)
    {
        var clip = _legClips[(int)loco];
        float cycle = clip.FrameCount / clip.Fps;
        float now = loco == _lastLoco ? _legsTime / cycle : 0f;
        const float leftHighest = 0.55f;
        float gap = gait.Phase - leftHighest + _clipPhase[(int)loco] - now;
        gap -= MathF.Floor(gap);
        if (loco != _lastLoco) return gap * cycle;
        if (gap > 0.5f) gap -= 1f;
        return _legsTime + MathF.Max(0f, gait.Rate * dt + gap * (1f - MathF.Exp(-10f * dt))) * cycle;
    }

    private float EnterStride(L loco, float dt, float blend)
    {
        var old = _legClips[(int)_lastLoco];
        var next = _legClips[(int)loco];
        if (!next.Loop || next.Fps <= 0 || next.FrameCount <= 0 || old.Fps <= 0 || old.FrameCount <= 0)
            return 0;
        if (_footprints[(int)_lastLoco] is not { } source || _footprints[(int)loco] is not { } dest)
        {
            if (!Striding(_lastLoco) || !old.Loop) return 0;
            float cycle = (_legsTime + dt) * old.Fps / old.FrameCount;
            return (cycle - MathF.Floor(cycle)) * next.FrameCount / next.Fps;
        }

        // Compare now AND midway through the fade. Aligning just the height of
        // a lifted foot can send it from behind the hips to far ahead in one step.
        FootPair Sample(float time)
        {
            var (a, b, t) = LocomotionBlend.SampleClip(old, time);
            return FootPair.Lerp(source[a - old.FirstFrame], source[b - old.FirstFrame], t);
        }
        float lead = 0.5f * blend;
        FootPair start = Sample(_legsTime + dt), middle = Sample(_legsTime + dt + lead);
        if (_lower.Mixed)
        {
            // During an interruption the outgoing side will be a snapshot,
            // so match that mixture rather than a clip we never reached.
            var mixed = _lower.Current;
            var root = mixed.At(_master);
            start = middle = new(root.Transform(mixed.PoseAt(_ankleLeft).Translate),
                root.Transform(mixed.PoseAt(_ankleRight).Translate));
        }
        int advance = (int)MathF.Round(lead * next.Fps);
        float best = float.PositiveInfinity;
        int index = 0;
        for (int i = 0; i < dest.Length; i++)
        {
            float cost = start.Cost(dest[i]) + middle.Cost(dest[(i + advance) % dest.Length]);
            if (cost < best) { best = cost; index = i; }
        }
        return index / next.Fps;
    }

    // CSQCModel_InterpolateAnimation_2To4_Do keeps the previous clip running during
    // a transition. Each track needs two samples per clip for sub-frame interpolation.
    private sealed class Track(IqmSkeletalModel model)
    {
        private readonly IqmBonePose[] _snapshot = new IqmBonePose[model.BoneCount];
        private SkeletonAnim _last;
        private bool _interrupted;
        private FrameGroup _current, _previous;
        private float _time, _previousTime, _elapsed, _duration;
        private bool _action;
        public bool Fading => _previous.FrameCount != 0;
        public bool Mixed => Fading || _last.Stance.Weight > 0;
        public IqmSkeletalModel.Blend Current => new(model, _last);

        public void Reset()
        {
            _last = default;
            _interrupted = false;
            _current = default;
            _previous = default;
            _time = 0f;
            _previousTime = 0f;
            _elapsed = 0f;
            _duration = 0f;
            _action = false;
            Array.Clear(_snapshot);
        }

        public SkeletonAnim Sample(FrameGroup clip, float time, float dt, float blendTime, float moveBlend, bool timed = false,
            (int Frame, float Weight) stance = default)
        {
            if (clip != _current || time < _time || timed != _action)
            {
                // Preserve the actual mixture, even across repeated interruptions.
                // Each bone only reads its own entry, so capturing in place is safe.
                _interrupted = Mixed && blendTime > 0;
                if (_interrupted)
                {
                    var outgoing = Current;
                    for (int i = 0; i < _snapshot.Length; i++)
                        _snapshot[i] = outgoing.PoseAt(i);
                }
                if (!_interrupted || _previous != clip)
                {
                    _previous = _current;
                    _previousTime = _time;
                }
                // Give locomotion its own window. A longer direction change must
                // never delay a shot, action recovery or a death animation.
                _duration = timed || _action ? blendTime : moveBlend;
                _action = timed;
                _current = clip;
                // The locomotion clock may already be seconds into a loop when an
                // action expires. Its phase says nothing about the age of this fade.
                _elapsed = timed ? time : _interrupted ? dt : MathF.Min(dt, time);
            }
            else
                _elapsed += dt;
            _time = time;
            var (a, b, t) = LocomotionBlend.SampleClip(clip, time);
            if (_previous.FrameCount == 0 || blendTime <= 0 || _elapsed >= _duration)
            {
                _previous = default;
                return _last = new SkeletonAnim(a, b, lerp: t) { Stance = stance };
            }
            _previousTime += dt;
            var (c, d, u) = LocomotionBlend.SampleClip(_previous, _previousTime);
            float f = _elapsed / _duration;
            // The captured side is stationary. Start moving immediately so
            // alternate-frame changes cannot pin the model to one pose.
            f = _interrupted ? f * (2f - f) : f * f * (3f - 2f * f);
            return _last = new SkeletonAnim(a, b, c, d, t * f, (1f - u) * (1f - f), u * (1f - f))
            {
                Stance = stance,
                Outgoing = _interrupted ? _snapshot : null
            };
        }
    }

    /// <summary>Set the clock of the movement clip on show, for a timeline.</summary>
    public void Seek(float time) => _legsTime = MathF.Max(0f, time);

    /// <summary>Reset all playback clocks, transition blends, and motion springs so a pooled
    /// <see cref="PlayerAnimation"/> starts a fresh life / entity cleanly with zero state leakage.</summary>
    public void Reset()
    {
        _lastLoco = (L)(-1);
        _legsTime = 0f;
        _lower.Reset();
        _upper.Reset();
        _fallSpeed = 0f;
        _impact = 0f;
        _landingTime = 0f;
        _leanDriver = default;
        Compression = 0f;
        Lean = default;
        Clock = 0d;
        LastReset = 0d;
        Support = 0f;
        Grip = default;
        LowerWeapon = 0f;
        Action = A.None;
        DeadPoseSettled = false;
        _stanceWeight = 0f;
        GroundStride = 0f;
        Gait = null;
        _gait?.Reset();
        Carriage.Reset();
        FreeHand = 0f;
    }

    /// <summary>Advance both tracks. Consume the layers before the next call, as
    /// interrupted transitions reuse the player's pose buffers.</summary>
    public (SkeletonAnim Lower, SkeletonAnim Upper) Pose(Entity e, bool dead, bool frozen,
        float dt, float serverNow, float blendTime = 0.05f, float moveBlend = 0.11f,
        bool procedural = true, GroundProbe? ground = null, bool riding = false)
    {
        dt = MathF.Max(0f, dt);
        bool clone = !dead && e.ClassName == PlayerBody.ClassName;
        L loco = dead ? L.Dead : frozen ? L.Idle
            : clone ? (L)System.Math.Clamp((int)e.Frame, (int)L.Idle, (int)L.DuckJump)
            : LocomotionBlend.SelectLegsDirectional(e.Velocity, e.Angles, e.OnGround, e.IsDucked, false);
        Gait = procedural && !dead && !frozen && !clone ? _gait : null;
        // Legs and trunk make the jump themselves. The arms keep the hold they had: the jump clips lift the gun
        // in front of the face.
        if (Gait != null && loco is L.Jump or L.DuckJump)
        {
            var (rest, jump) = e.IsDucked ? (L.DuckIdle, L.DuckJump) : (L.Idle, L.Jump);
            loco = _lastLoco >= rest && _lastLoco < jump ? _lastLoco : rest;
        }
        // Changing crouch in midair changes the clip but does not restart the jump.
        bool sameJump = (loco is L.Jump or L.DuckJump) && (_lastLoco is L.Jump or L.DuckJump);
        UpdateMotion(e, dt, dead || frozen || clone || _lastLoco == L.Dead, blendTime > 0);
        float rate = StrideRate(loco, e.Velocity, blendTime > 0 && moveBlend > 0 ? dt : 0);
        if (Gait != null)
            Gait.Advance(new(e.Origin, e.Velocity, e.Angles.Y * (MathF.PI / 180f), e.OnGround, e.IsDucked, riding), dt, ground);
        else
            _gait?.Reset();
        if (clone || frozen)
        {
            _legsTime = 0;
            _stanceWeight = 0;
        }
        else if (Gait != null && Striding(loco) && _footprints[(int)loco] != null && _legClips[(int)loco].Fps > 0)
            _legsTime = FollowGait(Gait, loco, dt);
        else if (loco == _lastLoco || sameJump)
            _legsTime += dt * rate;
        else if (Striding(loco) && _lastLoco >= L.Idle)
            _legsTime = EnterStride(loco, dt, moveBlend);
        else
            _legsTime = 0;
        if (clone || frozen || (_lastLoco == L.Dead && !dead))
            blendTime = 0f; // no blending a dead pose into a new life
        Clock += dt;
        if (blendTime <= 0 || moveBlend <= 0 || dead || _lastLoco == (L)(-1))
            LastReset = Clock;
        float grounded = loco is >= L.Run and <= L.BackRight && e.OnGround && !clone ? 1f : 0f;
        GroundStride = LastReset == Clock ? grounded
            : float.Lerp(GroundStride, grounded, 1f - MathF.Exp(-20f * dt));
        Grip = dead || clone || frozen ? default : WeaponGrip.For(e, HeldWeaponScale);
        // Match the exterior drop/raise timing. Keep advancing off screen.
        LowerWeapon = Grip == default ? 0f : AdvanceWeaponDip(LowerWeapon, e.WepPhase, dt);
        _lowering = e.WepPhase == 2;
        Action = A.None;
        _lastLoco = loco;

        SkeletonAnim Sample(Track track, FrameGroup clip, float time, bool timed = false)
            => track.Sample(clip, time, dt, blendTime, moveBlend, timed,
                !timed && _stanceWeight > 0 ? (StanceFrame, _stanceWeight) : default);

        (SkeletonAnim, SkeletonAnim) Whole(FrameGroup clip, float time, bool timed = false)
            => (Sample(_lower, clip, time, timed), Sample(_upper, clip, time, timed));

        // Procedural legs only need a stance to start from, not a run cycle.
        SkeletonAnim Legs(FrameGroup clip) => Gait == null ? Sample(_lower, clip, _legsTime)
            : _lower.Sample(_legClips[(int)(e.IsDucked ? L.DuckIdle : L.Idle)], _standTime, dt, blendTime, moveBlend);

        _standTime += dt;
        A action = (A)e.UpperAction;
        float phase = clone ? e.AnimActionTime : serverNow - e.AnimActionTime;
        if (Gait != null)
        {
            Carriage.Advance(Gait.Drive, Gait.Posture.ArmLag, action is A.Shoot or A.Melee && phase is >= 0f and < 0.2f,
                LowerWeapon, (uint)e.Index + 1u, dt);
            // Nobody needs two arms to draw a gun; the change of weapons is made above.
            if (action == A.Draw && Grip != default) action = A.None;
        }
        else
            Carriage.Reset();
        if (dead)
        {
            Support = FreeHand = 0f;
            // Death is one full-body state. Missing action data (e.g. a local demo) uses the local clock.
            bool timed = (action is A.Die1 or A.Die2) && float.IsFinite(phase);
            FrameGroup death = _actionClips[(int)(action == A.Die2 ? A.Die2 : A.Die1)] with { Loop = false };
            float tDead = timed ? MathF.Max(0f, phase) : _legsTime;
            var res = Whole(death, tDead, timed: true);
            float dur = death.Fps > 0f && death.FrameCount > 1 ? (death.FrameCount - 1) / death.Fps : 0f;
            DeadPoseSettled = !_lower.Fading && !_upper.Fading && tDead >= dur;
            return res;
        }
        DeadPoseSettled = false;

        FrameGroup legs = _legClips[(int)loco];
        if (loco is L.Jump or L.DuckJump)
            legs = legs with { Loop = false };

        // animdecide_setframes propagates the active half to an idle half. Only split
        // when both are active (e.g. firing while running or crouching).
        if (!frozen && action is >= A.Draw and <= A.Taunt && phase >= 0f)
        {
            FrameGroup upper = _actionClips[(int)action];
            if (phase <= upper.FrameCount / upper.Fps)
            {
                Action = action;
                UpdateSupport(action == A.Shoot && !clone, dt);
                upper = upper with { Loop = false };
                if (loco == L.Idle || (!_splitBody && loco < L.DuckIdle))
                    return Whole(upper, phase, timed: true);
                if (_splitBody)
                    return (Legs(legs), Sample(_upper, upper, phase, timed: true));
            }
        }
        UpdateSupport(!clone && !frozen, dt);
        return (Legs(legs), Sample(_upper, legs, _legsTime));
    }

    // The Base animdecide FIXED-INDEX player animation registry (common/animdecide.qh REGISTER_ANIMATION
    // order). Xonotic player IQMs define their clips via NAMELESS `.framegroups` lines; the DP engine
    // auto-names those `groupified_<i>_anim` and Base's framenames tables match exactly those — i.e. the
    // slot INDEX is the contract, not a name. (playtest #32: every port clip used to fall back to
    // groups[0] = DIE1 because the name match found nothing on unnamed groups — remote players "played
    // no animation / held the wrong pose" while locomotion selection itself was correct.)
    private enum Slot
    {
        Die1 = 0, Die2 = 1, Draw = 2, Duck = 3, DuckWalk = 4, DuckJump = 5, DuckIdle = 6, Idle = 7,
        Jump = 8, Pain1 = 9, Pain2 = 10, Shoot = 11, Taunt = 12, Run = 13, RunBackwards = 14,
        StrafeLeft = 15, StrafeRight = 16, Dead1 = 17, Dead2 = 18, ForwardRight = 19, ForwardLeft = 20,
        BackRight = 21, BackLeft = 22, Melee = 23, DuckWalkBackwards = 24, DuckWalkStrafeLeft = 25,
        DuckWalkStrafeRight = 26, DuckWalkForwardRight = 27, DuckWalkForwardLeft = 28,
        DuckWalkBackRight = 29, DuckWalkBackLeft = 30,
    }

    public PlayerAnimation(IqmData iqm, IReadOnlyList<FrameGroup>? groups, bool splitBody)
    {
        _splitBody = splitBody;
        var model = new IqmSkeletalModel(iqm);
        _lower = new Track(model);
        _upper = new Track(model);
        if (groups is not { Count: > 0 } && iqm.Anims.Length > 0)
            groups = Array.ConvertAll(iqm.Anims, a => new FrameGroup(a.FirstFrame, a.FrameCount,
                a.FrameRate > 0f ? a.FrameRate : 20f, a.Loop, a.Name));
        int total = System.Math.Max(1, iqm.Frames.Length);
        var whole = new FrameGroup(0, total, 20f, true);

        // A model with NAMED groups (IQM internal anims / community models) resolves by keyword like before;
        // an unnamed `.framegroups` set (every stock Xonotic player model) resolves by the Base slot index.
        bool named = false;
        if (groups is not null)
            foreach (FrameGroup g in groups)
                if (!string.IsNullOrEmpty(g.Name)) { named = true; break; }

        FrameGroup PickByName(string[] keys)
        {
            if (groups is not null)
            {
                // Prefer exact names, then partial matches in fallback order (run must not pick runbackwards).
                foreach (string k in keys)
                    foreach (FrameGroup g in groups)
                        if (string.Equals(g.Name, k, StringComparison.OrdinalIgnoreCase))
                            return g;
                foreach (string k in keys)
                    foreach (FrameGroup g in groups)
                        if (!string.IsNullOrEmpty(g.Name) && g.Name.Contains(k, StringComparison.OrdinalIgnoreCase))
                            return g;
            }
            // fall back to the first framegroup, else the whole range.
            return groups is { Count: > 0 } ? groups[0] : whole;
        }

        // Base animfixfps(primary, fallback): a model missing the primary slot uses the fallback slot
        // (animdecide.qc:68-96 — forwardright→straferight, melee→shoot, duckwalk-dirs→duckwalk, …).
        FrameGroup BySlot(Slot idx, Slot fb)
        {
            if (groups is not null)
            {
                if ((int)idx < groups.Count) return groups[(int)idx];
                if (fb != idx && (int)fb < groups.Count) return groups[(int)fb];
            }
            return groups is { Count: > 0 } ? groups[0] : whole;
        }

        // One resolver for both worlds: keyword on named sets, Base slot index on unnamed .framegroups sets.
        FrameGroup Pick(Slot idx, Slot fb, params string[] keys)
            => named ? PickByName(keys) : BySlot(idx, fb);

        // The faithful animdecide locomotion set. Fallbacks mirror animdecide_load_if_needed (animdecide.qc:68-96):
        // the diagonal/back clips fall back to their straight strafe; the duckwalk directional set falls back to
        // plain duckwalk; idle/duckidle/jump/duckjump have their own clips. Named sets keep the keyword chains;
        // unnamed .framegroups sets take the Base slot index (see the Slot enum note).
        FrameGroup idle = Pick(Slot.Idle, Slot.Idle, "idle", "stand");
        FrameGroup run = Pick(Slot.Run, Slot.Run, "run", "forward", "walk");
        FrameGroup runback = Pick(Slot.RunBackwards, Slot.Run, "runbackwards", "run");
        FrameGroup strafeL = Pick(Slot.StrafeLeft, Slot.Run, "strafeleft", "run");
        FrameGroup strafeR = Pick(Slot.StrafeRight, Slot.Run, "straferight", "run");
        FrameGroup duckidle = Pick(Slot.DuckIdle, Slot.Idle, "duckidle", "duck", "crouch");
        FrameGroup duckwalk = Pick(Slot.DuckWalk, Slot.Run, "duckwalk", "duck", "crouch");

        _legClips[(int)L.Idle] = idle;
        _legClips[(int)L.Run] = run;
        _legClips[(int)L.RunBackwards] = runback;
        _legClips[(int)L.StrafeLeft] = strafeL;
        _legClips[(int)L.StrafeRight] = strafeR;
        _legClips[(int)L.ForwardLeft] = Pick(Slot.ForwardLeft, Slot.StrafeLeft, "forwardleft", "strafeleft", "run");
        _legClips[(int)L.ForwardRight] = Pick(Slot.ForwardRight, Slot.StrafeRight, "forwardright", "straferight", "run");
        _legClips[(int)L.BackLeft] = Pick(Slot.BackLeft, Slot.StrafeLeft, "backleft", "strafeleft", "run");
        _legClips[(int)L.BackRight] = Pick(Slot.BackRight, Slot.StrafeRight, "backright", "straferight", "run");
        _legClips[(int)L.Jump] = Pick(Slot.Jump, Slot.Jump, "jump");
        _legClips[(int)L.DuckIdle] = duckidle;
        _legClips[(int)L.DuckWalk] = duckwalk;
        _legClips[(int)L.DuckWalkBackwards] = Pick(Slot.DuckWalkBackwards, Slot.DuckWalk, "duckwalkbackwards", "duckwalk", "duck");
        _legClips[(int)L.DuckWalkStrafeLeft] = Pick(Slot.DuckWalkStrafeLeft, Slot.DuckWalk, "duckwalkstrafeleft", "duckwalk", "duck");
        _legClips[(int)L.DuckWalkStrafeRight] = Pick(Slot.DuckWalkStrafeRight, Slot.DuckWalk, "duckwalkstraferight", "duckwalk", "duck");
        _legClips[(int)L.DuckWalkForwardLeft] = Pick(Slot.DuckWalkForwardLeft, Slot.DuckWalk, "duckwalkforwardleft", "duckwalk", "duck");
        _legClips[(int)L.DuckWalkForwardRight] = Pick(Slot.DuckWalkForwardRight, Slot.DuckWalk, "duckwalkforwardright", "duckwalk", "duck");
        _legClips[(int)L.DuckWalkBackLeft] = Pick(Slot.DuckWalkBackLeft, Slot.DuckWalk, "duckwalkbackleft", "duckwalk", "duck");
        _legClips[(int)L.DuckWalkBackRight] = Pick(Slot.DuckWalkBackRight, Slot.DuckWalk, "duckwalkbackright", "duckwalk", "duck");
        _legClips[(int)L.DuckJump] = Pick(Slot.DuckJump, Slot.Jump, "duckjump", "jump");

        FindFootprints(iqm);
        if (splitBody && PlayerLegRig.For(iqm, idle, duckidle, duckwalk) is { } rig)
        {
            _gait = new PlayerGait(rig);
            RagdollRig = RagdollRig.For(iqm, rig, idle.FirstFrame);
        }

        // animfixfps uses the model's actual duration. The ANIM_VEC rates are only defaults.
        _actionClips[(int)A.Draw] = Pick(Slot.Draw, Slot.Draw, "draw", "raise");
        _actionClips[(int)A.Pain1] = Pick(Slot.Pain1, Slot.Pain1, "painone", "pain1", "pain");
        _actionClips[(int)A.Pain2] = Pick(Slot.Pain2, Slot.Pain1, "paintwo", "pain2", "pain");
        _actionClips[(int)A.Shoot] = Pick(Slot.Shoot, Slot.Shoot, "shoot", "attack", "fire");
        // Base animdecide.qc:88 melee falls back to shoot — the keyword chain ends with the shoot keys so a model
        // lacking a "melee" framegroup reuses the SHOOT clip (subsumes the fallbackframe melee→shoot remap).
        _actionClips[(int)A.Melee] = Pick(Slot.Melee, Slot.Shoot, "melee", "shoot", "attack", "fire");
        _actionClips[(int)A.Taunt] = Pick(Slot.Taunt, Slot.Taunt, "taunt");
        _actionClips[(int)A.Die1] = Pick(Slot.Die1, Slot.Die1, "dieone", "die1", "death1", "death", "dead", "die");
        _actionClips[(int)A.Die2] = Pick(Slot.Die2, Slot.Die1, "dietwo", "die2", "death2", "death", "dead", "die");
    }
}
