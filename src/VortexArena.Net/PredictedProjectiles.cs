using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;

namespace VortexArena.Net;

/// <summary>
/// The player's own projectiles, flown by their client from the moment of the click
/// (planning/specs/predicted-weapons.md, section 6).
///
/// <para>The weapon code fires them into the predicted world like any other, and this class keeps them there and
/// steps them with the server's physics, in steps as long as the server's ticks, so that both fly the same path.
/// When the server's projectile with the same identity arrives, it is not drawn. It corrects the client's copy
/// instead, which stays the one on the screen until it hits something or the server's is gone.</para>
///
/// <para>A copy starts ahead of the server's by the round trip. Unless the player still controls it, it then flies
/// a little slower until it is level with the server's, so that by the time it reaches another player the server
/// has decided whether it hit them.</para>
/// </summary>
public sealed class PredictedProjectiles
{
    /// <summary>The slowest and the fastest a copy flies while it changes to the server's time.</summary>
    private const double SlowestRate = 0.5, FastestRate = 1.25;

    /// <summary>The lead in seconds that brings the rate down by all of 1. A lead of 0.1 s is gone after about 0.25 s.</summary>
    private const double EaseLead = 0.12;

    /// <summary>Time to blend small visual corrections (cl_projectile_blend_ms). Zero shows them immediately.</summary>
    public const float DefaultBlendMs = 100f;
    public const float MaxBlendMs = 200f;
    private float _blendMs = DefaultBlendMs;
    public float BlendMs
    {
        get => _blendMs;
        set => _blendMs = float.IsFinite(value) ? System.Math.Clamp(value, 0f, MaxBlendMs) : DefaultBlendMs;
    }

    /// <summary>A correction further than this is shown at once: something moved the projectile elsewhere.</summary>
    private const float MaxDrawnCorrection = 160f;

    /// <summary>How far the client's copy may be off before it is put right.</summary>
    private const float OriginTolerance = 0.25f, VelocityTolerance = 2f;

    /// <summary>How long a refused projectile takes to fade from the screen.</summary>
    private const double RefusedFade = 0.1;

    /// <summary>How long after its end a copy is remembered, for a server's copy that is still to come.</summary>
    private const double EndedMemory = 3.0;

    /// <summary>If the server's copy flies this many ticks past where the client's ended, the client was wrong.</summary>
    private const int EndTolerance = 6;

    private const int SuperContentsPeople = 0x02000000 | 0x20000000; // bodies and corpses
    private const int HistoryLength = 128;

    public enum FlightState
    {
        Flying,
        /// <summary>It reached another player, and only the server knows whether it hit them.</summary>
        Waiting,
        /// <summary>The server did not fire it. It fades out.</summary>
        Refused,
        /// <summary>It is gone. The record stays for the server's copy.</summary>
        Ended,
    }

    /// <summary>One projectile of the player's.</summary>
    public sealed class Flight
    {
        // Where it was after each of the last steps, and what changed its velocity besides the physics.
        internal readonly Vector3[] Origins = new Vector3[HistoryLength];
        internal readonly Vector3[] Velocities = new Vector3[HistoryLength];
        internal readonly Vector3[] Pushes = new Vector3[HistoryLength];
        internal double Age, EndedAt, EndedOn, FiredAt, BehindAt;
        internal float Born, ServerBorn, NextThink;
        internal int Steps, Missing, WaitStep;
        internal uint Stamp;
        /// <summary>The server has run the command, so from now on it decides who the projectile hits.</summary>
        internal bool Acknowledged;
        /// <summary>Another projectile or the weapon decided when it ends, such as a bolt that sets off an orb.</summary>
        internal bool SetOff;
        /// <summary>The server's went past somebody the client had in its way.</summary>
        internal bool IgnoresPeople;
        internal DamageMode SavedTakeDamage;
        internal Weapon? Weapon;
        // Cubic Hermite offsets from the corrected path. Never fed back into simulation or collision.
        internal Vector3 Offset, VelocityOffset;
        internal float BlendAge, BlendDuration;

