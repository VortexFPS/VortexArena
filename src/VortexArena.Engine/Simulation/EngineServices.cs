using System.Numerics;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;

namespace VortexArena.Engine.Simulation;

/// <summary>
/// Concrete <see cref="IEngineServices"/> — the C# reimplementation of the QuakeC builtins facade
/// (planning/specs/engine-services-facade.md). Aggregates the entity table, the collision/trace
/// service, the sim clock, and the cvar/sound/model services. A host wires it up once at startup:
/// <code>Api.Services = engineServices;</code>
/// </summary>
public sealed class EngineServices : IEngineServices
{
    public EntityService EntityTable { get; }
    public TraceService TraceImpl { get; }
    public CvarService CvarsImpl { get; }
    public SoundService SoundImpl { get; }
    public ModelService ModelsImpl { get; }
    public GameClock ClockImpl { get; }
    public SurfaceService SurfacesImpl { get; }

    public ITraceService Trace => TraceImpl;
    public IEntityService Entities => EntityTable;
    public ICvarService Cvars => CvarsImpl;
    public ISoundService Sound => SoundImpl;
    public IModelService Models => ModelsImpl;
    public IGameClock Clock => ClockImpl;
    public ISurfaceService Surfaces => SurfacesImpl;

    /// <summary>
    /// The map's compiled PVS, backing <c>checkpvs</c> (<see cref="ITraceService.CheckPvs"/>). The host that
    /// loads the BSP sets <c>new BspPvs(bsp)</c> here; null leaves every PVS query conservatively visible.
    /// </summary>
    public VortexArena.Formats.Bsp.BspPvs? Pvs { get => TraceImpl.Pvs; set => TraceImpl.Pvs = value; }

    /// <summary>
    /// Swap the static collision world the trace service clips against, in place (keeping the entity table, clock,
    /// cvars and models). A pure network client boots on a flat prediction floor and calls this once it has loaded
    /// the server's real map BSP, so the predicted local player collides with real geometry.
    /// </summary>
    public void SetCollisionWorld(CollisionWorld world) => TraceImpl.SetCollisionWorld(world);

    /// <summary>The active static collision world traced by <see cref="TraceImpl"/>.</summary>
    public CollisionWorld CollisionWorld => TraceImpl.World;

    /// <param name="world">The collision world this facade traces against.</param>
    /// <param name="sharedCvars">
    /// An optional process-wide cvar store to reuse instead of a fresh one. The menu front-end creates the
    /// store once at boot (stock config + the user's saved prefs), then hands it to each match so a setting
    /// changed in the menu is live in-game and survives map changes. Null → a private store (tests, headless).
    /// </param>
    public EngineServices(CollisionWorld world, CvarService? sharedCvars = null)
    {
        EntityTable = new EntityService();
        TraceImpl = new TraceService(world, EntityTable);
        CvarsImpl = sharedCvars ?? new CvarService();
        SoundImpl = new SoundService();
        ModelsImpl = new ModelService();
        ClockImpl = new GameClock();
        SurfacesImpl = new SurfaceService(ModelsImpl);
        EntityTable.Models = ModelsImpl; // setmodel resolves index + brush bounds through the model catalog
        EntityTable.Clock = ClockImpl;   // short slot-reuse cooldown so clients observe removals before reuse
    }

    /// <summary>
    /// A second world over the same map for code that runs ahead of the server, such as a client's own weapons:
    /// the map's collision is shared, and everything that can change belongs to it alone. Its entity table starts
    /// empty, so nothing it does can touch a live match, and it needs no lock against one on another thread.
    /// </summary>
    /// <param name="like">The services of the world being predicted: its map and how it traces.</param>
    /// <param name="submodels">The map's inline brush models, for entities the caller adds.</param>
    /// <param name="cvars">The settings the predicted code reads.</param>
    public static EngineServices ForPrediction(EngineServices like,
        IEnumerable<BspCollisionBuilder.Submodel> submodels, CvarService cvars)
    {
        var world = new EngineServices(like.CollisionWorld.ShareForThread(followChunkUpdates: true), cvars);
        world.TraceImpl.DarkPlacesArithmetic = like.TraceImpl.DarkPlacesArithmetic;
        world.TraceImpl.MissileGrowsOnlyAgainstMonsters = like.TraceImpl.MissileGrowsOnlyAgainstMonsters;
        BspCollisionBuilder.RegisterSubmodels(submodels, world.ModelsImpl);
        return world;
    }
}

/// <summary>
/// The entity table — spawn/remove/find plus the spatial builtins (setorigin/setsize/setmodel) that
/// relink the entity's bounds. Successor to the QC entity-management builtins (spawn, remove, find,
/// findradius, setorigin, setsize, setmodel). Also serves the trace service its solid-entity list
/// (<see cref="TraceService.IEntityProvider"/>) and the physics context its relink hook.
/// </summary>
public sealed class EntityService : IEntityService, TraceService.IEntityProvider
{
    private readonly List<Entity> _all = new();          // dense, indexed by Entity.Index
    private readonly List<Entity> _solid = new();        // cache of non-freed solid entities for traces
    private readonly Queue<(int Index, float FreedAt)> _freeSlots = new();
    private const int MaxPreferredSlots = 16384;
    private bool _solidDirty = true;

    /// <summary>The dynamic-entity broadphase (D1) — DP's SV_AreaGrid. Kept in sync with the flat <see cref="_all"/>
    /// list: every entity is linked on spawn + relinked on every <see cref="LinkEdict"/> + unlinked on free, so a
    /// box query returns the same set the old flat scan did, with far fewer candidates.</summary>
    private readonly Collision.EntityAreaGrid _grid = new();
    private readonly Collision.EntityAreaGrid _solidGrid = new();    // Solid >= Solid.BBox (traces)
    private readonly Collision.EntityAreaGrid _triggerGrid = new();  // Solid == Solid.Trigger (TouchAreaGrid)
    private readonly List<Entity> _bspEntities = new();              // Solid == Solid.Bsp (NoMonsters / PointContents)
    private readonly List<Entity> _tracked = new();                  // all currently-linked entities (incl. players)
    private readonly List<Solid> _trackedBucket = new();             // parallel to _tracked: bucket each entity is in
    private readonly Dictionary<Entity, int> _trackedIndex = new();
    private int _syncedSolidEpoch = -1;
    private int _bspChangeVersion = 1;
    private int _bspFlagsVersion;
    private bool _hasAnyBspSlick;
    private bool _hasAnyBspLiquid;

    public IReadOnlyList<Entity> All => _all;

    /// <summary>
    /// The model catalog, used by <see cref="SetModel"/> to resolve a model name to its index and (for
    /// inline <c>*N</c> brush models) its bounds. Wired by <see cref="EngineServices"/> at construction.
    /// </summary>
    public ModelService? Models { get; set; }

    /// <summary>Level assets for solid external models. Read at setmodel, never during a trace.</summary>
    public ModelCollisionCache? MeshModels { get; set; }

    /// <summary>
    /// DP's PRVM_EDICT_MARK_SETORIGIN_CAUGHT counter: bumped on every <see cref="SetOrigin"/>. SV_Impact /
    /// SV_PushEntity sample it across a touch call to detect a setorigin-driven teleport and abort the move.
    /// </summary>
    public int SetOriginEpoch { get; private set; }

    /// <summary>Optional simulation clock used to enforce <see cref="ReuseCooldownSeconds"/> on freed slots
    /// so clients observe an entity's removal before its index is handed to a new tenant. Null disables the
    /// timed cooldown and reuses freed slots immediately in FIFO order.</summary>
    public IGameClock? Clock { get; set; }

    /// <summary>Minimum sim seconds a freed entity slot stays quarantined before reuse when <see cref="Clock"/>
    /// is set (matches DarkPlaces' PRVM_ED_CanAlloc quarantine concept).</summary>
    public float ReuseCooldownSeconds { get; set; } = 0.5f;

    public Entity Spawn()
    {
        Entity e;
        bool canReuse = false;
        if (_freeSlots.Count > 0)
        {
            if (Clock is not { } clock || ReuseCooldownSeconds <= 0f || _all.Count >= MaxPreferredSlots)
            {
                canReuse = true;
            }
            else
            {
                float freedAt = _freeSlots.Peek().FreedAt;
                float now = clock.Time;
                canReuse = float.IsNaN(freedAt) || now < freedAt || (now - freedAt) >= ReuseCooldownSeconds;
            }
        }
        if (canReuse)
        {
            int idx = _freeSlots.Dequeue().Index;
            e = new Entity { Index = idx };
            _all[idx] = e;
        }
        else
        {
            e = new Entity { Index = _all.Count };
            _all.Add(e);
        }
        _solidDirty = true;
        _grid.Link(e); // link from spawn (at its default bounds) so the grid set == the flat _all set for FindInRadius
        TrackAndUpdateBucket(e, relinkActiveBucket: true);
        return e;
    }

