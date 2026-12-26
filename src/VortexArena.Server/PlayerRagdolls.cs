using System.Numerics;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Iqm;
using VortexArena.Formats.Sidecars;

namespace VortexArena.Server;

/// <summary>
/// Dead players as the server moves them: a <see cref="Ragdoll"/> instead of a tossed box. The corpse that can be shot
/// goes where the body goes, and every client is sent the body itself, so that all see it lie in the same place.
/// A player whose model is not loaded (yet), or who dies while <c>g_ragdolls</c> bodies are moving, stays a tossed box.
/// </summary>
internal sealed class PlayerRagdolls
{
    private const float FeetBelowOrigin = 24f; // player hulls start this far below their origin
    private const float Often = 1f / 40f, Seldom = 1f / 20f;

    private readonly PhysicsContext _physics;
    private readonly Func<string, byte[]?> _read;
    private readonly RagdollTrace _trace;
    private readonly Dictionary<string, Task<Poser?>> _posers = new();
    private readonly List<Body> _awake = new();
    private Entity? _tracing;

    private sealed class Body(Ragdoll ragdoll)
    {
        public readonly Ragdoll Ragdoll = ragdoll;
        // What the entity was left with. Whatever differs the next time was done by somebody else.
        public Vector3 Origin, Velocity;
        public float Yaw, Sent = float.NegativeInfinity;
        public bool Still;
    }

    public PlayerRagdolls(PhysicsContext physics, Func<string, byte[]?> read)
    {
        (_physics, _read) = (physics, read);
        _trace = Trace;
        physics.MoveCorpse = Move;
    }

    /// <summary>How many bodies may move at once.</summary>
    public int Most { get; set; } = 8;
    internal int Awake => _awake.Count;

    /// <summary>Get a player model ready in the background, before anybody dies in it.</summary>
    public Task Prepare(string model, int skin)
    {
        if (!model.EndsWith(".iqm", StringComparison.OrdinalIgnoreCase)) return Task.CompletedTask;
        if (!_posers.TryGetValue(model, out Task<Poser?>? loading))
            _posers[model] = loading = Task.Run(() =>
            {
                try { return Poser.Load(_read, model, skin); }
                catch (Exception ex) { Log.Warn($"[ragdoll] {model} cannot be used for bodies on the server: {ex.Message}"); return null; }
            });
        return loading;
    }

    /// <summary>Call at the end of a tick for every client.</summary>
    public void EndTick(Player p)
    {
        if (p.IsObserver) p.LiveKnown = false;
        else if (p.DeadState == DeadFlag.No && !p.IsCorpse)
        {
            (p.LiveVelocity, p.LiveOnGround, p.LiveKnown) = (p.Velocity, p.OnGround, true);
            p.RagdollHit = null;
        }
        else if (p.LiveKnown) Start(p);
    }

    /// <summary>Forget all bodies, for a new match.</summary>
    public void Clear() => _awake.Clear();

    private bool Start(Player p)
    {
        p.LiveKnown = false;
        if (p.MoveType != MoveType.Toss || p.Alpha < 0f || p.ScaleFactor is not (0f or 1f)) return false;
        for (int i = _awake.Count - 1; i >= 0; i--)
            if (_awake[i].Ragdoll.Asleep || _physics.Time - _awake[i].Sent > 1f) _awake.RemoveAt(i); // gibbed or gone
        if (_awake.Count >= Most || !_posers.TryGetValue(BaseModel(p.Model), out var loading)
            || !loading.IsCompletedSuccessfully || loading.Result is not { } poser) return false;

        using var scope = Prof.Sample("sv.ragdoll.start");
        // The hit may have been a jump pad or a wall for all we know, but it is what changed their speed.
        var death = new Ragdoll.Death(p.Origin, p.Angles.Y, p.LiveVelocity, p.Velocity - p.LiveVelocity, p.RagdollHit, p.LiveOnGround,
            unchecked(p.Index * 7919 + (int)(_physics.Time * 977f)));
        var body = new Body(poser.Die(p, death)) { Origin = p.Origin, Velocity = p.Velocity, Yaw = p.Angles.Y };
        p.RagdollHit = null;
        p.RagdollBody = body;
        _awake.Add(body);
        Send(p, body, still: false);
        return true;
    }

    /// <summary>The model file that holds the skeleton of one that a client asked for.</summary>
    internal static string BaseModel(string model)
    {
        int dot = model.LastIndexOf('.');
        return dot >= 5 && (model.AsSpan(dot - 5, 5).SequenceEqual("_lod1") || model.AsSpan(dot - 5, 5).SequenceEqual("_lod2"))
            ? model.Remove(dot - 5, 5) : model;
    }