        /// <summary>A number no other flight of this session has.</summary>
        public int Id { get; internal set; }
        public uint Seq { get; internal set; }
        public int Index { get; internal set; }
        public Entity Entity { get; internal set; } = null!;
        public FlightState State { get; internal set; }
        /// <summary>The network id of the server's copy, 0 while there is none.</summary>
        public int ServerId { get; internal set; }
        /// <summary>1 while it is there, going to 0 for one the server refused.</summary>
        public float Alpha { get; internal set; } = 1f;
        /// <summary>Where to draw it, and how fast it moves there.</summary>
        public Vector3 Origin { get; internal set; }
        public Vector3 Velocity { get; internal set; }
        /// <summary>The time on the projectile's own clock, which its fields such as <c>NextThink</c> refer to.</summary>
        public float Time { get; internal set; }
        public bool IsGone => State == FlightState.Ended;
        /// <summary>How far the copy is ahead of the server's, in seconds. For the trace and tests.</summary>
        public double Lead { get; internal set; }
    }

    /// <summary>A non-projectile timer spawned by a volley, such as Crylink's linkjoineffect convergence sparkle.</summary>
    private struct PendingEffect
    {
        public Entity Entity;
        public uint VolleySeq;
        public float TriggerAt;
    }

    private readonly PredictionServices _services;
    private readonly PredictionContext _context;
    private readonly Player _player;
    private readonly PredictedShotLedger _shots;
    private readonly IProjectileStepper _stepper;
    private readonly List<Flight> _flights = new();
    private readonly List<PendingEffect> _pendingEffects = new();
    private readonly Stack<Flight> _spare = new();
    private readonly List<(int Id, NetEntityState State)> _unpaired = new();
    private double _clock, _offset;
    private bool _offsetKnown;
    private float _serverTime;
    private uint _stamp, _acked;
    private int _lastId;

    public PredictedProjectiles(PredictionContext context, PredictionServices services, Player player,
        PredictedShotLedger shots, IProjectileStepper stepper)
    {
        _context = context;
        _services = services;
        _player = player;
        _shots = shots;
        _stepper = stepper;
    }

    /// <summary>Works out what the projectiles hit. Told which of them may still hurt others.</summary>
    public PredictedHits? Hits { get; set; }

    /// <summary>Knows the other players. Without it projectiles fly through them.</summary>
    public RemotePlayerStandIns? Others { get; set; }

    /// <summary>
    /// 0 = leave the projectiles to the server, 1 = fly them and ease back to the server's time, 2 = stay ahead
    /// for the whole flight (<c>cl_predict_projectiles</c>). Projectiles in flight keep flying.
    /// </summary>
    public int Mode { get; set; } = 1;

    /// <summary>The length of a server tick in seconds.</summary>
    public float TickLength { get; set; } = 1f / 64f;

    /// <summary>What the projectiles have shown, against which the server's reports are checked.</summary>
    public PredictedFlightLedger Events { get; } = new();

    /// <summary>All flights, those that have ended included (<see cref="Flight.IsGone"/>).</summary>
    public IReadOnlyList<Flight> Flights => _flights;

    /// <summary>Counts for the trace: fired, put right, refused by the server, and ended although the server's flew on.</summary>
    public int FiredCount { get; private set; }
    public int CorrectedCount { get; private set; }
    public int RefusedCount { get; private set; }
    /// <summary>In how many frames the server was further along with a projectile. One for each after a stall is normal.</summary>
    public int BehindCount { get; private set; }
    public int WrongEndCount { get; private set; }

    /// <summary>Take every projectile out of the world and forget it.</summary>
    public void Clear()
    {
        foreach (Flight flight in _flights)
        {
            _services.Discard(flight.Entity);
            Recycle(flight);
        }
        _flights.Clear();
        foreach (PendingEffect effect in _pendingEffects)
            _services.Discard(effect.Entity);
        _pendingEffects.Clear();
        Events.Clear();
        _offsetKnown = false;
    }

    /// <summary>Whether the server's projectile with this network id is one the client draws itself.</summary>
    public bool Hides(int serverId)
    {
        foreach (Flight flight in _flights)
            if (flight.ServerId == serverId)
                return true;
        return false;
    }

    // =====================================================================================
    //  Flying
    // =====================================================================================

