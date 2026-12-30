using System;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;

namespace VortexArena.Engine.Simulation;

/// <summary>
/// The server's projectile physics for a client's own projectiles: the same movement code as
/// <see cref="SimulationLoop"/>, for one entity at a time and with a clock per projectile.
/// </summary>
public sealed class ProjectileStepper : IProjectileStepper
{
    private readonly PhysicsContext _physics;
    private readonly PredictionServices _clock;
    private readonly Func<Entity, bool> _think, _noThink;
    private Vector3 _push;

    /// <param name="world">The world the projectiles fly in (<see cref="EngineServices.ForPrediction"/>).</param>
    /// <param name="clock">The services the weapon code sees, whose clock is set for each step.</param>
    public ProjectileStepper(EngineServices world, PredictionServices clock)
    {
        _clock = clock;
        EntityService entities = world.EntityTable;
        _physics = new PhysicsContext(world.TraceImpl, entities.LinkEdict)
        {
            Entities = () => entities.All,
            EntitiesInBox = entities.EntitiesInBox,
            SetOriginEpoch = () => entities.SetOriginEpoch,
        };
        _think = Think;
        _noThink = projectile =>
        {
            projectile.Velocity += _push;
            return true;
        };
    }

    /// <summary>World gravity, which the server sends with the movement settings.</summary>
    public float Gravity { get => _physics.Gravity; set => _physics.Gravity = value; }

    /// <summary>The map's portals, or null on a map without any.</summary>
    public WarpzoneManager? Warpzones { get => _physics.Warpzones; set => _physics.Warpzones = value; }

    public Vector3 Step(Entity projectile, float time, float length)
    {
        Begin(time, length);
        _push = Vector3.Zero;
        if (MeetsShooter(projectile, length, out TraceResult contact))
        {
            _clock.Entities.SetOrigin(projectile, contact.EndPos);
            _physics.Impact(projectile, contact, _clock.Self);
            if (projectile.IsFreed)
                return _push;
        }
        MoveTypePhysics.RunEntity(_physics, projectile, _think);
        return _push;
    }

    /// <summary>
    /// Whether a projectile that no longer belongs to its shooter, as after bouncing off a wall, runs into them.
    /// Their body is in no table the physics could find it in (<see cref="PredictionServices.Self"/>).
    /// </summary>
    private bool MeetsShooter(Entity projectile, float length, out TraceResult contact)
    {
        contact = default;
        if (_clock.Self is not { DeadState: DeadFlag.No } self || ReferenceEquals(projectile.Owner, self))
            return false;
        Vector3 start = projectile.Origin, move = projectile.Velocity * length;
        Vector3 mins = self.Origin + self.Mins - projectile.Maxs, maxs = self.Origin + self.Maxs - projectile.Mins;
        float enter = 0f, leave = 1f;
        Vector3 normal = Vector3.Zero;
        for (int axis = 0; axis < 3; axis++)
        {
            if (move[axis] == 0f)
            {
                if (start[axis] < mins[axis] || start[axis] > maxs[axis])
                    return false;
                continue;
            }
            float near = ((move[axis] > 0f ? mins : maxs)[axis] - start[axis]) / move[axis];
            float far = ((move[axis] > 0f ? maxs : mins)[axis] - start[axis]) / move[axis];
            if (near > enter)
            {
                enter = near;
                normal = Vector3.Zero;
                normal[axis] = -MathF.Sign(move[axis]);
            }
            leave = MathF.Min(leave, far);
        }
        if (enter > leave)
            return false;
        TraceResult world = _physics.Trace.Trace(start, projectile.Mins, projectile.Maxs, start + move,
            projectile.MoveType == MoveType.FlyMissile ? MoveFilter.Missile : MoveFilter.Normal, projectile);
        if (world.Fraction < enter)
            return false;
        contact = new TraceResult
        {
            Fraction = enter, StartSolid = normal == Vector3.Zero, EndPos = start + move * enter, PlaneNormal = normal,
            Ent = self, DpHitContents = SuperContents.Body,
        };
        return true;
    }

    public void Coast(Entity projectile, Vector3 push, float time, float length)
    {
        Begin(time, length);
        _push = push;
        var touch = projectile.Touch;
        projectile.Touch = null;
        MoveTypePhysics.RunEntity(_physics, projectile, _noThink);
        projectile.Touch = touch;
    }

    public Entity? Ahead(Entity projectile, float length)
    {
        if (projectile.Velocity == Vector3.Zero)
            return null;
        return _physics.Trace.Trace(projectile.Origin, projectile.Mins, projectile.Maxs,
            projectile.Origin + projectile.Velocity * length,
            projectile.MoveType == MoveType.FlyMissile ? MoveFilter.Missile : MoveFilter.Normal, projectile).Ent;
    }

    private void Begin(float time, float length)
    {
        _physics.Time = time;
        _physics.FrameTime = length;
        _clock.Time = time;
        _clock.FrameTime = length;
    }

    /// <summary><see cref="SimulationLoop.RunThink"/> on this projectile's clock.</summary>
    private bool Think(Entity projectile)
    {
        float start = _physics.Time, end = start + _physics.FrameTime;
        if (projectile.NextThink <= 0f || projectile.NextThink > end)
            return true;
        Vector3 before = projectile.Velocity;
        for (int i = 0; i < 128 && !projectile.IsFreed; i++)
        {
            float now = MathF.Max(start, projectile.NextThink);
            _clock.Time = now;
            projectile.NextThink = 0f;
            using (WeaponShot.Enter(projectile))
                projectile.Think?.Invoke(projectile);
            _clock.Time = start;
            if (projectile.NextThink <= now || projectile.NextThink > end)
                break;
        }
        _push = projectile.Velocity - before;
        return !projectile.IsFreed;
    }
}
