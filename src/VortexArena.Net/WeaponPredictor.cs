using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Physics;

namespace VortexArena.Net;

/// <summary>
/// Runs the local player's weapons ahead of the server (planning/specs/predicted-weapons.md, sections 4.1 to 4.3).
///
/// <para>For every input command the client issues, <see cref="Step"/> runs the same weapon code the server will
/// run for that command, on a stand-in for the player and inside a <see cref="PredictionContext"/>, and remembers
/// the result. When the server reports its state after a command, <see cref="OnServerState"/> compares it with the
/// remembered one. If they agree nothing happens. If not, the server's state is taken over and the commands since
/// then are run again without effects.</para>
/// </summary>
public sealed class WeaponPredictor
{
    private const int Mask = PredictionBuffer.Capacity - 1;
    private const int ReloadImpulse = 20;

    private struct Entry
    {
        public uint Seq;
        public PredictedState Body;
        public BodyShape Shape;
    }

    /// <summary>What the shot origin needs to know about the body besides where it is.</summary>
    private struct BodyShape
    {
        public Vector3 Mins, Maxs, ViewOfs;
        public bool Ducked;
    }

    private readonly PredictionContext _context;
    private readonly PredictionServices _services;
    private readonly Entry[] _history = new Entry[PredictionBuffer.Capacity];
    private readonly OwnerWeaponState[] _states = new OwnerWeaponState[PredictionBuffer.Capacity];
    private readonly OwnerWeaponState _rules = new();
    private readonly CommandInput _input = new();
    private uint _latest, _enabledFromSeq;
    private bool _known;

    /// <param name="stepper">The physics of the player's own projectiles, or null to leave those to the server.</param>
    public WeaponPredictor(PredictionContext context, PredictionServices services, IProjectileStepper? stepper = null)
    {
        _context = context;
        _services = services;
        for (int i = 0; i < _states.Length; i++)
            _states[i] = new OwnerWeaponState();
        // The client flag is what marks a player to the shared code, for one so that ammo has an upper limit.
        // Its solidity decides what its own traces stop at, as it does for the server's player.
        Player = new Player
        {
            Health = 100f, Flags = EntFlags.Client, Solid = Solid.SlideBox, TakeDamage = DamageMode.Aim,
        };
        services.Self = Player;
        Pushes = new PredictedPushes(Shots);
        if (stepper is not null)
            Projectiles = new PredictedProjectiles(context, services, Player, Shots, stepper);
    }

    /// <summary>The stand-in the weapon code runs on. Never in a server's or the client's own entity table.</summary>
    public Player Player { get; }

    public PredictionContext Context => _context;
    public PredictionServices Services => _services;

    /// <summary>What the predicted shots have shown, against which the server's reports are checked.</summary>
    public PredictedShotLedger Shots { get; } = new();

    /// <summary>The hits of the predicted shots, matched against what the server reports.</summary>
    public PredictedHitLedger Hits { get; } = new();

    /// <summary>What the player's own explosions added to their movement.</summary>
    public PredictedPushes Pushes { get; }

    /// <summary>The player's projectiles in flight, or null when they are left to the server.</summary>
    public PredictedProjectiles? Projectiles { get; }

    /// <summary>The player's and the server's settings together allow it. Turning it off keeps the server's state.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The state shown to the player is a prediction: the server runs weapons per command and nothing is off.</summary>
    public bool Running => Enabled && _known && _rules.PerCommand;

    /// <summary>The predicted weapons are being used: the player is alive, on foot, and the match is on.</summary>
    public bool Active => Running && _rules.Active;

    /// <summary>
    /// The server fires this player's shots per command and says which command each came from, whether or not
    /// this client predicts them. Its own report of a shot is then enough to show the ones that were not predicted.
    /// </summary>
    public bool ServerNamesShots => _known && _rules.PerCommand;

    /// <summary>The state after the newest command. Only meaningful while <see cref="Running"/>.</summary>
    public OwnerWeaponState State => _states[_latest & Mask];

    /// <summary>How often the server's word differed, and which field differed last (for tests and traces).</summary>
    public int Corrections { get; private set; }
    public string? LastDifference { get; private set; }

