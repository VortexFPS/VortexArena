using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using VortexArena.Engine.Collision;

namespace VortexArena.Engine.Particles;

// =====================================================================================================
//  Chunked SDF generator — planning/particles-dual-system.md §A.3.
//
//  Produces a chunked signed-distance field (SdfField) over the map's collision geometry. Each occupied
//  1024qu chunk is a 128³ (chunk/voxel) slab of world-unit signed distances (negative = inside solid),
//  later uploaded into a GPUParticlesCollisionSDF3D node by the runtime service (§A.5). Distances beyond
//  the band are clamped (Godot only needs accuracy near surfaces).
//
//  We work directly off the engine collision Brushes (the static CollisionWorld): worldspawn brushes plus
//  the tessellated patch slabs that BspCollisionBuilder already emits as thin convex brushes. So §A.3's
//  "brushes + collision triangles" both arrive here as convex Brushes — we treat every SOLID brush as a
//  convex polytope and compute the exact point-to-polytope signed distance, taking the min over all gathered
//  brushes. Patches are thin slabs (open shells made solid via thickness dilation, §A.3 step 4), so a grate
//  reads ≥1 voxel thick to particles, exactly the accepted tradeoff in the spec.
//
//  Port note: this replaces §A.3's unsigned-distance-via-spatial-hash + separate inside test (steps 2-3) with
//  a single exact convex point-to-polytope distance per brush (sign included). It yields the same field — a
//  band-clamped signed distance to the union of solid surfaces — without the triangle spatial hash, because
//  the collision representation is already convex brushes rather than loose triangles.
// =====================================================================================================

/// <summary>Builds a chunked <see cref="SdfField"/> from a <see cref="CollisionWorld"/> (§A.3).</summary>
public sealed class SdfGenerator
{
    private readonly SdfGenParams _p;

    public SdfGenerator(SdfGenParams p)
    {
        _p = p ?? throw new ArgumentNullException(nameof(p));
    }

    /// <summary>
    /// Default runtime worker cap for in-game async generation: keeps CPU usage modest so gameplay and
    /// rendering are never starved (issue #46). Offline baking (<see cref="SdfBakeCli"/>) can pass a higher cap.
    /// </summary>
    public static int RuntimeMaxDegreeOfParallelism => Math.Clamp(Environment.ProcessorCount / 4, 1, 2);