    /// <summary>Take over what command <paramref name="seq"/> fired. Called while the command's results are still there.</summary>
    internal void Claim(uint seq)
    {
        if (Mode == 0)
            return;
        IReadOnlyList<Entity> spawned = _services.Spawned;
        for (int i = 0; i < spawned.Count; i++)
        {
            Entity e = spawned[i];
            if (e.IsFreed)
                continue;
            if (e.ShotIndex == 0)
            {
                if (e.ClassName == "linkjoineffect" && e.ShotSeq != 0 && e.NextThink > 0f
                    && TryGetVolleyClock(e.ShotSeq, out float volleyTime))
                {
                    _services.Keep(e);
                    i--;
                    float meetTime = System.MathF.Max(0f, e.NextThink - _services.Time);
                    _pendingEffects.Add(new PendingEffect
                    {
                        Entity = e,
                        VolleySeq = e.ShotSeq,
                        TriggerAt = volleyTime + meetTime,
                    });
                }
                continue;
            }
            if (e.ShotSeq != seq)
                continue;
            _services.Keep(e);
            i--;
            // The spread may have been drawn after the projectile was made.
            e.ShotDrewSecretly |= WeaponShot.DrewSecretly;
            Flight flight = _spare.TryPop(out Flight? used) ? used : new Flight();
            flight.Id = ++_lastId;
            flight.Seq = seq;
            flight.Index = e.ShotIndex;
            flight.Entity = e;
            flight.State = FlightState.Flying;
            flight.ServerId = 0;
            flight.Alpha = 1f;
            flight.Age = 0;
            flight.FiredAt = _player.WeaponClock;
            flight.BehindAt = -1;
            flight.Born = _services.Time;
            flight.NextThink = e.NextThink;
            flight.Steps = 0;
            flight.Missing = 0;
            flight.Acknowledged = false;
            flight.IgnoresPeople = false;
            flight.SetOff = false;
            flight.BlendDuration = 0f;
            flight.Lead = 0;
            flight.Weapon = Inventory.CurrentWeapon(_player);
            flight.Origins[0] = flight.Origin = e.Origin;
            flight.Velocities[0] = flight.Velocity = e.Velocity;
            flight.Time = flight.Born;
            _flights.Add(flight);
            FiredCount++;
        }
    }

    /// <summary>Let <paramref name="seconds"/> pass for every projectile. A new one does its first step at once.</summary>
    internal void Advance(float seconds)
    {
        _clock += seconds;
        Events.Now = _clock;
        if (_flights.Count == 0 && _pendingEffects.Count == 0)
            return;
        float time = _services.Time, frameTime = _services.FrameTime;
        AdoptSchedules(null, time);
        WeaponSlotState state = _player.WeaponState(new WeaponSlot(0));
        for (int i = 0; i < _flights.Count; i++)
        {
            Flight flight = _flights[i];
            if (flight.State == FlightState.Ended)
                continue;
            if (flight.BlendDuration > 0f)
            {
                flight.BlendAge += seconds;
                if (flight.BlendAge >= flight.BlendDuration || BlendMs == 0f)
                    flight.BlendDuration = 0f;
            }
            if (flight.State == FlightState.Refused)
            {
                flight.Alpha -= (float)(seconds / RefusedFade);
                if (flight.Alpha <= 0f)
                {
                    End(flight);
                    continue;
                }
            }
            if (flight.State == FlightState.Waiting)
            {
                flight.Velocity = Vector3.Zero;
                continue;
            }
            if (flight.Steps > 0) // it was fired just now otherwise
                flight.Age += seconds * RateOf(flight, state);
            Catch(flight);
        }
        StepPendingEffects();
        _services.Time = time;
        _services.FrameTime = frameTime;
    }

    private bool TryGetVolleyClock(uint volleySeq, out float volleyTime)
    {
        for (int i = 0; i < _flights.Count; i++)
        {
            Flight f = _flights[i];
            if (f.Seq == volleySeq && f.State is FlightState.Flying or FlightState.Waiting)
            {
                volleyTime = f.Born + f.Steps * TickLength;
                return true;
            }
        }
        volleyTime = 0f;
        return false;
    }

