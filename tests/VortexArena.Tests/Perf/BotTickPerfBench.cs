using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Gameplay;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vfs;
using VortexArena.Formats.Vmap;
using VortexArena.Server;
using Xunit;
using Xunit.Abstractions;

namespace VortexArena.Tests;

/// <summary>
/// Bot-load server-tick benchmark — the deterministic harness for the "NetGame hitches with bots, GameDemo
/// doesn't" investigation. GameDemo runs ONE local player and no server; NetGame runs the full headless
/// <see cref="GameWorld"/> tick INCLUDING the bot AI (A* pathfinding + per-tick havocbot think), which is the
/// suspect. This boots a real world on a map, adds N brained bots, lets them spawn + roam, then times
/// <see cref="GameWorld.Frame"/> across many configured server ticks — reporting not just the average but the
/// <b>p99 and MAX</b> tick (a hitch IS the worst tick — a single A* replan or GC pause — not the mean) plus the
/// <see cref="Prof"/> per-scope breakdown of the worst tick, so it attributes the spike.
///
/// <para>Parameterised by env vars so it doubles as an experiment harness — change something, re-run, compare:
/// <c>VA_BOTS</c> (default 6), <c>VA_MAP</c> (stormkeep), <c>VA_TICKS</c> (72*30). Run:
/// <c>VA_BOTS=8 dotnet test tests/VortexArena.Tests --filter BotTickPerfBench -l "console;verbosity=detailed"</c>.
/// <c>VA_VMAP</c> selects a local playable document instead of the BSP. <c>VA_ROUTE=script</c> drives
/// repeatable movement inputs through the bot command queue with damage disabled. Set <c>VA_EXPECT_PATH</c>
/// to the first control's reported hash to assert identical trajectories on a second run with the same
/// <c>VA_SEED</c> and tick count. Leave <c>VA_ROUTE</c> unset to measure live AI and combat, whose
/// decisions can vary between trials.
/// Skips without the content checkout (<c>VA_DATA_DIR</c> overrides the path).</para>
/// </summary>
[Collection("GlobalState")]
public class BotTickPerfBench
{
    private static readonly string DataDir = TestPaths.Data;
    private static int BotCount =>
        int.TryParse(Environment.GetEnvironmentVariable("VA_BOTS"), out int n) ? n : 6;
    private static int BenchTicks =>
        int.TryParse(Environment.GetEnvironmentVariable("VA_TICKS"), out int n) ? n : 72 * 30;

    private readonly ITestOutputHelper _out;
    public BotTickPerfBench(ITestOutputHelper output) => _out = output;