    /// <summary>
    /// The server reports an effect or a sound of the player's command <paramref name="seq"/>, or of its projectile
    /// number <paramref name="index"/>. True when the client has shown it already.
    /// </summary>
    public bool Covers(uint seq, int index, long key, Vector3 at)
        => index != 0 && Projectiles is { } projectiles
            ? projectiles.Events.Covers(seq, Shots.TimeOf(seq), key, at)
            : Shots.Covers(seq, key);

    /// <summary>Forget everything, for a new connection or map.</summary>
    public void Reset()
    {
        _known = false;
        _latest = 0;
        _enabledFromSeq = 0;
        System.Array.Clear(_history);
        Shots.Clear();
        Hits.Clear();
        Projectiles?.Clear();
        Pushes.Clear();
    }

    /// <summary>
    /// Run the weapons for the command just issued. <paramref name="after"/> is where the command moved the
    /// player; <paramref name="body"/> supplies its hull and eye height, or null to keep the last ones.
    /// </summary>
    public void Step(in InputCommand command, in PredictedState after, Entity? body)
    {
        ref Entry entry = ref _history[command.Seq & Mask];
        entry.Seq = command.Seq;
        entry.Body = after;
        if (body is not null)
            entry.Shape = new BodyShape
            {
                Mins = body.Mins, Maxs = body.Maxs, ViewOfs = body.ViewOfs, Ducked = body.IsDucked,
            };
        else
            entry.Shape = _history[(command.Seq - 1) & Mask].Shape;
        _latest = command.Seq;
        if (Running)
        {
            if (_enabledFromSeq == 0)
                _enabledFromSeq = command.Seq;
            Run(command, entry, silent: false);
        }
        else
        {
            entry.Seq = 0; // not predicted while disabled or unknown
            Projectiles?.Clear();
        }
    }

    /// <summary>
    /// Take the server's state after command <paramref name="ackedSeq"/>. <paramref name="inputs"/> holds the
    /// commands issued since. <paramref name="server"/> is copied, not kept.
    /// </summary>
    public void OnServerState(OwnerWeaponState server, uint ackedSeq, PredictionBuffer inputs)
    {
        if (!server.PerCommand)
        {
            _rules.PerCommand = false;
            _known = false;
            return;
        }
        if (!Enabled)
        {
            _rules.CopyFrom(server);
            _known = true;
            _enabledFromSeq = 0;
            _states[ackedSeq & Mask].CopyFrom(server);
            _history[ackedSeq & Mask].Seq = 0;
            _latest = ackedSeq;
            using (_context.Enter())
                server.Apply(Player);
            return;
        }

        bool sameRules = _known && _rules.Active == server.Active && _rules.FireForbidden == server.FireForbidden
            && _rules.Locked == server.Locked && _rules.RateFactor == server.RateFactor
            && _rules.SpeedFactor == server.SpeedFactor;
        OwnerWeaponState mine = _states[ackedSeq & Mask];
        bool remembered = _known && _history[ackedSeq & Mask].Seq == ackedSeq;
        string? difference = remembered ? mine.FirstDifference(server) : "nothing remembered";
        _rules.CopyFrom(server);
        bool first = !_known || _enabledFromSeq == 0 || ackedSeq < _enabledFromSeq;
        _known = true;
        if (difference is null && sameRules)
            return;
        if (difference is not null && !first)
        {
            Corrections++;
            LastDifference = difference;
        }

        mine.CopyFrom(server);
        _history[ackedSeq & Mask].Seq = ackedSeq;
        using (_context.Enter())
        {
            server.Apply(Player);
            Projectiles?.BeginReplay(Player.WeaponState(new WeaponSlot(0)), ackedSeq);
        }
        uint newest = inputs.NextSeq - 1;
        if (newest <= ackedSeq)
        {
            _latest = ackedSeq;
            return;
        }
        for (uint seq = ackedSeq + 1; seq <= newest; seq++)
        {
            ref Entry entry = ref _history[seq & Mask];
            if (entry.Seq != seq || !inputs.TryGet(seq, out InputCommand command))
                continue; // more commands on the way than are remembered; the next server state settles it
            Run(command, entry, silent: true);
            _latest = seq;
        }
        if (_history[_latest & Mask].Seq != newest)
            _latest = ackedSeq;
    }

