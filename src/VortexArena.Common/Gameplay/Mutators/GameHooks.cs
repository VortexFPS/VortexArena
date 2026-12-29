using System.Numerics;
using VortexArena.Common.Framework;

namespace VortexArena.Common.Gameplay;

/// <summary>
/// The gameplay hook bus — the C# successor to QuakeC's MUTATOR_HOOKABLE / CALLHOOK chains
/// (common/mutators/base.qh, server/mutators/events.qh). Each chain is a typed
/// <see cref="HookChain{TArgs}"/>; handlers receive a <c>ref</c> args struct, which replaces QC's global
/// M_ARGV(i, ...) in/out slots with real fields (ADR-0003, specs/entity-model.md).
///
/// Mutators <see cref="MutatorBase.Hook"/> on enable and <see cref="MutatorBase.Unhook"/> on disable.
/// </summary>
public static class GameHooks
{
    /// <summary>Format extra chat escapes before the stock format pass. Chat still uses the host flood and delivery rules.</summary>
    public struct ChatFormatArgs(Player player, string text)
    {
        public readonly Player Player = player;
        public string Text = text;
    }
    public static readonly HookChain<ChatFormatArgs> ChatFormat = new();

    /// <summary>Unknown verbs from the trusted server console only. Player commands have a separate chain.</summary>
    public struct ServerCommandArgs(IReadOnlyList<string> words, Action<string> reply)
    {
        public readonly IReadOnlyList<string> Words = words;
        public readonly Action<string> Reply = reply;
    }
    public static readonly HookChain<ServerCommandArgs> ServerCommand = new();

    /// <summary>Path remapping for models and sounds already available to the match.</summary>
    public struct AssetArgs(Entity? source, string path, bool sound)
    {
        public readonly Entity? Source = source;
        public readonly bool Sound = sound;
        public string Path = path;
    }
    public static readonly HookChain<AssetArgs> Asset = new();
    public static string ResolveAsset(Entity? source, string path, bool sound)
    {
        if (Asset.Count == 0 || string.IsNullOrEmpty(path) || path[0] == '*') return path;
        var args = new AssetArgs(source, path, sound);
        Asset.Call(ref args);
        return args.Path;
    }

    /// <summary>Return true to pass through another player during a box sweep. Point traces still hit.</summary>
    public readonly record struct PlayerContactArgs(Player Mover, Player Other);
    public static readonly HookChain<PlayerContactArgs> PlayerContact = new();

    /// <summary>Return true to veto a request to leave spectator mode before changing any player state.</summary>
    public readonly record struct JoinRequestArgs(Player Player);
    public static readonly HookChain<JoinRequestArgs> JoinRequest = new();

    /// <summary>
    /// Args for the PlayerDamage_SplitHealthArmor hook (server/mutators/events.qh
    /// EV_PlayerDamage_SplitHealthArmor). QC passed inflictor/attacker/target/force as inputs,
    /// damage-take and damage-save as in/out, and deathtype/total-damage as inputs.
    ///
    /// This phase models the fields the sample (vampire) mutator needs: attacker, target, the in/out
    /// health damage (<see cref="DamageTake"/>) and armor damage (<see cref="DamageSave"/>), and deathtype.
    /// </summary>
    public struct PlayerDamageArgs
    {
        // inputs
        public readonly Entity Attacker;   // M_ARGV(1, entity)
        public readonly Entity Target;     // M_ARGV(2, entity)
        public readonly int DeathType;     // M_ARGV(6, float)

        // in/out (handlers may read and rewrite)
        public float DamageTake;           // M_ARGV(4, float) — health damage
        public float DamageSave;           // M_ARGV(5, float) — armor damage

        /// <summary>
        /// QC <c>M_ARGV(3, vector)</c> = <c>damage_force</c>: the knockback impulse for this hit. The
        /// globalforces mutator reads it (and the existing handlers leave it untouched) to spread the
        /// knockback to nearby players. In/out for parity with QC's argv slot, though no current handler
        /// rewrites it.
        /// </summary>
        public Vector3 Force;              // M_ARGV(3, vector) — damage_force

        // ----- Mayhem additions (additive — do NOT reorder/remove the fields above) -----
        // The original ctor passed deathType as a hardcoded 0 (the string→int deathtype map isn't modelled in
        // this port, and no SplitHealthArmor handler read the int slot). Mayhem's scoring handler needs three
        // more QC argv slots that the vampire/buffs/globalforces handlers never used, so they are added here
        // (purely additive) rather than changing the existing readonly fields' meaning:

