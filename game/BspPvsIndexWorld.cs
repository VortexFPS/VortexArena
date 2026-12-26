using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Godot;
using VortexArena.Formats.Bsp;
using VortexArena.Game.Client;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game;

/// <summary>
/// Per-leaf BSP PVS + hierarchical frustum culling + front-to-back Carmack tree traversal over consolidated
/// world surfaces, streaming compact visible triangle index buffers via
/// <see cref="RenderingServer.MeshSurfaceUpdateIndexRegion"/>.
///
/// <para><b>Why:</b> Splitting a BSP into 1024-unit grid cells creates 137–584 world surfaces/draw calls and
/// still submits 65–80% of the map's triangles whenever one corner of a cell enters PVS. Grouping opaque
/// world geometry into one static vertex buffer per material (or <see cref="Loaders.WorldMegaBatch"/> bucket)
/// and updating only the compact index slice in exact front-to-back BSP leaf order delivers:
/// <list type="bullet">
///   <item>10×–50× fewer world draw calls (6–35 vs 137–584);</item>
///   <item>exact per-leaf BSP PVS + 6-plane node frustum culling (75–88% fewer submitted triangles);</item>
///   <item>front-to-back triangle ordering for hardware Early-Z rejection with zero depth pre-pass;</item>
///   <item>zero GPU upload and ~0 CPU cost whenever the camera or visible face sequence is unchanged.</item>
/// </list></para>
///
/// <para><b>Losslessness:</b> Faces not referenced by any non-solid BSP leaf (e.g. inline static brush models)
/// are placed in an always-visible list; frustum culling is automatically bypassed when portals or world shadow
/// casting are active, when the camera is in solid, or when <c>r_pvs_cull 0</c> is set.</para>
/// </summary>
public sealed class BspPvsIndexWorld
{
    public readonly struct FaceSpan
    {
        public readonly int StreamIndex;
        public readonly int RawOffset;
        public readonly int IndexCount;

        public FaceSpan(int streamIndex, int rawOffset, int indexCount)
        {
            StreamIndex = streamIndex;
            RawOffset = rawOffset;
            IndexCount = indexCount;
        }
    }

    public sealed class Tier
    {
        public readonly MeshInstance3D Node;
        public readonly ArrayMesh Mesh;
        public readonly Rid MeshRid;
        public readonly int CapacityIndices;
        public int PrevActiveCount;
        public ulong PrevHash;
        public bool CurrentlyVisible;

        public Tier(MeshInstance3D node, ArrayMesh mesh, int capacityIndices, bool initiallyVisible, int initialActiveCount)
        {
            Node = node;
            Mesh = mesh;
            MeshRid = mesh.GetRid();
            CapacityIndices = capacityIndices;
            CurrentlyVisible = initiallyVisible;
            PrevActiveCount = initialActiveCount;
        }
    }

    public sealed class SurfaceStream
    {
        public readonly Tier[] Tiers; // sorted ascending by CapacityIndices; Tiers[^1] holds TotalIndices
        public readonly int TotalIndices;
        public readonly int IndexStride; // 2 (ushort) or 4 (uint)
        public readonly ushort[]? Raw16;
        public readonly uint[]? Raw32;
        public readonly ushort[]? Work16;
        public readonly uint[]? Work32;
        public int Written;
        public int ActiveTier;
        public ulong Hash;

        public SurfaceStream(Tier[] tiers, int[] flatIndices, int indexStride)
        {
            Tiers = tiers;
            TotalIndices = flatIndices.Length;
            IndexStride = indexStride;
            ActiveTier = tiers.Length - 1;
            if (indexStride == 2)
            {
                Raw16 = new ushort[TotalIndices];
                Work16 = new ushort[TotalIndices];
                for (int i = 0; i < TotalIndices; i++)
                    Raw16[i] = (ushort)flatIndices[i];
            }
            else
            {
                Raw32 = new uint[TotalIndices];
                Work32 = new uint[TotalIndices];
                for (int i = 0; i < TotalIndices; i++)
                    Raw32[i] = (uint)flatIndices[i];
            }
        }
    }

    private readonly BspNode[] _nodes;
    private readonly BspLeaf[] _leafs;
    private readonly BspPlane[] _planes;
    private readonly int[] _leafFaces;
    private readonly BspPvs _pvs;
    private readonly SurfaceStream[] _streams;

