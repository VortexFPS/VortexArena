using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Engine.Collision;

namespace VortexArena.Server.Bot.Neural;

/// <summary>
/// Builds procedural obstacle courses as <see cref="CollisionWorld"/>s, one per training episode batch.
///
/// <para><b>Why generated geometry and not the 32 shipped maps.</b> Risk R-N1 in
/// <c>planning/neural-bots-2026-08-07.md</c> is that the policy memorises maps: fast on stormkeep, lost on
/// anything it has not seen. A network trained only on maps we own has no pressure to generalise, and a
/// training curve cannot tell you it failed. Stages 1 through 5 therefore run on geometry that is different
/// every episode, and the shipped maps are held back for stage 6 and the eval split.</para>
///
/// <para>Each stage adds exactly one skill, and the stages are ordered because each one's reward is only
/// learnable once the previous is in place: you cannot learn gap-jump timing before you can run.</para>
/// </summary>
public static class CourseGenerator
{
    /// <summary>Curriculum stages, in the order they are trainable.</summary>
    public enum Stage
    {
        /// <summary>Flat ground, target somewhere on it. Learns to run and turn.</summary>
        Flat = 1,
        /// <summary>Flat, but long, with a speed reward. Learns bunnyhop and strafe-jump chaining.</summary>
        Corridor = 2,
        /// <summary>Gaps, ledges, ramps, steps. Learns jump timing and landing.</summary>
        Terrain = 3,
        /// <summary>Jump pads, teleporters, hurt volumes. Learns to route through map furniture.</summary>
        Furniture = 4,
        /// <summary>Gaps too wide to jump and ledges too high to climb. Forces weapon jumps.</summary>
        WeaponGaps = 5,

        /// <summary>
        /// The game's real maps, minus a held-out eval split. Not generated: see
        /// <see cref="MapCourseSource"/>, which owns this stage entirely.
        ///
        /// <para>Generated geometry teaches locomotion and stops there. Measured after stages 1 to 5: 97%
        /// arrivals on the corridor stage and 71% on terrain, against 22% and 3.5% for a scripted
        /// straight-line runner — and 3 routes of 8 on stormkeep, where the classic waypoint steer finishes
        /// 7. Stairwells, tight doorways, railings and multi-level loops are not in the generator, and this
        /// is where the policy meets them.</para>
        /// </summary>
        RealMaps = 6,

        /// <summary>
        /// Guaranteed jump-pad, teleporter and warpzone routes. Unlike the real-map furniture stage, every
        /// episode requires the sampled transit to reach an otherwise disconnected landing platform.
        /// </summary>
        Transits = 7,

        /// <summary>
        /// Fast, non-weapon movement challenges: rising gap jumps, corner transfers and narrow landings.
        /// These isolate the timing and air-control primitives used by authored map trick jumps.
        /// </summary>
        TrickJumps = 8,

        /// <summary>
        /// Wave 7 S9: Real-map combat traversal with controlled enemy targets (stationary, crossing,
        /// chase/retreat, occluded, return-fire, weapon-handoff) and real expert BotAim + weapon firing.
        /// </summary>
        CombatTraversal = 9,

        /// <summary>
        /// Wave 7 S10: Real two-flag CTF maps running genuine <c>"ctf"</c> gametype, real flag pickups,
        /// persistent return-leg transitions, and real team captures.
        /// </summary>
        RealCtf = 10,

        /// <summary>
        /// Wave 7 S11: Real-map ordered multi-waypoint circuits with composite cross-leg corridor lookahead,
        /// atomic next-leg distance field swaps, and recurrent-preserving <c>SnapGoal</c> transitions.
        /// </summary>
        WaypointCircuits = 11,

        /// <summary>
        /// Wave 7 S12: Real-map 4-phase Approach -> Brake -> Dwell -> Release arrival and station-keeping
        /// with calibrated smoothness and dwell rewards.
        /// </summary>
        ArrivalHold = 12,
        PathfindingGauntlet = 13,
        ObjectiveChoice = 14,
        /// <summary>Timed full flag round trips on reachable real maps with physics-tick camera scoring.</summary>
        FastCaptureAndCamera = 15,
        SpeedCorridor = 16,
        BlasterHighClimb = 17,
        DevastatorVoidSave = 18,
        CrylinkSpeedPull = 19,
    }

    /// <summary>An explicit seamless-portal endpoint spawned after the generated world's normal entities.</summary>
    public readonly record struct WarpzoneSpec(
        Vector3 Origin, Vector3 Angles, string TargetName, string Target, Vector3 Mins, Vector3 Maxs);

    /// <summary>A generated course: geometry, spawn and target, plus the entities the furniture stage adds.</summary>
    public sealed class Course
    {
        public CollisionWorld World = null!;
        public Vector3 Spawn;
        public Vector3 Target;
        /// <summary>Entity dictionaries the caller spawns into the world (jump pads, teleporters, hurt volumes).</summary>
        public List<(string ClassName, Vector3 Origin, Vector3 Mins, Vector3 Maxs, string Target, string TargetName)> Entities = new();
        /// <summary>Linked warpzone endpoints. Kept separate because their plane orientation is part of the route.</summary>
        public List<WarpzoneSpec> Warpzones = new();
        /// <summary>
        /// Platform centres and half-extents, in route order, for the stages that decorate a terrain course.
        ///
        /// <para>Furniture has to be placed on the geometry, not on the straight line from spawn to target.
        /// A terrain course wanders by up to half a radian per step, so that line mostly crosses empty air
        /// and occasionally lands square on the one platform the route needs.</para>
        /// </summary>
        public List<(Vector3 Centre, float HalfExtent)> Platforms = new();

        /// <summary>Straight-line distance, for the log line and for sanity-checking a stage's difficulty.</summary>
        public float SpanLength => (Target - Spawn).Length();

