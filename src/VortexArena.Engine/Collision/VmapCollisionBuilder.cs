using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Vmap;

namespace VortexArena.Engine.Collision;

/// <summary>
/// Builds engine collision from an editable <see cref="VmapDocument"/> — the <c>.vmap</c> counterpart of
/// <see cref="BspCollisionBuilder"/>, producing the identical <see cref="BspCollisionBuilder.Result"/> so the
/// host wires it up exactly the same way (static world + <c>"*N"</c> inline brush models).
///
/// Where the BSP builder reads a precompiled brush lump, this one evaluates the truth planes directly through
/// <see cref="VmapWinding"/>. That is what lets collision refit IMMEDIATELY after a geometry edit, which the
/// editor's PLAYTEST state depends on: the surface you just dragged has to be solid where you see it
/// (design doc §11.4).
///
/// Godot-free, like its BSP sibling, so the headless server and tests can build collision.
/// </summary>
public static class VmapCollisionBuilder
{
    /// <summary>
    /// How far a curved patch's collision hull may sit from the surface the renderer draws, in world units
    /// (backlog B3). Matches <c>BspCollisionBuilder</c>'s tolerance, because a patch should collide the same
    /// way whether it arrived from a compiled map or from the document.
    /// </summary>
    private const float PatchCollisionTolerance = 1.0f;

    /// <inheritdoc cref="BspCollisionBuilder"/>
    /// <summary>The looser tolerance a near-vertical patch gets — same reasoning as the BSP builder's.</summary>
    private const float PatchWallTolerance = 6.0f;

    /// <summary>
    /// Build the static world (brushes not owned by any brush entity) plus one submodel per brush entity.
    /// Brush entities that lack a <c>model</c> key are assigned the next free <c>"*N"</c> name, and the key is
    /// written back onto the entity so the server's <c>setmodel</c> resolves it.
    /// </summary>
    public static BspCollisionBuilder.Result Build(VmapDocument doc) => Build(doc, droppedSubmodels: null);