    public void Remove(Entity e)
    {
        if (e.IsFreed) return;
        e.IsFreed = true;
        e.Solid = Solid.Not;
        e.Think = null;
        e.Touch = null;
        e.NextThink = 0f;
        if (e.Index >= 0 && e.Index < _all.Count)
            _freeSlots.Enqueue((e.Index, Clock is { } clock ? clock.Time : float.NaN));
        _solidDirty = true;
        _grid.Unlink(e);
        UntrackEntity(e);
    }

    // --- spatial builtins (relink bounds; DP SV_LinkEdict recomputes absmin/absmax) ---

    public void SetOrigin(Entity e, Vector3 origin)
    {
        e.Origin = origin;
        e.OldOrigin = origin;
        // DP marks the edict so SV_Impact/SV_PushEntity can detect a teleport that happens inside a touch.
        SetOriginEpoch++;
        LinkEdict(e);
    }

    public void SetSize(Entity e, Vector3 mins, Vector3 maxs)
    {
        e.Mins = mins;
        e.Maxs = maxs;
        e.Size = maxs - mins;
        LinkEdict(e);
    }

    /// <summary>
    /// SV_SetModel (sv_main.c) + SV_GetModelByIndex: record the model name, resolve its precache index, and
    /// — for an inline brush model (a name beginning with <c>*</c>, e.g. <c>"*3"</c>) — copy the model's
    /// mins/maxs onto the entity (DP <c>SetMinMaxSize(ent, mod->normalmins, mod->normalmaxs)</c>) and stash
    /// the brush set so a brush-aware trace can clip against it. Solid external models use their mesh. Ordinary actors keep
    /// the hull supplied by <see cref="SetSize"/>.
    /// </summary>
    public void SetModel(Entity e, string model)
    {
        model = VortexArena.Common.Gameplay.GameHooks.ResolveAsset(e, model, false);
        e.Model = model;
        e.ModelIndex = Models?.IndexOf(model) ?? 0;

        if ((e.Solid == Solid.Bsp || e.Solid == Solid.Not) && Models is not null && MeshModels?.Get(model) is { } mesh)
        {
            e.ModelIndex = Models.Register(model, mesh.Mins, mesh.Maxs);
            if (Models.TryGetModel(model, out var external))
                external.Mesh = mesh;

            float scale = e.ScaleFactor > 0f ? e.ScaleFactor : 1f;
            Vector3 mins = mesh.Mins * scale;
            Vector3 maxs = mesh.Maxs * scale;

            if (e.Solid == Solid.Bsp)
            {
                // DarkPlaces uses a conservative box for grid queries, then tests the actual triangles.
                Vector3 extent = Vector3.Max(Vector3.Abs(mins), Vector3.Abs(maxs));
                if (e.Angles.X != 0 || e.Angles.Z != 0)
                {
                    Vector3 radius = new(extent.Length());
                    SetSize(e, -radius, radius);
                }
                else if (e.Angles.Y != 0)
                {
                    float r = MathF.Sqrt(extent.X * extent.X + extent.Y * extent.Y);
                    SetSize(e, new(-r, -r, mins.Z), new(r, r, maxs.Z));
                }
                else
                    SetSize(e, mins, maxs);
                return;
            }

            // Non-solid external model props (e.g. misc_gamemodel / misc_clientmodel / misc_model): populate
            // scaled model bounds without forcing Solid.Bsp so DropBySpawnflags (ALIGN_BOTTOM / ALIGN_ORIGIN)
            // and PVS RelevanceBounds see the real prop size instead of zero bounds. Keep explicit mapper mins/maxs.
            if (e.Mins == Vector3.Zero && e.Maxs == Vector3.Zero)
                SetSize(e, mins, maxs);
            else
                LinkEdict(e);
            return;
        }

        if (Models is not null && Models.TryGetModel(model, out ModelService.ModelDef def))
        {
            if (def.IsBrushModel)
            {
                // inline brush model: its bounds become the entity's hull (like a func_door/func_plat).
                e.Mins = def.Mins;
                e.Maxs = def.Maxs;
                e.Size = def.Maxs - def.Mins;
            }
            else if (e.Solid == Solid.Not && e.Mins == Vector3.Zero && e.Maxs == Vector3.Zero
                     && (def.Mins != Vector3.Zero || def.Maxs != Vector3.Zero))
            {
                float scale = e.ScaleFactor > 0f ? e.ScaleFactor : 1f;
                e.Mins = def.Mins * scale;
                e.Maxs = def.Maxs * scale;
                e.Size = e.Maxs - e.Mins;
            }
        }
        LinkEdict(e);
    }

    /// <summary>
    /// SV_LinkEdict (sv_phys.c:804): recompute AbsMin/AbsMax from origin+mins/maxs, relink into the entity
    /// area-grid broadphase, and mark the solid cache dirty. AbsMin/AbsMax are kept exact for traces; the
    /// trigger touch test (<see cref="PhysicsContext.TouchAreaGrid"/>) applies DP's 1-unit areagrid expansion
    /// itself. The static-brush broadphase grid is the CollisionWorld's; the entity broadphase is the
    /// <see cref="EntityAreaGrid"/> (D1) — DP's SV_AreaGrid, replacing the former flat O(n) solid scan.
    /// </summary>
    public void LinkEdict(Entity e)
    {
        if (e.IsFreed)
        {
            _grid.Unlink(e);
            UntrackEntity(e);
            return;
        }
        e.AbsMin = e.Origin + e.Mins;
        e.AbsMax = e.Origin + e.Maxs;
        _grid.Link(e);
        TrackAndUpdateBucket(e, relinkActiveBucket: true);
        _solidDirty = true;
    }

    /// <summary>Remove a non-table entity (such as a disconnecting player) from all broadphase grids.</summary>
    public void UnlinkEdict(Entity e)
    {
        _grid.Unlink(e);
        UntrackEntity(e);
        _solidDirty = true;
    }

    private void TrackAndUpdateBucket(Entity e, bool relinkActiveBucket)
    {
        Solid solid = e.Solid;
        if (_trackedIndex.TryGetValue(e, out int idx))
        {
            Solid old = _trackedBucket[idx];
            if (old != solid)
                MoveBucket(idx, e, old, solid);
            else if (relinkActiveBucket)
            {
                if (solid >= Solid.BBox) _solidGrid.Link(e);
                else if (solid == Solid.Trigger) _triggerGrid.Link(e);
            }
            return;
        }

        int newIdx = _tracked.Count;
        _tracked.Add(e);
        _trackedBucket.Add(solid);
        _trackedIndex[e] = newIdx;
        if (solid >= Solid.BBox)
        {
            _solidGrid.Link(e);
            if (solid == Solid.Bsp)
            {
                _bspEntities.Add(e);
                _bspChangeVersion++;
            }
        }
        else if (solid == Solid.Trigger)
        {
            _triggerGrid.Link(e);
        }
    }

    private void MoveBucket(int idx, Entity e, Solid oldSolid, Solid newSolid)
    {
        if (oldSolid >= Solid.BBox)
        {
            if (newSolid < Solid.BBox) _solidGrid.Unlink(e);
            if (oldSolid == Solid.Bsp && newSolid != Solid.Bsp)
            {
                _bspEntities.Remove(e);
                _bspChangeVersion++;
            }
        }
        else if (oldSolid == Solid.Trigger && newSolid != Solid.Trigger)
        {
            _triggerGrid.Unlink(e);
        }

        _trackedBucket[idx] = newSolid;

        if (newSolid >= Solid.BBox)
        {
            _solidGrid.Link(e);
            if (newSolid == Solid.Bsp && oldSolid != Solid.Bsp)
            {
                _bspEntities.Add(e);
                _bspChangeVersion++;
            }
        }
        else if (newSolid == Solid.Trigger)
        {
            _triggerGrid.Link(e);
        }
    }

    private void UntrackEntity(Entity e)
    {
        if (!_trackedIndex.TryGetValue(e, out int idx))
            return;
        Solid old = _trackedBucket[idx];
        if (old >= Solid.BBox)
        {
            _solidGrid.Unlink(e);
            if (old == Solid.Bsp)
            {
                _bspEntities.Remove(e);
                _bspChangeVersion++;
            }
        }
        else if (old == Solid.Trigger)
        {
            _triggerGrid.Unlink(e);
        }

        int last = _tracked.Count - 1;
        if (idx != last)
        {
            Entity moved = _tracked[last];
            _tracked[idx] = moved;
            _trackedBucket[idx] = _trackedBucket[last];
            _trackedIndex[moved] = idx;
        }
        _tracked.RemoveAt(last);
        _trackedBucket.RemoveAt(last);
        _trackedIndex.Remove(e);
    }

    private void SyncSolidBuckets()
    {
        int epoch = Entity.SolidMutationEpoch;
        if (_syncedSolidEpoch == epoch)
            return;
        _syncedSolidEpoch = epoch;
        for (int i = _tracked.Count - 1; i >= 0; i--)
        {
            Entity e = _tracked[i];
            if (e.IsFreed)
            {
                UntrackEntity(e);
                continue;
            }
            Solid cur = e.Solid;
            if (_trackedBucket[i] != cur)
                MoveBucket(i, e, _trackedBucket[i], cur);
        }
    }