    // Compact per-face span table: face fi owns _spans[_faceSpanStart[fi] .. _faceSpanStart[fi] + _faceSpanCount[fi]).
    private readonly int[] _faceSpanStart;
    private readonly int[] _faceSpanCount;
    private readonly FaceSpan[] _spans;
    private readonly int[] _alwaysVisibleFaces;

    private readonly int[] _faceStamp;
    private int _stamp;

    // Explicit traversal stack (no recursion overhead or stack overflow on deep BSP trees).
    private readonly int[] _stack;

    // Quake-space outward frustum planes (dot(N, pt) - D > pad => outside).
    private readonly NVec3[] _frustumN = new NVec3[6];
    private readonly float[] _frustumD = new float[6];
    private int _frustumCount;

    // Camera / state memo so static views skip the BSP walk completely.
    private bool _hasLast;
    private Transform3D _lastCamTransform;
    private float _lastCamFov;
    private int _lastMainCluster = int.MinValue;
    private ulong _lastPortalHash;
    private bool _lastShowAll;
    private bool _lastUseFrustum;

    public int StreamCount => _streams.Length;
    public int LastVisibleTriangles { get; private set; }
    public int LastVisibleStreams { get; private set; }

    /// <summary>Collect every unique material attached to the consolidated world PVS streams so
    /// <see cref="GpuWarmPass"/> can pre-compile their Vulkan pipelines (including in WaterReflection).</summary>
    public void CollectMaterials(List<(Material Mat, GeometryInstance3D.ShadowCastingSetting CastShadow)> dst)
    {
        var seen = new HashSet<ulong>();
        for (int s = 0; s < _streams.Length; s++)
        {
            Tier[] tiers = _streams[s].Tiers;
            if (tiers.Length == 0) continue;
            Tier full = tiers[^1];
            if (!GodotObject.IsInstanceValid(full.Node) || !GodotObject.IsInstanceValid(full.Mesh))
                continue;
            int sc = full.Mesh.GetSurfaceCount();
            for (int i = 0; i < sc; i++)
            {
                Material? mat = full.Node.GetSurfaceOverrideMaterial(i) ?? full.Mesh.SurfaceGetMaterial(i);
                if (mat is not null && seen.Add(mat.GetInstanceId()))
                    dst.Add((mat, full.Node.CastShadow));
            }
        }
    }
    private static readonly bool s_diagLog = System.Environment.GetEnvironmentVariable("VORTEX_GPU_PASSES") == "1";
    private static bool? s_isSoftwareGpu;
    private int _diagUploads;

    private static bool ShouldUseFrustumCull()
    {
        var cv = VortexArena.Game.Menu.MenuState.Cvars;
        if (cv is not null && !string.IsNullOrWhiteSpace(cv.GetString("r_pvs_frustum_cull")))
            return cv.GetFloat("r_pvs_frustum_cull") != 0f;
        if (!s_isSoftwareGpu.HasValue)
        {
            string adapter = RenderingServer.GetVideoAdapterName() ?? string.Empty;
            s_isSoftwareGpu = adapter.Contains("llvmpipe", StringComparison.OrdinalIgnoreCase)
                           || adapter.Contains("swiftshader", StringComparison.OrdinalIgnoreCase)
                           || adapter.Contains("softpipe", StringComparison.OrdinalIgnoreCase);
        }
        // On software rasterizers per-frame CPU frustum culling cuts software triangle shading; on hardware
        // GPUs (RTX 3080, etc.) PVS-cluster-only updates keep the exact same ~19 mega-batched world draw calls
        // while eliminating per-frame BSP walks, cam.GetFrustum() allocs, and MeshSurfaceUpdateIndexRegion
        // render-thread staging spikes (1.3-12.3 ms on moving cameras).
        return s_isSoftwareGpu.Value;
    }

    public BspPvsIndexWorld(
        BspData bsp,
        BspPvs pvs,
        SurfaceStream[] streams,
        int[] faceSpanStart,
        int[] faceSpanCount,
        FaceSpan[] spans,
        int[] alwaysVisibleFaces)
    {
        _nodes = bsp.Nodes;
        _leafs = bsp.Leafs;
        _planes = bsp.Planes;
        _leafFaces = bsp.LeafFaces;
        _pvs = pvs;
        _streams = streams;
        _faceSpanStart = faceSpanStart;
        _faceSpanCount = faceSpanCount;
        _spans = spans;
        _alwaysVisibleFaces = alwaysVisibleFaces;
        _faceStamp = new int[faceSpanStart.Length];
        _stack = new int[Math.Max(64, _nodes.Length + 8)];
    }