    /// <summary>
    /// Generate the chunked SDF over <paramref name="world"/>. Only chunks that gather at least one solid
    /// brush are recorded (empty chunks are skipped, §A.3 step 1). <paramref name="onChunk"/> is invoked once
    /// per occupied chunk as it completes (thread-safe — callers append into their own collections). The
    /// returned field has BspHash/ParamsHash left for the caller to fill (§A.2).
    /// <paramref name="maxDegreeOfParallelism"/> bounds worker concurrency (values &lt;= 0 default to
    /// <see cref="RuntimeMaxDegreeOfParallelism"/> so unbounded ThreadPool saturation cannot occur).
    /// </summary>
    public SdfField Generate(
        CollisionWorld world,
        Action<SdfChunk>? onChunk = null,
        CancellationToken ct = default,
        int maxDegreeOfParallelism = 0)
    {
        if (world is null) throw new ArgumentNullException(nameof(world));

        int workerLimit = maxDegreeOfParallelism > 0
            ? maxDegreeOfParallelism
            : RuntimeMaxDegreeOfParallelism;

        float chunkSize = _p.ChunkSize;
        float voxel = _p.VoxelSize;
        int res = _p.Resolution;
        if (res < 1) res = 1;
        float skirt = _p.Skirt;
        float band = _p.Band;
        // §A.3 step 4 thickness dilation: shrink the field by half a voxel + extra Thickness so sub-voxel
        // walls/grates read ≥1 voxel thick and fast particles can't tunnel.
        float dilate = 0.5f * voxel + _p.Thickness;

        Vector3 worldMins = world.WorldMins;
        Vector3 worldMaxs = world.WorldMaxs;

        // Floor-aligned grid origin so chunk cells tile from a stable lattice (a different worldMins by a few
        // qu must not shift every voxel). GridMins = floor(worldMins / chunkSize) * chunkSize.
        Vector3 gridMins = new(
            MathF.Floor(worldMins.X / chunkSize) * chunkSize,
            MathF.Floor(worldMins.Y / chunkSize) * chunkSize,
            MathF.Floor(worldMins.Z / chunkSize) * chunkSize);

        int dimsX = Math.Max(1, (int)MathF.Ceiling((worldMaxs.X - gridMins.X) / chunkSize));
        int dimsY = Math.Max(1, (int)MathF.Ceiling((worldMaxs.Y - gridMins.Y) / chunkSize));
        int dimsZ = Math.Max(1, (int)MathF.Ceiling((worldMaxs.Z - gridMins.Z) / chunkSize));

        var field = new SdfField
        {
            VoxelSize = voxel,
            ChunkSize = chunkSize,
            Skirt = skirt,
            Thickness = _p.Thickness,
            GeneratorVersion = PsdfFile.GeneratorVersion,
            GridMins = gridMins,
            GridDimsX = dimsX,
            GridDimsY = dimsY,
            GridDimsZ = dimsZ,
        };

        // ---- pass 1 (serial): find occupied chunks & pre-prepare each unique solid brush ----------------
        // CollisionWorld.Query is NOT thread-safe (it mutates a shared epoch-mark array for broadphase dedup),
        // so we do the cheap gather single-threaded here, then parallelize only the voxel sweep (pass 2).
        // Each unique Brush is prepared ONCE (AABB, pure-box detection, pre-sorted convex face polygons and
        // outward edge normals) instead of re-sorting face polygons on every voxel.
        var preparedCache = new Dictionary<Brush, PreparedBrush?>();
        var jobs = new List<(int Cx, int Cy, int Cz, Vector3 CellMins, PreparedBrush[] Solids)>();
        var gathered = new List<Brush>();
        var chunkSolids = new List<PreparedBrush>();

        for (int cz = 0; cz < dimsZ; cz++)
        for (int cy = 0; cy < dimsY; cy++)
        for (int cx = 0; cx < dimsX; cx++)
        {
            ct.ThrowIfCancellationRequested();

            Vector3 cellMins = gridMins + new Vector3(cx * chunkSize, cy * chunkSize, cz * chunkSize);
            Vector3 cellMaxs = cellMins + new Vector3(chunkSize, chunkSize, chunkSize);

            gathered.Clear();
            Vector3 gMins = cellMins - new Vector3(skirt);
            Vector3 gMaxs = cellMaxs + new Vector3(skirt);
            world.Query(gMins, gMaxs, gathered);

            // Keep only SOLID-bearing brushes (water/lava/hint don't block particles).
            chunkSolids.Clear();
            int solidCount = 0;
            for (int k = 0; k < gathered.Count; k++)
            {
                Brush b = gathered[k];
                if ((b.Contents & SuperContents.Solid) == 0)
                    continue;
                solidCount++;
                if (!preparedCache.TryGetValue(b, out PreparedBrush? pb))
                {
                    pb = PrepareBrush(b);
                    preparedCache[b] = pb;
                }
                if (pb is not null)
                    chunkSolids.Add(pb);
            }
            if (solidCount == 0)
                continue; // unoccupied chunk — no record (§A.3 step 1)

            jobs.Add((cx, cy, cz, cellMins, chunkSolids.ToArray()));
        }

        // ---- pass 2 (bounded parallel or serial): voxel sweep per occupied chunk ------------------------
        var results = new SdfChunk[jobs.Count];
        if (workerLimit == 1 || jobs.Count <= 1)
        {
            for (int i = 0; i < jobs.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (cx, cy, cz, cellMins, solids) = jobs[i];
                SdfChunk chunk = GenerateChunk(cx, cy, cz, cellMins, res, voxel, band, dilate, solids, ct);
                results[i] = chunk;
                onChunk?.Invoke(chunk);
            }
        }
        else
        {
            var sync = new object();
            var pOptions = new ParallelOptions
            {
                CancellationToken = ct,
                MaxDegreeOfParallelism = workerLimit,
            };
            Parallel.For(0, jobs.Count, pOptions, i =>
            {
                ct.ThrowIfCancellationRequested();
                var (cx, cy, cz, cellMins, solids) = jobs[i];
                SdfChunk chunk = GenerateChunk(cx, cy, cz, cellMins, res, voxel, band, dilate, solids, ct);
                results[i] = chunk;
                if (onChunk != null)
                    lock (sync) { onChunk(chunk); }
            });
        }

        for (int i = 0; i < results.Length; i++)
            field.Chunks.Add(results[i]);

        return field;
    }

