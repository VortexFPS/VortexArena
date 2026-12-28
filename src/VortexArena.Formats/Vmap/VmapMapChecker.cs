using System.Globalization;
using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>Severity tier for a live map-checker diagnostic (backlog T10).</summary>
public enum MapCheckSeverity
{
    Error,
    Warning,
    Info,
}

/// <summary>The eight diagnostic categories evaluated by <see cref="VmapMapChecker"/> (backlog T10).</summary>
public enum MapCheckCategory
{
    /// <summary>1. Map has no player spawn points.</summary>
    MissingSpawns,

    /// <summary>2. Entity lies outside the world brush envelope or spawn faces an unsealed void gap.</summary>
    VoidLeak,

    /// <summary>3. Adjacent walkable floors differ by 31.5u–64u without an intervening step or ramp.</summary>
    TallStep,

    /// <summary>4. Parallel opposing vertical walls form a walkable gap wider than 4u and narrower than 32u.</summary>
    NarrowDoorway,

    /// <summary>5. Spawn or pickup entity overlaps solid geometry (buried) or sits &gt;24u above the floor (floating).</summary>
    FloatingOrBuriedEntity,

    /// <summary>6. Point light origin lies strictly inside a solid structural brush.</summary>
    LightInSolid,

    /// <summary>7. Jump pad (<c>trigger_push</c>) has a missing, broken, buried, or obstructed target arc.</summary>
    JumpPadMiss,

    /// <summary>8. Textured non-tool brush face is completely occluded by neighbouring solid geometry.</summary>
    BuriedTexturedFace,
}

/// <summary>
/// One clickable problem reported by <see cref="VmapMapChecker.Check"/> (backlog T10).
/// Carries both the offending world position (<see cref="WorldPos"/>) and a camera standoff position
/// (<see cref="FocusTargetPos"/>) so clicking any row flies directly to the issue looking straight at it.
/// </summary>
public sealed record MapCheckIssue(
    string Id,
    MapCheckSeverity Severity,
    MapCheckCategory Category,
    string Title,
    string Detail,
    Vector3 WorldPos,
    Vector3 FocusTargetPos,
    int? RelatedBrushId = null,
    int? RelatedEntityId = null,
    int? RelatedPatchId = null,
    int? RelatedFaceIndex = null);

/// <summary>
/// Pure Godot-free live map validator implementing all eight T10 diagnostics from the map-editor backlog
/// and overhaul plan §9. Designed to run cleanly and fast against any <see cref="VmapDocument"/> without
/// requiring a compiled BSP or running Godot runtime.
/// </summary>
public static class VmapMapChecker
{
    private const int ContentsSolid = 0x1;
    private const int ContentsTranslucent = 0x2000_0000;

    /// <summary>Minimum height delta flagged as a tall step (just above Xonotic's 31u <c>sv_stepheight</c>).</summary>
    public const float TallStepMinDelta = 31.5f;

    /// <summary>Maximum height delta flagged as a tall step (taller vertical drops are ledges/walls, not bad stairs).</summary>
    public const float TallStepMaxDelta = 64f;

    /// <summary>Minimum separation between opposing walls considered an intentional passage gap (smaller is a seam/trim).</summary>
    public const float NarrowGapMinWidth = 4f;

    /// <summary>Minimum doorway/corridor width required for a standing player hull (32u).</summary>
    public const float NarrowGapMaxWidth = EditorScaleAidsModel.PlayerWidth;

    /// <summary>Maximum height above the nearest floor below before an item or spawn is flagged as floating.</summary>
    public const float FloatingThreshold = 24f;

    /// <summary>Maximum individual issues emitted per category to keep huge maps responsive.</summary>
    public const int DefaultMaxIssuesPerCategory = 128;

    private const float Gravity = 800f;
    private const float GridCellSize = 128f;
    private const float InsideSolidMargin = 0.5f;

    private static readonly Vector3 DefaultItemMins = new(-16f, -16f, -16f);
    private static readonly Vector3 DefaultItemMaxs = new(16f, 16f, 16f);
    private static readonly Vector3 DefaultFocusOffset = new(-160f, -120f, 88f);

    /// <summary>
    /// Run all eight T10 map checks against <paramref name="doc"/> and return issues sorted by severity
    /// (<see cref="MapCheckSeverity.Error"/>, <see cref="MapCheckSeverity.Warning"/>,
    /// <see cref="MapCheckSeverity.Info"/>), then category, then id.
    /// </summary>
    public static IReadOnlyList<MapCheckIssue> Check(
        VmapDocument doc,
        EntityDefs? defs = null,
        int maxIssuesPerCategory = DefaultMaxIssuesPerCategory)
        => Check(doc, defs, maxIssuesPerCategory, CancellationToken.None);

