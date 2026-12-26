using System.Globalization;
using System.Text.Json;
using VortexArena.Tools.WebSpike.PredictionFixture;

namespace VortexArena.Tools.WebSpike.PredictionDesktop;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length >= 3 && args[0] == "--compare")
        {
            var desktop = PredictionFixtureRunner.Deserialize(File.ReadAllText(args[1]));
            var wasm = PredictionFixtureRunner.Deserialize(File.ReadAllText(args[2]));
            var summary = PredictionFixtureRunner.Compare(desktop, wasm);
            Console.WriteLine(PredictionFixtureRunner.Serialize(summary));
            Console.Error.WriteLine($"Desktop: {desktop.Runtime} ({desktop.Architecture}) digest={desktop.CombinedDigestHex}");
            Console.Error.WriteLine($"Wasm:    {wasm.Runtime} ({wasm.Architecture}) digest={wasm.CombinedDigestHex}");
            foreach (var (ds, ws) in desktop.Scenarios.Zip(wasm.Scenarios))
            {
                Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  {ds.Name,-16} desktop={ds.DigestHex} ({ds.MedianTickUs:F1} us med / {ds.P95TickUs:F1} us p95) | wasm={ws.DigestHex} ({ws.MedianTickUs:F1} us med / {ws.P95TickUs:F1} us p95) | match={ds.DigestHex == ws.DigestHex}"));
            }
            if (summary.BitIdentical)
            {
                Console.Error.WriteLine($"RESULT: BIT-IDENTICAL ({summary.TicksCompared} ticks, {summary.FloatFieldsCompared} float fields, {summary.IntBoolFieldsCompared} int/bool fields, 0 mismatches)");
                return 0;
            }
            Console.Error.WriteLine($"RESULT: DIVERGED ({summary.TotalFieldMismatches} field mismatches, max ULP={summary.MaxFloatUlpDelta})");
            if (summary.FirstMismatch is { } m)
                Console.Error.WriteLine($"  FIRST MISMATCH: scenario={m.Scenario} tick={m.Tick} field={m.Field} desktop={m.DesktopValue} wasm={m.WasmValue} ulp={m.UlpDelta}");
            return 2;
        }

        string? outPath = null;
        for (int i = 0; i + 1 < args.Length; i++)
            if (args[i] == "--out") outPath = args[i + 1];

        // Warm-up run so timing reflects steady-state JIT rather than tier-0 cold compile.
        _ = PredictionFixtureRunner.RunAll();
        var report = PredictionFixtureRunner.RunAll();
        string json = PredictionFixtureRunner.Serialize(report);

        if (outPath is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
            File.WriteAllText(outPath, json);
            Console.Error.WriteLine($"Wrote desktop prediction trace to {outPath} (combined digest {report.CombinedDigestHex})");
        }
        else
        {
            Console.WriteLine(json);
        }
        return 0;
    }
}