    private const int TileSize = 8;

    /// <summary>
    /// Voxel sweep for one chunk: Res³ signed distances (X fastest, then Y, then Z) to the union of
    /// <paramref name="solids"/>, dilated and band-clamped (§A.3 steps 3-5). Voxel centers are at
    /// cellMins + (i+0.5)*voxel so samples sit in the middle of each voxel cell.
    /// Bins brushes into coarse 8³ voxel tiles expanded by <paramref name="band"/> so empty tiles fill in
    /// O(1) and occupied tiles test only nearby brushes — mathematically identical to testing every brush
    /// since distances are initialized to <paramref name="band"/>.
    /// </summary>
    private static SdfChunk GenerateChunk(int cx, int cy, int cz, Vector3 cellMins, int res, float voxel,
        float band, float dilate, PreparedBrush[] solids, CancellationToken ct)
    {
        var dist = new float[res * res * res];

        // Value produced when no brush is within `band` of a voxel (matches the un-optimized loop exactly).
        float emptyVal = FinalizeDistance(band, voxel, band, dilate);

        if (solids.Length == 0)
        {
            Array.Fill(dist, emptyVal);
            return new SdfChunk
            {
                Cx = cx, Cy = cy, Cz = cz,
                Res = res,
                Flags = 0,
                Distances = dist,
                CellMins = cellMins,
            };
        }

        int tilesPerAxis = (res + TileSize - 1) / TileSize;
        int tileCount = tilesPerAxis * tilesPerAxis * tilesPerAxis;
        var tileBrushes = new List<PreparedBrush>?[tileCount];
        float tileWorldSize = TileSize * voxel;
        float invTileWorldSize = 1f / tileWorldSize;

        // Invert binning: for each brush, add it only to the tiles whose AABB comes within `band`.
        // Voxel centers in tile t span [cellMins + (t*TileSize + 0.5)*voxel, cellMins + ((t+1)*TileSize - 0.5)*voxel].
        // Using the full tile bounds [t*tileWorldSize, (t+1)*tileWorldSize] is a strict superset (conservative).
        float margin = band + 1e-3f;
        for (int b = 0; b < solids.Length; b++)
        {
            PreparedBrush pb = solids[b];
            int tx0 = (int)MathF.Floor((pb.Mins.X - margin - cellMins.X) * invTileWorldSize);
            int tx1 = (int)MathF.Floor((pb.Maxs.X + margin - cellMins.X) * invTileWorldSize);
            if (tx1 < 0 || tx0 >= tilesPerAxis) continue;

            int ty0 = (int)MathF.Floor((pb.Mins.Y - margin - cellMins.Y) * invTileWorldSize);
            int ty1 = (int)MathF.Floor((pb.Maxs.Y + margin - cellMins.Y) * invTileWorldSize);
            if (ty1 < 0 || ty0 >= tilesPerAxis) continue;

            int tz0 = (int)MathF.Floor((pb.Mins.Z - margin - cellMins.Z) * invTileWorldSize);
            int tz1 = (int)MathF.Floor((pb.Maxs.Z + margin - cellMins.Z) * invTileWorldSize);
            if (tz1 < 0 || tz0 >= tilesPerAxis) continue;

            if (tx0 < 0) tx0 = 0;
            if (tx1 >= tilesPerAxis) tx1 = tilesPerAxis - 1;
            if (ty0 < 0) ty0 = 0;
            if (ty1 >= tilesPerAxis) ty1 = tilesPerAxis - 1;
            if (tz0 < 0) tz0 = 0;
            if (tz1 >= tilesPerAxis) tz1 = tilesPerAxis - 1;

            for (int tz = tz0; tz <= tz1; tz++)
            {
                int tzBase = tz * tilesPerAxis * tilesPerAxis;
                for (int ty = ty0; ty <= ty1; ty++)
                {
                    int tyBase = tzBase + ty * tilesPerAxis;
                    for (int tx = tx0; tx <= tx1; tx++)
                    {
                        int idx = tyBase + tx;
                        (tileBrushes[idx] ??= new List<PreparedBrush>(4)).Add(pb);
                    }
                }
            }
        }

        // Once best <= deepInteriorStop, FinalizeDistance(best) is guaranteed to clamp to -band.
        float deepInteriorStop = dilate - band;

        for (int tz = 0; tz < tilesPerAxis; tz++)
        {
            ct.ThrowIfCancellationRequested();
            int zStart = tz * TileSize;
            int zEnd = Math.Min(zStart + TileSize, res);
            int tzBase = tz * tilesPerAxis * tilesPerAxis;

            for (int ty = 0; ty < tilesPerAxis; ty++)
            {
                int yStart = ty * TileSize;
                int yEnd = Math.Min(yStart + TileSize, res);
                int tyBase = tzBase + ty * tilesPerAxis;

                for (int tx = 0; tx < tilesPerAxis; tx++)
                {
                    int xStart = tx * TileSize;
                    int xEnd = Math.Min(xStart + TileSize, res);
                    List<PreparedBrush>? bucket = tileBrushes[tyBase + tx];

                    if (bucket is null)
                    {
                        for (int z = zStart; z < zEnd; z++)
                        {
                            int zBase = z * res * res;
                            for (int y = yStart; y < yEnd; y++)
                            {
                                dist.AsSpan(zBase + y * res + xStart, xEnd - xStart).Fill(emptyVal);
                            }
                        }
                        continue;
                    }

                    int bCount = bucket.Count;
                    for (int z = zStart; z < zEnd; z++)
                    {
                        float wz = cellMins.Z + (z + 0.5f) * voxel;
                        int zBase = z * res * res;
                        for (int y = yStart; y < yEnd; y++)
                        {
                            float wy = cellMins.Y + (y + 0.5f) * voxel;
                            int yBase = zBase + y * res;
                            for (int x = xStart; x < xEnd; x++)
                            {
                                float wx = cellMins.X + (x + 0.5f) * voxel;
                                var p = new Vector3(wx, wy, wz);

                                float best = band;
                                for (int b = 0; b < bCount; b++)
                                {
                                    PreparedBrush pb = bucket[b];

                                    // Exact AABB lower-bound reject: any point outside the brush's AABB has
                                    // signed distance >= sqrt(aabbSq) > 0.
                                    float dx = wx < pb.Mins.X ? pb.Mins.X - wx : (wx > pb.Maxs.X ? wx - pb.Maxs.X : 0f);
                                    float dy = wy < pb.Mins.Y ? pb.Mins.Y - wy : (wy > pb.Maxs.Y ? wy - pb.Maxs.Y : 0f);
                                    float dz = wz < pb.Mins.Z ? pb.Mins.Z - wz : (wz > pb.Maxs.Z ? wz - pb.Maxs.Z : 0f);
                                    float aabbSq = dx * dx + dy * dy + dz * dz;

                                    if (best > 0f)
                                    {
                                        if (aabbSq >= best * best)
                                            continue;
                                    }
                                    else if (aabbSq > 0f)
                                    {
                                        continue;
                                    }

                                    float d;
                                    if (pb.IsPureBox)
                                    {
                                        if (aabbSq > 0f)
                                        {
                                            d = MathF.Sqrt(aabbSq);
                                        }
                                        else
                                        {
                                            float ix = MathF.Max(pb.Mins.X - wx, wx - pb.Maxs.X);
                                            float iy = MathF.Max(pb.Mins.Y - wy, wy - pb.Maxs.Y);
                                            float iz = MathF.Max(pb.Mins.Z - wz, wz - pb.Maxs.Z);
                                            d = MathF.Max(ix, MathF.Max(iy, iz));
                                        }
                                    }
                                    else
                                    {
                                        d = SignedDistanceToPreparedBrush(p, pb, best);
                                    }

                                    if (d < best)
                                    {
                                        best = d;
                                        if (best <= deepInteriorStop)
                                            break;
                                    }
                                }

                                dist[yBase + x] = FinalizeDistance(best, voxel, band, dilate);
                            }
                        }
                    }
                }
            }
        }

        return new SdfChunk
        {
            Cx = cx, Cy = cy, Cz = cz,
            Res = res,
            Flags = 0,
            Distances = dist,
            CellMins = cellMins,
        };
    }

