using System.Collections.Generic;
using VortexArena.Common.Framework;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Client;

/// <summary>
/// The floor under the players' boots, for <see cref="VortexArena.Engine.Simulation.PlayerGait"/>. Lifts and
/// trains are reported apart: this client only learns their place once per snapshot, so a boot that followed
/// them would shake. A player on one is said to ride it, and the boots then keep to the player instead.
/// </summary>
internal sealed class PlayerGround
{
    private const float StillAfter = 0.5f; // seconds without moving until a brush counts as plain floor again

    private readonly Dictionary<Entity, (NVec3 Origin, NVec3 Angles, float Moved)> _brushes = new();
    private readonly List<Entity> _gone = new();
    private float _time;

    public PlayerGround() => Probe = Trace;

    /// <summary>One delegate for all players, so that posing them allocates nothing.</summary>
    public VortexArena.Engine.Simulation.GroundProbe Probe { get; }

    public void NextFrame(float dt)
    {
        _time += dt;
        if (_brushes.Count == 0) return;
        _gone.Clear();
        foreach (var (brush, _) in _brushes)
            if (brush.IsFreed) _gone.Add(brush);
        foreach (Entity brush in _gone) _brushes.Remove(brush);
    }

    public bool Rides(Entity player)
    {
        if (!player.OnGround) return false;
        NVec3 from = player.Origin, to = from - new NVec3(0, 0, 30);
        // Only a lift, train or door can answer yes, so with none about there is nothing to trace.
        if (Api.Trace is BoundedGateTracer bounded && !bounded.BrushModelNear(to, from)) return false;
        TraceResult hit = Api.Trace.Trace(from, NVec3.Zero, NVec3.Zero, to, MoveFilter.NoMonsters, player);
        return hit.Fraction < 1f && Moving(hit.Ent);
    }

    /// <summary>The level top of the lift, train or door that a corpse lies on, for its ragdoll. Those only know the map itself.</summary>
    public static VortexArena.Engine.Simulation.RagdollPlatform? Under(Entity corpse)
    {
        if (Api.Services is null) return null;
        var half = new NVec3(16f, 16f, 0f);
        NVec3 to = corpse.Origin - new NVec3(0, 0, 30);
        if (Api.Trace is BoundedGateTracer bounded && !bounded.BrushModelNear(to - half, corpse.Origin + half)) return null;
        TraceResult hit = Api.Trace.Trace(corpse.Origin, -half, half, to, MoveFilter.NoMonsters, corpse);
        if (hit.StartSolid || hit.Fraction >= 1f || hit.PlaneNormal.Z < 0.99f || hit.Ent is not { Solid: Solid.Bsp } brush) return null;
        NVec3 low = brush.Origin + brush.Mins, high = brush.Origin + brush.Maxs;
        if (brush.Angles != NVec3.Zero || low.X >= high.X || low.Y >= high.Y) return null;
        return new(hit.EndPos.Z, new(low.X, low.Y), new(high.X, high.Y));
    }

    // Stops at what stops a player. A trace takes that from the entity it is for.
    private static readonly Entity Hull = new() { DpHitContentsMask = SuperContents.Solid | SuperContents.Body | SuperContents.PlayerClip };

    /// <summary>For the smoothing of stairs: a player's hull through the map and its brush models.</summary>
    public static TraceResult SweepHull(NVec3 from, NVec3 mins, NVec3 maxs, NVec3 to)
        => Api.Services is null ? TraceResult.Miss(to) : Sweep(from, mins, maxs, to, Hull);

    private static TraceResult Sweep(NVec3 from, NVec3 mins, NVec3 maxs, NVec3 to, Entity? ignore)
        => Api.Trace is BoundedGateTracer bounded
            ? bounded.TraceNoMonsters(from, mins, maxs, to, ignore)
            : Api.Trace.Trace(from, mins, maxs, to, MoveFilter.NoMonsters, ignore);

    private bool Trace(NVec3 from, NVec3 to, out NVec3 point, out NVec3 normal)
    {
        TraceResult hit = Sweep(from, NVec3.Zero, NVec3.Zero, to, null);
        point = hit.EndPos;
        normal = hit.PlaneNormal;
        return !hit.StartSolid && hit.Fraction < 1f && !Moving(hit.Ent);
    }

    private bool Moving(Entity? brush)
    {
        if (brush is not { Solid: Solid.Bsp }) return false;
        if (!_brushes.TryGetValue(brush, out var last))
            last = (brush.Origin, brush.Angles, float.NegativeInfinity);
        else if (last.Origin != brush.Origin || last.Angles != brush.Angles)
            last = (brush.Origin, brush.Angles, _time);
        _brushes[brush] = last;
        return _time - last.Moved < StillAfter;
    }
}
