using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using VortexArena.Tools.WebSpike.PredictionFixture;

namespace VortexArena.Tools.WebSpike.PredictionWasm;

public static partial class WasmEntry
{
    public static int Main()
    {
        // Warm-up pass then measured pass so interpreter/AOT timings exclude first-call startup.
        _ = PredictionFixtureRunner.RunAll();
        var report = PredictionFixtureRunner.RunAll();
        string json = PredictionFixtureRunner.Serialize(report);
        Console.WriteLine("PREDICTION_WASM_JSON_BEGIN");
        Console.WriteLine(json);
        Console.WriteLine("PREDICTION_WASM_JSON_END");
        return 0;
    }

    [SupportedOSPlatform("browser")]
    [JSExport]
    public static string RunPredictionFixtureJson()
    {
        _ = PredictionFixtureRunner.RunAll();
        var report = PredictionFixtureRunner.RunAll();
        return PredictionFixtureRunner.Serialize(report);
    }
}