        /// <summary>
        /// QC <c>M_ARGV(1, entity)</c> = the TRUE frag attacker, which may be <c>NULL</c> for a world/
        /// environmental death (where <see cref="Attacker"/> is coalesced to the target so the legacy handlers
        /// keep a non-null attacker). Mayhem branches on this: a non-null player attacker accrues damage, a null
        /// attacker is an environmental suicide credited against the victim.
        /// </summary>
        public readonly Entity? FragAttacker;

        /// <summary>QC <c>M_ARGV(6, float)</c> = <c>deathtype</c> as the port's string tag (<see cref="DeathType"/>
        /// stays the legacy int slot). Mayhem branches on the environmental deathtypes (kill/drown/void/lava/…).</summary>
        public readonly string FragDeathType;

        /// <summary>QC <c>M_ARGV(7, float)</c> = <c>frag_damage</c>: the full incoming damage BEFORE the
        /// health/armor split (so the handler can compute the overkill excess = damage − take − save).</summary>
        public readonly float FragDamage;

        public PlayerDamageArgs(Entity attacker, Entity target, float damageTake, float damageSave,
            int deathType, Vector3 force = default)
        {
            Attacker = attacker;
            Target = target;
            DamageTake = damageTake;
            DamageSave = damageSave;
            DeathType = deathType;
            Force = force;
            FragAttacker = attacker;
            FragDeathType = Damage.DeathTypes.Generic;
            FragDamage = 0f;
        }

        /// <summary>
        /// The full QC <c>EV_PlayerDamage_SplitHealthArmor</c> argv set: the legacy
        /// (attacker/target/take/save/force) plus the Mayhem slots (the true nullable
        /// <paramref name="fragAttacker"/>, the string <paramref name="fragDeathType"/>, and the pre-split
        /// <paramref name="fragDamage"/>). <paramref name="attacker"/> should be the non-null coalesced attacker
        /// (target for a world death) so the existing handlers keep working.
        /// </summary>
        public PlayerDamageArgs(Entity attacker, Entity target, float damageTake, float damageSave,
            Vector3 force, Entity? fragAttacker, string fragDeathType, float fragDamage)
        {
            Attacker = attacker;
            Target = target;
            DamageTake = damageTake;
            DamageSave = damageSave;
            DeathType = 0;
            Force = force;
            FragAttacker = fragAttacker;
            FragDeathType = fragDeathType ?? Damage.DeathTypes.Generic;
            FragDamage = fragDamage;
        }
    }

    /// <summary>
    /// Fired as a player takes damage, after the health/armor split is computed
    /// (QC PlayerDamage_SplitHealthArmor). Used here by the vampire mutator to heal the attacker.
    /// </summary>
    public static readonly HookChain<PlayerDamageArgs> PlayerDamageSplitHealthArmor = new();

    // ----------------------------------------------------------------------------------------------
    //  Chains for server mods (VortexArena.Common.Modding)
    //
    //  These cover what a full-conversion mod needs without touching the engine. Each has a Fire*
    //  method that first checks whether anyone is subscribed, so an unused chain costs one compare.
    //  For the chains with a Handled field, a handler takes the event over by setting that field or
    //  by returning true; later handlers still run and can see the field.
    //
    //  Handlers run on the simulation thread. PlayerPhysicsModify is the one exception: see there.
    // ----------------------------------------------------------------------------------------------

    /// <summary>A map entity is about to be spawned by its classname.</summary>
    public struct MapEntitySpawnArgs
    {
        public readonly string ClassName;
        public readonly Vector3 Origin;
        public readonly Vector3 Angles;
        /// <summary>All key/value pairs of the entity in the map file.</summary>
        public readonly IReadOnlyDictionary<string, string> Fields;
        /// <summary>True when the entity is taken care of; the built-in spawn function is then skipped.</summary>
        public bool Handled;
        /// <summary>
        /// The entity, already created with its map fields applied. A handler may set this up, or put its own
        /// entity (or null, for "nothing here") in its place; the original is then removed.
        /// </summary>
        public Entity? SpawnedEntity;

        public MapEntitySpawnArgs(string className, Vector3 origin, Vector3 angles,
            IReadOnlyDictionary<string, string> fields, Entity? entity)
        {
            ClassName = className;
            Origin = origin;
            Angles = angles;
            Fields = fields;
            Handled = false;
            SpawnedEntity = entity;
        }
    }

    /// <summary>Fired for each entity of the map before its built-in spawn function runs.</summary>
    public static readonly HookChain<MapEntitySpawnArgs> MapEntitySpawn = new();

    /// <summary>Map metadata after the engine applies worldspawn, including on a map rebuild.</summary>
    public readonly record struct MapWorldspawnArgs(IReadOnlyDictionary<string, string> Fields);
    public static readonly HookChain<MapWorldspawnArgs> MapWorldspawn = new();

