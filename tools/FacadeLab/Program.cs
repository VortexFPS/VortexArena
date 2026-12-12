global using System.Numerics;
global using VortexArena.Decor;
global using VortexArena.Engine.Collision;
global using VortexArena.Formats.Bsp;
global using VortexArena.Formats.Vmap;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace FacadeLab;

static class Program
{
    static readonly string[] Maps = ["fuse", "finalrage", "catharsis", "runningman"];

    static BspData Load(string folder, string name) => Load(folder, name, out _);

    static BspData Load(string folder, string name, out string bspHash)
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText("data/maps.lock.json"));
        string? expected = manifest.RootElement.GetProperty("packs").GetProperty(name).GetProperty("sha256").GetString();
        using var file = File.OpenRead(Path.Combine(folder, name + ".pk3"));
        if (!Convert.ToHexString(SHA256.HashData(file)).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{name} checksum mismatch");
        file.Position = 0;
        using var archive = new ZipArchive(file);
        var entry = archive.GetEntry($"maps/{name}.bsp") ?? throw new InvalidDataException(name);
        using var stream = entry.Open();
        byte[] bytes = new byte[entry.Length];
        stream.ReadExactly(bytes);
        bspHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return BspReader.Read(bytes);
    }

    static void Main(string[] args)
    {
        Checks.SelfTest();
        Contours.Test();
        JoinPlan.Test();
        Casing.TestSimplification();
        if (args.Length == 4 && args[0] is "--joins" or "--audit" or "--preview" or "--tour" or "--motion" &&
            (Maps.Contains(args[3]) || args[3] is "afterslime" or "atelier" or "stormkeep" or "solarium"))
        {
            var bsp = Load(args[1], args[3], out string bspHash);
            if (args[0] == "--tour") JoinStudy.Run(bsp, args[3], args[2], bspHash);
            else if (args[0] == "--motion") Motion.Run(bsp, args[3], args[2]);
            else if (args[0] == "--joins") JoinStudy.Run(bsp, args[3], args[2]);
            else JoinStudy.Audit(bsp, args[3], args[2], args[0] == "--preview");
            return;
        }
        if (args.Length == 4 && args[0] == "--inspect" && Maps.Contains(args[3]))
        {
            SectionStudy.Inspect(Load(args[1], args[3]), args[3], args[2]);
            return;
        }
        if (args.Length == 4 && args[0] is "--section" or "--compare" && Maps.Contains(args[3]))
        {
            SectionStudy.Run(Load(args[1], args[3]), args[3], args[2], args[0] == "--compare");
            return;
        }
        if (args.Length == 0) return;
        if (args.Length is < 2 or > 3 || args.Length == 3 && !Maps.Contains(args[2]))
            throw new ArgumentException("Expected pack directory, output directory and optional study map");
        Directory.CreateDirectory(args[1]);
        var theme = DecorThemeCatalog.LoadFromDirectories(["data/decor/themes"]).Packs.Single(t => t.Id == "tideglass");
        foreach (var name in Maps.Where(n => args.Length == 2 || n == args[2]))
            Study(args[0], args[1], name, theme);
    }

    static void Study(string folder, string output, string name, DecorThemePack theme)
    {
        var bsp = Load(folder, name);
        var doc = BspToVmap.Import(bsp, name);
        var world = VmapCollisionBuilder.BuildStaticWorld(doc);
        string hash = Checks.CollisionHash(world);
        var traces = new TraceService(world);
        var map = MapInterpreter.Interpret(doc);
        DecorReviewSettings.Configure(doc, theme);
        var fields = new DecorFieldSampler(doc, map);
        var views = DecorReviewViews.Select(fields).ToList();
        var timer = Stopwatch.StartNew();
        var baseline = DecorSolver.Solve(doc, map, theme, fields: fields);
        timer.Stop();
        Checks.Require(baseline.Fairness.Passed && baseline.Seed == 47, "baseline");
        var inventory = DecorMapInventory.Read(bsp);
        var watch = Stopwatch.StartNew();
        var visible = new VisibleWalls(bsp, inventory);
        var probes = new Probes(map, traces);
        var reserved = Shell.Reservations(map, baseline);
        reserved.AddRange(probes.Routes);
        // Production fairness uses axis-aligned piece bounds for entity clearance, even on diagonals.
        var entities = map.Entities.Where(e => e.Kind is not (GameplayEntityKind.Light or GameplayEntityKind.Other))
            .Select(e => Box.Around(e.Origin + Vector3.UnitZ * 24, new Vector3(19, 19, 49))).ToList();
        reserved.AddRange(entities);
        List<SpanSite> Available(Shell s) => s.Sites.Where(site =>
            !entities.Any(site.Envelope.Hits) && !probes.Intersects(site)).ToList();
        var shell = Shell.Extract(doc, map, traces, reserved, visible);
        var candidates = Available(shell);
        static bool Keep(SpanSite s) => s.Count > 1 || s.Width >= 80 && s.Height >= 96;
        var sites = candidates.Where(Keep).ToList();
        // Local maxima avoid a wall of identical signs. Break ties geometrically.
        static HashSet<string> Accent(List<SpanSite> group) => group.Where(s => !group.Any(t =>
            Vector3.DistanceSquared(t.Center, s.Center) < 320 * 320 &&
            (t.Width * t.Height > s.Width * s.Height ||
             t.Width * t.Height == s.Width * s.Height && string.CompareOrdinal(t.Key, s.Key) < 0)))
            .Select(s => s.Key).ToHashSet();
        var accent = Accent(sites);
        watch.Stop();
        var control = baseline.Pieces.Where(Shell.Replace).ToList();
        Checks.Require(control.Count > 0 && sites.Count > 0 && probes.Rays.Count > 0, "empty study");
        Console.WriteLine($"{name}: {timer.ElapsedMilliseconds}ms solver, {watch.ElapsedMilliseconds}ms shell, " +
            $"{control.Count} wall panels -> {sites.Count} sites, {probes.Routes.Count} routes, {probes.Rays.Count} rays");
        var editSite = sites.OrderByDescending(s => s.Width * s.Height).First();
        var clear = new DecorPaintedMaskChannel { Center = editSite.Center, Channel = "clear", Radius = 18, Strength = 1 };
        var mask = Box.Around(clear.Center, new(clear.Radius));
        var edited = Available(Shell.Extract(doc, map, traces, [.. reserved, mask], visible)).Where(Keep).ToList();
        var editedAccent = Accent(edited);
        Checks.Require(edited.All(s => !s.Hits(mask)) && edited.Count > 0, "mask crossed");
        var beforeKeys = sites.Select(s => s.Key).ToHashSet();
        var afterKeys = edited.Select(s => s.Key).ToHashSet();
        var unchanged = sites.Where(s => afterKeys.Contains(s.Key)).ToList();
        var removed = sites.Where(s => !afterKeys.Contains(s.Key)).ToList();
        Checks.Require(removed.Contains(editSite) && unchanged.Count > 0, "edit did not cut original");
        var grammar = Evaluate(false);
        var wave = Evaluate(true);
        Checks.Require(hash == Checks.CollisionHash(VmapCollisionBuilder.BuildStaticWorld(doc)), "collision changed");
        var common = baseline.Pieces.Where(p => !Shell.Replace(p)).ToList();
        foreach (var s in sites.OrderByDescending(s => s.Count).ThenByDescending(s => s.Height))
        {
            var eye = s.Center + s.Wall.N * s.Width * .68f + s.Wall.U * s.Width * .2f;
            var hit = traces.Trace(eye, default, default, s.Center + s.Wall.N * 8,
                VortexArena.Common.Framework.MoveFilter.WorldOnly, null);
            if (hit.StartSolid || hit.Fraction < 1 || !map.Voxels.IsPlayableAir(map.Voxels.WorldToVoxel(eye))) continue;
            views.Add(new("detail", s.Key, eye, s.Center));
            break;
        }
        var dense = candidates.Select(s => new Observatory(s, dense: true).Build(Rhythm.Grammar(s, baseline.Seed)!)).ToList();
        var changedWall = edited.Select(s => new Observatory(s, editedAccent.Contains(s.Key))
            .Build(Rhythm.Grammar(s, baseline.Seed)!)).ToList();
        var editFair = DecorFairnessChecker.CheckAndRemediate(map, changedWall, [], baseline.EffectiveVariant, doc);
        Checks.Require(editFair.Passed && changedWall.Count == edited.Count, "edit: " + editFair.SummaryBadge);
        if (name == "runningman")
        {
            // Reproduce the control that looked safe to collision but had no visible host.
            views.Add(new("exterior", "brush 272 face 0", new(729.6f, 848, -72), new(1056, 944, -72)));
        }
        var report = new
        {
            name, theme = baseline.ThemeId, variant = baseline.VariantId, seed = baseline.Seed,
            collisionHash = hash, brushes = world.Brushes.Count, runs = map.Surfaces.Count, rooms = map.Rooms.Count,
            shellMs = watch.Elapsed.TotalMilliseconds, shell.Planes, shell.Windings, shell.Covered, shell.NotNearAir,
            shell.Reserved, shell.Obstructed, shell.MissingFace, shell.Small, sightOrEntityRejected = shell.Sites.Count - candidates.Count,
            quietSkipped = candidates.Count - sites.Count, accentCount = accent.Count,
            probes.OpeningsTested, probes.OpeningsClear, routes = probes.Routes.Count, rays = probes.Rays.Count,
            spans = sites.Count, multiSource = sites.Count(s => s.Sources.Length > 1), bays = sites.Sum(s => s.Count),
            singleton = sites.Count(s => s.Count == 1),
            edit = new { editSite.Key, clear.Radius, preserved = unchanged.Count, lost = removed.Count,
                lostOutsideMask = removed.Count(s => !s.Hits(mask)), added = afterKeys.Except(beforeKeys).Count(),
                accentChanges = unchanged.Count(s => accent.Contains(s.Key) != editedAccent.Contains(s.Key)) },
            baseline = new { solveMs = timer.Elapsed.TotalMilliseconds, baseline.SolutionFingerprint,
                wallPanels = control.Count, triangles = control.Sum(p => p.Mesh.TriangleCount),
                baseline.Fairness.SummaryBadge, sharedPieces = common.Count, sharedTriangles = common.Sum(p => p.Mesh.TriangleCount) },
            grammar = grammar.Metrics, wfc = wave.Metrics,
            cameras = views.Select(v => new { v.Kind, v.Source, v.Eye, v.Target, stats = Render(v) }).ToArray()
        };
        var json = new JsonSerializerOptions { WriteIndented = true, IncludeFields = true };
        File.WriteAllText(Path.Combine(output, name + ".json"), JsonSerializer.Serialize(report, json));
        File.WriteAllLines(Path.Combine(output, name + ".tsv"),
            new[] { "key\troom\tbrush/face\tgrammar\twfc" }.Concat(sites.Select(s =>
                $"{s.Key}\t{s.Room}\t{string.Join(",", s.Sources)}\t{grammar.Words[s.Key]}\t{wave.Words[s.Key]}")));

        object Render(DecorReviewView v)
        {
            var review = new Review(v);
            review.ShellGeometry(bsp, inventory);
            return review.Compare(Path.Combine(output, name + "-" + v.Kind), common, control, grammar.Pieces, wave.Pieces, dense, changedWall, Unguarded(v));
        }

        List<DecorSolvedPiece>? Unguarded(DecorReviewView v)
        {
            if (v.Kind != "exterior") return null;
            var raw = Available(Shell.Extract(doc, map, traces, reserved, null)).Where(Keep).ToList();
            var flags = Accent(raw);
            Checks.Require(raw.Any(s => s.Center == v.Target) && sites.All(s => s.Center != v.Target), "missing exterior regression");
            return raw.Select(s => new Observatory(s, flags.Contains(s.Key)).Build(Rhythm.Grammar(s, baseline.Seed)!)).ToList();
        }

        (List<DecorSolvedPiece> Pieces, Dictionary<string, string> Words, object Metrics) Evaluate(bool useWave)
        {
            int seed = baseline.Seed;
            string? Plan(SpanSite s, string? pins = null) => useWave ? Rhythm.Collapse(s, seed, out _, pins) : Rhythm.Grammar(s, seed, pins);
            var words = sites.ToDictionary(s => s.Key, s => Plan(s)!);
            int tries = 0, misses = 0, changedOthers = 0, otherBays = 0;
            int repaired = 0, repairChanges = 0, repairNeighbors = 0;
            foreach (var s in sites.AsEnumerable().Reverse())
            {
                string word = words[s.Key];
                Checks.Require(Rhythm.Legal(word) && Plan(s) == word, "replay");
                if (s.Count == 1) continue;
                // Replace one middle tile, testing each of the three single-bay pins.
                foreach (char pin in "RFD")
                {
                    int i = s.Count / 2;
                    tries++;
                    string pins = new string('.', i) + pin + new string('.', s.Count - 1 - i);
                    if (!useWave)
                    {
                        var repair = Rhythm.Repair(s, seed, word, i, pin);
                        Checks.Require(repair != null && repair[i] == pin && Rhythm.Legal(repair), "local repair failed");
                        repaired++;
                        repairChanges += Enumerable.Range(0, s.Count).Count(j => i != j && word[j] != repair![j]);
                        repairNeighbors += s.Count - 1;
                    }
                    var changed = Plan(s, pins);
                    if (changed == null) { misses++; continue; }
                    Checks.Require(changed[i] == pin && Rhythm.Legal(changed), "invalid pin");
                    changedOthers += Enumerable.Range(0, s.Count).Count(j => i != j && word[j] != changed[j]);
                    otherBays += s.Count - 1;
                }
            }
            foreach (var s in edited.Where(s => beforeKeys.Contains(s.Key)))
                Checks.Require(words[s.Key] == Plan(s), "distant motif changed");
            // Per-map medians. Batch the sub-millisecond decisions to reduce timer noise.
            var choice = Measure(() => { foreach (var s in sites) _ = Plan(s); }, 32);
            List<DecorSolvedPiece> Emit() => sites.Select(s => new Observatory(s, accent.Contains(s.Key)).Build(words[s.Key])).ToList();
            var geometry = Measure(() => Emit(), 1);
            var pieces = Emit();
            for (int i = 0; i < sites.Count; i++)
            {
                var p = pieces[i];
                Checks.Validate(sites[i], p.Mesh);
                Checks.Require(!reserved.Any(sites[i].Hits), "reserved area " + p.PieceId);
            }
            var fair = DecorFairnessChecker.CheckAndRemediate(map, pieces, [], baseline.EffectiveVariant, doc);
            Checks.Require(fair.Passed && fair.RemediatedCount == 0 && pieces.Count == sites.Count, fair.SummaryBadge + " " + string.Join(", ", fair.Findings.Take(3)));
            var digest = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(
                string.Join("\n", pieces.Select(p => p.PieceId + "/" + p.Mesh.ComputeGeometryHash())))));
            double repeated = words.Values.GroupBy(w => w).Sum(g => g.Count() * (g.Count() - 1d)) / (sites.Count * (sites.Count - 1d));
            var metrics = new
            {
                choice, geometry, digest, triangles = pieces.Sum(p => p.Mesh.TriangleCount),
                distinct = words.Values.Distinct().Count(), repeated, pairedArches = words.Values.Sum(w => w.Count(c => c == 'A')),
                dials = words.Values.Sum(w => w.Count(c => c == 'D')), tries, misses, changedOthers, otherBays,
                localRepair = useWave ? null : new { repaired, repairChanges, repairNeighbors },
                fair.SummaryBadge
            };
            Console.WriteLine($"  {(useWave ? "wfc" : "grammar")} {metrics.triangles} tris, {misses}/{tries} unfit pins");
            return (pieces, words, metrics);
        }
    }

    static object Measure(Action operation, int batch)
    {
        operation();
        var times = new List<double>();
        var sizes = new List<long>();
        for (int sample = 0; sample < 5; sample++)
        {
            long start = Stopwatch.GetTimestamp(), bytes = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < batch; i++) operation();
            times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds / batch);
            sizes.Add((GC.GetAllocatedBytesForCurrentThread() - bytes) / batch);
        }
        return new { medianMs = times.Order().ElementAt(2), medianBytes = sizes.Order().ElementAt(2), times };
    }
}