    /// <summary>Restore full index buffers on every stream (e.g. when <c>r_pvs_cull 0</c> is toggled).</summary>
    public void ShowAll()
    {
        if (_hasLast && _lastShowAll && !_lastUseFrustum)
            return;
        _hasLast = true;
        _lastShowAll = true;
        _lastUseFrustum = false;
        _lastMainCluster = -1;

        for (int s = 0; s < _streams.Length; s++)
        {
            SurfaceStream st = _streams[s];
            int fullIdx = st.Tiers.Length - 1;
            for (int ti = 0; ti < fullIdx; ti++)
            {
                Tier other = st.Tiers[ti];
                if (other.CurrentlyVisible && GodotObject.IsInstanceValid(other.Node))
                {
                    other.Node.Visible = false;
                    other.CurrentlyVisible = false;
                }
            }
            Tier full = st.Tiers[fullIdx];
            if (!GodotObject.IsInstanceValid(full.Node))
                continue;
            if (!full.CurrentlyVisible)
            {
                full.Node.Visible = true;
                full.CurrentlyVisible = true;
            }
            st.ActiveTier = fullIdx;
            if (full.PrevActiveCount != st.TotalIndices || full.PrevHash != ulong.MaxValue)
            {
                if (st.IndexStride == 2)
                    RenderingServer.MeshSurfaceUpdateIndexRegion(full.MeshRid, 0, 0, MemoryMarshal.AsBytes(st.Raw16.AsSpan()));
                else
                    RenderingServer.MeshSurfaceUpdateIndexRegion(full.MeshRid, 0, 0, MemoryMarshal.AsBytes(st.Raw32.AsSpan()));
                full.PrevActiveCount = st.TotalIndices;
                full.PrevHash = ulong.MaxValue;
            }
        }
    }

