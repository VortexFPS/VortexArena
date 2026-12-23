using System.Security.Cryptography;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;

namespace FacadeLab;

static class Checks
{
    public static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidDataException(reason);
    }

    public static string CollisionHash(CollisionWorld world)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes);
        void Vec(Vector3 v) { writer.Write(v.X); writer.Write(v.Y); writer.Write(v.Z); }
        foreach (var b in world.Brushes)
        {
            writer.Write(b.Contents);
            writer.Write(b.SurfaceFlags);
            Vec(b.Mins);
            Vec(b.Maxs);
            writer.Write(b.Sides.Length);
            foreach (var side in b.Sides)
            {
                Vec(side.Normal);
                writer.Write(side.Dist);
                writer.Write(side.SurfaceFlags);
                writer.Write(side.Contents);
            }
            writer.Write(b.Points.Length);
            foreach (var p in b.Points) Vec(p);
            writer.Write(b.EdgeDirs.Length);
            foreach (var e in b.EdgeDirs) Vec(e);
        }
        return Convert.ToHexString(SHA256.HashData(bytes.GetBuffer().AsSpan(0, (int)bytes.Length)));
    }

    public static void Validate(SpanSite s, DecorMeshData mesh)
    {
        Require(mesh.ValidateGeometry(out var reason), s.Key + " " + reason);
        var n = s.Wall.N;
        var u = s.Wall.U;
        foreach (var p in mesh.Vertices)
        {
            var delta = p - s.Center;
            Require(Vector3.Dot(delta, n) is >= -.01f and <= 6.01f
                && Math.Abs(Vector3.Dot(delta, u)) <= s.Width / 2 - 3.99f
                && Math.Abs(delta.Z) <= s.Height / 2 - 3.99f, "escaped host " + s.Key);
        }
    }

    public static void SelfTest()
    {
        var wall = new Wall(0, -65536, 0);
        SpanSite Site(int w) => new(wall, 0, 0, w, 64, 1, ["1/0"]);
        var a = Site(176);
        Require(Rhythm.Collapse(a, 47, out var status, "AR") == null && status == "contradiction", "broken arch");
        Require(Rhythm.Collapse(a, 47, out status, "AB") == "AB" && status == "ok", "pair pin");
        Require(Rhythm.Collapse(a, 47, out status, "R.", 0) == Rhythm.Grammar(a, 47, "R.") && status == "budget",
            "budget fallback");
        Require(Rhythm.Grammar(a, 47, "DD") == null, "impossible pins");
        Require(Rhythm.Collapse(a, 47, out status, "?") == null && status == "invalid", "malformed pin");
        Require(Rhythm.Repair(a, 47, "AB", 0, 'B') == null, "invalid outer socket");
        Require(Rhythm.Repair(a, 47, "RF", 1, 'D') == "RD", "unnecessary reroll");
        var diagonal = a with { Wall = new Wall(46341, 46341, 0) };
        var emptyCorner = Box.Around(diagonal.Envelope.Min + Vector3.One * 2, Vector3.One);
        Require(diagonal.Envelope.Hits(emptyCorner) && !diagonal.Hits(emptyCorner)
            && diagonal.Hits(Box.Around(diagonal.Center, Vector3.One)), "diagonal footprint");
        Require(!Shell.Replace(new DecorSolvedPiece
        {
            TargetClass = DecorTargetClass.Panel, AnchorKey = "wall:face:0",
            AnchorNormal = wall.N, IsPinned = true
        }), "pinned panel replaced");
        Require(!Rhythm.Legal("BA") && !Rhythm.Legal("RABAB") && !Rhythm.Legal("DRR"), "illegal pair");
        var triangle = Shell.Cells([new(0, 0), new(64, 0), new(0, 64)]).ToArray();
        Require(triangle.Length == 6 && triangle.All(c => c.X + c.Z <= 32), "raking edge overhang");
        Require(!Shell.Cells([new(0, 0), new(1, 0), new(1, 96), new(0, 96)]).Any(), "thin sliver");
        for (int w = 64; w <= 528; w += 16)
        {
            var site = Site(w);
            for (int seed = 0; seed < 64; seed++)
            {
                string g = Rhythm.Grammar(site, seed)!;
                string c = Rhythm.Collapse(site, seed, out status)!;
                Require(Rhythm.Legal(g) && Rhythm.Legal(c) && status == "ok", "illegal reduction");
                Require(c == Rhythm.Collapse(site with { Room = 7, Sources = ["9/1"] }, seed, out _),
                    "unstable under renumber");
                Validate(site, new Observatory(site).Build(g).Mesh);
                Validate(site, new Observatory(site).Build(c).Mesh);
            }
        }
        Console.WriteLine("PASS: geometry, stable anchors, propagation, pins, contradiction, budget and strip clipping");
    }
}

