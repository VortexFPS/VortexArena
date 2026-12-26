using System.Globalization;
using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>Visual &amp; functional classification of a directed entity-to-entity link (backlog T15).</summary>
public enum EntityLinkKind
{
    Generic,
    Trigger,
    JumpPad,
    Teleporter,
}

/// <summary>One resolved directed <c>target</c> → <c>targetname</c> link between two map entities (backlog T15).</summary>
public readonly record struct VmapEntityLink(
    int SourceEntityId,
    int TargetEntityId,
    Vector3 SourcePos,
    Vector3 TargetPos,
    EntityLinkKind LinkKind,
    string TargetName = "");

/// <summary>
/// Solved ballistic jump-pad trajectory computed from Vortex Arena's exact <c>trigger_push_calculatevelocity</c>
/// formula (<see cref="VmapEntityLinks.ComputeJumpPadArc"/>, backlog T15).
/// </summary>
public sealed record JumpPadArc(
    int PadEntityId,
    int TargetEntityId,
    Vector3 StartPos,
    Vector3 TargetPos,
    Vector3[] Points,
    Vector3 LaunchVelocity,
    Vector3 Apex,
    Vector3 LandingPos,
    float FlightTimeSeconds,
    bool HitsCeiling,
    bool MissesTarget);

/// <summary>
/// Entity link resolution, exact ballistic jump-pad trajectory computation, and one-op jump-pad re-aiming
/// (backlog T15).
///
/// The ballistic solver matches <c>VortexArena.Common.Gameplay.Jumppads.CalculateVelocity</c>
/// (Xonotic's <c>trigger_push_calculatevelocity</c>) term for term, including the <c>height</c> key and
/// the up-jump / down-jump quadratic root selection, so the arc drawn in the editor is the exact flight
/// path a player takes in playtest.
/// </summary>
public static class VmapEntityLinks
{
    /// <summary>Default Xonotic / Vortex Arena gravity (<c>sv_gravity</c>) in Quake units per second².</summary>
    public const float DefaultGravity = 800f;

    /// <summary>Default number of sampled polyline segments along a jump-pad trajectory.</summary>
    public const int DefaultSampleCount = 32;

    private static readonly string[] TargetKeys = { "target", "target2", "target3", "target4" };

