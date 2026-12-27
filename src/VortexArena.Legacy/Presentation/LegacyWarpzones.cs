using System.Globalization;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Bsp;
using VortexArena.Legacy.Csqc;
using VortexArena.QuakeC;

namespace VortexArena.Legacy.Presentation;

/// <summary>
/// The warpzones and monitors of a level joined in legacy mode: static pairs are worked out from the map file
/// at load time (zero per-frame VM cost), while moving (<c>spawnflags &amp; 1</c>), ambiguous/unlinked, or
/// reconnected warpzones and cameras are updated live by querying each CSQC entity's <c>.camera_transform</c>
/// callback (matching DarkPlaces's <c>CL_VM_TransformView</c> contract).
/// </summary>
public sealed class LegacyWarpzones
{
    /// <summary>One CSQC brush entity submitted this frame carrying a non-zero <c>.camera_transform</c>.</summary>
    public readonly record struct SubmittedWindow(int Edict, int Model, Vector3 Origin, Vector3 Angles, int CameraTransform);

    private sealed class ZoneEntry
    {
        public required Warpzone Zone;
        public required Vector3 LocalOrigin, LocalForward, LocalUp;
        public required Vector3 ModelMins, ModelMaxs;
        public required Vector3 InitialOrigin, InitialAngles;
        public bool IsDynamic;
        public bool Bound, DynamicActive;
        public int LastEdict, LastCameraTransform, SeenGen;
        public long SyncedSerial;
        public Vector3 LastOrigin, LastAngles;
    }

    private sealed class CameraEntry
    {
        public required int Model;
        public required Vector3 ModelMins, ModelMaxs;
        public required Vector3 InitialOrigin, InitialAngles;
        public WarpzoneCamera.Pose? StaticPose;
        public WarpzoneCamera.Pose? LivePose;
        public bool IsDynamic;
        public bool Bound, DynamicActive;
        public int LastEdict, LastCameraTransform, SeenGen;
        public long SyncedSerial;
        public Vector3 LastOrigin, LastAngles;
    }

    private readonly Dictionary<int, WarpzoneCamera.Pose> _cameras;
    private readonly Dictionary<int, ZoneEntry> _zonesByModel;
    private readonly Dictionary<int, CameraEntry> _camerasByModel;
    private readonly HashSet<int> _windowModels;
    private readonly HashSet<int> _dynamicWindowModels;
    private readonly HashSet<int> _cameraModels;
    private int _syncGen;

    private LegacyWarpzones(
        WarpzoneManager zones,
        Dictionary<int, WarpzoneCamera.Pose> cameras,
        Dictionary<int, ZoneEntry> zonesByModel,
        Dictionary<int, CameraEntry> camerasByModel,
        HashSet<int> windowModels,
        HashSet<int> dynamicWindowModels,
        HashSet<int> cameraModels)
    {
        Zones = zones;
        _cameras = cameras;
        _zonesByModel = zonesByModel;
        _camerasByModel = camerasByModel;
        _windowModels = windowModels;
        _dynamicWindowModels = dynamicWindowModels;
        _cameraModels = cameraModels;
    }

    /// <summary>The linked (and dynamic/pending) warpzones.</summary>
    public WarpzoneManager Zones { get; }

    /// <summary>Current view pose for each active camera screen, by inline model number.</summary>
    public IReadOnlyDictionary<int, WarpzoneCamera.Pose> Cameras => _cameras;

    /// <summary>
    /// The inline models (N in "*N") that are windows with a view behind them. They are built with the level, where
    /// the renderer finds them, and not again for the entity that submits them.
    /// </summary>
    public IReadOnlySet<int> WindowModels => _windowModels;

    /// <summary>
    /// Subset of <see cref="WindowModels"/> that can move, start unlinked/ambiguous, or be reconnected at runtime
    /// and therefore require CSQC <c>camera_transform</c> queries. Empty on purely static maps like <c>erbium</c>.
    /// </summary>
    public IReadOnlySet<int> DynamicWindowModels => _dynamicWindowModels;

