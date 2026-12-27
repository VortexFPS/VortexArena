using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Math;

namespace VortexArena.Engine.Simulation;

/// <summary>
/// What all ragdolls that this client draws share: the world they fall on, how many it may simulate by itself, and the
/// hits it heard of.
/// </summary>
public sealed class RagdollStage
{
    private const float HitCounts = 0.25f, Unclaimed = 1.5f;

    internal sealed class Fall(Ragdoll body, RagdollRig rig, PlayerCorpse owner)
    {
        public readonly Ragdoll Body = body;
        public readonly RagdollRig Rig = rig;
        public PlayerCorpse Owner = owner;
        public Vector3 Origin;
        public float Used;
        /// <summary>The server moves this body.</summary>
        public bool Led;
    }

    private readonly List<Fall> _falls = new();
    private readonly List<(int Target, Vector3 Offset, float Time)> _hits = new();

    /// <summary>The solid world. Without it bodies fall until their corpse holds them back.</summary>
    public RagdollTrace? Trace { get; set; }
    /// <summary>Whether a point is in water, slime or lava.</summary>
    public Func<Vector3, bool>? Submerged { get; set; }
    /// <summary>The lift, train or door that a corpse lies on.</summary>
    public Func<Entity, RagdollPlatform?>? Platform { get; set; }
    /// <summary>How many bodies may move at once; a player who dies beyond that plays the death clip. None turns ragdolls off.</summary>
    public int Most { get; set; } = 8;
    /// <summary>The server time that players are drawn at, for bodies that the server simulates.</summary>
    public float ServerTime { get; set; } = float.NaN;
    public float Now { get; private set; }
    /// <summary>How many bodies are moving.</summary>
    public int Awake { get; private set; }

    /// <summary>Call once before the players of a frame.</summary>
    public void NextFrame(float dt)
    {
        Now += dt;
        for (int i = _hits.Count - 1; i >= 0; i--)
            if (Now - _hits[i].Time > HitCounts) _hits.RemoveAt(i);
        Awake = 0;
        for (int i = _falls.Count - 1; i >= 0; i--)
            if (Now - _falls[i].Used > Unclaimed) _falls.RemoveAt(i);
            else if (!_falls[i].Body.Asleep && !_falls[i].Led) Awake++;
    }

    /// <summary>A player was hit <paramref name="offset"/> away from their origin.</summary>
    public void Hit(int target, Vector3 offset) => _hits.Add((target, offset, Now));

    public void Clear()
    {
        _falls.Clear();
        _hits.Clear();
    }

    internal Vector3? LastHit(int target)
    {
        for (int i = _hits.Count - 1; i >= 0; i--)
            if (_hits[i].Target == target) return _hits[i].Offset;
        return null;
    }

    internal void Add(Fall fall)
    {
        _falls.Add(fall);
        Awake++;
    }

    /// <summary>The body that somebody else left here a moment ago.</summary>
    internal Fall? Left(PlayerCorpse asks, RagdollRig rig, Vector3 at)
    {
        Fall? best = null;
        float near = 64f * 64f;
        foreach (Fall f in _falls)
        {
            float d = Vector3.DistanceSquared(f.Origin, at);
            if (f.Owner == asks || f.Rig != rig || f.Owner.Kept || d >= near) continue;
            (best, near) = (f, d);
        }
        return best;
    }
}

/// <summary>
/// The dead half of a player model. It remembers the last poses of the living player, turns them into a
/// <see cref="Ragdoll"/> at the moment of death and says from then on where the bones are. A player who respawns
/// leaves the body to the entity that the server puts in their place.
/// </summary>
public sealed class PlayerCorpse
{
    private readonly RagdollRig? _rig;
    private BoneMatrix[] _pose = Array.Empty<BoneMatrix>(), _before = Array.Empty<BoneMatrix>();
    private float _yaw, _yawBefore, _time, _keptAt = float.NegativeInfinity, _between;
    private int _tick, _keptTick = int.MinValue / 2;
    private bool _alive, _refused, _written;
    private Vector3 _velocity, _facing, _from;
    private bool _grounded;
    private RagdollStage? _stage;
    private RagdollStage.Fall? _fall;
    private readonly RagdollTrack _track = new();

    public PlayerCorpse(PlayerAnimation animation) => _rig = animation.RagdollRig;

    /// <summary>Whether a ragdoll moves the bones.</summary>
    public bool Limp => _fall != null;
    /// <summary>The player just died, and nobody drew them lately. Pose them as if alive and hand that to <see cref="Keep"/>.</summary>
    public bool WantsLivePose { get; private set; }
    /// <summary>Nothing changed since the last <see cref="Bones"/>.</summary>
    public bool Still(Entity e) => _fall != null && _written && (_fall.Body.Asleep ? e.Angles == _facing
        : _fall.Led && _fall.Body.Settled && e.Angles == _facing && e.Origin == _from);
    internal Ragdoll? Body => _fall?.Body;
    // Whether this player was handed the body by somebody else, who then no longer can give it away.
    internal bool Kept { get; private set; }

    /// <summary>
    /// The server says this player is dead, but players are drawn a moment behind it, and at that moment they still
    /// lived. Call before <see cref="Advance"/>, which then has to be told that they are alive.
    /// </summary>
    public bool NotYet(Entity e, RagdollStage? stage)
    {
        _track.Add(e.RagdollPose);
        return _alive && stage is { Most: > 0 } && e.RagdollPose != null && stage.ServerTime < _track.Since;
    }

