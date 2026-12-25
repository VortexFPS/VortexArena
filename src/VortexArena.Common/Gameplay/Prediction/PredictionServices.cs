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

    void ISoundService.Stop(Entity e, SoundChannel channel) => Audible?.Stop(e, channel);

    private sealed class SpawnRecorder(IEntityService table) : IEntityService
    {
        public readonly List<Entity> Spawned = new();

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
        public IEnumerable<Entity> FindByClass(string className) => table.FindByClass(className);
        public void FindByClass(string className, List<Entity> results) => table.FindByClass(className, results);
        public IEnumerable<Entity> FindInRadius(Vector3 origin, float radius) => table.FindInRadius(origin, radius);
        public void FindInRadius(Vector3 origin, float radius, List<Entity> results) => table.FindInRadius(origin, radius, results);
        public void FindInBox(Vector3 mins, Vector3 maxs, List<Entity> results) => table.FindInBox(mins, maxs, results);
        public IReadOnlyList<Entity>? All => table.All;
    }
}