    /// <summary>
    /// Gather every entity whose XY footprint overlaps [<paramref name="mins"/>,<paramref name="maxs"/>] into
    /// <paramref name="results"/> (cleared first), de-duplicated — the entity-area-grid broadphase (D1, DP
    /// <c>World_EntitiesInBox</c>). A conservative superset; the caller applies the precise per-entity test.
    /// Replaces a flat scan of every entity at the trace / trigger / splash-radius call sites.
    /// </summary>
    public void EntitiesInBox(Vector3 mins, Vector3 maxs, List<Entity> results)
        => _grid.EntitiesInBox(mins, maxs, results);

    /// <summary>Gather only <see cref="Solid"/> &gt;= <see cref="Solid.BBox"/> entities overlapping the XY box
    /// (skips decorative <see cref="Solid.Not"/> and <see cref="Solid.Trigger"/> edicts during sweeps).</summary>
    public void SolidEntitiesInBox(Vector3 mins, Vector3 maxs, List<Entity> results)
    {
        SyncSolidBuckets();
        _solidGrid.EntitiesInBox(mins, maxs, results);
    }

    public bool TryGetSingleSolidCell(Vector3 mins, Vector3 maxs, out List<Entity>? cell)
    {
        SyncSolidBuckets();
        return _solidGrid.TryGetSingleCell(mins, maxs, out cell);
    }

    /// <summary>Gather only <see cref="Solid.Trigger"/> entities overlapping the XY box (for <c>TouchAreaGrid</c>).</summary>
    public void TriggerEntitiesInBox(Vector3 mins, Vector3 maxs, List<Entity> results)
    {
        SyncSolidBuckets();
        _triggerGrid.EntitiesInBox(mins, maxs, results);
    }

    public IReadOnlyList<Entity>? BspEntities
    {
        get
        {
            SyncSolidBuckets();
            return _bspEntities;
        }
    }

    public bool HasAnyBspSlick
    {
        get
        {
            SyncSolidBuckets();
            if (_bspEntities.Count == 0) return false;
            EnsureBspFlags();
            return _hasAnyBspSlick;
        }
    }

    public bool HasAnyBspLiquid
    {
        get
        {
            SyncSolidBuckets();
            if (_bspEntities.Count == 0) return false;
            EnsureBspFlags();
            return _hasAnyBspLiquid;
        }
    }

    private void EnsureBspFlags()
    {
        if (_bspFlagsVersion == _bspChangeVersion)
            return;
        bool slick = false;
        bool liquid = false;
        ModelService? models = Models;
        if (models is not null)
        {
            for (int i = 0; i < _bspEntities.Count && !(slick && liquid); i++)
            {
                Entity e = _bspEntities[i];
                if (e.IsFreed || string.IsNullOrEmpty(e.Model)) continue;
                if (!models.TryGetModel(e.Model, out ModelService.ModelDef def)) continue;
                def.GetBrushFlags(out bool ms, out bool ml);
                if (ms) slick = true;
                if (ml) liquid = true;
            }
        }
        _hasAnyBspSlick = slick;
        _hasAnyBspLiquid = liquid;
        _bspFlagsVersion = _bspChangeVersion;
    }

    public IEnumerable<Entity> FindByClass(string className)
    {
        for (int i = 0; i < _all.Count; i++)
        {
            var e = _all[i];
            if (!e.IsFreed && e.ClassName == className)
                yield return e;
        }
    }

    /// <summary>Allocation-free <c>find(classname)</c> (D1 residual): clears + fills <paramref name="results"/>
    /// with every non-freed entity whose classname matches, one pass over the dense table — no iterator alloc.</summary>
    public void FindByClass(string className, List<Entity> results)
    {
        results.Clear();
        for (int i = 0; i < _all.Count; i++)
        {
            Entity e = _all[i];
            if (!e.IsFreed && e.ClassName == className) results.Add(e);
        }
    }

    public IEnumerable<Entity> FindInRadius(Vector3 origin, float radius)
    {
        // Compat path: materialize via the list-filling overload. Callers on the hot splash-damage path should
        // prefer that overload to avoid this per-call list allocation (D1 / §3.2-6).
        var results = new List<Entity>();
        FindInRadius(origin, radius, results);
        return results;
    }

    /// <summary>
    /// Allocation-free, area-grid-accelerated <c>findradius</c> (D1): fills <paramref name="results"/> with every
    /// entity within <paramref name="radius"/> of <paramref name="origin"/>, measured to the NEAREST POINT on
    /// each entity's bbox (DP <c>sv_gameplayfix_findradiusdistancetobox</c>, default 1). The broadphase queries
    /// only the grid cells overlapping the radius box instead of scanning every entity; the precise nearest-point
    /// test then filters the candidates in place, so the result set is identical to the old flat scan.
    /// </summary>
    public void FindInRadius(Vector3 origin, float radius, List<Entity> results)
    {
        // Broadphase: gather candidates whose XY footprint overlaps the radius box (cleared + filled in results).
        // An entity within radius (nearest-point) necessarily has its AABB overlap origin±radius, so the grid
        // never misses one — it's a conservative superset the precise test below trims.
        var r3 = new Vector3(radius, radius, radius);
        _grid.EntitiesInBox(origin - r3, origin + r3, results);

        float r2 = radius * radius;
        int w = 0;
        for (int i = 0; i < results.Count; i++)
        {
            Entity e = results[i];
            if (e.IsFreed) continue;
            // Measure to the NEAREST POINT on the bbox, not its center (the blaster-jump 15%-miss fix): a
            // jumping player's center sits ~34u above their feet, so a floor blast under them must still land.
            Vector3 nearest = Vector3.Clamp(origin, e.Origin + e.Mins, e.Origin + e.Maxs);
            if ((nearest - origin).LengthSquared() <= r2)
                results[w++] = e;
        }
        results.RemoveRange(w, results.Count - w);
    }

    /// <summary>
    /// Allocation-free, area-grid-accelerated <c>findbox</c> (DP <c>VM_findbox</c>/<c>World_EntitiesInBox</c>):
    /// fills <paramref name="results"/> with every entity whose linked bounds (<c>AbsMin</c>/<c>AbsMax</c>)
    /// overlap [<paramref name="mins"/>, <paramref name="maxs"/>]. The precise AABB test is applied HERE (DP
    /// does the same engine-side), so callers replacing the QC findradius(origin, huge-radius) + per-entity
    /// boxesoverlap pattern (upstream xonotic-data b6e02fe3 — the telefrag loop) need no follow-up box filter.
    /// </summary>
    public void FindInBox(Vector3 mins, Vector3 maxs, List<Entity> results)
    {
        // Broadphase: the grid cells overlapping the box (conservative superset — XY-partitioned, cleared+filled).
        _grid.EntitiesInBox(mins, maxs, results);

        int w = 0;
        for (int i = 0; i < results.Count; i++)
        {
            Entity e = results[i];
            if (e.IsFreed) continue;
            // Precise: linked AbsMin/AbsMax overlap (QC boxesoverlap semantics — touching counts).
            if (mins.X <= e.AbsMax.X && maxs.X >= e.AbsMin.X
                && mins.Y <= e.AbsMax.Y && maxs.Y >= e.AbsMin.Y
                && mins.Z <= e.AbsMax.Z && maxs.Z >= e.AbsMin.Z)
                results[w++] = e;
        }
        results.RemoveRange(w, results.Count - w);
    }

    /// <summary>
    /// <see cref="IEntityService.BoxTouchesBrushModel"/>: test the world box against each of the entity's
    /// model-local clip brushes, carried into world space by the entity's transform. A brush is touched unless
    /// one of its planes (or its bounding box) separates it from the box — the plane set DP's zero-length
    /// tracebox uses for a compiled brush, whose bevels already cover the box's own axes. Touching counts, as
    /// a startsolid trace does.
    /// </summary>
    public bool BoxTouchesBrushModel(Entity trigger, Vector3 mins, Vector3 maxs)
    {
        if (!TryGetEntityBrushModel(trigger, out IReadOnlyList<Brush> brushes, out EntityMatrix toWorld))
            return true; // no brush data: the bounding box is all there is to go on (QC !modelindex)

        for (int b = 0; b < brushes.Count; b++)
        {
            Brush brush = brushes[b];
            if (brush.IsTriangle || brush.Points.Length == 0)
                continue; // no volume to be inside of

            // Brush bounding box in world space (rotated corners → AABB): a quick reject.
            Vector3 lo = toWorld.TransformPoint(brush.Points[0]), hi = lo;
            for (int i = 1; i < brush.Points.Length; i++)
            {
                Vector3 p = toWorld.TransformPoint(brush.Points[i]);
                lo = Vector3.Min(lo, p);
                hi = Vector3.Max(hi, p);
            }
            if (mins.X > hi.X || maxs.X < lo.X || mins.Y > hi.Y || maxs.Y < lo.Y || mins.Z > hi.Z || maxs.Z < lo.Z)
                continue;

            bool separated = false;
            for (int s = 0; s < brush.Sides.Length && !separated; s++)
            {
                (Vector3 n, float d) = toWorld.TransformPositivePlane(brush.Sides[s].Normal, brush.Sides[s].Dist);
                // The box corner deepest behind this plane; if even it is in front, the plane separates them.
                float nearest = n.X * (n.X > 0f ? mins.X : maxs.X)
                              + n.Y * (n.Y > 0f ? mins.Y : maxs.Y)
                              + n.Z * (n.Z > 0f ? mins.Z : maxs.Z);
                if (nearest - d > 0f)
                    separated = true;
            }
            if (!separated)
                return true;
        }
        return false;
    }