    /// <summary>
    /// Run all eight T10 map checks against <paramref name="doc"/> with cooperative cancellation for background
    /// editor runs.
    /// </summary>
    public static IReadOnlyList<MapCheckIssue> Check(
        VmapDocument doc,
        EntityDefs? defs,
        int maxIssuesPerCategory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(doc);
        int cap = Math.Max(1, maxIssuesPerCategory);
        cancellationToken.ThrowIfCancellationRequested();

        // Identify brush entities that are non-solid volumes (triggers, etc.) so they don't count as solid architecture.
        var nonSolidBrushIds = CollectNonSolidEntityBrushIds(doc.Entities);

        var candidates = new List<VmapBrush>(doc.Brushes.Count);
        int totalCandidateFaces = 0;
        for (int i = 0; i < doc.Brushes.Count; i++)
        {
            VmapBrush b = doc.Brushes[i];
            if (nonSolidBrushIds.Contains(b.Id))
                continue;
            if (!IsSolidBrush(b))
                continue;
            candidates.Add(b);
            totalCandidateFaces += b.Faces.Count;
        }

        long poolGen = VmapMapCheckJob.CurrentPoolGeneration();
        int estFaceChunks = (totalCandidateFaces + VmapMapCheckJob.ChunkSize - 1) >> VmapMapCheckJob.ChunkShift;
        var faceChunkList = totalCandidateFaces > 0 ? new List<VmapMapCheckJob.FaceSnap[]>(estFaceChunks) : null;
        VmapMapCheckJob.FaceSnap[][]? faceChunks = null;
        try
        {
            var faceStarts = new int[candidates.Count];
            int fi = 0;
            for (int i = 0; i < candidates.Count; i++)
            {
                VmapBrush b = candidates[i];
                faceStarts[i] = fi;
                for (int f = 0; f < b.Faces.Count; f++)
                {
                    int fIdx = fi++;
                    int fChunkIdx = fIdx >> VmapMapCheckJob.ChunkShift;
                    int fOffset = fIdx & VmapMapCheckJob.ChunkMask;
                    while (faceChunkList!.Count <= fChunkIdx)
                        VmapMapCheckJob.RentChunk(faceChunkList, poolGen);
                    VmapFace face = b.Faces[f];
                    faceChunkList[fChunkIdx][fOffset] = new VmapMapCheckJob.FaceSnap(face.Plane, face.Material, face.SurfaceFlags);
                }
            }
            faceChunks = faceChunkList is { Count: > 0 } ? faceChunkList.ToArray() : null;
            faceChunkList = null;
            var flatFaces = new VmapMapCheckJob.ChunkedSnap<VmapMapCheckJob.FaceSnap>(faceChunks, fi);

            // Building windings for every solid brush is independent per brush and dominates the check on large maps.
            var built = new (bool Ok, SolidBrushInfo Info, ulong DrawMask, bool[]? DrawOverflow)[candidates.Count];
            var parallelOpts = new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = Math.Max(1, Math.Min(Environment.ProcessorCount - 1, 4)),
            };
            Parallel.For(0, candidates.Count, parallelOpts, i =>
            {
                VmapBrush b = candidates[i];
                Vector3[][] windings = VmapWinding.GetOrBuildBrushWindings(b, out bool hasBounds, out Vector3 lo, out Vector3 hi);
                if (!hasBounds)
                    return;

                int fc = b.Faces.Count;
                int fStart = faceStarts[i];
                var planes = new VmapPlane[fc];
                ulong drawMask = 0UL;
                bool[]? drawOverflow = fc > 64 ? new bool[fc - 64] : null;
                for (int f = 0; f < fc; f++)
                {
                    VmapMapCheckJob.FaceSnap fs = flatFaces[fStart + f];
                    planes[f] = fs.Plane;
                    bool draws = !VmapBrush.IsToolMaterial(fs.Material)
                        && (fs.SurfaceFlags & VmapGeometryBuilder.SurfaceNoDraw) == 0;
                    if (draws)
                    {
                        if (f < 64) drawMask |= 1UL << f;
                        else drawOverflow![f - 64] = true;
                    }
                }

                bool isOpaque = !b.IsToolBrush && (b.ContentFlags & ContentsTranslucent) == 0;
                built[i] = (true, new SolidBrushInfo(b.Id, b.IsDetail, b.IsToolBrush, isOpaque, fStart, fc, planes, windings, lo, hi), drawMask, drawOverflow);
            });

            return RunAllChecks(doc, doc.Entities, flatFaces, built, brushEntityCenters: null, defs, cap, cancellationToken);
        }
        finally
        {
            VmapMapCheckJob.ReturnChunkList(ref faceChunkList, clear: true, poolGen);
            VmapMapCheckJob.ReturnChunks(ref faceChunks, clear: true, poolGen);
        }
    }

    /// <summary>
    /// Zero-hydration worker path used by <see cref="VmapMapCheckJob"/>: validates SOH-chunked
    /// <see cref="VmapMapCheckJob.BrushSnap"/> and <see cref="VmapMapCheckJob.FaceSnap"/> snapshots directly
    /// while reusing plane-hash-validated brush windings.
    /// Produces identical <see cref="MapCheckIssue"/> results to <see cref="Check(VmapDocument, EntityDefs?, int, CancellationToken)"/>.
    /// </summary>
    internal static IReadOnlyList<MapCheckIssue> CheckFlat(
        VmapMapCheckJob.ChunkedSnap<VmapMapCheckJob.BrushSnap> brushes,
        VmapMapCheckJob.ChunkedSnap<VmapMapCheckJob.FaceSnap> faces,
        VmapEntity[] entities,
        Dictionary<int, Vector3>? brushEntityCenters,
        EntityDefs? defs,
        int maxIssuesPerCategory,
        CancellationToken cancellationToken,
        out (int BrushIndex, VmapBrush.WindingsCacheEntry Windings, VmapBrush.BoundsCacheEntry Bounds)[]? newCaches)
    {
        int cap = Math.Max(1, maxIssuesPerCategory);
        cancellationToken.ThrowIfCancellationRequested();

        var nonSolidBrushIds = CollectNonSolidEntityBrushIds(entities);

        int brushCount = brushes.Count;
        var candidateIndices = new List<int>(brushCount);
        for (int i = 0; i < brushCount; i++)
        {
            VmapMapCheckJob.BrushSnap b = brushes[i];
            if ((b.ContentFlags & ContentsSolid) == 0 || b.FaceCount < 4)
                continue;
            if (nonSolidBrushIds.Contains(b.Id))
                continue;
            candidateIndices.Add(i);
        }

        var built = new (bool Ok, SolidBrushInfo Info, ulong DrawMask, bool[]? DrawOverflow)[candidateIndices.Count];
        System.Collections.Concurrent.ConcurrentBag<(int BrushIndex, VmapBrush.WindingsCacheEntry Windings, VmapBrush.BoundsCacheEntry Bounds)>? cacheUpdates = null;
        // Leave headroom for Godot main/render threads and any concurrent background light bake.
        int maxDop = Math.Max(1, Math.Min(Environment.ProcessorCount >= 6 ? Environment.ProcessorCount - 3 : Environment.ProcessorCount - 1, 2));
        var parallelOpts = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = maxDop,
        };
        Parallel.For(0, candidateIndices.Count, parallelOpts, ci =>
        {
            int brushIdx = candidateIndices[ci];
            VmapMapCheckJob.BrushSnap b = brushes[brushIdx];
            int fc = b.FaceCount;
            int fStart = b.FaceStart;
            var planes = new VmapPlane[fc];
            ulong drawMask = 0UL;
            bool[]? drawOverflow = fc > 64 ? new bool[fc - 64] : null;
            for (int f = 0; f < fc; f++)
            {
                VmapMapCheckJob.FaceSnap fs = faces[fStart + f];
                planes[f] = fs.Plane;
                bool draws = !VmapBrush.IsToolMaterial(fs.Material)
                    && (fs.SurfaceFlags & VmapGeometryBuilder.SurfaceNoDraw) == 0;
                if (draws)
                {
                    if (f < 64) drawMask |= 1UL << f;
                    else drawOverflow![f - 64] = true;
                }
            }

            Vector3[][] windings;
            Vector3 lo, hi;
            if (b.CachedWindings is { } cw && cw.PlaneHash == b.PlaneHash)
            {
                if (!cw.HasBounds)
                    return;
                windings = cw.Windings;
                lo = cw.Mins;
                hi = cw.Maxs;
            }
            else
            {
                windings = VmapWinding.BuildWindingsFromPlanes(planes);
                bool hasBounds = TryComputeBoundsFromWindings(windings, out lo, out hi);
                var wEntry = new VmapBrush.WindingsCacheEntry(b.PlaneHash, windings, hasBounds, lo, hi);
                var bEntry = new VmapBrush.BoundsCacheEntry(b.PlaneHash, hasBounds, lo, hi);
                var bag = Volatile.Read(ref cacheUpdates)
                    ?? Interlocked.CompareExchange(ref cacheUpdates, new(), null)
                    ?? Volatile.Read(ref cacheUpdates)!;
                bag.Add((brushIdx, wEntry, bEntry));
                if (!hasBounds)
                    return;
            }

            bool isOpaque = !b.IsToolBrush && (b.ContentFlags & ContentsTranslucent) == 0;
            built[ci] = (true, new SolidBrushInfo(b.Id, b.IsDetail, b.IsToolBrush, isOpaque, fStart, fc, planes, windings, lo, hi), drawMask, drawOverflow);
        });

        newCaches = cacheUpdates is { IsEmpty: false } ? cacheUpdates.ToArray() : null;

        return RunAllChecks(doc: null, entities, faces, built, brushEntityCenters, defs, cap, cancellationToken);
    }

    private static IReadOnlyList<MapCheckIssue> RunAllChecks(
        VmapDocument? doc,
        IReadOnlyList<VmapEntity> entities,
        VmapMapCheckJob.ChunkedSnap<VmapMapCheckJob.FaceSnap> faces,
        (bool Ok, SolidBrushInfo Info, ulong DrawMask, bool[]? DrawOverflow)[] built,
        Dictionary<int, Vector3>? brushEntityCenters,
        EntityDefs? defs,
        int cap,
        CancellationToken cancellationToken)
    {
        var solids = new List<SolidBrushInfo>(built.Length);
        var opaqueOccluders = new List<(int BrushId, VmapPlane[] Planes, ulong DrawableMask, bool[]? DrawableOverflow, Vector3 Min, Vector3 Max)>(built.Length);
        Vector3 worldMin = new(float.MaxValue);
        Vector3 worldMax = new(float.MinValue);
        bool hasWorldBounds = false;

        for (int i = 0; i < built.Length; i++)
        {
            if (!built[i].Ok)
                continue;
            SolidBrushInfo info = built[i].Info;
            solids.Add(info);
            if (info.IsOpaque)
                opaqueOccluders.Add((info.BrushId, info.Planes, built[i].DrawMask, built[i].DrawOverflow, info.Mins, info.Maxs));
            worldMin = Vector3.Min(worldMin, info.Mins);
            worldMax = Vector3.Max(worldMax, info.Maxs);
            hasWorldBounds = true;
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Build spatial grid over solid brushes for fast ray, point, and overlap queries.
        var solidGrid = new SpatialGrid3D(solids, cancellationToken);

        // Reuse the already-computed opaque brush bounds, planes, and drawable masks instead of re-winding.
        var culler = new VmapFaceCulling(opaqueOccluders);

        var issues = new List<MapCheckIssue>();

        // 1. No player spawns
        var spawns = CollectSpawns(entities);
        CheckMissingSpawns(spawns, hasWorldBounds, worldMin, worldMax, issues);
        cancellationToken.ThrowIfCancellationRequested();

        // 2. Open void leaks
        CheckVoidLeaks(entities, spawns, solids, solidGrid, hasWorldBounds, worldMin, worldMax, cap, issues);
        cancellationToken.ThrowIfCancellationRequested();

        // 3. Steps over 31 units
        CheckTallSteps(faces, solids, solidGrid, culler, cap, issues, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        // 4. Doorways / gaps narrower than a player
        CheckNarrowDoorways(faces, solids, solidGrid, culler, cap, issues, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        // 5. Floating or buried items / spawns
        CheckFloatingOrBuriedEntities(entities, defs, solids, solidGrid, hasWorldBounds, worldMin, worldMax, cap, issues);
        cancellationToken.ThrowIfCancellationRequested();

        // 6. Lights inside solids
        CheckLightsInSolids(entities, solids, solidGrid, cap, issues);
        cancellationToken.ThrowIfCancellationRequested();

        // 7. Jump pads that miss
        CheckJumpPads(doc, entities, brushEntityCenters, solids, solidGrid, hasWorldBounds, worldMin, worldMax, cap, issues);
        cancellationToken.ThrowIfCancellationRequested();

        // 8. Buried / unseen textured faces
        CheckBuriedTexturedFaces(faces, solids, culler, cap, issues, cancellationToken);

        issues.Sort(static (a, b) =>
        {
            int cmp = a.Severity.CompareTo(b.Severity);
            if (cmp != 0) return cmp;
            cmp = a.Category.CompareTo(b.Category);
            if (cmp != 0) return cmp;
            return string.CompareOrdinal(a.Id, b.Id);
        });

        return issues;
    }

    /// <summary>Count errors, warnings, and informational notices in <paramref name="issues"/>.</summary>
    public static void CountBySeverity(
        IReadOnlyList<MapCheckIssue> issues,
        out int errors,
        out int warnings,
        out int infos)
    {
        errors = 0;
        warnings = 0;
        infos = 0;
        if (issues is null)
            return;

        for (int i = 0; i < issues.Count; i++)
        {
            switch (issues[i].Severity)
            {
                case MapCheckSeverity.Error: errors++; break;
                case MapCheckSeverity.Warning: warnings++; break;
                default: infos++; break;
            }
        }
    }

    /// <summary>Plain-English label for a <see cref="MapCheckCategory"/>.</summary>
    public static string CategoryLabel(MapCheckCategory category) => category switch
    {
        MapCheckCategory.MissingSpawns => "Spawns",
        MapCheckCategory.VoidLeak => "Void leak",
        MapCheckCategory.TallStep => "Tall step",
        MapCheckCategory.NarrowDoorway => "Narrow gap",
        MapCheckCategory.FloatingOrBuriedEntity => "Placement",
        MapCheckCategory.LightInSolid => "Light",
        MapCheckCategory.JumpPadMiss => "Jump pad",
        MapCheckCategory.BuriedTexturedFace => "Hidden face",
        _ => category.ToString(),
    };

    // =========================================================================
    //  Check 1 — No player spawns
    // =========================================================================

    private static List<VmapEntity> CollectSpawns(IReadOnlyList<VmapEntity> entities)
    {
        var list = new List<VmapEntity>();
        for (int i = 0; i < entities.Count; i++)
        {
            VmapEntity e = entities[i];
            if (!e.IsBrushEntity && IsPlayerSpawn(e.ClassName))
                list.Add(e);
        }
        return list;
    }

    private static void CheckMissingSpawns(
        List<VmapEntity> spawns,
        bool hasWorldBounds,
        Vector3 worldMin,
        Vector3 worldMax,
        List<MapCheckIssue> issues)
    {
        if (spawns.Count > 0)
            return;

        Vector3 center = hasWorldBounds ? (worldMin + worldMax) * 0.5f : Vector3.Zero;
        issues.Add(new MapCheckIssue(
            Id: "spawn.none",
            Severity: MapCheckSeverity.Error,
            Category: MapCheckCategory.MissingSpawns,
            Title: "No player spawn points",
            Detail: "Add at least one info_player_deathmatch, info_player_start, or team spawn entity.",
            WorldPos: center,
            FocusTargetPos: center + new Vector3(-220f, -180f, 140f)));
    }

    // =========================================================================
    //  Check 2 — Open void leaks
    // =========================================================================

    private static void CheckVoidLeaks(
        IReadOnlyList<VmapEntity> entities,
        List<VmapEntity> spawns,
        List<SolidBrushInfo> solids,
        SpatialGrid3D solidGrid,
        bool hasWorldBounds,
        Vector3 worldMin,
        Vector3 worldMax,
        int cap,
        List<MapCheckIssue> issues)
    {
        int emitted = 0;
        var leakedEntities = new HashSet<int>();

        // Part A: Any point entity sitting outside the world's solid brush bounding envelope.
        for (int i = 0; i < entities.Count && emitted < cap; i++)
        {
            VmapEntity e = entities[i];
            if (e.IsBrushEntity || IsWorldspawn(e.ClassName))
                continue;

            Vector3 origin = e.Origin();
            bool outside = !hasWorldBounds
                || origin.X < worldMin.X - 1f || origin.X > worldMax.X + 1f
                || origin.Y < worldMin.Y - 1f || origin.Y > worldMax.Y + 1f
                || origin.Z < worldMin.Z - 1f || origin.Z > worldMax.Z + 1f;

            if (!outside)
                continue;

            leakedEntities.Add(e.Id);
            emitted++;
            issues.Add(new MapCheckIssue(
                Id: string.Create(CultureInfo.InvariantCulture, $"leak.oob.{e.Id}"),
                Severity: MapCheckSeverity.Error,
                Category: MapCheckCategory.VoidLeak,
                Title: $"Entity outside world bounds ({e.ClassName})",
                Detail: string.Create(
                    CultureInfo.InvariantCulture,
                    $"Entity #{e.Id} ({e.ClassName}) at ({origin.X:0}, {origin.Y:0}, {origin.Z:0}) lies outside the world's solid geometry envelope."),
                WorldPos: origin,
                FocusTargetPos: origin + DefaultFocusOffset,
                RelatedEntityId: e.Id));
        }

        if (!hasWorldBounds || emitted >= cap)
            return;

        // Part B: Unsealed floor or open void sides directly reachable from player spawns.
        float maxRayDist = (worldMax - worldMin).Length() + 64f;
        ReadOnlySpan<(Vector3 Dir, string Label)> cardinalDirs = new[]
        {
            (new Vector3(1f, 0f, 0f), "+X"),
            (new Vector3(-1f, 0f, 0f), "-X"),
            (new Vector3(0f, 1f, 0f), "+Y"),
            (new Vector3(0f, -1f, 0f), "-Y"),
        };

        for (int i = 0; i < spawns.Count && emitted < cap; i++)
        {
            VmapEntity spawn = spawns[i];
            if (leakedEntities.Contains(spawn.Id))
                continue;

            Vector3 origin = spawn.Origin();
            Vector3 probeStart = origin + new Vector3(0f, 0f, 8f);

            // Check for floor beneath the spawn.
            if (!TryRayHitSolids(solids, solidGrid, probeStart, new Vector3(0f, 0f, -1f), maxRayDist, ignoreBrushId: 0, out _, out _))
            {
                emitted++;
                issues.Add(new MapCheckIssue(
                    Id: string.Create(CultureInfo.InvariantCulture, $"leak.floor.{spawn.Id}"),
                    Severity: MapCheckSeverity.Error,
                    Category: MapCheckCategory.VoidLeak,
                    Title: $"Open void beneath {spawn.ClassName}",
                    Detail: string.Create(
                        CultureInfo.InvariantCulture,
                        $"Spawn #{spawn.Id} at ({origin.X:0}, {origin.Y:0}, {origin.Z:0}) has no solid floor below it."),
                    WorldPos: origin,
                    FocusTargetPos: origin + DefaultFocusOffset,
                    RelatedEntityId: spawn.Id));
                continue;
            }

            // Check horizontal containment from eye height so missing perimeter walls are caught immediately.
            Vector3 eyeProbe = origin + new Vector3(0f, 0f, 16f);
            for (int d = 0; d < cardinalDirs.Length && emitted < cap; d++)
            {
                (Vector3 dir, string dirLabel) = cardinalDirs[d];
                if (!TryRayHitSolids(solids, solidGrid, eyeProbe, dir, maxRayDist, ignoreBrushId: 0, out _, out _))
                {
                    emitted++;
                    issues.Add(new MapCheckIssue(
                        Id: string.Create(CultureInfo.InvariantCulture, $"leak.side.{spawn.Id}.{d}"),
                        Severity: MapCheckSeverity.Error,
                        Category: MapCheckCategory.VoidLeak,
                        Title: $"Open void leak ({dirLabel}) from {spawn.ClassName}",
                        Detail: string.Create(
                            CultureInfo.InvariantCulture,
                            $"Ray from spawn #{spawn.Id} heading {dirLabel} escapes directly into the void with no sealing wall."),
                        WorldPos: origin,
                        FocusTargetPos: origin - dir * 140f + new Vector3(0f, 0f, 72f),
                        RelatedEntityId: spawn.Id));
                    break;
                }
            }
        }
    }

    // =========================================================================
    //  Check 3 — Steps over 31 units
    // =========================================================================

    private static void CheckTallSteps(
        VmapMapCheckJob.ChunkedSnap<VmapMapCheckJob.FaceSnap> faces,
        List<SolidBrushInfo> solids,
        SpatialGrid3D solidGrid,
        VmapFaceCulling culler,
        int cap,
        List<MapCheckIssue> issues,
        CancellationToken cancellationToken)
    {
        var flatFloors = new List<FloorSurface>();
        var ramps = new List<FloorSurface>();

        for (int si = 0; si < solids.Count; si++)
        {
            if ((si & 1023) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            SolidBrushInfo s = solids[si];
            if (s.IsToolBrush)
                continue;

            for (int fi = 0; fi < s.FaceCount; fi++)
            {
                VmapMapCheckJob.FaceSnap face = faces[s.FaceStart + fi];
                if (face.Plane.Normal.Z < 0.7f)
                    continue;
                if ((face.SurfaceFlags & (VmapGeometryBuilder.SurfaceNoDraw | VmapGeometryBuilder.SurfaceSky)) != 0)
                    continue;
                if (VmapBrush.IsToolMaterial(face.Material))
                    continue;

                Vector3[] w = s.Windings[fi];
                if (w.Length < 3)
                    continue;

                Vector3 fMin = w[0], fMax = w[0];
                for (int k = 1; k < w.Length; k++)
                {
                    fMin = Vector3.Min(fMin, w[k]);
                    fMax = Vector3.Max(fMax, w[k]);
                }

                float spanX = fMax.X - fMin.X;
                float spanY = fMax.Y - fMin.Y;
                if (spanX < 16f || spanY < 16f)
                    continue;

                if (culler.IsFullyBuried(s.BrushId, face.Plane, w))
                    continue;

                bool isFlat = face.Plane.Normal.Z >= 0.98f;
                var surf = new FloorSurface(
                    BrushId: s.BrushId,
                    FaceIndex: fi,
                    MinX: fMin.X,
                    MaxX: fMax.X,
                    MinY: fMin.Y,
                    MaxY: fMax.Y,
                    MinZ: fMin.Z,
                    MaxZ: fMax.Z,
                    IsRamp: !isFlat);

                if (isFlat)
                    flatFloors.Add(surf);
                else
                    ramps.Add(surf);
            }
        }

        if (flatFloors.Count < 2)
            return;

        // 2D XY spatial hash over flat floors for fast adjacency lookup.
        var floorGrid = new Dictionary<(int X, int Y), List<int>>();
        for (int i = 0; i < flatFloors.Count; i++)
        {
            FloorSurface f = flatFloors[i];
            int x0 = CellCoord(f.MinX - 10f), x1 = CellCoord(f.MaxX + 10f);
            int y0 = CellCoord(f.MinY - 10f), y1 = CellCoord(f.MaxY + 10f);
            for (int x = x0; x <= x1; x++)
            for (int y = y0; y <= y1; y++)
            {
                if (!floorGrid.TryGetValue((x, y), out List<int>? list))
                {
                    list = new List<int>();
                    floorGrid[(x, y)] = list;
                }
                list.Add(i);
            }
        }

        var reportedPairs = new HashSet<(int, int)>();
        // O(N) per-outer-loop epoch stamp instead of an O(N^2) HashSet<(int, int)> that allocated 3.5GB on large maps.
        var seenEpoch = new int[flatFloors.Count];
        int emitted = 0;

        for (int i = 0; i < flatFloors.Count && emitted < cap; i++)
        {
            if ((i & 255) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            int epoch = i + 1;
            FloorSurface a = flatFloors[i];
            int x0 = CellCoord(a.MinX - 10f), x1 = CellCoord(a.MaxX + 10f);
            int y0 = CellCoord(a.MinY - 10f), y1 = CellCoord(a.MaxY + 10f);

            for (int x = x0; x <= x1 && emitted < cap; x++)
            for (int y = y0; y <= y1 && emitted < cap; y++)
            {
                if (!floorGrid.TryGetValue((x, y), out List<int>? bucket))
                    continue;

                for (int bi = 0; bi < bucket.Count && emitted < cap; bi++)
                {
                    int j = bucket[bi];
                    if (j <= i)
                        continue;
                    if (seenEpoch[j] == epoch)
                        continue;
                    seenEpoch[j] = epoch;

                    FloorSurface b = flatFloors[j];
                    if (a.BrushId == b.BrushId)
                        continue;

                    FloorSurface low = a.MaxZ <= b.MaxZ ? a : b;
                    FloorSurface high = a.MaxZ <= b.MaxZ ? b : a;
                    float dz = high.MaxZ - low.MaxZ;
                    if (dz < TallStepMinDelta || dz > TallStepMaxDelta)
                        continue;

                    // Require the higher platform to have a realistic walkable footprint (avoid thin trims/railings).
                    if ((high.MaxX - high.MinX) < 24f || (high.MaxY - high.MinY) < 24f)
                        continue;

                    if (!TryFindSharedSeam(low, high, out Vector3 seamCenter, out Vector3 approachDir))
                        continue;

                    // Ensure open player headroom on both sides of the seam so recessed beams/wall bases don't false-trigger.
                    Vector3 lowAir = new(seamCenter.X + approachDir.X * 12f, seamCenter.Y + approachDir.Y * 12f, low.MaxZ + 28f);
                    Vector3 highAir = new(seamCenter.X - approachDir.X * 12f, seamCenter.Y - approachDir.Y * 12f, high.MaxZ + 28f);
                    if (IsPointInsideAnySolid(solids, solidGrid, lowAir, ignoreBrushId: 0)
                        || IsPointInsideAnySolid(solids, solidGrid, highAir, ignoreBrushId: 0))
                    {
                        continue;
                    }

                    // Check whether an intervening flat step or ramp bridges low -> high near this seam.
                    if (HasBridgingStepOrRamp(low, high, seamCenter, flatFloors, ramps))
                        continue;

                    (int, int) pairKey = low.BrushId < high.BrushId
                        ? (low.BrushId, high.BrushId)
                        : (high.BrushId, low.BrushId);
                    if (!reportedPairs.Add(pairKey))
                        continue;

                    emitted++;
                    Vector3 worldPos = new(seamCenter.X, seamCenter.Y, (low.MaxZ + high.MaxZ) * 0.5f);
                    Vector3 focusPos = worldPos + approachDir * 144f + new Vector3(0f, 0f, 72f);

                    issues.Add(new MapCheckIssue(
                        Id: string.Create(CultureInfo.InvariantCulture, $"step.{pairKey.Item1}.{pairKey.Item2}"),
                        Severity: MapCheckSeverity.Warning,
                        Category: MapCheckCategory.TallStep,
                        Title: string.Create(CultureInfo.InvariantCulture, $"Tall step ({dz:0.#}u > 31u)"),
                        Detail: string.Create(
                            CultureInfo.InvariantCulture,
                            $"Adjacent floors on brush #{low.BrushId} (Z={low.MaxZ:0.#}) and brush #{high.BrushId} (Z={high.MaxZ:0.#}) rise {dz:0.#}u without an intervening step or ramp."),
                        WorldPos: worldPos,
                        FocusTargetPos: focusPos,
                        RelatedBrushId: high.BrushId,
                        RelatedFaceIndex: high.FaceIndex));
                }
            }
        }
    }

    private static bool TryFindSharedSeam(
        FloorSurface low,
        FloorSurface high,
        out Vector3 seamCenter,
        out Vector3 towardLowDir)
    {
        seamCenter = Vector3.Zero;
        towardLowDir = new Vector3(-1f, 0f, 0f);

        float overlapX = MathF.Min(low.MaxX, high.MaxX) - MathF.Max(low.MinX, high.MinX);
        float overlapY = MathF.Min(low.MaxY, high.MaxY) - MathF.Max(low.MinY, high.MinY);
        float sepX = MathF.Max(0f, MathF.Max(low.MinX - high.MaxX, high.MinX - low.MaxX));
        float sepY = MathF.Max(0f, MathF.Max(low.MinY - high.MaxY, high.MinY - low.MaxY));

        // Case 1: Adjacent across an X edge (or slightly overlapping vertically stacked ledge along X).
        if (sepX <= 8f && overlapY >= 16f && (sepX > 0f || overlapX <= 12f))
        {
            float midY = (MathF.Max(low.MinY, high.MinY) + MathF.Min(low.MaxY, high.MaxY)) * 0.5f;
            float lowCx = (low.MinX + low.MaxX) * 0.5f;
            float highCx = (high.MinX + high.MaxX) * 0.5f;
            float seamX = lowCx <= highCx ? high.MinX : high.MaxX;
            towardLowDir = lowCx <= highCx ? new Vector3(-1f, 0f, 0f) : new Vector3(1f, 0f, 0f);
            seamCenter = new Vector3(seamX, midY, low.MaxZ);
            return true;
        }

        // Case 2: Adjacent across a Y edge.
        if (sepY <= 8f && overlapX >= 16f && (sepY > 0f || overlapY <= 12f))
        {
            float midX = (MathF.Max(low.MinX, high.MinX) + MathF.Min(low.MaxX, high.MaxX)) * 0.5f;
            float lowCy = (low.MinY + low.MaxY) * 0.5f;
            float highCy = (high.MinY + high.MaxY) * 0.5f;
            float seamY = lowCy <= highCy ? high.MinY : high.MaxY;
            towardLowDir = lowCy <= highCy ? new Vector3(0f, -1f, 0f) : new Vector3(0f, 1f, 0f);
            seamCenter = new Vector3(midX, seamY, low.MaxZ);
            return true;
        }

        // Case 3: Upper brush sits directly on top of a larger lower floor brush (nested footprint).
        if (overlapX >= 24f && overlapY >= 24f)
        {
            // Find an exposed outer edge of `high` that lies inside `low`'s XY interior.
            if (high.MinX > low.MinX + 12f)
            {
                seamCenter = new Vector3(high.MinX, (high.MinY + high.MaxY) * 0.5f, low.MaxZ);
                towardLowDir = new Vector3(-1f, 0f, 0f);
                return true;
            }
            if (high.MaxX < low.MaxX - 12f)
            {
                seamCenter = new Vector3(high.MaxX, (high.MinY + high.MaxY) * 0.5f, low.MaxZ);
                towardLowDir = new Vector3(1f, 0f, 0f);
                return true;
            }
            if (high.MinY > low.MinY + 12f)
            {
                seamCenter = new Vector3((high.MinX + high.MaxX) * 0.5f, high.MinY, low.MaxZ);
                towardLowDir = new Vector3(0f, -1f, 0f);
                return true;
            }
            if (high.MaxY < low.MaxY - 12f)
            {
                seamCenter = new Vector3((high.MinX + high.MaxX) * 0.5f, high.MaxY, low.MaxZ);
                towardLowDir = new Vector3(0f, 1f, 0f);
                return true;
            }
        }

        return false;
    }

    private static bool HasBridgingStepOrRamp(
        FloorSurface low,
        FloorSurface high,
        Vector3 seamCenter,
        List<FloorSurface> flatFloors,
        List<FloorSurface> ramps)
    {
        const float SearchRadius = 96f;

        // Check sloped ramps connecting low.MaxZ to high.MaxZ near the seam.
        for (int i = 0; i < ramps.Count; i++)
        {
            FloorSurface r = ramps[i];
            if (r.MinZ > low.MaxZ + TallStepMinDelta || r.MaxZ < high.MaxZ - TallStepMinDelta)
                continue;
            if (HorizontalDistToRect(seamCenter.X, seamCenter.Y, r.MinX, r.MaxX, r.MinY, r.MaxY) <= SearchRadius)
                return true;
        }

        // Check intermediate flat steps whose top lies between low and high within walkable step height on both ends.
        for (int i = 0; i < flatFloors.Count; i++)
        {
            FloorSurface m = flatFloors[i];
            if (m.BrushId == low.BrushId || m.BrushId == high.BrushId)
                continue;
            if (m.MaxZ <= low.MaxZ + 0.5f || m.MaxZ >= high.MaxZ - 0.5f)
                continue;
            if (m.MaxZ - low.MaxZ > TallStepMinDelta || high.MaxZ - m.MaxZ > TallStepMinDelta)
                continue;

            if (HorizontalDistToRect(seamCenter.X, seamCenter.Y, m.MinX, m.MaxX, m.MinY, m.MaxY) <= SearchRadius)
                return true;
        }

        return false;
    }

    // =========================================================================
    //  Check 4 — Doorways / gaps narrower than a player
    // =========================================================================

    private static void CheckNarrowDoorways(
        VmapMapCheckJob.ChunkedSnap<VmapMapCheckJob.FaceSnap> faces,
        List<SolidBrushInfo> solids,
        SpatialGrid3D solidGrid,
        VmapFaceCulling culler,
        int cap,
        List<MapCheckIssue> issues,
        CancellationToken cancellationToken)
    {
        var walls = new List<WallFace>();

        for (int si = 0; si < solids.Count; si++)
        {
            if ((si & 1023) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            SolidBrushInfo s = solids[si];
            if (s.IsToolBrush)
                continue;

            for (int fi = 0; fi < s.FaceCount; fi++)
            {
                VmapMapCheckJob.FaceSnap face = faces[s.FaceStart + fi];
                Vector3 n = face.Plane.Normal;
                if (MathF.Abs(n.Z) >= 0.15f)
                    continue;
                if ((face.SurfaceFlags & (VmapGeometryBuilder.SurfaceNoDraw | VmapGeometryBuilder.SurfaceSky)) != 0)
                    continue;
                if (VmapBrush.IsToolMaterial(face.Material))
                    continue;

                Vector3[] w = s.Windings[fi];
                if (w.Length < 3)
                    continue;

                Vector3 horizN = new(n.X, n.Y, 0f);
                float hLen = horizN.Length();
                if (hLen < 1e-4f)
                    continue;
                horizN /= hLen;
                Vector3 tangent = new(-horizN.Y, horizN.X, 0f);

                float minZ = float.MaxValue, maxZ = float.MinValue;
                float minT = float.MaxValue, maxT = float.MinValue;
                Vector3 fMin = w[0], fMax = w[0];
                Vector3 sum = Vector3.Zero;

                for (int k = 0; k < w.Length; k++)
                {
                    Vector3 p = w[k];
                    fMin = Vector3.Min(fMin, p);
                    fMax = Vector3.Max(fMax, p);
                    if (p.Z < minZ) minZ = p.Z;
                    if (p.Z > maxZ) maxZ = p.Z;
                    float t = Vector3.Dot(p, tangent);
                    if (t < minT) minT = t;
                    if (t > maxT) maxT = t;
                    sum += p;
                }

                if (maxZ - minZ < 32f || maxT - minT < 8f)
                    continue;

                if (culler.IsFullyBuried(s.BrushId, face.Plane, w))
                    continue;

                walls.Add(new WallFace(
                    BrushId: s.BrushId,
                    FaceIndex: fi,
                    Normal: horizN,
                    Tangent: tangent,
                    PlaneDist: Vector3.Dot(sum / w.Length, horizN),
                    MinZ: minZ,
                    MaxZ: maxZ,
                    MinT: minT,
                    MaxT: maxT,
                    Mins: fMin,
                    Maxs: fMax,
                    Center: sum / w.Length));
            }
        }

        if (walls.Count < 2)
            return;

        // 2D XY spatial hash over vertical walls padded by NarrowGapMaxWidth.
        var wallGrid = new Dictionary<(int X, int Y), List<int>>();
        for (int i = 0; i < walls.Count; i++)
        {
            WallFace wf = walls[i];
            int x0 = CellCoord(wf.Mins.X - NarrowGapMaxWidth), x1 = CellCoord(wf.Maxs.X + NarrowGapMaxWidth);
            int y0 = CellCoord(wf.Mins.Y - NarrowGapMaxWidth), y1 = CellCoord(wf.Maxs.Y + NarrowGapMaxWidth);
            for (int x = x0; x <= x1; x++)
            for (int y = y0; y <= y1; y++)
            {
                if (!wallGrid.TryGetValue((x, y), out List<int>? list))
                {
                    list = new List<int>();
                    wallGrid[(x, y)] = list;
                }
                list.Add(i);
            }
        }

        var reportedPairs = new HashSet<(int, int)>();
        // O(N) per-outer-loop epoch stamp instead of an O(N^2) HashSet<(int, int)> that exploded to 3.5GB on catharsis.
        var seenEpoch = new int[walls.Count];
        int emitted = 0;

        for (int i = 0; i < walls.Count && emitted < cap; i++)
        {
            if ((i & 255) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            int epoch = i + 1;
            WallFace a = walls[i];
            int x0 = CellCoord(a.Mins.X - NarrowGapMaxWidth), x1 = CellCoord(a.Maxs.X + NarrowGapMaxWidth);
            int y0 = CellCoord(a.Mins.Y - NarrowGapMaxWidth), y1 = CellCoord(a.Maxs.Y + NarrowGapMaxWidth);

            for (int x = x0; x <= x1 && emitted < cap; x++)
            for (int y = y0; y <= y1 && emitted < cap; y++)
            {
                if (!wallGrid.TryGetValue((x, y), out List<int>? bucket))
                    continue;

                for (int bi = 0; bi < bucket.Count && emitted < cap; bi++)
                {
                    int j = bucket[bi];
                    if (j <= i)
                        continue;
                    if (seenEpoch[j] == epoch)
                        continue;
                    seenEpoch[j] = epoch;

                    WallFace b = walls[j];
                    if (a.BrushId == b.BrushId)
                        continue;

                    // Must be parallel and opposing (facing each other).
                    if (Vector3.Dot(a.Normal, b.Normal) > -0.98f)
                        continue;

                    float gap = Vector3.Dot(b.Center - a.Center, a.Normal);
                    if (gap <= NarrowGapMinWidth || gap >= NarrowGapMaxWidth)
                        continue;

                    float zLo = MathF.Max(a.MinZ, b.MinZ);
                    float zHi = MathF.Min(a.MaxZ, b.MaxZ);
                    if (zHi - zLo < 32f)
                        continue;

                    // Since b.Normal ≈ -a.Normal, b.Tangent ≈ -a.Tangent, so b's span along a.Tangent is [-b.MaxT, -b.MinT].
                    float bMinT = -b.MaxT;
                    float bMaxT = -b.MinT;
                    float tLo = MathF.Max(a.MinT, bMinT);
                    float tHi = MathF.Min(a.MaxT, bMaxT);
                    if (tHi - tLo < 8f)
                        continue;

                    float midT = (tLo + tHi) * 0.5f;
                    float midN = a.PlaneDist + gap * 0.5f;
                    float sampleZ = zLo + MathF.Min(36f, (zHi - zLo) * 0.5f);
                    Vector3 mid = a.Normal * midN + a.Tangent * midT + new Vector3(0f, 0f, sampleZ);

                    // If a third solid fills the gap, it is not an open doorway.
                    if (IsPointInsideAnySolid(solids, solidGrid, mid, ignoreBrushId: 0))
                        continue;

                    // Confirm there is a walkable floor beneath the passage gap.
                    float rayStartZ = MathF.Min(zHi - 4f, zLo + 48f);
                    Vector3 floorProbe = new(mid.X, mid.Y, rayStartZ);
                    if (!TryRayHitSolids(solids, solidGrid, floorProbe, new Vector3(0f, 0f, -1f), (rayStartZ - zLo) + 48f, ignoreBrushId: 0, out float hitDist, out _))
                        continue;
                    float floorZ = rayStartZ - hitDist;
                    if (zHi - floorZ < 32f)
                        continue;

                    (int, int) pairKey = a.BrushId < b.BrushId
                        ? (a.BrushId, b.BrushId)
                        : (b.BrushId, a.BrushId);
                    if (!reportedPairs.Add(pairKey))
                        continue;

                    emitted++;
                    Vector3 worldPos = new(mid.X, mid.Y, floorZ + 32f);
                    Vector3 focusPos = worldPos + a.Tangent * 144f + new Vector3(0f, 0f, 48f);

                    issues.Add(new MapCheckIssue(
                        Id: string.Create(CultureInfo.InvariantCulture, $"doorway.{pairKey.Item1}.{pairKey.Item2}"),
                        Severity: MapCheckSeverity.Warning,
                        Category: MapCheckCategory.NarrowDoorway,
                        Title: string.Create(CultureInfo.InvariantCulture, $"Narrow doorway/gap ({gap:0.#}u < 32u)"),
                        Detail: string.Create(
                            CultureInfo.InvariantCulture,
                            $"Gap between brush #{a.BrushId} and brush #{b.BrushId} is {gap:0.#}u wide; standing player hull needs 32u."),
                        WorldPos: worldPos,
                        FocusTargetPos: focusPos,
                        RelatedBrushId: a.BrushId,
                        RelatedFaceIndex: a.FaceIndex));
                }
            }
        }
    }

    // =========================================================================
    //  Check 5 — Floating or buried items / spawns
    // =========================================================================

    private static void CheckFloatingOrBuriedEntities(
        IReadOnlyList<VmapEntity> entities,
        EntityDefs? defs,
        List<SolidBrushInfo> solids,
        SpatialGrid3D solidGrid,
        bool hasWorldBounds,
        Vector3 worldMin,
        Vector3 worldMax,
        int cap,
        List<MapCheckIssue> issues)
    {
        if (solids.Count == 0)
            return;

        float maxDropDist = hasWorldBounds ? (worldMax.Z - worldMin.Z) + 256f : 4096f;
        int emitted = 0;

        for (int i = 0; i < entities.Count && emitted < cap; i++)
        {
            VmapEntity e = entities[i];
            if (e.IsBrushEntity)
                continue;

            bool isSpawn = IsPlayerSpawn(e.ClassName);
            bool isItem = !isSpawn && IsPickupEntity(e.ClassName);
            if (!isSpawn && !isItem)
                continue;

            Vector3 origin = e.Origin();
            GetEntityBounds(e.ClassName, isSpawn, defs, out Vector3 relMins, out Vector3 relMaxs);
            Vector3 eMins = origin + relMins;
            Vector3 eMaxs = origin + relMaxs;

            // Inset by 1u so entities resting flush on a floor or touching a wall do not false-trigger as buried.
            Vector3 insetMins = eMins + new Vector3(1f, 1f, 1f);
            Vector3 insetMaxs = eMaxs - new Vector3(1f, 1f, 1f);
            if (insetMins.X < insetMaxs.X && insetMins.Y < insetMaxs.Y && insetMins.Z < insetMaxs.Z
                && TryFindOverlappingSolid(solids, solidGrid, insetMins, insetMaxs, out SolidBrushInfo buriedIn))
            {
                emitted++;
                issues.Add(new MapCheckIssue(
                    Id: string.Create(CultureInfo.InvariantCulture, $"entity.buried.{e.Id}"),
                    Severity: isSpawn ? MapCheckSeverity.Error : MapCheckSeverity.Warning,
                    Category: MapCheckCategory.FloatingOrBuriedEntity,
                    Title: $"Buried {e.ClassName}",
                    Detail: string.Create(
                        CultureInfo.InvariantCulture,
                        $"Entity #{e.Id} ({e.ClassName}) at ({origin.X:0}, {origin.Y:0}, {origin.Z:0}) overlaps solid brush #{buriedIn.BrushId}."),
                    WorldPos: origin,
                    FocusTargetPos: origin + DefaultFocusOffset,
                    RelatedBrushId: buriedIn.BrushId,
                    RelatedEntityId: e.Id));
                continue;
            }

            // Floating check: cast straight down from the entity's bottom footprint to the nearest floor surface.
            Vector3 rayStart = new(origin.X, origin.Y, eMins.Z + 1f);
            if (TryRayHitSolids(solids, solidGrid, rayStart, new Vector3(0f, 0f, -1f), maxDropDist, ignoreBrushId: 0, out float hitDist, out _))
            {
                float heightAboveFloor = MathF.Max(0f, hitDist - 1f);
                if (heightAboveFloor > FloatingThreshold)
                {
                    emitted++;
                    issues.Add(new MapCheckIssue(
                        Id: string.Create(CultureInfo.InvariantCulture, $"entity.floating.{e.Id}"),
                        Severity: MapCheckSeverity.Warning,
                        Category: MapCheckCategory.FloatingOrBuriedEntity,
                        Title: string.Create(CultureInfo.InvariantCulture, $"Floating {e.ClassName} ({heightAboveFloor:0.#}u above floor)"),
                        Detail: string.Create(
                            CultureInfo.InvariantCulture,
                            $"Entity #{e.Id} ({e.ClassName}) sits {heightAboveFloor:0.#}u above the nearest floor surface (threshold {FloatingThreshold:0}u)."),
                        WorldPos: origin,
                        FocusTargetPos: origin + DefaultFocusOffset,
                        RelatedEntityId: e.Id));
                }
            }
            else if (isItem
                     && hasWorldBounds
                     && origin.X >= worldMin.X && origin.X <= worldMax.X
                     && origin.Y >= worldMin.Y && origin.Y <= worldMax.Y)
            {
                // Pickup hanging over open void inside world bounds.
                emitted++;
                issues.Add(new MapCheckIssue(
                    Id: string.Create(CultureInfo.InvariantCulture, $"entity.floating.{e.Id}"),
                    Severity: MapCheckSeverity.Warning,
                    Category: MapCheckCategory.FloatingOrBuriedEntity,
                    Title: $"Floating {e.ClassName} (no floor below)",
                    Detail: string.Create(
                        CultureInfo.InvariantCulture,
                        $"Entity #{e.Id} ({e.ClassName}) has no solid floor surface beneath it."),
                    WorldPos: origin,
                    FocusTargetPos: origin + DefaultFocusOffset,
                    RelatedEntityId: e.Id));
            }
        }
    }

    // =========================================================================
    //  Check 6 — Lights inside solids
    // =========================================================================

    private static void CheckLightsInSolids(
        IReadOnlyList<VmapEntity> entities,
        List<SolidBrushInfo> solids,
        SpatialGrid3D solidGrid,
        int cap,
        List<MapCheckIssue> issues)
    {
        if (solids.Count == 0)
            return;

        int emitted = 0;
        for (int i = 0; i < entities.Count && emitted < cap; i++)
        {
            VmapEntity e = entities[i];
            if (e.IsBrushEntity)
                continue;
            if (!string.Equals(EntityDefs.CategoryFor(e.ClassName), "light", StringComparison.Ordinal))
                continue;

            Vector3 origin = e.Origin();
            if (!TryFindContainingStructuralSolid(solids, solidGrid, origin, out SolidBrushInfo container))
                continue;

            emitted++;
            issues.Add(new MapCheckIssue(
                Id: string.Create(CultureInfo.InvariantCulture, $"light.solid.{e.Id}"),
                Severity: MapCheckSeverity.Warning,
                Category: MapCheckCategory.LightInSolid,
                Title: string.Create(CultureInfo.InvariantCulture, $"Light inside solid brush #{container.BrushId}"),
                Detail: string.Create(
                    CultureInfo.InvariantCulture,
                    $"Point light #{e.Id} ({e.ClassName}) at ({origin.X:0}, {origin.Y:0}, {origin.Z:0}) is buried inside structural brush #{container.BrushId}."),
                WorldPos: origin,
                FocusTargetPos: origin + new Vector3(-128f, -128f, 64f),
                RelatedBrushId: container.BrushId,
                RelatedEntityId: e.Id));
        }
    }

    // =========================================================================
    //  Check 7 — Jump pads that miss
    // =========================================================================

    private static void CheckJumpPads(
        VmapDocument? doc,
        IReadOnlyList<VmapEntity> entities,
        Dictionary<int, Vector3>? brushEntityCenters,
        List<SolidBrushInfo> solids,
        SpatialGrid3D solidGrid,
        bool hasWorldBounds,
        Vector3 worldMin,
        Vector3 worldMax,
        int cap,
        List<MapCheckIssue> issues)
    {
        // Build targetname lookup once.
        var byTargetName = new Dictionary<string, VmapEntity>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < entities.Count; i++)
        {
            VmapEntity e = entities[i];
            if (e.Fields.TryGetValue("targetname", out string? tn) && !string.IsNullOrWhiteSpace(tn))
                byTargetName.TryAdd(tn.Trim(), e);
        }

        int emitted = 0;
        for (int i = 0; i < entities.Count && emitted < cap; i++)
        {
            VmapEntity pad = entities[i];
            if (!IsJumpPad(pad.ClassName))
                continue;

            Vector3 padPos = ResolveEntityCenter(doc, brushEntityCenters, pad);
            if (!pad.Fields.TryGetValue("target", out string? rawTarget) || string.IsNullOrWhiteSpace(rawTarget))
            {
                emitted++;
                issues.Add(new MapCheckIssue(
                    Id: string.Create(CultureInfo.InvariantCulture, $"jumppad.notarget.{pad.Id}"),
                    Severity: MapCheckSeverity.Error,
                    Category: MapCheckCategory.JumpPadMiss,
                    Title: "Jump pad missing target",
                    Detail: string.Create(
                        CultureInfo.InvariantCulture,
                        $"Jump pad #{pad.Id} ({pad.ClassName}) has no 'target' key set."),
                    WorldPos: padPos,
                    FocusTargetPos: padPos + DefaultFocusOffset,
                    RelatedEntityId: pad.Id));
                continue;
            }

            string targetName = rawTarget.Trim();
            if (!byTargetName.TryGetValue(targetName, out VmapEntity? targetEnt))
            {
                emitted++;
                issues.Add(new MapCheckIssue(
                    Id: string.Create(CultureInfo.InvariantCulture, $"jumppad.missing.{pad.Id}"),
                    Severity: MapCheckSeverity.Error,
                    Category: MapCheckCategory.JumpPadMiss,
                    Title: $"Jump pad target '{targetName}' not found",
                    Detail: string.Create(
                        CultureInfo.InvariantCulture,
                        $"Jump pad #{pad.Id} aims at '{targetName}', but no entity in the map has that targetname."),
                    WorldPos: padPos,
                    FocusTargetPos: padPos + DefaultFocusOffset,
                    RelatedEntityId: pad.Id));
                continue;
            }

            Vector3 targetPos = ResolveEntityCenter(doc, brushEntityCenters, targetEnt);

            // Target inside solid brush?
            if (TryFindContainingSolid(solids, solidGrid, targetPos, ignoreBrushId: 0, out SolidBrushInfo targetSolid))
            {
                emitted++;
                issues.Add(new MapCheckIssue(
                    Id: string.Create(CultureInfo.InvariantCulture, $"jumppad.buried.{pad.Id}"),
                    Severity: MapCheckSeverity.Error,
                    Category: MapCheckCategory.JumpPadMiss,
                    Title: $"Jump pad target '{targetName}' inside solid",
                    Detail: string.Create(
                        CultureInfo.InvariantCulture,
                        $"Jump pad #{pad.Id} target '{targetName}' (#{targetEnt.Id}) sits inside solid brush #{targetSolid.BrushId}."),
                    WorldPos: targetPos,
                    FocusTargetPos: targetPos + DefaultFocusOffset,
                    RelatedBrushId: targetSolid.BrushId,
                    RelatedEntityId: pad.Id));
                continue;
            }

            // Target outside world bounds?
            if (hasWorldBounds
                && (targetPos.X < worldMin.X - 1f || targetPos.X > worldMax.X + 1f
                    || targetPos.Y < worldMin.Y - 1f || targetPos.Y > worldMax.Y + 1f
                    || targetPos.Z < worldMin.Z - 1f || targetPos.Z > worldMax.Z + 1f))
            {
                emitted++;
                issues.Add(new MapCheckIssue(
                    Id: string.Create(CultureInfo.InvariantCulture, $"jumppad.oob.{pad.Id}"),
                    Severity: MapCheckSeverity.Warning,
                    Category: MapCheckCategory.JumpPadMiss,
                    Title: $"Jump pad target '{targetName}' outside world",
                    Detail: string.Create(
                        CultureInfo.InvariantCulture,
                        $"Jump pad #{pad.Id} target '{targetName}' (#{targetEnt.Id}) lies outside world geometry."),
                    WorldPos: targetPos,
                    FocusTargetPos: targetPos + DefaultFocusOffset,
                    RelatedEntityId: pad.Id));
                continue;
            }

            // Sample the Q3/Xonotic ballistic arc from padPos to targetPos for solid obstructions.
            var padBrushes = pad.BrushIds.Count > 0 ? new HashSet<int>(pad.BrushIds) : null;
            if (TryFindBlockedJumpArc(padPos, targetPos, solids, solidGrid, padBrushes, out Vector3 blockPos, out SolidBrushInfo blocker))
            {
                emitted++;
                issues.Add(new MapCheckIssue(
                    Id: string.Create(CultureInfo.InvariantCulture, $"jumppad.blocked.{pad.Id}"),
                    Severity: MapCheckSeverity.Warning,
                    Category: MapCheckCategory.JumpPadMiss,
                    Title: string.Create(CultureInfo.InvariantCulture, $"Jump pad arc blocked by brush #{blocker.BrushId}"),
                    Detail: string.Create(
                        CultureInfo.InvariantCulture,
                        $"Trajectory from jump pad #{pad.Id} to '{targetName}' collides with solid brush #{blocker.BrushId}."),
                    WorldPos: blockPos,
                    FocusTargetPos: blockPos + DefaultFocusOffset,
                    RelatedBrushId: blocker.BrushId,
                    RelatedEntityId: pad.Id));
            }
        }
    }

    private static bool TryFindBlockedJumpArc(
        Vector3 start,
        Vector3 end,
        List<SolidBrushInfo> solids,
        SpatialGrid3D solidGrid,
        HashSet<int>? ignoreBrushIds,
        out Vector3 hitPos,
        out SolidBrushInfo blocker)
    {
        hitPos = Vector3.Zero;
        blocker = default;

        float dz = end.Z - start.Z;
        float apexZ = MathF.Max(start.Z, end.Z) + (dz > 0f ? 16f : 48f);
        float rise = MathF.Max(16f, apexZ - start.Z);
        float fall = MathF.Max(0f, apexZ - end.Z);

        float tUp = MathF.Sqrt(2f * rise / Gravity);
        float tDown = fall > 0f ? MathF.Sqrt(2f * fall / Gravity) : 0f;
        float tTotal = MathF.Max(0.1f, tUp + tDown);

        float vz = Gravity * tUp;
        float vx = (end.X - start.X) / tTotal;
        float vy = (end.Y - start.Y) / tTotal;

        const int Samples = 16;
        for (int s = 1; s < Samples; s++)
        {
            float frac = s / (float)Samples;
            float t = frac * tTotal;
            Vector3 p = new(
                start.X + vx * t,
                start.Y + vy * t,
                start.Z + vz * t - 0.5f * Gravity * t * t);

            if (TryFindContainingSolid(solids, solidGrid, p, ignoreBrushId: 0, out SolidBrushInfo hit, ignoreBrushIds))
            {
                hitPos = p;
                blocker = hit;
                return true;
            }
        }

        return false;
    }

    // =========================================================================
    //  Check 8 — Buried / unseen textured faces
    // =========================================================================

    private static void CheckBuriedTexturedFaces(
        VmapMapCheckJob.ChunkedSnap<VmapMapCheckJob.FaceSnap> faces,
        List<SolidBrushInfo> solids,
        VmapFaceCulling culler,
        int cap,
        List<MapCheckIssue> issues,
        CancellationToken cancellationToken)
    {
        int emitted = 0;

        for (int si = 0; si < solids.Count && emitted < cap; si++)
        {
            if ((si & 1023) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            SolidBrushInfo s = solids[si];
            if (s.IsToolBrush)
                continue;

            for (int fi = 0; fi < s.FaceCount && emitted < cap; fi++)
            {
                VmapMapCheckJob.FaceSnap face = faces[s.FaceStart + fi];
                if ((face.SurfaceFlags & (VmapGeometryBuilder.SurfaceNoDraw | VmapGeometryBuilder.SurfaceSky)) != 0)
                    continue;
                if (VmapBrush.IsToolMaterial(face.Material))
                    continue;

                Vector3[] w = s.Windings[fi];
                if (w.Length < 3)
                    continue;

                if (!culler.IsFullyBuried(s.BrushId, face.Plane, w))
                    continue;

                emitted++;
                Vector3 center = Vector3.Zero;
                for (int k = 0; k < w.Length; k++)
                    center += w[k];
                center /= w.Length;

                Vector3 focus = center + face.Plane.Normal * 128f + new Vector3(0f, 0f, 32f);
                string shortMat = EditorStatusFormatter.FormatShortMaterial(face.Material);

                issues.Add(new MapCheckIssue(
                    Id: string.Create(CultureInfo.InvariantCulture, $"buried.{s.BrushId}.{fi}"),
                    Severity: MapCheckSeverity.Info,
                    Category: MapCheckCategory.BuriedTexturedFace,
                    Title: string.Create(CultureInfo.InvariantCulture, $"Buried textured face on brush #{s.BrushId}"),
                    Detail: string.Create(
                        CultureInfo.InvariantCulture,
                        $"Face {fi} ('{shortMat}') on brush #{s.BrushId} is completely covered by adjacent solids; mark it common/caulk to save draw cost."),
                    WorldPos: center,
                    FocusTargetPos: focus,
                    RelatedBrushId: s.BrushId,
                    RelatedFaceIndex: fi));
            }
        }
    }

    // =========================================================================
    //  Geometry & Entity Helpers
    // =========================================================================

    private static bool IsSolidBrush(VmapBrush brush)
        => (brush.ContentFlags & ContentsSolid) != 0 && brush.Faces.Count >= 4;

    private static bool IsWorldspawn(string? className)
        => string.Equals(className, "worldspawn", StringComparison.OrdinalIgnoreCase);

    private static bool IsPlayerSpawn(string? className)
    {
        if (string.IsNullOrWhiteSpace(className))
            return false;
        if (className.Equals("info_player_deathmatch", StringComparison.OrdinalIgnoreCase)
            || className.Equals("info_player_start", StringComparison.OrdinalIgnoreCase)
            || className.Equals("info_player_attacker", StringComparison.OrdinalIgnoreCase)
            || className.Equals("info_player_defender", StringComparison.OrdinalIgnoreCase)
            || className.Equals("info_player_race", StringComparison.OrdinalIgnoreCase)
            || className.Equals("info_player_coop", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return className.StartsWith("info_player_team", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPickupEntity(string? className)
    {
        if (string.IsNullOrWhiteSpace(className))
            return false;
        return className.StartsWith("item_", StringComparison.OrdinalIgnoreCase)
            || className.StartsWith("weapon_", StringComparison.OrdinalIgnoreCase)
            || className.StartsWith("ammo_", StringComparison.OrdinalIgnoreCase)
            || className.StartsWith("holdable_", StringComparison.OrdinalIgnoreCase)
            || className.StartsWith("team_ctf_", StringComparison.OrdinalIgnoreCase)
            || className.StartsWith("ctf_", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsJumpPadClass(string? className) => IsJumpPad(className);

    private static bool IsJumpPad(string? className)
        => !string.IsNullOrWhiteSpace(className)
           && className.StartsWith("trigger_push", StringComparison.OrdinalIgnoreCase);

    private static HashSet<int> CollectNonSolidEntityBrushIds(IReadOnlyList<VmapEntity> entities)
    {
        var ids = new HashSet<int>();
        for (int i = 0; i < entities.Count; i++)
        {
            VmapEntity e = entities[i];
            if (!e.IsBrushEntity)
                continue;
            if (e.ClassName.StartsWith("trigger_", StringComparison.OrdinalIgnoreCase)
                || e.ClassName.StartsWith("func_illusionary", StringComparison.OrdinalIgnoreCase))
            {
                for (int b = 0; b < e.BrushIds.Count; b++)
                    ids.Add(e.BrushIds[b]);
            }
        }
        return ids;
    }

    private static void GetEntityBounds(
        string className,
        bool isSpawn,
        EntityDefs? defs,
        out Vector3 mins,
        out Vector3 maxs)
    {
        if (defs?.Get(className) is { HasBox: true } def)
        {
            mins = def.Mins;
            maxs = def.Maxs;
            return;
        }

        if (isSpawn)
        {
            mins = EditorScaleAidsModel.PlayerHullMins;
            maxs = EditorScaleAidsModel.PlayerHullMaxs;
        }
        else
        {
            mins = DefaultItemMins;
            maxs = DefaultItemMaxs;
        }
    }

    private static Vector3 ResolveEntityCenter(
        VmapDocument? doc,
        Dictionary<int, Vector3>? brushEntityCenters,
        VmapEntity ent)
    {
        if (ent.IsBrushEntity)
        {
            if (brushEntityCenters is not null && brushEntityCenters.TryGetValue(ent.Id, out Vector3 cached))
                return cached;
            if (doc is not null
                && VmapEdit.TryGetSelectionBounds(doc, ent.BrushIds, ent.PatchIds, null, null, out Vector3 lo, out Vector3 hi))
            {
                return (lo + hi) * 0.5f;
            }
        }
        return ent.Origin();
    }

    private static bool TryComputeBoundsFromWindings(Vector3[][] windings, out Vector3 mins, out Vector3 maxs)
    {
        mins = new Vector3(float.MaxValue);
        maxs = new Vector3(float.MinValue);
        int vertCount = 0;

        for (int f = 0; f < windings.Length; f++)
        {
            Vector3[] w = windings[f];
            for (int k = 0; k < w.Length; k++)
            {
                mins = Vector3.Min(mins, w[k]);
                maxs = Vector3.Max(maxs, w[k]);
                vertCount++;
            }
        }

        if (vertCount < 4)
        {
            mins = maxs = Vector3.Zero;
            return false;
        }
        return true;
    }

    private static bool PointStrictlyInsideBrush(VmapPlane[] planes, Vector3 p, float margin = InsideSolidMargin)
    {
        for (int i = 0; i < planes.Length; i++)
        {
            if (planes[i].Distance(p) >= -margin)
                return false;
        }
        return true;
    }

    private static bool IsPointInsideAnySolid(
        List<SolidBrushInfo> solids,
        SpatialGrid3D grid,
        Vector3 point,
        int ignoreBrushId)
        => TryFindContainingSolid(solids, grid, point, ignoreBrushId, out _);

    private static bool TryFindContainingSolid(
        List<SolidBrushInfo> solids,
        SpatialGrid3D grid,
        Vector3 point,
        int ignoreBrushId,
        out SolidBrushInfo found,
        HashSet<int>? ignoreSet = null)
    {
        found = default;
        if (!grid.TryGetCell(point, out List<int>? bucket))
            return false;

        for (int i = 0; i < bucket!.Count; i++)
        {
            SolidBrushInfo s = solids[bucket[i]];
            if (s.BrushId == ignoreBrushId)
                continue;
            if (ignoreSet is not null && ignoreSet.Contains(s.BrushId))
                continue;
            if (point.X < s.Mins.X || point.X > s.Maxs.X
                || point.Y < s.Mins.Y || point.Y > s.Maxs.Y
                || point.Z < s.Mins.Z || point.Z > s.Maxs.Z)
            {
                continue;
            }
            if (PointStrictlyInsideBrush(s.Planes, point))
            {
                found = s;
                return true;
            }
        }
        return false;
    }

    private static bool TryFindContainingStructuralSolid(
        List<SolidBrushInfo> solids,
        SpatialGrid3D grid,
        Vector3 point,
        out SolidBrushInfo found)
    {
        found = default;
        if (!grid.TryGetCell(point, out List<int>? bucket))
            return false;

        for (int i = 0; i < bucket!.Count; i++)
        {
            SolidBrushInfo s = solids[bucket[i]];
            if (s.IsDetail || s.IsToolBrush)
                continue;
            if (point.X < s.Mins.X || point.X > s.Maxs.X
                || point.Y < s.Mins.Y || point.Y > s.Maxs.Y
                || point.Z < s.Mins.Z || point.Z > s.Maxs.Z)
            {
                continue;
            }
            if (PointStrictlyInsideBrush(s.Planes, point))
            {
                found = s;
                return true;
            }
        }
        return false;
    }

    private static bool TryFindOverlappingSolid(
        List<SolidBrushInfo> solids,
        SpatialGrid3D grid,
        Vector3 boxMin,
        Vector3 boxMax,
        out SolidBrushInfo found)
    {
        found = default;
        Vector3 center = (boxMin + boxMax) * 0.5f;
        Vector3 extent = (boxMax - boxMin) * 0.5f;

        grid.BeginQuery();
        int x0 = CellCoord(boxMin.X), x1 = CellCoord(boxMax.X);
        int y0 = CellCoord(boxMin.Y), y1 = CellCoord(boxMax.Y);
        int z0 = CellCoord(boxMin.Z), z1 = CellCoord(boxMax.Z);

        for (int x = x0; x <= x1; x++)
        for (int y = y0; y <= y1; y++)
        for (int z = z0; z <= z1; z++)
        {
            if (!grid.TryGetCell(x, y, z, out List<int>? bucket))
                continue;

            for (int i = 0; i < bucket!.Count; i++)
            {
                int idx = bucket[i];
                if (!grid.MarkVisited(idx))
                    continue;

                SolidBrushInfo s = solids[idx];
                if (s.Maxs.X <= boxMin.X || s.Mins.X >= boxMax.X
                    || s.Maxs.Y <= boxMin.Y || s.Mins.Y >= boxMax.Y
                    || s.Maxs.Z <= boxMin.Z || s.Mins.Z >= boxMax.Z)
                {
                    continue;
                }

                // Exact convex-brush plane rejection: if the box lies completely outside any face plane, no overlap.
                if (BoxOutsidePlanes(s.Planes, center, extent))
                    continue;

                found = s;
                return true;
            }
        }
        return false;
    }

    private static bool BoxOutsidePlanes(VmapPlane[] planes, Vector3 center, Vector3 extent)
    {
        for (int i = 0; i < planes.Length; i++)
        {
            Vector3 n = planes[i].Normal;
            float reach = MathF.Abs(n.X) * extent.X + MathF.Abs(n.Y) * extent.Y + MathF.Abs(n.Z) * extent.Z;
            if (Vector3.Dot(n, center) - reach - planes[i].Dist >= 0f)
                return true;
        }
        return false;
    }

    private static bool TryRayHitSolids(
        List<SolidBrushInfo> solids,
        SpatialGrid3D grid,
        Vector3 origin,
        Vector3 dir,
        float maxDistance,
        int ignoreBrushId,
        out float bestDist,
        out int hitBrushId)
    {
        bestDist = maxDistance;
        hitBrushId = 0;
        bool hitAny = false;

        Vector3 end = origin + dir * maxDistance;
        Vector3 rMin = Vector3.Min(origin, end);
        Vector3 rMax = Vector3.Max(origin, end);

        // For axis-aligned rays (all void-leak and floor-drop checks), query only the cells along the ray line.
        bool isAxisRay = (MathF.Abs(dir.X) > 0.999f) || (MathF.Abs(dir.Y) > 0.999f) || (MathF.Abs(dir.Z) > 0.999f);
        if (isAxisRay)
        {
            grid.BeginQuery();
            int x0 = CellCoord(rMin.X), x1 = CellCoord(rMax.X);
            int y0 = CellCoord(rMin.Y), y1 = CellCoord(rMax.Y);
            int z0 = CellCoord(rMin.Z), z1 = CellCoord(rMax.Z);

            for (int x = x0; x <= x1; x++)
            for (int y = y0; y <= y1; y++)
            for (int z = z0; z <= z1; z++)
            {
                if (!grid.TryGetCell(x, y, z, out List<int>? bucket))
                    continue;

                for (int i = 0; i < bucket!.Count; i++)
                {
                    int idx = bucket[i];
                    if (!grid.MarkVisited(idx))
                        continue;

                    SolidBrushInfo s = solids[idx];
                    if (s.BrushId == ignoreBrushId)
                        continue;
                    if (!RayHitsAabb(origin, dir, s.Mins, s.Maxs, bestDist))
                        continue;
                    if (TryRayHitConvexBrush(origin, dir, s.Planes, bestDist, out float t))
                    {
                        bestDist = t;
                        hitBrushId = s.BrushId;
                        hitAny = true;
                    }
                }
            }
            return hitAny;
        }

        for (int i = 0; i < solids.Count; i++)
        {
            SolidBrushInfo s = solids[i];
            if (s.BrushId == ignoreBrushId)
                continue;
            if (!RayHitsAabb(origin, dir, s.Mins, s.Maxs, bestDist))
                continue;
            if (TryRayHitConvexBrush(origin, dir, s.Planes, bestDist, out float t))
            {
                bestDist = t;
                hitBrushId = s.BrushId;
                hitAny = true;
            }
        }
        return hitAny;
    }

    private static bool RayHitsAabb(Vector3 origin, Vector3 dir, Vector3 mins, Vector3 maxs, float maxDist)
    {
        float tMin = 0f;
        float tMax = maxDist;

        for (int a = 0; a < 3; a++)
        {
            float o = a == 0 ? origin.X : a == 1 ? origin.Y : origin.Z;
            float d = a == 0 ? dir.X : a == 1 ? dir.Y : dir.Z;
            float lo = a == 0 ? mins.X : a == 1 ? mins.Y : mins.Z;
            float hi = a == 0 ? maxs.X : a == 1 ? maxs.Y : maxs.Z;

            if (MathF.Abs(d) < 1e-8f)
            {
                if (o < lo - 0.01f || o > hi + 0.01f)
                    return false;
            }
            else
            {
                float inv = 1f / d;
                float t1 = (lo - o) * inv;
                float t2 = (hi - o) * inv;
                if (t1 > t2) (t1, t2) = (t2, t1);
                tMin = MathF.Max(tMin, t1);
                tMax = MathF.Min(tMax, t2);
                if (tMin > tMax)
                    return false;
            }
        }
        return true;
    }

    private static bool TryRayHitConvexBrush(
        Vector3 origin,
        Vector3 dir,
        VmapPlane[] planes,
        float maxDist,
        out float hitT)
    {
        float tEnter = 0f;
        float tLeave = maxDist;

        for (int i = 0; i < planes.Length; i++)
        {
            float dist = planes[i].Distance(origin);
            float denom = Vector3.Dot(planes[i].Normal, dir);

            if (MathF.Abs(denom) < 1e-7f)
            {
                if (dist > 0.01f)
                {
                    hitT = 0f;
                    return false;
                }
                continue;
            }

            float t = -dist / denom;
            if (denom < 0f)
            {
                if (t > tEnter)
                    tEnter = t;
            }
            else
            {
                if (t < tLeave)
                    tLeave = t;
            }

            if (tEnter > tLeave)
            {
                hitT = 0f;
                return false;
            }
        }

        if (tEnter < 0f || tEnter > maxDist)
        {
            hitT = 0f;
            return false;
        }

        hitT = tEnter;
        return true;
    }

    private static float HorizontalDistToRect(float x, float y, float minX, float maxX, float minY, float maxY)
    {
        float dx = x < minX ? minX - x : x > maxX ? x - maxX : 0f;
        float dy = y < minY ? minY - y : y > maxY ? y - maxY : 0f;
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    private static int CellCoord(float v) => (int)MathF.Floor(v / GridCellSize);

    private readonly record struct SolidBrushInfo(
        int BrushId,
        bool IsDetail,
        bool IsToolBrush,
        bool IsOpaque,
        int FaceStart,
        int FaceCount,
        VmapPlane[] Planes,
        Vector3[][] Windings,
        Vector3 Mins,
        Vector3 Maxs);

    private readonly record struct FloorSurface(
        int BrushId,
        int FaceIndex,
        float MinX,
        float MaxX,
        float MinY,
        float MaxY,
        float MinZ,
        float MaxZ,
        bool IsRamp);

    private readonly record struct WallFace(
        int BrushId,
        int FaceIndex,
        Vector3 Normal,
        Vector3 Tangent,
        float PlaneDist,
        float MinZ,
        float MaxZ,
        float MinT,
        float MaxT,
        Vector3 Mins,
        Vector3 Maxs,
        Vector3 Center);

    private sealed class SpatialGrid3D
    {
        private readonly Dictionary<(int X, int Y, int Z), List<int>> _cells = new();
        private readonly int[] _visited;
        private int _epoch;

        public SpatialGrid3D(List<SolidBrushInfo> solids, CancellationToken cancellationToken = default)
        {
            _visited = new int[solids.Count];
            for (int i = 0; i < solids.Count; i++)
            {
                if ((i & 2047) == 0)
                    cancellationToken.ThrowIfCancellationRequested();
                SolidBrushInfo s = solids[i];
                int x0 = CellCoord(s.Mins.X), x1 = CellCoord(s.Maxs.X);
                int y0 = CellCoord(s.Mins.Y), y1 = CellCoord(s.Maxs.Y);
                int z0 = CellCoord(s.Mins.Z), z1 = CellCoord(s.Maxs.Z);

                for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                for (int z = z0; z <= z1; z++)
                {
                    var key = (x, y, z);
                    if (!_cells.TryGetValue(key, out List<int>? bucket))
                    {
                        bucket = new List<int>();
                        _cells[key] = bucket;
                    }
                    bucket.Add(i);
                }
            }
        }

        public void BeginQuery() => _epoch++;

        public bool MarkVisited(int idx)
        {
            if (_visited[idx] == _epoch)
                return false;
            _visited[idx] = _epoch;
            return true;
        }

        public bool TryGetCell(Vector3 p, out List<int>? bucket)
            => _cells.TryGetValue((CellCoord(p.X), CellCoord(p.Y), CellCoord(p.Z)), out bucket);

        public bool TryGetCell(int x, int y, int z, out List<int>? bucket)
            => _cells.TryGetValue((x, y, z), out bucket);
    }
}
