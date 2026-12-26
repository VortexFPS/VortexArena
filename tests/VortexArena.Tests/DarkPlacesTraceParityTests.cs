using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using VortexArena.Common.Framework;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vfs;
using VortexArena.Engine.Simulation;
using VortexArena.Legacy.Csqc;
using VortexArena.Legacy.Server;
using VortexArena.QuakeC;
using VortexArena.Tests.Legacy;
using Xunit;
using Xunit.Abstractions;

namespace VortexArena.Tests;

/// <summary>
/// Traces answered by a real DarkPlaces server, against the same traces answered here.
///
/// The files in <c>golden/dp-traces/</c> were recorded from the reference dedicated server
/// (<c>../Base/darkplaces</c>) with a console command added to a private copy of it for the purpose
/// ("probetraces": read traces from a file, write SV_TraceBox's answers to another; the patch, the build
/// script and the generators are in <c>_scratch/collision-probe/</c>). Three kinds of file:
/// <c>patch-*</c> - world-only traces over a map's curved surfaces (drops, slides, walks, lines from both
/// sides); <c>world-*</c> - world-only traces seeded from where a map's items and waypoints are;
/// <c>barrels-catharsis</c> - MOVE_NORMAL traces around two turned SOLID_BSP barrels.
///
/// A trace is "exact" when the end position is the same three floats and the solid flags agree, "close"
/// when it ends within 0.01 units, and otherwise it differs. The barrel test can also use the rebuilt
/// Vortex map for barrel contacts. The full world comparison needs the original map (<c>../Base</c>).
/// </summary>
public class DarkPlacesTraceParityTests
{
    private readonly ITestOutputHelper _output;
    public DarkPlacesTraceParityTests(ITestOutputHelper output) => _output = output;

    private sealed record Golden(int FileLine, string Kind, int Type, Vector3 Start, Vector3 Mins, Vector3 Maxs, Vector3 End, float Extend, int Mask,
        float Fraction, Vector3 EndPos, bool StartSolid, bool AllSolid, Vector3 Normal, int HitEntity);

    private static string GoldenDir([CallerFilePath] string thisFile = "") => Path.Combine(Path.GetDirectoryName(thisFile)!, "golden", "dp-traces");

    private static List<Golden> Load(string name, out string map)
    {
        map = "";
        List<Golden> traces = new();
        int lineNumber = 0;
        foreach (string line in File.ReadLines(Path.Combine(GoldenDir(), name + ".txt")))
        {
            lineNumber++;
            if (line.StartsWith('#'))
            {
                int at = line.IndexOf("map=", StringComparison.Ordinal);
                if (at >= 0) map = line[(at + 4)..].Trim();
                continue;
            }
            string[] parts = line.Split('|');
            if (parts.Length != 3) continue;
            float[] a = parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(x => float.Parse(x, CultureInfo.InvariantCulture)).ToArray();
            string[] o = parts[2].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // the reference prints doubles; what a program sees, and what is compared, is the nearest float
            float F(int i) => (float)double.Parse(o[i], CultureInfo.InvariantCulture);
            traces.Add(new Golden(lineNumber, parts[0], (int)a[0], new Vector3(a[2], a[3], a[4]), new Vector3(a[5], a[6], a[7]), new Vector3(a[8], a[9], a[10]),
                new Vector3(a[11], a[12], a[13]), a[14], (int)a[15], F(0), new Vector3(F(1), F(2), F(3)), o[4] != "0", o[5] != "0", new Vector3(F(12), F(13), F(14)), (int)F(16)));
        }
        return traces;
    }

    private sealed class Tally
    {
        public int Total, Exact, Close, Differ;
        public double Worst;
        public readonly SortedDictionary<string, int> DifferByKind = new(StringComparer.Ordinal);
        public void Add(Golden g, float fraction, Vector3 endPos, bool startSolid, bool allSolid, bool compareFlags = true)
        {
            Total++;
            double distance = Vector3.Distance(g.EndPos, endPos);
            bool flags = !compareFlags || (g.StartSolid == startSolid && g.AllSolid == allSolid);
            if (distance == 0 && flags && MathF.Abs(g.Fraction - fraction) <= 1e-6f) Exact++;
            else if (distance < 0.01 && flags) Close++;
            else
            {
                Differ++;
                Worst = Math.Max(Worst, distance);
                DifferByKind[g.Kind] = DifferByKind.GetValueOrDefault(g.Kind) + 1;
            }
        }
        public override string ToString() => string.Create(CultureInfo.InvariantCulture,
            $"{Total} traces: {Exact} exact ({100.0 * Exact / Math.Max(1, Total):0.0}%), {Close} close, {Differ} differ (worst {Worst:0.###})")
            + (Differ > 0 ? " [" + string.Join(", ", DifferByKind.Select(p => $"{p.Key} {p.Value}")) + "]" : "");
    }