    private static float FinalizeDistance(float best, float voxel, float band, float dilate)
    {
        // §A.3 step 4 thickness dilation: subtract dilate (= 0.5*voxel + Thickness). Then clamp the
        // interior of any hit surface to ≤ -voxel so a sub-voxel wall/grate reads ≥1 voxel thick.
        best -= dilate;
        if (best < 0f && best > -voxel)
            best = -voxel;

        // §A.3 step 2/5: clamp to ±band (Godot only needs accuracy near surfaces).
        if (best > band) best = band;
        else if (best < -band) best = -band;
        return best;
    }

    // =================================================================================================
    //  Precomputed convex brush representation (built once per unique Brush before pass 2).
    // =================================================================================================

    private sealed class PreparedFace
    {
        public Vector3 Normal;
        public float Dist;
        public Vector3[] Verts = Array.Empty<Vector3>();
        public Vector3[] OutwardNormals = Array.Empty<Vector3>();
        public Vector3[] EdgeDirs = Array.Empty<Vector3>();
        public float[] EdgeInvLen2 = Array.Empty<float>();
        public bool IsDegenerate;
    }

    private sealed class PreparedBrush
    {
        public Vector3 Mins;
        public Vector3 Maxs;
        public bool IsPureBox;
        public bool IsPointBrush;
        public Vector3 PointOrigin;
        public BrushPlane[] Sides = Array.Empty<BrushPlane>();
        public PreparedFace[] Faces = Array.Empty<PreparedFace>();
    }