    /// <summary>Fire scheduled volley timers (e.g. Crylink linkjoineffect) once the volley's simulation clock reaches them.</summary>
    private void StepPendingEffects()
    {
        for (int i = _pendingEffects.Count - 1; i >= 0; i--)
        {
            PendingEffect effect = _pendingEffects[i];
            if (effect.Entity.IsFreed)
            {
                _pendingEffects.RemoveAt(i);
                continue;
            }
            int live = 0;
            float simTime = float.NegativeInfinity;
            bool acknowledged = false;
            for (int j = 0; j < _flights.Count; j++)
            {
                Flight f = _flights[j];
                if (f.Seq != effect.VolleySeq || f.State is not (FlightState.Flying or FlightState.Waiting))
                    continue;
                live++;
                float t = f.Born + f.Steps * TickLength;
                if (t > simTime)
                    simTime = t;
                acknowledged |= f.Acknowledged;
            }
            if (live < 2)
            {
                _services.Discard(effect.Entity);
                _pendingEffects.RemoveAt(i);
                continue;
            }
            if (simTime < effect.TriggerAt)
                continue;
            _services.Time = effect.TriggerAt;
            _services.FrameTime = TickLength;
            if (Hits is not null)
                Hits.OnlySelf = !Hits.ProjectileHits || acknowledged;
            effect.Entity.Think?.Invoke(effect.Entity);
            if (Hits is not null)
                Hits.OnlySelf = false;
            _services.Discard(effect.Entity);
            _pendingEffects.RemoveAt(i);
            AdoptSchedules(null, effect.TriggerAt);
        }
    }

    /// <summary>How fast time passes for the projectile.</summary>
    private double RateOf(Flight flight, WeaponSlotState state)
    {
        if (flight.ServerId == 0 || !_offsetKnown)
            return 1;
        flight.Lead = flight.Age - (_clock + _offset - flight.ServerBorn);
        if (Mode == 2 || flight.Weapon?.ControlsProjectile(_player, state, flight.Entity) == true)
            return 1;
        // A tick ahead of the server's last word, so that what the client can foresee is not late.
        return System.Math.Clamp(1 - (flight.Lead - TickLength) / EaseLead, SlowestRate, FastestRate);
    }

    /// <summary>Do the steps up to the flight's age, and work out where to draw it.</summary>
    private void Catch(Flight flight)
    {
        int wanted = (int)(flight.Age / TickLength) + 1;
        while (flight.Steps < wanted && flight.State is FlightState.Flying or FlightState.Refused)
            Step(flight);
        if (flight.State == FlightState.Waiting)
            flight.Age = flight.Steps * (double)TickLength;
        if (flight.State == FlightState.Ended)
            flight.Origin = flight.Entity.Origin; // it ended there, at the latest a tick after where it was drawn
        else
            Place(flight);
    }

    private void Step(Flight flight)
    {
        Entity e = flight.Entity;
        // From here on the server knows better who it hits, so the copy stops short of them.
        if (flight.Acknowledged && !flight.IgnoresPeople && Others is not null
            && _stepper.Ahead(e, TickLength) is { } met && Others.IdOf(met) != 0)
        {
            if (flight.State == FlightState.Refused)
            {
                End(flight); // nothing is going to happen here that it could wait for
                return;
            }
            flight.State = FlightState.Waiting;
            flight.WaitStep = flight.Steps + 1;
            return;
        }
        float time = flight.Born + flight.Steps * TickLength;
        // Spikes that are drawn together get their new course from the weapon, between two steps.
        Vector3 push = e.Velocity - flight.Velocities[flight.Steps % HistoryLength];
        if (Hits is not null)
            Hits.OnlySelf = !Hits.ProjectileHits || flight.Acknowledged;
        push += _stepper.Step(e, time, TickLength);
        if (Hits is not null)
            Hits.OnlySelf = false;
        flight.Steps++;
        Remember(flight, push);
        AdoptSchedules(flight, time);
        if (e.IsFreed)
            End(flight);
    }

    private void Remember(Flight flight, Vector3 push)
    {
        int slot = flight.Steps % HistoryLength;
        if (flight.BlendDuration > 0f)
        {
            int prev = (flight.Steps - 1) % HistoryLength;
            if (Vector3.Dot(flight.Velocities[prev], flight.Entity.Velocity) <= 0f
                || ProjectilePredictor.TrailDiscontinuity(flight.Entity.Origin - flight.Origins[prev], flight.Entity.Velocity, TickLength))
                flight.BlendDuration = 0f;
        }
        flight.Origins[slot] = flight.Entity.Origin;
        flight.Velocities[slot] = flight.Entity.Velocity;
        flight.Pushes[slot] = push;
        flight.NextThink = flight.Entity.NextThink;
    }

