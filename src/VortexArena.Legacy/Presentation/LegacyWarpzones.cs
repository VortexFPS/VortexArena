using System.Numerics;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Bsp;

namespace VortexArena.Legacy.Presentation;

/// <summary>
/// The warpzones and monitors of a level joined in legacy mode, worked out from the map file: which window
/// shows which place. DarkPlaces asks the client program for every window's transform (the entity's
/// <c>camera_transform</c>) and draws the view behind it itself; here <c>PortalRenderer</c> draws it, and it
/// needs the pairs. A zone that moves, or whose partner is ambiguous, is not in the list and keeps the plain
/// material of its shader.
/// </summary>
public sealed class LegacyWarpzones
{
    private LegacyWarpzones(WarpzoneManager zones, IReadOnlyDictionary<int, WarpzoneCamera.Pose> cameras, IReadOnlySet<int> windowModels)
    {
        Zones = zones;
        Cameras = cameras;
        WindowModels = windowModels;
    }

    /// <summary>The linked warpzones.</summary>
    public WarpzoneManager Zones { get; }

    /// <summary>What each fixed camera's screen shows, by the inline model that carries the screen.</summary>
    public IReadOnlyDictionary<int, WarpzoneCamera.Pose> Cameras { get; }

    /// <summary>
    /// The inline models (N in "*N") that are windows with a view behind them. They are built with the level, where
    /// the renderer finds them, and not again for the entity that submits them.
    /// </summary>
    public IReadOnlySet<int> WindowModels { get; }

    public bool Any => WindowModels.Count > 0;

    /// <summary>The game mode is not known while a level loads, so no entity is left out for its mode.</summary>
    public static LegacyWarpzones From(BspData bsp)
    {
        ArgumentNullException.ThrowIfNull(bsp);
        // The entities in use, for the screens as well: the level's meshes are sorted by the same list.
        WarpzoneMap map = WarpzoneMap.From(bsp) with { EmbeddedEntities = bsp.Entities };
        WarpzoneManager zones = new();
        if (map.HasWarpzones)
        {
            ModelService models = new();
            BspSurfaceBuilder.BuildAndAttach(bsp, models);
            zones = BspWarpzoneViews.StaticZones(map, null, new SurfaceService(models));
        }
        Dictionary<int, WarpzoneCamera.Pose> cameras = BspWarpzoneViews.StaticCameras(map, null);
        HashSet<int> windows = new(cameras.Keys);
        foreach (Warpzone zone in zones.Zones)
            if (zone.Linked && zone.Transform.Valid && zone.Trigger is { } brush && BspWarpzoneViews.TryInlineModel(brush.Model, out int model))
                windows.Add(model);
        return new LegacyWarpzones(zones, cameras, windows);
    }

    /// <summary>The inline models an entity shows by itself: every one that is not a window.</summary>
    public HashSet<int> EntityModels(int modelCount)
    {
        HashSet<int> models = new();
        for (int i = 1; i < modelCount; i++)
            if (!WindowModels.Contains(i)) models.Add(i);
        return models;
    }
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
