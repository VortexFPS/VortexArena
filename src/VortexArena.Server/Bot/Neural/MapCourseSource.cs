using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using VortexArena.Common.Config;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vfs;

namespace VortexArena.Server.Bot.Neural;

/// <summary>
/// Curriculum stage 6: episodes on the game's real maps instead of generated obstacle courses.
///
/// <para><b>Why this stage exists, measured rather than assumed.</b> A policy trained through stages 1 to 5
/// scores 97% on the corridor stage and 71% on the terrain stage, against 22% and 3.5% for a scripted
/// straight-line runner. On stormkeep it finishes 3 routes of 8, where the classic waypoint steer finishes
/// 7. Generated geometry teaches locomotion; it does not contain stairwells, doorways a hull barely fits,
/// railings, or the multi-level loops a real arena is made of. Those have to be trained on, and this is
/// what trains on them.</para>
///
/// <para><b>The held-out split is the point.</b> Risk R-N1 in
/// <c>planning/neural-bots-2026-08-07.md</c> is that the policy memorises maps. Training on all 32 and then
/// reporting on all 32 cannot detect that, so <see cref="HeldOut"/> maps are refused at load: a map named
/// there will not be trained on however it is spelled in the map list. Choose the split before the run,
/// not after seeing the results.</para>
///
/// <para><b>Maps are loaded once and reused.</b> Parsing a BSP, building its collision world and baking its
/// navigation field is roughly half a second; an episode is a couple of seconds. Loading per episode would
/// spend a quarter of training on I/O, so each map is prepared on first use and kept.</para>
/// </summary>
public sealed class MapCourseSource
{
    /// <summary>One prepared map, reused across every episode that draws it.</summary>
    public sealed class PreparedMap
    {
        public string Name = "";
        public string BspSha256 = "";
        public BspData Bsp = null!;
        public CollisionWorld World = null!;
        public IReadOnlyList<BspCollisionBuilder.Submodel> Submodels = Array.Empty<BspCollisionBuilder.Submodel>();
        public List<ModelSurface>[] Surfaces = Array.Empty<List<ModelSurface>>();
        public NavField Field = null!;
        /// <summary>Standable points drawn from the waypoint graph, used as episode origins and targets.</summary>
        public List<Vector3> Anchors = new();
        /// <summary>The map's entity lump, as spawn dictionaries.</summary>
        public List<EntityDict> Entities = new();
        /// <summary>Cached world-only trace service for wall vs missing-floor exposure checks (Wave 16 F2).</summary>
        internal TraceService? WorldTrace;
        /// <summary>Geometry-derived hazard exposure &amp; training weight profile computed once at prepare time (Wave 22 W22-F1/F5).</summary>
        public MapGeometryProfile GeometryProfile;
        internal HazardIndex? Hazards;
    }

    // Only resident training maps retain candidates. A profile identifies potential edges,
    // never proof of exposure: the accepted route must still walk the actual successor chain.
    internal sealed class HazardIndex
    {
        internal readonly List<Vector3> Void = new(), Liquid = new(), Climb = new();

        // Previously reachable goals make good first probes. Still verify each sampled
        // spawn against the current graph (including any changes to warp registration).
        internal readonly List<Vector3> ReachableGoals = new();
        internal readonly Dictionary<HazardRouteCategory, List<Vector3>> VerifiedGoals = new()
        {
            [HazardRouteCategory.VoidRim] = new(),
            [HazardRouteCategory.LiquidRim] = new(),
            [HazardRouteCategory.ConstrainedClimb] = new(),
        };

        internal readonly Dictionary<Vector3, Vector3> ClimbStarts = new();

        internal void RememberGoal(Vector3 spawn, Vector3 target, RouteGeometryFlags flags)
        {
            if (flags.HasFlag(RouteGeometryFlags.ConstrainedClimb)) ClimbStarts[target] = spawn;
            foreach (var entry in VerifiedGoals)
                if (RouteFlagsMatchCategory(flags, entry.Key) && !entry.Value.Contains(target))
                    entry.Value.Add(target);
        }

        internal List<Vector3> For(HazardRouteCategory category) => category switch
        {
            HazardRouteCategory.VoidRim => Void,
            HazardRouteCategory.LiquidRim => Liquid,
            HazardRouteCategory.ConstrainedClimb => Climb,
            _ => throw new ArgumentOutOfRangeException(nameof(category)),
        };
    }

    /// <summary>Wave 22 W22-F1 explicit verified training route categories (50/20/15/10/5).</summary>
    public enum HazardRouteCategory : byte
    {
        Ordinary = 0,
        Long = 1,
        VoidRim = 2,
        LiquidRim = 3,
        ConstrainedClimb = 4,
    }

    /// <summary>Verified geometry flags observed along a walked <see cref="NavDistanceField"/> successor chain (Wave 22 W22-F1).</summary>
    [Flags]
    public enum RouteGeometryFlags : byte
    {
        None = 0,
        VoidRim = 1 << 0,
        LiquidRim = 1 << 1,
        ConstrainedClimb = 1 << 2,
    }

    /// <summary>
    /// Map-name-agnostic geometry exposure profile derived once from a map's baked <see cref="NavField"/> spans
    /// (Wave 22 W22-F1 / W22-F5). Zero hot-path cost.
    /// </summary>
    public readonly struct MapGeometryProfile
    {
        public readonly int EligibleStandableSpans;
        public readonly int ExposedVoidRimSpans;
        public readonly int ExposedLavaRimSpans;
        public readonly int ExposedSlimeRimSpans;
        public readonly int ConstrainedClimbSpans;
        public readonly float VoidFraction;
        public readonly float LavaFraction;
        public readonly float SlimeFraction;
        public readonly float TrainingWeight;
        public readonly bool WorldTraceRefined;

        public MapGeometryProfile(
            int eligibleStandableSpans,
            int exposedVoidRimSpans,
            int exposedLavaRimSpans,
            int exposedSlimeRimSpans,
            int constrainedClimbSpans,
            bool worldTraceRefined)
        {
            EligibleStandableSpans = Math.Max(0, eligibleStandableSpans);
            ExposedVoidRimSpans = Math.Max(0, exposedVoidRimSpans);
            ExposedLavaRimSpans = Math.Max(0, exposedLavaRimSpans);
            ExposedSlimeRimSpans = Math.Max(0, exposedSlimeRimSpans);
            ConstrainedClimbSpans = Math.Max(0, constrainedClimbSpans);
            WorldTraceRefined = worldTraceRefined;
            VoidFraction = EligibleStandableSpans > 0 ? ExposedVoidRimSpans / (float)EligibleStandableSpans : 0f;
            LavaFraction = EligibleStandableSpans > 0 ? ExposedLavaRimSpans / (float)EligibleStandableSpans : 0f;
            SlimeFraction = EligibleStandableSpans > 0 ? ExposedSlimeRimSpans / (float)EligibleStandableSpans : 0f;
            TrainingWeight = ComputeTrainingMapWeight(VoidFraction, LavaFraction, SlimeFraction);
        }

        public bool HasVoidRim => ExposedVoidRimSpans > 0;
        public bool HasLiquidRim => (ExposedLavaRimSpans + ExposedSlimeRimSpans) > 0;
        public bool HasConstrainedClimb => ConstrainedClimbSpans > 0;
    }

    /// <summary>
    /// Diagnostic snapshot of Wave 22 W22-F1 requested vs realized route category counts and total route exposure.
    /// </summary>
    public readonly record struct HazardCurriculumStats(
        long RequestedOrdinary,
        long RequestedLong,
        long RequestedVoidRim,
        long RequestedLiquidRim,
        long RequestedConstrainedClimb,
        long RealizedOrdinary,
        long RealizedLong,
        long RealizedVoidRim,
        long RealizedLiquidRim,
        long RealizedConstrainedClimb,
        long TotalExposureVoidRim,
        long TotalExposureLiquidRim,
        long TotalExposureConstrainedClimb,
        long CrossMapRedraws,
        long FallbacksToOrdinary)
    {
        public long TotalRequested =>
            RequestedOrdinary + RequestedLong + RequestedVoidRim + RequestedLiquidRim + RequestedConstrainedClimb;
        public long TotalRealized =>
            RealizedOrdinary + RealizedLong + RealizedVoidRim + RealizedLiquidRim + RealizedConstrainedClimb;
    }

    /// <summary>Maximum geometry-derived training weight cap for Wave 22 W22-F5.</summary>
    public const float MaxTrainingMapWeight = 5.0f;

    /// <summary>
    /// Wave 22 W22-F5 geometry-derived training map weight:
    /// <c>w_m = clamp(1.0 + min(2.0, 20.0 * V_m) + min(2.0, 200.0 * (L_m + S_m)), 1.0, 5.0)</c>.
    /// Strictly map-name-agnostic.
    /// </summary>
    public static float ComputeTrainingMapWeight(float voidFraction, float lavaFraction, float slimeFraction)
    {
        float v = float.IsFinite(voidFraction) && voidFraction > 0f ? voidFraction : 0f;
        float l = float.IsFinite(lavaFraction) && lavaFraction > 0f ? lavaFraction : 0f;
        float s = float.IsFinite(slimeFraction) && slimeFraction > 0f ? slimeFraction : 0f;
        float w = 1.0f + MathF.Min(2.0f, 20.0f * v) + MathF.Min(2.0f, 200.0f * (l + s));
        return Math.Clamp(w, 1.0f, MaxTrainingMapWeight);
    }

    /// <summary>
    /// Sample a Wave 22 W22-F1 explicit route category with exact targets:
    /// 50% Ordinary, 20% Long, 15% VoidRim, 10% LiquidRim, 5% ConstrainedClimb.
    /// </summary>
    public static HazardRouteCategory SampleHazardRouteCategory(Random rng)
    {
        double roll = rng.NextDouble();
        if (roll < 0.50) return HazardRouteCategory.Ordinary;
        if (roll < 0.70) return HazardRouteCategory.Long;
        if (roll < 0.85) return HazardRouteCategory.VoidRim;
        if (roll < 0.95) return HazardRouteCategory.LiquidRim;
        return HazardRouteCategory.ConstrainedClimb;
    }

    /// <summary>
    /// Maps never trained on, whatever the map list says. The eval split.
    ///
    /// <para>Starts from three of the shipped 32 maps (a large open arena, a tight multi-level one, and one
    /// built around a central pit) plus five sealed public XonStat arenas added in Wave 14 for unseen-map
    /// generalisation evaluation. Change this set deliberately and record why; silently widening it is how
    /// a generalisation claim becomes untrue.</para>
    /// </summary>
    public static readonly string[] HeldOut =
    {
        "catharsis",
        "fuse",
        "afterslime",
        "revving",
        "dreamscape_r1",
        "monstrosity_a6",
        "Lumia2",
        "cupolaarena1",
    };

    /// <summary>Maps deliberately excluded from both training and evaluation due to known geometry faults.</summary>
    public static readonly string[] Excluded = { "erbium" };

    /// <summary>
    /// Where baked fields are cached between runs and between host processes.
    ///
    /// <para>Without this every host bakes every map it draws, so a six-host run does the same work six
    /// times and pays it again on the next run. The bake is deterministic given the geometry, and the
    /// stored hash means a recompiled map is re-baked rather than silently reused.</para>
    /// </summary>
    public string CacheDir = Path.Combine("_scratch", "navfields");