    // --- TraceService.IEntityProvider ---

    public IReadOnlyList<Entity> SolidEntities
    {
        get
        {
            if (_solidDirty)
            {
                _solid.Clear();
                for (int i = 0; i < _all.Count; i++)
                {
                    var e = _all[i];
                    if (!e.IsFreed && e.Solid >= Solid.Trigger)
                        _solid.Add(e);
                }
                _solidDirty = false;
            }
            return _solid;
        }
    }

    /// <summary>Force the solid cache to rebuild (call when an entity's Solid changes outside the builtins).</summary>
    public void InvalidateSolidCache() => _solidDirty = true;

    public bool TryGetEntityMeshModel(Entity e, MoveFilter filter, out CollisionMesh? mesh, out EntityMatrix toWorld)
    {
        mesh = null;
        toWorld = EntityMatrix.Identity;
        if (e.Solid != Solid.Bsp || Models is null || !Models.TryGetModel(e.Model, out var model)
            || model.Mesh is null)
            return false;

        mesh = model.Mesh;
        // DarkPlaces SV_GetPitchSign reverses alias-model pitch, as does the renderer.
        toWorld = EntityMatrix.FromQuakeEntity(e.Origin, new Vector3(-e.Angles.X, e.Angles.Y, e.Angles.Z));
        return true;
    }

    /// <summary>
    /// <see cref="TraceService.IEntityProvider.TryGetEntityBrushModel"/>: resolve a SOLID_BSP entity's
    /// model-local clip brushes and its local→world transform. Loaded BSP submodels carry a non-null
    /// <see cref="ModelService.ModelDef.CollisionBrushes"/> array (possibly empty for a non-solid inline
    /// model such as a decorative <c>func_rotating</c> patch, which must return true with zero brushes so
    /// the trace does not synthesize a solid AABB); synthetic brush models without loaded brushes fall back
    /// to <see cref="ModelService.ModelDef.LocalClipBrushes"/>.
    /// </summary>
    public bool TryGetEntityBrushModel(Entity e, out IReadOnlyList<Collision.Brush> localBrushes, out Collision.EntityMatrix toWorld)
    {
        localBrushes = System.Array.Empty<Collision.Brush>();
        toWorld = default;

        if (Models is null || string.IsNullOrEmpty(e.Model))
            return false;
        if (!Models.TryGetModel(e.Model, out ModelService.ModelDef def) || !def.IsBrushModel)
            return false;

        if (def.CollisionBrushes is not null)
        {
            localBrushes = def.CollisionBrushes;
            toWorld = Collision.EntityMatrix.FromQuakeEntity(e.Origin, e.Angles);
            return true;
        }

        IReadOnlyList<Collision.Brush> brushes = def.LocalClipBrushes();
        if (brushes.Count == 0)
            return false;

        localBrushes = brushes;
        toWorld = Collision.EntityMatrix.FromQuakeEntity(e.Origin, e.Angles);
        return true;
    }
}

/// <summary>The simulation clock (QC time/frametime globals). Driven by <see cref="SimulationLoop"/>, or on a remote
/// client, which runs no simulation, by the game following the server's time.</summary>
public sealed class GameClock : ISettableClock
{
    public float Time { get; set; }
    public float FrameTime { get; internal set; }
}

/// <summary>
/// Dictionary-backed cvar store (QC cvar/cvar_set/registercvar). Honors Xonotic cvar names.
///
/// Beyond the bare <see cref="ICvarService"/> get/set/register, this carries the few extra capabilities the
/// menu front-end needs from the engine cvar store (the same ones DP's real cvar store exposes): a
/// <see cref="Changed"/> notification so several menu widgets bound to one cvar — and the
/// enable-on-dependency logic (<c>setDependent</c>) — stay in sync; per-cvar <see cref="GetDefault"/> /
/// <see cref="ResetToDefault"/> tracking for the reset dialogs; enumeration (<see cref="Names"/>) for the
/// cvar list; and an <see cref="MarkArchived"/>/<see cref="ArchivedNames"/> set so the menu can persist the
/// user's preferences to <c>user://config.cfg</c> (DP's <c>seta</c> archive flag). All additive and inert for
/// the headless server, which only ever uses get/set/register.
/// </summary>
public sealed class CvarService : ICvarService
{
    private sealed class Var
    {
        public string Value = "";
        public float FloatValue;
        public CvarFlags Flags;
        public string Default = "";
        public bool HasDefault;
        public bool Archived;
        // DP CF_DEFAULTSET: the Default has been snapshotted as the authoritative shipped baseline (LockDefaults).
        public bool DefaultLocked;
        // DP CF_ALLOCATED: this cvar was CREATED by a bare set/seta (a cfg line, the console, or user-config) —
        // NOT declared by a code Register. Only an allocated cvar with no locked default is force-saved (the
        // persist escape); a Register clears this, so a code-declared cvar (even one that registers after
        // LockDefaults, like ClientSettings.ApplyAll's cl_*/hud_*/snd_* set) is saved only when it differs from
        // its registered default — never force-dumped. This is the half my first cut dropped (it gated the escape
        // on !DefaultLocked alone), which is why every late-registered-but-unchanged cvar bloated config.cfg.
        public bool Allocated;
        // Written after LockDefaults, i.e. by the user's config.cfg, the console, the menu or a --cvar pin —
        // never by the shipped cfg tree. See CvarService.WasSetByUser.
        public bool UserSet;
        public string? MapTempOriginal;
    }

    /// <summary>
    /// DP <c>cvar_t.description</c> — the one-line help string <c>apropos</c>/<c>search</c> and Tab completion
    /// print. Held BESIDE the value table rather than on <see cref="Var"/> so the packaged engine help table can
    /// be loaded in one pass without caring whether each cvar exists yet (a description for a name the port never
    /// registers is simply never surfaced: every reader walks <see cref="Names"/> and looks the description up,
    /// not the other way round).
    ///
    /// <para>Three sources, in priority order: the shipped cfg tree's <c>set name value "description"</c>
    /// third argument (the bulk — ~3000 Xonotic cvars), the packaged DP engine help table for the engine cvars
    /// those cfgs assign bare (<c>cl_maxfps</c>, <c>vid_*</c>, <c>r_*</c>…), and a C# <see cref="Register"/> that
    /// passes one. Concurrent because a threaded listen server may <see cref="Register"/> off the main thread
    /// while the console reads; it is never touched per-frame, so the dictionary's cost is irrelevant here.</para>
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _descriptions =
        new(StringComparer.Ordinal);

    // Server defaults register before cfg loading. Keep their help as a fallback so registration order
    // cannot hide a more specific description supplied by the shipped configs or engine help table.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _registeredHelp =
        new(StringComparer.Ordinal);

    // WS1 stage 3 (sv_threaded): DUAL-MODE backing. Default = a plain Dictionary — the tick's hot path does
    // hundreds of GetFloat reads per player-move, and a ConcurrentDictionary there measured +32% ms/tick
    // (0.44 → 0.57 at 4 players), unacceptable as a default tax. A THREADED listen server calls
    // EnableConcurrentReads() before its worker starts: the backing swaps to a ConcurrentDictionary so the
    // MAIN thread's display/feed reads (music cdtrack, endscreen cvars, slowmo autopause…) can't race the sim
    // worker's writes (a plain Dictionary read during a resize is undefined) — and the read overhead lands on
    // the WORKER, off the render thread. One logical writer either way; per-Var field pairs (Value/FloatValue)
    // are written in place, so a concurrent reader can transiently see a fresh Value with the previous
    // FloatValue — benign for the display-read class.
    private Dictionary<string, Var>? _varsFast = new(StringComparer.Ordinal);
    private System.Collections.Concurrent.ConcurrentDictionary<string, Var>? _varsSafe;

    /// <summary>Swap to the thread-safe backing (idempotent). Call BEFORE any second thread touches the store.</summary>
    public void EnableConcurrentReads()
    {
        if (_varsSafe is not null) return;
        _varsSafe = new System.Collections.Concurrent.ConcurrentDictionary<string, Var>(_varsFast!, StringComparer.Ordinal);
        _varsFast = null;
    }

