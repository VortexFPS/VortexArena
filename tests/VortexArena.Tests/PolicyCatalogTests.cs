using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using VortexArena.Server.Bot.Neural;
using Xunit;

namespace VortexArena.Tests;

public sealed class PolicyCatalogTests
{
    [Fact]
    public void Scan_RanksPoliciesAndReadsLatestEvaluation()
    {
        string root = Path.Combine(Path.GetTempPath(), "va-policy-catalog-" + Guid.NewGuid().ToString("N"));
        try
        {
            WriteRun(root, "slow", 0.4, 8.0);
            WriteRun(root, "fast", 0.7, 5.0);
            var entries = PolicyCatalog.Scan(new[] { root });
            Assert.Equal(2, entries.Count);
            Assert.Equal("fast", entries[0].Run);
            Assert.Equal(0.7, entries[0].ArrivalRate);
            Assert.Equal(5.0, entries[0].MeanArrivalSeconds);
            Assert.Equal(3, entries[0].Stage);
            Assert.Equal(1234, entries[0].StageSteps);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Scan_DoesNotOverwriteFinalStateRateWithOlderIntermediateEvalAndPrefersKeeperRate()
    {
        string root = Path.Combine(Path.GetTempPath(), "va-policy-catalog-keeper-" + Guid.NewGuid().ToString("N"));
        try
        {
            string dir = Path.Combine(root, "run-final");
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, "policy.vxpw"), new byte[] { 0x56, 0x58, 0x50, 0x57 });
            File.WriteAllBytes(Path.Combine(dir, "stage6-best.vxpw"), new byte[] { 0x56, 0x58, 0x50, 0x57 });

            // Final end-of-stage state.json at update 200 (after intermediate eval_completed at update 160).
            File.WriteAllText(Path.Combine(dir, "state.json"), JsonSerializer.Serialize(new
            {
                run = "run-final",
                phase = "completed",
                stage = 6,
                stage_steps = 5000000,
                update = 200,
                best_rate = 0.86,
                keeper_rate = 0.83,
                best_time = 4.25,
                last_rate = 0.81,
                updated_at = "2026-12-24T12:00:00Z",
            }));
            File.WriteAllText(Path.Combine(dir, "events.jsonl"), JsonSerializer.Serialize(new
            {
                kind = "eval_completed",
                update = 160,
                completed_update = 162,
                at = "2026-12-24T11:00:00Z",
                arrival_rate = 0.62,
                mean_arrival_seconds = 7.9,
            }) + "\n");

            var entries = PolicyCatalog.Scan(new[] { root });
            Assert.Equal(2, entries.Count);

            PolicyCatalog.Entry best = entries.Single(e => e.Artifact == "stage6-best");
            PolicyCatalog.Entry rolling = entries.Single(e => e.Artifact == "policy");

            // stage6-best displays keeper_rate (0.83), not stale best_rate (0.86).
            Assert.Equal(0.83, best.ArrivalRate);
            Assert.Equal(0.83, best.KeeperRate);
            Assert.Equal(4.25, best.MeanArrivalSeconds);

            // Rolling policy keeps state.json final last_rate (0.81) rather than older intermediate eval (0.62).
            Assert.Equal(0.81, rolling.ArrivalRate);
            Assert.Equal(0.83, rolling.KeeperRate);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void WriteRun(string root, string name, double rate, double seconds)
    {
        string dir = Path.Combine(root, name);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "policy.vxpw"), new byte[] { 0x56, 0x58, 0x50, 0x57 });
        File.WriteAllText(Path.Combine(dir, "state.json"), JsonSerializer.Serialize(new
        {
            run = name, phase = "training", stage = 3, stage_steps = 1234, update = 9,
            best_rate = rate - 0.1, last_rate = rate - 0.05,
        }));
        File.WriteAllText(Path.Combine(dir, "events.jsonl"), JsonSerializer.Serialize(new
        {
            kind = "eval_completed", arrival_rate = rate, mean_arrival_seconds = seconds,
        }) + "\n");
    }
}
