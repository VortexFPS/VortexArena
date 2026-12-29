using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Formats.Bsp;

namespace VortexArena.Engine.MapCameras;

/// <summary>Something on a map worth looking at.</summary>
/// <param name="Position">A point a little above it, where a sight line should end.</param>
/// <param name="Floor">True when players stand there, so the search for the playable floor may start from it.</param>
public readonly record struct MapInterest(Vector3 Position, float Weight, string Tag, string Label, bool Floor);

/// <summary>
/// A map as the camera solver sees it: what is solid, and what its entity list says is where. Makes its own trace
/// service, so it can work on another thread while the match runs in the same <see cref="CollisionWorld"/>.
/// </summary>
public sealed class MapSpace
{
    private readonly TraceService _world;
    private readonly TraceService? _doors;
    private readonly List<(Vector3 Mins, Vector3 Maxs)> _deadly = new();
    private readonly List<MapInterest> _interests = new();
    private readonly List<(Vector3 Origin, Vector3 Angles)> _intermissions = new();

    // What a player's body is stopped by, clip brushes included; a camera sees through those.
    private readonly Entity _body = new() { DpHitContentsMask = SuperContents.Solid | SuperContents.PlayerClip };

    public MapSpace(string map, IReadOnlyList<IReadOnlyDictionary<string, string>> entities, CollisionWorld world,
        IReadOnlyList<BspCollisionBuilder.Submodel>? submodels, Vector3 mins, Vector3 maxs)
    {
        Map = map;
        Mins = mins;
        Maxs = maxs;
        _world = new TraceService(world);

        var models = new Dictionary<string, BspCollisionBuilder.Submodel>(StringComparer.Ordinal);
        if (submodels is not null)
            foreach (BspCollisionBuilder.Submodel m in submodels) models[m.Name] = m;
        var targets = new Dictionary<string, Vector3>(StringComparer.Ordinal);
        foreach (IReadOnlyDictionary<string, string> e in entities)
            if (e.TryGetValue("targetname", out string? name) && Vector(e, "origin") is { } at) targets[name] = at;

        CollisionWorld? doors = null;
        foreach (IReadOnlyDictionary<string, string> e in entities)
        {
            if (!e.TryGetValue("classname", out string? type)) continue;
            Vector3? origin = Vector(e, "origin");
            BspCollisionBuilder.Submodel? model = e.TryGetValue("model", out string? mdl) && models.TryGetValue(mdl, out var found) ? found : null;
            Vector3 middle = model is { } b ? (b.Mins + b.Maxs) * 0.5f + (origin ?? Vector3.Zero) : origin ?? Vector3.Zero;

            if (type == "trigger_hurt" && model is { } hurt)
                _deadly.Add((hurt.Mins + (origin ?? Vector3.Zero), hurt.Maxs + (origin ?? Vector3.Zero)));
            // Doors, lifts and walls that are entities are not in the static world. One turned about its own pivot
            // would need its matrix; those are rare and are left out.
            else if (type.StartsWith("func_", StringComparison.Ordinal) && type is not ("func_clientillusionary" or "func_illusionary" or "func_ladder" or "func_water" or "func_pointparticles" or "func_sparks" or "func_rain" or "func_snow")
                && model is { Brushes.Length: > 0 } solid && (origin ?? Vector3.Zero) == Vector3.Zero)
                (doors ??= new CollisionWorld()).AddBrushes(solid.Brushes);

            if (type == "info_player_intermission" && origin is { } eye)
            {
                Vector3 look = Vector(e, "mangle") ?? Vector(e, "angles") ?? new Vector3(0f, Number(e, "angle"), 0f);
                if (e.TryGetValue("target", out string? t) && targets.TryGetValue(t, out Vector3 aim))
                    look = AnglesTo(aim - eye);
                _intermissions.Add((eye, look));
            }
            if (type is "trigger_push" or "trigger_push_velocity" && e.TryGetValue("target", out string? land)
                && targets.TryGetValue(land, out Vector3 apex))
                _landings.Add(apex);
            if ((origin is not null || model is not null) && Classify(type) is { } k)
                _interests.Add(new MapInterest(middle + new Vector3(0f, 0f, 24f), k.Weight, k.Tag, k.Label, k.Floor));
        }
        if (doors is not null)
        {
            doors.BuildBroadphase();
            _doors = new TraceService(doors);
        }
    }