    private bool TryGetVar(string name, out Var v)
        => _varsSafe is not null ? _varsSafe.TryGetValue(name, out v!) : _varsFast!.TryGetValue(name, out v!);
    private void PutVar(string name, Var v)
    {
        if (_varsSafe is not null) _varsSafe[name] = v;
        else _varsFast![name] = v;
    }
    private bool HasVar(string name)
        => _varsSafe is not null ? _varsSafe.ContainsKey(name) : _varsFast!.ContainsKey(name);
    private IEnumerable<KeyValuePair<string, Var>> AllVars()
        => _varsSafe is not null ? _varsSafe : _varsFast!;
    private IReadOnlyCollection<string> VarNames()
        => _varsSafe is not null ? (IReadOnlyCollection<string>)_varsSafe.Keys : _varsFast!.Keys;

    /// <summary>
    /// Names that some code <see cref="GetFloat"/>/<see cref="GetString"/>-read while ABSENT from the store —
    /// i.e. cvars that were never registered nor set by a cfg, so the read silently returned 0/"" and the name
    /// is invisible to <c>cvarlist</c>/<c>search</c> (the <c>vid_vsync</c> class of bug). Surfaced by the
    /// <c>cvar_orphans</c> console command and (at <c>developer&gt;0</c>) logged once per name. A transiently
    /// absent name that is later <see cref="Set"/> stays in this set but is filtered out by
    /// <see cref="UnregisteredReadNames"/>, which only reports names still missing.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _unregisteredReads = new(StringComparer.Ordinal);

    /// <summary>Reentrancy guard: emitting the "unregistered read" log itself reads cvars (e.g. <c>developer</c>),
    /// which would recurse back into <see cref="NoteMissing"/> while that name is still absent.</summary>
    private bool _noting;

    private int _changeVersion = 1;
    /// <summary>Goes up after any cvar is created, removed or given another value, so a reader can keep what it
    /// parsed. Read it BEFORE the values: a write in between then shows as a newer version next time.</summary>
    public int ChangeVersion => System.Threading.Volatile.Read(ref _changeVersion);

    /// <summary>
    /// Raised after a cvar's value actually changes (the name is the argument). Lets menu widgets re-read a
    /// cvar another widget/command just wrote, and drives <c>setDependent</c> enable/disable reactivity. Fired
    /// only on a real value change, so the bulk config load (no subscribers yet) costs nothing.
    /// </summary>
    public event Action<string>? Changed;

    public float GetFloat(string name)
    {
        if (TryGetVar(name, out var v)) return v.FloatValue;
        NoteMissing(name);
        return 0f;
    }

    public string GetString(string name)
    {
        if (TryGetVar(name, out var v)) return v.Value;
        NoteMissing(name);
        return "";
    }

    /// <summary>Record (and, at <c>developer&gt;0</c>, log once) a read of a cvar that isn't in the store.</summary>
    private void NoteMissing(string name)
    {
        if (_noting) return;                    // read triggered by our own logging — ignore
        // Cross-thread read-misses (threaded listen server) — see _vars. Some names are read while absent every
        // frame, so the already-noted answer takes no lock.
        if (_unregisteredReads.ContainsKey(name) || !_unregisteredReads.TryAdd(name, 0)) return;
        _noting = true;
        try
        {
            // Log.Trace self-gates at developer>0, so this is silent in normal play. The set is still recorded
            // either way, so `cvar_orphans` can dump the full list retroactively after turning developer on.
            Log.Trace($"cvar \"{name}\" read but never registered or set — defaults to 0/\"\" and is hidden from " +
                      "cvarlist/search. Register a default (e.g. ClientSettings.RegisterEngineClientDefaults) or " +
                      "run `cvar_orphans`.");
        }
        finally { _noting = false; }
    }

    public void Set(string name, string value)
    {
        if (!TryGetVar(name, out var v))
        {
            // First value seen is the (inferred) baseline default, and the cvar is "allocated" (DP CF_ALLOCATED) —
            // created by a set, not a code Register. A later Register promotes it (clears Allocated + adopts the
            // real default), so an inferred default never masquerades as authoritative once code declares one.
            v = new Var { Default = value, HasDefault = true, Allocated = true };
            PutVar(name, v);
            // Existing at all is a change to a reader with a fallback for an absent cvar, even when the value is "".
            System.Threading.Interlocked.Increment(ref _changeVersion);
        }
        if ((v.Flags & CvarFlags.ReadOnly) != 0)
            return;
        // Everything the shipped cfg tree does happens BEFORE LockDefaults; everything after it is the user's
        // config.cfg, the console, the menu or a --cvar pin. That is the whole basis of WasSetByUser, and it is
        // recorded even when the value is unchanged — writing a cvar's own default is still a choice.
        if (_defaultsLocked)
            v.UserSet = true;
        SetValue(name, v, value);
    }

    private void SetValue(string name, Var v, string value)
    {
        bool changed = !string.Equals(v.Value, value, StringComparison.Ordinal);
        v.Value = value;
        v.FloatValue = ParseFloat(value);
        if (changed)
        {
            System.Threading.Interlocked.Increment(ref _changeVersion);
            Changed?.Invoke(name);
        }
    }

    public bool SetMapTemporary(string name, string value)
    {
        if (!TryGetVar(name, out var v) || (v.Flags & (CvarFlags.ReadOnly | CvarFlags.Private)) != 0)
            return false;
        v.MapTempOriginal ??= v.Value;
        SetValue(name, v, value);
        return true;
    }

    public void RestoreMapTemporary(string name)
    {
        if (!TryGetVar(name, out var v) || v.MapTempOriginal is not { } original)
            return;
        v.MapTempOriginal = null;
        SetValue(name, v, original);
    }

    public string GetPersistentString(string name) =>
        TryGetVar(name, out var v) ? v.MapTempOriginal ?? v.Value : "";

    public void Register(string name, string defaultValue, CvarFlags flags = CvarFlags.None)
        => Register(name, defaultValue, flags, description: null);

    /// <summary>
    /// <see cref="Register(string, string, CvarFlags)"/> with DP's fourth <c>Cvar_RegisterVariable</c> field: the
    /// one-line help string <c>apropos</c>/<c>search</c>/<c>cvarlist -d</c> and Tab completion print. Optional —
    /// most port cvars inherit their description from the shipped cfg tree's <c>set … "description"</c> instead.
    /// </summary>
    public void Register(string name, string defaultValue, CvarFlags flags, string? description)
    {
        if (!string.IsNullOrWhiteSpace(description))
            _registeredHelp.TryAdd(name, description);
        if (TryGetVar(name, out var existing))
        {
            // Idempotent for the VALUE (keep whatever a cfg/user already set), but a Register DECLARES the cvar:
            // fold in the flags and clear Allocated (it's no longer a bare set). Adopt the registered default as the
            // authoritative baseline UNLESS LockDefaults already fixed one from the packaged cfg tree — the packaged
            // default wins over a code fallback (DP keeps the allocated cvar's defstring). This promotion is what
            // lets a client cvar that registers AFTER LockDefaults (ClientSettings.ApplyAll) be saved only when it
            // differs from its real default, instead of being force-written by the allocated escape.
            existing.Flags |= flags;
            existing.Allocated = false;
            if (!existing.DefaultLocked) { existing.Default = defaultValue; existing.HasDefault = true; }
            return;
        }
        PutVar(name, new Var
        {
            Value = defaultValue,
            FloatValue = ParseFloat(defaultValue),
            Flags = flags,
            Default = defaultValue,
            HasDefault = true,
            // Allocated stays false: a Register-declared cvar has an authoritative default (its registered value),
            // so it is persisted only when changed — never force-saved by the allocated escape.
        });
        System.Threading.Interlocked.Increment(ref _changeVersion);
    }

    /// <summary>
    /// [T81] Forget a cvar entirely, as if it had never been set or registered (raises <see cref="Changed"/>).
    /// DarkPlaces has no such command; it exists for legacy .dem playback, which restarts a recording on a backward
    /// seek and must take back the cvars the recording itself created, so the restarted playback sees the store as
    /// linear play did at that instant (VortexArena.Legacy.Replay.LegacyDemoCvarJournal). Returns false if absent.
    /// </summary>
    public bool Remove(string name)
    {
        bool removed = _varsSafe is not null ? _varsSafe.TryRemove(name, out _) : _varsFast!.Remove(name);
        if (removed)
        {
            System.Threading.Interlocked.Increment(ref _changeVersion);
            Changed?.Invoke(name);
        }
        return removed;
    }

    /// <summary>[T81] True when the cvar was created by a bare <c>set</c> rather than declared by a code
    /// <see cref="Register(string, string, CvarFlags)"/> (DP CF_ALLOCATED).</summary>
    public bool IsAllocated(string name) => TryGetVar(name, out var v) && v.Allocated;

    // ---- menu-facing extras (the DP cvar-store features the front-end binds to) ---------------------------

    /// <summary>Whether a cvar exists in the store (set or registered).</summary>
    public bool Has(string name) => HasVar(name);

    /// <summary>Every known cvar name (for the cvar-list dialog / search). The concurrent backing's Keys is a
    /// point-in-time snapshot (runtime type ReadOnlyCollection) — exactly right for cross-thread listing.</summary>
    public IReadOnlyCollection<string> Names => VarNames();

