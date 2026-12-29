using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;

namespace VortexArena.Net;

/// <summary>
/// Solid stand-ins for the other players and their bodies, in the world the client's own weapons are predicted in
/// (planning/specs/predicted-weapons.md, section 4.1). They stand where the screen shows those players, which is
/// also where the server puts them when it judges the shot, so a predicted shot meets the same people.
/// </summary>
public sealed class RemotePlayerStandIns(IEntityService entities)
{
    private sealed class StandIn
    {
        public required Entity Entity;
        public uint Round;
        public string? Model;
        public int Skin;
        public bool SpawnParity;
    }

    private readonly Dictionary<int, StandIn> _standIns = new();
    private readonly List<int> _gone = new();
    private uint _round;

    /// <summary>Names the species a player model belongs to, which decides the color of its blood.</summary>
    public System.Func<string, int, string?>? SpeciesOf { get; set; }

    /// <summary>Whether <see cref="Place"/> would do something with an entity of this kind.</summary>
    public static bool Concerns(NetEntityKind kind) => kind is NetEntityKind.Player or NetEntityKind.Body;

    /// <summary>Start a new round of <see cref="Place"/> calls.</summary>
    public void Begin() => _round++;

    /// <summary>Put the stand-in for <paramref name="state"/> at <paramref name="origin"/>, where it is drawn.</summary>
    public void Place(int id, in NetEntityState state, Vector3 origin)
    {
        // A body that was blown to bits is still sent, but hidden, and shots pass through where it was.
        bool dead = (state.Flags & NetEntityFlags.Dead) != 0;
        bool hidden = dead && state.Alpha == NetEntityState.HiddenAlpha;
        if (!Concerns(state.Kind) || hidden || !float.IsFinite(origin.LengthSquared()))
            return;

        if (!_standIns.TryGetValue(id, out StandIn? standIn))
        {
            Entity entity = entities.Spawn();
            entity.ClassName = state.Kind == NetEntityKind.Player ? "player" : PlayerBody.ClassName;
            entity.TakeDamage = DamageMode.Aim;
            if (state.Kind == NetEntityKind.Player)
                entity.Flags |= EntFlags.Client;
            _standIns.Add(id, standIn = new StandIn { Entity = entity });
        }
        standIn.Round = _round;

        Entity e = standIn.Entity;
        e.Team = state.Colormap;
        e.Velocity = state.Velocity;
        e.IsCorpse = dead;
        e.DeadState = dead ? DeadFlag.Dead : DeadFlag.No;
        e.ButtonChat = (state.Flags & NetEntityFlags.Typing) != 0;
        e.ModelIndex = state.ModelIndex;
        if (standIn.Model != state.Model || standIn.Skin != state.Skin)
        {
            standIn.Model = e.Model = state.Model;
            standIn.Skin = state.Skin;
            e.Species = ModelSpeciesEffects.Parse(SpeciesOf?.Invoke(state.Model ?? "", state.Skin));
        }
        standIn.SpawnParity = (state.Flags & NetEntityFlags.SpawnParity) != 0;
        StatusEffectsCatalog.Replace(e, state.StatusEffects);
        // Both read 0 unless the server lets this player predict kills.
        e.SetResourceExplicit(ResourceType.Health, state.Health);
        e.SetResourceExplicit(ResourceType.Armor, state.Armor);

        bool crouched = (state.Flags & NetEntityFlags.Crouched) != 0;
        Vector3 mins = crouched ? PlayerPhysics.CrouchMins : SpawnSystem.PlayerMins;
        Vector3 maxs = crouched ? PlayerPhysics.CrouchMaxs : SpawnSystem.PlayerMaxs;
        e.ViewOfs = crouched ? PlayerPhysics.CrouchViewOfs : PlayerPhysics.StandViewOfs;
        if (dead)
        {
            maxs = PlayerBody.CorpseMaxs(mins, maxs);
            e.ViewOfs = PlayerBody.CorpseViewOfs;
        }
        Solid solid = dead ? Solid.Corpse : Solid.SlideBox;
        if (e.Solid == solid && e.Origin == origin && e.Mins == mins && e.Maxs == maxs)
            return;
        e.Solid = solid;
        e.Origin = origin;
        entities.SetSize(e, mins, maxs);
        entities.SetOrigin(e, origin);
    }

    /// <summary>Take away everyone who was not placed since <see cref="Begin"/>.</summary>
    public void End()
    {
        _gone.Clear();
        foreach (var (id, standIn) in _standIns)
        {
            if (standIn.Round == _round)
                continue;
            entities.Remove(standIn.Entity);
            _gone.Add(id);
        }
        foreach (int id in _gone)
            _standIns.Remove(id);
    }

    /// <summary>The stand-in for the entity with this network id, or null when it has none.</summary>
    public Entity? Of(int id) => _standIns.TryGetValue(id, out StandIn? standIn) ? standIn.Entity : null;

    /// <summary>Tells one life of the player with this network id from the next.</summary>
    public bool SpawnParityOf(int id) => _standIns.TryGetValue(id, out StandIn? standIn) && standIn.SpawnParity;

    /// <summary>The network id behind a stand-in, or 0 when <paramref name="entity"/> is something else.</summary>
    public int IdOf(Entity? entity)
    {
        if (entity is not null)
            foreach (var (id, standIn) in _standIns)
                if (ReferenceEquals(standIn.Entity, entity))
                    return id;
        return 0;
    }
}