    /// <summary>Inline models belonging to <c>func_camera</c> / <c>func_warpzone_camera</c> monitors.</summary>
    public IReadOnlySet<int> CameraModels => _cameraModels;

    public bool Any => _windowModels.Count > 0;
    public bool HasDynamicWindows => _dynamicWindowModels.Count > 0;

    /// <summary>True when at least one window is currently driven by live CSQC <c>camera_transform</c> data.</summary>
    public bool HasActiveDynamicWindows { get; private set; }

    /// <summary>Total number of QuakeC <c>camera_transform</c> invocations executed (0 on static fast path).</summary>
    public long CameraTransformCalls { get; private set; }

    /// <summary>Live or static camera pose for inline model <paramref name="model"/>, or null if inactive.</summary>
    public WarpzoneCamera.Pose? GetCameraPose(int model) =>
        _camerasByModel.TryGetValue(model, out CameraEntry? entry)
            ? (entry.DynamicActive ? entry.LivePose : entry.StaticPose)
            : _cameras.GetValueOrDefault(model);

    /// <summary>Conservative world-space AABB for inline model <paramref name="model"/> (accounting for motion).</summary>
    public bool TryGetWorldBounds(int model, out Vector3 mins, out Vector3 maxs)
    {
        if (_zonesByModel.TryGetValue(model, out ZoneEntry? ze))
        {
            ComputeWorldBounds(ze.ModelMins, ze.ModelMaxs, ze.Zone.Trigger?.Origin ?? Vector3.Zero, ze.Zone.Trigger?.Angles ?? Vector3.Zero, out mins, out maxs);
            return true;
        }
        if (_camerasByModel.TryGetValue(model, out CameraEntry? ce))
        {
            ComputeWorldBounds(ce.ModelMins, ce.ModelMaxs, ce.LastOrigin, ce.LastAngles, out mins, out maxs);
            return true;
        }
        mins = maxs = Vector3.Zero;
        return false;
    }