    [Fact]
    public void Benchmark_BotServerTick()
    {
        if (!Directory.Exists(DataDir)) { _out.WriteLine("content dir missing — skipped"); return; }
        void Line(string s) => _out.WriteLine(s);

        // --- build the world exactly like the live listen server (NetGame.StartListenServer) ---
        using var vfs = new VirtualFileSystem();
        Assert.True(vfs.MountContentRoot(DataDir));
        string? vmap = Environment.GetEnvironmentVariable("VA_VMAP");
        string map = Environment.GetEnvironmentVariable("VA_MAP") ??
            (string.IsNullOrEmpty(vmap) ? "stormkeep" : Path.GetFileNameWithoutExtension(vmap));
        bool scripted = Environment.GetEnvironmentVariable("VA_ROUTE") == "script";
        string? expectedPath = Environment.GetEnvironmentVariable("VA_EXPECT_PATH");
        int seed = int.TryParse(Environment.GetEnvironmentVariable("VA_SEED"), out var supplied) ? supplied : 0x5eed;
        GameWorld world;
        if (!string.IsNullOrEmpty(vmap))
        {
            var doc = VmapPackage.Read(vmap);
            bool teamSpawns = doc.Entities.Any(e => e.ClassName.StartsWith("info_player_", StringComparison.Ordinal)
                && e.Fields.TryGetValue("team", out var team) && ParseF(team) != 0);
            var dropped = MapEntityFilter.DroppedSubmodels(doc, new("dm", false, teamSpawns));
            var built = VmapCollisionBuilder.Build(doc, dropped);
            world = new GameWorld(built.World, EntityDict.FromVmapDocument(doc))
                { MapName = map, BrushModels = built.Submodels };
        }
        else
        {
            string bspPath = $"maps/{map}.bsp";
            if (!vfs.Exists(bspPath)) return;
            BspData bsp = BspReader.Read(vfs.ReadBytes(bspPath));
            var built = BspCollisionBuilder.Build(bsp);
            world = new GameWorld(built.World, BuildEntityDicts(bsp))
                { MapName = map, BrushModels = built.Submodels, MapBsp = bsp, Pvs = new BspPvs(bsp) };
        }
        SpawnSystem.Reseed(seed);
        world.ConfigReader = path => vfs.Exists(path) ? vfs.ReadText(path) : null;
        world.Boot("dm");
        world.Bots.SetBotSeed(seed);
        world.Services.Cvars.Set("sv_spectate", "0");
        // bot_join_empty 1 keeps bots on a human-less server (else fixcount trims them); bot_number is the target.
        world.Services.Cvars.Set("bot_join_empty", "1");
        world.Services.Cvars.Set("bot_number", BotCount.ToString(CultureInfo.InvariantCulture));
        world.Services.Cvars.Set("skill", "5");

        float dt = world.Simulation.TickSeconds;
        int warmup = (int)MathF.Ceiling(14 / dt);
        int ticks = BenchTicks;
        Assert.True(ticks > 0);
        if (scripted)
        {
            // Script playback samples exactly once per server tick. Personality
            // variance otherwise changes the cadence of button and aim changes.
            world.Services.Cvars.Set("bot_ai_thinkinterval", "0.01");
            // Environmental damage injects random view shake and respawns.
            // Keep the input-only control alive. Live AI trials retain damage.
            world.Services.Cvars.Set("bot_god", "1");
            world.Commands.Execute($"sv_cmd bot_cmd setbots {BotCount}");
            Assert.Equal(BotCount, world.Bots.Brains.Count);
            world.Commands.Execute("sv_cmd bot_cmd all resetaim");
            void Queue(string command) => world.Commands.Execute($"sv_cmd bot_cmd all {command}");
            for (int i = 0; i < (ticks + warmup) * dt / .8f + 2; ++i)
            {
                Queue("presskey forward");
                Queue(i % 2 == 0 ? "presskey left" : "presskey right");
                Queue(i % 3 == 0 ? "aim 80 0 0.30" : "aim -47 0 0.30");
                Queue("presskey jump");
                Queue("wait 0.16");
                Queue("releasekey all");
                Queue("presskey forward");
                Queue("wait 0.64");
            }
        }

        // Let the live fixcount fill the roster (one bot/frame after the 2.5 s sentinel), then spawn, path, and
        // start roaming + fighting so the measured window is representative of live play (and JIT-warm). ~14 s.
        for (int t = 0; t < warmup; t++) world.Frame(dt);

        Assert.Equal(BotCount, world.Clients.BotCount);
        Line($"=== bot server-tick bench: map={map}, vmap={vmap}, bots={world.Clients.BotCount}, ticks={BenchTicks}, seed={seed}, scripted={scripted} ===");

        // --- measure ---
        var tickMs = new double[ticks];
        var totals = new Dictionary<string, double>();
        var allocTotals = new Dictionary<string, double>();
        var frameScopes = new Dictionary<string, double>();
        var frameCounters = new Dictionary<string, double>();
        var frameAlloc = new Dictionary<string, double>();
        Dictionary<string, double>? worstScopes = null;
        double worstMs = 0;

        ulong path = 14695981039346656037;
        void Hash(float value) => path = unchecked((path ^ BitConverter.SingleToUInt32Bits(value)) * 1099511628211);
        long alloc0 = GC.GetAllocatedBytesForCurrentThread();
        int g0a = GC.CollectionCount(0), g1a = GC.CollectionCount(1), g2a = GC.CollectionCount(2);

        using var profile = new ProfileWindow();
        Prof.SnapshotAndReset(frameScopes, frameCounters, frameAlloc);
        for (int t = 0; t < ticks; t++)
        {
            long start = Stopwatch.GetTimestamp();
            world.Frame(dt);
            double ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            tickMs[t] = ms;
            for (int i = 0; i < world.Bots.Brains.Count; ++i)
            {
                var p = world.Bots.Brains[i].Bot.Origin;
                Hash(p.X); Hash(p.Y); Hash(p.Z);
            }

            Prof.SnapshotAndReset(frameScopes, frameCounters, frameAlloc);
            foreach (KeyValuePair<string, double> kv in frameScopes)
                totals[kv.Key] = (totals.TryGetValue(kv.Key, out double v) ? v : 0.0) + kv.Value;
            foreach (KeyValuePair<string, double> kv in frameAlloc)
                allocTotals[kv.Key] = (allocTotals.TryGetValue(kv.Key, out double v) ? v : 0.0) + kv.Value;
            if (ms > worstMs) { worstMs = ms; worstScopes = new Dictionary<string, double>(frameScopes); }
        }
        long allocBytes = GC.GetAllocatedBytesForCurrentThread() - alloc0;
        int dg0 = GC.CollectionCount(0) - g0a, dg1 = GC.CollectionCount(1) - g1a, dg2 = GC.CollectionCount(2) - g2a;

        Line($"path hash: {path:x16}");
        if (!string.IsNullOrWhiteSpace(expectedPath))
            Assert.Equal(expectedPath, path.ToString("x16", CultureInfo.InvariantCulture), ignoreCase: true);
        var sorted = (double[])tickMs.Clone();
        Array.Sort(sorted);
        double med = sorted[ticks / 2];
        double p99 = sorted[Math.Min(ticks - 1, (int)(ticks * 0.99))];
        double max = sorted[ticks - 1];
        double budget = 1000.0 * dt;
        int overBudget = tickMs.Count(m => m > budget);

        Line($"per-tick: med {med:F3}ms  p99 {p99:F3}ms  MAX {max:F3}ms  ({1/dt:F1} Hz budget {budget:F2}ms; " +
             $"{overBudget}/{ticks} ticks over budget = {overBudget / (double)ticks:P1})");
        Line($"alloc: {allocBytes / (double)ticks:F0} B/tick, {allocBytes / 1024.0 / 1024.0:F1} MB over {ticks} ticks " +
             $"| GC gen0+{dg0} gen1+{dg1} gen2+{dg2}");
        Line($"top scopes (avg ms/tick): {Top(totals, ticks, 32)}");
        Line($"top alloc scopes (avg B/tick): {TopBytes(allocTotals, ticks, 10)}");
        if (worstScopes is not null)
            Line($"WORST tick ({worstMs:F2}ms) attribution: {Top(worstScopes, 1, 10)}");
        Line("Timing is informational. Compare repeated runs on the same host and check GC counts alongside maxima.");
    }