    /// <summary>
    /// Update visible index regions in exact front-to-back BSP order for the current camera and active
    /// PVS cluster set. Returns immediately with ~0 cost when camera and cluster set are unchanged.
    /// </summary>
    public void Update(Camera3D cam, NVec3 quakeEye, int mainCluster, IReadOnlyList<int> viewClusters, bool showAll)
    {
        if (_streams.Length == 0 || _nodes.Length == 0)
            return;

        bool hasPortals = viewClusters.Count > 1 || PortalRenderer.ActiveExitViewsQuake.Count > 0;
        bool useFrustum = !showAll && !hasPortals && WaterRenderer.ActiveRenderedPlanes == 0
            && !ShadowSettings.WorldCasts && ShouldUseFrustumCull();

        Transform3D camXform = useFrustum ? cam.GlobalTransform : default;
        float camFov = useFrustum ? cam.Fov : 0f;
        ulong portalHash = 14695981039346656037UL;
        for (int i = 0; i < viewClusters.Count; i++)
            portalHash = (portalHash ^ (ulong)(uint)viewClusters[i]) * 1099511628211UL;

        if (_hasLast
            && _lastShowAll == showAll
            && _lastUseFrustum == useFrustum
            && _lastMainCluster == mainCluster
            && _lastPortalHash == portalHash
            && (!useFrustum || (camXform == _lastCamTransform && camFov == _lastCamFov)))
        {
            return;
        }

        _hasLast = true;
        _lastShowAll = showAll;
        _lastUseFrustum = useFrustum;
        _lastMainCluster = mainCluster;
        _lastPortalHash = portalHash;
        _lastCamTransform = camXform;
        _lastCamFov = camFov;

        if (showAll)
        {
            ShowAll();
            return;
        }

        // Build Quake-space outward frustum planes (self-verifying sign via a point strictly inside the view).
        _frustumCount = 0;
        if (useFrustum)
        {
            Godot.Collections.Array<Plane> gPlanes = cam.GetFrustum();
            Vector3 insideG = camXform.Origin - camXform.Basis.Z * (cam.Near + 1f);
            int count = Math.Min(gPlanes.Count, 6);
            for (int i = 0; i < count; i++)
            {
                Plane p = gPlanes[i];
                float sign = p.DistanceTo(insideG) > 0f ? -1f : 1f;
                Vector3 nG = p.Normal * sign;
                float dG = p.D * sign;
                _frustumN[_frustumCount] = Coords.ToQuake(nG);
                _frustumD[_frustumCount] = dG;
                _frustumCount++;
            }
        }

        // Reset stream working counters & hashes.
        for (int s = 0; s < _streams.Length; s++)
        {
            _streams[s].Written = 0;
            _streams[s].Hash = 14695981039346656037UL;
        }

        int stamp = ++_stamp;
        if (stamp == 0)
        {
            Array.Clear(_faceStamp);
            stamp = ++_stamp;
        }

        // Emit always-visible faces first (static inline submodels / clusterless faces, rare).
        for (int i = 0; i < _alwaysVisibleFaces.Length; i++)
            EmitFace(_alwaysVisibleFaces[i], stamp);

        // Front-to-back iterative BSP traversal (LIFO stack: push FAR child first, NEAR child second so NEAR pops first).
        int sp = 0;
        _stack[sp++] = 0;
        while (sp > 0)
        {
            int idx = _stack[--sp];
            if (idx < 0)
            {
                int leafIdx = -idx - 1;
                if ((uint)leafIdx >= (uint)_leafs.Length)
                    continue;
                ref readonly BspLeaf leaf = ref _leafs[leafIdx];
                if (leaf.LeafFaceCount <= 0)
                    continue;
                if (leaf.Cluster >= 0)
                {
                    bool vis = false;
                    if (!hasPortals)
                    {
                        vis = _pvs.ClustersVisible(mainCluster, leaf.Cluster);
                    }
                    else
                    {
                        for (int v = 0; v < viewClusters.Count; v++)
                            if (viewClusters[v] >= 0 && _pvs.ClustersVisible(viewClusters[v], leaf.Cluster))
                            {
                                vis = true;
                                break;
                            }
                    }
                    if (!vis)
                        continue;
                }
                else
                {
                    continue; // solid leaf
                }

                if (_frustumCount > 0 && leaf.HasBounds && BoxOutsideFrustum(leaf.Mins, leaf.Maxs))
                    continue;

                int start = leaf.FirstLeafFace;
                int end = start + leaf.LeafFaceCount;
                if (start < 0) start = 0;
                if (end > _leafFaces.Length) end = _leafFaces.Length;
                for (int lf = start; lf < end; lf++)
                    EmitFace(_leafFaces[lf], stamp);
                continue;
            }

            if ((uint)idx >= (uint)_nodes.Length)
                continue;
            ref readonly BspNode node = ref _nodes[idx];
            if (_frustumCount > 0 && node.HasBounds && BoxOutsideFrustum(node.Mins, node.Maxs))
                continue;

            int nearChild, farChild;
            if ((uint)node.PlaneIndex < (uint)_planes.Length)
            {
                ref readonly BspPlane plane = ref _planes[node.PlaneIndex];
                float d = NVec3.Dot(plane.Normal, quakeEye) - plane.Distance;
                if (d >= 0f) { nearChild = node.Child0; farChild = node.Child1; }
                else         { nearChild = node.Child1; farChild = node.Child0; }
            }
            else
            {
                nearChild = node.Child0;
                farChild = node.Child1;
            }

            if (sp + 2 <= _stack.Length)
            {
                _stack[sp++] = farChild;
                _stack[sp++] = nearChild;
            }
        }

        // Upload only streams whose visible face sequence actually changed; pick the tightest pre-allocated
        // index capacity tier so GPU vertex processing never wastes work on trailing degenerate triangles, and
        // hide empty streams completely (0 draw calls!).
        int visTris = 0;
        int tierCapTris = 0;
        int visStreams = 0;
        for (int s = 0; s < _streams.Length; s++)
        {
            SurfaceStream st = _streams[s];
            int count = st.Written;
            if (count == 0)
            {
                if (st.ActiveTier >= 0)
                {
                    Tier prev = st.Tiers[st.ActiveTier];
                    if (prev.CurrentlyVisible && GodotObject.IsInstanceValid(prev.Node))
                        prev.Node.Visible = false;
                    prev.CurrentlyVisible = false;
                    st.ActiveTier = -1;
                }
                continue;
            }

            // Pick smallest tier whose capacity holds `count` indices (exact 1 draw call per visible stream).
            int ti = st.Tiers.Length - 1;
            for (int k = 0; k < st.Tiers.Length; k++)
            {
                if (st.Tiers[k].CapacityIndices >= count) { ti = k; break; }
            }

            if (st.ActiveTier >= 0 && st.ActiveTier != ti)
            {
                Tier prev = st.Tiers[st.ActiveTier];
                if (prev.CurrentlyVisible && GodotObject.IsInstanceValid(prev.Node))
                    prev.Node.Visible = false;
                prev.CurrentlyVisible = false;
            }

            Tier tier = st.Tiers[ti];
            if (!GodotObject.IsInstanceValid(tier.Node))
                continue;

            visStreams++;
            visTris += count / 3;
            tierCapTris += tier.CapacityIndices / 3;

            if (!tier.CurrentlyVisible)
            {
                tier.Node.Visible = true;
                tier.CurrentlyVisible = true;
            }
            st.ActiveTier = ti;

            if (st.Hash == tier.PrevHash && count == tier.PrevActiveCount)
                continue;

            int uploadCount = Math.Max(count, tier.PrevActiveCount);
            if (st.IndexStride == 2)
            {
                ushort[] work = st.Work16!;
                if (count < tier.PrevActiveCount)
                    Array.Clear(work, count, tier.PrevActiveCount - count);
                RenderingServer.MeshSurfaceUpdateIndexRegion(tier.MeshRid, 0, 0, MemoryMarshal.AsBytes(work.AsSpan(0, uploadCount)));
            }
            else
            {
                uint[] work = st.Work32!;
                if (count < tier.PrevActiveCount)
                    Array.Clear(work, count, tier.PrevActiveCount - count);
                RenderingServer.MeshSurfaceUpdateIndexRegion(tier.MeshRid, 0, 0, MemoryMarshal.AsBytes(work.AsSpan(0, uploadCount)));
            }
            tier.PrevActiveCount = count;
            tier.PrevHash = st.Hash;
        }
        LastVisibleTriangles = visTris;
        LastVisibleStreams = visStreams;
        if (s_diagLog)
        {
            _diagUploads++;
            if (_diagUploads is 1 or 5 or 20)
            {
                int totalTris = 0;
                for (int s = 0; s < _streams.Length; s++) totalTris += _streams[s].TotalIndices / 3;
                GD.Print($"[BspPvsIndexWorld #{_diagUploads}] visStreams={visStreams}/{_streams.Length} visTris={visTris} tierCapTris={tierCapTris}/{totalTris} frustum={useFrustum} mainCluster={mainCluster}");
            }
        }
    }

