using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Services;

namespace VortexArena.Common.Gameplay;

/// <summary>
/// The engine services of a <see cref="PredictionContext"/>: the client's own map, entity table and settings,
/// with a clock the predictor sets to the command it is running, and a record of what that command spawned.
/// </summary>
public sealed class PredictionServices : IEngineServices, IGameClock, ISoundService
{
    private readonly IEngineServices _world;
    private readonly SpawnRecorder _entities;

    /// <param name="world">The client's own services. Must not be the ones a server in this process uses.</param>
    public PredictionServices(IEngineServices world)
    {
        _world = world;
        _entities = new SpawnRecorder(world.Entities);
    }

    /// <summary>The time of the command being run.</summary>
    public float Time { get; set; }

    /// <summary>The length of the command being run.</summary>
    public float FrameTime { get; set; }

    /// <summary>Entities spawned since <see cref="RemoveSpawned"/>, for the most part the shot's projectiles.</summary>
    public IReadOnlyList<Entity> Spawned => _entities.Spawned;

    /// <summary>
    /// The player whose weapons are predicted. They are in no entity table, because their body moves by its own
    /// prediction, but an explosion must still find them.
    /// </summary>
    public Entity? Self { get => _entities.Self; set => _entities.Self = value; }

    /// <summary>
    /// Keep a projectile the last command fired. It stays in the world until it removes itself or
    /// <see cref="Discard"/> does, and commands that are run again do not see it.
    /// </summary>
    public void Keep(Entity projectile)
    {
        _entities.Spawned.Remove(projectile);
        _entities.Kept.Add(projectile);
    }

    /// <summary>Whether <paramref name="entity"/> was kept.</summary>
    public bool IsKept(Entity entity) => _entities.Kept.Contains(entity);

    /// <summary>Take a kept projectile out of the world, unless it has left by itself.</summary>
    public void Discard(Entity projectile)
    {
        _entities.Kept.Remove(projectile);
        if (!projectile.IsFreed)
            _world.Entities.Remove(projectile);
    }

    /// <summary>Plays the sounds of a predicted shot. Not called while old commands are run again.</summary>
    public ISoundService? SoundOutput { get; set; }

    public ITraceService Trace => _world.Trace;
    public IEntityService Entities => _entities;
    public ICvarService Cvars => _world.Cvars;
    public ISoundService Sound => this;
    public IModelService Models => _world.Models;
    public IGameClock Clock => this;
    public ISurfaceService Surfaces => _world.Surfaces;

    /// <summary>Take everything the last command spawned out of the world again.</summary>
    public void RemoveSpawned()
    {
        List<Entity> spawned = _entities.Spawned;
        for (int i = 0; i < spawned.Count; i++)
            if (!spawned[i].IsFreed)
                _world.Entities.Remove(spawned[i]);
        spawned.Clear();
    }

    private ISoundService? Audible => PredictionContext.Current is { Silent: false } ? SoundOutput : null;

    void ISoundService.Play(Entity e, SoundChannel channel, string sample, float volume, float attenuation, bool loop, float pitch)
        => Audible?.Play(e, channel, sample, volume, attenuation, loop, pitch);

    void ISoundService.PlayAt(Vector3 point, SoundChannel channel, string sample, float volume, float attenuation)
        => Audible?.PlayAt(point, channel, sample, volume, attenuation);

    void ISoundService.PlayFor(Entity recipient, SoundChannel channel, string sample, float volume, float attenuation)
        => Audible?.PlayFor(recipient, channel, sample, volume, attenuation);

    void ISoundService.Stop(Entity e, SoundChannel channel) => Audible?.Stop(e, channel);

    /// <summary>
    /// The entity table as the weapon code sees it. While old commands are run again it leaves out the
    /// projectiles in flight: those have had what these commands did to them.
    /// </summary>
    private sealed class SpawnRecorder(IEntityService table) : IEntityService
    {
        public readonly List<Entity> Spawned = new();
        public readonly HashSet<Entity> Kept = new(ReferenceEqualityComparer.Instance);
        public Entity? Self;

        private bool Hides => Kept.Count != 0 && PredictionContext.Current is { Silent: true };

        private Predicate<Entity>? _isKept;

        private void Hide(List<Entity> found)
        {
            if (Hides)
                found.RemoveAll(_isKept ??= Kept.Contains);
        }

        public Entity Spawn()
        {
            Entity e = table.Spawn();
            Spawned.Add(e);
            return e;
        }

        public void Remove(Entity e) => table.Remove(e);
        public void SetOrigin(Entity e, Vector3 origin) => table.SetOrigin(e, origin);
        public void SetSize(Entity e, Vector3 mins, Vector3 maxs) => table.SetSize(e, mins, maxs);
        public void SetModel(Entity e, string model) => table.SetModel(e, model);

        public IEnumerable<Entity> FindByClass(string className)
        {
            if (!Hides)
                return table.FindByClass(className);
            var found = new List<Entity>();
            FindByClass(className, found);
            return found;
        }

        public void FindByClass(string className, List<Entity> results)
        {
            table.FindByClass(className, results);
            Hide(results);
        }

        public IEnumerable<Entity> FindInRadius(Vector3 origin, float radius)
        {
            var found = new List<Entity>();
            FindInRadius(origin, radius, found);
            return found;
        }

        public void FindInRadius(Vector3 origin, float radius, List<Entity> results)
        {
            table.FindInRadius(origin, radius, results);
            Hide(results);
            if (Self is { } self && Vector3.DistanceSquared(origin,
                    Vector3.Clamp(origin, self.Origin + self.Mins, self.Origin + self.Maxs)) <= radius * radius)
                results.Add(self);
        }

        public void FindInBox(Vector3 mins, Vector3 maxs, List<Entity> results)
        {
            table.FindInBox(mins, maxs, results);
            Hide(results);
        }

        // The table itself: only movement code walks it, and that has no part in running commands again.
        public IReadOnlyList<Entity>? All => table.All;
    }
}