        /// <summary>
        /// Per-lane physically isolated spawns when constructed via <see cref="GenerateIsolated"/> (Wave 7 F1).
        /// Empty when constructed via single-lane <see cref="Generate"/>.
        /// </summary>
        public List<Vector3> LaneSpawns = new();

        /// <summary>Per-lane isolated targets paired 1:1 with <see cref="LaneSpawns"/>.</summary>
        public List<Vector3> LaneTargets = new();

        /// <summary>Exact per-lane world AABB bounds (brushes, entities, warpzones) paired 1:1 with <see cref="LaneSpawns"/>.</summary>
        public List<(Vector3 Mins, Vector3 Maxs)> LaneBounds = new();

        /// <summary>True when generated as a Wave 15 dedicated speed drill fixture (<c>bot_neural_speed_drills=1</c>).</summary>
        public bool IsSpeedDrill;

        /// <summary>Validated reference completion time (seconds) for speed-drill reward shaping (0 when unset).</summary>
        public float ValidatedReferenceTime;
    }

    private const float FloorTop = 0f;
    private const float Thickness = 64f;
    private const int WallHeight = 512;

    /// <summary>Generate one course. <paramref name="seed"/> makes it reproducible, which matters for eval.</summary>
    public static Course Generate(Stage stage, int seed)
    {
        var rng = new Random(seed);
        return stage switch
        {
            >= Stage.SpeedCorridor and <= Stage.CrylinkSpeedPull => GenerateIsolated(stage, seed, 1),
            Stage.PathfindingGauntlet or Stage.ObjectiveChoice => Gauntlet(stage, rng),
            Stage.Flat => Flat(rng),
            Stage.Corridor => Corridor(rng),
            Stage.Terrain => Terrain(rng),
            Stage.Furniture => Furniture(rng),
            Stage.WeaponGaps => WeaponGaps(rng),
            Stage.Transits => Transits(rng),
            Stage.TrickJumps => TrickJumps(rng),
            _ => Flat(rng),
        };
    }

    /// <summary>
    /// Wave 15 dedicated generated speed drill fixtures for designated S1/S2 hosts (<c>bot_neural_speed_drills=1</c>):
    /// deterministic 6,144 and 8,192 qu straight runways (clear widths 768 and 1,024 qu, mirrored headings, ordinary
    /// floor material) and gentle-bend corridors with validated turn signs.
    /// </summary>
    public static Course GenerateSpeedDrill(Stage stage, int seed)
    {
        var rng = new Random(seed);
        bool gentleBend = stage == Stage.Corridor && rng.Next(2) == 1;
        return gentleBend ? SpeedDrillGentleBendCorridor(rng) : SpeedDrillStraightRunway(rng);
    }

    private static Course SpeedDrillStraightRunway(Random rng)
    {
        var c = new Course { IsSpeedDrill = true };
        var world = new CollisionWorld();

        float length = rng.Next(2) == 0 ? 6144f : 8192f;
        float width = rng.Next(2) == 0 ? 768f : 1024f;
        float halfW = width * 0.5f;
        int rotation = rng.Next(4); // mirrored headings: +X, +Y, -X, -Y

        float x0, y0, x1, y1;
        Vector3 spawn, target;
        switch (rotation)
        {
            case 0: // +X
                x0 = 0f; x1 = length; y0 = -halfW; y1 = halfW;
                spawn = new Vector3(256f, 0f, FloorTop + 26f);
                target = new Vector3(length - 256f, 0f, FloorTop + 26f);
                break;
            case 1: // -X
                x0 = -length; x1 = 0f; y0 = -halfW; y1 = halfW;
                spawn = new Vector3(-256f, 0f, FloorTop + 26f);
                target = new Vector3(-length + 256f, 0f, FloorTop + 26f);
                break;
            case 2: // +Y
                x0 = -halfW; x1 = halfW; y0 = 0f; y1 = length;
                spawn = new Vector3(0f, 256f, FloorTop + 26f);
                target = new Vector3(0f, length - 256f, FloorTop + 26f);
                break;
            default: // -Y
                x0 = -halfW; x1 = halfW; y0 = -length; y1 = 0f;
                spawn = new Vector3(0f, -256f, FloorTop + 26f);
                target = new Vector3(0f, -length + 256f, FloorTop + 26f);
                break;
        }

        AddSlab(world, x0, y0, x1, y1, FloorTop);
        AddPerimeter(world, x0, y0, x1, y1);
        world.BuildGrid();
        c.World = world;
        c.Spawn = spawn;
        c.Target = target;
        c.ValidatedReferenceTime = (target - spawn).Length() / 480f;
        return c;
    }

    private static Course SpeedDrillGentleBendCorridor(Random rng)
    {
        var c = new Course { IsSpeedDrill = true };
        var world = new CollisionWorld();

        float totalLength = rng.Next(2) == 0 ? 6144f : 8192f;
        float width = rng.Next(2) == 0 ? 768f : 1024f;
        int turnSign = rng.Next(2) == 0 ? 1 : -1; // mirrored left/right gentle bends
        float heading = rng.Next(4) * (MathF.PI * 0.5f);

        const int segments = 3;
        float segLen = totalLength / segments;
        float bendRad = turnSign * (14f * MathF.PI / 180f); // gentle 14-degree validated bend per joint (< 25 deg cap)

        Vector3 cursor = new(0f, 0f, FloorTop);
        Vector3 initDir = new(MathF.Cos(heading), MathF.Sin(heading), 0f);
        c.Spawn = cursor + initDir * 192f + new Vector3(0f, 0f, 26f);

        float walkedLength = 0f;
        for (int i = 0; i < segments; i++)
        {
            if (i > 0)
                heading += bendRad;
            Vector3 dir = new(MathF.Cos(heading), MathF.Sin(heading), 0f);
            Vector3 end = cursor + dir * segLen;
            AddCorridorSegment(world, cursor, end, width);
            walkedLength += segLen;
            cursor = end;
        }

        Vector3 finalDir = new(MathF.Cos(heading), MathF.Sin(heading), 0f);
        c.Target = cursor - finalDir * 192f + new Vector3(0f, 0f, 26f);
        world.BuildGrid();
        c.World = world;
        c.ValidatedReferenceTime = MathF.Max(1f, walkedLength - 384f) / 460f;
        return c;
    }