    /// <summary>True when <paramref name="entity"/> is a jump-pad launcher entity.</summary>
    public static bool IsJumpPad(VmapEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return entity.ClassName.Equals("trigger_push", StringComparison.OrdinalIgnoreCase)
            || entity.ClassName.Equals("trigger_push_velocity", StringComparison.OrdinalIgnoreCase)
            || entity.ClassName.Equals("target_push", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Resolve every directed <c>target</c> → <c>targetname</c> link in <paramref name="doc"/>, handling both
    /// point entities (<c>origin</c>) and brush entities (bounding-box center of their owned geometry).
    /// </summary>
    public static List<VmapEntityLink> ResolveLinks(VmapDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var links = new List<VmapEntityLink>();
        if (doc.Entities.Count == 0)
            return links;

        var byTargetName = new Dictionary<string, List<VmapEntity>>(StringComparer.OrdinalIgnoreCase);
        var positions = new Dictionary<int, Vector3>(doc.Entities.Count);

        foreach (VmapEntity e in doc.Entities)
        {
            positions[e.Id] = GetEntityPosition(doc, e);

            if (e.Fields.TryGetValue("targetname", out string? tn) && !string.IsNullOrWhiteSpace(tn))
            {
                string key = tn.Trim();
                if (!byTargetName.TryGetValue(key, out List<VmapEntity>? list))
                {
                    list = new List<VmapEntity>(2);
                    byTargetName[key] = list;
                }
                list.Add(e);
            }
        }

        if (byTargetName.Count == 0)
            return links;

        foreach (VmapEntity src in doc.Entities)
        {
            EntityLinkKind kind = ClassifyLinkKind(src.ClassName);
            Vector3 srcPos = positions[src.Id];

            foreach (string targetKey in TargetKeys)
            {
                if (!src.Fields.TryGetValue(targetKey, out string? targetValue)
                    || string.IsNullOrWhiteSpace(targetValue))
                {
                    continue;
                }

                string trimmed = targetValue.Trim();
                if (!byTargetName.TryGetValue(trimmed, out List<VmapEntity>? destinations))
                    continue;

                foreach (VmapEntity dst in destinations)
                {
                    if (dst.Id == src.Id)
                        continue;

                    links.Add(new VmapEntityLink(
                        src.Id,
                        dst.Id,
                        srcPos,
                        positions[dst.Id],
                        kind,
                        trimmed));
                }
            }
        }

        return links;
    }

    /// <summary>
    /// Compute the ballistic trajectory of jump pad <paramref name="pad"/> using Vortex Arena's
    /// <c>trigger_push_calculatevelocity</c> solver, sampling <paramref name="sampleCount"/> segments
    /// and testing solid brushes in <paramref name="doc"/> for ceiling/wall obstructions.
    /// Returns null when the pad has no resolvable target entity.
    /// </summary>
    public static JumpPadArc? ComputeJumpPadArc(
        VmapDocument doc,
        VmapEntity pad,
        float gravity = DefaultGravity,
        int sampleCount = DefaultSampleCount)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(pad);

        VmapEntity? target = FindPrimaryTarget(doc, pad);
        if (target is null)
            return null;

        Vector3 startPos = GetEntityPosition(doc, pad);
        Vector3 targetPos = GetEntityPosition(doc, target);
        float height = ReadFloatKey(pad, "height", 0f);
        return ComputeJumpPadArcBetween(doc, pad, pad.Id, target.Id, startPos, targetPos, height, gravity, sampleCount);
    }

    /// <summary>
    /// Preview the exact ballistic jump-pad trajectory from <paramref name="startPos"/> to an arbitrary
    /// <paramref name="targetPos"/> (used during K6 two-click jump-pad aiming before the <c>target_position</c>
    /// entity is committed), checking both solid brushes and <see cref="VmapDocument.Blocks"/> for obstructions.
    /// </summary>
    public static JumpPadArc ComputeJumpPadArcPreview(
        VmapDocument doc,
        Vector3 startPos,
        Vector3 targetPos,
        float height = 0f,
        int padEntityId = 0,
        float gravity = DefaultGravity,
        int sampleCount = DefaultSampleCount)
    {
        ArgumentNullException.ThrowIfNull(doc);
        VmapEntity? pad = padEntityId != 0 ? doc.FindEntity(padEntityId) : null;
        return ComputeJumpPadArcBetween(doc, pad, padEntityId, 0, startPos, targetPos, height, gravity, sampleCount);
    }

    /// <summary>
    /// Compute ballistic trajectories for every jump pad in <paramref name="doc"/> that has a resolvable target,
    /// filtering <see cref="VmapDocument.Brushes"/> in a single AABB-bounded pass without copying face planes.
    /// </summary>
    private static readonly object s_cacheGate = new();
    private static WeakReference<VmapDocument>? s_linksDoc;
    private static int s_linksGeomVer = -1;
    private static List<VmapEntityLink>? s_linksCache;
    private static WeakReference<VmapDocument>? s_arcsDoc;
    private static int s_arcsGeomVer = -1;
    private static uint s_arcsBlockVer;
    private static List<JumpPadArc>? s_arcsCache;

    // Incremental main-thread builder for huge maps (>= 4096 brushes) so refreshing jump-pad arcs on
    // 75k-brush maps like Catharsis stays under ~1.5 ms/frame instead of causing a 161 ms hitch.
    private const int IncrementalArcBrushThreshold = 4096;
    private sealed class IncrementalArcJob
    {
        public readonly VmapDocument Doc;
        public readonly int GeomVer;
        public readonly uint BlockVer;
        public readonly int InitialBrushCount;
        public readonly float Gravity;
        public readonly int Segments;
        public readonly List<(VmapEntity Pad, VmapEntity Target, Vector3 Start, Vector3 TargetPos, float Height,
            Vector3 LaunchVel, float FlightTime, Vector3 ArcMin, Vector3 ArcMax)> Plans;
        public readonly HashSet<int>? TriggerBrushes;
        public readonly Vector3 UnionMin, UnionMax, UnionCenter, UnionExtent;
        public readonly (Vector3 Min, Vector3 Max, Vector3 Center, Vector3 Extent)[] PadBoxes;
        public readonly List<BrushObstacle> Obstacles = new(64);
        public int Cursor;

        public IncrementalArcJob(
            VmapDocument doc, int geomVer, uint blockVer, float grav, int segments,
            List<(VmapEntity Pad, VmapEntity Target, Vector3 Start, Vector3 TargetPos, float Height,
                Vector3 LaunchVel, float FlightTime, Vector3 ArcMin, Vector3 ArcMax)> plans,
            Vector3 unionMin, Vector3 unionMax)
        {
            Doc = doc;
            GeomVer = geomVer;
            BlockVer = blockVer;
            InitialBrushCount = doc.Brushes.Count;
            Gravity = grav;
            Segments = segments;
            Plans = plans;
            TriggerBrushes = CollectTriggerBrushIds(doc);
            UnionMin = unionMin;
            UnionMax = unionMax;
            UnionCenter = (unionMin + unionMax) * 0.5f;
            UnionExtent = (unionMax - unionMin) * 0.5f;
            PadBoxes = new (Vector3, Vector3, Vector3, Vector3)[plans.Count];
            for (int i = 0; i < plans.Count; i++)
            {
                var p = plans[i];
                PadBoxes[i] = (p.ArcMin, p.ArcMax, (p.ArcMin + p.ArcMax) * 0.5f, (p.ArcMax - p.ArcMin) * 0.5f);
            }
        }
    }
    private static IncrementalArcJob? s_pendingArcJob;

    /// <summary>Release any in-flight incremental arc job and static document references on editor teardown.</summary>
    public static void ClearCache()
    {
        s_pendingArcJob = null;
    }

    /// <summary>Time-sliced cached <see cref="ComputeAllJumpPadArcs"/> shared across 3D gizmos and Radiant 2D
    /// panes. On maps with fewer than 4096 brushes computes synchronously; on huge maps steps obstacle collection
    /// within <paramref name="maxMillis"/> ms/frame and returns the most recent cached arcs for the same document
    /// until ready (zero 161 ms main-thread hitches).</summary>
    public static bool TryStepCachedJumpPadArcs(
        VmapDocument doc,
        int geometryVersion,
        double maxMillis,
        out List<JumpPadArc> arcs)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (doc.Brushes.Count < IncrementalArcBrushThreshold)
        {
            arcs = GetCachedJumpPadArcs(doc, geometryVersion);
            return true;
        }

        uint blockVer = doc.Blocks.BlockVersion;
        List<JumpPadArc>? fallback = null;
        lock (s_cacheGate)
        {
            if (s_arcsCache is not null && s_arcsDoc is not null
                && s_arcsDoc.TryGetTarget(out VmapDocument? cached) && ReferenceEquals(cached, doc))
            {
                if (s_arcsGeomVer == geometryVersion && s_arcsBlockVer == blockVer)
                {
                    s_pendingArcJob = null;
                    arcs = s_arcsCache;
                    return true;
                }
                fallback = s_arcsCache;
            }
        }

        IncrementalArcJob? job = s_pendingArcJob;
        if (job is null || !ReferenceEquals(job.Doc, doc) || job.GeomVer != geometryVersion
            || job.BlockVer != blockVer || job.InitialBrushCount != doc.Brushes.Count)
        {
            var plans = CollectJumpPadPlans(doc, DefaultGravity, out Vector3 unionMin, out Vector3 unionMax);
            if (plans is null || plans.Count == 0)
            {
                var empty = new List<JumpPadArc>(0);
                lock (s_cacheGate)
                {
                    s_arcsDoc = new WeakReference<VmapDocument>(doc);
                    s_arcsGeomVer = geometryVersion;
                    s_arcsBlockVer = blockVer;
                    s_arcsCache = empty;
                    s_pendingArcJob = null;
                }
                arcs = empty;
                return true;
            }
            job = new IncrementalArcJob(doc, geometryVersion, blockVer, DefaultGravity, DefaultSampleCount, plans, unionMin, unionMax);
            s_pendingArcJob = job;
        }

        long startTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        long budgetTicks = (long)(Math.Max(0.25, maxMillis) * System.Diagnostics.Stopwatch.Frequency / 1000.0);
        int brushCount = doc.Brushes.Count;
        var boxes = job.PadBoxes;
        var triggerBrushes = job.TriggerBrushes;
        Vector3 unionMinV = job.UnionMin, unionMaxV = job.UnionMax;
        Vector3 unionCenterV = job.UnionCenter, unionExtentV = job.UnionExtent;
        int processed = 0;

        while (job.Cursor < brushCount)
        {
            VmapBrush b = doc.Brushes[job.Cursor++];
            processed++;
            if (!b.IsToolBrush && (triggerBrushes is null || !triggerBrushes.Contains(b.Id)))
            {
                VmapBrush.BoundsCacheEntry? cb = System.Threading.Volatile.Read(ref b.CachedBounds);
                if (cb is not null && cb.PlaneHash == b.ComputePlaneHash())
                {
                    if (cb.Ok
                        && cb.Maxs.X >= unionMinV.X && cb.Mins.X <= unionMaxV.X
                        && cb.Maxs.Y >= unionMinV.Y && cb.Mins.Y <= unionMaxV.Y
                        && cb.Maxs.Z >= unionMinV.Z && cb.Mins.Z <= unionMaxV.Z)
                    {
                        for (int k = 0; k < boxes.Length; k++)
                        {
                            ref var bx = ref boxes[k];
                            if (cb.Maxs.X >= bx.Min.X && cb.Mins.X <= bx.Max.X
                                && cb.Maxs.Y >= bx.Min.Y && cb.Mins.Y <= bx.Max.Y
                                && cb.Maxs.Z >= bx.Min.Z && cb.Mins.Z <= bx.Max.Z)
                            {
                                job.Obstacles.Add(new BrushObstacle(b, cb.Mins, cb.Maxs));
                                break;
                            }
                        }
                    }
                }
                else if (!VmapIncrementalTracker.BoxIsOutsideBrush(b, unionCenterV, unionExtentV, tolerance: 0.5f))
                {
                    bool nearAny = false;
                    for (int k = 0; k < boxes.Length; k++)
                    {
                        ref var bx = ref boxes[k];
                        if (!VmapIncrementalTracker.BoxIsOutsideBrush(b, bx.Center, bx.Extent, tolerance: 0.5f))
                        {
                            nearAny = true;
                            break;
                        }
                    }
                    if (nearAny && VmapWinding.TryGetBounds(b, out Vector3 lo, out Vector3 hi))
                    {
                        for (int k = 0; k < boxes.Length; k++)
                        {
                            ref var bx = ref boxes[k];
                            if (hi.X >= bx.Min.X && lo.X <= bx.Max.X
                                && hi.Y >= bx.Min.Y && lo.Y <= bx.Max.Y
                                && hi.Z >= bx.Min.Z && lo.Z <= bx.Max.Z)
                            {
                                job.Obstacles.Add(new BrushObstacle(b, lo, hi));
                                break;
                            }
                        }
                    }
                }
            }

            if ((processed & 127) == 0 && processed >= 128
                && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
            {
                arcs = fallback ?? new List<JumpPadArc>(0);
                return false;
            }
        }

        var results = new List<JumpPadArc>(job.Plans.Count);
        for (int i = 0; i < job.Plans.Count; i++)
        {
            var p = job.Plans[i];
            results.Add(ComputeJumpPadArcCore(
                doc, p.Pad, p.Pad.Id, p.Target.Id, p.Start, p.TargetPos, p.LaunchVel, p.FlightTime,
                job.Gravity, job.Segments, p.ArcMin, p.ArcMax, job.Obstacles));
        }

        lock (s_cacheGate)
        {
            s_arcsDoc = new WeakReference<VmapDocument>(doc);
            s_arcsGeomVer = geometryVersion;
            s_arcsBlockVer = blockVer;
            s_arcsCache = results;
            s_pendingArcJob = null;
        }
        arcs = results;
        return true;
    }

    private static List<(VmapEntity Pad, VmapEntity Target, Vector3 Start, Vector3 TargetPos, float Height,
        Vector3 LaunchVel, float FlightTime, Vector3 ArcMin, Vector3 ArcMax)>? CollectJumpPadPlans(
        VmapDocument doc, float grav, out Vector3 unionMin, out Vector3 unionMax)
    {
        unionMin = new Vector3(float.MaxValue);
        unionMax = new Vector3(float.MinValue);
        if (doc.Entities.Count == 0)
            return null;

        Dictionary<string, (VmapEntity First, VmapEntity? Second)>? byTargetName = null;
        List<(VmapEntity Pad, VmapEntity Target, Vector3 Start, Vector3 TargetPos, float Height,
            Vector3 LaunchVel, float FlightTime, Vector3 ArcMin, Vector3 ArcMax)>? plans = null;

        for (int i = 0; i < doc.Entities.Count; i++)
        {
            VmapEntity e = doc.Entities[i];
            if (!IsJumpPad(e))
                continue;
            if (!e.Fields.TryGetValue("target", out string? targetName) || string.IsNullOrWhiteSpace(targetName))
                continue;

            if (byTargetName is null)
            {
                byTargetName = new Dictionary<string, (VmapEntity First, VmapEntity? Second)>(StringComparer.OrdinalIgnoreCase);
                for (int j = 0; j < doc.Entities.Count; j++)
                {
                    VmapEntity te = doc.Entities[j];
                    if (te.Fields.TryGetValue("targetname", out string? tn) && !string.IsNullOrWhiteSpace(tn))
                    {
                        string key = tn.Trim();
                        if (!byTargetName.TryGetValue(key, out var pair))
                            byTargetName[key] = (te, null);
                        else if (pair.Second is null && pair.First.Id != te.Id)
                            byTargetName[key] = (pair.First, te);
                    }
                }
            }

            if (!byTargetName.TryGetValue(targetName.Trim(), out var match))
                continue;
            VmapEntity? target = match.First.Id != e.Id ? match.First : match.Second;
            if (target is null || target.Id == e.Id)
                continue;

            Vector3 startPos = GetEntityPosition(doc, e);
            Vector3 targetPos = GetEntityPosition(doc, target);
            float height = ReadFloatKey(e, "height", 0f);
            (Vector3 launchVel, float flightTime) = CalculateJumpPadVelocity(startPos, targetPos, height, grav);

            Vector3 arcMin = Vector3.Min(startPos, targetPos);
            Vector3 arcMax = Vector3.Max(startPos, targetPos);
            if (flightTime > 1e-5f && float.IsFinite(flightTime))
            {
                float tApex = Math.Clamp(launchVel.Z / grav, 0f, flightTime);
                Vector3 apex = EvalBallistic(startPos, launchVel, grav, tApex);
                arcMin = Vector3.Min(arcMin, apex);
                arcMax = Vector3.Max(arcMax, apex);
            }
            var padVec = new Vector3(1f);
            arcMin -= padVec;
            arcMax += padVec;

            unionMin = Vector3.Min(unionMin, arcMin);
            unionMax = Vector3.Max(unionMax, arcMax);
            plans ??= new();
            plans.Add((e, target, startPos, targetPos, height, launchVel, flightTime, arcMin, arcMax));
        }

        return plans;
    }

    /// <summary>Cached <see cref="ResolveLinks"/> shared across 3D gizmos and Radiant 2D panes for a given
    /// <c>(Document, GeometryVersion)</c>.</summary>
    public static List<VmapEntityLink> GetCachedLinks(VmapDocument doc, int geometryVersion)
    {
        ArgumentNullException.ThrowIfNull(doc);
        lock (s_cacheGate)
        {
            if (s_linksCache is not null && s_linksGeomVer == geometryVersion
                && s_linksDoc is not null && s_linksDoc.TryGetTarget(out VmapDocument? cached)
                && ReferenceEquals(cached, doc))
            {
                return s_linksCache;
            }
        }
        List<VmapEntityLink> fresh = ResolveLinks(doc);
        lock (s_cacheGate)
        {
            s_linksDoc = new WeakReference<VmapDocument>(doc);
            s_linksGeomVer = geometryVersion;
            s_linksCache = fresh;
        }
        return fresh;
    }

    /// <summary>Cached <see cref="ComputeAllJumpPadArcs"/> shared across 3D gizmos and Radiant 2D panes for a
    /// given <c>(Document, GeometryVersion, BlockVersion)</c>.</summary>
    public static List<JumpPadArc> GetCachedJumpPadArcs(VmapDocument doc, int geometryVersion)
    {
        ArgumentNullException.ThrowIfNull(doc);
        uint blockVer = doc.Blocks.BlockVersion;
        lock (s_cacheGate)
        {
            if (s_arcsCache is not null && s_arcsGeomVer == geometryVersion && s_arcsBlockVer == blockVer
                && s_arcsDoc is not null && s_arcsDoc.TryGetTarget(out VmapDocument? cached)
                && ReferenceEquals(cached, doc))
            {
                return s_arcsCache;
            }
        }
        List<JumpPadArc> fresh = ComputeAllJumpPadArcs(doc);
        lock (s_cacheGate)
        {
            s_arcsDoc = new WeakReference<VmapDocument>(doc);
            s_arcsGeomVer = geometryVersion;
            s_arcsBlockVer = blockVer;
            s_arcsCache = fresh;
        }
        return fresh;
    }

    public static List<JumpPadArc> ComputeAllJumpPadArcs(
        VmapDocument doc,
        float gravity = DefaultGravity,
        int sampleCount = DefaultSampleCount)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var results = new List<JumpPadArc>();
        if (doc.Entities.Count == 0)
            return results;

        float grav = gravity > 0f && float.IsFinite(gravity) ? gravity : DefaultGravity;
        int segments = Math.Clamp(sampleCount, 8, 128);
        var plans = CollectJumpPadPlans(doc, grav, out Vector3 unionMin, out Vector3 unionMax);

        if (plans is null || plans.Count == 0)
            return results;

        HashSet<int>? triggerBrushes = CollectTriggerBrushIds(doc);
        var padBoxes = new (Vector3 Min, Vector3 Max, Vector3 Center, Vector3 Extent)[plans.Count];
        for (int i = 0; i < plans.Count; i++)
        {
            var p = plans[i];
            padBoxes[i] = (p.ArcMin, p.ArcMax, (p.ArcMin + p.ArcMax) * 0.5f, (p.ArcMax - p.ArcMin) * 0.5f);
        }
        List<BrushObstacle> sharedObstacles = CollectObstaclesInBoxes(doc, triggerBrushes, unionMin, unionMax, padBoxes);

        for (int i = 0; i < plans.Count; i++)
        {
            var p = plans[i];
            results.Add(ComputeJumpPadArcCore(
                doc, p.Pad, p.Pad.Id, p.Target.Id, p.Start, p.TargetPos, p.LaunchVel, p.FlightTime,
                grav, segments, p.ArcMin, p.ArcMax, sharedObstacles));
        }

        return results;
    }