    // Takes the place of MOVETYPE_TOSS for whoever has a body.
    private bool Move(Entity e)
    {
        if (e.LiveKnown && e is Player { IsCorpse: true } p) Start(p);
        if (e.RagdollBody is not Body body) return false;
        if (e.Alpha < 0f)
        {
            // Nothing is left of it but gibs.
            e.ClearRagdoll();
            _awake.Remove(body);
            return false;
        }

        using var scope = Prof.Sample("sv.ragdoll");
        Ragdoll doll = body.Ragdoll;
        bool carried = Catch(e, body);
        if (doll.Asleep && (e.GroundEntity is { MoveType: MoveType.Push } mover
            ? mover.IsFreed || !CollisionWorld.BoxesOverlap(e.AbsMin, e.AbsMax, mover.AbsMin, mover.AbsMax) : carried))
            doll.Drop(); // what it lay on is gone
        if (doll.Asleep)
        {
            _awake.Remove(body);
            if (carried)
            {
                (body.Origin, body.Yaw) = (e.Origin, e.Angles.Y);
                Send(e, body, still: false);
            }
            else if (!body.Still) Send(e, body, still: true);
            return true;
        }
        if (!_awake.Contains(body)) _awake.Add(body);

        _tracing = e;
        doll.Fall(_physics.FrameTime, _trace, (_physics.Trace.PointContents(doll.Bounds().Middle) & SuperContents.LiquidsMask) != 0);
        _tracing = null;

        Place(e, doll);
        (body.Origin, body.Velocity, body.Yaw) = (e.Origin, e.Velocity, e.Angles.Y);
        _physics.LinkEdict(e);
        float now = _physics.Time + _physics.FrameTime, speed = e.Velocity.LengthSquared();
        if (doll.Asleep) Send(e, body, still: true);
        else if (now - body.Sent > (speed > 60f * 60f ? Often : Seldom) - 0.002f) Send(e, body, still: false);
        MoveTypePhysics.CheckWaterTransition(_physics, e);
        if ((e.Flags & EntFlags.Client) == 0) _physics.TouchAreaGrid(e); // the loop does it for players
        return true;
    }