    /// <summary>
    /// Names read while absent and STILL absent now — the live "orphan" cvars (read but never registered/set).
    /// Filters out any name that has since been <see cref="Set"/>, so transient pre-set reads don't show up.
    /// Backs the <c>cvar_orphans</c> console command. Note: a listen server keeps its OWN private store, so
    /// server-only cvars (<c>sv_*</c>, <c>g_*</c>) surface in that store's list / its developer-log, not this one.
    /// </summary>
    public IEnumerable<string> UnregisteredReadNames
    {
        get
        {
            foreach (string n in _unregisteredReads.Keys) // Keys is a snapshot, safe against cross-thread adds
                if (!HasVar(n))
                    yield return n;
        }
    }

    /// <summary>The cvar's baseline default (registered default, or the first value a cfg set). "" if unknown.</summary>
    public string GetDefault(string name) => TryGetVar(name, out var v) ? v.Default : "";

    /// <summary>The flags the cvar was declared with (<see cref="CvarFlags.None"/> when it does not exist). See
    /// also <see cref="IsArchived"/> and <see cref="IsPrivate"/>, which know the cases a flag alone does not.</summary>
    public CvarFlags GetFlags(string name) => TryGetVar(name, out var v) ? v.Flags : CvarFlags.None;

    public bool IsPrivate(string name) =>
        name.Equals("rcon_password", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("rcon_restricted_password", StringComparison.OrdinalIgnoreCase) ||
        (TryGetVar(name, out var v) && (v.Flags & CvarFlags.Private) != 0);

    public void MarkPrivate(string name)
    {
        if (TryGetVar(name, out var v))
            v.Flags |= CvarFlags.Private;
    }

    /// <summary>
    /// Attach DP's help string to a cvar name (see <see cref="_descriptions"/>). By default first writer wins and
    /// a blank never overwrites: the cfg tree's own <c>set … "description"</c> is the authority for Xonotic cvars,
    /// and the packaged engine table — loaded after it — only fills the gaps. Pass <paramref name="overwrite"/> =
    /// true when a higher-priority config layer (such as <c>vortex-*.cfg</c>) intentionally replaces an earlier
    /// config description. Safe to call for a cvar that does not exist (or never will); nothing reads a
    /// description except through a live cvar name.
    /// </summary>
    public void SetDescription(string name, string description)
        => SetDescription(name, description, overwrite: false);

    public void SetDescription(string name, string description, bool overwrite)
    {
        if (string.IsNullOrEmpty(name) || string.IsNullOrWhiteSpace(description))
            return;
        if (overwrite)
            _descriptions[name] = description;
        else
            _descriptions.TryAdd(name, description);
    }

    /// <summary>The cvar's one-line help string, or "" when nothing has described it (DP prints it after the
    /// value in <c>Cvar_PrintHelp</c>; <c>search</c> matches keywords against it).</summary>
    public string GetDescription(string name)
        => _descriptions.TryGetValue(name, out string? d) || _registeredHelp.TryGetValue(name, out d) ? d : "";

    /// <summary>True when the cvar's current value differs from its default (the reset dialogs flag these).</summary>
    public bool IsModified(string name)
        => TryGetVar(name, out var v) && v.HasDefault && !string.Equals(v.Value, v.Default, StringComparison.Ordinal);

    /// <summary>Restore a cvar to its default value (the reset-to-default affordance).</summary>
    public void ResetToDefault(string name)
    {
        if (TryGetVar(name, out var v) && v.HasDefault)
            Set(name, v.Default);
    }

    /// <summary>
    /// Re-apply the user's overrides from one store onto another: for every cvar in <paramref name="from"/> that
    /// the user actually CHANGED (<see cref="IsModified"/> — value differs from its cfg/registered default) AND that
    /// <paramref name="to"/> already <see cref="Has"/>, copy the value across (skipping any name in
    /// <paramref name="exclude"/>). Used by the listen server to carry console/menu cvar overrides onto a freshly
    /// (re)booted world store across a map change, without clobbering values <paramref name="to"/> loaded from a
    /// map/ruleset cfg that the user never touched. One-way and idempotent (<see cref="Set"/> skips no-op writes).
    /// </summary>
    public static void BackfillModified(CvarService from, CvarService to,
        IReadOnlySet<string>? exclude = null)
    {
        foreach (string name in from.VarNames())
        {
            if (exclude is not null && exclude.Contains(name)) continue;
            if (to.HasVar(name) && from.IsModified(name))
            {
                if (from.IsPrivate(name))
                    to.MarkPrivate(name);
                to.Set(name, from.GetString(name));
            }
        }
    }

    private static readonly string[] ClientPrefixes =
        { "cl_", "r_", "hud_", "crosshair", "con_", "snd_", "v_", "m_", "chase_", "gl_", "vid_", "scr_" };

    /// <summary>
    /// Give <paramref name="to"/>, a hosted match's own store, the player's settings it does not have. It loads only
    /// the server's cfg files, while the drawing code reads the player's settings through it: a missing one reads as
    /// the caller's fallback, whatever the player chose.
    /// </summary>
    public static void CopyMissingClientSettings(CvarService from, CvarService to)
    {
        foreach (string name in from.VarNames())
            if (!to.HasVar(name) && !from.IsPrivate(name)
                && Array.Exists(ClientPrefixes, p => name.StartsWith(p, StringComparison.Ordinal)))
                to.Set(name, from.GetString(name));
    }

    /// <summary>Mark a cvar as archived (DP <c>seta</c>) so the menu persists it to the user config.</summary>
    public void MarkArchived(string name)
    {
        if (TryGetVar(name, out var v))
            v.Archived = true;
    }

    /// <summary>Undo <see cref="MarkArchived"/>: a plain <c>set</c> cvar that an earlier build saved by mistake.</summary>
    public void UnmarkArchived(string name)
    {
        if (TryGetVar(name, out var v))
            v.Archived = false;
    }

    /// <summary>True if the cvar is archived (declared <c>seta</c>/<see cref="CvarFlags.Save"/>, or menu-touched).</summary>
    public bool IsArchived(string name)
        => TryGetVar(name, out var v) && (v.Archived || (v.Flags & CvarFlags.Save) != 0);

    /// <summary>Every archived cvar name (what the menu writes to <c>user://config.cfg</c> as <c>seta</c>).</summary>
    public IEnumerable<string> ArchivedNames
    {
        get
        {
            foreach (var kv in AllVars())
                if (kv.Value.Archived || (kv.Value.Flags & CvarFlags.Save) != 0)
                    yield return kv.Key;
        }
    }

    /// <summary>
    /// DP <c>Cvar_LockDefaults</c>: snapshot every cvar's CURRENT value as its authoritative default. Call this
    /// once after the stock cfg tree has loaded but BEFORE layering the user's saved overrides, so
    /// <see cref="IsModified"/> and <see cref="ArchivedNamesToPersist"/> measure deltas against the shipped
    /// baseline rather than against whatever value the user happened to set last session.
    /// </summary>
    public void LockDefaults()
    {
        foreach (var kv in AllVars())
        {
            Var v = kv.Value;
            v.Default = v.Value;
            v.HasDefault = true;
            v.DefaultLocked = true;
        }
        _defaultsLocked = true;
    }

    /// <summary>True once <see cref="LockDefaults"/> has run — after which every <see cref="Set"/> is a user act.</summary>
    private bool _defaultsLocked;

    /// <summary>
    /// Did anything write this cvar AFTER the shipped baseline was locked — i.e. the user's <c>config.cfg</c>, a
    /// console <c>set</c>, a menu widget, or a <c>--cvar</c> pin?
    ///
    /// <para>Distinct from <see cref="IsModified"/>, and the distinction matters wherever code wants to know
    /// "did the player CHOOSE this" rather than "is this different from stock". A setting deliberately set to
    /// the same number as the shipped default is a choice; <see cref="IsModified"/> cannot see it, and code that
    /// leans on a magic value instead (<c>cl_maxfps == 256 means nobody picked it</c>) silently overrides the
    /// player the moment they pick that exact value.</para>
    /// </summary>
    public bool WasSetByUser(string name) => TryGetVar(name, out var v) && v.UserSet;

    /// <summary>
    /// The archived cvars to write to <c>user://config.cfg</c> — DP <c>Cvar_WriteVariables</c>'s EXACT rule
    /// (cvar.c:992): <c>archive AND (value != defstring OR (CF_ALLOCATED AND !CF_DEFAULTSET))</c>. So a cvar is
    /// written when it differs from its default, OR when it is an <em>allocated</em> cvar (created by a bare
    /// set/seta, not a code Register) whose default was never locked — the genuinely user-created cvar we can't
    /// prove is at any default, so we keep it. A code-declared cvar (<see cref="Register"/> → not allocated) is
    /// written ONLY when changed, even if it registered after <see cref="LockDefaults"/>. The net effect: settings
    /// the user moved off the shipped default are saved; everything left at default is omitted — a lean diff, not
    /// a dump of every touched-or-registered cvar.
    /// </summary>
    public IEnumerable<string> ArchivedNamesToPersist
    {
        get
        {
            foreach (var kv in AllVars())
            {
                var v = kv.Value;
                if (!(v.Archived || (v.Flags & CvarFlags.Save) != 0))
                    continue;
                bool modified = v.HasDefault && !string.Equals(v.MapTempOriginal ?? v.Value, v.Default, StringComparison.Ordinal);
                if (modified || (v.Allocated && !v.DefaultLocked))
                    yield return kv.Key;
            }
        }
    }

    private static float ParseFloat(string s)
        => float.TryParse(s, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out float f) ? f : 0f;
}

/// <summary>
/// A single server→client sound broadcast (DP SV_StartSound message): which entity emitted it, on what
/// channel, the precached sample, and its volume/attenuation. The headless sim has no audio device, so a
/// sound is an EVENT the host (a listen server's client, or the net layer) renders/transmits.
///
/// <see cref="Loop"/> marks a persistent looping sound keyed by <c>(Source, Channel)</c> (QC <c>loopsound</c>);
/// <see cref="Stop"/> marks the SND_Null channel-stop that ends one. A normal one-shot has both false. The pair
/// is mutually exclusive in practice (a stop carries an empty <see cref="Sample"/>).
/// </summary>
public readonly record struct SoundEvent(
    Entity? Source, SoundChannel Channel, string Sample, float Volume, float Attenuation,
    System.Numerics.Vector3 Origin, bool Loop = false, bool Stop = false, float Pitch = 1f,
    Entity? Recipient = null);

/// <summary>
/// Server-side sound service — the C# successor to QC <c>sound()</c> / DP <c>SV_StartSound</c>. On the
/// headless sim a sound has no audible effect, so <see cref="Play"/>/<see cref="Stop"/> broadcast a
/// <see cref="SoundEvent"/> on <see cref="Broadcast"/>; the host (listen-server client, net replication, or a
/// test) subscribes to render or transmit it. This replaces the former no-op with the real server→client
/// emission path, including DP's entity+channel loop/stop model (a loop is replaced by a later loop on the
/// same entity+channel, and ended by <see cref="Stop"/>).
/// </summary>
public sealed class SoundService : ISoundService
{
    // S5 (sv_threaded) thread-ownership note: on the listen/host path EACH world owns ITS OWN SoundService
    // instance (the server world's, reached via Api.Sound on the sim thread). The only Broadcast subscriber is
    // ServerNet.OnSoundEmitted, which appends to ServerNet._soundQueue — and ServerNet.Tick (which both raises
    // and drains those sounds) runs entirely under the host's _simGate lock on the server-sim worker, so the
    // raise→capture→flush sequence is single-threaded by construction. No cross-thread access to this instance;
    // no locking is added here. (With sv_threaded 0 everything is on one thread, unchanged.)
    /// <summary>Fired for every <see cref="Play"/>/<see cref="Stop"/> — the server→client sound emission (SV_StartSound).</summary>
    public event Action<SoundEvent>? Broadcast;

