using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace VortexArena.Server.Bot.Neural;

/// <summary>
/// Discovers game-loadable policies and attaches the trainer's run/evaluation metadata to them.
/// The trainer deliberately writes plain JSON beside every <c>.vxpw</c>, so the game can browse runs
/// without importing Python, torch, or a second database.
/// </summary>
public static class PolicyCatalog
{
    public sealed record Entry(
        string Path, string Run, string Artifact, int Stage, long StageSteps, int Update,
        double? ArrivalRate, double? MeanArrivalSeconds, string Phase, DateTime ModifiedUtc,
        double? KeeperRate = null, int Version = 0, int GruSize = 0, long Parameters = 0, string Label = "")
    {
        public bool Bundled => Path.EndsWith("/data/neural/policy.vxpw".Replace('/', System.IO.Path.DirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);
        private string? BundledWaveTitle
        {
            get
            {
                if (!Bundled || !Label.StartsWith("wave", StringComparison.OrdinalIgnoreCase)) return null;
                int dash = Label.IndexOf('-');
                if (dash <= 4) return null;
                ReadOnlySpan<char> num = Label.AsSpan(4, dash - 4);
                for (int i = 0; i < num.Length; i++)
                    if (!char.IsAsciiDigit(num[i])) return null;
                return $"Wave {num}";
            }
        }
        public string DisplayName => BundledWaveTitle is { } wave ? $"{wave} GRU-{GruSize}  (bundled)" : $"{Run} / {Artifact}";
        public string ListName => BundledWaveTitle is { } wave ? $"{wave} (bundled)" : DisplayName;
        public string Architecture => Version == 2 ? $"v2  GRU-{GruSize}" : "v1  MLP";
    }

    private static readonly StringComparer Paths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Game host's mounted loose content folder, including explicit --data overrides.</summary>
    public static string? DataRoot { get; set; }

    private static IEnumerable<string> Ancestors()
    {
        foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            for (var at = new DirectoryInfo(start); at is not null; at = at.Parent)
                yield return at.FullName;
    }

    /// <summary>Include loose game content and training runs beside the project or exported host.</summary>
    public static IReadOnlyList<string> DefaultRoots()
    {
        var roots = new HashSet<string>(Paths);
        string? configured = Environment.GetEnvironmentVariable("VORTEX_POLICY_ROOT");
        if (!string.IsNullOrWhiteSpace(configured) && Directory.Exists(configured))
            roots.Add(Path.GetFullPath(configured));
        if (DataRoot is { } data)
        {
            roots.Add(Path.Combine(data, "neural"));
            roots.Add(Path.GetFullPath(Path.Combine(data, "..", "runs")));
        }
        foreach (string dir in Ancestors())
        {
            roots.Add(Path.Combine(dir, "data", "neural"));
            roots.Add(Path.Combine(dir, "runs"));
        }
        return roots.Where(Directory.Exists).ToArray();
    }

    public static bool IsAuto(string path) => string.IsNullOrWhiteSpace(path)
        || path.Equals("auto", StringComparison.OrdinalIgnoreCase)
        || path.Equals("best", StringComparison.OrdinalIgnoreCase);

    public static string ResolvePath(string path)
    {
        if (Path.IsPathRooted(path)) return File.Exists(path) ? Path.GetFullPath(path) : path;
        if (DataRoot is { } data && path.Replace('\\', '/').StartsWith("data/", StringComparison.OrdinalIgnoreCase))
        {
            string mounted = Path.Combine(data, path[5..]);
            if (File.Exists(mounted)) return Path.GetFullPath(mounted);
        }
        foreach (string dir in Ancestors())
        {
            string candidate = Path.Combine(dir, path);
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        return path;
    }

    public static PolicyNetwork? LoadCompatible(string path, out string? error)
    {
        PolicyNetwork? net = PolicyNetwork.Load(path, out error);
        if (net is null) return null;
        if (NeuralLayoutDescriptor.IsSupportedPolicyShape(net)) return net;
        error = $"{path} is {net.InputSize}x{net.OutputSize} (fp 0x{net.LayoutFingerprint:x16}), this build supports " +
            $"{NeuralObservation.Size}x{ActionSpace.Size}, {NeuralObservation.V2Size}x{ActionSpace.Size}, or legacy {NeuralObservation.LegacySize}x{ActionSpace.Size} — refusing to load";
        return null;
    }

    // Read only the header for ranking. The game stops at the first fully validated candidate, while
    // the model picker enumerates the whole list off-thread and keeps only the small descriptions.
    public static IReadOnlyList<Entry> Scan(IEnumerable<string>? roots = null)
        => Compatible(roots).Select(pair => pair.Entry).ToArray();

    public static (Entry? Entry, PolicyNetwork? Network) Best(IEnumerable<string>? roots = null)
        => Compatible(roots).FirstOrDefault();

    private static IEnumerable<(Entry Entry, PolicyNetwork Network)> Compatible(IEnumerable<string>? roots)
    {
        var found = new Dictionary<string, Entry>(Paths);
        var metadata = new Dictionary<string, RunMeta>(Paths);
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (string root in roots ?? DefaultRoots())
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (string file in Directory.EnumerateFiles(root, "*.vxpw", options))
                {
                    try
                    {
                        var info = new FileInfo(file);
                        if (found.ContainsKey(info.FullName) || info.Length < 8) continue;
                        using var reader = new BinaryReader(File.OpenRead(file));
                        reader.ReadUInt32(); // PolicyNetwork.Read checks magic and v2 fingerprint below.
                        int version = reader.ReadInt32();
                        if (version is not (PolicyNetwork.Version1 or PolicyNetwork.Version2)) continue;
                        string dir = info.DirectoryName!;
                        if (!metadata.TryGetValue(dir, out RunMeta? meta))
                        {
                            // Partial/malformed trainer metadata must not hide otherwise usable weights.
                            try { meta = ReadMeta(dir); }
                            catch (Exception e) when (e is JsonException or InvalidOperationException or IOException
                                or UnauthorizedAccessException) { meta = new RunMeta(); }
                            metadata[dir] = meta;
                        }
                        string artifact = Path.GetFileNameWithoutExtension(file);
                        bool best = artifact.Contains("best", StringComparison.OrdinalIgnoreCase);
                        double? rate = best ? meta.KeeperRate ?? meta.BestRate
                            : meta.LastRate ?? meta.KeeperRate ?? meta.BestRate;
                        double? time = best ? meta.BestTime
                            : meta.StateHasLastRate ? meta.LastTime : meta.LastTime ?? meta.BestTime;
                        found[info.FullName] = new Entry(info.FullName, meta.Run ?? new DirectoryInfo(dir).Name,
                            artifact, meta.Stage, meta.StageSteps, meta.Update, rate is >= 0 and <= 1 ? rate : null,
                            time is >= 0 ? time : null, meta.Phase ?? "", info.LastWriteTimeUtc, meta.KeeperRate, version);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        foreach (Entry entry in found.Values.OrderByDescending(e => e.Version)
            .ThenByDescending(e => e.ArrivalRate ?? -1d)
            .ThenBy(e => e.MeanArrivalSeconds ?? double.MaxValue)
            .ThenByDescending(e => e.ModifiedUtc)
            .ThenBy(e => e.Path, Paths))
        {
            if (LoadCompatible(entry.Path, out _) is not { } net) continue;
            yield return (entry with { Version = net.FileVersion, GruSize = net.GruHiddenSize,
                Parameters = net.ParameterCount, Label = net.Label }, net);
        }
    }

    private sealed class RunMeta
    {
        public string? Run, Phase;
        public int Stage, Update;
        public long StageSteps;
        public double? BestRate, KeeperRate, BestTime, LastRate, LastTime;
        public bool StateHasLastRate;
        public DateTimeOffset? StateUpdatedAt;
    }

    private static bool IsFinalStatePhase(string? phase)
    {
        if (string.IsNullOrWhiteSpace(phase)) return false;
        return phase.Equals("completed", StringComparison.OrdinalIgnoreCase)
            || phase.Equals("done", StringComparison.OrdinalIgnoreCase)
            || phase.Equals("finished", StringComparison.OrdinalIgnoreCase)
            || phase.Equals("evaluated", StringComparison.OrdinalIgnoreCase)
            || phase.Equals("paused", StringComparison.OrdinalIgnoreCase)
            || phase.StartsWith("stopped", StringComparison.OrdinalIgnoreCase);
    }

    private static RunMeta ReadMeta(string dir)
    {
        var m = new RunMeta();
        string state = Path.Combine(dir, "state.json");
        if (File.Exists(state))
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(state));
            JsonElement r = doc.RootElement;
            m.Run = String(r, "run");
            m.Phase = String(r, "phase");
            m.Stage = Int(r, "stage");
            m.Update = Int(r, "update");
            m.StageSteps = Long(r, "stage_steps");
            m.BestRate = Double(r, "best_rate");
            m.KeeperRate = Double(r, "keeper_rate");
            m.BestTime = Double(r, "best_time");
            m.LastRate = Double(r, "last_rate");
            m.LastTime = Double(r, "last_time");
            m.StateHasLastRate = m.LastRate.HasValue;
            m.StateUpdatedAt = Timestamp(r, "updated_at");
        }

        // The append-only events file records intermediate eval_completed rows (including completion time),
        // while final end-of-stage evals update state.json directly. Only let an eval_completed row override
        // state.json's last_rate when it is NOT demonstrably older than state.json.
        string events = Path.Combine(dir, "events.jsonl");
        if (File.Exists(events))
        {
            foreach (string line in File.ReadLines(events))
            {
                if (!line.Contains("\"eval_completed\"", StringComparison.Ordinal)) continue;
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(line);
                    JsonElement r = doc.RootElement;
                    double? evRate = Double(r, "arrival_rate");
                    double? evTime = Double(r, "mean_arrival_seconds");
                    int? evUpdate = NullableInt(r, "update") ?? NullableInt(r, "completed_update");
                    int? evStage = NullableInt(r, "stage");
                    DateTimeOffset? evAt = Timestamp(r, "at") ?? Timestamp(r, "ts") ?? Timestamp(r, "timestamp");

                    bool olderThanState = m.StateHasLastRate && (
                        (evUpdate.HasValue && m.Update > 0 && evUpdate.Value < m.Update)
                        || (evStage.HasValue && m.Stage > 0 && evStage.Value < m.Stage)
                        || (evAt.HasValue && m.StateUpdatedAt.HasValue && evAt.Value < m.StateUpdatedAt.Value)
                        || (IsFinalStatePhase(m.Phase) && (!evUpdate.HasValue || evUpdate.Value <= m.Update)));

                    if (!olderThanState)
                    {
                        m.LastRate = evRate ?? m.LastRate;
                        m.LastTime = evTime ?? m.LastTime;
                    }
                    else if (!m.LastTime.HasValue && evTime.HasValue
                        && evRate.HasValue && m.LastRate.HasValue
                        && Math.Abs(evRate.Value - m.LastRate.Value) < 1e-4)
                    {
                        m.LastTime = evTime;
                    }
                }
                catch (JsonException) { }
            }
        }
        return m;
    }

    private static string? String(JsonElement e, string name)
        => e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static int Int(JsonElement e, string name)
        => e.TryGetProperty(name, out JsonElement v) && v.TryGetInt32(out int n) ? n : 0;
    private static int? NullableInt(JsonElement e, string name)
        => e.TryGetProperty(name, out JsonElement v) && v.TryGetInt32(out int n) ? n : null;
    private static long Long(JsonElement e, string name)
        => e.TryGetProperty(name, out JsonElement v) && v.TryGetInt64(out long n) ? n : 0;
    private static double? Double(JsonElement e, string name)
        => e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number
            && v.TryGetDouble(out double n) && double.IsFinite(n) ? n : null;
    private static DateTimeOffset? Timestamp(JsonElement e, string name)
    {
        string? raw = String(e, name);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset dto)
            ? dto
            : null;
    }
}