    /// <summary>
    /// A projectile that was given a time by something else, such as an orb that is to go off, has it on the
    /// other's clock. <paramref name="time"/> is what that clock showed.
    /// </summary>
    private void AdoptSchedules(Flight? by, float time)
    {
        foreach (Flight flight in _flights)
        {
            if (ReferenceEquals(flight, by) || flight.State == FlightState.Ended)
                continue;
            if (flight.Entity.IsFreed)
            {
                flight.SetOff = true;
                End(flight); // another projectile's explosion took it along
                continue;
            }
            if (flight.Entity.NextThink == flight.NextThink)
                continue;
            if (flight.Entity.NextThink > 0f)
                flight.Entity.NextThink += flight.Born + System.Math.Max(0, flight.Steps - 1) * TickLength - time;
            flight.NextThink = flight.Entity.NextThink;
            flight.SetOff = true;
        }
    }

    private void Place(Flight flight)
    {
        (flight.Origin, flight.Velocity) = Drawn(flight);
        if (flight.BlendDuration > 0f)
        {
            // Start with the previous on-screen position and tangent. Both errors reach zero together
            // at the deadline, independent of frame rate. Orient the model and trail along this same curve.
            float duration = flight.BlendDuration;
            float t = flight.BlendAge / duration, left = 1f - t;
            flight.Origin += left * left * ((1f + 2f * t) * flight.Offset + t * duration * flight.VelocityOffset);
            flight.Velocity += left * ((-6f * t / duration) * flight.Offset + (1f - 3f * t) * flight.VelocityOffset);
        }
        flight.Time = flight.Born + (float)flight.Age;
    }

    /// <summary>Where the flight is between its last two steps, before any correction is smoothed.</summary>
    private (Vector3 Origin, Vector3 Velocity) Drawn(Flight flight)
    {
        int to = flight.Steps % HistoryLength;
        if (flight.Steps == 0)
            return (flight.Origins[0], flight.Velocities[0]);
        int from = (flight.Steps - 1) % HistoryLength;
        Vector3 a = flight.Origins[from], b = flight.Origins[to];
        float reach = System.MathF.Max(flight.Velocities[from].Length(), flight.Velocities[to].Length()) * TickLength * 1.5f + 8f;
        float part = (float)System.Math.Clamp(flight.Age / TickLength - (flight.Steps - 1), 0, 1);
        return Vector3.DistanceSquared(a, b) > reach * reach // through a portal
            ? (b, flight.Velocities[to])
            : (Vector3.Lerp(a, b, part), flight.Velocities[to]);
    }

    private void End(Flight flight)
    {
        flight.State = FlightState.Ended;
        flight.EndedAt = _clock;
        flight.EndedOn = _player.WeaponClock;
        _services.Discard(flight.Entity);
    }

    private void Recycle(Flight flight)
    {
        flight.Entity = null!;
        flight.Weapon = null;
        flight.ServerId = 0;
        flight.State = FlightState.Ended;
        if (_spare.Count < 32)
            _spare.Push(flight);
    }

    // =====================================================================================
    //  Commands that are run again
    // =====================================================================================

    /// <summary>
    /// The commands after <paramref name="ackedSeq"/> are about to be run again. The weapon's own references to
    /// its projectiles go back to what they were then.
    /// </summary>
    internal void BeginReplay(WeaponSlotState state, uint ackedSeq)
    {
        state.LastRocket = Newest(state.LastRocket, ackedSeq);
        if (state.CrylinkWaitRelease != 0)
            state.CrylinkLastGroup = Newest(null, ackedSeq, "spike");
    }

    /// <summary>A command was run again: what it fired is thrown away, so point to what it fired the first time.</summary>
    internal void Replayed(WeaponSlotState state)
    {
        state.LastRocket = InFlight(state.LastRocket);
        state.CrylinkLastGroup = InFlight(state.CrylinkLastGroup);
    }

    private Entity? Newest(Entity? candidate, uint upTo, string? className = null)
    {
        className ??= candidate?.ClassName;
        if (className is null)
            return null;
        Entity? newest = null;
        foreach (Flight flight in _flights)
            if (flight.State != FlightState.Ended && flight.Index == 1 && flight.Seq <= upTo
                && flight.Entity.ClassName == className && (newest is null || flight.Seq > newest.ShotSeq))
                newest = flight.Entity;
        return newest;
    }

