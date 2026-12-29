using System.Numerics;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Framework;
using VortexArena.Common.Services;
using VortexArena.Engine.Simulation;
using VortexArena.Server.Bot.Neural;

namespace VortexArena.Server;

public sealed partial class ServerServices
{
    internal Func<NavField?>? MonsterField { get; init; }

    public Vector3? WalkTarget(Entity monster, Vector3 goal, float? stepHeight = null)
    {
        using var scope = Prof.Sample("monster.nav");
        if ((monster.Flags & (EntFlags.Fly | EntFlags.Swim)) != 0
            || Vector3.DistanceSquared(monster.Origin, goal) < NavField.CellSize * NavField.CellSize
            || MonsterField?.Invoke() is not { } field)
            return null;

        float step = stepHeight ?? MoveTypePhysics.StepHeight;
        var route = NavDistanceField.RequestWalk(field, goal, step);
        // The bot graph takes player origins. Use the monster's feet even for
        // a large boss or a small monster with a very different hull offset.
        float offset = monster.Mins.Z + NavDistanceField.OriginAboveFloor;
        var start = monster.Origin + Vector3.UnitZ * offset;
        if (route == null || !route.TryGetPlannedEdge(start, out int from, out int next, out var target)
            || !route.TryGetSpanPosition(from, out var centre, out _))
            return null;

        // Look ahead on straight runs only. Cutting across a bend can put the
        // monster on the wrong side of a wall or take it off a narrow walkway.
        var first = target;
        var delta = target - centre;
        for (int i = 0; i < 2; i++)
        {
            next = route.NextSpanOf(next);
            if (!route.TryGetSpanPosition(next, out var point, out _) || point - target != delta) break;
            target = point;
        }

        target.Z -= offset;
        // Bot edges were validated with the player hull. Check the actual body
        // against live geometry, including monster clips and moving doors.
        var end = target;
        end.Z = monster.Origin.Z;
        if (Clear(monster, monster.Origin, end)) return target;
        // A monster wider than the player may catch a corner or the steep side
        // of a ramp. Try the near cell and offsets within it before stepping up.
        first.Z -= offset;
        end = first;
        end.Z = monster.Origin.Z;
        if (first != target && Clear(monster, monster.Origin, end)) return first;
        var side = Vector3.Normalize(new Vector3(-delta.Y, delta.X, 0)) * 12;
        if (Supported(monster, end + side)) return first + side;
        if (Supported(monster, end - side)) return first - side;
        var raised = monster.Origin + Vector3.UnitZ * step;
        end.Z = raised.Z;
        if (!Clear(monster, monster.Origin, raised) || !Clear(monster, raised, end)) return null;
        var floor = Trace.Trace(end, monster.Mins, monster.Maxs, end - Vector3.UnitZ * (step * 2 + 1),
            MoveFilter.NoMonsters, monster);
        return floor.Fraction < 1 && floor.PlaneNormal.Z >= NavField.MinWalkableSlope ? first : null;
    }

    private bool Supported(Entity monster, Vector3 end)
    {
        if (!Clear(monster, monster.Origin, end)) return false;
        var floor = Trace.Trace(end, monster.Mins, monster.Maxs, end - Vector3.UnitZ * 4,
            MoveFilter.NoMonsters, monster);
        return floor.Fraction < 1 && floor.PlaneNormal.Z >= NavField.MinWalkableSlope;
    }

    private bool Clear(Entity monster, Vector3 start, Vector3 end)
    {
        var tr = Trace.Trace(start, monster.Mins, monster.Maxs, end, MoveFilter.NoMonsters, monster);
        return !tr.StartSolid && !tr.AllSolid && tr.Fraction == 1;
    }
}