    private static JumpPadArc ComputeJumpPadArcBetween(
        VmapDocument doc,
        VmapEntity? pad,
        int padEntityId,
        int targetEntityId,
        Vector3 startPos,
        Vector3 targetPos,
        float height,
        float gravity,
        int sampleCount)
    {
        float grav = gravity > 0f && float.IsFinite(gravity) ? gravity : DefaultGravity;
        (Vector3 launchVel, float flightTime) = CalculateJumpPadVelocity(startPos, targetPos, height, grav);
        int segments = Math.Clamp(sampleCount, 8, 128);

        Vector3 arcMin = Vector3.Min(startPos, targetPos);
        Vector3 arcMax = Vector3.Max(startPos, targetPos);
        if (flightTime > 1e-5f && float.IsFinite(flightTime))
        {
            float tApex = Math.Clamp(launchVel.Z / grav, 0f, flightTime);
            Vector3 apex = EvalBallistic(startPos, launchVel, grav, tApex);
            arcMin = Vector3.Min(arcMin, apex);
            arcMax = Vector3.Max(arcMax, apex);
        }
        var padVec = new Vector3(1f);
        arcMin -= padVec;
        arcMax += padVec;

        List<BrushObstacle> obstacles = flightTime > 1e-5f && float.IsFinite(flightTime)
            ? CollectObstaclesInBox(doc, CollectTriggerBrushIds(doc), arcMin, arcMax)
            : new List<BrushObstacle>(0);

        return ComputeJumpPadArcCore(
            doc, pad, padEntityId, targetEntityId, startPos, targetPos, launchVel, flightTime,
            grav, segments, arcMin, arcMax, obstacles);
    }