    /// <summary>
    /// Fast check for whether <see cref="SyncFromCsqc"/> needs to run this frame. Returns false on purely static
    /// maps once bound, keeping static warpzones completely off the QuakeC VM and out of dynamic profiler scopes.
    /// </summary>
    public bool NeedsSync(CsqcHost host, ReadOnlySpan<SubmittedWindow> submitted)
    {
        if (HasDynamicWindows || HasActiveDynamicWindows) return true;
        long serial = host.CameraTransformSerial;
        for (int i = 0; i < submitted.Length; i++)
        {
            ref readonly SubmittedWindow w = ref submitted[i];
            if (_zonesByModel.TryGetValue(w.Model, out ZoneEntry? ze))
            {
                if (!ze.Bound) return true;
                if (w.Origin != ze.LastOrigin || w.Angles != ze.LastAngles
                    || serial != ze.SyncedSerial || w.Edict != ze.LastEdict || w.CameraTransform != ze.LastCameraTransform)
                    return true;
            }
            else if (_camerasByModel.TryGetValue(w.Model, out CameraEntry? ce))
            {
                if (!ce.Bound) return true;
                if (w.Origin != ce.LastOrigin || w.Angles != ce.LastAngles
                    || serial != ce.SyncedSerial || w.Edict != ce.LastEdict || w.CameraTransform != ce.LastCameraTransform)
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Updates dynamic, moved, or reconnected warpzones and cameras from CSQC entities' <c>.camera_transform</c>
    /// callbacks. Static warpzones on non-reconnect maps that have not moved or been re-updated skip VM calls
    /// entirely. Returns true if any warpzone transform or camera pose changed.
    /// </summary>
    public bool SyncFromCsqc(CsqcHost host, ReadOnlySpan<SubmittedWindow> submitted, Func<int, bool>? isVisible = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (!Any) return false;
        if (submitted.IsEmpty && !HasActiveDynamicWindows) return false;

        int gen = ++_syncGen;
        long serial = host.CameraTransformSerial;
        bool anyChanged = false;

        for (int i = 0; i < submitted.Length; i++)
        {
            ref readonly SubmittedWindow w = ref submitted[i];
            if (w.CameraTransform == 0) continue;

            if (_zonesByModel.TryGetValue(w.Model, out ZoneEntry? ze))
            {
                ze.SeenGen = gen;
                if (SyncZone(host, ze, in w, serial, isVisible)) anyChanged = true;
            }
            else if (_camerasByModel.TryGetValue(w.Model, out CameraEntry? ce))
            {
                ce.SeenGen = gen;
                if (SyncCamera(host, ce, in w, serial, isVisible)) anyChanged = true;
            }
        }

        // Any dynamic window that CSQC stopped submitting reverts cleanly to unlinked/placeholder.
        bool anyActive = false;
        foreach (ZoneEntry ze in _zonesByModel.Values)
        {
            if (ze.DynamicActive && ze.SeenGen != gen)
            {
                if (ze.Zone.Transform.Valid) anyChanged = true;
                ze.Zone.Transform = default;
                ze.DynamicActive = false;
                ze.Bound = false;
            }
            if (ze.DynamicActive) anyActive = true;
        }
        foreach (CameraEntry ce in _camerasByModel.Values)
        {
            if (ce.DynamicActive && ce.SeenGen != gen)
            {
                if (ce.LivePose is not null) anyChanged = true;
                ce.LivePose = null;
                if (ce.StaticPose is { } sp) _cameras[ce.Model] = sp;
                else _cameras.Remove(ce.Model);
                ce.DynamicActive = false;
                ce.Bound = false;
            }
            if (ce.DynamicActive) anyActive = true;
        }
        HasActiveDynamicWindows = anyActive;
        return anyChanged;
    }

    private bool SyncZone(CsqcHost host, ZoneEntry ze, in SubmittedWindow w, long serial, Func<int, bool>? isVisible)
    {
        bool moved = w.Origin != ze.LastOrigin || w.Angles != ze.LastAngles;
        bool serialChanged = ze.Bound && serial != ze.SyncedSerial;
        bool fnChanged = ze.Bound && (w.Edict != ze.LastEdict || w.CameraTransform != ze.LastCameraTransform);

        // Static fast path: a statically-linked pair on a non-reconnect map that has not moved or received a
        // mid-match entity update already has its exact BSP transform -> zero QuakeC VM calls.
        if (!ze.IsDynamic && !ze.DynamicActive && !moved && !serialChanged && !fnChanged && ze.Zone.Linked)
        {
            if (!ze.Bound)
            {
                ze.Bound = true;
                ze.LastEdict = w.Edict;
                ze.LastOrigin = w.Origin;
                ze.LastAngles = w.Angles;
                ze.LastCameraTransform = w.CameraTransform;
                ze.SyncedSerial = serial;
            }
            return false;
        }

        // Keep the trigger pose up to date even if visibility skips camera_transform this frame, so PortalRenderer's
        // moving surface transform and world AABB stay current.
        if (ze.Zone.Trigger is { } brush && (brush.Origin != w.Origin || brush.Angles != w.Angles))
        {
            brush.Origin = w.Origin;
            brush.Angles = w.Angles;
            ComputeWorldBounds(ze.ModelMins, ze.ModelMaxs, w.Origin, w.Angles, out brush.AbsMin, out brush.AbsMax);
        }

        if (isVisible is not null && ze.Zone.Linked && !moved && !serialChanged && !fnChanged && !isVisible(w.Model))
            return false;

        TransformPlane(ze.LocalOrigin, ze.LocalForward, ze.LocalUp, w.Origin, w.Angles,
            out Vector3 inOrigin, out Vector3 inFwd, out Vector3 inUp);
        Vector3 inAngles = QMath.FixedVecToAngles2(inFwd, inUp);

        CameraTransformCalls++;
        bool ok = host.TryCameraTransform(w.Edict, ToQc(inOrigin), ToQc(inAngles), out CsqcHost.CameraTransformResult res);

        ze.Bound = true;
        ze.DynamicActive = true;
        ze.LastEdict = w.Edict;
        ze.LastOrigin = w.Origin;
        ze.LastAngles = w.Angles;
        ze.LastCameraTransform = w.CameraTransform;
        ze.SyncedSerial = serial;

        WarpzoneTransform next = default;
        Vector3 nextOutOrigin = default, nextOutAngles = default;
        if (ok)
        {
            Vector3 outOrigin = FromQc(res.Origin);
            Vector3 resFwd = FromQc(res.Forward);
            Vector3 resUp = FromQc(res.Up);
            if (resFwd.LengthSquared() > 0.25f && resUp.LengthSquared() > 0.25f)
            {
                Vector3 fwdNorm = Vector3.Normalize(resFwd);
                Vector3 upNorm = Vector3.Normalize(resUp);
                bool identity = Vector3.DistanceSquared(outOrigin, inOrigin) < 1e-4f
                    && Vector3.Dot(fwdNorm, inFwd) > 0.9999f
                    && Vector3.Dot(upNorm, inUp) > 0.9999f;
                if (!identity)
                {
                    // WarpZone_camera_transform maps IN basis to 180-deg-flipped OUT basis:
                    // R * inFwd = -outFwd, R * inRight = -outRight, R * inUp = +outUp.
                    Vector3 outFwd = -fwdNorm;
                    Vector3 outUp = upNorm;
                    nextOutOrigin = outOrigin;
                    nextOutAngles = QMath.FixedVecToAngles2(outFwd, outUp);
                    next = new WarpzoneTransform(inOrigin, inAngles, nextOutOrigin, nextOutAngles);
                }
            }
        }

        if (next.Matches(ze.Zone.Transform)) return false;
        ze.Zone.InOrigin = inOrigin;
        ze.Zone.InAngles = inAngles;
        ze.Zone.OutOrigin = nextOutOrigin;
        ze.Zone.OutAngles = nextOutAngles;
        ze.Zone.Transform = next;
        return true;
    }

    private bool SyncCamera(CsqcHost host, CameraEntry ce, in SubmittedWindow w, long serial, Func<int, bool>? isVisible)
    {
        bool moved = w.Origin != ce.LastOrigin || w.Angles != ce.LastAngles;
        bool serialChanged = ce.Bound && serial != ce.SyncedSerial;
        bool fnChanged = ce.Bound && (w.Edict != ce.LastEdict || w.CameraTransform != ce.LastCameraTransform);

        if (!ce.IsDynamic && !ce.DynamicActive && !moved && !serialChanged && !fnChanged && ce.StaticPose is not null)
        {
            if (!ce.Bound)
            {
                ce.Bound = true;
                ce.LastEdict = w.Edict;
                ce.LastOrigin = w.Origin;
                ce.LastAngles = w.Angles;
                ce.LastCameraTransform = w.CameraTransform;
                ce.SyncedSerial = serial;
            }
            return false;
        }

        if (isVisible is not null && ce.LivePose is not null && !moved && !serialChanged && !fnChanged && !isVisible(w.Model))
            return false;

        Vector3 probeOrigin = w.Origin + 0.5f * (ce.ModelMins + ce.ModelMaxs);
        Vector3 probeAngles = Vector3.Zero;
        QMath.AngleVectors(probeAngles, out Vector3 probeFwd, out _, out Vector3 probeUp);

        CameraTransformCalls++;
        bool ok = host.TryCameraTransform(w.Edict, ToQc(probeOrigin), ToQc(probeAngles), out CsqcHost.CameraTransformResult res);
        if (ok && IsIdentityResult(in res, probeOrigin, probeFwd, probeUp))
        {
            // Distinguish a disabled/faded camera (returns its input unchanged) from a live camera positioned
            // right at probeOrigin by probing a shifted point.
            Vector3 shifted = probeOrigin + new Vector3(1f, 0f, 0f);
            CameraTransformCalls++;
            ok = host.TryCameraTransform(w.Edict, ToQc(shifted), ToQc(probeAngles), out res)
                && !IsIdentityResult(in res, shifted, probeFwd, probeUp);
        }

        ce.Bound = true;
        ce.DynamicActive = true;
        ce.LastEdict = w.Edict;
        ce.LastOrigin = w.Origin;
        ce.LastAngles = w.Angles;
        ce.LastCameraTransform = w.CameraTransform;
        ce.SyncedSerial = serial;

        WarpzoneCamera.Pose? nextPose = null;
        if (ok)
        {
            Vector3 outOrigin = FromQc(res.Origin);
            Vector3 resFwd = FromQc(res.Forward);
            Vector3 resUp = FromQc(res.Up);
            if (resFwd.LengthSquared() > 0.25f && resUp.LengthSquared() > 0.25f)
            {
                Vector3 outAngles = QMath.FixedVecToAngles2(Vector3.Normalize(resFwd), Vector3.Normalize(resUp));
                nextPose = new WarpzoneCamera.Pose(outOrigin, outAngles);
            }
        }

        bool changed = !Equals(ce.LivePose, nextPose);
        ce.LivePose = nextPose;
        if (nextPose is not null) _cameras[ce.Model] = nextPose;
        else _cameras.Remove(ce.Model);
        return changed;
    }

    private static bool IsIdentityResult(in CsqcHost.CameraTransformResult res, Vector3 probeOrigin, Vector3 probeFwd, Vector3 probeUp)
    {
        Vector3 outOrigin = FromQc(res.Origin);
        Vector3 resFwd = FromQc(res.Forward);
        Vector3 resUp = FromQc(res.Up);
        if (resFwd.LengthSquared() <= 0.25f || resUp.LengthSquared() <= 0.25f) return true;
        return Vector3.DistanceSquared(outOrigin, probeOrigin) < 1e-4f
            && Vector3.Dot(Vector3.Normalize(resFwd), probeFwd) > 0.9999f
            && Vector3.Dot(Vector3.Normalize(resUp), probeUp) > 0.9999f;
    }

    /// <summary>The game mode is not known while a level loads, so no entity is left out for its mode.</summary>
    public static LegacyWarpzones From(BspData bsp)
    {
        ArgumentNullException.ThrowIfNull(bsp);
        // The entities in use, for the screens as well: the level's meshes are sorted by the same list.
        WarpzoneMap map = WarpzoneMap.From(bsp) with { EmbeddedEntities = bsp.Entities };
        WarpzoneManager zones = new();
        SurfaceService? surfaces = null;
        if (map.HasWarpzones)
        {
            ModelService models = new();
            BspSurfaceBuilder.BuildAndAttach(bsp, models);
            surfaces = new SurfaceService(models);
            zones = BspWarpzoneViews.StaticZones(map, null, surfaces);
        }

        Dictionary<int, WarpzoneCamera.Pose> cameras = BspWarpzoneViews.StaticCameras(map, null);
        HashSet<int> windows = new();
        HashSet<int> dynamicWindows = new();
        HashSet<int> cameraModels = new();
        Dictionary<int, ZoneEntry> zonesByModel = new();
        Dictionary<int, CameraEntry> camerasByModel = new();

        bool mapHasReconnect = map.Entities.Any(e => Field(e, "classname")
            is "trigger_warpzone_reconnect" or "target_warpzone_reconnect");

        // Index statically-linked warpzones first (fast path: zero VM calls unless reconnectable or moved).
        foreach (Warpzone zone in zones.Zones)
        {
            if (zone.Trigger is not { } brush || !BspWarpzoneViews.TryInlineModel(brush.Model, out int model)
                || !map.Bounds.TryGetValue(model, out var bounds))
                continue;
            QMath.AngleVectors(zone.InAngles, out Vector3 inFwd, out _, out Vector3 inUp);
            InvertBrushTransform(zone.InOrigin, inFwd, inUp, brush.Origin, brush.Angles,
                out Vector3 localOrigin, out Vector3 localFwd, out Vector3 localUp);
            bool isDynamic = mapHasReconnect || !zone.Linked || !zone.Transform.Valid;
            zonesByModel[model] = new ZoneEntry
            {
                Zone = zone,
                LocalOrigin = localOrigin,
                LocalForward = localFwd,
                LocalUp = localUp,
                ModelMins = bounds.Mins,
                ModelMaxs = bounds.Maxs,
                InitialOrigin = brush.Origin,
                InitialAngles = brush.Angles,
                LastOrigin = brush.Origin,
                LastAngles = brush.Angles,
                IsDynamic = isDynamic,
            };
            windows.Add(model);
            if (isDynamic) dynamicWindows.Add(model);
        }

        // Register moving (spawnflags & 1), ambiguous, or initially unlinked trigger_warpzone brushes so
        // MapLoader puts their surfaces under "Portals" and CSQC camera_transform can drive them live.
        if (map.HasWarpzones)
        {
            var targetsByName = map.Entities.ToLookup(e => Field(e, "targetname"), StringComparer.Ordinal);
            var positions = map.Entities
                .Where(e => Field(e, "classname") is "trigger_warpzone_position" or "misc_warpzone_position")
                .ToLookup(e => Field(e, "target"), StringComparer.Ordinal);

            foreach (var entity in map.Entities)
            {
                if (Field(entity, "classname") != "trigger_warpzone"
                    || !BspWarpzoneViews.TryInlineModel(Field(entity, "model"), out int model)
                    || zonesByModel.ContainsKey(model)
                    || !map.Bounds.TryGetValue(model, out var bounds))
                    continue;

                Entity brush = ReadEntity(entity);
                brush.Mins = Vector(entity, "mins");
                brush.Maxs = Vector(entity, "maxs");
                if (brush.Mins == Vector3.Zero && brush.Maxs == Vector3.Zero)
                    (brush.Mins, brush.Maxs) = (bounds.Mins, bounds.Maxs);
                float scale = Number(Field(entity, "scale"));
                if (scale == 0f) scale = Number(Field(entity, "modelscale"));
                if (scale != 0f && float.IsFinite(scale))
                {
                    brush.Mins *= scale;
                    brush.Maxs *= scale;
                }
                brush.AbsMin = brush.Origin + brush.Mins;
                brush.AbsMax = brush.Origin + brush.Maxs;

                string name = Field(entity, "targetname");
                string target = Field(entity, "target");
                string explicitTarget = Field(entity, "killtarget");
                var aim = (explicitTarget.Length > 0 ? targetsByName[explicitTarget].FirstOrDefault() : null)
                    ?? positions[name].FirstOrDefault();

                Vector3 origin = Vector3.Zero, angles = Vector3.Zero;
                bool valid = false;
                if (surfaces is not null)
                    (origin, angles, valid) = zones.DerivePlaneFromBrush(brush, aim is null ? null : ReadEntity(aim), surfaces);
                if (!valid || !BspWarpzoneViews.IsFinite(origin) || !BspWarpzoneViews.IsFinite(angles))
                {
                    origin = brush.Origin == Vector3.Zero ? 0.5f * (brush.Mins + brush.Maxs) : brush.Origin;
                    angles = brush.Angles;
                }

                Warpzone wz = new()
                {
                    InOrigin = origin,
                    InAngles = angles,
                    Trigger = brush,
                    TargetName = name,
                    Target = target,
                    Moving = IsMoving(entity),
                };
                zones.Add(wz);

                QMath.AngleVectors(angles, out Vector3 inFwd, out _, out Vector3 inUp);
                InvertBrushTransform(origin, inFwd, inUp, brush.Origin, brush.Angles,
                    out Vector3 localOrigin, out Vector3 localFwd, out Vector3 localUp);

                zonesByModel[model] = new ZoneEntry
                {
                    Zone = wz,
                    LocalOrigin = localOrigin,
                    LocalForward = localFwd,
                    LocalUp = localUp,
                    ModelMins = brush.Mins,
                    ModelMaxs = brush.Maxs,
                    InitialOrigin = brush.Origin,
                    InitialAngles = brush.Angles,
                    LastOrigin = brush.Origin,
                    LastAngles = brush.Angles,
                    IsDynamic = true,
                };
                windows.Add(model);
                dynamicWindows.Add(model);
            }
        }

        // Register both static and dynamic/moving/untargeted func_camera / func_warpzone_camera screens.
        foreach (var entity in map.EmbeddedEntities)
        {
            if (Field(entity, "classname") is not ("func_camera" or "func_warpzone_camera")
                || !BspWarpzoneViews.TryInlineModel(Field(entity, "model"), out int model)
                || !map.Bounds.TryGetValue(model, out var bounds)
                || camerasByModel.ContainsKey(model))
                continue;

            cameras.TryGetValue(model, out WarpzoneCamera.Pose? staticPose);
            bool isDynamic = mapHasReconnect || IsMoving(entity) || staticPose is null;
            Vector3 initOrigin = Vector(entity, "origin");
            Vector3 initAngles = Angles(entity);
            camerasByModel[model] = new CameraEntry
            {
                Model = model,
                ModelMins = bounds.Mins,
                ModelMaxs = bounds.Maxs,
                InitialOrigin = initOrigin,
                InitialAngles = initAngles,
                LastOrigin = initOrigin,
                LastAngles = initAngles,
                StaticPose = staticPose,
                IsDynamic = isDynamic,
            };
            cameraModels.Add(model);
            windows.Add(model);
            if (isDynamic) dynamicWindows.Add(model);
        }

        return new LegacyWarpzones(zones, cameras, zonesByModel, camerasByModel, windows, dynamicWindows, cameraModels);
    }

    /// <summary>The inline models an entity shows by itself: every one that is not a window.</summary>
    public HashSet<int> EntityModels(int modelCount)
    {
        HashSet<int> models = new();
        for (int i = 1; i < modelCount; i++)
            if (!_windowModels.Contains(i)) models.Add(i);
        return models;
    }

    // ---- brush coordinate helpers (matching SurfaceService / Quake Matrix4x4_CreateFromQuakeEntity) --------

    private static void InvertBrushTransform(
        Vector3 worldOrigin, Vector3 worldFwd, Vector3 worldUp,
        Vector3 entityOrigin, Vector3 entityAngles,
        out Vector3 localOrigin, out Vector3 localFwd, out Vector3 localUp)
    {
        if (entityOrigin == Vector3.Zero && entityAngles == Vector3.Zero)
        {
            localOrigin = worldOrigin;
            localFwd = worldFwd;
            localUp = worldUp;
            return;
        }
        QMath.AngleVectors(entityAngles, out Vector3 ef, out Vector3 er, out Vector3 eu);
        Vector3 el = -er;
        Vector3 d = worldOrigin - entityOrigin;
        localOrigin = new Vector3(Vector3.Dot(d, ef), Vector3.Dot(d, el), Vector3.Dot(d, eu));
        localFwd = QMath.Normalize(new Vector3(Vector3.Dot(worldFwd, ef), Vector3.Dot(worldFwd, el), Vector3.Dot(worldFwd, eu)));
        localUp = QMath.Normalize(new Vector3(Vector3.Dot(worldUp, ef), Vector3.Dot(worldUp, el), Vector3.Dot(worldUp, eu)));
    }

    private static void TransformPlane(
        Vector3 localOrigin, Vector3 localFwd, Vector3 localUp,
        Vector3 entityOrigin, Vector3 entityAngles,
        out Vector3 worldOrigin, out Vector3 worldFwd, out Vector3 worldUp)
    {
        if (entityOrigin == Vector3.Zero && entityAngles == Vector3.Zero)
        {
            worldOrigin = localOrigin;
            worldFwd = localFwd;
            worldUp = localUp;
            return;
        }
        QMath.AngleVectors(entityAngles, out Vector3 ef, out Vector3 er, out Vector3 eu);
        Vector3 el = -er;
        worldOrigin = entityOrigin + ef * localOrigin.X + el * localOrigin.Y + eu * localOrigin.Z;
        worldFwd = QMath.Normalize(ef * localFwd.X + el * localFwd.Y + eu * localFwd.Z);
        worldUp = QMath.Normalize(ef * localUp.X + el * localUp.Y + eu * localUp.Z);
    }

    private static void ComputeWorldBounds(Vector3 localMins, Vector3 localMaxs, Vector3 origin, Vector3 angles,
        out Vector3 absMin, out Vector3 absMax)
    {
        if (angles == Vector3.Zero)
        {
            absMin = origin + localMins;
            absMax = origin + localMaxs;
            return;
        }
        QMath.AngleVectors(angles, out Vector3 ef, out Vector3 er, out Vector3 eu);
        Vector3 el = -er;
        Vector3 center = 0.5f * (localMins + localMaxs);
        Vector3 half = 0.5f * (localMaxs - localMins);
        Vector3 wc = origin + ef * center.X + el * center.Y + eu * center.Z;
        Vector3 ext = Vector3.Abs(ef) * half.X + Vector3.Abs(el) * half.Y + Vector3.Abs(eu) * half.Z;
        absMin = wc - ext;
        absMax = wc + ext;
    }

    private static QcVector ToQc(Vector3 v) => new(v.X, v.Y, v.Z);
    private static Vector3 FromQc(QcVector v) => new(v.X, v.Y, v.Z);

    private static Entity ReadEntity(IReadOnlyDictionary<string, string> entity) => new()
    {
        Model = Field(entity, "model"), Origin = Vector(entity, "origin"), Angles = Angles(entity),
    };

    private static bool IsMoving(IReadOnlyDictionary<string, string> entity) =>
        int.TryParse(Field(entity, "spawnflags"), out int flags) && (flags & 1) != 0;

    private static string Field(IReadOnlyDictionary<string, string> entity, string key) =>
        entity.TryGetValue(key, out string? field) ? field : "";

    private static Vector3 Angles(IReadOnlyDictionary<string, string> entity)
    {
        Vector3 angles = Vector(entity, "angles");
        return angles == Vector3.Zero ? new Vector3(0f, Number(Field(entity, "angle")), 0f) : angles;
    }

    private static Vector3 Vector(IReadOnlyDictionary<string, string> entity, string key)
    {
        string[] parts = Field(entity, key).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length < 3 ? Vector3.Zero : new Vector3(Number(parts[0]), Number(parts[1]), Number(parts[2]));
    }

    private static float Number(string value) =>
        float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float result) ? result : 0f;
}

/// <summary>
/// The clusters behind the windows on screen. An entity in the far room is out of sight from where the player
/// stands, and is drawn only if the room behind the window is asked as well.
/// </summary>
public sealed class LegacyExitClusters
{
    private readonly List<int> _clusters = new(), _next = new();

    public int Count => _clusters.Count;

    /// <summary>Takes this frame's exit viewpoints; true if the set of clusters changed.</summary>
    public bool Update(BspPvs? pvs, IReadOnlyList<Vector3> exits)
    {
        _next.Clear();
        if (pvs is not null)
            for (int i = 0; i < exits.Count; i++)
            {
                int cluster = pvs.LeafCluster(pvs.FindLeaf(exits[i]));
                if (cluster >= 0 && !_next.Contains(cluster)) _next.Add(cluster);
            }
        bool changed = _next.Count != _clusters.Count;
        for (int i = 0; i < _next.Count && !changed; i++) changed = _next[i] != _clusters[i];
        if (!changed) return false;
        _clusters.Clear();
        _clusters.AddRange(_next);
        return true;
    }

    /// <summary>True if any part of the box can be seen from behind a window on screen.</summary>
    public bool Sees(BspPvs pvs, Vector3 boxMin, Vector3 boxMax)
    {
        for (int i = 0; i < _clusters.Count; i++)
            if (pvs.BoxAnyClusterVisibleFrom(_clusters[i], boxMin, boxMax)) return true;
        return false;
    }
}
