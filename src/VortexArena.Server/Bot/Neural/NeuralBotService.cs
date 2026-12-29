using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Engine.Collision;

namespace VortexArena.Server.Bot.Neural;

/// <summary>
/// Server-wide owner of everything the neural bots share: the policy weights, the map's baked navigation
/// field, and the map feature list. One instance per <see cref="GameWorld"/>.
///
/// <para><b>Failure is always a fallback, never an exception.</b> Missing weights leave bots on classic
/// steering. Until geometry is available the policy can use local observations without a route ribbon.</para>
/// </summary>
public sealed class NeuralBotService
{
    /// <summary>Portable path for explicitly pinning the bundled policy.</summary>
    public const string DefaultWeightsPath = "data/neural/policy.vxpw";

    private volatile PolicyNetwork? _net;
    private volatile NavField? _field;
    private MapFeatures? _features;
    private Task? _bakeTask;
    private CancellationTokenSource? _bakeCancel;
    public string? LoadedWeightsPath { get; private set; }
    public string? LoadError { get; private set; }
    private string _mapName = "";
    private float _lastFeatureRefreshTime = float.NaN;

    /// <summary>Refresh dynamic mover bounds/phases at most once per simulation timestamp across all bots.</summary>
    public void RefreshFeatures(float now)
    {
        if (_features is null || _lastFeatureRefreshTime == now) return;
        _lastFeatureRefreshTime = now;
        _features.RefreshState();
    }

    /// <summary>Diagnostics for the <c>bot_neural_status</c> console command.</summary>
    public string StatusLine => DescribeStatus();

    /// <summary>The policy accepts a null field while the map bakes. Only missing weights require classic steering.</summary>
    public bool Ready => _net is not null;

    public bool Baking => _field is null && _bakeTask is { IsCompleted: false };

    /// <summary>The shared policy, or null.</summary>
    public PolicyNetwork? Network => _net;

    /// <summary>The map's baked field, or null while a bake is in flight.</summary>
    public NavField? Field => _field;

    /// <summary>The map's furniture list, or null.</summary>
    public MapFeatures? Features => _features;

    /// <summary>Set when the bake ran at load rather than coming off disk, for the status report.</summary>
    public bool FieldWasBaked { get; private set; }

    /// <summary>Wall-clock milliseconds the bake took, 0 when it was loaded from disk.</summary>
    public double BakeMilliseconds { get; private set; }

    /// <summary>
    /// Reads a file from the game's virtual filesystem. The host sets this so a field cached inside a
    /// <c>.pk3</c> is found by the same reader the waypoint loader uses; null falls back to the real
    /// filesystem.
    /// </summary>
    public Func<string, byte[]?>? VfsReader;

    /// <summary>Console sink. Null routes to nothing, which is what the headless tests want.</summary>
    public Action<string>? Log;

    /// <summary>
    /// A service holding resources the caller already has, with nothing to load and nothing to bake.
    ///
    /// <para>For the training environment and the eval harness, which build a course, bake its field inline
    /// and then need a service to hand the brain. Going through <see cref="BeginMap"/> would mean an
    /// off-thread bake racing the first step, which is exactly the nondeterminism a trainer must not have.</para>
    /// </summary>
    public static NeuralBotService ForPreparedMap(PolicyNetwork net, NavField field, MapFeatures features, string mapName)
    {
        NavDistanceField.RegisterWarps(field, features);
        var svc = new NeuralBotService
        {
            _net = net,
            _field = field,
            _features = features,
            _mapName = mapName,
            LoadedWeightsPath = "(supplied)",
            _lastFeatureRefreshTime = float.NaN,
        };
        return svc;
    }