    private static readonly string[] WorldSets =
    {
        "patch-vorix", "patch-glowplant", "patch-afterslime", "patch-courtfun", "patch-stormkeep", "world-stormkeep", "world-xoylent", "world-catharsis",
    };

    [Fact]
    public void Legacy_mode_answers_world_traces_as_DarkPlaces_does()
    {
        if (!ServerTestRig.HaveData) return;
        using SvEnvironment env = new(TestPaths.BaseData, writeRoot: null);
        Tally all = new();
        foreach (string set in WorldSets)
        {
            List<Golden> traces = Load(set, out string map);
            SvWorld world = new(env.Files);
            Assert.True(world.LoadMap($"maps/{map}.bsp"), world.LoadError);
            Tally tally = new();
            foreach (Golden g in traces)
            {
                SvTrace t = world.Trace(Q(g.Start), Q(g.Mins), Q(g.Maxs), Q(g.End), g.Type, 0, g.Mask, g.Extend);
                Vector3 end = new(t.EndPos.X, t.EndPos.Y, t.EndPos.Z);
                tally.Add(g, t.Fraction, end, t.StartSolid, t.AllSolid);
                all.Add(g, t.Fraction, end, t.StartSolid, t.AllSolid);
            }
            _output.WriteLine($"{set,-18} {tally}");
            Assert.True(tally.Differ == 0, $"{set}: {tally}");
            Assert.True(tally.Exact >= tally.Total * 0.9, $"{set}: {tally}");
        }
        _output.WriteLine($"{"all",-18} {all}");
    }

    private sealed record Config(string Name, BspCollisionOptions Options);

    private static readonly Config[] Configs =
    {
        new("former native default (slabs, grid)", new BspCollisionOptions()),
        new("DarkPlaces triangles", new BspCollisionOptions { PatchCollision = PatchCollisionMode.DarkPlacesTriangles }),
        new("triangles + hierarchy", new BspCollisionOptions { PatchCollision = PatchCollisionMode.DarkPlacesTriangles, Broadphase = CollisionBroadphase.Bih }),
        new("triangles + hierarchy + DarkPlaces brushes", new BspCollisionOptions
            { PatchCollision = PatchCollisionMode.DarkPlacesTriangles, Broadphase = CollisionBroadphase.Bih, DarkPlacesBrushPoints = true }),
        new("DarkPlaces profile", BspCollisionOptions.DarkPlaces),
    };

    /// <summary>
    /// The measurement behind "should the native game use DarkPlaces' curved-surface collision": the
    /// former native collision profile with each option added, against the recorded answers.
    /// The full DarkPlaces profile is asserted. Intermediate profiles are measured for comparison.
    /// (Every configuration is traced with the recorded trace's extension, so that what varies is the
    /// collision and nothing else; the native game does not extend its traces today.)
    /// </summary>
    [Fact]
    public void The_shared_library_against_DarkPlaces_option_by_option()
    {
        if (!ServerTestRig.HaveData) return;
        using SvEnvironment env = new(TestPaths.BaseData, writeRoot: null);
        Tally[] totals = null!;
        foreach (string set in WorldSets)
        {
            List<Golden> traces = Load(set, out string map);
            byte[] file = env.Files.ReadBytes($"maps/{map}.bsp");
            BspData bsp = BspReader.Read(file);
            totals ??= Configs.Select(_ => new Tally()).ToArray();
            _output.WriteLine($"== {set}");
            for (int c = 0; c < Configs.Length; c++)
            {
                CollisionWorld world = BspCollisionBuilder.Build(bsp, null, Configs[c].Options).World;
                var service = new TraceService(world);
                var mover = new Entity();
                Tally tally = new();
                foreach (Golden g in traces)
                {
                    mover.DpHitContentsMask = BspLegacyWorld.ContentsToEngine(g.Mask);
                    TraceResult t = service.TraceExtended(g.Start, g.Mins, g.Maxs, g.End, MoveFilter.WorldOnly, mover, g.Extend, out _);
                    tally.Add(g, t.Fraction, t.EndPos, t.StartSolid, t.AllSolid);
                    totals[c].Add(g, t.Fraction, t.EndPos, t.StartSolid, t.AllSolid);
                }
                _output.WriteLine($"  {Configs[c].Name,-44} {tally}");
                if (c == Configs.Length - 1) Assert.True(tally.Differ == 0, $"{set}: {tally}");
            }
        }
        _output.WriteLine("== all sets");
        for (int c = 0; c < Configs.Length; c++) _output.WriteLine($"  {Configs[c].Name,-44} {totals[c]}");
    }