    /// <summary>Start of a server frame.</summary>
    public struct ServerTickArgs
    {
        public readonly float Dt;
        public readonly float ServerTime;
        public ServerTickArgs(float dt, float serverTime) { Dt = dt; ServerTime = serverTime; }
    }

    /// <summary>Fired once per server frame, before the frame's movement and thinks.</summary>
    public static readonly HookChain<ServerTickArgs> ServerTick = new();

    /// <summary>A player entered play.</summary>
    public struct PlayerSpawnArgs
    {
        public readonly Player Player;
        public PlayerSpawnArgs(Player player) { Player = player; }
    }

    /// <summary>Fired after a player (or bot) has spawned with loadout and position set.</summary>
    public static readonly HookChain<PlayerSpawnArgs> PlayerSpawn = new();

    /// <summary>Per-player think, before or after the player's own processing for one input frame.</summary>
    public struct PlayerThinkArgs
    {
        public readonly Player Player;
        public readonly float Dt;
        public PlayerThinkArgs(Player player, float dt) { Player = player; Dt = dt; }
    }

    /// <summary>Fired before a player's input frame is processed, also for dead players and observers.</summary>
    public static readonly HookChain<PlayerThinkArgs> PlayerPreThink = new();

    /// <summary>Fired after a player's input frame was processed; pairs with <see cref="PlayerPreThink"/>.</summary>
    public static readonly HookChain<PlayerThinkArgs> PlayerPostThink = new();

    /// <summary>A player died.</summary>
    public struct PlayerDeathArgs
    {
        public readonly Player Victim;
        /// <summary>Who is to blame; null for the world (lava, falling, a map hazard).</summary>
        public readonly Entity? Attacker;
        /// <summary>What did the damage, such as a projectile.</summary>
        public readonly Entity? Inflictor;
        public readonly string DeathType;
        public PlayerDeathArgs(Player victim, Entity? attacker, Entity? inflictor, string deathType)
        {
            Victim = victim;
            Attacker = attacker;
            Inflictor = inflictor;
            DeathType = deathType;
        }
    }

    /// <summary>Fired once the death is certain (no gametype revived the player), before the corpse is set up.</summary>
    public static readonly HookChain<PlayerDeathArgs> PlayerDeath = new();

    /// <summary>A player pressed a key bound to an impulse.</summary>
    public struct PlayerImpulseArgs
    {
        public readonly Player Player;
        public readonly int Impulse;
        /// <summary>True when the impulse was used; the built-in meaning is then skipped.</summary>
        public bool Handled;
        public PlayerImpulseArgs(Player player, int impulse) { Player = player; Impulse = impulse; Handled = false; }
    }

    /// <summary>Fired before an impulse gets its built-in meaning. Not during intermission, map vote or a pause.</summary>
    public static readonly HookChain<PlayerImpulseArgs> PlayerImpulse = new();

    /// <summary>A client joined or left.</summary>
    public struct ClientArgs
    {
        /// <summary>The server's id of the connection, or -1 for a bot (and where no network is running).</summary>
        public readonly int PeerId;
        public readonly Player Player;
        public ClientArgs(int peerId, Player player) { PeerId = peerId; Player = player; }
    }

    /// <summary>Fired when a client or bot has connected. It is an observer until <see cref="PlayerSpawn"/>.</summary>
    public static readonly HookChain<ClientArgs> ClientConnected = new();

    /// <summary>Fired when a connected client or bot leaves, while its player still exists.</summary>
    public static readonly HookChain<ClientArgs> ClientDisconnected = new();

    /// <summary>A client sent a console command to the server.</summary>
    public struct ClientCommandArgs
    {
        public readonly int PeerId;
        public readonly Player Player;
        /// <summary>The command word, in lower case.</summary>
        public readonly string Command;
        /// <summary>The words after the command.</summary>
        public readonly IReadOnlyList<string> Args;
        /// <summary>Everything after the command, as typed.</summary>
        public readonly string RawArgs;
        /// <summary>Prints a line to that client's console.</summary>
        public readonly Action<string> Reply;
        /// <summary>True when the command was carried out; the built-in one is then skipped.</summary>
        public bool Handled;
        public ClientCommandArgs(int peerId, Player player, string command, IReadOnlyList<string> args,
            string rawArgs, Action<string> reply)
        {
            PeerId = peerId;
            Player = player;
            Command = command;
            Args = args;
            RawArgs = rawArgs;
            Reply = reply;
            Handled = false;
        }
    }