    /// <summary>
    /// Load or bake everything for a map. Returns immediately; a bake that has to run happens on the thread
    /// pool and publishes the complete <see cref="Field"/> when it lands.
    /// </summary>
    public void BeginMap(string mapName, CollisionWorld world, IReadOnlyList<Entity> entities, string? weightsPath,
        bool allowBake = true, IReadOnlyList<Warpzone>? warpzones = null)
    {
        CancelBake();
        _mapName = mapName;
        _field = null;
        _lastFeatureRefreshTime = float.NaN;
        FieldWasBaked = false;
        BakeMilliseconds = 0;

        _features = new MapFeatures();
        _features.Build(entities, warpzones);

        if (weightsPath != null) LoadWeights(weightsPath);

        ulong hash = NavFieldIo.GeometryHash(world);

        // Prefer a cached field. Reading one is a few milliseconds; baking is seconds.
        NavField? cached = TryReadCachedField(mapName);
        if (cached is not null && cached.GeometryHash == hash)
        {
            cached.BindCollisionWorld(world);
            cached.BindLethalHurtBoxes(entities);
            NavDistanceField.RegisterWarps(cached, _features, world);
            _field = cached;
            return;
        }
        if (cached is not null)
            Log?.Invoke($"neural: cached nav field for {mapName} was baked against different geometry; re-baking");

        if (!allowBake)
        {
            Log?.Invoke($"neural: no compatible cached nav field for {mapName}; bot_neural_bake is 0");
            return;
        }

        // Bake off-thread while bots use local observations; see NavFieldBaker's cost note and
        // parity finding D1 for why this must not block the load.
        var cts = new CancellationTokenSource();
        _bakeCancel = cts;
        // Extract plain value-type hazard/mover/lethal-hurt AABBs synchronously and prime the static
        // broadphase/liquid caches on the sim thread before spawning off-thread workers so background
        // bake threads read immutable state and never retain live Entity references (or collectible
        // server-mod assemblies) past GameWorld.Shutdown.
        NavFieldBaker.EntityVolumes volumes = NavFieldBaker.GatherEntityVolumes(entities);
        MapFeatures bakeFeatures = _features;
        world.BuildBroadphase();
        _ = world.HasLiquidBrushes;
        CollisionWorld warpWorldView = world.ShareForThread();
        _bakeTask = Task.Run(() =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            NavField baked = NavFieldBaker.BakeParallel(world, mapName, hash, volumes, cancel: cts.Token);
            sw.Stop();
            if (cts.IsCancellationRequested) return;
            NavDistanceField.RegisterWarps(baked, bakeFeatures, warpWorldView);
            BakeMilliseconds = sw.Elapsed.TotalMilliseconds;
            FieldWasBaked = true;
            _field = baked;
            Log?.Invoke($"neural: baked nav field for {mapName} in {sw.Elapsed.TotalMilliseconds:F0} ms " +
                        $"({baked.OccupiedColumns} columns, {baked.SpanCount} spans, {baked.ApproxBytes / 1024} KB)");
            TryWriteCachedField(mapName, baked);
        }, cts.Token);
    }

    /// <summary>Stop an in-flight bake (map change, shutdown).</summary>
    public void CancelBake()
    {
        _bakeCancel?.Cancel();
        _bakeCancel = null;
        _bakeTask = null;
    }

    /// <summary>
    /// Tear down the service on <see cref="GameWorld.Shutdown"/>: cancel any in-flight bake, wait briefly
    /// for its worker threads to observe cancellation so they stop referencing this service and its
    /// <see cref="GameWorld"/> callbacks, and release map/world references.
    /// </summary>
    public void Shutdown()
    {
        CancellationTokenSource? cts = _bakeCancel;
        Task? task = _bakeTask;
        _bakeCancel = null;
        _bakeTask = null;
        if (cts is not null)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        if (task is not null)
        {
            try { task.Wait(TimeSpan.FromSeconds(5)); }
            catch (AggregateException) { }
        }
        cts?.Dispose();
        _features = null;
        _field = null;
        Log = null;
        VfsReader = null;
    }

    /// <summary>Block until an in-flight bake completes. For tests and the offline baker, not the server.</summary>
    public void WaitForBake(TimeSpan timeout)
    {
        Task? t = _bakeTask;
        if (t is null) return;
        try { t.Wait(timeout); }
        catch (AggregateException e) { Log?.Invoke($"neural: bake failed: {e.InnerException?.Message ?? e.Message}"); }
    }

    /// <summary>
    /// Resolve once per request. Keep a working network on a bad live override, and surface the error.
    /// </summary>
    public bool LoadWeights(string path)
    {
        PolicyNetwork? net;
        string? error;
        if (PolicyCatalog.IsAuto(path))
        {
            var best = PolicyCatalog.Best();
            net = best.Network;
            path = best.Entry?.Path ?? path;
            error = "no compatible .vxpw found in data/neural or runs";
        }
        else
        {
            path = PolicyCatalog.ResolvePath(path);
            net = PolicyCatalog.LoadCompatible(path, out error);
        }
        if (net is null)
        {
            if (LoadError != error)
                Log?.Invoke($"neural: {error} — " + (_net is null ? "bots stay on the classic steer" : "keeping previous policy"));
            LoadError = error;
            return false;
        }

        LoadedWeightsPath = path;
        LoadError = null;
        _net = net;
        Log?.Invoke($"neural: loaded policy '{net.Label}' v{net.FileVersion} ({net.ParameterCount} parameters) from {path}");
        return true;
    }

    private NavField? TryReadCachedField(string mapName)
    {
        if (string.IsNullOrWhiteSpace(mapName) || Path.GetFileName(mapName) != mapName) return null;
        string vfsPath = NavFieldIo.FileNameFor(mapName);
        try
        {
            string disk = Path.Combine(PolicyCatalog.DataRoot ?? "data", vfsPath);
            if (File.Exists(disk))
            {
                using FileStream fs = File.OpenRead(disk);
                if (NavFieldIo.Read(fs) is { } field) return field;
            }
            if (VfsReader?.Invoke(vfsPath) is { } bytes)
            {
                using var ms = new MemoryStream(bytes, writable: false);
                return NavFieldIo.Read(ms);
            }
        }
        catch (IOException) { /* fall through to a bake */ }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    private void TryWriteCachedField(string mapName, NavField field)
    {
        // Best effort. A read-only content tree (the normal case for a shipped install) just means the next
        // boot bakes again, which is a few seconds off the sim thread, not a failure.
        try
        {
            if (string.IsNullOrWhiteSpace(mapName) || Path.GetFileName(mapName) != mapName) return;
            string disk = Path.Combine(PolicyCatalog.DataRoot ?? "data", NavFieldIo.FileNameFor(mapName));
            string? dir = Path.GetDirectoryName(disk);
            if (dir is null || !Directory.Exists(dir)) return;
            string temp = disk + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (FileStream fs = File.Create(temp))
                    NavFieldIo.Write(fs, field);
                File.Move(temp, disk, overwrite: true);
            }
            finally { File.Delete(temp); }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private string DescribeStatus()
    {
        string weights = _net is null ? "classic steering" :
            $"verified '{_net.Label}' v{_net.FileVersion} ({_net.ParameterCount:N0} parameters)";
        if (LoadError is { } error) weights += $" ({error})";
        string geo = _field is null
            ? (Baking ? "field baking" : _bakeTask is { IsFaulted: true } ? "bake failed" : "no field")
            : $"field {_field.OccupiedColumns} cols / {_field.SpanCount} spans" +
              (FieldWasBaked ? $" (baked {BakeMilliseconds:F0} ms)" : " (cached)");
        string feats = _features is null ? "no features" : $"{_features.Count} features";
        return $"{(Ready ? "ready" : "inactive")}: {weights}; {geo}; {feats}; map {_mapName}";
    }
}