    /// <summary>
    /// Bake threads per map. The per-map cross-process lease below guarantees only one host can bake a
    /// given field, so using up to eight cores no longer multiplies into hundreds of competing workers.
    /// </summary>
    public int BakeThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);

    /// <summary>Exposes the VFS so a caller can wire GameWorld.ConfigReader to the same mounted content.</summary>
    public VirtualFileSystem Vfs => _vfs;

    private ConfigLoader.ServerConfigSnapshot? _serverConfig;

    /// <summary>
    /// Pre-parsed server cfg chain snapshot shared across every <see cref="GameWorld.Boot"/> on this source,
    /// avoiding re-reading and re-interpreting ~32 <c>.cfg</c> files on every episode reset.
    /// </summary>
    public ConfigLoader.ServerConfigSnapshot ServerConfig =>
        _serverConfig ??= ConfigLoader.ServerConfigSnapshot.Build(
            path => _vfs.Exists(path) ? _vfs.ReadText(path) : null,
            Cvars.RegisterDefaultsInto);

    private readonly VirtualFileSystem _vfs = new();
    /// <summary>
    /// How many prepared maps to keep resident. Least-recently-used beyond this are dropped.
    ///
    /// <para>This cache used to be unbounded, which is fine for one process and not fine for twenty. A
    /// prepared map holds its BSP, collision world, submodels and baked nav field, and the training run
    /// puts one of these sources in EVERY host process -- so the footprint is per-host and the pool is the
    /// whole installed map set. A 24-host run was killed by the OOM killer at roughly 650 MB per host
    /// against 16 GB total, and stage 6 is the only stage that loads real maps at all, so the growth
    /// arrives exactly where there is least headroom left.</para>
    ///
    /// <para>Dropping a map costs a re-prepare if it comes back, but the nav field is cached on disk under
    /// <see cref="CacheDir"/>, so that re-prepare is a BSP parse and a field load rather than a re-bake.</para>
    ///
    /// <para>This is the per-host memory dial, and per-host memory is what caps the host count -- which is
    /// the most valuable axis in the system, since distinct map geometries per gradient batch is the single
    /// biggest measured effect. Tunable at runtime via <c>bot_neural_map_cache</c> so host count can be
    /// traded against cache depth without a rebuild.</para>
    /// </summary>
    private int _maxResidentMaps = Math.Max(1, (int)Cvars.FloatOr("bot_neural_map_cache", 32f));

    /// <summary>
    /// How many prepared maps to keep resident. Least-recently-used beyond this are dropped.
    /// Updating this value clamps to <c>&gt;= 1</c> and immediately evicts excess cached maps.
    /// </summary>
    public int MaxResidentMaps
    {
        get => _maxResidentMaps;
        set
        {
            _maxResidentMaps = Math.Max(1, value);
            Evict();
        }
    }

    /// <summary>Number of prepared maps currently resident in memory (for cache/soak diagnostics and tests).</summary>
    public int ResidentMapCount => _prepared.Count;

    private readonly Dictionary<string, PreparedMap> _prepared = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Preparation order, oldest first. Used to pick the eviction victim.</summary>
    private readonly List<string> _residentOrder = new();
    private readonly List<string> _pool = new();
    private readonly string _dataRoot;
    private string[]? _ctfMapsCache;
    private readonly HashSet<string> _quarantinedCtfMaps = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _heldOutBspDigests = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _mapBspDigests = new(StringComparer.OrdinalIgnoreCase);
    private string? _poolManifestSha256;

    /// <summary>SHA-256 digests (64 lowercase hex) of any held-out map BSPs mounted in the VFS (renamed-alias guard).</summary>
    public IReadOnlySet<string> HeldOutBspDigests => _heldOutBspDigests;

    /// <summary>True when <paramref name="bspSha256"/> matches a held-out map's BSP digest (catches renamed aliases).</summary>
    public bool IsHeldOutBspDigest(string? bspSha256)
        => !string.IsNullOrEmpty(bspSha256) && _heldOutBspDigests.Contains(bspSha256);

    /// <summary>Compute or return the cached lowercase 64-char SHA-256 of <c>maps/&lt;name&gt;.bsp</c>, or null if absent.</summary>
    public string? GetBspSha256(string mapName)
    {
        if (!IsValidMapBasename(mapName)) return null;
        if (_mapBspDigests.TryGetValue(mapName, out string? cached))
            return cached;
        string bspPath = $"maps/{mapName}.bsp";
        if (!_vfs.Exists(bspPath)) return null;
        byte[] bytes = _vfs.ReadBytes(bspPath);
        string hex = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        _mapBspDigests[mapName] = hex;
        return hex;
    }

    /// <summary>Deterministic SHA-256 manifest digest of all maps in <see cref="Pool"/> and their BSP digests.</summary>
    public string ComputePoolManifestSha256()
    {
        if (_poolManifestSha256 is not null)
            return _poolManifestSha256;
        var sorted = new List<string>(_pool);
        sorted.Sort(StringComparer.OrdinalIgnoreCase);
        var sb = new StringBuilder(sorted.Count * 80);
        for (int i = 0; i < sorted.Count; i++)
        {
            string name = sorted[i];
            string sha = GetBspSha256(name) ?? "";
            sb.Append(name.ToLowerInvariant()).Append(':').Append(sha).Append('\n');
        }
        _poolManifestSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
        return _poolManifestSha256;
    }

    /// <summary>Validate an entity ordinal against <see cref="PreparedMap.Entities"/> (class and origin tolerance).</summary>
    public static bool ValidateMapEntityOrdinal(PreparedMap map, int ordinal, string? expectedClass,
        Vector3 expectedOrigin, float tolerance = 32f)
    {
        if ((uint)ordinal >= (uint)map.Entities.Count)
            return false;
        EntityDict ent = map.Entities[ordinal];
        if (!string.IsNullOrEmpty(expectedClass)
            && !ent.ClassName.Equals(expectedClass, StringComparison.OrdinalIgnoreCase))
            return false;
        return (ent.Origin - expectedOrigin).LengthSquared() <= tolerance * tolerance;
    }

    /// <summary>Find the stable entity ordinal in <see cref="PreparedMap.Entities"/> nearest <paramref name="origin"/>.</summary>
    public static int FindMapEntityOrdinal(PreparedMap map, string? className, Vector3 origin, float tolerance = 32f)
    {
        float bestSq = tolerance * tolerance;
        int best = -1;
        for (int i = 0; i < map.Entities.Count; i++)
        {
            EntityDict ent = map.Entities[i];
            if (!string.IsNullOrEmpty(className)
                && !ent.ClassName.Equals(className, StringComparison.OrdinalIgnoreCase))
                continue;
            float dSq = (ent.Origin - origin).LengthSquared();
            if (dSq <= bestSq)
            {
                bestSq = dSq;
                best = i;
            }
        }
        return best;
    }

    /// <summary>CTF maps quarantined from automatic Stage 10 rotation after failing 3D reachability preflight.</summary>
    public IReadOnlyCollection<string> QuarantinedCtfMaps => _quarantinedCtfMaps;

    /// <summary>
    /// Exclude <paramref name="name"/> from subsequent Stage 10 CTF rotation after failing 3D navfield
    /// reachability or team-side spawn preflight.
    /// </summary>
    public void QuarantineCtfMap(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        if (_quarantinedCtfMaps.Add(name))
        {
            _ctfMapsCache = null;
            _mapDeck.RemoveAll(m => m.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (_mapDeckCursor > _mapDeck.Count)
                _mapDeckCursor = _mapDeck.Count;
        }
    }

    // Wave 7 F2: seeded shuffled map schedule so every eligible map receives fair quota across resets.
    private readonly List<string> _mapDeck = new();
    private int _mapDeckCursor;
    private string _mapDeckKey = "";

    // Wave 22 W22-F1 / W22-F5: training-only explicit hazard-route curriculum & geometry-derived map weights.
    // Strictly inactive unless explicitly opted in during live training (NEVER active when IncludesHeldOutForEval).
    private bool _hazardCurriculumEnabled;
    private readonly Dictionary<string, MapGeometryProfile> _geometryProfiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ulong> _mapGeometryHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _prescannedCachedMaps = new(StringComparer.OrdinalIgnoreCase);
    private string _prescannedCacheDir = "";
    private readonly long[] _requestedHazardCounts = new long[5];
    private readonly long[] _realizedHazardCounts = new long[5];
    private long _totalExposureVoidRim;
    private long _totalExposureLiquidRim;
    private long _totalExposureConstrainedClimb;
    private long _crossMapRedraws;
    private long _hazardFallbacksToOrdinary;

    /// <summary>
    /// Training-only gate for Wave 22 W22-F1 explicit hazard-route curriculum and W22-F5 geometry-derived
    /// map weights. Always forced false when <see cref="IncludesHeldOutForEval"/> is true.
    /// </summary>
    public bool HazardCurriculumEnabled
    {
        get => !IncludesHeldOutForEval && _hazardCurriculumEnabled;
        set
        {
            bool effective = !IncludesHeldOutForEval && value;
            if (_hazardCurriculumEnabled != effective)
            {
                _hazardCurriculumEnabled = effective;
                _rotationRemaining = 0;
                _mapDeckKey = "";
                _mapDeck.Clear();
                _mapDeckCursor = 0;
            }
        }
    }

    /// <summary>Snapshot Wave 22 W22-F1 requested vs realized category counts and total route exposure.</summary>
    public HazardCurriculumStats GetHazardCurriculumStats() => new(
        RequestedOrdinary: _requestedHazardCounts[(int)HazardRouteCategory.Ordinary],
        RequestedLong: _requestedHazardCounts[(int)HazardRouteCategory.Long],
        RequestedVoidRim: _requestedHazardCounts[(int)HazardRouteCategory.VoidRim],
        RequestedLiquidRim: _requestedHazardCounts[(int)HazardRouteCategory.LiquidRim],
        RequestedConstrainedClimb: _requestedHazardCounts[(int)HazardRouteCategory.ConstrainedClimb],
        RealizedOrdinary: _realizedHazardCounts[(int)HazardRouteCategory.Ordinary],
        RealizedLong: _realizedHazardCounts[(int)HazardRouteCategory.Long],
        RealizedVoidRim: _realizedHazardCounts[(int)HazardRouteCategory.VoidRim],
        RealizedLiquidRim: _realizedHazardCounts[(int)HazardRouteCategory.LiquidRim],
        RealizedConstrainedClimb: _realizedHazardCounts[(int)HazardRouteCategory.ConstrainedClimb],
        TotalExposureVoidRim: _totalExposureVoidRim,
        TotalExposureLiquidRim: _totalExposureLiquidRim,
        TotalExposureConstrainedClimb: _totalExposureConstrainedClimb,
        CrossMapRedraws: _crossMapRedraws,
        FallbacksToOrdinary: _hazardFallbacksToOrdinary);

    /// <summary>Reset Wave 22 W22-F1 diagnostic exposure counters.</summary>
    public void ResetHazardCurriculumStats()
    {
        Array.Clear(_requestedHazardCounts);
        Array.Clear(_realizedHazardCounts);
        _totalExposureVoidRim = 0;
        _totalExposureLiquidRim = 0;
        _totalExposureConstrainedClimb = 0;
        _crossMapRedraws = 0;
        _hazardFallbacksToOrdinary = 0;
    }

    /// <summary>Record a single route draw into Wave 22 W22-F1 diagnostic exposure counters.</summary>
    internal void RecordHazardCurriculumDraw(HazardRouteCategory requested, HazardRouteCategory realized,
        RouteGeometryFlags flags, bool fellBackToOrdinary = false)
    {
        _requestedHazardCounts[(int)requested]++;
        _realizedHazardCounts[(int)realized]++;
        if ((flags & RouteGeometryFlags.VoidRim) != 0) _totalExposureVoidRim++;
        if ((flags & RouteGeometryFlags.LiquidRim) != 0) _totalExposureLiquidRim++;
        if ((flags & RouteGeometryFlags.ConstrainedClimb) != 0) _totalExposureConstrainedClimb++;
        if (fellBackToOrdinary) _hazardFallbacksToOrdinary++;
    }

    /// <summary>Return cached geometry profile for <paramref name="mapName"/> if already computed, else null.</summary>
    public MapGeometryProfile? TryGetGeometryProfile(string mapName)
        => _geometryProfiles.TryGetValue(mapName, out MapGeometryProfile p) ? p : null;

    /// <summary>True when <paramref name="profile"/> contains geometry supporting <paramref name="category"/>.</summary>
    public static bool ProfileSupportsCategory(in MapGeometryProfile profile, HazardRouteCategory category) => category switch
    {
        HazardRouteCategory.VoidRim => profile.HasVoidRim,
        HazardRouteCategory.LiquidRim => profile.HasLiquidRim,
        HazardRouteCategory.ConstrainedClimb => profile.HasConstrainedClimb,
        _ => true,
    };

    /// <summary>True when <paramref name="map"/> contains geometry supporting <paramref name="category"/>.</summary>
    public bool MapSupportsCategory(PreparedMap map, HazardRouteCategory category)
        => ProfileSupportsCategory(in map.GeometryProfile, category);

    /// <summary>Number of episodes served per map name (Wave 7 F2 coverage tracking).</summary>
    public readonly Dictionary<string, int> MapDrawCounts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Count of secondary-agent draws that fell back to the shared episode route (Wave 7 F2).</summary>
    public long FallbackDraws;

    /// <summary>Monotonic route ID incremented on each accepted route draw (Wave 7 F2).</summary>
    public long NextRouteId { get; private set; }

    /// <summary>Filter relaxation tier used by the most recent <see cref="NextEpisode"/> draw (0 = strict).</summary>
    public int LastDrawFilterTier { get; private set; }

    /// <summary>Record a fallback route substitution so it is reported separately from strict draws.</summary>
    public void RecordFallbackDraw() => FallbackDraws++;

    /// <summary>
    /// Discover genuine two-flag CTF maps in <see cref="Pool"/> by checking each BSP entity lump for both
    /// <c>item_flag_team1</c> and <c>item_flag_team2</c> (excluding <c>nexballarena</c> and strictly
    /// enforcing <see cref="HeldOut"/> isolation — <c>catharsis</c> is excluded unless
    /// <see cref="IncludesHeldOutForEval"/> is true).
    /// </summary>
    public IReadOnlyList<string> DiscoverCtfMaps()
    {
        if (_ctfMapsCache is not null)
            return _ctfMapsCache;

        var ctf = new List<string>();
        for (int i = 0; i < _pool.Count; i++)
        {
            string name = _pool[i];
            if (_quarantinedCtfMaps.Contains(name)) continue;
            string bspPath = $"maps/{name}.bsp";
            if (!_vfs.Exists(bspPath)) continue;
            try
            {
                var entities = BspReader.ReadEntityLump(_vfs.ReadBytes(bspPath));
                bool hasTeam1 = false, hasTeam2 = false;
                for (int e = 0; e < entities.Count; e++)
                {
                    if (!entities[e].TryGetValue("classname", out string? cls) || cls is null) continue;
                    if (cls.Equals("item_flag_team1", StringComparison.OrdinalIgnoreCase)) hasTeam1 = true;
                    else if (cls.Equals("item_flag_team2", StringComparison.OrdinalIgnoreCase)) hasTeam2 = true;
                    if (hasTeam1 && hasTeam2) break;
                }
                if (hasTeam1 && hasTeam2)
                    ctf.Add(name);
            }
            catch (Exception ex)
            {
                Log?.Invoke($"[maps] CTF scan skipped {name}: {ex.Message}");
            }
        }
        _ctfMapsCache = ctf.ToArray();
        return _ctfMapsCache;
    }

    /// <summary>
    /// Pick the next map from a seeded Fisher-Yates shuffled deck of currently eligible maps (respecting
    /// <see cref="Only"/> intersected with <see cref="Pool"/>, never admitting held-out maps in training).
    /// When <see cref="HazardCurriculumEnabled"/> is true (training-only), applies Wave 22 W22-F5
    /// geometry-derived map weights while guaranteeing at least 1 entry per deck cycle for every eligible map.
    /// </summary>
    public string? PickScheduledMap(Random rng)
    {
        if (!EnsureScheduledDeckReady(rng))
            return null;
        return _mapDeck[_mapDeckCursor++];
    }

    private string? PeekScheduledMap(Random rng)
    {
        if (!EnsureScheduledDeckReady(rng))
            return null;
        return _mapDeck[_mapDeckCursor];
    }

    private bool EnsureScheduledDeckReady(Random rng)
    {
        bool useWeights = HazardCurriculumEnabled;
        string key = (useWeights ? "W22:" : "") + (Only.Length == 0 ? "*" : string.Join(",", Only));
        bool needRebuild = !string.Equals(key, _mapDeckKey, StringComparison.Ordinal) || _mapDeck.Count == 0;

        if (!needRebuild && useWeights && _mapDeckCursor >= _mapDeck.Count)
            needRebuild = true; // refresh weights on every deck cycle as maps are prepared

        if (needRebuild)
        {
            _mapDeckKey = key;
            _mapDeck.Clear();

            if (useWeights)
            {
                PrescanCachedGeometryProfilesIfNeeded();
                List<string> active = CollectActivePoolMaps();
                for (int i = 0; i < active.Count; i++)
                {
                    string mapName = active[i];
                    float w = GetMapTrainingWeight(mapName);
                    int copies = Math.Max(1, (int)MathF.Floor(w));
                    float frac = w - MathF.Floor(w);
                    if (frac > 1e-4f && rng.NextDouble() < frac)
                        copies++;
                    copies = Math.Clamp(copies, 1, 5);
                    for (int c = 0; c < copies; c++)
                        _mapDeck.Add(mapName);
                }
            }
            else if (Only.Length > 0)
            {
                for (int i = 0; i < Only.Length; i++)
                {
                    string candidate = Only[i];
                    if (_pool.Contains(candidate, StringComparer.OrdinalIgnoreCase)
                        && !_mapDeck.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                        _mapDeck.Add(candidate);
                }
            }
            else
            {
                _mapDeck.AddRange(_pool);
            }
            _mapDeckCursor = _mapDeck.Count; // force shuffle on first deal
        }

        if (_mapDeck.Count == 0)
            return false;

        if (_mapDeckCursor >= _mapDeck.Count)
        {
            // Seeded Fisher-Yates shuffle for equal/weighted per-map quota across each full pass.
            for (int i = _mapDeck.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                (_mapDeck[i], _mapDeck[j]) = (_mapDeck[j], _mapDeck[i]);
            }
            _mapDeckCursor = 0;
        }

        return true;
    }

    private List<string> CollectActivePoolMaps()
    {
        var active = new List<string>(Only.Length > 0 ? Only.Length : _pool.Count);
        if (Only.Length > 0)
        {
            for (int i = 0; i < Only.Length; i++)
            {
                string candidate = Only[i];
                if (_pool.Contains(candidate, StringComparer.OrdinalIgnoreCase)
                    && !active.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                    active.Add(candidate);
            }
        }
        else
        {
            active.AddRange(_pool);
        }
        return active;
    }

    /// <summary>Return the Wave 22 W22-F5 geometry-derived training weight for <paramref name="mapName"/> (1.0 when unprofiled).</summary>
    public float GetMapTrainingWeight(string mapName)
    {
        if (_geometryProfiles.TryGetValue(mapName, out MapGeometryProfile profile))
            return profile.TrainingWeight;
        if (_prepared.TryGetValue(mapName, out PreparedMap? prep))
        {
            _geometryProfiles[mapName] = prep.GeometryProfile;
            return prep.GeometryProfile.TrainingWeight;
        }
        return 1.0f;
    }

    private void PrescanCachedGeometryProfilesIfNeeded()
    {
        if (!string.Equals(_prescannedCacheDir, CacheDir, StringComparison.Ordinal))
        {
            _prescannedCachedMaps.Clear();
            _prescannedCacheDir = CacheDir;
        }

        List<string> active = CollectActivePoolMaps();
        for (int i = 0; i < active.Count; i++)
        {
            string name = active[i];
            if (_geometryProfiles.ContainsKey(name))
            {
                _prescannedCachedMaps.Add(name);
                continue;
            }
            if (_prepared.TryGetValue(name, out PreparedMap? prep))
            {
                _geometryProfiles[name] = prep.GeometryProfile;
                _prescannedCachedMaps.Add(name);
                continue;
            }
            if (!_prescannedCachedMaps.Add(name))
                continue;

            NavField? cached = TryReadValidatedCachedFieldForPrescan(name, out TraceService? worldTrace);
            if (cached is not null)
                _geometryProfiles[name] = ComputeGeometryProfile(cached, worldTrace);
        }
    }

    /// <summary>
    /// Strictly read-only, geometry-hash-verified cache lookup for Wave 22 prescan: verifies
    /// <see cref="NavField.GeometryHash"/> via <see cref="TryReadCachedField(string, ulong)"/> against the
    /// live BSP's collision geometry hash before accepting any cached <c>.navfield</c>, and NEVER bakes,
    /// locks, or writes to disk.
    /// </summary>
    internal NavField? TryReadValidatedCachedFieldForPrescan(string name, out TraceService? worldTrace)
    {
        worldTrace = null;
        if (!IsValidMapBasename(name))
            return null;
        bool isHeldOut = HeldOut.Contains(name, StringComparer.OrdinalIgnoreCase);
        if (!IncludesHeldOutForEval && isHeldOut)
            return null;
        if (IncludesHeldOutForEval && !isHeldOut)
            return null;

        string path = Path.Combine(CacheDir, name + ".navfield");
        if (!File.Exists(path))
            return null;

        if (!TryComputeExpectedGeometryHashReadOnly(name, out ulong expectedHash, out CollisionWorld? world))
            return null;

        NavField? field = TryReadCachedField(name, expectedHash);
        if (field is null)
            return null;

        if (world is not null)
        {
            field.BindCollisionWorld(world);
            worldTrace = new TraceService(world);
        }
        return field;
    }

    private bool TryComputeExpectedGeometryHashReadOnly(string name, out ulong hash, out CollisionWorld? world)
    {
        world = null;
        string bspPath = $"maps/{name}.bsp";
        if (!_vfs.Exists(bspPath))
        {
            hash = 0;
            return false;
        }
        try
        {
            byte[] bspBytes = _vfs.ReadBytes(bspPath);
            string bspSha256 = Convert.ToHexString(SHA256.HashData(bspBytes)).ToLowerInvariant();
            if (!IncludesHeldOutForEval && _heldOutBspDigests.Contains(bspSha256))
            {
                hash = 0;
                return false;
            }
            BspData bsp = BspReader.Read(bspBytes);
            BspCollisionBuilder.Result built = BspCollisionBuilder.Build(bsp);
            hash = NavFieldIo.GeometryHash(built.World);
            _mapGeometryHashes[name] = hash;
            world = built.World;
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            hash = 0;
            return false;
        }
    }

    /// <summary>Console sink; null stays silent.</summary>
    public Action<string>? Log;

    /// <summary>Maps available to draw from (training maps by default; held-out eval maps only when explicitly opted in).</summary>
    public IReadOnlyList<string> Pool => _pool;

    /// <summary>True only when constructed for held-out policy evaluation (<c>--bench --policy --eval-held-out</c>).</summary>
    public bool IncludesHeldOutForEval { get; }

    /// <summary>
    /// Mount <paramref name="dataRoot"/> and work out which maps are available.
    /// </summary>
    /// <param name="dataRoot">The game's content root (the directory holding <c>maps/</c>).</param>
    /// <param name="mapList">
    /// Comma-separated map names, or empty for "every installed map" (or the held-out set when
    /// <paramref name="allowHeldOutForEvalOnly"/> is true). Held-out maps are ALWAYS removed unless
    /// <paramref name="allowHeldOutForEvalOnly"/> is explicitly set for evaluation.
    /// </param>
    /// <param name="allowHeldOutForEvalOnly">
    /// EVAL ONLY (<c>--bench --policy --eval-held-out</c>): allow benchmarking trained policies on
    /// <see cref="HeldOut"/> unseen maps while keeping all training runs strictly barred from them.
    /// </param>
    /// <summary>True when <paramref name="name"/> is a plain single-segment map stem (no path separators or traversal).</summary>
    public static bool IsValidMapName(string name) => IsValidMapBasename(name);

    private static bool IsValidMapBasename(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (name == "." || name == "..") return false;
        foreach (char c in name)
        {
            if (c == '/' || c == '\\' || c == ':' || c == '\0' || char.IsControl(c))
                return false;
        }
        return !name.Contains("..", StringComparison.Ordinal);
    }

    public MapCourseSource(string dataRoot, string mapList = "", bool allowHeldOutForEvalOnly = false,
        int? maxResidentMaps = null)
    {
        _dataRoot = dataRoot;
        IncludesHeldOutForEval = allowHeldOutForEvalOnly;
        if (maxResidentMaps.HasValue)
            _maxResidentMaps = Math.Max(1, maxResidentMaps.Value);
        if (!_vfs.MountContentRoot(dataRoot))
            throw new InvalidOperationException($"no content at {dataRoot}");

        // Wave 15 R4.2: index SHA-256 digests of every mounted held-out IBSP so renamed aliases
        // (e.g. a copy of catharsis.bsp under a different name) are rejected in training mode.
        // Require the 4-byte IBSP magic so synthetic discovery tests that write identical 1-byte
        // dummy stubs for every pack are not falsely treated as renamed copies of a real BSP
        // (non-IBSP files cannot be parsed by BspReader anyway).
        if (!allowHeldOutForEvalOnly)
        {
            foreach (string held in HeldOut)
            {
                string heldBspPath = $"maps/{held}.bsp";
                if (!_vfs.Exists(heldBspPath)) continue;
                byte[] heldBytes = _vfs.ReadBytes(heldBspPath);
                if (heldBytes.Length < 4
                    || heldBytes[0] != (byte)'I' || heldBytes[1] != (byte)'B'
                    || heldBytes[2] != (byte)'S' || heldBytes[3] != (byte)'P')
                    continue;
                string sha = Convert.ToHexString(SHA256.HashData(heldBytes)).ToLowerInvariant();
                _mapBspDigests[held] = sha;
                _heldOutBspDigests.Add(sha);
            }
        }

        bool explicitMapList = !string.IsNullOrWhiteSpace(mapList);
        IEnumerable<string> candidates = explicitMapList
            ? mapList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : (allowHeldOutForEvalOnly ? HeldOut : DiscoverInstalledMaps());

        foreach (string raw in candidates)
        {
            string m = raw.Trim();
            if (!IsValidMapBasename(m))
            {
                Log?.Invoke($"[maps] rejecting non-basename map name '{m}'");
                continue;
            }
            bool isHeldOut = HeldOut.Contains(m, StringComparer.OrdinalIgnoreCase);
            if (allowHeldOutForEvalOnly && !isHeldOut)
            {
                Log?.Invoke($"[maps] EVAL HELD-OUT: skipping non-held-out map {m}");
                continue;
            }
            if (Excluded.Contains(m, StringComparer.OrdinalIgnoreCase))
            {
                if (!explicitMapList)
                {
                    Log?.Invoke($"[maps] {m} is excluded from neural rotation pending nav-bake repair");
                    continue;
                }
                Log?.Invoke($"[maps] WARNING: explicitly testing excluded map {m}");
            }
            if (isHeldOut)
            {
                if (!allowHeldOutForEvalOnly)
                {
                    Log?.Invoke($"[maps] {m} is held out for eval — not training on it");
                    continue;
                }
                Log?.Invoke($"[maps] EVAL HELD-OUT: including unseen eval map {m}");
            }
            if (!_vfs.Exists($"maps/{m}.bsp"))
            {
                Log?.Invoke($"[maps] {m} is not installed — skipping");
                continue;
            }
            if (!allowHeldOutForEvalOnly && _heldOutBspDigests.Count > 0)
            {
                string? bspSha = GetBspSha256(m);
                if (!string.IsNullOrEmpty(bspSha) && _heldOutBspDigests.Contains(bspSha))
                {
                    Log?.Invoke($"[maps] rejecting '{m}': BSP SHA-256 {bspSha[..12]} matches a held-out eval map (renamed alias)");
                    continue;
                }
            }
            _pool.Add(m);
        }

        if (_pool.Count == 0)
            throw new InvalidOperationException(
                allowHeldOutForEvalOnly
                    ? $"no held-out eval maps installed under {dataRoot} (held out: {string.Join(", ", HeldOut)})"
                    : $"no trainable maps under {dataRoot} (held out: {string.Join(", ", HeldOut)})");
    }

    /// <summary>Every map with a canonical <c>maps/&lt;name&gt;.bsp</c> entry in the mounted content.</summary>
    private IEnumerable<string> DiscoverInstalledMaps()
    {
        // Discover canonical BSP map stems from maps/<name>.bsp inside installed .pk3 archives (rather than
        // .pk3 filenames, which can differ such as vampy_TarxMini_v2.pk3 -> maps/TarxMini.bsp), plus any loose
        // or .pk3dir maps mounted in the VFS, deduplicating case-insensitively in deterministic sorted order.
        var discovered = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void TryAddBspPath(string rawPath, bool overwriteCase)
        {
            if (string.IsNullOrEmpty(rawPath)) return;
            string norm = rawPath.Replace('\\', '/').TrimStart('/');
            if (!norm.StartsWith("maps/", StringComparison.OrdinalIgnoreCase)
                || !norm.EndsWith(".bsp", StringComparison.OrdinalIgnoreCase))
                return;
            string stem = norm.Substring(5, norm.Length - 9);
            if (string.IsNullOrEmpty(stem) || stem[0] == '_' || !IsValidMapBasename(stem))
                return;
            if (overwriteCase || !discovered.ContainsKey(stem))
                discovered[stem] = stem;
        }

        void ScanPk3Directory(string dir)
        {
            if (!System.IO.Directory.Exists(dir)) return;
            // Ascending sort matches VirtualFileSystem.BuildGameDirMounts: later packs take precedence.
            foreach (string pk3 in System.IO.Directory.EnumerateFiles(dir, "*.pk3")
                .OrderBy(p => System.IO.Path.GetFileName(p), StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    using System.IO.Compression.ZipArchive zip = System.IO.Compression.ZipFile.OpenRead(pk3);
                    foreach (System.IO.Compression.ZipArchiveEntry entry in zip.Entries)
                        TryAddBspPath(entry.FullName, overwriteCase: true);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    Log?.Invoke($"[maps] skipping unreadable pack '{System.IO.Path.GetFileName(pk3)}': {ex.Message}");
                }
            }
        }

        ScanPk3Directory(System.IO.Path.Combine(_dataRoot, "maps"));
        ScanPk3Directory(_dataRoot);
        foreach (string vpath in _vfs.Find("maps/", "bsp"))
            TryAddBspPath(vpath, overwriteCase: false);

        return discovered.Values
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ThenBy(n => n, StringComparer.Ordinal);
    }

    /// <summary>
    /// The prepared form of <paramref name="name"/>, building it on first use. Returns null when the map
    /// has no usable waypoint graph to draw episode endpoints from.
    /// </summary>
    public PreparedMap? Prepare(string name)
    {
        if (!IsValidMapBasename(name))
            throw new InvalidOperationException($"invalid map name '{name}' (must be a plain basename)");
        bool isHeldOut = HeldOut.Contains(name, StringComparer.OrdinalIgnoreCase);
        if (!IncludesHeldOutForEval && isHeldOut)
            throw new InvalidOperationException($"map '{name}' is held out for evaluation and cannot be prepared in training mode");
        if (IncludesHeldOutForEval && !isHeldOut)
            throw new InvalidOperationException($"map '{name}' is not in the held-out evaluation split");

        if (_prepared.TryGetValue(name, out PreparedMap? cached))
        {
            Touch(name);
            return cached;
        }

        string bspPath = $"maps/{name}.bsp";
        if (!_vfs.Exists(bspPath)) return null;

        // Before the work, not after. Hosts on the Windows box wedge CPU-pinned at ~100 MB during map
        // loading, and a completion-only log cannot name the map they wedged in -- the last line shows what
        // finished, never what is stuck. This line is the difference between "it hangs somewhere in map
        // prepare" and knowing which map.
        Log?.Invoke($"[maps] preparing {name}...");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        byte[] bspBytes = _vfs.ReadBytes(bspPath);
        string bspSha256 = Convert.ToHexString(SHA256.HashData(bspBytes)).ToLowerInvariant();
        _mapBspDigests[name] = bspSha256;
        if (!IncludesHeldOutForEval && _heldOutBspDigests.Contains(bspSha256))
            throw new InvalidOperationException(
                $"map '{name}' matches held-out BSP digest {bspSha256} and cannot be prepared in training mode");
        BspData bsp = BspReader.Read(bspBytes);
        BspCollisionBuilder.Result built = BspCollisionBuilder.Build(bsp);

        // Anchors come from the waypoint graph. It is training SCAFFOLDING and never a policy input: it
        // decides WHERE to run, never how. Using it here is what makes an episode a route a player could
        // actually take, rather than two random points that may be inside a wall.
        var anchors = new List<Vector3>();
        string wpPath = $"maps/{name}.waypoints";
        if (_vfs.Exists(wpPath))
        {
            WaypointNetwork net = WaypointNetwork.LoadFromText(_vfs.ReadText(wpPath));
            foreach (Waypoint w in net.Nodes)
                anchors.Add(w.Center + new Vector3(0f, 0f, 24f));
        }
        // Fall back to the map's own spawn points and item pickups when there is no waypoint graph.
        //
        // Both are hand-placed by the mapper at standable, reachable positions -- that is what they are FOR
        // -- so they satisfy the one thing an anchor has to be. They are sparser and less evenly spread than
        // a waypoint graph, which is why they are the fallback rather than the default, but a map with no
        // waypoints was previously skipped outright: eggandbacon, a large room with obstacles and the most
        // useful simple map in the pool, never appeared in training at all.
        //
        // Reachability is not assumed from this. NextEpisode still floods the baked field from the target
        // and rejects any pair it cannot route between, so a badly placed anchor costs a redraw, not a
        // broken episode.
        if (anchors.Count < 4)
        {
            foreach (Dictionary<string, string> e in bsp.Entities)
            {
                if (!e.TryGetValue("classname", out string? cn) || cn is null) continue;
                if (!IsAnchorEntity(cn)) continue;
                if (!e.TryGetValue("origin", out string? os) || !TryVec(os, out Vector3 at)) continue;
                anchors.Add(at + new Vector3(0f, 0f, 24f));
            }
            if (anchors.Count >= 4)
                Log?.Invoke($"[maps] {name} has no waypoint graph; using {anchors.Count} spawn/item anchors");
        }

        if (anchors.Count < 4)
        {
            Log?.Invoke($"[maps] {name} has no usable anchors ({anchors.Count}) — skipping");
            return null;
        }

        var entities = new List<EntityDict>();
        foreach (Dictionary<string, string> e in bsp.Entities)
        {
            if (!e.TryGetValue("classname", out string? cn) || cn is null) continue;
            var d = new EntityDict(cn);
            if (e.TryGetValue("origin", out string? os) && TryVec(os, out Vector3 origin)) d.Origin = origin;
            foreach (KeyValuePair<string, string> kv in e)
                if (!kv.Key.Equals("classname", StringComparison.OrdinalIgnoreCase))
                    d.Fields[kv.Key] = kv.Value;
            entities.Add(d);
        }

        bool q3compat = _vfs.Exists($"maps/{name}.arena") || _vfs.Exists($"maps/{name}.defi");
        List<Entity> bakeEntities = BuildNavBakeEntities(entities, built.Submodels, q3compat);

        ulong hash = NavFieldIo.GeometryHash(built.World);
        _mapGeometryHashes[name] = hash;
        if (Excluded.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            int bspWorldBrushes = bsp.Models.Length > 0 ? bsp.Models[0].BrushCount : bsp.Brushes.Length;
            Log?.Invoke($"[maps] {name} collision expansion: {bspWorldBrushes:N0} BSP world brushes -> " +
                        $"{built.World.Brushes.Count:N0} runtime brushes " +
                        $"({Math.Max(0, built.World.Brushes.Count - bspWorldBrushes):N0} patch/derived)");
        }
        NavField? field = TryReadCachedField(name, hash);
        bool fromCache = field is not null;
        if (field is null)
            field = ReadOrBakeField(name, hash, built.World, bakeEntities);
        field.BindCollisionWorld(built.World);
        field.BindLethalHurtBoxes(bakeEntities);

        var surfaces = BspSurfaceBuilder.BuildAll(bsp, maxDop: BakeThreads);
        var worldTrace = new TraceService(built.World);
        var spawns = HazardCurriculumEnabled ? new HazardIndex() : null;
        MapGeometryProfile geometryProfile = ComputeGeometryProfile(field, worldTrace, spawns);
        _geometryProfiles[name] = geometryProfile;

        sw.Stop();
        var prepared = new PreparedMap
        {
            Name = name,
            BspSha256 = bspSha256,
            Bsp = bsp,
            World = built.World,
            Submodels = built.Submodels,
            Surfaces = surfaces,
            Field = field,
            Anchors = anchors,
            Entities = entities,
            WorldTrace = worldTrace,
            GeometryProfile = geometryProfile,
            Hazards = spawns,
        };
        _prepared[name] = prepared;
        Touch(name);
        Evict();
        Log?.Invoke($"[maps] prepared {name} in {sw.Elapsed.TotalMilliseconds:F0} ms " +
                    $"({anchors.Count} anchors, {field.OccupiedColumns} columns, {field.SpanCount} spans, " +
                    $"field {(fromCache ? "cached" : "baked")})");
        return prepared;
    }

    /// <summary>
    /// Entity classes whose origin is a position a player can stand at.
    ///
    /// <para>Spawn points first, because a mapper guarantees those are legal standing positions. Item and
    /// weapon pickups are placed where a player is expected to run, which is the same property an episode
    /// endpoint wants. Deliberately NOT included: projectiles, triggers, lights, and anything whose origin
    /// is a brush centre rather than a floor position.</para>
    /// </summary>
    private static bool IsAnchorEntity(string classname) =>
        classname.StartsWith("info_player_", StringComparison.OrdinalIgnoreCase)
        || classname.StartsWith("item_", StringComparison.OrdinalIgnoreCase)
        || classname.StartsWith("weapon_", StringComparison.OrdinalIgnoreCase);

    /// <summary>Mark a map as most recently used.</summary>
    private void Touch(string name)
    {
        _residentOrder.Remove(name);
        _residentOrder.Add(name);
    }

    /// <summary>Drop least-recently-used maps until at most <see cref="MaxResidentMaps"/> remain.</summary>
    private void Evict()
    {
        while (_residentOrder.Count > _maxResidentMaps && _residentOrder.Count > 1)
        {
            string victim = _residentOrder[0];
            _residentOrder.RemoveAt(0);
            if (_prepared.Remove(victim, out PreparedMap? evicted) && ReferenceEquals(evicted.Field, _distCacheField))
            {
                _distCache.Clear();
                _distCacheField = null;
                _distCacheStamp = default;
            }
            Log?.Invoke($"[maps] evicted {victim} ({_residentOrder.Count} resident)");
        }
    }

    /// <summary>
    /// Draw the next episode: a map, an origin and a target far enough apart to be a route.
    ///
    /// <para>The pair is rejected and redrawn when the target is not reachable from the origin through the
    /// baked field. An unreachable pair is not a hard episode, it is an impossible one, and a curriculum
    /// full of impossible episodes teaches the policy that arriving is not achievable.</para>
    /// </summary>
    /// <summary>
    /// Restrict draws to these maps, or empty for the whole pool. Names only; the held-out split is still
    /// refused even if named here.
    /// </summary>
    public string[] Only = Array.Empty<string>();

    // =============================================================================================
    // course acceptance
    //
    // Measured on stage 2 with --stuck-report: of 396 agents that timed out, 11.6% were standing at
    // geodesic distance 0 from a target several hundred qu over their heads, and 27.3% were somewhere the
    // goal was no longer reachable from at all. Both are unwinnable by construction, and together they were
    // about a fifth of every agent-episode on the stage. A policy cannot train its way out of either.
    // =============================================================================================

    /// <summary>
    /// How many candidates each acceptance test threw out, and how many routes survived.
    /// </summary>
    /// <remarks>
    /// Reported rather than assumed. A filter that silently never fires looks exactly like a filter that
    /// works, and the downstream arrival rate cannot tell them apart: run-to-run spread on an 800
    /// agent-episode bench is about 2.5 points, which is larger than the effect any one of these should have.
    /// </remarks>
    public long RejectedUntouchable, RejectedStepUp, RejectedExposed, RejectedLethalPlacement, AcceptedRoutes;

    /// <summary>
    /// Whether the acceptance tests run at all. Off restores the pre-filter course pool exactly, so the
    /// filters can be A/B'd as a single binary difference over the same seeds rather than across builds.
    /// </summary>
    public bool FiltersEnabled = true;

    /// <summary>One line of <see cref="RejectedUntouchable"/> and friends, for a bench summary.</summary>
    public string FilterStats()
    {
        long seen = RejectedUntouchable + RejectedStepUp + RejectedExposed + AcceptedRoutes;
        if (seen == 0 && FallbackDraws == 0 && RejectedLethalPlacement == 0)
            return "course filters: no candidates seen";
        float Pct(long v) => seen > 0 ? v * 100f / seen : 0f;
        return $"course filters: accepted {AcceptedRoutes} ({Pct(AcceptedRoutes):F1}%), "
             + $"rejected untouchable-target {RejectedUntouchable} ({Pct(RejectedUntouchable):F1}%), "
             + $"step-up {RejectedStepUp} ({Pct(RejectedStepUp):F1}%), "
             + $"exposed-route {RejectedExposed} ({Pct(RejectedExposed):F1}%), "
             + $"lethal-placement {RejectedLethalPlacement}, "
             + $"fallback {FallbackDraws}; "
             + $"draws by tier [strict {RelaxedDraws[0]}, no-step-bound {RelaxedDraws[1]}, "
             + $"no-exposure {RelaxedDraws[2]}, unfiltered {RelaxedDraws[3]}]; "
             + $"maps {MapDrawCounts.Count}/{_pool.Count}";
    }

    /// <summary>
    /// Can a player standing on the surface the route floods from actually touch this target?
    /// </summary>
    /// <remarks>
    /// Targets are anchored to map entities, and plenty of them sit on geometry the baker never marked
    /// standable -- a railing, a thin ledge, a crate. The flood then roots at the floor <i>underneath</i>,
    /// so the bot navigates correctly to distance 0, stands there, and fails the arrival test forever
    /// because that is a 3D radius check against a point 350 qu overhead.
    ///
    /// <para>Standing directly beneath the target spends none of the radius horizontally, so the whole of
    /// it is available vertically. That makes this the most generous form of the test the runtime will
    /// actually apply: anything this rejects was genuinely impossible.</para>
    /// </remarks>
    public static bool TargetIsTouchable(NavField field, Vector3 target)
    {
        if (!field.TrySampleBelow(target, out FloorSpan span)) return false;
        float originZ = span.FloorZ - SpawnSystem.PlayerMins.Z;
        return MathF.Abs(target.Z - originZ) <= TrainingEnv.ArriveRadius;
    }

    /// <summary>Spacing of the walk along a candidate route, in qu. Finer than a nav cell diagonal.</summary>
    private const float RouteSampleSpacing = 48f;

    /// <summary>Cap on route samples, so a pathological descent cannot spin. 96 x 48 qu covers 4600 qu.</summary>
    private const int RouteSampleLimit = 96;

    /// <summary>A drop this deep or deeper cannot be climbed back up without a jump pad or a weapon.</summary>
    private const float UnrecoverableDrop = 128f;

    /// <summary>Lateral probe distance when testing what a route runs alongside, in qu (one nav cell).</summary>
    private const float LedgeProbe = 32f;

    /// <summary>
    /// Reject if more than this share of route samples sit beside space the goal is unreachable from.
    /// </summary>
    private const float MaxExposedShare = 0.25f;

    private enum RouteShapeResult { Ok = 0, StepUp = 1, Exposed = 2 }

    /// <summary>
    /// True when the walked route from <paramref name="spawn"/> fails the lateral exposure filter
    /// (flagging lethal/void/harmful/lava/slime/hurt hazards before the <see cref="UnrecoverableDrop"/> threshold,
    /// treating open missing lateral floors as exposed unless a solid wall guards the edge, and exempting
    /// transit crossings strictly when THIS route traverses a verified warp edge — Wave 16 F2).
    /// </summary>
    public static bool IsRouteExposed(NavField field, NavDistanceField dist, Vector3 spawn,
        CollisionWorld? world = null, MapFeatures? features = null)
        => EvaluateRouteShape(field, dist, spawn, float.PositiveInfinity, testExposure: true,
               world is not null ? new TraceService(world) : null, features) == RouteShapeResult.Exposed;

    private const NavContent LateralHazardMask =
        NavContent.Lethal | NavContent.Void | NavContent.Harmful | NavContent.Lava | NavContent.Slime;

    /// <summary>
    /// Single-pass route shape check fusing step-up bounding and hazard / unrecoverable-drop / missing-floor exposure
    /// along the geodesic descent, avoiding walking <see cref="NavDistanceField.PointAlongRoute"/> twice per candidate.
    /// </summary>
    private static RouteShapeResult EvaluateRouteShape(NavField field, NavDistanceField dist, Vector3 spawn,
        float maxStepUp, bool testExposure, TraceService? worldTrace = null, MapFeatures? features = null)
    {
        bool checkStep = !float.IsPositiveInfinity(maxStepUp);
        if (!checkStep && !testExposure) return RouteShapeResult.Ok;

        ReadOnlySpan<float> dxs = stackalloc float[] { 1f, 0.707f, 0f, -0.707f, -1f, -0.707f, 0f, 0.707f };
        ReadOnlySpan<float> dys = stackalloc float[] { 0f, 0.707f, 1f, 0.707f, 0f, -0.707f, -1f, -0.707f };

        Vector3 cur = spawn;
        float prevFloor = field.GroundHeight(cur, cur.Z);
        int samples = 0, exposed = 0;

        for (int i = 0; i < RouteSampleLimit; i++)
        {
            Vector3 next = dist.PointAlongRoute(cur, RouteSampleSpacing);
            bool hasNext = (next - cur).LengthSquared() >= 1f;
            // Exempt transit crossings strictly when THIS route step traverses a verified registered warp edge.
            bool transitCrossing = dist.RouteStepUsesVerifiedTransit(cur, RouteSampleSpacing);

            if (testExposure)
            {
                samples++;
                if (!transitCrossing)
                {
                    Vector3 mins = SpawnSystem.PlayerMins;
                    Vector3 maxs = SpawnSystem.PlayerMaxs;
                    for (int d = 0; d < 8; d++)
                    {
                        var probe = new Vector3(cur.X + dxs[d] * LedgeProbe, cur.Y + dys[d] * LedgeProbe, cur.Z);
                        if (!field.TrySampleBelow(probe, out FloorSpan span))
                        {
                            // Wave 16 F2: missing lateral floor counts as exposure unless a solid wall guards it
                            // or physical downward trace confirms a survivable non-lethal floor within UnrecoverableDrop.
                            if (IsMissingLateralFloorExposed(field, worldTrace, features, cur, probe, prevFloor))
                            {
                                exposed++;
                                break;
                            }
                            continue;
                        }

                        // Check lethal/harmful/void/lava/slime flags and hurt-box overlap BEFORE UnrecoverableDrop
                        // so any shallow drop (e.g. -48 qu) into lava, slime, or trigger_hurt is always flagged exposed.
                        bool lateralHazard = span.Has(LateralHazardMask);
                        Vector3 probeLanding = new(probe.X, probe.Y, span.FloorZ + NavDistanceField.OriginAboveFloor);
                        if (!lateralHazard)
                        {
                            Vector3 probeAtCurZ = new(probe.X, probe.Y, prevFloor + NavDistanceField.OriginAboveFloor);
                            if (NavDistanceField.OverlapsHurtVolume(probeLanding + mins, probeLanding + maxs, features)
                                || NavDistanceField.SweptHullOverlapsHurtVolume(probeAtCurZ, probeLanding, mins, maxs, features))
                            {
                                lateralHazard = true;
                            }
                            else if (worldTrace is not null)
                            {
                                int pc = worldTrace.PointContents(probeLanding)
                                    | worldTrace.PointContents(new Vector3(probe.X, probe.Y, span.FloorZ + 4f));
                                if ((pc & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
                                    lateralHazard = true;
                            }
                        }

                        if (lateralHazard)
                        {
                            if (worldTrace is null || !IsLateralEdgeBlockedBySolidWall(worldTrace, cur, probe, prevFloor))
                            {
                                exposed++;
                                break;
                            }
                            continue;
                        }

                        if (prevFloor - span.FloorZ < UnrecoverableDrop) continue;
                        if (worldTrace is not null && IsLateralEdgeBlockedBySolidWall(worldTrace, cur, probe, prevFloor))
                            continue;
                        var landing = new Vector3(probe.X, probe.Y, span.FloorZ + 1f);
                        if (dist.DistanceAt(landing) >= NavDistanceField.Unreachable) { exposed++; break; }
                    }
                }
            }

            if (!hasNext) break;

            float nextFloor = field.GroundHeight(next, next.Z);
            if (checkStep && nextFloor - prevFloor > maxStepUp)
                return RouteShapeResult.StepUp;

            prevFloor = nextFloor;
            cur = next;
        }

        if (testExposure && samples > 0 && exposed / (float)samples > MaxExposedShare)
            return RouteShapeResult.Exposed;

        return RouteShapeResult.Ok;
    }

    private static bool IsMissingLateralFloorExposed(NavField field,
        TraceService? worldTrace, MapFeatures? features, Vector3 cur, Vector3 probe, float prevFloor)
    {
        Vector3 mins = SpawnSystem.PlayerMins;
        Vector3 maxs = SpawnSystem.PlayerMaxs;

        if (worldTrace is not null)
        {
            if (IsLateralEdgeBlockedBySolidWall(worldTrace, cur, probe, prevFloor))
                return false;

            // Physical downward check distinguishes true open void / lethal drop (>= UnrecoverableDrop)
            // from stairs, raised curbs, or thin floor seams missed by the 32-qu NavField lattice.
            Vector3 top = new(probe.X, probe.Y, prevFloor + 24f);
            Vector3 bottom = new(probe.X, probe.Y, prevFloor - UnrecoverableDrop);
            TraceResult down = worldTrace.Trace(top, Vector3.Zero, Vector3.Zero, bottom, MoveFilter.WorldOnly, null);
            if (down.StartSolid || down.AllSolid)
                return false;
            if (down.Fraction < 1f)
            {
                if ((down.DpHitContents & (SuperContents.Sky | SuperContents.Lava | SuperContents.Slime)) != 0
                    || (down.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) != 0)
                {
                    return true;
                }
                int pc = worldTrace.PointContents(down.EndPos + new Vector3(0f, 0f, 4f));
                if ((pc & (SuperContents.Sky | SuperContents.Lava | SuperContents.Slime)) != 0)
                    return true;
                Vector3 settled = new(probe.X, probe.Y, down.EndPos.Z + NavDistanceField.OriginAboveFloor);
                if (NavDistanceField.SweptHullOverlapsHurtVolume(top, settled, mins, maxs, features)
                    || NavDistanceField.OverlapsHurtVolume(settled + mins, settled + maxs, features))
                    return true;
                return false;
            }
            return true;
        }

        Vector3 probeOrg = new(probe.X, probe.Y, prevFloor + NavDistanceField.OriginAboveFloor);
        if (NavDistanceField.OverlapsHurtVolume(probeOrg + mins, probeOrg + maxs, features))
            return true;

        // Geometry-less fallback: a non-empty column whose spans are all above probe.Z + StepHeight
        // represents an upper platform/wall, whereas an empty column is an open missing floor.
        if (field.TryCell(probe, out int pcx, out int pcy) && field.Column(pcx, pcy).Length > 0)
            return false;
        return true;
    }

    private static bool IsLateralEdgeBlockedBySolidWall(TraceService trace, Vector3 cur, Vector3 probe, float floorZ)
        => IsBlockedAtHeight(trace, cur, probe, floorZ + 24f)
        || IsBlockedAtHeight(trace, cur, probe, floorZ + 48f);

    private static bool IsBlockedAtHeight(TraceService trace, Vector3 cur, Vector3 probe, float z)
    {
        Vector3 a = new(cur.X, cur.Y, z);
        Vector3 b = new(probe.X, probe.Y, z);
        int pc = trace.PointContents(b);
        if ((pc & SuperContents.Solid) != 0 && (pc & SuperContents.Sky) == 0)
            return true;
        TraceResult tr = trace.Trace(a, Vector3.Zero, Vector3.Zero, b, MoveFilter.WorldOnly, null);
        if (tr.StartSolid || tr.AllSolid)
            return true;
        return tr.Fraction < 0.99f
            && (tr.DpHitContents & SuperContents.Sky) == 0
            && (tr.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) == 0;
    }

    /// <summary>
    /// Wave 11 R6: true when the walked geodesic route from <paramref name="spawn"/> to <paramref name="target"/>
    /// spans multi-level elevation (&gt;= 160 qu) or runs adjacent to void/missing-floor/lava/slime/sheer-drop
    /// hazards. Used strictly for training-only S6 route mixing; never relaxes held-out map exclusion or filters.
    /// </summary>
    public static bool RouteIsHazardOrMultiLevel(NavField field, NavDistanceField dist, Vector3 spawn, Vector3 target)
    {
        if (MathF.Abs(target.Z - spawn.Z) >= 160f)
            return true;

        ReadOnlySpan<float> dxs = stackalloc float[] { 1f, 0f, -1f, 0f };
        ReadOnlySpan<float> dys = stackalloc float[] { 0f, 1f, 0f, -1f };

        Vector3 cur = spawn;
        float startFloor = field.GroundHeight(cur, cur.Z);
        float minFloor = startFloor;
        float maxFloor = startFloor;

        for (int i = 0; i < 48; i++)
        {
            float curFloor = field.GroundHeight(cur, cur.Z);
            if (curFloor < minFloor) minFloor = curFloor;
            if (curFloor > maxFloor) maxFloor = curFloor;
            if (maxFloor - minFloor >= 160f)
                return true;

            for (int d = 0; d < 4; d++)
            {
                for (int r = 0; r < 2; r++)
                {
                    float distLat = r == 0 ? 64f : 96f;
                    var probe = new Vector3(cur.X + dxs[d] * distLat, cur.Y + dys[d] * distLat, cur.Z);
                    if (!field.TrySampleBelow(probe, out FloorSpan sp))
                        return true; // missing floor / void edge
                    if (sp.Has(NavContent.Lethal | NavContent.Harmful | NavContent.Void))
                        return true;
                    if (curFloor - sp.FloorZ >= 192f)
                        return true; // sheer drop-off
                }
            }

            Vector3 next = dist.PointAlongRoute(cur, 64f);
            if ((next - cur).LengthSquared() < 1f) break;
            cur = next;
        }

        return false;
    }

    /// <summary>
    /// Wave 11 R6 training-only draw: pick a validated training-map episode whose route is hazard-adjacent or
    /// multi-level (&gt;= 160 qu vertical span), strictly preserving held-out map exclusion and course filters.
    /// </summary>
    public (PreparedMap Map, Vector3 Spawn, Vector3 Target, NavDistanceField Distance)? NextHazardOrMultiLevelEpisode(
        Random rng, float minRouteLength = 700f, float maxRouteLength = float.PositiveInfinity,
        float maxStepUp = float.PositiveInfinity)
    {
        int maxAttempts = Math.Max(12, Math.Min(32, Only.Length > 0 ? Only.Length * 2 : _pool.Count));
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            string? name = PickScheduledMap(rng);
            if (name is null) break;
            PreparedMap? map = Prepare(name);
            if (map is null) continue;

            Vector3 target = map.Anchors[rng.Next(map.Anchors.Count)];
            if (FiltersEnabled && !TargetIsTouchable(map.Field, target))
            { RejectedUntouchable++; continue; }
            NavDistanceField probe = GetOrBuildDistanceField(map.Field, target, out bool cached);
            if (probe.ReachedSpans < 32) continue;

            for (int pick = 0; pick < 24; pick++)
            {
                Vector3 spawn = map.Anchors[rng.Next(map.Anchors.Count)];
                float d = probe.DistanceAt(spawn);
                if (d >= NavDistanceField.Unreachable || d < minRouteLength || d > maxRouteLength) continue;
                if (FiltersEnabled)
                {
                    TraceService wt = map.WorldTrace ??= new TraceService(map.World);
                    RouteShapeResult shape = EvaluateRouteShape(map.Field, probe, spawn, maxStepUp, testExposure: true, wt);
                    if (shape == RouteShapeResult.StepUp) { RejectedStepUp++; continue; }
                    if (shape == RouteShapeResult.Exposed) { RejectedExposed++; continue; }
                }
                if (!RouteIsHazardOrMultiLevel(map.Field, probe, spawn, target))
                    continue;
                AcceptedRoutes++;
                RelaxedDraws[0]++;
                LastDrawFilterTier = 0;
                NextRouteId++;
                MapDrawCounts.TryGetValue(map.Name, out int c);
                MapDrawCounts[map.Name] = c + 1;
                return (map, spawn, target, cached ? probe : probe.DetachCopy());
            }
        }
        return null;
    }

    /// <summary>Wave 11 R6 training-only draw on an already-prepared map for hazard-adjacent or multi-level routes.</summary>
    public (Vector3 Spawn, Vector3 Target, NavDistanceField Distance)? NextHazardOrMultiLevelRouteOn(
        PreparedMap map, Random rng, float minRouteLength = 700f,
        float maxRouteLength = float.PositiveInfinity,
        float maxStepUp = float.PositiveInfinity,
        float[]? destDistBuffer = null,
        int[]? destNextBuffer = null)
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            Vector3 target = map.Anchors[rng.Next(map.Anchors.Count)];
            if (FiltersEnabled && !TargetIsTouchable(map.Field, target)) { RejectedUntouchable++; continue; }
            NavDistanceField probe = GetOrBuildDistanceField(map.Field, target, out bool cached);
            if (probe.ReachedSpans < 32) continue;

            for (int pick = 0; pick < 24; pick++)
            {
                Vector3 spawn = map.Anchors[rng.Next(map.Anchors.Count)];
                float d = probe.DistanceAt(spawn);
                if (d >= NavDistanceField.Unreachable || d < minRouteLength || d > maxRouteLength) continue;
                if (FiltersEnabled)
                {
                    TraceService wt = map.WorldTrace ??= new TraceService(map.World);
                    RouteShapeResult shape = EvaluateRouteShape(map.Field, probe, spawn, maxStepUp, testExposure: true, wt);
                    if (shape == RouteShapeResult.StepUp) { RejectedStepUp++; continue; }
                    if (shape == RouteShapeResult.Exposed) { RejectedExposed++; continue; }
                }
                if (!RouteIsHazardOrMultiLevel(map.Field, probe, spawn, target))
                    continue;
                AcceptedRoutes++;
                return (spawn, target, cached ? probe : probe.DetachCopy(destDistBuffer, destNextBuffer));
            }
        }
        return null;
    }

    // =============================================================================================
    // Wave 22 W22-F1 & W22-F5: Map-Name-Agnostic Geometry Profile, Verified Successor-Chain
    // Route Analysis, Cross-Map Eligible Pool Redraw, and Realized Exposure Accounting
    // =============================================================================================

    private const float MaxConstrainedClimbDz = 72f;
    private const int RouteGeometryWalkLimit = 512;

    /// <summary>
    /// Compute the map-name-agnostic <see cref="MapGeometryProfile"/> once from a map's <see cref="NavField"/>
    /// spans (and optional <see cref="TraceService"/> for wall-occlusion and missing-floor verification).
    /// Zero hot-path cost (Wave 22 W22-F1 / W22-F5).
    /// </summary>
    public static MapGeometryProfile ComputeGeometryProfile(NavField field, TraceService? worldTrace = null)
        => ComputeGeometryProfile(field, worldTrace, null);

    private static MapGeometryProfile ComputeGeometryProfile(NavField field, TraceService? worldTrace, HazardIndex? spawns)
    {
        int w = field.Width, h = field.Height;
        ReadOnlySpan<int> dxs = stackalloc int[] { 1, 1, 0, -1, -1, -1, 0, 1 };
        ReadOnlySpan<int> dys = stackalloc int[] { 0, 1, 1, 1, 0, -1, -1, -1 };

        int eligible = 0;
        int exposedVoid = 0;
        int exposedLava = 0;
        int exposedSlime = 0;
        int climbSpans = 0;
        bool checkLiquid = worldTrace is not null && worldTrace.HasLiquidBrushes;

        for (int cy = 0; cy < h; cy++)
        {
            for (int cx = 0; cx < w; cx++)
            {
                ReadOnlySpan<FloorSpan> col = field.Column(cx, cy);
                if (col.Length == 0) continue;
                Vector3 curPt = field.CellCentre(cx, cy);

                for (int si = 0; si < col.Length; si++)
                {
                    ref readonly FloorSpan sp = ref col[si];
                    if (!sp.Has(NavContent.Standable) || sp.Has(LateralHazardMask))
                        continue;

                    eligible++;
                    float floorZ = sp.FloorZ;
                    bool spanVoid = false;
                    bool spanLava = false;
                    bool spanSlime = false;
                    bool spanClimb = false;

                    for (int d = 0; d < 8; d++)
                    {
                        if (spanVoid && spanLava && spanSlime && spanClimb)
                            break;

                        int nx = cx + dxs[d];
                        int ny = cy + dys[d];
                        bool inBounds = (uint)nx < (uint)w && (uint)ny < (uint)h;
                        Vector3 nbrPt = inBounds
                            ? field.CellCentre(nx, ny)
                            : new Vector3(curPt.X + dxs[d] * NavField.CellSize, curPt.Y + dys[d] * NavField.CellSize, 0f);

                        int wallState = 0; // 0 = unknown, 1 = open, 2 = blocked
                        bool IsOpenLateralEdge()
                        {
                            if (worldTrace is null) return true;
                            if (wallState == 0)
                                wallState = IsLateralEdgeBlockedBySolidWall(worldTrace, curPt, nbrPt, floorZ) ? 2 : 1;
                            return wallState == 1;
                        }

                        if (!inBounds)
                        {
                            if (!spanVoid && worldTrace is not null && IsOpenLateralEdge()
                                && CheckMissingFloorDropKind(worldTrace, null, nbrPt, floorZ, out bool dropLava, out bool dropSlime))
                            {
                                if (dropLava) spanLava = true;
                                else if (dropSlime) spanSlime = true;
                                else spanVoid = true;
                            }
                            continue;
                        }

                        ReadOnlySpan<FloorSpan> ncol = field.Column(nx, ny);

                        // Check constrained upward climb edge into an 8-neighbor standable span.
                        if (!spanClimb && ncol.Length > 0)
                        {
                            for (int ni = 0; ni < ncol.Length; ni++)
                            {
                                ref readonly FloorSpan up = ref ncol[ni];
                                if (!up.Has(NavContent.Standable) || up.Has(LateralHazardMask))
                                    continue;
                                float dz = up.FloorZ - floorZ;
                                if (dz > BotNavigation.StepHeight && dz <= MaxConstrainedClimbDz
                                    && up.Clearance >= NavField.MinStandClearance)
                                {
                                    if (worldTrace is null || !IsBlockedAtHeight(worldTrace, curPt, nbrPt, up.FloorZ + 24f))
                                    {
                                        spanClimb = true;
                                        break;
                                    }
                                }
                            }
                        }

                        // Find highest span at or below floorZ + StepHeight (Column is sorted highest floor first).
                        int belowIdx = -1;
                        float probeMaxZ = floorZ + BotNavigation.StepHeight;
                        for (int ni = 0; ni < ncol.Length; ni++)
                        {
                            if (ncol[ni].FloorZ <= probeMaxZ)
                            {
                                belowIdx = ni;
                                break;
                            }
                        }

                        if (belowIdx < 0)
                        {
                            // Missing floor in neighbor column: verify with worldTrace (avoids solid walls).
                            if (worldTrace is not null && (!spanVoid || !spanLava || !spanSlime) && IsOpenLateralEdge())
                            {
                                if (CheckMissingFloorDropKind(worldTrace, null, nbrPt, floorZ, out bool dropLava, out bool dropSlime))
                                {
                                    if (dropLava) spanLava = true;
                                    else if (dropSlime) spanSlime = true;
                                    else spanVoid = true;
                                }
                            }
                            continue;
                        }

                        ref readonly FloorSpan nsp = ref ncol[belowIdx];
                        if (!spanLava && nsp.Has(NavContent.Lava) && IsOpenLateralEdge())
                            spanLava = true;
                        if (!spanSlime && nsp.Has(NavContent.Slime) && IsOpenLateralEdge())
                            spanSlime = true;
                        if (!spanVoid
                            && (nsp.Has(NavContent.Void) || (nsp.Has(NavContent.Lethal) && !nsp.Has(NavContent.Lava)))
                            && IsOpenLateralEdge())
                        {
                            spanVoid = true;
                        }

                        if (checkLiquid && (!spanLava || !spanSlime))
                        {
                            int lpc = worldTrace!.PointLiquidContents(new Vector3(nbrPt.X, nbrPt.Y, floorZ + 4f))
                                | worldTrace.PointLiquidContents(new Vector3(nbrPt.X, nbrPt.Y, nsp.FloorZ + 8f));
                            if ((lpc & SuperContents.Lava) != 0 && IsOpenLateralEdge())
                                spanLava = true;
                            if ((lpc & SuperContents.Slime) != 0 && IsOpenLateralEdge())
                                spanSlime = true;
                        }
                    }

                    if (spanVoid) exposedVoid++;
                    if (spanLava) exposedLava++;
                    if (spanSlime) exposedSlime++;
                    if (spanClimb) climbSpans++;
                    if (spawns is not null && (spanVoid || spanLava || spanSlime || spanClimb))
                    {
                        Vector3 point = new(curPt.X, curPt.Y, floorZ + NavDistanceField.OriginAboveFloor);
                        if (spanVoid) spawns.Void.Add(point);
                        if (spanLava || spanSlime) spawns.Liquid.Add(point);
                        if (spanClimb) spawns.Climb.Add(point);
                    }
                }
            }
        }

        return new MapGeometryProfile(
            eligibleStandableSpans: eligible,
            exposedVoidRimSpans: exposedVoid,
            exposedLavaRimSpans: exposedLava,
            exposedSlimeRimSpans: exposedSlime,
            constrainedClimbSpans: climbSpans,
            worldTraceRefined: worldTrace is not null);
    }

    private static bool CheckMissingFloorDropKind(
        TraceService worldTrace, MapFeatures? features, Vector3 probeXY, float floorZ,
        out bool isLava, out bool isSlime)
    {
        isLava = false;
        isSlime = false;
        Vector3 top = new(probeXY.X, probeXY.Y, floorZ + 24f);
        Vector3 bottom = new(probeXY.X, probeXY.Y, floorZ - UnrecoverableDrop);
        TraceResult down = worldTrace.Trace(top, Vector3.Zero, Vector3.Zero, bottom, MoveFilter.WorldOnly, null);
        if (down.StartSolid || down.AllSolid)
            return false;
        if (down.Fraction < 1f)
        {
            if ((down.DpHitContents & SuperContents.Lava) != 0)
            {
                isLava = true;
                return true;
            }
            if ((down.DpHitContents & SuperContents.Slime) != 0)
            {
                isSlime = true;
                return true;
            }
            if ((down.DpHitContents & SuperContents.Sky) != 0
                || (down.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) != 0)
            {
                return true;
            }
            int pc = worldTrace.PointContents(down.EndPos + new Vector3(0f, 0f, 4f));
            if ((pc & SuperContents.Lava) != 0) { isLava = true; return true; }
            if ((pc & SuperContents.Slime) != 0) { isSlime = true; return true; }
            if ((pc & SuperContents.Sky) != 0) return true;
            if (features is not null)
            {
                Vector3 settled = new(probeXY.X, probeXY.Y, down.EndPos.Z + NavDistanceField.OriginAboveFloor);
                if (NavDistanceField.SweptHullOverlapsHurtVolume(top, settled, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs, features)
                    || NavDistanceField.OverlapsHurtVolume(settled + SpawnSystem.PlayerMins, settled + SpawnSystem.PlayerMaxs, features))
                    return true;
            }
            return false;
        }
        return true; // open void / sheer drop >= UnrecoverableDrop
    }

    /// <summary>
    /// Wave 22 W22-F1 exact successor-chain route geometry analyzer: walks the actual
    /// <see cref="NavDistanceField"/> Dijkstra shortest-path successor chain from <paramref name="spawn"/> to
    /// goal and independently verifies:
    /// <list type="bullet">
    ///   <item><see cref="RouteGeometryFlags.VoidRim"/>: &gt;= 1 span with an exposed 8-neighbor void or sheer missing-floor/drop edge without solid wall;</item>
    ///   <item><see cref="RouteGeometryFlags.LiquidRim"/>: &gt;= 1 span with an exposed 8-neighbor <c>Lava | Slime</c> volume without solid wall;</item>
    ///   <item><see cref="RouteGeometryFlags.ConstrainedClimb"/>: &gt;= 1 connected non-warp upward edge with <c>forwardDz &gt; BotNavigation.StepHeight</c>.</item>
    /// </list>
    /// </summary>
    public static RouteGeometryFlags AnalyzeRouteGeometry(
        NavField field, NavDistanceField dist, Vector3 spawn,
        TraceService? worldTrace = null, MapFeatures? features = null)
    {
        if (!dist.TryResolveSpanIndex(spawn, out int curIdx))
            return RouteGeometryFlags.None;

        int w = field.Width, h = field.Height;
        ReadOnlySpan<int> dxs = stackalloc int[] { 1, 1, 0, -1, -1, -1, 0, 1 };
        ReadOnlySpan<int> dys = stackalloc int[] { 0, 1, 1, 1, 0, -1, -1, -1 };
        const RouteGeometryFlags AllFlags =
            RouteGeometryFlags.VoidRim | RouteGeometryFlags.LiquidRim | RouteGeometryFlags.ConstrainedClimb;
        bool checkLiquid = worldTrace is not null && worldTrace.HasLiquidBrushes;

        RouteGeometryFlags flags = RouteGeometryFlags.None;

        for (int hop = 0; hop < RouteGeometryWalkLimit; hop++)
        {
            if (!dist.TryGetSpanCellAndSettledFloorZ(curIdx, out int cx, out int cy, out float curFloorZ))
                break;

            if ((flags & (RouteGeometryFlags.VoidRim | RouteGeometryFlags.LiquidRim))
                != (RouteGeometryFlags.VoidRim | RouteGeometryFlags.LiquidRim))
            {
                Vector3 curPt = field.CellCentre(cx, cy);
                float probeMaxZ = curFloorZ + BotNavigation.StepHeight;

                for (int d = 0; d < 8; d++)
                {
                    if ((flags & (RouteGeometryFlags.VoidRim | RouteGeometryFlags.LiquidRim))
                        == (RouteGeometryFlags.VoidRim | RouteGeometryFlags.LiquidRim))
                        break;

                    int nx = cx + dxs[d];
                    int ny = cy + dys[d];
                    bool inBounds = (uint)nx < (uint)w && (uint)ny < (uint)h;
                    Vector3 nbrPt = inBounds
                        ? field.CellCentre(nx, ny)
                        : new Vector3(curPt.X + dxs[d] * NavField.CellSize, curPt.Y + dys[d] * NavField.CellSize, 0f);

                    int wallState = 0;
                    bool IsOpenLateralEdge()
                    {
                        if (worldTrace is null) return true;
                        if (wallState == 0)
                            wallState = IsLateralEdgeBlockedBySolidWall(worldTrace, curPt, nbrPt, curFloorZ) ? 2 : 1;
                        return wallState == 1;
                    }

                    if (!inBounds)
                    {
                        if ((flags & RouteGeometryFlags.VoidRim) == 0 && IsOpenLateralEdge())
                        {
                            if (worldTrace is null)
                                flags |= RouteGeometryFlags.VoidRim;
                            else if (CheckMissingFloorDropKind(worldTrace, features, nbrPt, curFloorZ, out bool dl, out bool ds))
                                flags |= (dl || ds) ? RouteGeometryFlags.LiquidRim : RouteGeometryFlags.VoidRim;
                        }
                        continue;
                    }

                    ReadOnlySpan<FloorSpan> ncol = field.Column(nx, ny);
                    int belowIdx = -1;
                    for (int ni = 0; ni < ncol.Length; ni++)
                    {
                        if (ncol[ni].FloorZ <= probeMaxZ)
                        {
                            belowIdx = ni;
                            break;
                        }
                    }

                    if (belowIdx < 0)
                    {
                        if (IsOpenLateralEdge())
                        {
                            if (worldTrace is not null)
                            {
                                if (CheckMissingFloorDropKind(worldTrace, features, nbrPt, curFloorZ, out bool dl, out bool ds))
                                    flags |= (dl || ds) ? RouteGeometryFlags.LiquidRim : RouteGeometryFlags.VoidRim;
                            }
                            else if (ncol.Length == 0)
                            {
                                flags |= RouteGeometryFlags.VoidRim;
                            }
                        }
                        continue;
                    }

                    ref readonly FloorSpan nsp = ref ncol[belowIdx];
                    if ((flags & RouteGeometryFlags.LiquidRim) == 0
                        && nsp.Has(NavContent.Lava | NavContent.Slime)
                        && IsOpenLateralEdge())
                    {
                        flags |= RouteGeometryFlags.LiquidRim;
                    }

                    if ((flags & RouteGeometryFlags.LiquidRim) == 0 && checkLiquid)
                    {
                        int lpc = worldTrace!.PointLiquidContents(new Vector3(nbrPt.X, nbrPt.Y, curFloorZ + 4f))
                            | worldTrace.PointLiquidContents(new Vector3(nbrPt.X, nbrPt.Y, curFloorZ - 24f))
                            | worldTrace.PointLiquidContents(new Vector3(nbrPt.X, nbrPt.Y, nsp.FloorZ + 8f));
                        if ((lpc & (SuperContents.Lava | SuperContents.Slime)) != 0 && IsOpenLateralEdge())
                            flags |= RouteGeometryFlags.LiquidRim;
                    }

                    if ((flags & RouteGeometryFlags.VoidRim) == 0
                        && (nsp.Has(NavContent.Void)
                            || (nsp.Has(NavContent.Lethal) && !nsp.Has(NavContent.Lava))
                            || (curFloorZ - nsp.FloorZ >= UnrecoverableDrop && !nsp.Has(NavContent.Water)))
                        && IsOpenLateralEdge())
                    {
                        flags |= RouteGeometryFlags.VoidRim;
                    }
                }
            }

            int nxtIdx = dist.NextSpanOf(curIdx);
            if (nxtIdx < 0)
                break;

            if ((flags & RouteGeometryFlags.ConstrainedClimb) == 0
                && dist.TryGetSpanEdgeInfo(curIdx, nxtIdx, out _, out float forwardDz, out bool isWarpEdge)
                && !isWarpEdge
                && forwardDz > BotNavigation.StepHeight)
            {
                flags |= RouteGeometryFlags.ConstrainedClimb;
            }

            if (flags == AllFlags)
                break;

            curIdx = nxtIdx;
        }

        return flags;
    }

    /// <summary>True when <paramref name="flags"/> satisfies the verification requirement for <paramref name="category"/>.</summary>
    public static bool RouteFlagsMatchCategory(RouteGeometryFlags flags, HazardRouteCategory category) => category switch
    {
        HazardRouteCategory.VoidRim => (flags & RouteGeometryFlags.VoidRim) != 0,
        HazardRouteCategory.LiquidRim => (flags & RouteGeometryFlags.LiquidRim) != 0,
        HazardRouteCategory.ConstrainedClimb => (flags & RouteGeometryFlags.ConstrainedClimb) != 0,
        _ => true,
    };

    /// <summary>
    /// Return the subset of currently eligible active training maps that possess geometry matching
    /// <paramref name="category"/> (strictly within the active training pool; never held-out maps).
    /// Strictly read-only: uses only already-prepared maps and geometry-hash-verified cached fields,
    /// never triggering cold bakes or disk writes during prescan/eligibility discovery.
    /// </summary>
    public IReadOnlyList<string> GetEligibleMapsForCategory(HazardRouteCategory category, Random? scanRng = null,
        bool allowPrepareUnprofiled = false)
    {
        _ = scanRng;
        _ = allowPrepareUnprofiled;
        List<string> active = CollectActivePoolMaps();
        if (category is HazardRouteCategory.Ordinary or HazardRouteCategory.Long)
            return active;

        PrescanCachedGeometryProfilesIfNeeded();

        var eligible = new List<string>();
        for (int i = 0; i < active.Count; i++)
        {
            string name = active[i];
            if (_geometryProfiles.TryGetValue(name, out MapGeometryProfile prof))
            {
                if (ProfileSupportsCategory(in prof, category))
                    eligible.Add(name);
            }
            else if (_prepared.TryGetValue(name, out PreparedMap? prep))
            {
                _geometryProfiles[name] = prep.GeometryProfile;
                if (ProfileSupportsCategory(in prep.GeometryProfile, category))
                    eligible.Add(name);
            }
        }

        return eligible;
    }

    // Keep the prepared field and graph across fresh replay worlds. Store only the name so
    // eviction by explicit replay tickets always releases the map within the resident limit.
    private string? _rotationMap;
    private int _rotationRemaining;

    private PreparedMap? ResidentSupporting(HazardRouteCategory category, PreparedMap? except = null)
    {
        PreparedMap? candidate = null;
        for (int i = _residentOrder.Count - 1; i >= 0; i--)
        {
            string name = _residentOrder[i];
            var map = _prepared[name];
            if (map == except || !MapSupportsCategory(map, category)
                || (Only.Length > 0 && !Only.Contains(name, StringComparer.OrdinalIgnoreCase))
                || !_pool.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            if (map.Hazards?.VerifiedGoals.TryGetValue(category, out var goals) == true && goals.Count > 0)
                return map;
            candidate ??= map;
        }
        return candidate;
    }

    /// <summary>Draw from one weighted map per rotation. A missing hazard can borrow a resident
    /// map without advancing the deck or evicting the rotation map. Rebuild the world independently.</summary>
    public (PreparedMap Map, Vector3 Spawn, Vector3 Target, NavDistanceField Distance,
        HazardRouteCategory RealizedCategory, RouteGeometryFlags Flags)? NextHazardCurriculumEpisode(
        Random rng,
        HazardRouteCategory requestedCategory,
        float minRouteLength = 700f,
        float maxRouteLength = float.PositiveInfinity,
        float maxStepUp = float.PositiveInfinity,
        bool recordStats = true, int episodesPerMap = 1)
    {
        if (IncludesHeldOutForEval)
            throw new InvalidOperationException("Wave 22 hazard curriculum cannot run on held-out eval sources.");

        PreparedMap? map = null;
        if (episodesPerMap > 1 && _rotationRemaining > 0 && _rotationMap is not null
            && (Only.Length == 0 || Only.Contains(_rotationMap, StringComparer.OrdinalIgnoreCase)))
            _prepared.TryGetValue(_rotationMap, out map);

        if (map is null)
        {
            _rotationRemaining = 0;
            string? name = PeekScheduledMap(rng);
            if (name is null) return null;
            // Do not consume a nonmatching map's guaranteed ordinary slot for a cached redraw.
            if (_geometryProfiles.TryGetValue(name, out var scheduled)
                && !ProfileSupportsCategory(scheduled, requestedCategory))
            {
                map = ResidentSupporting(requestedCategory);
                // This is a rotation boundary. If the last supporting map was evicted,
                // permit one replacement without spending the skipped ordinary slot.
                if (map is null && _residentOrder.Count > 0)
                {
                    var eligible = GetEligibleMapsForCategory(requestedCategory);
                    if (eligible.Count > 0)
                    {
                        map = Prepare(eligible[rng.Next(eligible.Count)]);
                        _rotationMap = map?.Name;
                        _rotationRemaining = episodesPerMap;
                    }
                }
            }

            if (map is null)
            {
                // Start a cold pool with coverage for scarce liquid routes when available.
                // Swap within the shuffled deck, retaining every map's weighted quota.
                if (_residentOrder.Count == 0 && episodesPerMap > 1)
                {
                    for (int i = _mapDeckCursor; i < _mapDeck.Count; i++)
                    {
                        if (!_geometryProfiles.TryGetValue(_mapDeck[i], out var p)
                            || p.LavaFraction + p.SlimeFraction < 0.005f || !p.HasVoidRim || !p.HasConstrainedClimb) continue;
                        (_mapDeck[i], _mapDeck[_mapDeckCursor]) = (_mapDeck[_mapDeckCursor], _mapDeck[i]);
                        break;
                    }
                }
                map = Prepare(_mapDeck[_mapDeckCursor++]);
                _rotationMap = map?.Name;
                _rotationRemaining = episodesPerMap;
            }
            else
                _crossMapRedraws++;
        }
        if (_rotationRemaining > 0) _rotationRemaining--;
        if (map is not null && requestedCategory is HazardRouteCategory.VoidRim
            or HazardRouteCategory.LiquidRim or HazardRouteCategory.ConstrainedClimb)
        {
            // A profile only promises candidate spans. Prefer a proven resident
            // route when the rotation map has not yielded one yet.
            bool supported = MapSupportsCategory(map, requestedCategory);
            if ((!supported || map.Hazards?.VerifiedGoals[requestedCategory].Count == 0)
                && ResidentSupporting(requestedCategory, map) is { } alternate
                && (!supported || alternate.Hazards?.VerifiedGoals[requestedCategory].Count > 0))
            {
                map = alternate;
                _crossMapRedraws++;
            }
        }

        if (map is not null)
        {
            Touch(map.Name);
            var route = NextHazardCategoryRouteOn(map, requestedCategory, rng, minRouteLength,
                maxRouteLength, maxStepUp, recordStats: recordStats);
            if (route is { } r)
            {
                RelaxedDraws[0]++;
                LastDrawFilterTier = 0;
                NextRouteId++;
                MapDrawCounts.TryGetValue(map.Name, out int count);
                MapDrawCounts[map.Name] = count + 1;
                return (map, r.Spawn, r.Target, r.Distance, r.RealizedCategory, r.Flags);
            }
        }

        // A map with no valid ordinary pair ends the rotation. Preserve the existing
        // relaxation tiers for genuinely unusable maps, never for an unmet hazard request.
        var fallback = NextEpisode(rng, minRouteLength, maxRouteLength, maxStepUp);
        if (fallback is not { } f) return null;
        _rotationMap = f.Map.Name;
        _rotationRemaining = episodesPerMap - 1;
        var flags = AnalyzeRouteGeometry(f.Map.Field, f.Distance, f.Spawn, f.Map.WorldTrace);
        if (recordStats)
            RecordHazardCurriculumDraw(requestedCategory, HazardRouteCategory.Ordinary, flags,
                fellBackToOrdinary: requestedCategory != HazardRouteCategory.Ordinary);
        return (f.Map, f.Spawn, f.Target, f.Distance, HazardRouteCategory.Ordinary, flags);
    }

    /// <summary>
    /// Wave 22 W22-F1 training-only verified category draw on an already-prepared map (used for multi-agent
    /// per-agent draws, world reuse, and auto-resets). Records requested/realized stats when
    /// <paramref name="recordStats"/> is true.
    /// </summary>
    public (Vector3 Spawn, Vector3 Target, NavDistanceField Distance,
        HazardRouteCategory RealizedCategory, RouteGeometryFlags Flags)? NextHazardCategoryRouteOn(
        PreparedMap map,
        HazardRouteCategory requestedCategory,
        Random rng,
        float minRouteLength = 700f,
        float maxRouteLength = float.PositiveInfinity,
        float maxStepUp = float.PositiveInfinity,
        float[]? destDistBuffer = null,
        int[]? destNextBuffer = null,
        bool recordStats = true)
    {
        if (IncludesHeldOutForEval)
            throw new InvalidOperationException("Wave 22 hazard curriculum cannot run on held-out eval sources.");

        TraceService wt = map.WorldTrace ??= new TraceService(map.World);

        if (requestedCategory == HazardRouteCategory.Long)
        {
            // Stage 11 caps a first leg at 2600. Never flood (or draw more maps)
            // for an impossible 4000..2600 range.
            var longDraw = maxRouteLength >= 4000f
                ? TryRouteOn(map, rng, MathF.Max(minRouteLength, 4000f), maxRouteLength, maxStepUp, destDistBuffer, destNextBuffer, 2)
                : null;
            if (longDraw is null && maxRouteLength >= 2500f)
                longDraw = TryRouteOn(map, rng, MathF.Max(minRouteLength, 2500f), maxRouteLength, maxStepUp, destDistBuffer, destNextBuffer, 2);
            if (longDraw is not null)
            {
                RouteGeometryFlags lf = AnalyzeRouteGeometry(map.Field, longDraw.Value.Distance, longDraw.Value.Spawn, wt);
                map.Hazards?.RememberGoal(longDraw.Value.Spawn, longDraw.Value.Target, lf);
                if (recordStats) RecordHazardCurriculumDraw(HazardRouteCategory.Long, HazardRouteCategory.Long, lf);
                return (longDraw.Value.Spawn, longDraw.Value.Target, longDraw.Value.Distance, HazardRouteCategory.Long, lf);
            }
        }
        else if (requestedCategory is HazardRouteCategory.VoidRim or HazardRouteCategory.LiquidRim or HazardRouteCategory.ConstrainedClimb)
        {
            if (MapSupportsCategory(map, requestedCategory))
            {
                var matched = TryDrawVerifiedCategoryRouteOn(
                    map, requestedCategory, rng, minRouteLength, maxRouteLength, maxStepUp,
                    destDistBuffer, destNextBuffer);
                if (matched is not null)
                {
                    if (recordStats) RecordHazardCurriculumDraw(requestedCategory, requestedCategory, matched.Value.Flags);
                    return (matched.Value.Spawn, matched.Value.Target, matched.Value.Distance, requestedCategory, matched.Value.Flags);
                }
            }
        }

        var ord = TryRouteOn(map, rng, minRouteLength, maxRouteLength, maxStepUp, destDistBuffer, destNextBuffer, 4);
        if (ord is null) return null;
        RouteGeometryFlags of = AnalyzeRouteGeometry(map.Field, ord.Value.Distance, ord.Value.Spawn, wt);
        map.Hazards?.RememberGoal(ord.Value.Spawn, ord.Value.Target, of);
        bool fellBack = requestedCategory != HazardRouteCategory.Ordinary;
        if (recordStats) RecordHazardCurriculumDraw(requestedCategory, HazardRouteCategory.Ordinary, of, fellBackToOrdinary: fellBack);
        return (ord.Value.Spawn, ord.Value.Target, ord.Value.Distance, HazardRouteCategory.Ordinary, of);
    }

    // A candidate adjacent to an upper span can still route around it. Check the
    // actual successor chain before spending hull traces on an uphill approach.
    private static bool HasUpcomingClimb(NavDistanceField probe, Vector3 spawn)
    {
        if (!probe.TryResolveSpanIndex(spawn, out int from)) return false;
        for (int hop = 0; hop < 48; hop++)
        {
            int to = probe.NextSpanOf(from);
            if (to < 0) break;
            if (probe.TryGetSpanEdgeInfo(from, to, out _, out float dz, out bool warp)
                && !warp && dz > BotNavigation.StepHeight)
                return true;
            from = to;
        }
        return false;
    }

    private (Vector3 Spawn, Vector3 Target, NavDistanceField Distance, RouteGeometryFlags Flags)? TryDrawVerifiedCategoryRouteOn(
        PreparedMap map,
        HazardRouteCategory category,
        Random rng,
        float minRouteLength,
        float maxRouteLength,
        float maxStepUp,
        float[]? destDistBuffer,
        int[]? destNextBuffer)
    {
        int anchorCount = map.Anchors.Count;
        if (anchorCount < 2)
            return null;

        TraceService wt = map.WorldTrace ??= new TraceService(map.World);
        if (map.Hazards is null)
            ComputeGeometryProfile(map.Field, wt, map.Hazards = new HazardIndex());
        List<Vector3> candidates = map.Hazards.For(category);
        if (candidates.Count == 0) return null;

        var verified = map.Hazards.VerifiedGoals[category];
        var goals = verified.Count > 0 ? verified : map.Hazards.ReachableGoals;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            Vector3 target = attempt == 0 && goals.Count > 0
                ? goals[rng.Next(goals.Count)] : map.Anchors[rng.Next(anchorCount)];
            if (FiltersEnabled && !TargetIsTouchable(map.Field, target))
            {
                RejectedUntouchable++;
                continue;
            }
            NavDistanceField probe = GetOrBuildDistanceField(map.Field, target, out bool cached);
            if (probe.ReachedSpans < 32) continue;

            // Reject unreachable candidates cheaply against the same flood. Also try
            // ordinary anchors, since a climb can occur midway through a route.
            bool climb = category == HazardRouteCategory.ConstrainedClimb;
            int picks = climb ? 128 : 32;
            for (int pick = 0; pick < picks; pick++)
            {
                Vector3 spawn = pick < picks * 3 / 4 ? candidates[rng.Next(candidates.Count)] : map.Anchors[rng.Next(anchorCount)];
                // A known uphill approach is a last candidate for this flood. Revalidate
                // it against current warp edges, route filters and the player hull.
                if (climb && pick == picks - 1 && map.Hazards.ClimbStarts.TryGetValue(target, out Vector3 known))
                    spawn = known;
                float d = probe.DistanceAt(spawn);
                if (d >= NavDistanceField.Unreachable || d < minRouteLength || d > maxRouteLength)
                    continue;
                if (climb && pick < picks - 1 && !HasUpcomingClimb(probe, spawn)) continue;
                // A standable span at a lip need not clear the whole player hull.
                // Reject it here, before booting a replay world and redrawing at placement.
                TraceResult ground = wt.Trace(spawn + Vector3.UnitZ * 8f, SpawnSystem.PlayerMins,
                    SpawnSystem.PlayerMaxs, spawn - Vector3.UnitZ * 128f, MoveFilter.WorldOnly, null);
                if (ground.StartSolid || ground.AllSolid || ground.Fraction >= 1f || ground.PlaneNormal.Z <= 0.7f)
                    continue;
                if (FiltersEnabled)
                {
                    RouteShapeResult shape = EvaluateRouteShape(map.Field, probe, spawn, maxStepUp, testExposure: true, wt);
                    if (shape == RouteShapeResult.StepUp) { RejectedStepUp++; continue; }
                    if (shape == RouteShapeResult.Exposed) { RejectedExposed++; continue; }
                }

                RouteGeometryFlags flags = AnalyzeRouteGeometry(map.Field, probe, spawn, wt);
                if (!RouteFlagsMatchCategory(flags, category))
                    continue;

                AcceptedRoutes++;
                map.Hazards.RememberGoal(spawn, target, flags);
                return (spawn, target, cached ? probe : probe.DetachCopy(destDistBuffer, destNextBuffer), flags);
            }
        }
        return null;
    }

    /// <summary>How many draws each relaxation tier had to serve. Tier 0 is the stage's real constraints.</summary>
    public readonly long[] RelaxedDraws = new long[RelaxTiers];

    /// <summary>Strict, then without the step-up bound, then without the exposure test, then unfiltered.</summary>
    private const int RelaxTiers = 4;

    /// <summary>
    /// Draw an episode, relaxing the acceptance tests only as far as it takes to find one.
    /// </summary>
    /// <remarks>
    /// A training run must not die because one draw was unlucky, and v15 did exactly that: it ran 19.4M
    /// steps and then threw "no map in the pool produced a reachable A/B pair" out of a host reset. The
    /// step-up bound rejects about 70% of candidates on stage 2, so twelve map draws by twenty-four spawn
    /// picks eventually all miss. A forty-episode bench never sees it; thousands of resets across
    /// thirty-two hosts do.
    ///
    /// <para>Relaxing beats failing, but silently relaxing would be worse than either -- a stage whose
    /// constraints never actually bind is not the stage it claims to be. <see cref="RelaxedDraws"/> counts
    /// what each tier served so the log can show it.</para>
    /// </remarks>
    public (PreparedMap Map, Vector3 Spawn, Vector3 Target, NavDistanceField Distance)? NextEpisode(
        Random rng, float minRouteLength = 700f, float maxRouteLength = float.PositiveInfinity,
        float maxStepUp = float.PositiveInfinity)
    {
        // Relaxing shape filters can never make an empty distance interval feasible.
        if (minRouteLength > maxRouteLength) return null;
        for (int tier = 0; tier < RelaxTiers; tier++)
        {
            var draw = TryDraw(rng, minRouteLength, maxRouteLength,
                               stepUp: tier >= 1 ? float.PositiveInfinity : maxStepUp,
                               testExposure: tier < 2,
                               testTouchable: tier < 3);
            if (draw is not null)
            {
                RelaxedDraws[tier]++;
                LastDrawFilterTier = tier;
                NextRouteId++;
                MapDrawCounts.TryGetValue(draw.Value.Map.Name, out int c);
                MapDrawCounts[draw.Value.Map.Name] = c + 1;
                return draw;
            }
        }
        return null;
    }

    private (PreparedMap Map, Vector3 Spawn, Vector3 Target, NavDistanceField Distance)? TryDraw(
        Random rng, float minRouteLength, float maxRouteLength,
        float stepUp, bool testExposure, bool testTouchable)
    {
        // Draw maps from the seeded shuffled schedule so every eligible map gets equal quota rather than
        // repeating easy maps. Try up to max(12, activeDeck) attempts before relaxing the filter tier.
        int maxAttempts = Math.Max(12, Math.Min(32, Only.Length > 0 ? Only.Length * 2 : _pool.Count));
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            string? name = PickScheduledMap(rng);
            if (name is null) break;
            PreparedMap? map = Prepare(name);
            if (map is null) continue;

            Vector3 target = map.Anchors[rng.Next(map.Anchors.Count)];
            // F1: unwinnable however well it navigates.
            if (FiltersEnabled && testTouchable && !TargetIsTouchable(map.Field, target))
            { RejectedUntouchable++; continue; }
            NavDistanceField probe = GetOrBuildDistanceField(map.Field, target, out bool cached);
            if (probe.ReachedSpans < 32) continue;   // the target sits somewhere the field cannot route to

            for (int pick = 0; pick < 24; pick++)
            {
                Vector3 spawn = map.Anchors[rng.Next(map.Anchors.Count)];
                float d = probe.DistanceAt(spawn);
                if (d >= NavDistanceField.Unreachable || d < minRouteLength || d > maxRouteLength) continue;
                if (FiltersEnabled)
                {
                    TraceService wt = map.WorldTrace ??= new TraceService(map.World);
                    RouteShapeResult shape = EvaluateRouteShape(map.Field, probe, spawn, stepUp, testExposure, wt);
                    if (shape == RouteShapeResult.StepUp) { RejectedStepUp++; continue; }
                    if (shape == RouteShapeResult.Exposed) { RejectedExposed++; continue; }
                }
                AcceptedRoutes++;
                return (map, spawn, target, cached ? probe : probe.DetachCopy());
            }
        }
        return null;
    }

    /// <summary>
    /// Another route through a map that is already prepared and already loaded into a world.
    ///
    /// <para>This is <see cref="NextEpisode"/> without the map draw, so every agent sharing a host can run
    /// its own route. Geometry cannot vary within a host -- one GameWorld holds one map -- but the route
    /// can, and it costs one Dijkstra flood plus a float per navigation cell. At 16 agents that turns 20
    /// hosts into 320 distinct routes rather than 20.</para>
    /// </summary>
    /// <summary>
    /// A scratch distance buffer, reused across probe attempts.
    ///
    /// <para>Every rejected attempt used to allocate and discard a float[spans] on the Large Object Heap,
    /// and with per-agent routes this runs up to eight times per agent -- 160 floods an episode at 20
    /// agents. Measured before this: a 120-episode bench peaked at 5.6 GB resident and every training run
    /// on the box ended in an out-of-memory kill. Only the accepted route allocates now.</para>
    /// </summary>
    private float[]? _probeBuffer;
    private int[]? _probeNextBuffer;

    // Bounded per-active-map immutable NavDistanceField cache (~32 MB cap, cleared on map switch or warp-table
    // registration). Targets are drawn repeatedly from the active map's anchors across episodes and O5 per-agent
    // auto-resets; caching immutable distance fields turns repeated ~1 ms Dijkstra floods + 200 KB DetachCopy
    // operations into O(1) dictionary hits with 100% bit-exact distance/parent arrays.
    private const int DistCacheMaxBytes = 32 * 1024 * 1024;
    private const int DistCacheMinEntries = 8;
    private const int DistCacheMaxEntries = 128;
    private NavField? _distCacheField;
    private NavDistanceField.DistanceCacheStamp _distCacheStamp;
    private readonly Dictionary<int, NavDistanceField> _distCache = new();

    /// <summary>
    /// Cached immutable distance field lookup for a prepared map and world target (Wave 7 S10/S11/S12).
    /// Returns a detached copy when the cache is full or the target has no valid seed span.
    /// </summary>
    public NavDistanceField GetOrBuildCachedDistanceField(NavField field, Vector3 target)
    {
        NavDistanceField probe = GetOrBuildDistanceField(field, target, out bool cached);
        return cached ? probe : probe.DetachCopy();
    }

    private NavDistanceField GetOrBuildDistanceField(NavField field, Vector3 target, out bool fromCache)
    {
        if (NavDistanceField.TryResolveCacheKey(field, target, out int seedSpan, out NavDistanceField.DistanceCacheStamp cacheStamp, out int totalSpans))
        {
            if (!ReferenceEquals(_distCacheField, field) || _distCacheStamp != cacheStamp)
            {
                _distCache.Clear();
                _distCacheField = field;
                _distCacheStamp = cacheStamp;
            }
            if (_distCache.TryGetValue(seedSpan, out NavDistanceField? hit))
            {
                fromCache = true;
                return hit;
            }

            NavDistanceField built = NavDistanceField.Build(field, target, _probeBuffer, _probeNextBuffer);
            _probeBuffer = built.Buffer;
            _probeNextBuffer = built.NextBuffer;

            if (built.ReachedSpans >= 32)
            {
                int bytesPerEntry = Math.Max(1, totalSpans * (sizeof(float) + sizeof(int)));
                int maxEntries = Math.Clamp(DistCacheMaxBytes / bytesPerEntry, DistCacheMinEntries, DistCacheMaxEntries);
                if (_distCache.Count < maxEntries)
                {
                    NavDistanceField immutable = built.DetachCopy();
                    immutable.IsSharedImmutable = true;
                    _distCache[seedSpan] = immutable;
                    fromCache = true;
                    return immutable;
                }
            }

            fromCache = false;
            return built;
        }

        fromCache = false;
        NavDistanceField probe = NavDistanceField.Build(field, target, _probeBuffer, _probeNextBuffer);
        _probeBuffer = probe.Buffer;
        _probeNextBuffer = probe.NextBuffer;
        return probe;
    }

    public (Vector3 Spawn, Vector3 Target, NavDistanceField Distance)? NextRouteOn(
        PreparedMap map, Random rng, float minRouteLength = 700f,
        float maxRouteLength = float.PositiveInfinity,
        float maxStepUp = float.PositiveInfinity,
        float[]? destDistBuffer = null,
        int[]? destNextBuffer = null)
    {
        return TryRouteOn(map, rng, minRouteLength, maxRouteLength, maxStepUp, destDistBuffer, destNextBuffer, 8);
    }

    private (Vector3 Spawn, Vector3 Target, NavDistanceField Distance)? TryRouteOn(
        PreparedMap map, Random rng, float minRouteLength, float maxRouteLength, float maxStepUp,
        float[]? destDistBuffer, int[]? destNextBuffer, int attempts)
    {
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            Vector3 target = map.Anchors[rng.Next(map.Anchors.Count)];
            if (FiltersEnabled && !TargetIsTouchable(map.Field, target)) { RejectedUntouchable++; continue; }
            NavDistanceField probe = GetOrBuildDistanceField(map.Field, target, out bool cached);
            if (probe.ReachedSpans < 32) continue;

            for (int pick = 0; pick < 24; pick++)
            {
                Vector3 spawn = map.Anchors[rng.Next(map.Anchors.Count)];
                float d = probe.DistanceAt(spawn);
                if (d >= NavDistanceField.Unreachable || d < minRouteLength || d > maxRouteLength) continue;
                if (FiltersEnabled)
                {
                    TraceService wt = map.WorldTrace ??= new TraceService(map.World);
                    RouteShapeResult shape = EvaluateRouteShape(map.Field, probe, spawn, maxStepUp, testExposure: true, wt);
                    if (shape == RouteShapeResult.StepUp) { RejectedStepUp++; continue; }
                    if (shape == RouteShapeResult.Exposed) { RejectedExposed++; continue; }
                }
                AcceptedRoutes++;
                if (map.Hazards is { } index && !index.ReachableGoals.Contains(target))
                    index.ReachableGoals.Add(target);
                return (spawn, target, cached ? probe : probe.DetachCopy(destDistBuffer, destNextBuffer));
            }
        }
        return null;
    }

    private NavField? TryReadCachedField(string name, ulong hash)
    {
        try
        {
            string path = Path.Combine(CacheDir, name + ".navfield");
            if (!File.Exists(path)) return null;
            using FileStream fs = File.OpenRead(path);
            NavField? f = NavFieldIo.Read(fs);
            if (f is null) return null;
            if (f.GeometryHash == hash) return f;
            Log?.Invoke($"[maps] cached field for {name} was baked against different geometry; re-baking");
            return null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Construct lightweight <see cref="Entity"/> records for <c>trigger_hurt</c> and mover brush entities
    /// directly from parsed BSP <see cref="EntityDict"/>s and <see cref="BspCollisionBuilder.Submodel"/> bounds
    /// so training/benchmark NavFields match live <see cref="NeuralBotService"/> bit-for-bit on
    /// <see cref="NavContent.Lethal"/>, <see cref="NavContent.Harmful"/>, and <see cref="NavContent.Mover"/>.
    /// </summary>
    public static List<Entity> BuildNavBakeEntities(
        IReadOnlyList<EntityDict> entities,
        IReadOnlyList<BspCollisionBuilder.Submodel> submodels,
        bool q3compat)
    {
        var result = new List<Entity>();
        if (entities.Count == 0)
            return result;

        Dictionary<string, BspCollisionBuilder.Submodel>? submodelMap = null;
        if (submodels.Count > 0)
        {
            submodelMap = new Dictionary<string, BspCollisionBuilder.Submodel>(submodels.Count, StringComparer.Ordinal);
            for (int i = 0; i < submodels.Count; i++)
                submodelMap[submodels[i].Name] = submodels[i];
        }

        Dictionary<string, Vector3>? pathCorners = null;
        for (int i = 0; i < entities.Count; i++)
        {
            EntityDict d = entities[i];
            if (d.ClassName.Equals("path_corner", StringComparison.Ordinal)
                && d.Fields.TryGetValue("targetname", out string? tn)
                && !string.IsNullOrEmpty(tn))
            {
                pathCorners ??= new Dictionary<string, Vector3>(StringComparer.Ordinal);
                pathCorners.TryAdd(tn, d.Origin);
            }
        }

        for (int i = 0; i < entities.Count; i++)
        {
            EntityDict dict = entities[i];
            string cn = dict.ClassName;
            bool isHurt = cn.StartsWith("trigger_hurt", StringComparison.Ordinal);
            bool isPlat = !isHurt && cn.StartsWith("func_plat", StringComparison.Ordinal);
            bool isDoor = !isHurt && !isPlat
                && (cn.Equals("func_door", StringComparison.Ordinal)
                    || cn.Equals("func_door_rotating", StringComparison.Ordinal)
                    || cn.Equals("door", StringComparison.Ordinal)
                    || cn.Equals("door_rotating", StringComparison.Ordinal));
            bool isTrain = !isHurt && !isPlat && !isDoor && cn.StartsWith("func_train", StringComparison.Ordinal);
            bool isBobbing = !isHurt && !isPlat && !isDoor && !isTrain && cn.StartsWith("func_bobbing", StringComparison.Ordinal);
            if (!(isHurt || isPlat || isDoor || isTrain || isBobbing))
                continue;
            if (isTrain && (!dict.Fields.TryGetValue("target", out string? trainTargetCheck) || string.IsNullOrEmpty(trainTargetCheck)))
                continue;

            Vector3 mins = Vector3.Zero, maxs = Vector3.Zero;
            if (submodelMap is not null
                && dict.Fields.TryGetValue("model", out string? model)
                && !string.IsNullOrEmpty(model)
                && submodelMap.TryGetValue(model, out BspCollisionBuilder.Submodel sm))
            {
                mins = sm.Mins;
                maxs = sm.Maxs;
            }
            else if (dict.Fields.TryGetValue("mins", out string? minsStr)
                     && dict.Fields.TryGetValue("maxs", out string? maxsStr)
                     && TryVec(minsStr, out Vector3 parsedMins)
                     && TryVec(maxsStr, out Vector3 parsedMaxs))
            {
                mins = parsedMins;
                maxs = parsedMaxs;
            }

            if (mins == maxs)
                continue;

            Vector3 origin = dict.Origin;

            if (isDoor && (cn.Equals("func_door_rotating", StringComparison.Ordinal)
                           || cn.Equals("door_rotating", StringComparison.Ordinal)))
            {
                int sf = dict.Fields.TryGetValue("spawnflags", out string? sfs) && int.TryParse(sfs, out int sfi) ? sfi : 0;
                Vector3 angles = dict.Angles;
                if (angles == Vector3.Zero
                    && dict.Fields.TryGetValue("angle", out string? angStr)
                    && float.TryParse(angStr, NumberStyles.Float, CultureInfo.InvariantCulture, out float yaw))
                    angles = new Vector3(0f, yaw, 0f);
                Vector3 axis = (sf & Doors.RotatingXAxis) != 0
                    ? new Vector3(0f, 0f, 1f)
                    : (sf & Doors.RotatingYAxis) != 0
                        ? new Vector3(1f, 0f, 0f)
                        : new Vector3(0f, 1f, 0f);
                float swing = angles.Y != 0f ? angles.Y : 90f;
                (mins, maxs) = MapMover.RotationBounds(mins, maxs, Vector3.Zero, axis * swing);
            }
            else if (isDoor)
            {
                // Mirror GameWorld.ApplyDictFields + MapObjectFieldsExtra.Apply + Doors.DoorSetup / DoorInitStartOpen:
                // START_OPEN sliding doors spawn at Pos2 = Pos1 + movedir * (|movedir · size| - lip), lip default 8.
                int sf = dict.Fields.TryGetValue("spawnflags", out string? sfs) && int.TryParse(sfs, out int sfi) ? sfi : 0;
                if ((sf & Doors.StartOpen) != 0)
                {
                    Vector3 moveDir;
                    if (dict.Fields.TryGetValue("movedir", out string? mdStr)
                        && TryVec(mdStr, out Vector3 parsedMd)
                        && parsedMd != Vector3.Zero)
                    {
                        moveDir = QMath.Normalize(parsedMd);
                    }
                    else
                    {
                        Vector3 angles = dict.Angles;
                        if (angles == Vector3.Zero
                            && dict.Fields.TryGetValue("angle", out string? angStr)
                            && float.TryParse(angStr, NumberStyles.Float, CultureInfo.InvariantCulture, out float yaw))
                        {
                            angles = new Vector3(0f, yaw, 0f);
                        }
                        moveDir = angles switch
                        {
                            { X: 0f, Y: -1f, Z: 0f } or { X: -90f, Y: 0f, Z: 0f } => Vector3.UnitZ,
                            { X: 0f, Y: -2f, Z: 0f } or { X: 90f, Y: 0f, Z: 0f } => -Vector3.UnitZ,
                            _ => QMath.Forward(angles),
                        };
                    }

                    float lip = dict.Fields.TryGetValue("lip", out string? lp)
                        && float.TryParse(lp, NumberStyles.Float, CultureInfo.InvariantCulture, out float lpf) && lpf != 0f
                        ? lpf
                        : 8f;

                    Vector3 size = maxs - mins;
                    Vector3 absMoveDir = new(MathF.Abs(moveDir.X), MathF.Abs(moveDir.Y), MathF.Abs(moveDir.Z));
                    origin += moveDir * (QMath.Dot(absMoveDir, size) - lip);
                }
            }
            else if (isPlat)
            {
                // Mirror Platforms.PlatSetup / PlatReset: untargeted (or q3compat) plats spawn lowered at Pos2.
                string targetName = dict.Fields.TryGetValue("targetname", out string? tn) ? tn : "";
                if (string.IsNullOrEmpty(targetName) || q3compat)
                {
                    float lip = dict.Fields.TryGetValue("lip", out string? lp)
                        && float.TryParse(lp, NumberStyles.Float, CultureInfo.InvariantCulture, out float lpf) && lpf != 0f
                        ? lpf
                        : (q3compat ? 8f : 16f);
                    float height = dict.Fields.TryGetValue("height", out string? ht)
                        && float.TryParse(ht, NumberStyles.Float, CultureInfo.InvariantCulture, out float htf) && htf != 0f
                        ? htf
                        : (maxs.Z - mins.Z) - lip;
                    origin.Z -= height;
                }
            }
            else if (isTrain && pathCorners is not null
                     && dict.Fields.TryGetValue("target", out string? target)
                     && !string.IsNullOrEmpty(target)
                     && pathCorners.TryGetValue(target, out Vector3 cornerOrigin))
            {
                // Mirror MovingBrushes.TrainSetup / PlaceTrains: snap train to first path_corner.
                int sf = dict.Fields.TryGetValue("spawnflags", out string? sfs) && int.TryParse(sfs, out int sfi) ? sfi : 0;
                bool trainTurn = (sf & MovingBrushes.TrainTurn) != 0;
                if (trainTurn)
                    (mins, maxs) = MapMover.RotationBounds(mins, maxs, Vector3.Zero, Vector3.UnitX);
                Vector3 destVec = trainTurn ? Vector3.Zero : mins;
                origin = cornerOrigin - destVec;
            }

            var entity = new Entity
            {
                ClassName = cn,
                Origin = origin,
                Mins = mins,
                Maxs = maxs,
                AbsMin = origin + mins,
                AbsMax = origin + maxs,
            };

            if (isHurt)
            {
                float dmg = 0f;
                if (dict.Fields.TryGetValue("dmg", out string? dg)
                    && float.TryParse(dg, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedDmg))
                {
                    dmg = parsedDmg;
                }
                // Match Triggers.HurtSetup exactly: default dmg is 10000 on Xonotic maps, 5 on q3compat imports.
                if (dmg == 0f)
                    dmg = q3compat ? 5f : 10000f;
                entity.Dmg = dmg;
            }

            result.Add(entity);
        }

        return result;
    }

    /// <summary>Maximum bounded retry attempts when acquiring a per-map cache bake lock.</summary>
    internal const int MaxCacheLockAttempts = 5;

    internal static bool TryAcquireCacheLease(string lockPath, out FileStream? lease, int maxAttempts = MaxCacheLockAttempts, int retryDelayMs = 200)
    {
        lease = null;
        int attempts = Math.Clamp(maxAttempts, 1, MaxCacheLockAttempts);
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            try
            {
                lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return true;
            }
            catch (IOException)
            {
                if (attempt + 1 < attempts && retryDelayMs > 0)
                    Thread.Sleep(retryDelayMs);
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }
        return false;
    }

    private NavField ReadOrBakeField(string name, ulong hash, CollisionWorld world, IReadOnlyList<Entity>? mapEntities = null)
    {
        // Host processes share this cache. Acquire a bounded cross-process FileShare.None lease (<= 5 attempts);
        // if CacheDir is read-only or another process holds the lock past the bounded retry window, cleanly fall
        // back to checking the cache once more and baking in-memory without writing or hanging indefinitely.
        FileStream? lease = null;
        bool dirReady = false;
        try
        {
            Directory.CreateDirectory(CacheDir);
            dirReady = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log?.Invoke($"[maps] cache dir unavailable for {name} ({ex.Message}); baking in-memory without cache write");
        }

        if (dirReady)
        {
            string lockPath = Path.Combine(CacheDir, name + ".navfield.lock");
            if (!TryAcquireCacheLease(lockPath, out lease, MaxCacheLockAttempts, retryDelayMs: 250))
                Log?.Invoke($"[maps] cache lock busy/unavailable for {name} after {MaxCacheLockAttempts} attempts; baking in-memory");
        }

        using (lease)
        {
            // Another process holding the lease may have completed the bake while we waited.
            NavField? cached = TryReadCachedField(name, hash);
            if (cached is not null)
                return cached;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            Vector3 lo = world.WorldMins, hi = world.WorldMaxs;
            int cell = NavField.CellSize;
            float ox = MathF.Floor(lo.X / cell) * cell - cell;
            float oy = MathF.Floor(lo.Y / cell) * cell - cell;
            int gridWidth = (int)MathF.Ceiling((hi.X - ox) / cell) + 2;
            int gridHeight = (int)MathF.Ceiling((hi.Y - oy) / cell) + 2;
            int maxSides = 0, maxPoints = 0, maxEdges = 0;
            long totalSides = 0, totalPoints = 0, totalEdges = 0;
            foreach (Brush brush in world.Brushes)
            {
                totalSides += brush.Sides.Length;
                totalPoints += brush.Points.Length;
                totalEdges += brush.EdgeDirs.Length;
                maxSides = Math.Max(maxSides, brush.Sides.Length);
                maxPoints = Math.Max(maxPoints, brush.Points.Length);
                maxEdges = Math.Max(maxEdges, brush.EdgeDirs.Length);
            }
            Log?.Invoke($"[maps] baking {name} nav field...");
            Log?.Invoke($"[maps] {name} bake grid {gridWidth}x{gridHeight} " +
                        $"({gridWidth * gridHeight:N0} columns), bounds {lo}..{hi}, {BakeThreads} threads");
            Log?.Invoke($"[maps] {name} collision {world.Brushes.Count:N0} brushes; " +
                        $"sides {totalSides:N0} max {maxSides}, points {totalPoints:N0} max {maxPoints}, " +
                        $"edges {totalEdges:N0} max {maxEdges}");
            using var heartbeat = new Timer(
                _ => Log?.Invoke($"[maps] baking {name} nav field... {sw.Elapsed.TotalSeconds:F0}s"),
                null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
            double lastProgressSecond = 0;
            void BakeProgress(int done, int total)
            {
                double seconds = sw.Elapsed.TotalSeconds;
                if (done > 0 && seconds - lastProgressSecond < 5) return;
                lastProgressSecond = seconds;
                Log?.Invoke($"[maps] baking {name} nav field: {done:N0}/{total:N0} columns " +
                            $"({100.0 * done / Math.Max(1, total):F1}%) in {seconds:F0}s");
            }
            NavField baked = NavFieldBaker.BakeParallel(
                world, name, hash, mapEntities, progress: BakeProgress, threads: BakeThreads);
            sw.Stop();
            if (lease is not null)
                TryWriteCachedField(name, baked);
            Log?.Invoke($"[maps] baked {name} nav field in {sw.Elapsed.TotalSeconds:F1}s");
            return baked;
        }
    }

    private void TryWriteCachedField(string name, NavField field)
    {
        // Best effort. Callers hold the per-map bake lease, so only one process writes this path at a time.
        try
        {
            Directory.CreateDirectory(CacheDir);
            string tmp = Path.Combine(CacheDir, name + $".navfield.{Environment.ProcessId}.tmp");
            using (FileStream fs = File.Create(tmp)) NavFieldIo.Write(fs, field);
            File.Move(tmp, Path.Combine(CacheDir, name + ".navfield"), overwrite: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool TryVec(string s, out Vector3 v)
    {
        v = default;
        string[] parts = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3) return false;
        if (!float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)) return false;
        if (!float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y)) return false;
        if (!float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float z)) return false;
        v = new Vector3(x, y, z);
        return true;
    }
}