    private static JumpPadArc ComputeJumpPadArcCore(
        VmapDocument doc,
        VmapEntity? pad,
        int padEntityId,
        int targetEntityId,
        Vector3 startPos,
        Vector3 targetPos,
        Vector3 launchVel,
        float flightTime,
        float grav,
        int segments,
        Vector3 arcMin,
        Vector3 arcMax,
        List<BrushObstacle> candidateObstacles)
    {
        if (flightTime <= 1e-5f || !float.IsFinite(flightTime))
        {
            bool misses = (targetPos - startPos).LengthSquared() > 1f;
            return new JumpPadArc(
                padEntityId,
                targetEntityId,
                startPos,
                targetPos,
                new[] { startPos, targetPos },
                launchVel,
                startPos,
                startPos,
                0f,
                HitsCeiling: false,
                MissesTarget: misses);
        }

        var points = new List<Vector3>(segments + 1) { startPos };

        // Exact analytical apex within [0, flightTime].
        float tApex = Math.Clamp(launchVel.Z / grav, 0f, flightTime);
        Vector3 apex = EvalBallistic(startPos, launchVel, grav, tApex);

        HashSet<int>? padBrushIds = pad is { BrushIds.Count: > 0 } ? new HashSet<int>(pad.BrushIds) : null;
        // Narrow to obstacles overlapping this specific pad's AABB (and excluding the pad's own brushes).
        var localObstacles = new List<BrushObstacle>(Math.Min(candidateObstacles.Count, 64));
        for (int i = 0; i < candidateObstacles.Count; i++)
        {
            BrushObstacle obs = candidateObstacles[i];
            if (padBrushIds is not null && padBrushIds.Contains(obs.Brush.Id))
                continue;
            if (obs.Maxs.X < arcMin.X || obs.Mins.X > arcMax.X
                || obs.Maxs.Y < arcMin.Y || obs.Mins.Y > arcMax.Y
                || obs.Maxs.Z < arcMin.Z || obs.Mins.Z > arcMax.Z)
                continue;
            localObstacles.Add(obs);
        }

        bool hasBlocks = doc.Blocks.TotalBlockCount > 0;

        bool hitsCeiling = false;
        bool missesTarget = false;
        Vector3 landingPos = targetPos;
        float actualFlightTime = flightTime;

        Vector3 prev = startPos;
        float prevT = 0f;

        for (int i = 1; i <= segments; i++)
        {
            float t = flightTime * i / segments;
            Vector3 next = i == segments ? targetPos : EvalBallistic(startPos, launchVel, grav, t);

            bool hitAny = false;
            float hitFrac = float.MaxValue;
            Vector3 hitPos = next;
            Vector3 hitNormal = Vector3.UnitZ;

            if (localObstacles.Count > 0
                && TryTraceObstacles(localObstacles, prev, next, out float brushFrac, out Vector3 brushPos, out Vector3 brushNormal))
            {
                hitAny = true;
                hitFrac = brushFrac;
                hitPos = brushPos;
                hitNormal = brushNormal;
            }

            if (hasBlocks)
            {
                Vector3 seg = next - prev;
                float segLen = seg.Length();
                if (segLen > 1e-4f)
                {
                    BlockRaycastHit blk = doc.Blocks.Raycast(prev, seg / segLen, segLen);
                    if (blk.Hit && blk.Distance > 1e-3f)
                    {
                        float blkFrac = Math.Clamp(blk.Distance / segLen, 0f, 1f);
                        if (!hitAny || blkFrac < hitFrac)
                        {
                            hitAny = true;
                            hitFrac = blkFrac;
                            hitPos = blk.HitPoint;
                            hitNormal = blk.FaceNormal;
                        }
                    }
                }
            }

            if (hitAny)
            {
                // Landing right on a floor surface at TargetPos is a clean arrival, not an obstruction.
                bool cleanArrival = (hitPos - targetPos).LengthSquared() <= 16f && hitNormal.Z > 0.5f;
                if (!cleanArrival)
                {
                    points.Add(hitPos);
                    landingPos = hitPos;
                    actualFlightTime = prevT + (t - prevT) * hitFrac;
                    hitsCeiling = hitNormal.Z < -0.5f;
                    missesTarget = true;

                    // Re-clamp apex to the reached portion of the flight.
                    float reachedApexT = Math.Clamp(launchVel.Z / grav, 0f, actualFlightTime);
                    apex = EvalBallistic(startPos, launchVel, grav, reachedApexT);
                    break;
                }
            }

            points.Add(next);
            prev = next;
            prevT = t;
        }

        return new JumpPadArc(
            padEntityId,
            targetEntityId,
            startPos,
            targetPos,
            points.ToArray(),
            launchVel,
            apex,
            landingPos,
            actualFlightTime,
            hitsCeiling,
            missesTarget);
    }