    /// <summary>Build only static collision for a read-only geometric query. Uses the
    /// gameplay patch slabs and block shapes without assigning model names to entities.</summary>
    public static CollisionWorld BuildStaticWorld(VmapDocument doc, IReadOnlySet<int>? droppedSubmodels = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        bool hasDropped = droppedSubmodels is { Count: > 0 };
        var world = new CollisionWorld();

        // Brushes and patches claimed by a brush entity belong to that entity's inline model, not the world.
        var claimedBrushes = new HashSet<int>();
        var claimedPatches = new HashSet<int>();
        foreach (VmapEntity e in doc.Entities)
        {
            if (!e.IsBrushEntity)
                continue;
            foreach (int id in e.BrushIds)
                claimedBrushes.Add(id);
            foreach (int id in e.PatchIds)
                claimedPatches.Add(id);
        }

        var candidateBrushes = new List<VmapBrush>(doc.Brushes.Count);
        for (int i = 0; i < doc.Brushes.Count; i++)
        {
            VmapBrush brush = doc.Brushes[i];
            if (claimedBrushes.Contains(brush.Id))
                continue;
            if (hasDropped && brush.SubmodelIndex != 0 && droppedSubmodels!.Contains(brush.SubmodelIndex))
                continue;
            candidateBrushes.Add(brush);
        }

        if (candidateBrushes.Count >= 128)
        {
            var builtArr = new Brush?[candidateBrushes.Count];
            var opts = new System.Threading.Tasks.ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, Math.Min(Environment.ProcessorCount, 8)),
            };
            System.Threading.Tasks.Parallel.For(0, candidateBrushes.Count, opts, i =>
            {
                if (TryBuildBrush(candidateBrushes[i], out Brush? b))
                    builtArr[i] = b;
            });
            for (int i = 0; i < builtArr.Length; i++)
                if (builtArr[i] is { } b)
                    world.AddBrush(b);
        }
        else
        {
            for (int i = 0; i < candidateBrushes.Count; i++)
                if (TryBuildBrush(candidateBrushes[i], out Brush? built))
                    world.AddBrush(built!);
        }

        foreach (VmapPatch patch in doc.Patches)
        {
            if (claimedPatches.Contains(patch.Id))
                continue;
            AppendPatchBrushes(patch, world.AddBrush);
        }

        world.BuildGrid();

        if (doc.Blocks.TotalBlockCount > 0)
        {
            float chunkWorldSize = VmapBlockLayer.ChunkSize * (float)doc.Blocks.BlockSize;
            var sortedChunks = new List<ChunkCoord>(doc.Blocks.Chunks.Keys);
            sortedChunks.Sort();
            for (int i = 0; i < sortedChunks.Count; i++)
            {
                ChunkCoord coord = sortedChunks[i];
                List<Brush> chunkBrushes = VmapBlockCollision.BuildChunkBrushes(doc.Blocks, coord);
                if (chunkBrushes.Count > 0)
                    world.SetChunkBrushes(coord.Cx, coord.Cy, coord.Cz, chunkWorldSize, chunkBrushes.ToArray());
            }
        }

        return world;
    }

    /// <summary>
    /// Build the static world plus submodels, skipping any brushes or brush entities belonging to
    /// <paramref name="droppedSubmodels"/> (the gametype-conditional <c>"*N"</c> set from
    /// <see cref="MapEntityFilter.DroppedSubmodels(VmapDocument, MapEntityFilter.GametypeContext)"/>).
    /// </summary>
    public static BspCollisionBuilder.Result Build(VmapDocument doc, IReadOnlySet<int>? droppedSubmodels)
    {
        ArgumentNullException.ThrowIfNull(doc);

        bool hasDropped = droppedSubmodels is { Count: > 0 };
        var world = BuildStaticWorld(doc, droppedSubmodels);
        var submodels = new List<BspCollisionBuilder.Submodel>();

        // Names already spoken for by imported entities. Minting positionally is not enough on a document a
        // mapper has edited: dissolve an entity that held "*2" and assign a new one, and the counter hands the
        // new one "*3" while the imported entity holding "*3" is still there. Two submodels then arrive at the
        // registry under one name and one of them silently wins.
        var takenModelNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (VmapEntity e in doc.Entities)
            if (e.IsBrushEntity && e.Fields.TryGetValue("model", out string? held) && held.StartsWith('*'))
                takenModelNames.Add(held);

        int nextModelIndex = 1;
        foreach (VmapEntity e in doc.Entities)
        {
            if (!e.IsBrushEntity)
                continue;

            if (hasDropped
                && e.Fields.TryGetValue("model", out string? modelVal)
                && modelVal.Length > 1 && modelVal[0] == '*'
                && int.TryParse(modelVal.AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int smIdx)
                && droppedSubmodels!.Contains(smIdx))
            {
                continue;
            }

            var brushes = new List<Brush>(e.BrushIds.Count);
            var surfaces = new List<ModelSurface>();
            Vector3 mins = new(float.MaxValue), maxs = new(float.MinValue);
            bool any = false;

            foreach (int id in e.BrushIds)
            {
                VmapBrush? vb = doc.FindBrush(id);
                if (vb is null)
                    continue;
                if (hasDropped && vb.SubmodelIndex != 0 && droppedSubmodels!.Contains(vb.SubmodelIndex))
                    continue;
                if (!TryBuildBrush(vb, out Brush? built))
                    continue;
                AppendSurfaces(vb, surfaces);
                brushes.Add(built!);
                mins = Vector3.Min(mins, built!.Mins);
                maxs = Vector3.Max(maxs, built.Maxs);
                any = true;
            }

            foreach (int id in e.PatchIds)
            {
                VmapPatch? patch = doc.FindPatch(id);
                if (patch is null)
                    continue;
                foreach (Brush slab in GetOrBuildPatchBrushes(patch))
                {
                    brushes.Add(slab);
                    mins = Vector3.Min(mins, slab.Mins);
                    maxs = Vector3.Max(maxs, slab.Maxs);
                    any = true;
                }
            }

            if (!any)
            {
                mins = maxs = Vector3.Zero;
            }

            // Preserve the imported "*N" name when there is one; otherwise mint the next FREE index and record
            // it, so a natively-authored brush entity gets a model the engine can resolve — and cannot be
            // handed a name another entity already answers to.
            string name;
            if (e.Fields.TryGetValue("model", out string? existing) && existing.StartsWith('*'))
            {
                name = existing;
            }
            else
            {
                while (takenModelNames.Contains($"*{nextModelIndex}"))
                    nextModelIndex++;
                name = $"*{nextModelIndex}";
                takenModelNames.Add(name);
                e.Fields["model"] = name;
                nextModelIndex++;
            }

            submodels.Add(new BspCollisionBuilder.Submodel(name, mins, maxs, brushes.ToArray()) { Surfaces = surfaces });
        }

        return new BspCollisionBuilder.Result { World = world, Submodels = submodels };
    }

    /// <summary>
    /// The drawn faces of an inline model's brush. A <c>trigger_warpzone</c> finds its plane from these; without them
    /// it cannot, and the warpzone never opens.
    /// </summary>
    private static void AppendSurfaces(VmapBrush brush, List<ModelSurface> surfaces)
    {
        Vector3[][] windings = VmapWinding.BuildBrushWindings(brush);
        for (int f = 0; f < windings.Length; f++)
        {
            VmapFace face = brush.Faces[f];
            Vector3[] points = windings[f];
            if (points.Length < 3 || (face.SurfaceFlags & VmapGeometryBuilder.SurfaceNoDraw) != 0
                || VmapBrush.IsToolMaterial(face.Material))
                continue;

            VmapTexProjection projection = face.Projection.IsValid
                ? face.Projection : VmapTexProjection.AxialFor(face.Plane.Normal);
            var triangles = new int[(points.Length - 2) * 3];
            for (int t = 0; t < points.Length - 2; t++)
                (triangles[t * 3], triangles[t * 3 + 1], triangles[t * 3 + 2]) = (0, t + 1, t + 2);
            surfaces.Add(new ModelSurface
            {
                Points = points,
                Normals = Enumerable.Repeat(face.Plane.Normal, points.Length).ToArray(),
                TexCoords = points.Select(projection.Evaluate).ToArray(),
                Triangles = triangles,
                Texture = face.Material,
                PlaneNormal = face.Plane.Normal,
            });
        }
    }

    /// <summary>Convenience mirror of <see cref="BspCollisionBuilder.BuildAndRegister"/>.</summary>
    public static CollisionWorld BuildAndRegister(VmapDocument doc, Simulation.ModelService models)
    {
        BspCollisionBuilder.Result r = Build(doc);
        BspCollisionBuilder.RegisterSubmodels(r.Submodels, models);
        return r.World;
    }

    /// <summary>
    /// Time-sliced main-thread collector that harvests immutable cached <see cref="Brush"/> instances directly
    /// from the live <see cref="VmapDocument"/> (hitting <see cref="s_brushCollisionCache"/> for unchanged
    /// brushes with zero document cloning or hydration), then builds the <see cref="CollisionWorld"/> spatial
    /// grid on a background worker thread. Avoids ~300 MB hydration GC storms on 75,000+ brush maps while
    /// keeping <c>editor_playtest</c> swaps under a millisecond.
    /// </summary>
    public sealed class IncrementalSnapshot
    {
        private readonly VmapDocument _doc;
        private readonly IReadOnlySet<int>? _droppedSubmodels;
        private readonly bool _hasDropped;
        private readonly HashSet<int> _claimedBrushes = new();
        private readonly HashSet<int> _claimedPatches = new();
        private readonly List<Brush> _staticBrushes;
        private List<BspCollisionBuilder.Submodel>? _submodels;
        private VmapBlockLayer? _blocksCopy;
        private int _brushCursor;
        private bool _completed;

        public IncrementalSnapshot(VmapDocument doc, IReadOnlySet<int>? droppedSubmodels)
        {
            ArgumentNullException.ThrowIfNull(doc);
            _doc = doc;
            _droppedSubmodels = droppedSubmodels is { Count: > 0 } ? new HashSet<int>(droppedSubmodels) : null;
            _hasDropped = _droppedSubmodels is not null;
            _staticBrushes = new List<Brush>(doc.Brushes.Count);

            foreach (VmapEntity e in doc.Entities)
            {
                if (!e.IsBrushEntity)
                    continue;
                foreach (int id in e.BrushIds)
                    _claimedBrushes.Add(id);
                foreach (int id in e.PatchIds)
                    _claimedPatches.Add(id);
            }
        }

        public VmapDocument Document => _doc;
        public bool IsCompleted => _completed;

        /// <summary>
        /// Advance collection by up to <paramref name="brushBudget"/> brushes on the main thread.
        /// Returns <c>true</c> once ready to call <see cref="BuildResultOffThread"/> on a worker thread.
        /// </summary>
        public bool Step(int brushBudget = 4096)
        {
            if (_completed)
                return true;

            int budget = Math.Max(256, brushBudget);
            List<VmapBrush> docBrushes = _doc.Brushes;
            int total = docBrushes.Count;
            int end = Math.Min(total, _brushCursor + budget);

            for (int i = _brushCursor; i < end; i++)
            {
                VmapBrush brush = docBrushes[i];
                if (_claimedBrushes.Contains(brush.Id))
                    continue;
                if (_hasDropped && brush.SubmodelIndex != 0 && _droppedSubmodels!.Contains(brush.SubmodelIndex))
                    continue;
                if (TryBuildBrush(brush, out Brush? built) && built is not null)
                    _staticBrushes.Add(built);
            }

            _brushCursor = end;
            if (_brushCursor < total)
                return false;

            // Static patches (cached per patch signature).
            foreach (VmapPatch patch in _doc.Patches)
            {
                if (_claimedPatches.Contains(patch.Id))
                    continue;
                AppendPatchBrushes(patch, _staticBrushes.Add);
            }

            // Brush entity submodels (also updates any missing "*N" model keys on the main thread).
            var submodels = new List<BspCollisionBuilder.Submodel>();
            var takenModelNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (VmapEntity e in _doc.Entities)
                if (e.IsBrushEntity && e.Fields.TryGetValue("model", out string? held) && held.StartsWith('*'))
                    takenModelNames.Add(held);

            int nextModelIndex = 1;
            foreach (VmapEntity e in _doc.Entities)
            {
                if (!e.IsBrushEntity)
                    continue;
                if (_hasDropped
                    && e.Fields.TryGetValue("model", out string? modelVal)
                    && modelVal.Length > 1 && modelVal[0] == '*'
                    && int.TryParse(modelVal.AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int smIdx)
                    && _droppedSubmodels!.Contains(smIdx))
                {
                    continue;
                }

                var brushes = new List<Brush>(e.BrushIds.Count);
                var surfaces = new List<ModelSurface>();
                Vector3 mins = new(float.MaxValue), maxs = new(float.MinValue);
                bool any = false;

                foreach (int id in e.BrushIds)
                {
                    VmapBrush? vb = _doc.FindBrush(id);
                    if (vb is null)
                        continue;
                    if (_hasDropped && vb.SubmodelIndex != 0 && _droppedSubmodels!.Contains(vb.SubmodelIndex))
                        continue;
                    if (!TryBuildBrush(vb, out Brush? built) || built is null)
                        continue;
                    AppendSurfaces(vb, surfaces);
                    brushes.Add(built);
                    mins = Vector3.Min(mins, built.Mins);
                    maxs = Vector3.Max(maxs, built.Maxs);
                    any = true;
                }

                foreach (int id in e.PatchIds)
                {
                    VmapPatch? patch = _doc.FindPatch(id);
                    if (patch is null)
                        continue;
                    foreach (Brush slab in GetOrBuildPatchBrushes(patch))
                    {
                        brushes.Add(slab);
                        mins = Vector3.Min(mins, slab.Mins);
                        maxs = Vector3.Max(maxs, slab.Maxs);
                        any = true;
                    }
                }

                if (!any)
                    mins = maxs = Vector3.Zero;

                string name;
                if (e.Fields.TryGetValue("model", out string? existing) && existing.StartsWith('*'))
                {
                    name = existing;
                }
                else
                {
                    while (takenModelNames.Contains($"*{nextModelIndex}"))
                        nextModelIndex++;
                    name = $"*{nextModelIndex}";
                    takenModelNames.Add(name);
                    e.Fields["model"] = name;
                    nextModelIndex++;
                }

                submodels.Add(new BspCollisionBuilder.Submodel(name, mins, maxs, brushes.ToArray()) { Surfaces = surfaces });
            }

            _submodels = submodels;
            _blocksCopy = _doc.Blocks.TotalBlockCount > 0 ? _doc.Blocks.Clone() : null;
            CapturedBlockVersion = _doc.Blocks.BlockVersion;
            CapturedBlockSize = _doc.Blocks.BlockSize;
            CapturedBlockChunkStamps = new Dictionary<ChunkCoord, ulong>(_doc.Blocks.Chunks.Count);
            foreach (KeyValuePair<ChunkCoord, VmapBlockChunk> kv in _doc.Blocks.Chunks)
                CapturedBlockChunkStamps[kv.Key] = kv.Value.ChunkStamp;
            _completed = true;
            return true;
        }

        public uint CapturedBlockVersion { get; private set; }
        public int CapturedBlockSize { get; private set; } = VmapBlockLayer.DefaultBlockSize;
        public Dictionary<ChunkCoord, ulong>? CapturedBlockChunkStamps { get; private set; }

        /// <summary>Assemble the <see cref="CollisionWorld"/> spatial grid on a worker thread (touches no live document objects).</summary>
        public BspCollisionBuilder.Result BuildResultOffThread()
        {
            if (!_completed || _submodels is null)
                throw new InvalidOperationException("IncrementalSnapshot must finish Step() before BuildResultOffThread().");

            var world = new CollisionWorld();
            for (int i = 0; i < _staticBrushes.Count; i++)
                world.AddBrush(_staticBrushes[i]);
            world.BuildGrid();

            if (_blocksCopy is { TotalBlockCount: > 0 } blocks)
            {
                float chunkWorldSize = VmapBlockLayer.ChunkSize * (float)blocks.BlockSize;
                var sortedChunks = new List<ChunkCoord>(blocks.Chunks.Keys);
                sortedChunks.Sort();
                for (int i = 0; i < sortedChunks.Count; i++)
                {
                    ChunkCoord coord = sortedChunks[i];
                    List<Brush> chunkBrushes = VmapBlockCollision.BuildChunkBrushes(blocks, coord);
                    if (chunkBrushes.Count > 0)
                        world.SetChunkBrushes(coord.Cx, coord.Cy, coord.Cz, chunkWorldSize, chunkBrushes.ToArray());
                }
            }

            return new BspCollisionBuilder.Result { World = world, Submodels = _submodels };
        }
    }

    private sealed class CachedCollisionBrush
    {
        public ulong Sig;
        public bool Valid;
        public Brush? Brush;
    }

    private sealed class CachedPatchCollision
    {
        public ulong Sig;
        public Brush[] Brushes = Array.Empty<Brush>();
    }

    private static readonly ConditionalWeakTable<VmapBrush, CachedCollisionBrush> s_brushCollisionCache = new();
    private static readonly ConditionalWeakTable<VmapPatch, CachedPatchCollision> s_patchCollisionCache = new();

    private static ulong ComputeCollisionBrushSig(VmapBrush brush)
    {
        ulong h = 14695981039346656037UL;
        h = (h ^ (ulong)(uint)brush.Faces.Count) * 1099511628211UL;
        h = (h ^ (ulong)(uint)brush.ContentFlags) * 1099511628211UL;
        for (int i = 0; i < brush.Faces.Count; i++)
        {
            VmapFace f = brush.Faces[i];
            VmapPlane p = f.Plane;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(p.Normal.X)) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(p.Normal.Y)) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(p.Normal.Z)) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(p.Dist)) * 1099511628211UL;
            h = (h ^ (ulong)(uint)f.SurfaceFlags) * 1099511628211UL;
            if (!string.IsNullOrEmpty(f.Material))
                h = (h ^ (ulong)(uint)StringComparer.Ordinal.GetHashCode(f.Material)) * 1099511628211UL;
        }
        return h;
    }

    private static ulong ComputeCollisionPatchSig(VmapPatch patch)
    {
        ulong h = 14695981039346656037UL;
        h = (h ^ (ulong)(uint)patch.Width) * 1099511628211UL;
        h = (h ^ (ulong)(uint)patch.Height) * 1099511628211UL;
        h = (h ^ (ulong)(uint)patch.ContentFlags) * 1099511628211UL;
        h = (h ^ (ulong)(uint)patch.SurfaceFlags) * 1099511628211UL;
        if (!string.IsNullOrEmpty(patch.Material))
            h = (h ^ (ulong)(uint)StringComparer.Ordinal.GetHashCode(patch.Material)) * 1099511628211UL;
        for (int i = 0; i < patch.Controls.Count; i++)
        {
            Vector3 c = patch.Controls[i];
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(c.X)) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(c.Y)) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(c.Z)) * 1099511628211UL;
        }
        return h;
    }

    /// <summary>
    /// Convert one truth brush into an engine clip brush: outward planes, corner points and SAT edge
    /// directions, with Q3 native content bits translated into the engine's SUPERCONTENTS space (the same
    /// conversion <see cref="BspCollisionBuilder"/> performs — skipping it aliases water/lava/hint onto the
    /// wrong masks and turns them into invisible walls).
    /// </summary>
    public static bool TryBuildBrush(VmapBrush brush, out Brush? result)
    {
        result = null;
        ArgumentNullException.ThrowIfNull(brush);
        if (brush.Faces.Count < 4)
            return false;

        ulong sig = ComputeCollisionBrushSig(brush);
        if (s_brushCollisionCache.TryGetValue(brush, out CachedCollisionBrush? cached) && cached.Sig == sig)
        {
            result = cached.Brush;
            return cached.Valid;
        }

        // A new brush has no contents yet and is solid. One that the compiler left without any has VmapBrush.NoContents.
        int contents = SuperContents.FromQ3Native(brush.ContentFlags != 0 ? brush.ContentFlags : Q3Contents.Solid);

        // The brush-wide texture (DP colbrushf_t.texture->name) is what world.qc compares to "common/caulk";
        // take the first face's material as the representative, matching the BSP path's brush-wide texture.
        string? brushTexture = brush.Faces.Count > 0 ? NullIfEmpty(brush.Faces[0].Material) : null;

        var sides = new BrushPlane[brush.Faces.Count];
        int surfaceFlags = 0;
        for (int i = 0; i < brush.Faces.Count; i++)
        {
            VmapFace f = brush.Faces[i];
            sides[i] = new BrushPlane(
                f.Plane.Normal,
                f.Plane.Dist,
                f.SurfaceFlags,
                contents,
                NullIfEmpty(f.Material));
            surfaceFlags |= f.SurfaceFlags;
        }

        Vector3[] points = VmapWinding.BrushPoints(brush);
        if (points.Length < 4)
        {
            s_brushCollisionCache.AddOrUpdate(brush, new CachedCollisionBrush { Sig = sig, Valid = false, Brush = null });
            return false; // degenerate / open plane set
        }

        Vector3[] edgeDirs = IsExactAxialBox(sides) ? s_axialEdgeDirs : ComputeEdgeDirs(sides);
        result = new Brush(sides, points, edgeDirs, contents, surfaceFlags, isAabb: false, texture: brushTexture);
        s_brushCollisionCache.AddOrUpdate(brush, new CachedCollisionBrush { Sig = sig, Valid = true, Brush = result });
        return true;
    }

    private static readonly Vector3[] s_axialEdgeDirs = { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ };

    private static bool IsExactAxialBox(BrushPlane[] sides)
    {
        if (sides.Length != 6)
            return false;
        int mask = 0;
        for (int i = 0; i < 6; i++)
        {
            Vector3 n = sides[i].Normal;
            if (n.X == 1f && n.Y == 0f && n.Z == 0f)       mask |= 1;
            else if (n.X == -1f && n.Y == 0f && n.Z == 0f) mask |= 2;
            else if (n.X == 0f && n.Y == 1f && n.Z == 0f)  mask |= 4;
            else if (n.X == 0f && n.Y == -1f && n.Z == 0f) mask |= 8;
            else if (n.X == 0f && n.Y == 0f && n.Z == 1f)  mask |= 16;
            else if (n.X == 0f && n.Y == 0f && n.Z == -1f) mask |= 32;
            else return false;
        }
        return mask == 63;
    }

    /// <summary>
    /// Unique edge directions for the SAT sweep: each shared edge of a convex solid runs along the cross
    /// product of its two faces' normals; deduplicated up to sign so the axis set is not redundant.
    /// </summary>
    private static Vector3[] ComputeEdgeDirs(BrushPlane[] sides)
    {
        var dirs = new List<Vector3>();
        for (int i = 0; i < sides.Length; i++)
        for (int j = i + 1; j < sides.Length; j++)
        {
            Vector3 d = Vector3.Cross(sides[i].Normal, sides[j].Normal);
            float len2 = d.LengthSquared();
            if (len2 < 1e-6f)
                continue;
            d *= 1f / MathF.Sqrt(len2);

            bool dup = false;
            for (int q = 0; q < dirs.Count; q++)
            {
                if (MathF.Abs(Vector3.Dot(dirs[q], d)) > 0.999f)
                {
                    dup = true;
                    break;
                }
            }
            if (!dup)
                dirs.Add(d);
        }
        return dirs.ToArray();
    }

    // =============================================================================================
    //  Patch collision — bezier surfaces carry no brushes, so tessellate them into thin convex slabs
    //  (the same technique BspCollisionBuilder uses; without it patch floors and grates are intangible).
    // =============================================================================================

    public static void AppendPatchBrushes(VmapPatch patch, Action<Brush> sink)
    {
        foreach (Brush b in GetOrBuildPatchBrushes(patch))
            sink(b);
    }

    private static Brush[] GetOrBuildPatchBrushes(VmapPatch patch)
    {
        if (!patch.IsValid || (patch.SurfaceFlags & Q3SurfaceFlags.NonSolid) != 0)
            return Array.Empty<Brush>();
        ulong sig = ComputeCollisionPatchSig(patch);
        if (s_patchCollisionCache.TryGetValue(patch, out CachedPatchCollision? cached) && cached.Sig == sig)
            return cached.Brushes;
        var built = new List<Brush>();
        foreach (Brush b in BuildPatchBrushes(patch))
            built.Add(b);
        Brush[] arr = built.Count == 0 ? Array.Empty<Brush>() : built.ToArray();
        s_patchCollisionCache.AddOrUpdate(patch, new CachedPatchCollision { Sig = sig, Brushes = arr });
        return arr;
    }

    private static IEnumerable<Brush> BuildPatchBrushes(VmapPatch patch)
    {
        if (!patch.IsValid)
            yield break;
        if ((patch.SurfaceFlags & Q3SurfaceFlags.NonSolid) != 0)
            yield break;

        var doc = new VmapDocument();
        doc.Patches.Add(patch);

        // Subdivision measured from the patch, not inherited (backlog B3). The editor's RENDER subdivision is
        // cvar-driven (cl_editor_patch_subdiv, 2..24) while this used the fixed default, so the two disagreed
        // about where a curve is the moment a mapper touched that cvar — the same class of bug as the
        // collision/render mismatch on the BSP side, just harder to notice because it depends on a setting.
        // Asking the geometry instead makes collision accurate on its own terms and independent of how
        // finely anyone happens to be drawing.
        float horizontality = VortexArena.Formats.Bsp.BezierPatch.Horizontality(
            patch.Controls, patch.Width, patch.Height);
        float tolerance = float.Lerp(PatchWallTolerance, PatchCollisionTolerance, horizontality);
        int subdivisions = VortexArena.Formats.Bsp.BezierPatch.SubdivisionsFor(
            patch.Controls, patch.Width, patch.Height, tolerance);

        // Sky-flagged patches still need collision, so ask for them explicitly.
        IReadOnlyList<VmapSurface> surfaces =
            VmapGeometryBuilder.BuildSurfaces(doc, includeSky: true, patchSubdivisions: subdivisions);

        int contents = SuperContents.FromQ3Native(patch.ContentFlags != 0 ? patch.ContentFlags : Q3Contents.Solid);
        string? texture = NullIfEmpty(patch.Material);

        foreach (VmapSurface s in surfaces)
        {
            for (int i = 0; i + 2 < s.Indices.Count; i += 3)
            {
                Vector3 a = s.Positions[s.Indices[i]];
                Vector3 b = s.Positions[s.Indices[i + 1]];
                Vector3 c = s.Positions[s.Indices[i + 2]];
                if (TryBuildTriangleSlab(a, b, c, contents, patch.SurfaceFlags, texture) is { } slab)
                    yield return slab;
            }
        }
    }

    /// <summary>Thickness of the solid slab generated behind a tessellated patch triangle, in Quake units.</summary>
    private const float PatchSlabThickness = 2f;

    /// <summary>
    /// Turn one tessellated triangle into a thin convex brush: the triangle's own plane on top, an offset copy
    /// behind it, and three side planes through its edges. Walkable (near-horizontal) triangles get a deeper
    /// skirt so a player standing on a curved floor cannot fall between adjacent slabs.
    /// </summary>
    private static Brush? TryBuildTriangleSlab(Vector3 a, Vector3 b, Vector3 c, int contents, int surfaceFlags, string? texture)
    {
        Vector3 n = Vector3.Cross(b - a, c - a);
        float len = n.Length();
        if (len < 1e-4f)
            return null; // degenerate triangle
        n /= len;

        // A near-horizontal triangle is a floor: give it a deeper skirt for stable standing.
        float thickness = MathF.Abs(n.Z) > 0.7f ? 8f : PatchSlabThickness;

        float dist = Vector3.Dot(a, n);
        var sides = new List<BrushPlane>(5)
        {
            new(n, dist, surfaceFlags, contents, texture),
            new(-n, -(dist - thickness), surfaceFlags, contents, texture),
        };

        // Three side planes, each through an edge and perpendicular to the triangle plane, facing outward.
        AddEdgePlane(sides, a, b, n, surfaceFlags, contents, texture);
        AddEdgePlane(sides, b, c, n, surfaceFlags, contents, texture);
        AddEdgePlane(sides, c, a, n, surfaceFlags, contents, texture);
        if (sides.Count < 5)
            return null;

        BrushPlane[] planes = sides.ToArray();
        Vector3[] points = SlabPoints(a, b, c, n, thickness);
        Vector3[] edgeDirs = ComputeEdgeDirs(planes);
        return new Brush(planes, points, edgeDirs, contents, surfaceFlags, isAabb: false, texture: texture);
    }

    private static void AddEdgePlane(List<BrushPlane> sides, Vector3 p0, Vector3 p1, Vector3 faceNormal,
        int surfaceFlags, int contents, string? texture)
    {
        Vector3 edge = p1 - p0;
        Vector3 outward = Vector3.Cross(edge, faceNormal);
        float len = outward.Length();
        if (len < 1e-5f)
            return;
        outward /= len;
        sides.Add(new BrushPlane(outward, Vector3.Dot(p0, outward), surfaceFlags, contents, texture));
    }

    private static Vector3[] SlabPoints(Vector3 a, Vector3 b, Vector3 c, Vector3 n, float thickness)
    {
        Vector3 d = n * thickness;
        return new[] { a, b, c, a - d, b - d, c - d };
    }

    private static string? NullIfEmpty(string s) => string.IsNullOrEmpty(s) ? null : s;
}