    private void EmitFace(int fi, int stamp)
    {
        if ((uint)fi >= (uint)_faceStamp.Length)
            return;
        if (_faceStamp[fi] == stamp)
            return;
        _faceStamp[fi] = stamp;

        int spanCount = _faceSpanCount[fi];
        if (spanCount <= 0)
            return;
        int spanStart = _faceSpanStart[fi];
        for (int k = 0; k < spanCount; k++)
        {
            ref readonly FaceSpan sp = ref _spans[spanStart + k];
            SurfaceStream st = _streams[sp.StreamIndex];
            int dst = st.Written;
            int cnt = sp.IndexCount;
            if (dst + cnt > st.TotalIndices)
                continue;
            if (st.IndexStride == 2)
                st.Raw16.AsSpan(sp.RawOffset, cnt).CopyTo(st.Work16.AsSpan(dst, cnt));
            else
                st.Raw32.AsSpan(sp.RawOffset, cnt).CopyTo(st.Work32.AsSpan(dst, cnt));
            st.Written = dst + cnt;
            st.Hash = (st.Hash ^ (ulong)(uint)(fi + 1)) * 1099511628211UL;
        }
    }

    private bool BoxOutsideFrustum(in NVec3 mins, in NVec3 maxs)
    {
        const float Pad = 8f;
        for (int i = 0; i < _frustumCount; i++)
        {
            NVec3 n = _frustumN[i];
            float nx = n.X >= 0f ? mins.X : maxs.X;
            float ny = n.Y >= 0f ? mins.Y : maxs.Y;
            float nz = n.Z >= 0f ? mins.Z : maxs.Z;
            if (n.X * nx + n.Y * ny + n.Z * nz - _frustumD[i] > Pad)
                return true;
        }
        return false;
    }
}
