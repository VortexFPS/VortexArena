using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;

namespace VortexArena.Common;

/// <summary>
/// The composition root: wires the gameplay systems onto their ambient facades and builds the registries.
/// The host (client/server) calls <see cref="Boot"/> once at startup with the engine-services
/// implementation. Keeping this in <c>VortexArena.Common</c> means the headless server boots without Godot.
/// </summary>
public static class GameInit
{
    private static readonly object s_catalogGate = new();
    private static int s_catalogsRegisteredGen = -1;

    /// <summary>
    /// Pre-register the static gameplay catalogs (spawnfuncs, effects, notifications, sounds, minigames,
    /// status effects, score columns) once per <see cref="GameRegistries.ResetGeneration"/>. Safe to call
    /// off-thread on a load worker after <see cref="GameRegistries.Bootstrap"/> so <see cref="Boot"/>
    /// doesn't pay 30-50 ms of catalog JIT and dictionary population on the main thread.
    /// </summary>
    public static void PrewarmCatalogs()
    {
        int gen = GameRegistries.ResetGeneration;
        if (System.Threading.Volatile.Read(ref s_catalogsRegisteredGen) == gen)
            return;
        lock (s_catalogGate)
        {
            if (s_catalogsRegisteredGen == gen)
                return;
            VortexArena.Common.Gameplay.MapObjectsRegistry.RegisterAll();  // BSP entity spawnfuncs (func_door, trigger_*, …)
            VortexArena.Common.Gameplay.Effects.RegisterAll();             // named particle effects
            VortexArena.Common.Gameplay.Notifications.RegisterAll();       // kill-feed / announcer / centerprint
            VortexArena.Common.Gameplay.Sounds.RegisterAll();              // sound catalog
            VortexArena.Common.Gameplay.Minigames.RegisterAll();           // in-game minigames
            VortexArena.Common.Gameplay.StatusEffectsCatalog.RegisterAll(); // frozen/burning/buffs
            VortexArena.Common.Gameplay.Scoring.GameScores.RegisterAll();   // SP_* networked score columns
            System.Threading.Volatile.Write(ref s_catalogsRegisteredGen, gen);
        }
    }

    /// <summary>
    /// Install the gameplay systems (movement, damage, …) onto their facades. Filled in as each system
    /// lands; safe to call multiple times.
    /// </summary>
    public static void InstallGameplaySystems()
    {
        VortexArena.Common.Physics.Movement.System = new VortexArena.Common.Physics.PlayerPhysics();
        VortexArena.Common.Gameplay.Damage.Combat.System = new VortexArena.Common.Gameplay.Damage.DamageSystem();
        PrewarmCatalogs();
        // (more systems — gametype activation, etc. — wired as they land)
    }

    /// <summary>Full boot: install the engine facade, build the catalogs, install gameplay systems.</summary>
    public static void Boot(IEngineServices services)
    {
        Api.Services = services;
        GameRegistries.Bootstrap();   // source-generated registration tables (ADR-0003), then ConfigureAll
        InstallGameplaySystems();     // MapObjectsRegistry.RegisterAll etc. — must stay AFTER Bootstrap
    }
}