    private void Run(in InputCommand command, in Entry entry, bool silent)
    {
        OwnerWeaponState result = _states[command.Seq & Mask];
        Player p = Player;
        _context.RateFactor = _rules.RateFactor;
        _context.SpeedFactor = _rules.SpeedFactor;
        _context.DamageFactor = _rules.DamageFactor;
        _context.SelfForceFactor = _rules.SelfForceFactor;
        _context.FireForbidden = _rules.FireForbidden;
        _context.Silent = silent;
        using (_context.Enter())
        {
            // Nobody steers a rocket when they are dead or in a vehicle.
            p.DeadState = _rules.Active ? DeadFlag.No : DeadFlag.Dead;
            if (_rules.Active)
            {
                p.Origin = entry.Body.Origin;
                p.Velocity = entry.Body.Velocity;
                p.Flags = entry.Body.OnGround ? p.Flags | EntFlags.OnGround : p.Flags & ~EntFlags.OnGround;
                p.WarpFrame = entry.Body.WarpFrame;
                p.Mins = entry.Shape.Mins;
                p.Maxs = entry.Shape.Maxs;
                p.ViewOfs = entry.Shape.ViewOfs;
                p.IsDucked = entry.Shape.Ducked;
                p.ViewAngles = p.Angles = entry.Body.WarpFrame.ToRoom(command.ViewAngles);
                p.FrozenStat = _rules.Locked ? 1 : 0;
                p.WeaponSpreadKey = _rules.SpreadKey;
                _input.Set(command, p.ViewAngles);

                WeaponCommandStep.Begin(p, command.Seq, command.DeltaTime, serverTime: null);
                _services.Time = (float)p.WeaponClock;
                // As on the server, where a command runs inside a tick and its own length is on the player.
                _services.FrameTime = Projectiles?.TickLength ?? command.DeltaTime;
                if (!silent)
                    Shots.CommandRan(command.Seq, p.WeaponClock);
                if (WeaponImpulses.IsPredictable(command.Impulse)
                    && !(command.Impulse == ReloadImpulse && _rules.FireForbidden))
                    WeaponImpulses.Handle(p, command.Impulse);
                WeaponCommandStep.Run(p, _input);
            }
            else
                p.WeaponState(new WeaponSlot(0)).Swing = null;
            if (Projectiles is { } projectiles)
            {
                if (silent)
                    projectiles.Replayed(p.WeaponState(new WeaponSlot(0)));
                else
                {
                    Pushes.Command = command.Seq;
                    projectiles.Claim(command.Seq);
                    projectiles.Advance(command.DeltaTime);
                }
            }
            result.CopyFrom(_rules);
            result.Capture(p);
            _services.RemoveSpawned();
        }
        _context.Silent = false;
    }

    /// <summary>One command in the form the weapon code reads. Reused, so running a command allocates nothing.</summary>
    private sealed class CommandInput : IMovementInput
    {
        private InputButtons _buttons;

        public void Set(in InputCommand command, Vector3 angles)
        {
            _buttons = command.TypedButtons;
            ViewAngles = angles;
            FrameTime = command.DeltaTime;
            MoveValues = new Vector3(command.Forward, command.Side, command.Up);
            CommandSeq = command.Seq;
        }

        public Vector3 ViewAngles { get; private set; }
        public Vector3 MoveValues { get; private set; }
        public float FrameTime { get; private set; }
        public uint CommandSeq { get; private set; }
        public bool ButtonJump => (_buttons & InputButtons.Jump) != 0;
        public bool ButtonCrouch => (_buttons & InputButtons.Crouch) != 0;
        public bool ButtonUse => (_buttons & InputButtons.Use) != 0;
        public bool ButtonAttack1 => (_buttons & InputButtons.Attack) != 0;
        public bool ButtonAttack2 => (_buttons & InputButtons.Attack2) != 0;
        public bool ButtonHook => (_buttons & InputButtons.Hook) != 0;
        public bool ButtonZoom => (_buttons & InputButtons.Zoom) != 0;
    }
}
