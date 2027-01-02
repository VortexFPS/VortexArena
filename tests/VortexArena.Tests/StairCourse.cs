using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Simulation;

namespace VortexArena.Tests;

/// <summary>
/// A floor made of blocks and wedges, and a player who runs over it with the real movement code: one command per
/// drawn frame, as the client predicts. Everything lies along +x; the blocks are endless to the sides.
/// </summary>
internal sealed class StairCourse
{
    public readonly record struct Frame(float Time, Vector3 Origin, Vector3 Velocity, bool OnGround, Vector3 Normal = default);

    /// <summary>What the player does during one frame: the wanted velocity in world axes, and jumping.</summary>
    public readonly record struct Keys(float X, float Y = 0f, bool Jump = false, bool Crouch = false);

    private readonly List<(int, float[])> _brushes = new();

    /// <summary>A block from x0 to x1 whose top is at z.</summary>
    public StairCourse Block(float x0, float x1, float z, float bottom = -512f)
    {
        _brushes.Add((AnalyticWorld.ContSolid, new float[]
            { 1, 0, 0, x1, -1, 0, 0, -x0, 0, 1, 0, 4096, 0, -1, 0, 4096, 0, 0, 1, z, 0, 0, -1, -bottom }));
        return this;
    }

    /// <summary>A ramp from (x0, z0) to (x1, z1).</summary>
    public StairCourse Ramp(float x0, float z0, float x1, float z1)
    {
        Vector3 n = Vector3.Normalize(new(-(z1 - z0), 0, x1 - x0));
        _brushes.Add((AnalyticWorld.ContSolid, new float[]
            { n.X, 0, n.Z, n.X * x0 + n.Z * z0, 1, 0, 0, x1, -1, 0, 0, -x0, 0, 1, 0, 4096, 0, -1, 0, 4096, 0, 0, -1, 512,
              0, 0, 1, MathF.Max(z0, z1) })); // the bevel the map compiler adds for a hull
        return this;
    }

    /// <summary>Floor, a flight of equal steps that begins at x = 0 (negative rise: down), and floor again.</summary>
    public static StairCourse Flight(float rise, float tread, int steps, float baseZ = 0f)
    {
        var c = new StairCourse().Block(-2048f, 0f, baseZ);
        for (int i = 1; i <= steps; i++)
            c.Block((i - 1) * tread, i == steps ? 4096f : i * tread, baseZ + rise * i);
        return c;
    }

    public AnalyticWorld World => AnalyticWorld.FromPlanes(_brushes);

    /// <summary>Runs the course. <paramref name="keys"/> is asked before every frame.</summary>
    public List<Frame> Run(float startX, float floorZ, float fps, float seconds, Func<Frame, Keys> keys,
        float startSpeed = 0f, Func<int, float>? frameTime = null, ICvarService? cvars = null)
    {
        IEngineServices? saved = Api.Services;
        try
        {
            MutatorHooks.PlayerJump.Clear();
            MutatorHooks.PlayerCanCrouch.Clear();
            MutatorHooks.PlayerPhysics.Clear();
            MovementParameters.PredictionOverride = null;
            MovementParameters.PresetProvider = null;
            var clock = new MutableClock();
            Api.Services = new MovementTestServices(World, clock, cvars);
            var physics = new PlayerPhysics();
            var player = new Entity
            {
                Origin = new(startX, 0f, floorZ + 24.03125f),
                Velocity = new(startSpeed, 0f, 0f),
                Mins = new(-16f, -16f, -24f),
                Maxs = new(16f, 16f, 45f),
                Gravity = 1f,
                Flags = EntFlags.JumpReleased | EntFlags.OnGround,
            };
            var frames = new List<Frame> { new(0f, player.Origin, player.Velocity, true) };
            for (int i = 0; clock.Time < seconds; i++)
            {
                float dt = frameTime?.Invoke(i) ?? 1f / fps;
                Keys k = keys(frames[^1]);
                clock.Time += dt;
                physics.Move(player, new MovementInput
                {
                    MoveValues = new(k.X, -k.Y, 0f),
                    FrameTime = dt,
                    ButtonJump = k.Jump,
                    ButtonCrouch = k.Crouch,
                });
                frames.Add(new(clock.Time, player.Origin, player.Velocity, player.OnGround, player.GroundNormal));
            }
            return frames;
        }
        finally
        {
            Api.Services = saved!;
        }
    }
}