    /// <summary>
    /// Faithful port of <c>Jumppads.CalculateVelocity</c> (<c>trigger_push_calculatevelocity</c> in Xonotic):
    /// solves the launch velocity and flight time from <paramref name="startPos"/> to <paramref name="targetPos"/>
    /// with apex height bias <paramref name="height"/> under gravity <paramref name="gravity"/>.
    /// </summary>
    public static (Vector3 LaunchVelocity, float FlightTimeSeconds) CalculateJumpPadVelocity(
        Vector3 startPos,
        Vector3 targetPos,
        float height,
        float gravity = DefaultGravity)
    {
        float grav = gravity > 0f && float.IsFinite(gravity) ? gravity : DefaultGravity;

        float zdist = targetPos.Z - startPos.Z;
        var flat = new Vector3(targetPos.X - startPos.X, targetPos.Y - startPos.Y, 0f);
        float sdist = flat.Length();
        Vector3 sdir = sdist > 1e-6f ? flat / sdist : Vector3.Zero;

        // Apex height above startPos (exact Jumppads.CalculateVelocity formula).
        float jumpHeight = MathF.Abs(height);
        if (zdist > 0f)
            jumpHeight += zdist;

        float vz = MathF.Sqrt(MathF.Abs(2f * grav * jumpHeight));
        if (height < 0f && zdist < 0f)
            vz = -vz;

        // Solve 0.5 * grav * t^2 - vz * t + zdist = 0.
        (float sx, float sy, bool two) = SolveQuadratic(0.5f * grav, -vz, zdist);
        if (!two)
            sy = sx;
        if (zdist == 0f)
            sx = sy;

        float flightTime = zdist < 0f
            ? sy
            : (height < 0f ? sx : sy);

        float vs = flightTime > 1e-6f ? sdist / flightTime : 0f;
        Vector3 velocity = sdir * vs + new Vector3(0f, 0f, vz);
        return (velocity, MathF.Max(0f, flightTime));
    }