    private Entity? InFlight(Entity? projectile)
    {
        if (projectile is null || projectile.ShotIndex == 0 || _services.IsKept(projectile))
            return projectile;
        foreach (Flight flight in _flights)
            if (flight.State != FlightState.Ended && flight.Seq == projectile.ShotSeq && flight.Index == projectile.ShotIndex)
                return flight.Entity;
        return projectile;
    }

    // =====================================================================================
    //  The server's word
    // =====================================================================================

    /// <summary>
    /// Take the server's projectiles from a snapshot of <paramref name="serverTime"/>, when it had run the player's
    /// commands up to <paramref name="ackedSeq"/>. <paramref name="newest"/> is the client's newest command and
    /// <paramref name="shooter"/> the player's network id.
    /// </summary>
    public void OnSnapshot(float serverTime, uint ackedSeq, uint newest, int shooter, Dictionary<int, NetEntityState> entities)
    {
        _serverTime = serverTime;
        _acked = ackedSeq;
        _stamp++;
        // The two clocks run at the same speed, so the difference only changes with how long the packets take, and
        // when the client hangs: its commands do not cover all of that time. A packet can be late but not early, so
        // one from later than expected shows that the client is behind, and counts at once. Averaged in, a second's
        // worth of them in one frame would leave the estimate behind and slow down copies that have to catch up.
        double offset = serverTime - _clock;
        _offset = !_offsetKnown || offset > _offset || _offset - offset > 0.25 ? offset : _offset + (offset - _offset) * 0.1;
        _offsetKnown = true;

        _unpaired.Clear();
        if (_flights.Count != 0)
            foreach (var (id, state) in entities)
                if (state.Kind == NetEntityKind.Projectile && state.Shot.Index != 0 && state.Shot.Shooter == shooter)
                    Take(id, state, newest);
        PairNearest(newest);
        DropMissing(ackedSeq);
    }

    /// <summary>Follow the server's projectile <paramref name="id"/> with the flight it belongs to.</summary>
    private void Take(int id, in NetEntityState state, uint newest)
    {
        foreach (Flight flight in _flights)
            if (flight.ServerId == id)
            {
                Follow(flight, state);
                return;
            }
        uint seq = ShotTag.Resolve(state.Shot.Tag, newest);
        foreach (Flight flight in _flights)
            if (flight.ServerId == 0 && flight.Seq == seq && flight.Index == state.Shot.Index)
            {
                Pair(flight, id, state);
                return;
            }
        _unpaired.Add((id, state));
    }

    /// <summary>The server may have fired a shot on another command than the client: take the nearest.</summary>
    private void PairNearest(uint newest)
    {
        foreach ((int id, NetEntityState state) in _unpaired)
        {
            if (_shots.TimeOf(ShotTag.Resolve(state.Shot.Tag, newest)) is not { } fired)
                continue;
            Flight? nearest = null;
            foreach (Flight flight in _flights)
                if (flight.ServerId == 0 && flight.Index == state.Shot.Index
                    && System.Math.Abs(flight.FiredAt - fired) <= PredictedShotLedger.PairWindow
                    && (nearest is null || System.Math.Abs(flight.FiredAt - fired) < System.Math.Abs(nearest.FiredAt - fired)))
                    nearest = flight;
            if (nearest is not null)
                Pair(nearest, id, state);
        }
        _unpaired.Clear();
    }

    private void DropMissing(uint acked)
    {
        for (int i = _flights.Count - 1; i >= 0; i--)
        {
            Flight flight = _flights[i];
            if (flight.Stamp == _stamp && flight.ServerId != 0)
                continue;
            bool gone = flight.State == FlightState.Ended;
            if (flight.ServerId != 0)
            {
                // The server's is gone. What became of it, the server tells separately.
                if (!gone)
                    End(flight);
                _flights.RemoveAt(i);
                Recycle(flight);
                continue;
            }
            if (gone)
            {
                if (_clock - flight.EndedAt > EndedMemory)
                {
                    _flights.RemoveAt(i);
                    Recycle(flight);
                }
                continue;
            }
            if (acked < flight.Seq)
                continue;
            flight.Acknowledged = true;
            if (++flight.Missing >= 2 && flight.State != FlightState.Refused)
            {
                flight.SavedTakeDamage = flight.Entity.TakeDamage;
                flight.Entity.TakeDamage = DamageMode.No;
                flight.State = FlightState.Refused;
                RefusedCount++;
            }
        }
    }