    private const float OnPlaneEps = 0.1f;

    private static PreparedBrush? PrepareBrush(Brush brush)
    {
        BrushPlane[] sides = brush.Sides;
        Vector3[] points = brush.Points;

        if (sides.Length == 0)
        {
            if (points.Length == 0)
                return null;
            return new PreparedBrush
            {
                Mins = points[0],
                Maxs = points[0],
                IsPointBrush = true,
                PointOrigin = points[0],
            };
        }

        Vector3 mins = brush.Mins;
        Vector3 maxs = brush.Maxs;
        if (points.Length > 0 && mins == Vector3.Zero && maxs == Vector3.Zero)
        {
            mins = maxs = points[0];
            for (int i = 1; i < points.Length; i++)
            {
                mins = Vector3.Min(mins, points[i]);
                maxs = Vector3.Max(maxs, points[i]);
            }
        }

        if (IsExactAxisAlignedBox(sides, mins, maxs))
        {
            return new PreparedBrush
            {
                Mins = mins,
                Maxs = maxs,
                IsPureBox = true,
            };
        }

        var faces = new List<PreparedFace>(sides.Length);
        const int StackCap = 64;
        Span<Vector3> polyStack = stackalloc Vector3[StackCap];
        Span<float> angStack = stackalloc float[StackCap];

        for (int s = 0; s < sides.Length; s++)
        {
            BrushPlane plane = sides[s];
            Vector3 n = plane.Normal;

            Span<Vector3> poly = points.Length <= StackCap ? polyStack : new Vector3[points.Length];
            int count = 0;
            Vector3 centroid = Vector3.Zero;
            for (int i = 0; i < points.Length; i++)
            {
                if (MathF.Abs(Vector3.Dot(n, points[i]) - plane.Dist) <= OnPlaneEps)
                {
                    poly[count] = points[i];
                    centroid += points[i];
                    count++;
                }
            }

            if (count == 0)
                continue;

            if (count < 3)
            {
                var verts = new Vector3[count];
                for (int i = 0; i < count; i++) verts[i] = poly[i];
                faces.Add(new PreparedFace
                {
                    Normal = n,
                    Dist = plane.Dist,
                    Verts = verts,
                    IsDegenerate = true,
                });
                continue;
            }

            centroid /= count;

            // Order the face corners CCW around the plane normal so the inside-edge test is consistent.
            Vector3 u = Vector3.Cross(n, MathF.Abs(n.Z) < 0.9f ? new Vector3(0, 0, 1) : new Vector3(1, 0, 0));
            float ulen2 = u.LengthSquared();
            if (ulen2 < 1e-12f) u = new Vector3(1, 0, 0); else u *= 1f / MathF.Sqrt(ulen2);
            Vector3 v = Vector3.Cross(n, u);

            Span<float> ang = count <= StackCap ? angStack : new float[count];
            for (int i = 0; i < count; i++)
            {
                Vector3 r = poly[i] - centroid;
                ang[i] = MathF.Atan2(Vector3.Dot(r, v), Vector3.Dot(r, u));
            }
            for (int i = 1; i < count; i++)
            {
                float a = ang[i];
                Vector3 pt = poly[i];
                int j = i - 1;
                while (j >= 0 && ang[j] > a)
                {
                    ang[j + 1] = ang[j];
                    poly[j + 1] = poly[j];
                    j--;
                }
                ang[j + 1] = a;
                poly[j + 1] = pt;
            }

            var orderedVerts = new Vector3[count];
            var outward = new Vector3[count];
            var edgeDirs = new Vector3[count];
            var edgeInvLen2 = new float[count];

            for (int i = 0; i < count; i++)
                orderedVerts[i] = poly[i];

            for (int i = 0; i < count; i++)
            {
                Vector3 a = orderedVerts[i];
                Vector3 b = orderedVerts[(i + 1) % count];
                Vector3 edge = b - a;
                edgeDirs[i] = edge;
                outward[i] = Vector3.Cross(edge, n);
                float len2 = edge.LengthSquared();
                edgeInvLen2[i] = len2 < 1e-12f ? 0f : 1f / len2;
            }

            faces.Add(new PreparedFace
            {
                Normal = n,
                Dist = plane.Dist,
                Verts = orderedVerts,
                OutwardNormals = outward,
                EdgeDirs = edgeDirs,
                EdgeInvLen2 = edgeInvLen2,
                IsDegenerate = false,
            });
        }

        return new PreparedBrush
        {
            Mins = mins,
            Maxs = maxs,
            IsPureBox = false,
            Sides = sides,
            Faces = faces.ToArray(),
        };
    }

