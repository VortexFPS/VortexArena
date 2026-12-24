using VortexArena.Engine.Collision;
using VortexArena.Formats.Vmap;

namespace VortexArena.Game.Vmap;

/// <summary>
/// Collision for the editor's world, built from the DOCUMENT — the piece that makes PLAYTEST honest. Without
/// it, the editor renders the document while the physics still trace the compiled BSP, and the mapper runs
/// through walls they just built and bounces off walls they just deleted.
///
/// This is a thin gametype-filter wrapper over <see cref="VmapCollisionBuilder"/> plus per-chunk incremental
/// block collision synchronization (backlog K2): placing or breaking a block swaps ONLY that 16^3 chunk's
/// collision brushes in place without rebuilding map brushes, patches, or untouched chunks.
/// </summary>
public static class EditorWorldCollision
{
    /// <summary>
    /// Build collision from <paramref name="doc"/>, excluding brushes belonging to submodels in
    /// <paramref name="droppedSubmodels"/> (the gametype-conditional <c>func_wall</c> set).
    /// Includes the document's <see cref="VmapDocument.Blocks"/> layer per chunk.
    /// </summary>
    public static BspCollisionBuilder.Result Build(
        VmapDocument doc, IReadOnlySet<int>? droppedSubmodels)
    {
        ArgumentNullException.ThrowIfNull(doc);
        return VmapCollisionBuilder.Build(doc, droppedSubmodels);
    }

    /// <summary>
    /// Swap ONLY the explicitly named <paramref name="dirtyChunks"/> inside <paramref name="world"/> without
    /// touching static brushes, patches, or any other block chunk (backlog K2). Returns how many chunks updated.
    /// </summary>
    public static int SyncBlockChunks(
        CollisionWorld world,
        VmapBlockLayer blocks,
        IEnumerable<ChunkCoord> dirtyChunks)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentNullException.ThrowIfNull(dirtyChunks);

        float chunkWorldSize = VmapBlockLayer.ChunkSize * (float)blocks.BlockSize;
        int updated = 0;

        foreach (ChunkCoord coord in dirtyChunks)
        {
            List<Brush> brushes = VmapBlockCollision.BuildChunkBrushes(blocks, coord);
            world.SetChunkBrushes(
                coord.Cx, coord.Cy, coord.Cz,
                chunkWorldSize,
                brushes.Count > 0 ? brushes.ToArray() : null);
            updated++;
        }

        return updated;
    }

    /// <summary>
    /// Incrementally synchronize <paramref name="world"/>'s per-chunk block collision against
    /// <paramref name="blocks"/> using per-chunk <see cref="VmapBlockChunk.ChunkVersion"/> tracking.
    /// Rebuilds ONLY chunks whose cells changed, removes emptied chunks, and performs a full block-chunk
    /// swap only when <see cref="VmapBlockLayer.BlockSize"/> changed.
    /// </summary>
    public static int SyncBlockChunks(
        CollisionWorld world,
        VmapBlockLayer blocks,
        Dictionary<ChunkCoord, ulong> syncedChunkVersions,
        ref int syncedBlockSize)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentNullException.ThrowIfNull(syncedChunkVersions);

        float chunkWorldSize = VmapBlockLayer.ChunkSize * (float)blocks.BlockSize;
        int updated = 0;

        if (syncedBlockSize != blocks.BlockSize)
        {
            world.ClearChunkBrushes();
            updated += Math.Max(1, syncedChunkVersions.Count);
            syncedChunkVersions.Clear();
            syncedBlockSize = blocks.BlockSize;
        }

        // Remove chunks that became empty and were pruned from blocks.Chunks.
        List<ChunkCoord>? toRemove = null;
        foreach (ChunkCoord existing in syncedChunkVersions.Keys)
        {
            if (!blocks.Chunks.ContainsKey(existing))
                (toRemove ??= new List<ChunkCoord>(4)).Add(existing);
        }

        if (toRemove is not null)
        {
            for (int i = 0; i < toRemove.Count; i++)
            {
                ChunkCoord coord = toRemove[i];
                world.SetChunkBrushes(coord.Cx, coord.Cy, coord.Cz, chunkWorldSize, null);
                syncedChunkVersions.Remove(coord);
                updated++;
            }
        }

        // Rebuild only chunks whose own (Incarnation, ChunkVersion) stamp advanced (or that are newly occupied).
        foreach (KeyValuePair<ChunkCoord, VmapBlockChunk> kv in blocks.Chunks)
        {
            ChunkCoord coord = kv.Key;
            VmapBlockChunk chunk = kv.Value;
            ulong stamp = chunk.ChunkStamp;
            if (syncedChunkVersions.TryGetValue(coord, out ulong prevStamp) && prevStamp == stamp)
                continue;

            List<Brush> brushes = VmapBlockCollision.BuildChunkBrushes(blocks, coord);
            world.SetChunkBrushes(
                coord.Cx, coord.Cy, coord.Cz,
                chunkWorldSize,
                brushes.Count > 0 ? brushes.ToArray() : null);
            syncedChunkVersions[coord] = stamp;
            updated++;
        }

        return updated;
    }

    /// <summary>Record the current per-chunk stamps after a full <see cref="Build"/> so later incremental syncs skip unchanged chunks.</summary>
    public static void SeedBlockChunkVersions(
        VmapBlockLayer blocks,
        Dictionary<ChunkCoord, ulong> syncedChunkVersions,
        out int syncedBlockSize)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentNullException.ThrowIfNull(syncedChunkVersions);

        syncedChunkVersions.Clear();
        syncedBlockSize = blocks.BlockSize;
        foreach (KeyValuePair<ChunkCoord, VmapBlockChunk> kv in blocks.Chunks)
            syncedChunkVersions[kv.Key] = kv.Value.ChunkStamp;
    }
}