    /// <summary>
    /// Build a single undoable op (<see cref="SetObjectsOp"/>) that re-aims jump pad <paramref name="padEntityId"/>
    /// to land at <paramref name="newLandingPos"/>: moves its existing target entity if present, or creates
    /// and links a fresh <c>target_position</c> entity when the pad has none yet.
    /// </summary>
    public static SetObjectsOp? BuildReaimJumpPadOp(VmapDocument doc, int padEntityId, Vector3 newLandingPos)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (doc.FindEntity(padEntityId) is not { } pad)
            return null;

        VmapEntity? existingTarget = FindPrimaryTarget(doc, pad);
        if (existingTarget is not null && !existingTarget.IsBrushEntity)
        {
            VmapEntity moved = existingTarget.Clone();
            moved.SetOrigin(newLandingPos);
            return new SetObjectsOp(
                Array.Empty<VmapBrush>(),
                Array.Empty<VmapPatch>(),
                new[] { moved },
                Array.Empty<int>(),
                Array.Empty<int>(),
                Array.Empty<int>(),
                description: $"Re-aim jump pad #{padEntityId}");
        }

        string targetName = pad.Fields.TryGetValue("target", out string? existingName)
            && !string.IsNullOrWhiteSpace(existingName)
            ? existingName.Trim()
            : MakeUniqueTargetName(doc, $"jumppad_target_{pad.Id}");

        var newTarget = new VmapEntity
        {
            Id = doc.NextEntityId(),
            ClassName = "target_position",
        };
        newTarget.Fields["classname"] = "target_position";
        newTarget.Fields["targetname"] = targetName;
        newTarget.SetOrigin(newLandingPos);

        VmapEntity updatedPad = pad.Clone();
        updatedPad.Fields["target"] = targetName;