    private static bool IsExactAxisAlignedBox(BrushPlane[] sides, Vector3 mins, Vector3 maxs)
    {
        if (sides.Length != 6 || mins.X > maxs.X || mins.Y > maxs.Y || mins.Z > maxs.Z)
            return false;

        int mask = 0;
        const float NormalEps = 1e-5f;
        const float DistEps = 1e-4f;

        for (int i = 0; i < 6; i++)
        {
            Vector3 n = sides[i].Normal;
            float d = sides[i].Dist;

            if (MathF.Abs(n.X - 1f) <= NormalEps && MathF.Abs(n.Y) <= NormalEps && MathF.Abs(n.Z) <= NormalEps &&
                MathF.Abs(d - maxs.X) <= DistEps)
                mask |= 1;
            else if (MathF.Abs(n.X + 1f) <= NormalEps && MathF.Abs(n.Y) <= NormalEps && MathF.Abs(n.Z) <= NormalEps &&
                     MathF.Abs(d + mins.X) <= DistEps)
                mask |= 2;
            else if (MathF.Abs(n.Y - 1f) <= NormalEps && MathF.Abs(n.X) <= NormalEps && MathF.Abs(n.Z) <= NormalEps &&
                     MathF.Abs(d - maxs.Y) <= DistEps)
                mask |= 4;
            else if (MathF.Abs(n.Y + 1f) <= NormalEps && MathF.Abs(n.X) <= NormalEps && MathF.Abs(n.Z) <= NormalEps &&
                     MathF.Abs(d + mins.Y) <= DistEps)
                mask |= 8;
            else if (MathF.Abs(n.Z - 1f) <= NormalEps && MathF.Abs(n.X) <= NormalEps && MathF.Abs(n.Y) <= NormalEps &&
                     MathF.Abs(d - maxs.Z) <= DistEps)
                mask |= 16;
            else if (MathF.Abs(n.Z + 1f) <= NormalEps && MathF.Abs(n.X) <= NormalEps && MathF.Abs(n.Y) <= NormalEps &&
                     MathF.Abs(d + mins.Z) <= DistEps)
                mask |= 32;
            else
                return false;
        }

        return mask == 63;
    }