    private readonly List<Vector3> _landings = new();

    /// <summary>The view angles that look along a direction, pitch within -90 to 90.</summary>
    public static Vector3 AnglesTo(Vector3 way)
    {
        Vector3 a = VortexArena.Common.Math.QMath.FixedVecToAngles(way);
        return new Vector3(MathF.IEEERemainder(a.X, 360f), MathF.IEEERemainder(a.Y, 360f), 0f);
    }

    public string Map { get; }
    public Vector3 Mins { get; }
    public Vector3 Maxs { get; }
    public IReadOnlyList<MapInterest> Interests => _interests;

    /// <summary>The map maker's own views for the end of a match.</summary>
    public IReadOnlyList<(Vector3 Origin, Vector3 Angles)> Intermissions => _intermissions;

    /// <summary>The tops of the jump pads' flights.</summary>
    public IReadOnlyList<Vector3> Landings => _landings;

    /// <summary>Read a compiled map.</summary>
    public static MapSpace FromBsp(string map, BspData bsp)
    {
        BspCollisionBuilder.Result built = BspCollisionBuilder.Build(bsp);
        Vector3 mins = bsp.Models.Length > 0 ? bsp.Models[0].Mins : built.World.WorldMins;
        Vector3 maxs = bsp.Models.Length > 0 ? bsp.Models[0].Maxs : built.World.WorldMaxs;
        return new MapSpace(map, bsp.Entities, built.World, built.Submodels, mins, maxs);
    }

    private static (float Weight, string Tag, string Label, bool Floor)? Classify(string type) => type switch
    {
        "item_armor_mega" => (3f, "mega", "Mega armor", true),
        "item_health_mega" => (3f, "mega", "Mega health", true),
        "item_strength" or "item_invincible" or "item_shield" or "item_speed" or "item_invisibility"
            or "item_powerup" => (2.5f, "powerup", "Powerup", true),
        "item_flag_team1" => (3f, "flag", "Red flag", true),
        "item_flag_team2" => (3f, "flag", "Blue flag", true),
        "item_flag_team3" => (3f, "flag", "Yellow flag", true),
        "item_flag_team4" => (3f, "flag", "Pink flag", true),
        "item_flag_neutral" => (3f, "flag", "Neutral flag", true),
        "onslaught_generator" => (3f, "generator", "Generator", true),
        "onslaught_controlpoint" or "dom_controlpoint" or "invasion_spawnpoint" => (2f, "control-point", "Control point", true),
        "nexball_basketball" or "nexball_football" => (2.5f, "ball", "Ball", true),
        "item_armor_big" or "item_health_big" => (1.4f, "item", "Big item", true),
        "trigger_race_checkpoint" or "target_checkpoint" or "target_startTimer" or "target_stopTimer" => (1f, "checkpoint", "Checkpoint", false),
        "trigger_push" or "trigger_push_velocity" => (1.1f, "jumppad", "Jump pad", false),
        "trigger_teleport" => (0.8f, "teleporter", "Teleporter", false),
        _ when type.StartsWith("nexball_", StringComparison.Ordinal) && type.EndsWith("goal", StringComparison.Ordinal) => (2f, "goal", "Goal", false),
        _ when type.StartsWith("weapon_", StringComparison.Ordinal) => (0.7f, "weapon", "Weapon", true),
        _ when type.StartsWith("info_player_", StringComparison.Ordinal) && type != "info_player_intermission" => (0.5f, "spawn", "Spawn", true),
        _ when type.StartsWith("item_", StringComparison.Ordinal) => (0.25f, "item", "Items", true),
        _ => null,
    };