    // Like the server's DarkPlaces sound table, this lives for the map and survives bot queue resets.
    private readonly HashSet<string> _precachedSamples = new(StringComparer.Ordinal);
    public IReadOnlyCollection<string> PrecachedSamples => _precachedSamples;
    public event Action<string>? SamplePrecached;

    /// <summary>Register a sample for the active and joining clients without emitting a positional sound.</summary>
    public void Precache(string sample)
    {
        // The original sound table is bounded by MAX_SOUNDS.
        if (sample.Length > 0 && _precachedSamples.Count < 4096 && _precachedSamples.Add(sample))
            SamplePrecached?.Invoke(sample);
    }

    public void Play(Entity e, SoundChannel channel, string sample, float volume = 1f, float attenuation = 1f, bool loop = false, float pitch = 1f)
    {
        // QC sound() macro wraps EVERY positional emit in sound_allowed(MSG_BROADCAST, e) (common/sounds/sound.qh:43,
        // all.qc:9-25): when bot_sound_monopoly=1 a real-client-sourced sound is suppressed (and the owner-walk
        // re-homes a corpse/projectile emit to its originating player first). Most port emits already pass through
        // SoundSystem.PlayOn/SpamSound (which gate), but a handful of call sites hit Api.Sound.Play DIRECTLY (weapon
        // UNAVAILABLE, monster/turret/map-object cues) and would otherwise bypass the gate. Applying it here — the
        // single SV_StartSound chokepoint every Api.Sound.Play flows through — closes that bypass with one check.
        // IsAllowed early-returns true when bot_sound_monopoly==0 (the default) so this is a no-op in normal play,
        // and is idempotent for the SoundSystem family (re-checking returns the same answer). A null emitter passes.
        if (!SoundAllowedGate.IsAllowed(e)) return;
        sample = VortexArena.Common.Gameplay.GameHooks.ResolveAsset(e, sample, true);
        // SV_StartSound emits from the entity's box center (DP uses ent.origin + 0.5*(mins+maxs)).
        Vector3 origin = e.Origin + (e.Mins + e.Maxs) * 0.5f;
        // (perf 2.1) snd.play: the listen host's in-process sound mirror runs INSIDE this event — a cold
        // sample decode here lands in whatever gameplay scope emitted (the mp.weapon melt hunt).
        using (Prof.Sample("snd.play"))
            Broadcast?.Invoke(new SoundEvent(e, channel, sample, volume, attenuation, origin, Loop: loop, Pitch: pitch));
    }

    public void PlayAt(Vector3 point, SoundChannel channel, string sample, float volume = 1f, float attenuation = 1f)
        // A point sound with NO emitter entity (DP CSQC wr_impacteffect impact sounds, played at the trace
        // endpoint). Source is null → the wire encodes net-id 0, so the client plays it at this fixed point
        // with no emitter-follow and no (entity,channel) keying — exactly right for a stationary impact.
        => Broadcast?.Invoke(new SoundEvent(null, channel, VortexArena.Common.Gameplay.GameHooks.ResolveAsset(null, sample, true), volume, attenuation, point));

    public void PlayAtFor(Entity recipient, Vector3 point, SoundChannel channel, string sample, float volume = 1f, float attenuation = 1f)
    {
        if (recipient is null) return;
        Broadcast?.Invoke(new SoundEvent(null, channel, sample, volume, attenuation, point, Recipient: recipient));
    }

    public void PlayFor(Entity recipient, SoundChannel channel, string sample, float volume = 1f, float attenuation = 0f)
    {
        if (recipient is null) return;
        sample = VortexArena.Common.Gameplay.GameHooks.ResolveAsset(recipient, sample, true);
        using (Prof.Sample("snd.play"))
            Broadcast?.Invoke(new SoundEvent(null, channel, sample, volume, attenuation, Vector3.Zero, Recipient: recipient));
    }

    public void Stop(Entity e, SoundChannel channel)
    {
        // SND_Null on a channel: end whatever sound is playing on (e, channel). Carries the entity origin so the
        // wire can still key the stop by the emitter's net id; the sample is empty (nothing new to play).
        Vector3 origin = e.Origin + (e.Mins + e.Maxs) * 0.5f;
        Broadcast?.Invoke(new SoundEvent(e, channel, "", 0f, 0f, origin, Stop: true));
    }
}

/// <summary>
/// Model / tag service — the C# successor to the QC model builtins (<c>precache_model</c>,
/// <c>setmodel</c>'s index lookup, <c>gettaginfo</c>, <c>setattachment</c>) and DP's model catalog
/// (SV_GetModelByIndex, Mod_Alias_GetTagMatrix). Models are registered by the map/asset loader; each
/// carries its bounds (for <see cref="EntityService.SetModel"/>) and an optional set of named tags
/// (local transforms) that <see cref="TryGetTag"/> composes with the entity transform to give a tag's
/// world-space basis — the real Mod_Alias_GetTagMatrix path, not the identity fallback.
/// </summary>
public sealed class ModelService : IModelService
{
    /// <summary>A model tag: a named local transform (origin + Euler angles) on the model's skeleton.</summary>
    public readonly record struct ModelTag(string Name, Vector3 Origin, Vector3 Angles);

    /// <summary>A registered model: its precache index, bounds, brush-model flag, and named tags.</summary>
    public sealed class ModelDef
    {
        public string Name = "";
        public int Index;
        public Vector3 Mins;
        public Vector3 Maxs;
        public bool IsBrushModel;                       // inline "*N" map brush model (bounds = the brush's)
        public readonly Dictionary<string, ModelTag> Tags = new(StringComparer.Ordinal);

        /// <summary>
        /// The model's collision brushes in MODEL-LOCAL space (origin-relative), supplied by the BSP loader
        /// for inline <c>*N</c> brush models. When a brush-aware trace clips against a SOLID_BSP entity it
        /// transforms these by the entity's matrix (Collision_ClipToGenericEntity). Null until the loader runs:
        /// in that case the trace falls back to the model AABB (DP's <c>bodymins/bodymaxs</c> box, the same
        /// degradation DP applies when a SOLID_BSP model has no <c>TraceBrush</c> function).
        /// </summary>
        public Collision.Brush[]? CollisionBrushes;
        public CollisionMesh? Mesh;

