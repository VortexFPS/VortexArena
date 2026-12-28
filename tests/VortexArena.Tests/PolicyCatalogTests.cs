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
            WritePolicy(Path.Combine(dir, "policy.vxpw"));
            WritePolicy(Path.Combine(dir, "stage6-best.vxpw"));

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

    [Fact]
    public void AutoBest_SkipsCorruptAndIncompatiblePoliciesThenRanksRecurrentBeforeLegacy()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            string root = temp.FullName;
            foreach (var (name, score) in new[] { ("classic-v1", .99), ("best-v2", .91), ("old-v2", .83),
                         ("stale", .96), ("corrupt", .97), ("bad-meta", .93) })
            {
                WriteRun(root, name, score, 4);
                string path = Path.Combine(root, name, "policy.vxpw");
                if (name != "classic-v1") WritePolicy(path, recurrent: true, wrongSize: name == "stale");
                if (name == "corrupt")
                {
                    using var file = File.OpenWrite(path);
                    file.SetLength(24);
                }
                if (name == "bad-meta") File.WriteAllText(Path.Combine(root, name, "state.json"), "{");
            }

            var rows = PolicyCatalog.Scan([root, root]);
            Assert.Equal(new[] { "best-v2", "old-v2", "bad-meta", "classic-v1" }, rows.Select(p => p.Run));
            var best = PolicyCatalog.Best([root]);
            Assert.Equal(rows[0], best.Entry);
            Assert.Equal(2, best.Network!.FileVersion);
            Assert.Equal(best.Network.ParameterCount, rows[0].Parameters);
            Assert.Equal("v2  GRU-32", rows[0].Architecture);
            Assert.Equal(1, rows[^1].Version);
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void BundledModel_IsDiscoverableFromTestOutputAndCanBePinned()
    {
        string path = PolicyCatalog.ResolvePath(NeuralBotService.DefaultWeightsPath);
        Assert.True(Path.IsPathFullyQualified(path));
        Assert.Contains(Path.GetDirectoryName(path)!, PolicyCatalog.DefaultRoots());
        var entry = Assert.Single(PolicyCatalog.Scan([Path.GetDirectoryName(path)!]), e => e.Path == path);
        Assert.True(entry.Bundled);
        Assert.Contains("Wave 10 GRU-128", entry.DisplayName);
        Assert.Equal(689303, entry.Parameters);
        Assert.Equal(0.8925, entry.ArrivalRate);
        var service = new NeuralBotService();
        Assert.True(service.LoadWeights(NeuralBotService.DefaultWeightsPath));
        Assert.Equal(path, service.LoadedWeightsPath);
        Assert.Equal(entry.Label, service.Network!.Label);
        Assert.True(service.LoadWeights("BEST"));
        Assert.Equal(PolicyCatalog.Best().Entry!.Path, service.LoadedWeightsPath);
    }

    private static void WritePolicy(string path, bool recurrent = false, bool wrongSize = false)
    {
        if (recurrent && wrongSize)
        {
            // v2 constructors enforce strict supported contracts (322/576/608); write a valid v2 header
            // and patch its input_size field on disk to simulate an incompatible stale v2 artifact.
            PolicyNetwork valid = PolicyNetwork.CreateUntrainedRecurrent(
                NeuralObservation.Size, ActionSpace.Size, label: "stale");
            using var ms = new MemoryStream();
            valid.Write(ms);
            byte[] bytes = ms.ToArray();
            // v2 layout: magic(4) + version(4) + 7bitlen(1) + "stale"(5) + fingerprint(8) = offset 22.
            BitConverter.TryWriteBytes(bytes.AsSpan(22, 4), NeuralObservation.Size - 1);
            File.WriteAllBytes(path, bytes);
            return;
        }
        int size = NeuralObservation.Size - (wrongSize ? 1 : 0);
        PolicyNetwork net = recurrent ? PolicyNetwork.CreateUntrainedRecurrent(size, ActionSpace.Size)
            : PolicyNetwork.CreateUntrained(size, ActionSpace.Size);
        using var fs = File.Create(path);
        net.Write(fs);
    }

    private static void WriteRun(string root, string name, double rate, double seconds)
    {
        string dir = Path.Combine(root, name);
        Directory.CreateDirectory(dir);
        WritePolicy(Path.Combine(dir, "policy.vxpw"));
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