    private void Pair(Flight flight, int id, in NetEntityState state)
    {
        flight.ServerId = id;
        flight.ServerBorn = state.Shot.Born;
        if (flight.State != FlightState.Ended)
        {
            flight.Acknowledged = true;
            if (flight.State == FlightState.Refused)
            {
                flight.State = FlightState.Flying;
                flight.Entity.TakeDamage = flight.SavedTakeDamage;
            }
            flight.Alpha = 1f;
        }
        Follow(flight, state);
    }

    private void Follow(Flight flight, in NetEntityState state)
    {
        flight.Stamp = _stamp;
        int step = (int)System.Math.Round((_serverTime - flight.ServerBorn) / TickLength);
        if (flight.State == FlightState.Ended)
        {
            // The client's copy hit something that was not there for the server. Show the server's from here on.
            // One that was set off ended ahead of its time, and the server is still to hear of what did it.
            if (step > flight.Steps + EndTolerance
                && (!flight.SetOff || _shots.TimeOf(_acked) > flight.EndedOn + EndTolerance * TickLength))
            {
                WrongEndCount++;
                _flights.Remove(flight);
                Recycle(flight);
            }
            return;
        }
        if (flight.State == FlightState.Waiting)
        {
            if (step < flight.WaitStep)
                return;
            // It went past them.
            flight.State = FlightState.Flying;
            flight.IgnoresPeople = true;
            flight.Entity.DpHitContentsMask &= ~SuperContentsPeople;
        }
        if (step >= 1)
            Correct(flight, step, state.Origin, state.Velocity);
    }

    /// <summary>Compare the copy with where the server had the projectile after <paramref name="step"/> ticks.</summary>
    private void Correct(Flight flight, int step, Vector3 origin, Vector3 velocity)
    {
        Entity e = flight.Entity;
        int slot = step % HistoryLength;
        if (step <= flight.Steps)
        {
            if (flight.Steps - step >= HistoryLength - 1)
                return; // too long ago to compare
            if (Vector3.DistanceSquared(flight.Origins[slot], origin) <= OriginTolerance * OriginTolerance
                && Vector3.DistanceSquared(flight.Velocities[slot], velocity) <= VelocityTolerance * VelocityTolerance)
                return;
        }

        if (step <= flight.Steps)
            CorrectedCount++;
        else if (flight.BehindAt != _clock)
        {
            flight.BehindAt = _clock;
            BehindCount++;
        }
        float nextThink = e.NextThink;
        int last = flight.Steps;
        using (_context.Enter())
        {
            float time = _services.Time, frameTime = _services.FrameTime;
            _services.Entities.SetOrigin(e, origin);
            e.Velocity = velocity;
            bool rests = velocity == Vector3.Zero && e.MoveType is MoveType.Toss or MoveType.Bounce;
            e.Flags = rests ? e.Flags | EntFlags.OnGround : e.Flags & ~EntFlags.OnGround;
            flight.Origins[slot] = origin;
            flight.Velocities[slot] = velocity;
            if (step > last)
            {
                // The server is ahead: this is news.
                flight.Steps = step;
                flight.Origins[(step - 1) % HistoryLength] = origin - velocity * TickLength;
                flight.Velocities[(step - 1) % HistoryLength] = velocity;
                flight.Age = System.Math.Max(flight.Age, (step - 1) * (double)TickLength);
            }
            for (int next = step + 1; next <= last; next++)
            {
                int at = next % HistoryLength;
                _stepper.Coast(e, flight.Pushes[at], flight.Born + (next - 1) * TickLength, TickLength);
                flight.Origins[at] = e.Origin;
                flight.Velocities[at] = e.Velocity;
            }
            _services.Time = time;
            _services.FrameTime = frameTime;
        }
        e.NextThink = nextThink;

        // Rebase even a second correction on what the player actually sees. A teleport, stop or
        // reversal needs the new pose immediately, without a curve across the discontinuity.
        var corrected = Drawn(flight);
        flight.Offset = flight.Origin - corrected.Origin;
        flight.VelocityOffset = flight.Velocity - corrected.Velocity;
        flight.BlendAge = 0f;
        flight.BlendDuration = flight.Offset.LengthSquared() <= MaxDrawnCorrection * MaxDrawnCorrection
            && Vector3.Dot(flight.Velocity, corrected.Velocity) > 0f
            ? BlendMs * 0.001f : 0f;
        Place(flight);
    }
}