    [Fact]
    public void Rebuilt_Stormkeep_differences_follow_the_compiled_brushes()
    {
        if (!Directory.Exists(TestPaths.BaseData) || !Directory.Exists(TestPaths.Data))
            return;

        using var originalFiles = new SvEnvironment(TestPaths.BaseData, writeRoot: null);
        const string mapPath = "maps/stormkeep.bsp";
        string rebuiltPack = Path.Combine(TestPaths.Data, "maps", "stormkeep.pk3");
        if (!originalFiles.Files.Exists(mapPath) || !File.Exists(rebuiltPack))
            return;

        byte[] original = originalFiles.Files.ReadBytes(mapPath);
        using var pack = ZipFile.OpenRead(rebuiltPack);
        var bspEntry = pack.GetEntry(mapPath);
        Assert.NotNull(bspEntry);
        using var entry = bspEntry.Open();
        using var contents = new MemoryStream();
        entry.CopyTo(contents);
        byte[] rebuilt = contents.ToArray();
        if (Convert.ToHexString(SHA256.HashData(original)) != "20B1AAE86C9E1D4D08FA02CC7EBF6894578C4FD8680AF586CFAAAFED96127CA1" ||
            Convert.ToHexString(SHA256.HashData(rebuilt)) != "15B669AC3B8574C7F905F99F7CF8B4A6504B90F5EC19B6B1445A6EDF02462E69")
        {
            _output.WriteLine("Stormkeep BSPs do not match the maps-2026.07 and maps-2026.08 fixtures.");
            return;
        }

        List<Golden> traces = Load("patch-stormkeep", out _);
        CollisionWorld Build(byte[] file) => BspCollisionBuilder.Build(BspReader.Read(file), null, BspCollisionOptions.DarkPlaces).World;
        CollisionWorld originalWorld = Build(original);
        CollisionWorld rebuiltWorld = Build(rebuilt);
        int[] changedLines = { 99, 127, 180, 204, 228, 370 };
        Assert.Empty(Differences(originalWorld));
        Assert.Equal(changedLines, Differences(rebuiltWorld));
        Assert.Empty(Differences(Combine(originalWorld, rebuiltWorld)));
        Assert.Equal(changedLines, Differences(Combine(rebuiltWorld, originalWorld)));

        int[] Differences(CollisionWorld world)
        {
            var differences = new List<int>();
            var trace = new TraceService(world) { DarkPlacesArithmetic = true };
            var mover = new Entity();
            foreach (Golden g in traces)
            {
                mover.DpHitContentsMask = BspLegacyWorld.ContentsToEngine(g.Mask);
                TraceResult t = trace.TraceExtended(g.Start, g.Mins, g.Maxs, g.End, MoveFilter.WorldOnly, mover, g.Extend, out _);
                if (Vector3.Distance(g.EndPos, t.EndPos) >= 0.01f || g.StartSolid != t.StartSolid || g.AllSolid != t.AllSolid)
                {
                    differences.Add(g.FileLine);
                    _output.WriteLine(FormattableString.Invariant(
                        $"line {g.FileLine} {g.Kind}: {g.Fraction:R} {g.EndPos} {g.StartSolid}/{g.AllSolid} -> {t.Fraction:R} {t.EndPos} {t.StartSolid}/{t.AllSolid} [{t.DpHitTextureName}]"));
                }
            }
            return differences.ToArray();
        }

        static CollisionWorld Combine(CollisionWorld compiled, CollisionWorld patches)
        {
            var world = new CollisionWorld { UseBih = true };
            world.AddBrushes(compiled.Brushes.Where(b => !b.IsTriangle));
            world.AddBrushes(patches.Brushes.Where(b => b.IsTriangle));
            world.BuildGrid();
            return world;
        }
    }