    // Lifts, teleporters, jump pads and explosions all work on the entity. Pass on to the body what they did.
    private static bool Catch(Entity e, Body body)
    {
        Vector3 moved = e.Origin - body.Origin, gained = e.Velocity - body.Velocity;
        float turned = MathF.IEEERemainder(e.Angles.Y - body.Yaw, 360f);
        bool carried = moved != Vector3.Zero || MathF.Abs(turned) > 0.01f;
        if (carried)
        {
            body.Ragdoll.Carry(moved, e.Origin, turned);
            // A teleporter turns the speed as well, and that has been done to the body by now.
            if (turned != 0f) gained = e.Velocity - Vector3.Transform(body.Velocity, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, turned * (MathF.PI / 180f)));
        }
        if (gained.LengthSquared() > 1f)
        {
            if (e.RagdollHit is { } at) body.Ragdoll.Hit(at, gained);
            else body.Ragdoll.Launch(gained);
        }
        e.RagdollHit = null;
        body.Velocity = e.Velocity;
        return carried;
    }

    private void Send(Entity e, Body body, bool still)
    {
        body.Sent = _physics.Time + _physics.FrameTime; // the snapshot after this tick
        body.Still = still;
        e.RagdollPose = body.Ragdoll.Frame(body.Sent, still).Write();
    }

    // The corpse is the box around the body, as far as there is room for one.
    private void Place(Entity e, Ragdoll doll)
    {
        (Vector3 middle, Vector3 low, Vector3 high) = doll.Bounds();
        e.Origin = new Vector3(middle.X, middle.Y, low.Z + FeetBelowOrigin);
        e.Velocity = doll.Asleep ? Vector3.Zero : doll.Velocity;

        if (e is not Player { CorpseHullPending: true }) // the rest of this tick's damage still hits the player as they stood
        {
            const float least = 8f, most = 40f;
            Vector3 mins = new(Math.Clamp(low.X - e.Origin.X, -most, -least), Math.Clamp(low.Y - e.Origin.Y, -most, -least), -FeetBelowOrigin);
            Vector3 maxs = new(Math.Clamp(high.X - e.Origin.X, least, most), Math.Clamp(high.Y - e.Origin.Y, least, most),
                Math.Clamp(high.Z - e.Origin.Z, 5f - FeetBelowOrigin, 45f));
            if (!Fits(e, mins, maxs))
            {
                (mins, maxs) = (new(-16f, -16f, -FeetBelowOrigin), new(16f, 16f, maxs.Z));
                if (!Fits(e, mins, maxs)) (mins, maxs) = (new(-4f, -4f, -FeetBelowOrigin), new(4f, 4f, MathF.Min(maxs.Z, -16f)));
            }
            (e.Mins, e.Maxs, e.Size) = (mins, maxs, maxs - mins);
        }

        e.GroundEntity = null;
        if (doll.Down)
        {
            TraceResult under = _physics.Trace.Trace(e.Origin, e.Mins, e.Maxs, e.Origin - new Vector3(0f, 0f, 3f), MoveFilter.NoMonsters, e);
            e.Flags |= EntFlags.OnGround;
            e.GroundEntity = under.Ent;
        }
        else e.Flags &= ~EntFlags.OnGround;
    }

    private bool Fits(Entity e, Vector3 mins, Vector3 maxs)
    {
        // Bodies touch the floor, so stay clear of it by a hair.
        Vector3 at = e.Origin + new Vector3(0f, 0f, 0.5f);
        return !_physics.Trace.Trace(at, mins, maxs, at, MoveFilter.NoMonsters, e).StartSolid;
    }

    private RagdollHit Trace(Vector3 from, Vector3 to, out Vector3 point, out Vector3 normal)
    {
        TraceResult hit = _physics.Trace.Trace(from, Vector3.Zero, Vector3.Zero, to, MoveFilter.NoMonsters, _tracing);
        (point, normal) = (hit.EndPos, hit.PlaneNormal);
        return hit.StartSolid ? RagdollHit.Inside : hit.Fraction < 1f ? RagdollHit.Surface : RagdollHit.Clear;
    }

    /// <summary>The skeleton of one player model, for finding out how somebody stood when they died.</summary>
    private sealed class Poser
    {
        private const float Step = 1f / 60f;
        private const int Steps = 12; // enough for a player to get from standing into their stride

        private readonly PlayerSkeleton _skeleton;
        private readonly PlayerAnimation _animation;
        private BoneMatrix[] _pose, _before;

        private Poser(PlayerSkeleton skeleton, PlayerAnimation animation)
        {
            (_skeleton, _animation) = (skeleton, animation);
            _pose = new BoneMatrix[animation.RagdollRig!.BodyOf.Length];
            _before = new BoneMatrix[_pose.Length];
        }

        public static Poser? Load(Func<string, byte[]?> read, string model, int skin)
        {
            if (read(model) is not { } file || read(model + ".framegroups") is not { } groups) return null;
            byte[]? info = read($"{model}_{skin}.txt") ?? read($"{model}_0.txt");
            if (info is null) return null;
            IqmData iqm = IqmReader.Read(file);
            var bones = new SkeletonManager();
            var skeletal = new IqmSkeletalModel(iqm);
            var config = PlayerSkeletonConfig.FromModelInfo(ModelInfoParser.Parse(System.Text.Encoding.UTF8.GetString(info)), bones, bones.Create(skeletal));
            var animation = new PlayerAnimation(iqm, FrameGroups.Parse(System.Text.Encoding.UTF8.GetString(groups)), config.BoneUpperBody > 0);
            if (animation.RagdollRig is null) return null;
            var poser = new Poser(new PlayerSkeleton(bones, skeletal, config), animation);
            poser.Rehearse();
            return poser;
        }

        // Let a body fall that nobody sees, so that the first death of a match does not have to wait for all this to be compiled.
        private void Rehearse()
        {
            Ragdoll body = Die(new Player(), new Ragdoll.Death(default, 0f, new Vector3(200f, 0f, 0f), new Vector3(100f, 0f, 100f), new Vector3(0f, 0f, 20f), true, 1));
            for (int i = 0; i < 90 && !body.Asleep; i++)
            {
                body.Fall(Step, Floor, false);
                body.Bounds();
                body.Frame(0f, false).Write();
            }
        }

        private static RagdollHit Floor(Vector3 from, Vector3 to, out Vector3 point, out Vector3 normal)
        {
            const float floor = -FeetBelowOrigin;
            (point, normal) = (to, Vector3.UnitZ);
            if (from.Z < floor) return RagdollHit.Inside;
            if (to.Z >= floor) return RagdollHit.Clear;
            point = Vector3.Lerp(from, to, (from.Z - floor) / (from.Z - to.Z));
            return RagdollHit.Surface;
        }

        public Ragdoll Die(Player p, in Ragdoll.Death death)
        {
            _animation.Reset();
            var stand = new Entity
            {
                Index = p.Index, ClassName = p.ClassName, Angles = new Vector3(0f, death.Yaw, 0f), Velocity = death.Velocity,
                Flags = death.OnGround ? EntFlags.OnGround : 0, IsDucked = p.IsDucked,
            };
            for (int i = 0; i < Steps; i++)
            {
                stand.Origin = death.Origin - death.Velocity * ((Steps - 1 - i) * Step);
                var (lower, upper) = _animation.Pose(stand, false, false, Step, death.OnGround ? i * Step : 0f);
                if (i < Steps - 2) continue;
                _skeleton.FromAnimation(lower, upper, Math.Clamp(p.ViewAngles.X, -89f, 89f), false, _animation);
                (_before, _pose) = (_pose, _before);
                _skeleton.ComputeAllBoneAbs(_pose);
            }
            return new Ragdoll(_animation.RagdollRig!, _pose, _before, Step, 0f, death);
        }
    }
}
