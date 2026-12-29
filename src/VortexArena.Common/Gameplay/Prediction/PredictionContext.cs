using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay.Damage;
using VortexArena.Common.Math;
using VortexArena.Common.Services;

namespace VortexArena.Common.Gameplay;

/// <summary>
/// Everything the shared weapon code reaches through process-wide globals, for one client that is running
/// that code ahead of the server (planning/specs/predicted-weapons.md, section 4.2).
///
/// The weapon code was written for one world per process: it asks <see cref="Api"/> for the clock and the
/// map, hands damage to <see cref="Combat.System"/> and effects to <see cref="EffectEmitter.Sink"/>. While a
/// context is entered on a thread, those globals answer from the context on that thread only, so the client
/// can run a shot next to a listen server without touching the server's state. In detail:
/// <list type="bullet">
///   <item>engine services, damage, effects, random numbers and warpzones come from the context;</item>
///   <item>lag compensation, accuracy, score and notifications do nothing (they are the server's);</item>
///   <item>mutator hooks do not run, because their handlers hold the server's state. The two hook results
///   that change fire timing and projectile speed arrive from the server as <see cref="RateFactor"/> and
///   <see cref="SpeedFactor"/>.</item>
/// </list>
/// </summary>
public sealed class PredictionContext
{
    [System.ThreadStatic] private static PredictionContext? _current;

    /// <summary>The context entered on this thread, or null when this thread runs real gameplay.</summary>
    public static PredictionContext? Current => _current;

    /// <summary>True while this thread is predicting: what it does must not leave the client.</summary>
    public static bool Active => _current is not null;

    public PredictionContext(IEngineServices services) => Services = services;

    /// <summary>The client's own world: its map collision, stand-ins for the other players, its clock.</summary>
    public IEngineServices Services { get; }

    /// <summary>Records what a shot would have hit. Never changes anyone's health.</summary>
    public IDamageSystem Damage { get; set; } = NullDamage.Instance;

    /// <summary>Plays or records the effects of a predicted shot.</summary>
    public IEffectSink Effects { get; set; } = NullEffects.Instance;

    /// <summary>The random numbers of a predicted shot. Seeded per shot, so both sides draw the same ones.</summary>
    public PrandomContext Random { get; } = new();

    /// <summary>The client map's warpzones, or null on a map without any.</summary>
    public WarpzoneManager? Warpzones { get; set; }

    /// <summary>The refire multiplier the server's mutators give this player (QC <c>W_WeaponRateFactor</c>).</summary>
    public float RateFactor { get; set; } = 1f;

    /// <summary>The projectile speed multiplier the server's mutators give this player (QC <c>W_WeaponSpeedFactor</c>).</summary>
    public float SpeedFactor { get; set; } = 1f;

    /// <summary>The multiplier the server's mutators put on the damage this player deals (Strength and the like).</summary>
    public float DamageFactor { get; set; } = 1f;

    /// <summary>The multiplier the server's mutators put on the push of this player's own explosions.</summary>
    public float SelfForceFactor { get; set; } = 1f;

    /// <summary>The server refuses this player's attacks right now (round countdown and the like).</summary>
    public bool FireForbidden { get; set; }

    /// <summary>
    /// The shipped <c>cl_weaponpriority</c>, which fills up the player's own list the way the server does when
    /// it receives it (<see cref="WeaponOrder.FixWeaponOrderForceComplete"/>).
    /// </summary>
    public string DefaultWeaponPriority { get; set; } = "";

    /// <summary>
    /// Where the player's own settings live. On a listen host the services above read the server's, which is a
    /// different store.
    /// </summary>
    public ICvarService? PlayerCvars { get; set; }

    /// <summary>The player's own <c>cl_gunalign</c>.</summary>
    public int GunAlign { get; set; } = 3;

    /// <summary>
    /// Set while old commands are run again after a correction: the player already saw and heard them, so
    /// effects, sounds and hits are dropped and only the weapon state changes.
    /// </summary>
    public bool Silent { get; set; }

    internal IDamageSystem ActiveDamage => Silent ? NullDamage.Instance : Damage;
    internal IEffectSink ActiveEffects => Silent ? NullEffects.Instance : Effects;

    /// <summary>Make this context answer for the globals on the current thread until the result is disposed.</summary>
    public Scope Enter() => new(this);

    /// <summary>The entered state of a context. Restores what was there before, so contexts can nest.</summary>
    public readonly struct Scope : System.IDisposable
    {
        private readonly PredictionContext? _previous;
        private readonly IEngineServices? _previousServices;

        internal Scope(PredictionContext context)
        {
            _previous = _current;
            _previousServices = Api.ThreadServices;
            _current = context;
            Api.SetThreadServices(context.Services);
        }

        public void Dispose()
        {
            _current = _previous;
            if (_previousServices is null) Api.ClearThreadServices();
            else Api.SetThreadServices(_previousServices);
        }
    }

    private sealed class NullDamage : IDamageSystem
    {
        public static readonly NullDamage Instance = new();
        public float Apply(in DamageInfo info) => 0f;
    }

    private sealed class NullEffects : IEffectSink
    {
        public static readonly NullEffects Instance = new();
        public void Emit(in EffectRequest request) { }
        public void Emit(FireballBlastEffect effect) { }
        public void Emit(AttachedDamageHit hit) { }
    }
}
