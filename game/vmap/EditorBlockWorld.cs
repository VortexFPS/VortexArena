using Godot;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Loaders;
using NVec2 = System.Numerics.Vector2;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Vmap;

/// <summary>
/// Godot <see cref="Node3D"/> renderer for a <see cref="VmapDocument"/>'s sparse 16x16x16 chunked block layer
/// (<see cref="VmapDocument.Blocks"/>, backlog K2 &amp; K3).
///
/// Holds one <see cref="MeshInstance3D"/> per non-empty chunk inside a typed dictionary (zero XG0001
/// string-path lookups) and has NO <c>_Process</c> override: <see cref="SyncDirtyChunks"/> is driven directly
/// from <c>NetGame.RefreshEditorWorld</c> only when <see cref="VmapBlockLayer.BlockVersion"/> advances,
/// rebuilding ONLY the touched chunk(s) in microseconds without ever triggering a brush world rebuild.
/// </summary>
public sealed partial class EditorBlockWorld : Node3D
{
    private sealed class ChunkVisual
    {
        public required MeshInstance3D Node { get; init; }
        public uint MeshVersion { get; set; }
    }

    private readonly Dictionary<ChunkCoord, ChunkVisual> _chunks = new();
    private int _syncedBlockSize;
    private bool _syncedLit;
    private bool _syncedUnbakedFallback;
    private float _syncedUnbakedAmbientFloor = VmapMapBuilder.DefaultUnbakedAmbientFloor;
    private bool _initialized;

    /// <summary>Number of non-empty chunk <see cref="MeshInstance3D"/> nodes currently attached.</summary>
    public int ChunkNodeCount => _chunks.Count;

    /// <summary>True when at least one dynamic block chunk mesh exists on Layer 1.</summary>
    public bool HasChunks => _chunks.Count > 0;

    /// <summary>How many chunk meshes were rebuilt or removed by the most recent sync call (diagnostics).</summary>
    public int LastRebuiltChunkCount { get; private set; }

    /// <summary>Detach and free every chunk mesh node and reset sync tracking.</summary>
    public void Clear()
    {
        foreach (ChunkVisual visual in _chunks.Values)
        {
            if (GodotObject.IsInstanceValid(visual.Node))
            {
                if (visual.Node.GetParent() == this)
                    RemoveChild(visual.Node);
                visual.Node.QueueFree();
            }
        }
        _chunks.Clear();
        _initialized = false;
        LastRebuiltChunkCount = 0;
    }

    /// <summary>
    /// Rebuild every occupied chunk in <paramref name="layer"/> from scratch (used for initial load,
    /// P5 normal <c>.vmap</c> boot, document swap, block-size change, or lighting mode toggle).
    /// </summary>
    public int SyncAll(
        VmapBlockLayer layer,
        AssetSystem assets,
        bool lit,
        bool unbakedAmbientFallback = false,
        float unbakedAmbientFloor = VmapMapBuilder.DefaultUnbakedAmbientFloor)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(assets);

        Clear();
        _syncedBlockSize = layer.BlockSize;
        _syncedLit = lit;
        _syncedUnbakedFallback = !lit && unbakedAmbientFallback;
        _syncedUnbakedAmbientFloor = float.IsFinite(unbakedAmbientFloor)
            ? Math.Clamp(unbakedAmbientFloor, 0.15f, 1.5f)
            : VmapMapBuilder.DefaultUnbakedAmbientFloor;
        _initialized = true;

        if (layer.TotalBlockCount == 0 || layer.Chunks.Count == 0)
        {
            LastRebuiltChunkCount = 0;
            return 0;
        }

        var sortedCoords = new List<ChunkCoord>(layer.Chunks.Keys);
        sortedCoords.Sort();

        int rebuilt = 0;
        for (int i = 0; i < sortedCoords.Count; i++)
        {
            ChunkCoord coord = sortedCoords[i];
            if (RebuildChunkNode(layer, coord, assets, lit, _syncedUnbakedFallback, _syncedUnbakedAmbientFloor))
                rebuilt++;
        }