        return new SetObjectsOp(
            Array.Empty<VmapBrush>(),
            Array.Empty<VmapPatch>(),
            new[] { updatedPad, newTarget },
            Array.Empty<int>(),
            Array.Empty<int>(),
            Array.Empty<int>(),
            description: $"Re-aim jump pad #{padEntityId}");
    }

    /// <summary>
    /// World-space anchor position of <paramref name="entity"/>: the bounding-box center of its owned
    /// brushes/patches for a brush entity, or its <c>origin</c> key for a point entity.
    /// </summary>
    public static Vector3 GetEntityPosition(VmapDocument doc, VmapEntity entity)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(entity);

        if (entity.IsBrushEntity
            && VmapEdit.TryGetSelectionBounds(doc, entity.BrushIds, entity.PatchIds, null, null, out Vector3 lo, out Vector3 hi))
        {
            return (lo + hi) * 0.5f;
        }

        return entity.Origin();
    }

    /// <summary>Look up the first entity matching <paramref name="source"/>'s <c>target</c> key.</summary>
    public static VmapEntity? FindPrimaryTarget(VmapDocument doc, VmapEntity source)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(source);

        if (!source.Fields.TryGetValue("target", out string? targetName) || string.IsNullOrWhiteSpace(targetName))
            return null;

        string want = targetName.Trim();
        foreach (VmapEntity e in doc.Entities)
        {
            if (e.Id == source.Id)
                continue;
            if (e.Fields.TryGetValue("targetname", out string? tn)
                && string.Equals(tn.Trim(), want, StringComparison.OrdinalIgnoreCase))
            {
                return e;
            }
        }
        return null;
    }

    // =============================================================================================
    //  Internals
    // =============================================================================================

    private readonly record struct BrushObstacle(VmapBrush Brush, Vector3 Mins, Vector3 Maxs);

    private static Vector3 EvalBallistic(Vector3 start, Vector3 vel, float gravity, float t)
        => start + vel * t + new Vector3(0f, 0f, -0.5f * gravity * t * t);

    private static EntityLinkKind ClassifyLinkKind(string className)
    {
        if (string.IsNullOrEmpty(className))
            return EntityLinkKind.Generic;

        if (className.Equals("trigger_push", StringComparison.OrdinalIgnoreCase)
            || className.Equals("trigger_push_velocity", StringComparison.OrdinalIgnoreCase)
            || className.Equals("target_push", StringComparison.OrdinalIgnoreCase))
        {
            return EntityLinkKind.JumpPad;
        }

        if (className.Contains("teleport", StringComparison.OrdinalIgnoreCase))
            return EntityLinkKind.Teleporter;

        if (className.StartsWith("trigger_", StringComparison.OrdinalIgnoreCase)
            || className.Equals("func_button", StringComparison.OrdinalIgnoreCase)
            || className.Equals("func_door", StringComparison.OrdinalIgnoreCase)
            || className.Equals("func_plat", StringComparison.OrdinalIgnoreCase))
        {
            return EntityLinkKind.Trigger;
        }

        return EntityLinkKind.Generic;
    }

    private static HashSet<int>? CollectTriggerBrushIds(VmapDocument doc)
    {
        HashSet<int>? triggerBrushes = null;
        for (int i = 0; i < doc.Entities.Count; i++)
        {
            VmapEntity e = doc.Entities[i];
            if (!e.IsBrushEntity || !VmapVisibility.IsTriggerEntity(e))
                continue;
            triggerBrushes ??= new HashSet<int>();
            for (int j = 0; j < e.BrushIds.Count; j++)
                triggerBrushes.Add(e.BrushIds[j]);
        }
        return triggerBrushes;
    }

    private static List<BrushObstacle> CollectObstaclesInBoxes(
        VmapDocument doc,
        HashSet<int>? triggerBrushes,
        Vector3 unionMin,
        Vector3 unionMax,
        (Vector3 Min, Vector3 Max, Vector3 Center, Vector3 Extent)[] boxes)
    {
        if (boxes.Length == 1)
            return CollectObstaclesInBox(doc, triggerBrushes, boxes[0].Min, boxes[0].Max);

        Vector3 unionCenter = (unionMin + unionMax) * 0.5f;
        Vector3 unionExtent = (unionMax - unionMin) * 0.5f;
        var list = new List<BrushObstacle>(64);

        for (int i = 0; i < doc.Brushes.Count; i++)
        {
            VmapBrush b = doc.Brushes[i];
            if (b.IsToolBrush)
                continue;
            if (triggerBrushes is not null && triggerBrushes.Contains(b.Id))
                continue;

            VmapBrush.BoundsCacheEntry? cb = System.Threading.Volatile.Read(ref b.CachedBounds);
            if (cb is not null && cb.PlaneHash == b.ComputePlaneHash())
            {
                if (!cb.Ok)
                    continue;
                if (cb.Maxs.X < unionMin.X || cb.Mins.X > unionMax.X
                    || cb.Maxs.Y < unionMin.Y || cb.Mins.Y > unionMax.Y
                    || cb.Maxs.Z < unionMin.Z || cb.Mins.Z > unionMax.Z)
                    continue;
                bool hitsAny = false;
                for (int k = 0; k < boxes.Length; k++)
                {
                    ref var bx = ref boxes[k];
                    if (cb.Maxs.X >= bx.Min.X && cb.Mins.X <= bx.Max.X
                        && cb.Maxs.Y >= bx.Min.Y && cb.Mins.Y <= bx.Max.Y
                        && cb.Maxs.Z >= bx.Min.Z && cb.Mins.Z <= bx.Max.Z)
                    {
                        hitsAny = true;
                        break;
                    }
                }
                if (hitsAny)
                    list.Add(new BrushObstacle(b, cb.Mins, cb.Maxs));
                continue;
            }

            if (VmapIncrementalTracker.BoxIsOutsideBrush(b, unionCenter, unionExtent, tolerance: 0.5f))
                continue;

            bool nearAnyBox = false;
            for (int k = 0; k < boxes.Length; k++)
            {
                ref var bx = ref boxes[k];
                if (!VmapIncrementalTracker.BoxIsOutsideBrush(b, bx.Center, bx.Extent, tolerance: 0.5f))
                {
                    nearAnyBox = true;
                    break;
                }
            }
            if (!nearAnyBox)
                continue;

            if (!VmapWinding.TryGetBounds(b, out Vector3 lo, out Vector3 hi))
                continue;
            bool overlapsAny = false;
            for (int k = 0; k < boxes.Length; k++)
            {
                ref var bx = ref boxes[k];
                if (hi.X >= bx.Min.X && lo.X <= bx.Max.X
                    && hi.Y >= bx.Min.Y && lo.Y <= bx.Max.Y
                    && hi.Z >= bx.Min.Z && lo.Z <= bx.Max.Z)
                {
                    overlapsAny = true;
                    break;
                }
            }
            if (overlapsAny)
                list.Add(new BrushObstacle(b, lo, hi));
        }

        return list;
    }

    private static List<BrushObstacle> CollectObstaclesInBox(
        VmapDocument doc,
        HashSet<int>? triggerBrushes,
        Vector3 boxMin,
        Vector3 boxMax)
    {
        Vector3 boxCenter = (boxMin + boxMax) * 0.5f;
        Vector3 boxExtent = (boxMax - boxMin) * 0.5f;
        var list = new List<BrushObstacle>(64);

        for (int i = 0; i < doc.Brushes.Count; i++)
        {
            VmapBrush b = doc.Brushes[i];
            if (b.IsToolBrush)
                continue;
            if (triggerBrushes is not null && triggerBrushes.Contains(b.Id))
                continue;

            VmapBrush.BoundsCacheEntry? cb = System.Threading.Volatile.Read(ref b.CachedBounds);
            if (cb is not null && cb.PlaneHash == b.ComputePlaneHash())
            {
                if (!cb.Ok)
                    continue;
                if (cb.Maxs.X < boxMin.X || cb.Mins.X > boxMax.X
                    || cb.Maxs.Y < boxMin.Y || cb.Mins.Y > boxMax.Y
                    || cb.Maxs.Z < boxMin.Z || cb.Mins.Z > boxMax.Z)
                    continue;
                list.Add(new BrushObstacle(b, cb.Mins, cb.Maxs));
                continue;
            }

            if (VmapIncrementalTracker.BoxIsOutsideBrush(b, boxCenter, boxExtent, tolerance: 0.5f))
                continue;
            if (!VmapWinding.TryGetBounds(b, out Vector3 lo, out Vector3 hi))
                continue;
            if (hi.X < boxMin.X || lo.X > boxMax.X
                || hi.Y < boxMin.Y || lo.Y > boxMax.Y
                || hi.Z < boxMin.Z || lo.Z > boxMax.Z)
                continue;

            list.Add(new BrushObstacle(b, lo, hi));
        }

        return list;
    }

    /// <summary>Exact ray-segment intersection against convex brush half-spaces (Quake brush clip).</summary>
    private static bool TryTraceObstacles(
        List<BrushObstacle> obstacles,
        Vector3 a,
        Vector3 b,
        out float bestFrac,
        out Vector3 hitPos,
        out Vector3 hitNormal)
    {
        bestFrac = float.MaxValue;
        hitPos = b;
        hitNormal = Vector3.UnitZ;
        bool hit = false;

        Vector3 segMin = Vector3.Min(a, b);
        Vector3 segMax = Vector3.Max(a, b);

        for (int oi = 0; oi < obstacles.Count; oi++)
        {
            BrushObstacle obs = obstacles[oi];
            if (obs.Maxs.X < segMin.X || obs.Mins.X > segMax.X
                || obs.Maxs.Y < segMin.Y || obs.Mins.Y > segMax.Y
                || obs.Maxs.Z < segMin.Z || obs.Mins.Z > segMax.Z)
            {
                continue;
            }

            if (TryIntersectBrush(obs.Brush.Faces, a, b, out float frac, out Vector3 normal)
                && frac < bestFrac)
            {
                bestFrac = frac;
                hitNormal = normal;
                hitPos = a + (b - a) * frac;
                hit = true;
            }
        }

        return hit;
    }

    private static bool TryIntersectBrush(
        List<VmapFace> faces,
        Vector3 a,
        Vector3 b,
        out float enterFrac,
        out Vector3 enterNormal)
    {
        enterFrac = 0f;
        float leaveFrac = 1f;
        enterNormal = Vector3.UnitZ;
        bool entered = false;

        for (int i = 0; i < faces.Count; i++)
        {
            VmapPlane p = faces[i].Plane;
            float d1 = p.Distance(a);
            float d2 = p.Distance(b);

            if (d1 > 0f && d2 > 0f)
                return false; // completely outside this plane

            if (d1 <= 0f && d2 <= 0f)
                continue; // completely inside

            float denom = d1 - d2;
            if (MathF.Abs(denom) < 1e-12f)
                continue;

            float f = d1 / denom;
            if (d1 > 0f)
            {
                if (f > enterFrac)
                {
                    enterFrac = f;
                    enterNormal = p.Normal;
                    entered = true;
                }
            }
            else
            {
                if (f < leaveFrac)
                    leaveFrac = f;
            }

            if (enterFrac > leaveFrac)
                return false;
        }

        // Ignore starting already buried if no plane was crossed into solid; otherwise valid hit.
        return entered && enterFrac <= leaveFrac && enterFrac >= 0f && enterFrac <= 1f;
    }

    private static (float x, float y, bool twoRoots) SolveQuadratic(float a, float b, float c)
    {
        double da = a, db = b, dc = c;
        if (Math.Abs(da) < 1e-12)
        {
            if (Math.Abs(db) < 1e-12)
                return (0f, 0f, false);
            float r = (float)(-dc / db);
            return (r, r, false);
        }

        double disc = db * db - 4.0 * da * dc;
        // Guard float32 roundoff in vz = sqrt(2 * g * zdist) when height == 0 (analytically disc == 0).
        double tol = 1e-4 * Math.Max(1.0, db * db);
        if (disc < -tol)
            return (0f, 0f, false);
        if (disc <= 0.0)
        {
            float root = (float)(-db / (2.0 * da));
            return (root, root, false);
        }

        double sq = Math.Sqrt(disc);
        double x0 = (-db - sq) / (2.0 * da);
        double x1 = (-db + sq) / (2.0 * da);
        if (x0 > x1)
            (x0, x1) = (x1, x0);
        return ((float)x0, (float)x1, true);
    }

    private static float ReadFloatKey(VmapEntity e, string key, float fallback)
        => e.Fields.TryGetValue(key, out string? s)
            && float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float v)
            && float.IsFinite(v)
            ? v
            : fallback;

    private static string MakeUniqueTargetName(VmapDocument doc, string baseName)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (VmapEntity e in doc.Entities)
            if (e.Fields.TryGetValue("targetname", out string? tn) && !string.IsNullOrWhiteSpace(tn))
                used.Add(tn.Trim());

        if (!used.Contains(baseName))
            return baseName;

        for (int suffix = 2; suffix < 10000; suffix++)
        {
            string candidate = $"{baseName}_{suffix}";
            if (!used.Contains(candidate))
                return candidate;
        }
        return $"{baseName}_{Guid.NewGuid():N}";
    }
}