    [Fact]
    public void A_turned_barrel_is_clipped_by_its_mesh_where_DarkPlaces_clips_it()
    {
        using var files = new VirtualFileSystem();
        List<Golden> traces = Load("barrels-catharsis", out string map);
        bool reference = Directory.Exists(TestPaths.BaseData) && files.MountContentRoot(TestPaths.BaseData)
            && files.Exists($"maps/{map}.bsp");
        if (!reference && (!files.MountContentRoot(TestPaths.Data) || !files.Exists($"maps/{map}.bsp")
            || !files.Exists("models/containers/barrel01.md3"))) return;
        byte[] file = files.ReadBytes($"maps/{map}.bsp");
        CollisionWorld world = BspCollisionBuilder.Build(BspReader.Read(file), null, BspCollisionOptions.DarkPlaces).World;
        ModelCollisionCache models = new(files);
        CollisionMesh? mesh = models.Get("models/containers/barrel01.md3");
        Assert.NotNull(mesh);
        _output.WriteLine($"barrel01.md3: {mesh!.TriangleCount} triangles, {mesh.VertexCount} vertices, {mesh.ApproximateBytes} bytes");

        // misc_breakablemodel, SOLID_BSP, as "prvm_edicts server" printed them on the reference server
        var tumbled = new Entity { Index = 4177, Solid = Solid.Bsp, Origin = new Vector3(820.799927f, 2512.79956f, -288.000183f), Angles = new Vector3(16.6743126f, 25.7860489f, -88.020752f), Mins = new Vector3(-49.9960098f), Maxs = new Vector3(49.9960098f) };
        var yawed = new Entity { Index = 4174, Solid = Solid.Bsp, Origin = new Vector3(1006.4007f, 1849.3844f, -288f), Angles = new Vector3(0, 44.586792f, 0), Mins = new Vector3(-22.2315254f, -22.2315254f, 0), Maxs = new Vector3(22.2315254f, 22.2315254f, 44.78125f) };

        // the other barrels within reach of the traces
        Entity[] neighbours =
        {
            new() { Index = 4230, Solid = Solid.Bsp, Origin = new Vector3(1067.27283f, 1818.39722f, -288f), Angles = new Vector3(0, 44.586792f, 0), Mins = new Vector3(-22.2315254f, -22.2315254f, 0), Maxs = new Vector3(22.2315254f, 22.2315254f, 44.78125f) },
            new() { Index = 4180, Solid = Solid.Bsp, Origin = new Vector3(1124.87256f, 1731.99768f, -288f), Angles = new Vector3(0, 44.586792f, 0), Mins = new Vector3(-22.2315254f, -22.2315254f, 0), Maxs = new Vector3(22.2315254f, 22.2315254f, 44.78125f) },
            new() { Index = 4240, Solid = Solid.Bsp, Origin = new Vector3(910.799988f, 2628f, -302.399994f), Mins = new Vector3(-15.921875f, -15.515625f, 0), Maxs = new Vector3(15.921875f, 15.515625f, 44.78125f) },
        };

        Tally Run(ModelCollisionCache? cache, out int hitBarrel)
        {
            var engine = new EngineServices(world);
            var provider = engine.EntityTable;
            provider.MeshModels = cache;
            foreach (Entity pose in neighbours.Prepend(yawed).Prepend(tumbled))
            {
                var e = provider.Spawn();
                e.Solid = Solid.Bsp;
                e.Angles = pose.Angles;
                provider.SetOrigin(e, pose.Origin);
                if (cache is null)
                    provider.SetSize(e, pose.Mins, pose.Maxs);
                else
                    provider.SetModel(e, "models/containers/barrel01.md3");
            }
            var service = engine.TraceImpl;
            var mover = new Entity();
            Tally tally = new();
            hitBarrel = 0;
            foreach (Golden g in traces)
            {
                mover.DpHitContentsMask = BspLegacyWorld.ContentsToEngine(g.Mask);
                TraceResult t = service.TraceExtended(g.Start, g.Mins, g.Maxs, g.End, MoveFilter.Normal, mover, g.Extend, out _);
                // Vortex recompiled the level. Only the original BSP can answer for world surfaces
                // and whether a move started inside them. Compare barrel endpoints on either build,
                // including unexpected barrel hits, so a change in the shape cannot hide a miss.
                if (reference || g.HitEntity > 0 || t.Ent is not null)
                    tally.Add(g, t.Fraction, t.EndPos, t.StartSolid, t.AllSolid, compareFlags: reference);
                if (t.Ent is not null) hitBarrel++;
            }
            return tally;
        }

        Tally asMesh = Run(models, out int meshHits), asBox = Run(null, out _);
        _output.WriteLine($"as its mesh: {asMesh}; {meshHits} of the traces end on a barrel");
        _output.WriteLine($"as its box:  {asBox}");
        Assert.True(meshHits > 100, $"only {meshHits} traces met a barrel");
        Assert.True(asMesh.Differ == 0, asMesh.ToString());
        // and the box is not the answer: this is what the mesh is for
        Assert.True(asBox.Differ > 100, asBox.ToString());
    }