    private sealed class ProfileWindow : IDisposable
    {
        private readonly bool _previous = Prof.Enabled;
        public ProfileWindow() => Prof.Enabled = true;
        public void Dispose() => Prof.Enabled = _previous;
    }

    private static string Top(Dictionary<string, double> d, int divisor, int k)
        => string.Join(", ", d.OrderByDescending(kv => kv.Value).Take(k)
            .Where(kv => kv.Value / divisor > 0.0005)
            .Select(kv => $"{kv.Key} {kv.Value / divisor:F3}"));

    private static string TopBytes(Dictionary<string, double> d, int divisor, int k)
        => string.Join(", ", d.OrderByDescending(kv => kv.Value).Take(k)
            .Where(kv => kv.Value / divisor > 8)
            .Select(kv => $"{kv.Key} {kv.Value / divisor:F0}B"));

    // --- test-side mirror of game/net/NetGame.BuildEntityDicts (game/ is not visible to tests) ---
    private static List<EntityDict> BuildEntityDicts(BspData bsp)
    {
        var list = new List<EntityDict>(bsp.Entities.Count);
        foreach (IReadOnlyDictionary<string, string> dict in bsp.Entities)
        {
            if (!dict.TryGetValue("classname", out string? cls) || string.IsNullOrEmpty(cls))
                continue;
            var ed = new EntityDict { ClassName = cls, Origin = ParseVec(dict, "origin"), Angles = ParseVec(dict, "angles") };
            foreach (KeyValuePair<string, string> kv in dict)
                ed.Fields[kv.Key] = kv.Value;
            list.Add(ed);
        }
        return list;
    }

    private static Vector3 ParseVec(IReadOnlyDictionary<string, string> f, string key)
    {
        if (!f.TryGetValue(key, out string? s) || string.IsNullOrWhiteSpace(s)) return Vector3.Zero;
        string[] p = s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return p.Length < 3 ? Vector3.Zero : new Vector3(ParseF(p[0]), ParseF(p[1]), ParseF(p[2]));
    }

    private static float ParseF(string s)
        => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : 0f;
}