    /// <summary>Call every frame, before the player is posed. Returns <see cref="Limp"/>.</summary>
    public bool Advance(Entity e, bool dead, float dt, RagdollStage? stage)
    {
        _time += dt;
        _tick++;
        WantsLivePose = false;
        _stage = null;
        if (!dead)
        {
            (_fall, _alive, _refused, Kept) = (null, true, false, false);
            (_velocity, _grounded) = (e.Velocity, e.OnGround);
            if (e.RagdollPose == null) _track.Clear();
            return false;
        }
        if (_rig == null || stage is not { Most: > 0 } || e.Alpha < 0f || e.ScaleFactor is not (0f or 1f))
        {
            (_fall, _alive) = (null, false);
            return false;
        }

        _stage = stage;
        _track.Add(e.RagdollPose);
        bool led = e.RagdollPose != null && !_track.Empty, ghost = (e.Effects & CsqcModelEffectFlags.CSQCMODEL_EF_RESPAWNGHOST) != 0;
        if (_fall == null && !_refused)
        {
            if (!_alive && stage.Left(this, _rig, e.Origin) is { } left)
            {
                (_fall, left.Owner, Kept, _written) = (left, this, true, false);
                if (ghost) left.Body.Rest(Of(e));
            }
            else if (!led && stage.Awake >= stage.Most) _refused = true;
            else if (_alive && _tick - _keptTick <= 2) Start(e, limp: false);
            else WantsLivePose = _alive;
        }
        if (!WantsLivePose) _alive = false;
        if (_fall == null) return false;

        if (_fall.Owner == this)
        {
            if (!_fall.Body.Asleep && !(_fall.Led && _fall.Body.Settled)) _written = false;
            _fall.Led = led && !ghost;
            if (_fall.Led) _fall.Body.Follow(_track, stage.ServerTime, dt);
            else
            {
                if (ghost && !_fall.Body.Asleep)
                {
                    // A respawn ghost always carries the body smoothly as it lay without fighting gravity.
                    if (led)
                        _fall.Body.Follow(_track, float.PositiveInfinity, 0f);
                    _fall.Body.Rest(Of(e));
                }
                else if (led && !_fall.Body.Asleep)
                {
                    // A ghost takes the body along as it lay, wherever its own flight has got to.
                    _fall.Body.Follow(_track, float.PositiveInfinity, 0f);
                    _fall.Body.Rest(Of(e));
                }
                _fall.Body.Advance(dt, stage.Trace, Of(e));
            }
            if (!_fall.Body.Asleep && !(_fall.Led && _fall.Body.Settled)) _written = false;
            _fall.Origin = e.Origin;
            _fall.Used = stage.Now;
        }
        return true;
    }

    private Ragdoll.Corpse Of(Entity e)
    {
        bool moving = _fall is not { Body.Asleep: true };
        return new(e.Origin, e.Angles.Y, e.Velocity, moving && e.OnGround ? _stage!.Platform?.Invoke(e) : null,
            moving && (_stage!.Submerged?.Invoke(e.Origin) ?? false));
    }

    private void Start(Entity e, bool limp)
    {
        RagdollStage stage = _stage!;
        Vector3? hit = limp ? null : stage.LastHit(e.Index);
        var death = new Ragdoll.Death(e.Origin, e.Angles.Y, limp ? e.Velocity : _velocity, limp ? default : Kick(e, hit),
            hit is { } h ? e.Origin + h : null, limp ? e.OnGround : _grounded, unchecked(e.Index * 7919 + (int)(e.AnimActionTime * 977f)), limp);
        float turned = MathF.IEEERemainder(_yaw - _yawBefore, 360f);
        _fall = new RagdollStage.Fall(new Ragdoll(_rig!, _pose, limp ? default : _before, _between, turned, death), _rig!, this)
            { Origin = e.Origin, Used = stage.Now };
        _written = false;
        stage.Add(_fall);
    }

    // The speed the deadly hit gave the player. A corpse that stays on the ground is stopped dead before anyone sees it
    // move, which says nothing about the hit: the body then keeps the speed it had, and goes away from the shot.
    private Vector3 Kick(Entity e, Vector3? hit)
    {
        if (e.Velocity.LengthSquared() > 1f || !_grounded) return e.Velocity - _velocity;
        Vector3 from = (hit ?? default) with { Z = 0f };
        return from.LengthSquared() > 1f ? Vector3.Normalize(from) * -Shove : default;
    }

    private const float Shove = 70f; // units per second

    /// <summary>Room for the pose about to be drawn, in the model's space. Follow it with <see cref="Keep"/>.</summary>
    public BoneMatrix[] Next(int bones)
    {
        (_pose, _before) = (_before, _pose);
        if (_pose.Length != bones) _pose = new BoneMatrix[bones];
        return _pose;
    }

    /// <summary>The pose from <see cref="Next"/> is filled in.</summary>
    public void Keep(Entity e)
    {
        _between = _time - _keptAt;
        (_keptAt, _keptTick) = (_time, _tick);
        (_yawBefore, _yaw) = (_yaw, e.Angles.Y);
        if (_stage == null || _fall != null || _refused || _rig == null) return;
        // Killed out of sight, or dead before we first saw them.
        Start(e, limp: !WantsLivePose);
        (WantsLivePose, _alive) = (false, false);
    }

    /// <summary>Where the ragdoll has the bones, in the model's space.</summary>
    public ReadOnlySpan<BoneMatrix> Bones(Entity e)
    {
        // Whoever was handed the body has never been posed.
        if (_pose.Length != _rig!.BodyOf.Length) _pose = new BoneMatrix[_rig.BodyOf.Length];
        _fall!.Body.Write(_pose, _from = e.Origin, _facing = e.Angles);
        _rig.Mounts.Follow(_pose);
        _written = true;
        return _pose;
    }
}