    // =================================================================================================
    //  Exact signed distance from a point to a prepared convex brush.
    // =================================================================================================
    private static float SignedDistanceToPreparedBrush(Vector3 p, PreparedBrush brush, float currentBest)
    {
        if (brush.IsPointBrush)
            return Vector3.Distance(p, brush.PointOrigin);

        BrushPlane[] sides = brush.Sides;
        float maxPlane = float.NegativeInfinity;
        bool inside = true;
        for (int i = 0; i < sides.Length; i++)
        {
            float s = Vector3.Dot(sides[i].Normal, p) - sides[i].Dist;
            if (s > maxPlane) maxPlane = s;
            if (s > 0f) inside = false;
        }
        if (inside)
            return maxPlane; // ≤ 0; the nearest face is at -maxPlane below

        // Already inside another brush (currentBest <= 0): an outside distance (> 0) cannot improve best.
        if (currentBest <= 0f)
            return float.MaxValue;

        // Outside: nearest point lies on a front-facing face (within OnPlaneEps for numeric robustness).
        PreparedFace[] faces = brush.Faces;
        float bestSq = currentBest * currentBest;
        bool found = false;

        for (int i = 0; i < faces.Length; i++)
        {
            PreparedFace face = faces[i];
            float signed = Vector3.Dot(face.Normal, p) - face.Dist;
            if (signed < -OnPlaneEps)
                continue;
            if (signed > 0f && signed * signed >= bestSq)
                continue;

            float dSq = DistanceSquaredToPreparedFace(p, face, signed);
            if (dSq < bestSq)
            {
                bestSq = dSq;
                found = true;
            }
        }

        return found ? MathF.Sqrt(bestSq) : float.MaxValue;
    }

    private static float DistanceSquaredToPreparedFace(Vector3 p, PreparedFace face, float signed)
    {
        Vector3[] verts = face.Verts;
        int count = verts.Length;

        if (face.IsDegenerate)
        {
            float dv = float.MaxValue;
            for (int i = 0; i < count; i++)
            {
                float d = Vector3.DistanceSquared(p, verts[i]);
                if (d < dv) dv = d;
            }
            return dv;
        }

        // Project p onto the plane.
        Vector3 proj = p - face.Normal * signed;
        Vector3[] outward = face.OutwardNormals;

        // Is the projection inside the convex polygon?
        bool insidePoly = true;
        for (int i = 0; i < count; i++)
        {
            if (Vector3.Dot(proj - verts[i], outward[i]) > 1e-4f)
            {
                insidePoly = false;
                break;
            }
        }

        if (insidePoly)
            return signed * signed; // perpendicular distance squared to the face

        // Otherwise nearest point on the polygon boundary (min over edge segments).
        Vector3[] edgeDirs = face.EdgeDirs;
        float[] edgeInvLen2 = face.EdgeInvLen2;
        float bestSq = float.MaxValue;
        for (int i = 0; i < count; i++)
        {
            Vector3 a = verts[i];
            float invLen2 = edgeInvLen2[i];
            float dSq;
            if (invLen2 == 0f)
            {
                dSq = Vector3.DistanceSquared(p, a);
            }
            else
            {
                Vector3 ab = edgeDirs[i];
                float t = Vector3.Dot(p - a, ab) * invLen2;
                if (t < 0f) t = 0f; else if (t > 1f) t = 1f;
                Vector3 diff = p - (a + ab * t);
                dSq = diff.LengthSquared();
            }
            if (dSq < bestSq) bestSq = dSq;
        }
        return bestSq;
    }
}