        /// <summary>
        /// The model's render surfaces in MODEL-LOCAL space, supplied by the BSP/model loader for the
        /// <c>getsurface*</c> builtins (<see cref="SurfaceService"/>). Null until a loader attaches geometry
        /// (e.g. <c>BspSurfaceBuilder</c> for inline <c>*N</c> models); the surface queries then return empty.
        /// </summary>
        public IReadOnlyList<ModelSurface>? Surfaces;

        // Cached local-space AABB box-brush fallback (one-element array) used when CollisionBrushes is null.
        // Built lazily and keyed on the current Mins/Maxs so a re-sized model rebuilds it.
        private Collision.Brush[]? _boxBrush;
        private Vector3 _boxMins, _boxMaxs;

        private Collision.Brush[]? _flagsBrushes;
        private bool _flagsChecked;
        private bool _hasSlick;
        private bool _hasLiquid;

        internal void GetBrushFlags(out bool hasSlick, out bool hasLiquid)
        {
            if (Mesh is not null)
            {
                hasSlick = true;
                hasLiquid = false;
                return;
            }
            Collision.Brush[]? brushes = CollisionBrushes;
            if (brushes is null)
            {
                hasSlick = false;
                hasLiquid = false;
                return;
            }
            if (!_flagsChecked || !ReferenceEquals(_flagsBrushes, brushes))
            {
                bool s = false, l = false;
                for (int i = 0; i < brushes.Length && !(s && l); i++)
                {
                    Collision.Brush b = brushes[i];
                    if (!l && (b.Contents & Collision.SuperContents.LiquidsMask) != 0)
                        l = true;
                    if (!s)
                    {
                        if ((b.SurfaceFlags & Collision.Q3SurfaceFlags.Slick) != 0)
                            s = true;
                        else
                        {
                            Collision.BrushPlane[] sides = b.Sides;
                            for (int p = 0; p < sides.Length; p++)
                            {
                                if ((sides[p].SurfaceFlags & Collision.Q3SurfaceFlags.Slick) != 0)
                                {
                                    s = true;
                                    break;
                                }
                            }
                        }
                    }
                }
                _hasSlick = s;
                _hasLiquid = l;
                _flagsBrushes = brushes;
                _flagsChecked = true;
            }
            hasSlick = _hasSlick;
            hasLiquid = _hasLiquid;
        }

        /// <summary>
        /// The local-space clip geometry for a brush-model trace: the loaded <see cref="CollisionBrushes"/>
        /// when non-null (including an empty array for a loaded non-solid BSP submodel, matching DP's empty
        /// collision BIH), otherwise a single AABB box brush spanning [Mins,Maxs] (the fallback for synthetic
        /// brush models whose brushes were not loaded). Returns an empty array for a non-brush / zero-size model.
        /// </summary>
        public IReadOnlyList<Collision.Brush> LocalClipBrushes()
        {
            if (CollisionBrushes is not null)
                return CollisionBrushes;
            if (Maxs.X <= Mins.X && Maxs.Y <= Mins.Y && Maxs.Z <= Mins.Z)
                return System.Array.Empty<Collision.Brush>();
            if (_boxBrush is null || _boxMins != Mins || _boxMaxs != Maxs)
            {
                _boxBrush = new[] { Collision.Brush.FromBox(Mins, Maxs, Collision.SuperContents.Solid) };
                _boxMins = Mins; _boxMaxs = Maxs;
            }
            return _boxBrush;
        }
    }

    private readonly List<ModelDef> _models = new();    // dense; index 0 reserved for "no model" (DP)
    private readonly Dictionary<string, ModelDef> _byName = new(StringComparer.Ordinal);

    // per-entity model-tag attachment (DP .tag_entity/.tag_index), kept off Entity (engine-side state).
    private readonly Dictionary<Entity, (Entity parent, string tag)> _attachments = new();

    public ModelService()
    {
        // index 0 == "" == no model (DP reserves modelindex 0).
        var none = new ModelDef { Name = "", Index = 0 };
        _models.Add(none);
        _byName[""] = none;
    }

    /// <summary>
    /// precache_model: register a model (idempotent) and return its index. <paramref name="mins"/>/
    /// <paramref name="maxs"/> are the model bounds (used by setmodel for inline brush models);
    /// <paramref name="isBrushModel"/> marks a <c>*N</c> inline map brush model.
    /// </summary>
    public int Register(string name, Vector3 mins = default, Vector3 maxs = default, bool isBrushModel = false)
    {
        if (_byName.TryGetValue(name, out var existing))
            return existing.Index;
        var def = new ModelDef
        {
            Name = name,
            Index = _models.Count,
            Mins = mins,
            Maxs = maxs,
            IsBrushModel = isBrushModel || (name.Length > 0 && name[0] == '*'),
        };
        _models.Add(def);
        _byName[name] = def;
        return def.Index;
    }

    /// <summary>Register a named tag (local transform) on a model (DP Mod_Alias tag table).</summary>
    public void RegisterTag(string modelName, string tagName, Vector3 localOrigin, Vector3 localAngles)
    {
        if (!_byName.TryGetValue(modelName, out var def))
        {
            Register(modelName);
            def = _byName[modelName];
        }
        def.Tags[tagName] = new ModelTag(tagName, localOrigin, localAngles);
    }

    /// <summary>SV_GetModelIndex: the precache index of a model name (0 if unregistered / empty).</summary>
    public int IndexOf(string name) => _byName.TryGetValue(name, out var d) ? d.Index : 0;

    /// <summary>Look up a registered model name by its precache index (empty string when 0 or out of range).</summary>
    public string NameForIndex(int index) => (uint)index < (uint)_models.Count ? _models[index].Name : "";

    /// <summary>Look up a registered model definition by its precache index.</summary>
    public bool TryGetModelByIndex(int index, out ModelDef def)
    {
        if ((uint)index < (uint)_models.Count) { def = _models[index]; return true; }
        def = null!;
        return false;
    }

    /// <summary>Look up a registered model by name.</summary>
    public bool TryGetModel(string name, out ModelDef def)
    {
        if (_byName.TryGetValue(name, out var d)) { def = d; return true; }
        def = null!;
        return false;
    }

    /// <summary>
    /// gettaginfo (Mod_Alias_GetTagMatrix): resolve <paramref name="tagName"/>'s world transform for
    /// <paramref name="e"/>. Composes the entity transform (origin + angles) with the tag's local
    /// transform: world = entity · tag. Returns true when the tag was actually found on the entity's model;
    /// otherwise falls back to the entity's own basis at its origin (and returns false).
    /// </summary>
    public bool TryGetTag(Entity e, string tagName, out Vector3 origin, out Vector3 forward, out Vector3 right, out Vector3 up)
    {
        VortexArena.Common.Math.QMath.AngleVectors(e.Angles, out Vector3 ef, out Vector3 er, out Vector3 eu);

        if (_byName.TryGetValue(e.Model, out var def) && def.Tags.TryGetValue(tagName, out var tag))
        {
            // local tag basis
            VortexArena.Common.Math.QMath.AngleVectors(tag.Angles, out Vector3 tf, out Vector3 tr, out Vector3 tu);

            // world tag origin = entity origin + entity-basis * local tag origin
            origin = e.Origin
                + ef * tag.Origin.X
                + er * tag.Origin.Y
                + eu * tag.Origin.Z;

            // world tag basis = entity basis composed with the tag's local basis.
            // DP composes the rotation matrices; here we rotate each local axis into world space.
            forward = ef * tf.X + er * tf.Y + eu * tf.Z;
            right   = ef * tr.X + er * tr.Y + eu * tr.Z;
            up      = ef * tu.X + er * tu.Y + eu * tu.Z;
            return true;
        }

        // no tag data: identity at the entity's origin (DP behavior when the tag is missing).
        origin = e.Origin;
        forward = ef; right = er; up = eu;
        return false;
    }

    /// <summary>
    /// setattachment: attach <paramref name="e"/> to <paramref name="parent"/>'s tag. Records the parent
    /// (engine <see cref="Entity.Aiment"/>, consumed by the FOLLOW physics + the renderer) and the tag name
    /// so the renderer / a server-side follow can place the entity on the tag each frame.
    /// </summary>
    public void SetAttachment(Entity e, Entity parent, string tagName)
    {
        e.Aiment = parent;
        if (string.IsNullOrEmpty(tagName))
            _attachments.Remove(e);
        else
            _attachments[e] = (parent, tagName);
    }

    /// <summary>The recorded model-tag attachment for an entity (parent + tag), if any.</summary>
    public bool TryGetAttachment(Entity e, out Entity parent, out string tag)
    {
        if (_attachments.TryGetValue(e, out var a)) { parent = a.parent; tag = a.tag; return true; }
        parent = null!; tag = ""; return false;
    }
}