sealed class Probes
{
    public readonly List<Box> Routes = [];
    public readonly List<(Vector3 Start, Vector3 Delta)> Rays = [];
    public int OpeningsTested, OpeningsClear;

    // Independent of the cameras. Keep a straight standing box clear at inferred
    // thresholds and near spawns. A failed sweep is inconclusive on steps and ramps.
    public Probes(InterpretedMap map, TraceService traces)
    {
        var walker = new Entity { DpHitContentsMask = SuperContents.Solid | SuperContents.PlayerClip | SuperContents.Sky };
        void Sample(Vector3 p, Vector3 dir, float reach, bool opening)
        {
            var a = p - dir * reach;
            var b = p + dir * reach;
            var trace = traces.Trace(a, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs, b, MoveFilter.WorldOnly, walker);
            if (trace.StartSolid || trace.AllSolid || trace.Fraction < 1) return;
            if (opening) OpeningsClear++;
            Routes.Add(new(Vector3.Min(a, b) + SpawnSystem.PlayerMins, Vector3.Max(a, b) + SpawnSystem.PlayerMaxs));
            var eye = p + Vector3.UnitZ * 22;
            for (int i = 0; i < 16; i++)
            {
                var v = new Vector3(MathF.Cos(i * MathF.PI / 8), MathF.Sin(i * MathF.PI / 8), 0);
                var sight = traces.Trace(eye, default, default, eye + 1024 * v, MoveFilter.WorldOnly, null);
                if (!sight.StartSolid && sight.Fraction * 1024 > 96)
                    Rays.Add((eye, v * (sight.Fraction * 1024 - 12)));
            }
        }
        foreach (var f in map.Features.Where(f => f.Kind is InterpretedFeatureKind.Doorway or InterpretedFeatureKind.Passage))
        {
            OpeningsTested++;
            Sample(f.Center with { Z = f.ClearMin.Z - SpawnSystem.PlayerMins.Z + .1f }, f.FacingNormal,
                Math.Clamp(f.Depth * .5f + 16, 24, 96), true);
        }
        foreach (var spawn in map.Entities.Where(e => e.Kind == GameplayEntityKind.Spawn))
        {
            Sample(spawn.Origin, Vector3.UnitX, 16, false);
            Sample(spawn.Origin, Vector3.UnitY, 16, false);
        }
    }

    // Segment against oriented relief envelope. Reject the entire island before
    // choosing motifs, so a skipped bay can never strand its partner.
    public bool Intersects(SpanSite site)
    {
        var n = site.Wall.N;
        var u = site.Wall.U;
        foreach (var (a, d) in Rays)
        {
            if (a.Z < site.Bottom || a.Z > site.Bottom + site.Height) continue;
            var diff = a - site.Center;
            float lo = 0, hi = 1;
            bool Clip(float x, float v, float min, float max)
            {
                if (Math.Abs(v) < 1e-5f) return x >= min && x <= max;
                float r = (min - x) / v, s = (max - x) / v;
                lo = Math.Max(lo, Math.Min(r, s));
                hi = Math.Min(hi, Math.Max(r, s));
                return lo <= hi;
            }
            if (Clip(Vector3.Dot(diff, n), Vector3.Dot(d, n), 0, 6)
                && Clip(Vector3.Dot(diff, u), Vector3.Dot(d, u), -site.Width / 2, site.Width / 2)) return true;
        }
        return false;
    }
}