    /// <summary>
    /// Wave 7 F1: Generate <paramref name="laneCount"/> physically separated lanes on a single
    /// <see cref="CollisionWorld"/> so multi-agent training on generated stages (5, 7, 8) eliminates peer
    /// spawn overlap, body collisions, and rocket-blast cross-talk. When <paramref name="laneCount"/> is 1
    /// (recommended for authoritative evaluation), returns the exact single-lane <see cref="Generate"/> course.
    /// </summary>
    public static Course GenerateIsolated(Stage stage, int seed, int laneCount)
    {
        bool advanced = stage is >= Stage.SpeedCorridor and <= Stage.CrylinkSpeedPull;
        if (!advanced && (laneCount <= 1 || stage is not (Stage.WeaponGaps or Stage.Transits or Stage.TrickJumps or Stage.PathfindingGauntlet or Stage.ObjectiveChoice)))
        {
            Course single = Generate(stage, seed);
            single.LaneSpawns.Add(single.Spawn);
            single.LaneTargets.Add(single.Target);
            single.LaneBounds.Add((single.World.WorldMins, single.World.WorldMaxs));
            return single;
        }

        var combined = new Course();
        var world = new CollisionWorld();
        laneCount = Math.Max(laneCount, 1);
        int cols = advanced ? 1 : (int)MathF.Ceiling(MathF.Sqrt(laneCount));

        // Advanced lanes are parallel, separated by more than the maximum jump edge.
        // The older centered lanes retain >= 640 qu void clearance
        // between EVERY pair of centered lanes in both X and Y across all seeds and up to 24+ lanes:
        //   WeaponGaps max centered half-extent =  920 qu -> stride 2560 qu gives >= 720 qu clearance
        //   Transits   max centered half-extent = 1360 qu -> stride 3520 qu gives >= 800 qu clearance
        //   TrickJumps max centered half-extent = 1040 qu -> stride 2880 qu gives >= 800 qu clearance
        float stride = stage switch
        {
            Stage.SpeedCorridor => Math.Abs(seed % 3) == 2 ? 3584 : 1024,
            Stage.BlasterHighClimb or Stage.DevastatorVoidSave or Stage.CrylinkSpeedPull => 768,
            Stage.WeaponGaps => 2560f,
            Stage.Transits => 3520f,
            Stage.TrickJumps => 2880f,
            _ => 2880f,
        };

        for (int lane = 0; lane < laneCount; lane++)
        {
            int gx = lane % cols;
            int gy = lane / cols;
            var offset = new Vector3(gx * stride, gy * stride, 0f);
            var laneRng = new Random(unchecked(seed * 31 + lane * 997));
            string tag = $"l{lane}_";

            int brushStart = world.Brushes.Count;
            int entStart = combined.Entities.Count;
            int wzStart = combined.Warpzones.Count;

            Vector3 spawn, target;
            switch (stage)
            {
                case >= Stage.SpeedCorridor and <= Stage.CrylinkSpeedPull:
                    BuildAdvancedLane(world, stage, offset, seed, laneRng, out spawn, out target);
                    break;
                case Stage.PathfindingGauntlet:
                case Stage.ObjectiveChoice:
                    BuildGauntletLane(world, stage, laneRng, offset, out spawn, out target);
                    break;
                case Stage.WeaponGaps:
                    BuildWeaponGapsLane(world, combined, laneRng, offset, centerLane: true, addPit: false, out spawn, out target);
                    break;
                case Stage.Transits:
                    BuildTransitsLane(world, combined, laneRng, offset, tag, centerLane: true, addPit: false, out spawn, out target);
                    break;
                default:
                    BuildTrickJumpsLane(world, combined, laneRng, offset, centerLane: true, addPit: false, out spawn, out target);
                    break;
            }

            Vector3 laneMins = new(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            Vector3 laneMaxs = new(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
            for (int b = brushStart; b < world.Brushes.Count; b++)
            {
                laneMins = Vector3.Min(laneMins, world.Brushes[b].Mins);
                laneMaxs = Vector3.Max(laneMaxs, world.Brushes[b].Maxs);
            }
            for (int e = entStart; e < combined.Entities.Count; e++)
            {
                var ent = combined.Entities[e];
                laneMins = Vector3.Min(laneMins, ent.Origin + ent.Mins);
                laneMaxs = Vector3.Max(laneMaxs, ent.Origin + ent.Maxs);
            }
            for (int w = wzStart; w < combined.Warpzones.Count; w++)
            {
                WarpzoneSpec wz = combined.Warpzones[w];
                laneMins = Vector3.Min(laneMins, wz.Origin + wz.Mins);
                laneMaxs = Vector3.Max(laneMaxs, wz.Origin + wz.Maxs);
            }

            combined.LaneSpawns.Add(spawn);
            combined.LaneTargets.Add(target);
            combined.LaneBounds.Add((laneMins, laneMaxs));
        }

        world.BuildGrid();

        // Single shared lethal pit below all lanes (never overlaps any platform, catches any fall cleanly).
        Vector3 mid = (world.WorldMins + world.WorldMaxs) * 0.5f;
        Vector3 half = (world.WorldMaxs - world.WorldMins) * 0.5f + new Vector3(512f, 512f, 0f);
        float pitZ = stage == Stage.WeaponGaps ? FloorTop - 256f : FloorTop - 320f;
        combined.Entities.Add(("trigger_hurt", new Vector3(mid.X, mid.Y, pitZ),
            new Vector3(-half.X, -half.Y, -128f), new Vector3(half.X, half.Y, 64f), "", ""));

        combined.World = world;
        combined.Spawn = combined.LaneSpawns[0];
        combined.Target = combined.LaneTargets[0];
        return combined;
    }

    private static void BuildAdvancedLane(CollisionWorld world, Stage stage, Vector3 offset, int seed,
        Random rng, out Vector3 spawn, out Vector3 target)
    {
        float y = offset.Y;
        spawn = new(0, y, 26);
        if (stage == Stage.BlasterHighClimb)
        {
            // Cycle through the full band in 20-qu increments, starting at 240.
            float height = 140 + 20 * ((Math.Abs(seed % 12) + 5) % 12);
            AddSlab(world, -224, y - 160, 128, y + 160, 0);
            AddSlab(world, 128, y - 160, 896, y + 160, height);
            target = new(672, y, height + 26);
            return;
        }
        if (stage == Stage.DevastatorVoidSave)
        {
            spawn.Z = 48;
            AddSlab(world, 72, y - 192, 896, y + 192, 0);
            target = new(640, y, 26);
            return;
        }
        int shape = stage == Stage.CrylinkSpeedPull ? 0 : Math.Abs(seed % 3);
        int length = stage == Stage.CrylinkSpeedPull ? 6144 : 4096 + 512 * rng.Next(5);
        int half = stage == Stage.CrylinkSpeedPull ? 160 : rng.Next(5, 11) * 16;
        target = new(length, y, 26);
        if (shape == 0)
        {
            AddSlab(world, -192, y - half, length + 256, y + half, 0);
            AddPerimeter(world, -192, y - half, length + 256, y + half);
            return;
        }
        // Overlapping floor tiles with solid rails along each normal. The rounded
        // right angle leaves room for an airborne turn at corridor speeds.
        void Tile(float x, float dy, float angle)
        {
            AddSlab(world, x - half, y + dy - half, x + half, y + dy + half, 0);
            for (int side = -1; side <= 1; side += 2)
            {
                float wx = x - side * (half + 24) * MathF.Sin(angle);
                float wy = y + dy + side * (half + 24) * MathF.Cos(angle);
                world.AddBrush(Brush.FromBox(new(wx - 24, wy - 24, 0), new(wx + 24, wy + 24, 512), SuperContents.Solid));
            }
        }
        if (shape == 1)
        {
            for (int x = -128; x <= length + 192; x += 32)
            {
                float phase = 2 * MathF.PI * x / length;
                Tile(x, 128 * MathF.Sin(phase), MathF.Atan(256 * MathF.PI / length * MathF.Cos(phase)));
            }
            return;
        }
        const int radius = 768;
        int first = length - 1200 - 1920;
        for (int x = first; x >= -128; x -= 32) Tile(x, 0, 0);
        for (int i = 1; i < 48; i++)
        {
            float angle = i * MathF.PI / 96;
            Tile(first + radius * MathF.Sin(angle), radius * (1 - MathF.Cos(angle)), angle);
        }
        for (int d = 0; d <= 2112; d += 32) Tile(first + radius, radius + d, MathF.PI / 2);
        target = new(first + radius, y + radius + 1920, 26);
    }

    private static Course Gauntlet(Stage stage, Random rng)
    {
        var world = new CollisionWorld();
        BuildGauntletLane(world, stage, rng, Vector3.Zero, out var spawn, out var target);
        world.BuildGrid();
        return new Course { World = world, Spawn = spawn, Target = target };
    }

    // Alternating doors force a detour. A short staircase reaches the objective.
    // Stage 14 adds a closer point on a disconnected upper deck over the start.
    private static void BuildGauntletLane(CollisionWorld world, Stage stage, Random rng, Vector3 o,
        out Vector3 spawn, out Vector3 target)
    {
        int side = rng.Next(2) == 0 ? -1 : 1;
        AddSlab(world, o.X - 960, o.Y - 384, o.X + 960, o.Y + 384, 0);
        AddPerimeter(world, o.X - 960, o.Y - 384, o.X + 960, o.Y + 384);
        for (int i = 0; i < 2; i++)
        {
            int x = -416 + 576 * i;
            int y = (i == 0 ? side : -side) * 192;
            world.AddBrush(Brush.FromBox(o + new Vector3(x, -384, 0), o + new Vector3(x + 48, y - 64, 256), SuperContents.Solid));
            world.AddBrush(Brush.FromBox(o + new Vector3(x, y + 64, 0), o + new Vector3(x + 48, 384, 256), SuperContents.Solid));
        }
        for (int i = 0; i < 4; i++)
            AddSlab(world, o.X + 384 + 64 * i, o.Y - 384, o.X + (i == 3 ? 960 : 448 + 64 * i), o.Y + 384, 16 * (i + 1));
        if (stage == Stage.ObjectiveChoice)
            AddSlab(world, o.X - 928, o.Y - 160, o.X - 544, o.Y + 160, 224);
        spawn = o + new Vector3(-768, 0, 24);
        target = o + new Vector3(800, -side * 128, 88);
    }

    /// <summary>Stage 1: an open room. The only thing to learn is that moving toward the target pays.</summary>
    private static Course Flat(Random rng)
    {
        var c = new Course();
        var world = new CollisionWorld();
        float half = 768f + (float)rng.NextDouble() * 1024f;
        const float wallMargin = 96f;
        float innerHalf = half - wallMargin;
        AddSlab(world, -half, -half, half, half, FloorTop);
        AddPerimeter(world, -half, -half, half, half);
        world.BuildGrid();
        c.World = world;
        c.Spawn = RandomPointIn(rng, -innerHalf, innerHalf, FloorTop);
        c.Target = RandomPointIn(rng, -innerHalf, innerHalf, FloorTop);
        // A target already underfoot teaches nothing; push it out to at least a few seconds of running,
        // reflecting any axis that would cross the perimeter wall margin so Target always stays strictly
        // inside [-innerHalf, +innerHalf]^2 (Wave 21 W21-A2).
        if ((c.Target - c.Spawn).Length() < 512f)
        {
            float dist = MathF.Min(768f, half - 128f);
            Vector3 dir = c.Target - c.Spawn;
            dir.Z = 0f;
            if (dir.LengthSquared() < 1e-4f)
                dir = new Vector3(c.Spawn.X >= 0f ? -1f : 1f, c.Spawn.Y >= 0f ? -1f : 1f, 0f);
            dir = Vector3.Normalize(dir);

            float dx = dir.X * dist;
            float dy = dir.Y * dist;
            if (c.Spawn.X + dx < -innerHalf || c.Spawn.X + dx > innerHalf)
                dx = -dx;
            if (c.Spawn.Y + dy < -innerHalf || c.Spawn.Y + dy > innerHalf)
                dy = -dy;

            c.Target = new Vector3(
                Math.Clamp(c.Spawn.X + dx, -innerHalf, innerHalf),
                Math.Clamp(c.Spawn.Y + dy, -innerHalf, innerHalf),
                FloorTop + 26f);
        }
        return c;
    }

    /// <summary>
    /// Stage 2: a long corridor with gentle bends. Long enough that the only way to a good time is to build
    /// and hold speed, which is what makes bunnyhopping the reward-maximising behaviour rather than a trick
    /// we have to demonstrate.
    /// </summary>
    private static Course Corridor(Random rng)
    {
        var c = new Course();
        var world = new CollisionWorld();

        int segments = 3 + rng.Next(4);
        float width = 256f + (float)rng.NextDouble() * 256f;
        var cursor = new Vector3(0f, 0f, FloorTop);
        float heading = (float)(rng.NextDouble() * Math.Tau);
        c.Spawn = cursor + new Vector3(0f, 0f, 26f);

        for (int i = 0; i < segments; i++)
        {
            float len = 768f + (float)rng.NextDouble() * 1024f;
            heading += (float)(rng.NextDouble() - 0.5) * 1.2f;   // a bend the bot must carry speed through
            var dir = new Vector3(MathF.Cos(heading), MathF.Sin(heading), 0f);
            Vector3 end = cursor + dir * len;
            AddCorridorSegment(world, cursor, end, width);
            cursor = end;
        }

        world.BuildGrid();
        c.World = world;
        c.Target = cursor + new Vector3(0f, 0f, 26f);
        return c;
    }

    /// <summary>
    /// Stage 3: platforms at varying heights with gaps between them. Every gap is crossable by a running
    /// jump, and every ledge is reachable, so a failure here is a timing failure rather than an impossible
    /// course.
    /// </summary>
    private static Course Terrain(Random rng)
    {
        var c = new Course();
        var world = new CollisionWorld();

        int steps = 4 + rng.Next(5);
        var cursor = new Vector3(0f, 0f, FloorTop);
        float heading = (float)(rng.NextDouble() * Math.Tau);
        c.Spawn = cursor + new Vector3(0f, 0f, 26f);
        AddSlab(world, cursor.X - 192f, cursor.Y - 192f, cursor.X + 192f, cursor.Y + 192f, cursor.Z);
        c.Platforms.Add((cursor, 192f));

        for (int i = 0; i < steps; i++)
        {
            heading += (float)(rng.NextDouble() - 0.5) * 1.0f;
            var dir = new Vector3(MathF.Cos(heading), MathF.Sin(heading), 0f);

            // A running jump at 400 qu/s clears roughly 320 qu of gap; stay under that so every gap is fair.
            float gap = 96f + (float)rng.NextDouble() * 200f;
            float rise = (float)(rng.NextDouble() - 0.35) * 96f;   // biased upward, so courses climb
            float pad = 160f + (float)rng.NextDouble() * 192f;

            Vector3 next = cursor + dir * (gap + pad) + new Vector3(0f, 0f, rise);
            AddSlab(world, next.X - pad, next.Y - pad, next.X + pad, next.Y + pad, next.Z);
            c.Platforms.Add((next, pad));

            // Every third platform gets a ramp onto it, so ramp jumps appear in the distribution.
            if (i % 3 == 2)
                AddRamp(world, cursor, next, 128f);

            cursor = next;
        }

        world.BuildGrid();
        c.World = world;
        c.Target = cursor + new Vector3(0f, 0f, 26f);
        return c;
    }

    /// <summary>
    /// Stage 4: the terrain course plus map furniture, placed ON the platforms.
    ///
    /// <para><b>The first version placed it on the straight line from spawn to target and it broke the
    /// stage.</b> A terrain course wanders by up to half a radian per step, so that line mostly crosses
    /// empty air (furniture floating in the void, doing nothing) and occasionally lands square on the one
    /// platform the route needs — a 256 x 256 lethal box across the only way through. Stage 4 became a
    /// lottery between "irrelevant" and "impossible", and a policy trained on it learns caution, which is
    /// why the arrival rate DECLINED over 12M steps. Measured: the scripted runner went 7.0% on stage 3 to
    /// 0.7% on stage 4, and the trained policy 36.4% to 3.5%. Anything that halves a scripted baseline is
    /// the course, not the policy.</para>
    ///
    /// <para>Now: a jump pad on a platform aimed two platforms ahead (a real shortcut over a real gap), a
    /// teleporter between two platforms, and the hazard as a lethal floor UNDER the gaps. That last one is
    /// the semantic that was wrong before — in a real arena a hurt volume punishes falling, it does not
    /// wall off the route.</para>
    /// </summary>
    private static Course Furniture(Random rng)
    {
        Course c = Terrain(rng);
        int n = c.Platforms.Count;
        if (n < 4) return c;   // too short to decorate; the plain terrain course is still a valid episode

        // A jump pad on an early platform, aimed two ahead so taking it skips a gap.
        int padIdx = 1 + rng.Next(Math.Max(1, n / 2));
        int padDest = Math.Min(n - 1, padIdx + 2);
        if (padDest > padIdx)
        {
            (Vector3 from, _) = c.Platforms[padIdx];
            (Vector3 to, _) = c.Platforms[padDest];
            c.Entities.Add(("info_notnull", to + new Vector3(0f, 0f, 32f),
                Vector3.Zero, Vector3.Zero, "", "nb_pad_dest"));
            c.Entities.Add(("trigger_push", from + new Vector3(0f, 0f, 8f),
                new Vector3(-56f, -56f, 0f), new Vector3(56f, 56f, 40f), "nb_pad_dest", ""));
        }

        // A teleporter later along the route, also skipping ahead.
        int teleIdx = Math.Max(padDest + 1, n / 2);
        int teleDest = Math.Min(n - 1, teleIdx + 2);
        if (teleIdx < n - 1 && teleDest > teleIdx)
        {
            (Vector3 tin, _) = c.Platforms[teleIdx];
            (Vector3 tout, _) = c.Platforms[teleDest];
            c.Entities.Add(("info_teleport_destination", tout + new Vector3(0f, 0f, 26f),
                Vector3.Zero, Vector3.Zero, "", "nb_tele_dest"));
            c.Entities.Add(("trigger_teleport", tin + new Vector3(0f, 0f, 8f),
                new Vector3(-40f, -40f, 0f), new Vector3(40f, 40f, 72f), "nb_tele_dest", ""));
        }

        // The hazard: a lethal floor well below the platforms, covering the whole course. Falling off a
        // ledge is now a death rather than a slow climb back, which is what a real arena pit does — and it
        // blocks nothing, because it is under the geometry rather than across it.
        Vector3 lo = c.Platforms[0].Centre, hi = lo;
        foreach ((Vector3 centre, float half) in c.Platforms)
        {
            lo = Vector3.Min(lo, centre - new Vector3(half, half, 0f));
            hi = Vector3.Max(hi, centre + new Vector3(half, half, 0f));
        }
        Vector3 mid = (lo + hi) * 0.5f;
        var extent = new Vector3(MathF.Max(1024f, (hi.X - lo.X) * 0.5f + 512f),
                                 MathF.Max(1024f, (hi.Y - lo.Y) * 0.5f + 512f), 0f);
        c.Entities.Add(("trigger_hurt", new Vector3(mid.X, mid.Y, lo.Z - 320f),
            new Vector3(-extent.X, -extent.Y, -256f), new Vector3(extent.X, extent.Y, 64f), "", ""));

        return c;
    }

    /// <summary>
    /// Stage 5: a gap wider than a running jump and a ledge higher than one. The only way across is a
    /// weapon jump, so the reward for reaching the target IS the reward for learning to rocket-jump. No
    /// demonstration and no special-cased reward term: the physics already pays out
    /// (<c>DamageSystem.ApplyKnockback</c> ends at <c>Velocity += farce</c>), and this course makes taking
    /// the payout the only way through.
    /// </summary>
    private static Course WeaponGaps(Random rng)
    {
        var c = new Course();
        var world = new CollisionWorld();
        BuildWeaponGapsLane(world, c, rng, Vector3.Zero, centerLane: false, addPit: true, out c.Spawn, out c.Target);
        world.BuildGrid();
        c.World = world;
        return c;
    }

    internal const float WeaponLaunchHalfExtent = 320f;

    private static void BuildWeaponGapsLane(CollisionWorld world, Course c, Random rng, Vector3 offset,
        bool centerLane, bool addPit, out Vector3 spawn, out Vector3 target)
    {
        Vector3 cursor = new Vector3(0f, 0f, FloorTop) + offset;
        // Axis-aligned 90-degree rotations keep the square slabs parallel so corners never overlap
        // diagonally and the edge-to-edge gap is exact. For multi-lane isolated worlds, center EVERY lane
        // (including lane 0!) around its cell origin so worst-case half-extent stays 920 qu.
        Vector3 dir = rng.Next(4) switch
        {
            1 => Vector3.UnitY,
            2 => -Vector3.UnitX,
            3 => -Vector3.UnitY,
            _ => Vector3.UnitX,
        };

        const float startHalf = WeaponLaunchHalfExtent;
        bool wideGap = rng.Next(2) == 0;
        if (centerLane)
        {
            // wideGap spans [-320, +1520] -> mid +600; ledge spans [-320, +928] -> mid +304.
            float halfSpan = wideGap ? 600f : 304f;
            cursor -= dir * halfSpan;
        }
        AddSlab(world, cursor.X - startHalf, cursor.Y - startHalf, cursor.X + startHalf, cursor.Y + startHalf, cursor.Z);
        spawn = cursor + new Vector3(0f, 0f, 26f);

        if (wideGap)
        {
            // Genuine 560 qu edge-to-edge void: center distance = 320 + 560 + 320 = 1200 qu.
            // A running jump clears ~320; a rocket or blaster+strafe jump clears 560.
            const float farHalf = 320f;
            Vector3 far = cursor + dir * (startHalf + 560f + farHalf);
            AddSlab(world, far.X - farHalf, far.Y - farHalf, far.X + farHalf, far.Y + farHalf, cursor.Z);
            target = far + new Vector3(0f, 0f, 26f);
        }
        else
        {
            // A 250 qu ledge with a clean 32 qu horizontal separation (320 + 32 + 288 = 640 qu center
            // distance) so the upper slab never overhangs and blocks a rocket jump upward.
            const float upHalf = 288f;
            Vector3 up = cursor + dir * (startHalf + 32f + upHalf) + new Vector3(0f, 0f, 250f);
            AddSlab(world, up.X - upHalf, up.Y - upHalf, up.X + upHalf, up.Y + upHalf, up.Z);
            target = up + new Vector3(0f, 0f, 26f);
        }

        if (addPit)
        {
            // Floor the pit with a lethal volume so falling short is a real loss and the policy has to commit
            // rather than nibble at the edge.
            Vector3 mid = (spawn + target) * 0.5f;
            c.Entities.Add(("trigger_hurt", new Vector3(mid.X, mid.Y, cursor.Z - 256f),
                new Vector3(-1400f, -1400f, -128f), new Vector3(1400f, 1400f, 64f), "", ""));
        }
    }

    /// <summary>
    /// Stage 7: one of the three map-assisted movement primitives, on two platforms with no ordinary route
    /// between them. The course cannot be completed by accidentally walking around the feature, so an arrival
    /// is direct evidence that the policy entered it and recovered at its exit.
    /// </summary>
    private static Course Transits(Random rng)
    {
        var c = new Course();
        var world = new CollisionWorld();
        BuildTransitsLane(world, c, rng, Vector3.Zero, "", centerLane: false, addPit: true, out c.Spawn, out c.Target);
        world.BuildGrid();
        c.World = world;
        return c;
    }

    private static void BuildTransitsLane(CollisionWorld world, Course c, Random rng, Vector3 offset,
        string lanePrefix, bool centerLane, bool addPit, out Vector3 spawn, out Vector3 target)
    {
        int rotation = rng.Next(4);
        Vector3 forward = rotation switch
        {
            1 => Vector3.UnitY,
            2 => -Vector3.UnitX,
            3 => -Vector3.UnitY,
            _ => Vector3.UnitX,
        };
        var right = new Vector3(-forward.Y, forward.X, 0f);
        // Center EVERY isolated lane (including lane 0!) around its midpoint (+360 along forward) so
        // platforms [-1000, +1720] sit symmetrically at [-1360, +1360] around offset.
        Vector3 origin = centerLane ? offset - forward * 360f : offset;

        Vector3 P(float along, float side = 0f, float z = 0f)
            => origin + forward * along + right * side + Vector3.UnitZ * z;

        void Platform(float from, float to, float halfWidth, float top)
        {
            Vector3 a = P(from, -halfWidth), b = P(to, halfWidth);
            AddSlab(world, a.X, a.Y, b.X, b.Y, top);
        }

        Platform(-1000f, 120f, 224f, 0f);
        Platform(880f, 1720f, 256f, 0f);
        spawn = P(-760f, 0f, 26f);
        target = P(1480f, 0f, 26f);

        int kind = rng.Next(3);
        string linkTag = lanePrefix + rng.Next().ToString("x8");
        if (kind == 0)
        {
            // A launch aimed well inside the landing platform. The 760 qu void makes the pad mandatory.
            Vector3 exit = P(1080f, 0f, 32f);
            string targetName = $"nb_transit_pad_exit_{linkTag}";
            c.Entities.Add(("info_notnull", exit, Vector3.Zero, Vector3.Zero, "", targetName));
            c.Entities.Add(("trigger_push", P(-80f, 0f, 8f),
                new Vector3(-64f, -64f, 0f), new Vector3(64f, 64f, 48f), targetName, ""));
        }
        else if (kind == 1)
        {
            // Two disconnected platforms, with the entrance at the end of the approach runway.
            string targetName = $"nb_transit_tele_exit_{linkTag}";
            c.Entities.Add(("info_teleport_destination", P(1080f, 0f, 26f),
                Vector3.Zero, Vector3.Zero, "", targetName));
            c.Entities.Add(("trigger_teleport", P(-64f, 0f, 8f),
                new Vector3(-48f, -72f, 0f), new Vector3(48f, 72f, 80f), targetName, ""));
        }
        else
        {
            // Portal planes face their approaching rooms. Momentum through the first plane emerges along the
            // destination room, so the policy must also recover from the rotated view/velocity frame.
            float yaw = MathF.Atan2(forward.Y, forward.X) * 180f / MathF.PI;
            var extent = new Vector3(
                MathF.Abs(forward.X) * 28f + MathF.Abs(right.X) * 144f,
                MathF.Abs(forward.Y) * 28f + MathF.Abs(right.Y) * 144f,
                56f);
            c.Warpzones.Add(new WarpzoneSpec(P(0f, 0f, 48f), new Vector3(0f, yaw + 180f, 0f),
                $"nb_transit_warp_in_{linkTag}", $"nb_transit_warp_out_{linkTag}",
                -extent, extent));
            c.Warpzones.Add(new WarpzoneSpec(P(1000f, 0f, 48f), new Vector3(0f, yaw, 0f),
                $"nb_transit_warp_out_{linkTag}", $"nb_transit_warp_in_{linkTag}",
                -extent, extent));
        }

        if (addPit)
            AddPit(c, -1200f, 1900f, 1200f, P);
    }

    /// <summary>
    /// Stage 8: generated trick-jump primitives. Every route has a long approach, a lethal miss and no movement
    /// weapons. Rotation and handedness vary so the actor learns timing and air control rather than one key chord.
    /// Authored map start/end pairs can be layered after this stage without changing the policy schema.
    /// </summary>
    private static Course TrickJumps(Random rng)
    {
        var c = new Course();
        var world = new CollisionWorld();
        BuildTrickJumpsLane(world, c, rng, Vector3.Zero, centerLane: false, addPit: true, out c.Spawn, out c.Target);
        world.BuildGrid();
        c.World = world;
        return c;
    }

    private static void BuildTrickJumpsLane(CollisionWorld world, Course c, Random rng, Vector3 offset,
        bool centerLane, bool addPit, out Vector3 spawn, out Vector3 target)
    {
        int rotation = rng.Next(4);
        int handedness = rng.Next(2) == 0 ? -1 : 1;
        int variant = rng.Next(3);
        Vector3 forward = rotation switch
        {
            1 => Vector3.UnitY,
            2 => -Vector3.UnitX,
            3 => -Vector3.UnitY,
            _ => Vector3.UnitX,
        };
        var right = new Vector3(-forward.Y, forward.X, 0f);

        // Center EVERY isolated lane (including lane 0!) around its true AABB center before applying offset:
        //   variant 0: along [-1100,  980], side [-192,  192] -> shift (+60, 0)         -> half (1040, 192)
        //   variant 1: along [-1100,  480], side [-176, 1040]*h -> shift (+310, -432*h) -> half ( 790, 608)
        //   variant 2: along [-1100,  900], side [-176,  176] -> shift (+100, 0)        -> half (1000, 176)
        Vector3 origin = offset;
        if (centerLane)
        {
            float alongShift = variant switch { 0 => 60f, 1 => 310f, _ => 100f };
            float sideShift = variant == 1 ? -432f * handedness : 0f;
            origin = offset + forward * alongShift + right * sideShift;
        }

        Vector3 P(float along, float side = 0f, float z = 0f)
            => origin + forward * along + right * side + Vector3.UnitZ * z;

        void Platform(float along0, float along1, float side0, float side1, float top)
        {
            Vector3 a = P(along0, side0), b = P(along1, side1);
            AddSlab(world, a.X, a.Y, b.X, b.Y, top);
        }

        // Every variant starts with enough runway to build speed before the commitment point.
        Platform(-1100f, 0f, -176f, 176f, 0f);
        spawn = P(-820f, 0f, 26f);

        switch (variant)
        {
            case 0:
                // Rising gap: near the stock running-jump envelope, with a small step-up at the landing.
                Platform(240f, 980f, -192f, 192f, 32f);
                target = P(760f, 0f, 58f);
                break;
            case 1:
                // Ninety-degree transfer: carrying approach speed while turning in the air beats stopping at
                // the corner, which is the circle-jump/air-strafe primitive common to authored shortcuts.
                Platform(160f, 480f, handedness * 280f, handedness * 1040f, 16f);
                target = P(320f, handedness * 820f, 42f);
                break;
            default:
                // Precision landing: full-speed gap with a narrow target pad punishes excess lateral drift.
                Platform(256f, 900f, -76f, 76f, 16f);
                target = P(720f, 0f, 42f);
                break;
        }

        if (addPit)
            AddPit(c, -1300f, 1200f, 1500f, P);
    }

    /// <summary>Add a lethal floor beneath a generated route without blocking any valid surface.</summary>
    private static void AddPit(Course c, float alongMin, float alongMax, float halfSide,
        Func<float, float, float, Vector3> point)
    {
        Vector3 a = point(alongMin, -halfSide, -320f), b = point(alongMax, halfSide, -320f);
        Vector3 lo = Vector3.Min(a, b), hi = Vector3.Max(a, b);
        Vector3 mid = (lo + hi) * 0.5f;
        Vector3 half = (hi - lo) * 0.5f;
        c.Entities.Add(("trigger_hurt", mid,
            new Vector3(-half.X, -half.Y, -128f), new Vector3(half.X, half.Y, 64f), "", ""));
    }

    // ---- geometry helpers ----

    private static void AddSlab(CollisionWorld w, float x0, float y0, float x1, float y1, float top)
        => w.AddBrush(Brush.FromBox(new Vector3(MathF.Min(x0, x1), MathF.Min(y0, y1), top - Thickness),
                                    new Vector3(MathF.Max(x0, x1), MathF.Max(y0, y1), top), SuperContents.Solid));

    private static void AddPerimeter(CollisionWorld w, float x0, float y0, float x1, float y1)
    {
        const float t = 32f;
        w.AddBrush(Brush.FromBox(new Vector3(x0 - t, y0 - t, FloorTop), new Vector3(x1 + t, y0, FloorTop + WallHeight), SuperContents.Solid));
        w.AddBrush(Brush.FromBox(new Vector3(x0 - t, y1, FloorTop), new Vector3(x1 + t, y1 + t, FloorTop + WallHeight), SuperContents.Solid));
        w.AddBrush(Brush.FromBox(new Vector3(x0 - t, y0 - t, FloorTop), new Vector3(x0, y1 + t, FloorTop + WallHeight), SuperContents.Solid));
        w.AddBrush(Brush.FromBox(new Vector3(x1, y0 - t, FloorTop), new Vector3(x1 + t, y1 + t, FloorTop + WallHeight), SuperContents.Solid));
    }

    /// <summary>A floor slab plus side walls along a segment, approximated by axis-aligned boxes.</summary>
    private static void AddCorridorSegment(CollisionWorld w, Vector3 from, Vector3 to, float width)
    {
        // Step the segment in short axis-aligned chunks. A true swept prism would need arbitrary planes;
        // stepping keeps the geometry to boxes, which is all Brush.FromBox and the grid want, and the
        // resulting stair-stepped walls are if anything harder to run than smooth ones.
        float len = (to - from).Length();
        int steps = Math.Max(1, (int)(len / 96f));
        Vector3 step = (to - from) / steps;
        float half = width * 0.5f;
        for (int i = 0; i <= steps; i++)
        {
            Vector3 p = from + step * i;
            AddSlab(w, p.X - half, p.Y - half, p.X + half, p.Y + half, p.Z);
        }
    }

    /// <summary>
    /// A stepped ramp between two platforms. Built from stacked slabs rather than a sloped plane so the
    /// generator stays inside <see cref="Brush.FromBox"/>; the steps are 16 qu, well under step height, so
    /// the physics treats it as a walkable slope.
    /// </summary>
    private static void AddRamp(CollisionWorld w, Vector3 from, Vector3 to, float width)
    {
        float rise = to.Z - from.Z;
        if (MathF.Abs(rise) < 24f) return;
        int steps = Math.Max(2, (int)(MathF.Abs(rise) / 16f));
        Vector3 step = (to - from) / steps;
        float half = width * 0.5f;
        for (int i = 0; i <= steps; i++)
        {
            Vector3 p = from + step * i;
            AddSlab(w, p.X - half, p.Y - half, p.X + half, p.Y + half, p.Z);
        }
    }

    private static Vector3 RandomPointIn(Random rng, float lo, float hi, float z)
        => new((float)(lo + rng.NextDouble() * (hi - lo)), (float)(lo + rng.NextDouble() * (hi - lo)), z + 26f);
}