    /// <summary>
    /// Fired before a client's command is looked up, after the ban and flood checks. Clients choose the text, so
    /// treat it as untrusted. Commands that only an administrator may use never get here.
    /// </summary>
    public static readonly HookChain<ClientCommandArgs> ClientCommand = new();

    /// <summary>The movement values of one player for one step.</summary>
    public struct PlayerPhysicsModifyArgs
    {
        public readonly Entity Player;
        public readonly float Dt;
        /// <summary>
        /// True when a client is predicting its own movement rather than the server deciding it. Prediction runs
        /// on the main thread and may repeat a step several times, and <see cref="Player"/> is then the client's
        /// stand-in, not the server's player. So on such a call only write to these args and to the entity.
        /// </summary>
        public readonly bool Predicted;
        /// <summary>Factor on the top speeds (as the Speed powerup does); starts at 1.</summary>
        public float MaxSpeedMultiplier;
        /// <summary>Factor on gravity; starts at 1.</summary>
        public float GravityMultiplier;
        /// <summary>Factor on acceleration in the air; starts at 1.</summary>
        public float AirAccelMultiplier;
        /// <summary>
        /// True when the handler moved the player itself: jumping, acceleration, gravity and collision of the
        /// built-in step are then skipped.
        /// </summary>
        public bool CustomStepHandled;
        public PlayerPhysicsModifyArgs(Entity player, float dt, bool predicted)
        {
            Player = player;
            Dt = dt;
            Predicted = predicted;
            MaxSpeedMultiplier = 1f;
            GravityMultiplier = 1f;
            AirAccelMultiplier = 1f;
            CustomStepHandled = false;
        }
    }

    /// <summary>
    /// Fired in each movement step of a living player or an observer, once powerups and gametype have had their
    /// say. A remote client does not have the mod, so it predicts without these changes and is corrected by the
    /// server; on the server's own machine the prediction calls the chain too (see
    /// <see cref="PlayerPhysicsModifyArgs.Predicted"/>).
    /// </summary>
    public static readonly HookChain<PlayerPhysicsModifyArgs> PlayerPhysicsModify = new();

    /// <summary>
    /// Fire <see cref="MapEntitySpawn"/>. True when a handler took the entity over; <paramref name="entity"/> is
    /// then what it left in place, possibly null.
    /// </summary>
    public static bool FireMapEntitySpawn(string className, Vector3 origin, Vector3 angles,
        IReadOnlyDictionary<string, string> fields, ref Entity? entity)
    {
        if (MapEntitySpawn.Count == 0) return false;
        var a = new MapEntitySpawnArgs(className, origin, angles, fields, entity);
        if (!(MapEntitySpawn.Call(ref a, ref a.Handled))) return false;
        entity = a.SpawnedEntity;
        return true;
    }

    public static void FireServerTick(float dt, float serverTime)
    {
        if (ServerTick.Count == 0) return;
        var a = new ServerTickArgs(dt, serverTime);
        ServerTick.Call(ref a);
    }

    public static void FirePlayerSpawn(Player player)
    {
        if (PlayerSpawn.Count == 0) return;
        var a = new PlayerSpawnArgs(player);
        PlayerSpawn.Call(ref a);
    }

    public static void FirePlayerPreThink(Player player, float dt)
    {
        if (PlayerPreThink.Count == 0) return;
        var a = new PlayerThinkArgs(player, dt);
        PlayerPreThink.Call(ref a);
    }

    public static void FirePlayerPostThink(Player player, float dt)
    {
        if (PlayerPostThink.Count == 0) return;
        var a = new PlayerThinkArgs(player, dt);
        PlayerPostThink.Call(ref a);
    }

    public static void FirePlayerDeath(Player victim, Entity? attacker, Entity? inflictor, string deathType)
    {
        if (PlayerDeath.Count == 0) return;
        var a = new PlayerDeathArgs(victim, attacker, inflictor, deathType);
        PlayerDeath.Call(ref a);
    }

    /// <summary>Fire <see cref="PlayerImpulse"/>. True when a handler used the impulse.</summary>
    public static bool FirePlayerImpulse(Player player, int impulse)
    {
        if (PlayerImpulse.Count == 0) return false;
        var a = new PlayerImpulseArgs(player, impulse);
        return PlayerImpulse.Call(ref a, ref a.Handled);
    }

    /// <summary>Fire <see cref="PlayerPhysicsModify"/>, asking the handlers for changes to one movement step.</summary>
    public static PlayerPhysicsModifyArgs FirePlayerPhysicsModify(Entity player, float dt, bool predicted)
    {
        var a = new PlayerPhysicsModifyArgs(player, dt, predicted);
        PlayerPhysicsModify.Call(ref a, ref a.CustomStepHandled);
        return a;
    }
}