    /// <summary>What a sight line meets first.</summary>
    /// <param name="Sky">It ended in the sky.</param>
    /// <param name="Bare">It ended at a face that is never drawn, or nowhere: the inside of the world's shell.</param>
    public readonly record struct Sight(float Fraction, Vector3 End, Vector3 Normal, bool StartSolid, bool Sky, bool Bare)
    {
        public bool Clear => !StartSolid && Fraction >= 1f;
    }

    public Sight Look(Vector3 from, Vector3 to)
    {
        // A trace first collects all there is along its line, and most lines end near their start. So a long one goes
        // in growing pieces.
        float length = Vector3.Distance(from, to), done = 0f, piece = 256f;
        Vector3 start = from;
        while (true)
        {
            bool last = !(done + piece < length);
            Vector3 end = last ? to : from + (to - from) * ((done + piece) / length);
            TraceResult hit = Nearest(start, Vector3.Zero, Vector3.Zero, end, null);
            if (last || hit.StartSolid || hit.Fraction < 1f)
            {
                bool sky = hit.Fraction < 1f && ((hit.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) != 0 || (hit.DpHitContents & SuperContents.Sky) != 0);
                bool bare = hit.Fraction >= 1f || !sky && (hit.DpHitQ3SurfaceFlags & Q3SurfaceFlags.NoDraw) != 0;
                float fraction = last && hit.Fraction >= 1f || length <= 0f ? hit.Fraction : Vector3.Distance(from, hit.EndPos) / length;
                return new Sight(MathF.Min(fraction, hit.Fraction < 1f ? 0.999999f : 1f), hit.EndPos, hit.PlaneNormal, hit.StartSolid, sky, bare);
            }
            start = end;
            done += piece;
            piece *= 3f;
        }
    }

    public bool Sees(Vector3 from, Vector3 to) => Look(from, to).Clear;

    /// <summary>Move a player-sized box; clip brushes stop it.</summary>
    internal TraceResult Move(Vector3 from, Vector3 mins, Vector3 maxs, Vector3 to) => Nearest(from, mins, maxs, to, _body);

    private TraceResult Nearest(Vector3 from, Vector3 mins, Vector3 maxs, Vector3 to, Entity? who)
    {
        TraceResult hit = _world.Trace(from, mins, maxs, to, MoveFilter.WorldOnly, who);
        if (_doors is null) return hit;
        TraceResult door = _doors.Trace(from, mins, maxs, to, MoveFilter.WorldOnly, who);
        return door.StartSolid && !hit.StartSolid || door.Fraction < hit.Fraction ? door : hit;
    }

    /// <summary>True when a camera can be at <paramref name="p"/> with nothing nearer than <paramref name="room"/>:
    /// not in a wall, not in water.</summary>
    public bool Open(Vector3 p, float room)
    {
        var half = new Vector3(room);
        return !Nearest(p, -half, half, p, null).StartSolid
            && (_world.PointContents(p) & (SuperContents.Solid | SuperContents.LiquidsMask | SuperContents.Sky)) == 0;
    }

    public bool Deadly(Vector3 p)
    {
        foreach ((Vector3 mins, Vector3 maxs) in _deadly)
            if (p.X >= mins.X && p.Y >= mins.Y && p.Z >= mins.Z && p.X <= maxs.X && p.Y <= maxs.Y && p.Z <= maxs.Z) return true;
        return (_world.PointContents(p) & (SuperContents.Lava | SuperContents.Slime)) != 0;
    }

    private static float Number(IReadOnlyDictionary<string, string> e, string key) =>
        e.TryGetValue(key, out string? s) && float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float f) ? f : 0f;

    private static Vector3? Vector(IReadOnlyDictionary<string, string> e, string key) =>
        e.TryGetValue(key, out string? s) && VecParse.TryParseFloats(s, min: 3, out float[] p) ? new Vector3(p[0], p[1], p[2]) : null;
}