    /// <summary>
    /// What each option costs: building the world, the memory it holds, and a trace through it - a player
    /// box moved a few units, and a long line - on the stock map with the most curved floor. A
    /// measurement (run it in Release); it asserts nothing but that the worlds build.
    /// </summary>
    [Theory]
    [InlineData("vorix")]
    [InlineData("catharsis")]
    public void What_the_options_cost(string map)
    {
        if (!ServerTestRig.HaveData) return;
        using SvEnvironment env = new(TestPaths.BaseData, writeRoot: null);
        byte[] file = env.Files.ReadBytes($"maps/{map}.bsp");
        BspData bsp = BspReader.Read(file);
        // where things are: the map's own entities, lifted off the floor
        List<Vector3> seeds = new();
        foreach (var e in bsp.Entities)
        {
            if (!e.TryGetValue("origin", out string? origin) || origin is null) continue;
            string[] p = origin.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length == 3 && float.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) && float.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y)
                && float.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float z))
                seeds.Add(new Vector3(x, y, z + 25));
        }
        Assert.True(seeds.Count > 8);
        Random random = new(1);
        const int n = 20000;
        Vector3[] starts = new Vector3[n], shortEnds = new Vector3[n], longEnds = new Vector3[n];
        for (int i = 0; i < n; i++)
        {
            starts[i] = seeds[random.Next(seeds.Count)] + new Vector3(random.Next(-32, 32), random.Next(-32, 32), random.Next(0, 16));
            shortEnds[i] = starts[i] + new Vector3(random.Next(-8, 9), random.Next(-8, 9), random.Next(-8, 9));
            longEnds[i] = seeds[random.Next(seeds.Count)] + new Vector3(0, 0, 20);
        }
        Vector3 mins = new(-16, -16, -24), maxs = new(16, 16, 45);
        _output.WriteLine($"== {map}: {n} traces a figure, {(Debugger.IsAttached ? "debugger attached" : "no debugger")}, " +
#if DEBUG
            "DEBUG build (the figures are for comparing rows, not for quoting)");
#else
            "Release build");
#endif
        foreach (Config config in Configs)
        {
            long before = GC.GetTotalMemory(true);
            Stopwatch build = Stopwatch.StartNew();
            CollisionWorld world = BspCollisionBuilder.Build(bsp, null, config.Options).World;
            _ = world.Bih;   // built on first use
            build.Stop();
            long held = GC.GetTotalMemory(true) - before;
            var service = new TraceService(world);
            var mover = new Entity { Solid = Solid.SlideBox };
            double Time(Func<int, TraceResult> trace, out double sum)
            {
                // the best of four passes: the first run before the runtime has finished optimising the code
                double best = double.MaxValue;
                sum = 0;
                for (int pass = 0; pass < 4; pass++)
                {
                    sum = 0;
                    Stopwatch sw = Stopwatch.StartNew();
                    for (int i = 0; i < n; i++) sum += trace(i).Fraction;
                    best = Math.Min(best, sw.Elapsed.TotalMilliseconds * 1e6 / n);
                }
                return best;
            }
            double box = Time(i => service.Trace(starts[i], mins, maxs, shortEnds[i], MoveFilter.WorldOnly, mover), out double s1);
            double line = Time(i => service.Trace(starts[i], Vector3.Zero, Vector3.Zero, longEnds[i], MoveFilter.WorldOnly, mover), out double s2);
            double longBox = Time(i => service.Trace(starts[i], mins, maxs, longEnds[i], MoveFilter.WorldOnly, mover), out double s3);
            _output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {config.Name,-44} build {build.Elapsed.TotalMilliseconds,5:0} ms, {held / (1024.0 * 1024.0),6:0.0} MB, {world.Brushes.Count,6} brushes ({world.Brushes.Count(b => b.IsTriangle)} triangles); ")
                + string.Create(CultureInfo.InvariantCulture, $"short player box {box,6:0} ns, long line {line,7:0} ns, long player box {longBox,7:0} ns  (sums {s1:0.0} {s2:0.0} {s3:0.0})"));
            GC.KeepAlive(world);
        }
    }

    private static QcVector Q(Vector3 v) => new(v.X, v.Y, v.Z);
}