        layer.ClearDirtyChunks();
        LastRebuiltChunkCount = rebuilt;
        return rebuilt;
    }

    /// <summary>
    /// Incrementally rebuild ONLY the dirty or version-changed chunks of <paramref name="layer"/> in
    /// microseconds, removing chunks that became empty and reusing existing <see cref="MeshInstance3D"/>
    /// nodes for mutated chunks (backlog K2).
    /// </summary>
    public int SyncDirtyChunks(
        VmapBlockLayer layer,
        AssetSystem assets,
        bool lit,
        bool unbakedAmbientFallback = false,
        float unbakedAmbientFloor = VmapMapBuilder.DefaultUnbakedAmbientFloor)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(assets);

        bool useFallback = !lit && unbakedAmbientFallback;
        float floor = float.IsFinite(unbakedAmbientFloor)
            ? Math.Clamp(unbakedAmbientFloor, 0.15f, 1.5f)
            : VmapMapBuilder.DefaultUnbakedAmbientFloor;
        if (!_initialized || _syncedBlockSize != layer.BlockSize || _syncedLit != lit
            || _syncedUnbakedFallback != useFallback
            || MathF.Abs(_syncedUnbakedAmbientFloor - floor) > 1e-4f)
            return SyncAll(layer, assets, lit, useFallback, floor);

        int rebuilt = 0;

        // 1. Collect explicit dirty chunks plus any chunk whose MeshVersion moved or disappeared.
        HashSet<ChunkCoord> work = layer.DirtyChunks.Count > 0
            ? new HashSet<ChunkCoord>(layer.DirtyChunks)
            : new HashSet<ChunkCoord>();

        foreach (KeyValuePair<ChunkCoord, ChunkVisual> kv in _chunks)
        {
            if (!layer.TryGetChunk(kv.Key, out VmapBlockChunk? live) || live.IsEmpty)
            {
                work.Add(kv.Key);
            }
            else if (live.MeshVersion != kv.Value.MeshVersion)
            {
                work.Add(kv.Key);
            }
        }

        foreach (KeyValuePair<ChunkCoord, VmapBlockChunk> kv in layer.Chunks)
        {
            if (kv.Value.IsEmpty)
                continue;
            if (!_chunks.TryGetValue(kv.Key, out ChunkVisual? existing) || existing.MeshVersion != kv.Value.MeshVersion)
                work.Add(kv.Key);
        }

        if (work.Count > 0)
        {
            var ordered = new List<ChunkCoord>(work);
            ordered.Sort();
            for (int i = 0; i < ordered.Count; i++)
            {
                if (RebuildChunkNode(layer, ordered[i], assets, lit, useFallback, floor))
                    rebuilt++;
            }
        }

        layer.ClearDirtyChunks();
        LastRebuiltChunkCount = rebuilt;
        return rebuilt;
    }

    private bool RebuildChunkNode(
        VmapBlockLayer layer,
        ChunkCoord coord,
        AssetSystem assets,
        bool lit,
        bool unbakedAmbientFallback,
        float unbakedAmbientFloor)
    {
        if (!layer.TryGetChunk(coord, out VmapBlockChunk? chunk) || chunk.IsEmpty)
            return RemoveChunkNode(coord);

        VmapBlockChunkMesh chunkMesh = VmapBlockMesher.MeshChunk(layer, coord);
        if (chunkMesh.IsEmpty)
            return RemoveChunkNode(coord);

        var arrayMesh = new ArrayMesh();
        var materials = new List<Material>(chunkMesh.Surfaces.Count);

        for (int s = 0; s < chunkMesh.Surfaces.Count; s++)
        {
            VmapSurface surface = chunkMesh.Surfaces[s];
            if (surface.Indices.Count == 0)
                continue;

            PackSurface(arrayMesh, surface);
            materials.Add(VmapMapBuilder.ResolveBlockMaterial(
                assets, surface.Material, lit, unbakedAmbientFallback, unbakedAmbientFloor));
        }

        if (arrayMesh.GetSurfaceCount() == 0)
            return RemoveChunkNode(coord);

        if (_chunks.TryGetValue(coord, out ChunkVisual? existing) && GodotObject.IsInstanceValid(existing.Node))
        {
            existing.Node.Mesh = arrayMesh;
            for (int s = 0; s < materials.Count; s++)
                existing.Node.SetSurfaceOverrideMaterial(s, materials[s]);
            existing.MeshVersion = chunk.MeshVersion;
            return true;
        }

        var instance = new MeshInstance3D
        {
            Name = $"BlockChunk_{coord.Cx}_{coord.Cy}_{coord.Cz}",
            Mesh = arrayMesh,
            GIMode = GeometryInstance3D.GIModeEnum.Static,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.DoubleSided,
            // Layer 1 so live editor lights and the sun always illuminate dynamically placed blocks.
            Layers = 1u,
        };
        for (int s = 0; s < materials.Count; s++)
            instance.SetSurfaceOverrideMaterial(s, materials[s]);

        AddChild(instance);
        _chunks[coord] = new ChunkVisual { Node = instance, MeshVersion = chunk.MeshVersion };
        return true;
    }

    private bool RemoveChunkNode(ChunkCoord coord)
    {
        if (!_chunks.Remove(coord, out ChunkVisual? existing))
            return false;

        if (GodotObject.IsInstanceValid(existing.Node))
        {
            if (existing.Node.GetParent() == this)
                RemoveChild(existing.Node);
            existing.Node.QueueFree();
        }
        return true;
    }

    private static void PackSurface(ArrayMesh mesh, VmapSurface surface)
    {
        int vertCount = surface.Positions.Count;
        var positions = new Vector3[vertCount];
        var normals = new Vector3[vertCount];
        var uvs = new Vector2[vertCount];

        for (int i = 0; i < vertCount; i++)
        {
            positions[i] = Coords.ToGodot(surface.Positions[i]);
            normals[i] = Coords.ToGodot(surface.Normals[i]);
            NVec2 uv = surface.Uvs[i];
            uvs[i] = new Vector2(uv.X, uv.Y);
        }

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = positions;
        arrays[(int)Mesh.ArrayType.Normal] = normals;
        arrays[(int)Mesh.ArrayType.TexUV] = uvs;
        arrays[(int)Mesh.ArrayType.Index] = surface.Indices.ToArray();

        mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays);
    }
}
