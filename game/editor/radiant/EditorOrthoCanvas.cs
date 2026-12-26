using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using Godot;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Editor.Hud;
using VortexArena.Game.Vmap;
using NVec2 = System.Numerics.Vector2;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Editor.Radiant;

/// <summary>
/// Shared 3D geometry/link cache across all orthographic panes in <see cref="EditorRadiantWorkspace"/> so
/// brush face windings, bounds, entity links, and jump-pad arcs are computed at most once per
/// <c>(VmapDocument, GeometryVersion)</c> instead of once per pane per redraw.
/// </summary>
public sealed class RadiantDocumentRenderCache
{
    public sealed record CachedBrush(
        VmapBrush Brush,
        NVec3 Mins,
        NVec3 Maxs,
        NVec3[][] Windings,
        NVec3[] EdgePairs,
        bool IsTrigger,
        bool IsEntityBrush);

    public sealed record CachedPatch(VmapPatch Patch, NVec3 Mins, NVec3 Maxs);

    private VmapDocument? _doc;
    private int _geomVersion = -1;

    private const int AsyncBrushThreshold = 4096;
    private readonly record struct AsyncBrushInput(
        VmapBrush Brush,
        CachedBrushGeom? Cached,
        ulong PlaneHash,
        int PlaneStart,
        int PlaneCount,
        bool IsTrigger,
        bool IsEntityBrush);

    private sealed record AsyncBuildOutput(
        List<CachedBrush> Brushes,
        List<(VmapBrush Brush, CachedBrushGeom Geom)> NewGeoms,
        List<CachedPatch> Patches,
        List<VmapEntityLink> Links,
        List<JumpPadArc> JumpPadArcs);

    private VmapDocument? _pendingDoc;
    private int _pendingGeomVersion = -1;
    private System.Threading.CancellationTokenSource? _pendingCts;
    private System.Threading.Tasks.Task<AsyncBuildOutput?>? _pendingTask;

    public List<CachedBrush> Brushes { get; } = new();
    public List<CachedPatch> Patches { get; } = new();
    public List<VmapEntityLink> Links { get; } = new();
    public List<JumpPadArc> JumpPadArcs { get; } = new();

    public void Clear()
    {
        CancelPending();
        _doc = null;
        _geomVersion = -1;
        Brushes.Clear();
        Patches.Clear();
        Links.Clear();
        JumpPadArcs.Clear();
    }

    private void CancelPending()
    {
        if (_pendingCts is not null)
        {
            try { _pendingCts.Cancel(); }
            catch (ObjectDisposedException) { }
            _pendingCts.Dispose();
            _pendingCts = null;
        }
        _pendingTask = null;
        _pendingDoc = null;
        _pendingGeomVersion = -1;
    }

    private sealed class CachedBrushGeom
    {
        public ulong PlaneHash;
        public bool Valid;
        public NVec3 Mins;
        public NVec3 Maxs;
        public NVec3[][] Windings = Array.Empty<NVec3[]>();
        public NVec3[] EdgePairs = Array.Empty<NVec3>();
    }

    private static readonly ConditionalWeakTable<VmapBrush, CachedBrushGeom> s_brushGeomCache = new();

    private static ulong ComputeBrushPlaneHash(VmapBrush b)
    {
        ulong h = 14695981039346656037UL ^ (uint)b.Faces.Count;
        h *= 1099511628211UL;
        for (int i = 0; i < b.Faces.Count; i++)
        {
            VmapPlane p = b.Faces[i].Plane;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(p.Normal.X)) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(p.Normal.Y)) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(p.Normal.Z)) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(p.Dist)) * 1099511628211UL;
        }
        return h;
    }

    private static CachedBrushGeom BuildBrushGeomFromPlanes(VmapPlane[] planes, int start, int count, ulong sig)
    {
        var temp = new VmapBrush();
        temp.Faces.Capacity = count;
        for (int f = 0; f < count; f++)
            temp.Faces.Add(new VmapFace { Plane = planes[start + f] });

        NVec3[][] windings = VmapWinding.BuildBrushWindings(temp);
        NVec3 lo = new(float.MaxValue), hi = new(float.MinValue);
        bool any = false;
        for (int f = 0; f < windings.Length; f++)
        {
            NVec3[] w = windings[f];
            for (int v = 0; v < w.Length; v++)
            {
                lo = NVec3.Min(lo, w[v]);
                hi = NVec3.Max(hi, w[v]);
                any = true;
            }
        }
        return any
            ? new CachedBrushGeom
            {
                PlaneHash = sig,
                Valid = true,
                Mins = lo,
                Maxs = hi,
                Windings = windings,
                EdgePairs = BuildUniqueEdgePairs(windings),
            }
            : new CachedBrushGeom { PlaneHash = sig, Valid = false };
    }

    private static CachedBrushGeom GetOrBuildBrushGeom(VmapBrush b)
    {
        ulong sig = ComputeBrushPlaneHash(b);
        if (s_brushGeomCache.TryGetValue(b, out CachedBrushGeom? cached) && cached.PlaneHash == sig)
            return cached;

        NVec3[][] windings = VmapWinding.BuildBrushWindings(b);
        NVec3 lo = new(float.MaxValue), hi = new(float.MinValue);
        bool any = false;
        for (int f = 0; f < windings.Length; f++)
        {
            NVec3[] w = windings[f];
            for (int v = 0; v < w.Length; v++)
            {
                lo = NVec3.Min(lo, w[v]);
                hi = NVec3.Max(hi, w[v]);
                any = true;
            }
        }
        var entry = any
            ? new CachedBrushGeom
            {
                PlaneHash = sig,
                Valid = true,
                Mins = lo,
                Maxs = hi,
                Windings = windings,
                EdgePairs = BuildUniqueEdgePairs(windings),
            }
            : new CachedBrushGeom { PlaneHash = sig, Valid = false };
        s_brushGeomCache.AddOrUpdate(b, entry);
        return entry;
    }

    private static NVec3[] BuildUniqueEdgePairs(NVec3[][] windings)
    {
        int totalEdges = 0;
        for (int f = 0; f < windings.Length; f++)
            if (windings[f].Length >= 3)
                totalEdges += windings[f].Length;
        if (totalEdges == 0)
            return Array.Empty<NVec3>();

        // Fast zero-HashSet path for typical convex brushes (<= 64 half-edges, e.g. 6-face boxes have 24).
        if (totalEdges <= 64)
        {
            Span<ulong> keysA = stackalloc ulong[totalEdges];
            Span<ulong> keysB = stackalloc ulong[totalEdges];
            int unique = 0;
            var pairsBuf = new NVec3[totalEdges * 2];
            for (int f = 0; f < windings.Length; f++)
            {
                NVec3[] w = windings[f];
                if (w.Length < 3)
                    continue;
                NVec3 prev = w[w.Length - 1];
                for (int v = 0; v < w.Length; v++)
                {
                    NVec3 cur = w[v];
                    if ((cur - prev).LengthSquared() >= 1e-4f)
                    {
                        long ax = (long)MathF.Round(prev.X * 16f), ay = (long)MathF.Round(prev.Y * 16f), az = (long)MathF.Round(prev.Z * 16f);
                        long bx = (long)MathF.Round(cur.X * 16f), by = (long)MathF.Round(cur.Y * 16f), bz = (long)MathF.Round(cur.Z * 16f);
                        bool flip = ax > bx || (ax == bx && (ay > by || (ay == by && az > bz)));
                        ulong k1 = flip
                            ? (unchecked((ulong)bx) * 73856093UL) ^ (unchecked((ulong)by) * 19349663UL) ^ (unchecked((ulong)bz) * 83492791UL)
                            : (unchecked((ulong)ax) * 73856093UL) ^ (unchecked((ulong)ay) * 19349663UL) ^ (unchecked((ulong)az) * 83492791UL);
                        ulong k2 = flip
                            ? (unchecked((ulong)ax) * 2654435761UL) ^ (unchecked((ulong)ay) * 2246822519UL) ^ (unchecked((ulong)az) * 3266489917UL)
                            : (unchecked((ulong)bx) * 2654435761UL) ^ (unchecked((ulong)by) * 2246822519UL) ^ (unchecked((ulong)bz) * 3266489917UL);
                        bool dup = false;
                        for (int k = 0; k < unique; k++)
                        {
                            if (keysA[k] == k1 && keysB[k] == k2)
                            {
                                dup = true;
                                break;
                            }
                        }
                        if (!dup)
                        {
                            keysA[unique] = k1;
                            keysB[unique] = k2;
                            pairsBuf[unique * 2] = prev;
                            pairsBuf[unique * 2 + 1] = cur;
                            unique++;
                        }
                    }
                    prev = cur;
                }
            }
            if (unique == 0)
                return Array.Empty<NVec3>();
            int outLen = unique * 2;
            if (outLen == pairsBuf.Length)
                return pairsBuf;
            var trimmed = new NVec3[outLen];
            Array.Copy(pairsBuf, trimmed, outLen);
            return trimmed;
        }

        var seen = new HashSet<(long, long, long, long, long, long)>(totalEdges);
        var pairs = new List<NVec3>(totalEdges);
        for (int f = 0; f < windings.Length; f++)
        {
            NVec3[] w = windings[f];
            if (w.Length < 3)
                continue;
            NVec3 prev = w[w.Length - 1];
            for (int v = 0; v < w.Length; v++)
            {
                NVec3 cur = w[v];
                if ((cur - prev).LengthSquared() >= 1e-4f)
                {
                    long ax = (long)MathF.Round(prev.X * 16f), ay = (long)MathF.Round(prev.Y * 16f), az = (long)MathF.Round(prev.Z * 16f);
                    long bx = (long)MathF.Round(cur.X * 16f), by = (long)MathF.Round(cur.Y * 16f), bz = (long)MathF.Round(cur.Z * 16f);
                    bool flip = ax > bx || (ax == bx && (ay > by || (ay == by && az > bz)));
                    var key = flip ? (bx, by, bz, ax, ay, az) : (ax, ay, az, bx, by, bz);
                    if (seen.Add(key))
                    {
                        pairs.Add(prev);
                        pairs.Add(cur);
                    }
                }
                prev = cur;
            }
        }
        return pairs.ToArray();
    }

    public bool EnsureFresh(VmapDocument? doc, int geometryVersion, VmapVisibility? visibility)
    {
        if (doc is null)
        {
            if (_doc is null && _pendingTask is null)
                return false;
            Clear();
            return true;
        }

        if (ReferenceEquals(doc, _doc) && geometryVersion == _geomVersion)
        {
            CancelPending();
            return false;
        }

        // For huge maps (e.g. catharsis with 75k+ brushes), evaluate brush windings and edge pairs on a
        // worker thread so opening the Radiant workspace or editing a brush never freezes the main thread.
        int brushCount = doc.Brushes.Count;
        if (brushCount >= AsyncBrushThreshold)
        {
            if (_pendingTask is not null && ReferenceEquals(_pendingDoc, doc) && _pendingGeomVersion == geometryVersion)
            {
                if (!_pendingTask.IsCompleted)
                    return false;

                AsyncBuildOutput? built = null;
                try { built = _pendingTask.GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { }
                catch (Exception) { }
                CancelPending();
                if (built is null)
                    return false;

                _doc = doc;
                _geomVersion = geometryVersion;
                for (int i = 0; i < built.NewGeoms.Count; i++)
                {
                    (VmapBrush brush, CachedBrushGeom geom) = built.NewGeoms[i];
                    if (ComputeBrushPlaneHash(brush) == geom.PlaneHash)
                        s_brushGeomCache.AddOrUpdate(brush, geom);
                }
                Brushes.Clear();
                Brushes.AddRange(built.Brushes);
                Patches.Clear();
                Patches.AddRange(built.Patches);
                Links.Clear();
                Links.AddRange(built.Links);
                JumpPadArcs.Clear();
                JumpPadArcs.AddRange(built.JumpPadArcs);
                return true;
            }

            CancelPending();
            visibility?.SyncDocumentKinds(doc);

            var asyncEntityIds = new HashSet<int>();
            var asyncTriggerIds = new HashSet<int>();
            foreach (VmapEntity e in doc.Entities)
            {
                if (!e.IsBrushEntity || string.Equals(e.ClassName, "worldspawn", StringComparison.OrdinalIgnoreCase))
                    continue;
                bool isTrigger = VmapVisibility.IsTriggerEntity(e);
                foreach (int bid in e.BrushIds)
                {
                    asyncEntityIds.Add(bid);
                    if (isTrigger)
                        asyncTriggerIds.Add(bid);
                }
            }

            // Capture immutable plane snapshots for any uncached brush and immutable patch bounds on the main
            // thread so the worker never reads mutable live VmapBrush.Faces or VmapPatch.Controls.
            var brushInputs = new AsyncBrushInput[brushCount];
            var flatPlanes = new List<VmapPlane>();
            for (int i = 0; i < brushCount; i++)
            {
                VmapBrush b = doc.Brushes[i];
                bool isTrig = asyncTriggerIds.Contains(b.Id) || (visibility?.IsTriggerBrush(b) ?? false);
                bool isEnt = b.SubmodelIndex != 0 || asyncEntityIds.Contains(b.Id);
                ulong sig = ComputeBrushPlaneHash(b);
                if (s_brushGeomCache.TryGetValue(b, out CachedBrushGeom? cached) && cached.PlaneHash == sig)
                {
                    brushInputs[i] = new AsyncBrushInput(b, cached, sig, 0, 0, isTrig, isEnt);
                }
                else
                {
                    int start = flatPlanes.Count;
                    int count = b.Faces.Count;
                    for (int f = 0; f < count; f++)
                        flatPlanes.Add(b.Faces[f].Plane);
                    brushInputs[i] = new AsyncBrushInput(b, null, sig, start, count, isTrig, isEnt);
                }
            }
            VmapPlane[] planeSnap = flatPlanes.Count > 0 ? flatPlanes.ToArray() : Array.Empty<VmapPlane>();

            var patchSnap = new List<CachedPatch>(doc.Patches.Count);
            for (int i = 0; i < doc.Patches.Count; i++)
            {
                VmapPatch p = doc.Patches[i];
                if (p.Controls.Count == 0)
                    continue;
                NVec3 lo = p.Controls[0], hi = p.Controls[0];
                for (int k = 1; k < p.Controls.Count; k++)
                {
                    lo = NVec3.Min(lo, p.Controls[k]);
                    hi = NVec3.Max(hi, p.Controls[k]);
                }
                patchSnap.Add(new CachedPatch(p, lo, hi));
            }
            var linksSnap = new List<VmapEntityLink>(VmapEntityLinks.ResolveLinks(doc));
            List<JumpPadArc> arcsSnap = VmapEntityLinks.ComputeAllJumpPadArcs(doc);

            var cts = new System.Threading.CancellationTokenSource();
            System.Threading.CancellationToken token = cts.Token;
            _pendingCts = cts;
            _pendingDoc = doc;
            _pendingGeomVersion = geometryVersion;
            _pendingTask = System.Threading.Tasks.Task.Run<AsyncBuildOutput?>(() =>
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    var builtBrushes = new CachedBrush?[brushInputs.Length];
                    var builtGeoms = new CachedBrushGeom?[brushInputs.Length];
                    var opts = new System.Threading.Tasks.ParallelOptions
                    {
                        CancellationToken = token,
                        MaxDegreeOfParallelism = Math.Max(1, Math.Min(System.Environment.ProcessorCount - 1, 4)),
                    };
                    System.Threading.Tasks.Parallel.For(0, brushInputs.Length, opts, i =>
                    {
                        AsyncBrushInput inp = brushInputs[i];
                        CachedBrushGeom geom;
                        if (inp.Cached is not null)
                        {
                            geom = inp.Cached;
                        }
                        else
                        {
                            geom = BuildBrushGeomFromPlanes(planeSnap, inp.PlaneStart, inp.PlaneCount, inp.PlaneHash);
                            builtGeoms[i] = geom;
                        }
                        if (!geom.Valid)
                            return;
                        builtBrushes[i] = new CachedBrush(inp.Brush, geom.Mins, geom.Maxs, geom.Windings, geom.EdgePairs, inp.IsTrigger, inp.IsEntityBrush);
                    });
                    token.ThrowIfCancellationRequested();
                    var brushList = new List<CachedBrush>(brushInputs.Length);
                    var newGeoms = new List<(VmapBrush, CachedBrushGeom)>();
                    for (int i = 0; i < builtBrushes.Length; i++)
                    {
                        if (builtBrushes[i] is { } cb)
                            brushList.Add(cb);
                        if (builtGeoms[i] is { } bg)
                            newGeoms.Add((brushInputs[i].Brush, bg));
                    }
                    return new AsyncBuildOutput(brushList, newGeoms, patchSnap, linksSnap, arcsSnap);
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
            });
            return false;
        }

        CancelPending();
        _doc = doc;
        _geomVersion = geometryVersion;

        Brushes.Clear();
        Patches.Clear();
        Links.Clear();
        JumpPadArcs.Clear();

        visibility?.SyncDocumentKinds(doc);

        var entityBrushIds = new HashSet<int>();
        var triggerBrushIds = new HashSet<int>();
        foreach (VmapEntity e in doc.Entities)
        {
            if (!e.IsBrushEntity || string.Equals(e.ClassName, "worldspawn", StringComparison.OrdinalIgnoreCase))
                continue;
            bool isTrigger = VmapVisibility.IsTriggerEntity(e);
            foreach (int bid in e.BrushIds)
            {
                entityBrushIds.Add(bid);
                if (isTrigger)
                    triggerBrushIds.Add(bid);
            }
        }

        if (brushCount >= 64)
        {
            var built = new CachedBrush?[brushCount];
            var syncNewGeoms = new (VmapBrush Brush, CachedBrushGeom Geom)?[brushCount];
            var inputs = new (VmapBrush Brush, CachedBrushGeom? Cached, ulong Hash, bool IsTrig, bool IsEnt)[brushCount];
            for (int i = 0; i < brushCount; i++)
            {
                VmapBrush b = doc.Brushes[i];
                ulong sig = ComputeBrushPlaneHash(b);
                bool isTrig = triggerBrushIds.Contains(b.Id) || (visibility?.IsTriggerBrush(b) ?? false);
                bool isEnt = b.SubmodelIndex != 0 || entityBrushIds.Contains(b.Id);
                CachedBrushGeom? cached = s_brushGeomCache.TryGetValue(b, out CachedBrushGeom? hit) && hit.PlaneHash == sig
                    ? hit
                    : null;
                inputs[i] = (b, cached, sig, isTrig, isEnt);
            }
            var opts = new System.Threading.Tasks.ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, Math.Min(System.Environment.ProcessorCount, 8)),
            };
            System.Threading.Tasks.Parallel.For(0, brushCount, opts, i =>
            {
                var inp = inputs[i];
                CachedBrushGeom geom;
                if (inp.Cached is not null)
                {
                    geom = inp.Cached;
                }
                else
                {
                    NVec3[][] windings = VmapWinding.BuildBrushWindings(inp.Brush);
                    NVec3 lo = new(float.MaxValue), hi = new(float.MinValue);
                    bool any = false;
                    for (int f = 0; f < windings.Length; f++)
                    {
                        NVec3[] w = windings[f];
                        for (int v = 0; v < w.Length; v++)
                        {
                            lo = NVec3.Min(lo, w[v]);
                            hi = NVec3.Max(hi, w[v]);
                            any = true;
                        }
                    }
                    geom = any
                        ? new CachedBrushGeom
                        {
                            PlaneHash = inp.Hash,
                            Valid = true,
                            Mins = lo,
                            Maxs = hi,
                            Windings = windings,
                            EdgePairs = BuildUniqueEdgePairs(windings),
                        }
                        : new CachedBrushGeom { PlaneHash = inp.Hash, Valid = false };
                    syncNewGeoms[i] = (inp.Brush, geom);
                }
                if (!geom.Valid)
                    return;
                built[i] = new CachedBrush(inp.Brush, geom.Mins, geom.Maxs, geom.Windings, geom.EdgePairs, inp.IsTrig, inp.IsEnt);
            });
            Brushes.Capacity = Math.Max(Brushes.Capacity, brushCount);
            for (int i = 0; i < brushCount; i++)
            {
                if (syncNewGeoms[i] is { } ng)
                    s_brushGeomCache.AddOrUpdate(ng.Brush, ng.Geom);
                if (built[i] is { } cb)
                    Brushes.Add(cb);
            }
        }
        else
        {
            for (int i = 0; i < brushCount; i++)
            {
                VmapBrush b = doc.Brushes[i];
                CachedBrushGeom geom = GetOrBuildBrushGeom(b);
                if (!geom.Valid)
                    continue;
                bool isTrig = triggerBrushIds.Contains(b.Id) || (visibility?.IsTriggerBrush(b) ?? false);
                bool isEnt = b.SubmodelIndex != 0 || entityBrushIds.Contains(b.Id);
                Brushes.Add(new CachedBrush(b, geom.Mins, geom.Maxs, geom.Windings, geom.EdgePairs, isTrig, isEnt));
            }
        }

        foreach (VmapPatch p in doc.Patches)
        {
            if (p.Controls.Count == 0)
                continue;
            NVec3 lo = p.Controls[0], hi = p.Controls[0];
            for (int i = 1; i < p.Controls.Count; i++)
            {
                lo = NVec3.Min(lo, p.Controls[i]);
                hi = NVec3.Max(hi, p.Controls[i]);
            }
            Patches.Add(new CachedPatch(p, lo, hi));
        }

        Links.AddRange(VmapEntityLinks.ResolveLinks(doc));
        JumpPadArcs.AddRange(VmapEntityLinks.ComputeAllJumpPadArcs(doc));

        return true;
    }
}

/// <summary>Live visual settings snapshot shared across all <see cref="EditorOrthoCanvas"/> panes.</summary>
public readonly record struct RadiantCanvasViewState
{
    public RadiantCanvasViewState()
    {
    }

    public float VisualGridSize { get; init; } = 64f;
    public int GridMajorInterval { get; init; } = 8;
    public float WireAlpha { get; init; } = 0.72f;
    public EditorUnitMode UnitMode { get; init; } = EditorUnitMode.GameUnits;
    public EditorSizeLabelMode SizeLabelMode { get; init; } = EditorSizeLabelMode.Always;
    public bool ShowEntityLinks { get; init; } = true;
    public bool ShowJumpPadArcs { get; init; } = true;
    public bool ColorblindAxes { get; init; }
    public bool ShowPlainEntityLabels { get; init; } = true;
    public bool HasCamera { get; init; }
    public NVec3 CameraPosQuake { get; init; }
    public NVec3 CameraForwardQuake { get; init; } = NVec3.UnitX;
    public NVec3 CameraRightQuake { get; init; } = -NVec3.UnitY;
    public NVec3 CameraUpQuake { get; init; } = NVec3.UnitZ;
    public float CameraFovDeg { get; init; } = 90f;
}

/// <summary>
/// Custom-drawn 2D orthographic viewport for the Radiant workspace (backlog R2 &amp; R3, overhaul plan §7).
///
/// Zero <c>_Process</c> overhead: redraws exclusively via <see cref="CanvasItem.QueueRedraw"/> on pointer
/// events, resize, or version changes pushed from <see cref="EditorRadiantWorkspace"/>.
/// </summary>
public sealed partial class EditorOrthoCanvas : Control
{
    public const float BaseHeaderHeight = 22f;
    public const float BaseTopRulerHeight = 18f;
    public const float BaseLeftRulerWidth = 40f;

    private static readonly Color BgDefault = new(0.051f, 0.071f, 0.102f, 1f);
    private static readonly Color BgHighContrast = new(0.024f, 0.035f, 0.055f, 1f);
    private static readonly Color RulerBg = new(0.039f, 0.055f, 0.082f, 1f);
    private static readonly Color GridMinorColor = new(0.118f, 0.161f, 0.231f, 0.65f);
    private static readonly Color GridMajorColor = new(0.188f, 0.255f, 0.357f, 0.85f);
    private static readonly Color StructuralBrushColor = new(0.569f, 0.659f, 0.773f, 0.85f);
    private static readonly Color DetailBrushColor = new(0.322f, 0.718f, 0.808f, 0.85f);
    private static readonly Color EntityBrushColor = new(0.451f, 0.671f, 0.945f, 0.88f);
    private static readonly Color TriggerBrushColor = new(0.925f, 0.706f, 0.298f, 0.78f);
    private static readonly Color ToolBrushColor = new(0.686f, 0.545f, 0.863f, 0.68f);
    private static readonly Color PatchWireColor = new(0.376f, 0.816f, 0.635f, 0.82f);
    private static readonly Color LinkTriggerColor = new(1.000f, 0.780f, 0.251f, 0.88f);
    private static readonly Color LinkTeleporterColor = new(0.851f, 0.400f, 1.000f, 0.90f);
    private static readonly Color LinkJumpPadColor = new(0.251f, 0.922f, 1.000f, 0.85f);
    private static readonly Color LinkGenericColor = new(1.000f, 0.549f, 0.902f, 0.80f);
    private static readonly Color ArcClearColor = new(0.302f, 0.949f, 0.651f, 0.92f);
    private static readonly Color ArcBlockedColor = new(1.000f, 0.380f, 0.365f, 0.95f);
    private static readonly Color ClipLineColor = new(1.000f, 0.851f, 0.240f, 0.95f);

    private readonly StyleBoxFlat _pillBox = new() { AntiAliasing = true };
    private readonly HashSet<int> _selBrushSet = new();
    private readonly HashSet<int> _selPatchSet = new();
    private readonly HashSet<int> _selEntitySet = new();

    private float _hudScale = 1f;
    private bool _hovered;
    private bool _hasMousePos;
    private Vector2 _mouseLocalPos;
    private Rect2 _cycleChipRect;
    private Rect2 _maximizeChipRect;
    private bool _showCycleButton;
    private bool _isMaximized;
    private RadiantCanvasViewState _viewState = new();

    public EditorOrthoCanvas() : this(RadiantPaneAxis.TopXY, new EditorRadiantInteraction(), new RadiantDocumentRenderCache())
    {
    }

    public EditorOrthoCanvas(
        RadiantPaneAxis axis,
        EditorRadiantInteraction interaction,
        RadiantDocumentRenderCache renderCache)
    {
        ArgumentNullException.ThrowIfNull(interaction);
        ArgumentNullException.ThrowIfNull(renderCache);

        Viewport = new OrthoPaneViewport(axis);
        Interaction = interaction;
        RenderCache = renderCache;

        Name = $"OrthoPane_{RadiantPaneAxisInfo.ShortTitle(axis)}";
        ClipContents = true;
        FocusMode = FocusModeEnum.Click;
        MouseFilter = MouseFilterEnum.Stop;
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
        SizeFlagsVertical = SizeFlags.ExpandFill;
        CustomMinimumSize = new Vector2(140f, 110f);
        _pillBox.SetBorderWidthAll(1);

        MouseEntered += OnMouseEntered;
        MouseExited += OnMouseExited;
        Resized += QueueRedraw;
    }

    /// <summary>Orthographic projection and pan/zoom state for this pane.</summary>
    public OrthoPaneViewport Viewport { get; }

    /// <summary>Shared NetRadiant 2D mouse interaction engine.</summary>
    public EditorRadiantInteraction Interaction { get; }

    /// <summary>Shared cached brush windings, entity links, and jump-pad arcs.</summary>
    public RadiantDocumentRenderCache RenderCache { get; }

    /// <summary>Logical pane identifier derived from <see cref="OrthoPaneViewport.Axis"/>.</summary>
    public RadiantPaneId PaneId => RadiantPaneAxisInfo.ToPaneId(Viewport.Axis);

    /// <summary>Provider returning the active <see cref="EditorController"/>.</summary>
    public Func<EditorController?>? ControllerProvider { get; set; }

    /// <summary>Op commit callback routing through <c>NetGame.ApplyEditorInspectorOp</c>.</summary>
    public Func<IVmapOp, bool>? CommitOpSink { get; set; }

    /// <summary>Notifies sibling panes and workspace chrome to redraw after an edit or live drag update.</summary>
    public Action? AllPanesRedrawRequested { get; set; }

    /// <summary>Raised when the user double-clicks the pane header (or clicks its maximize toggle).</summary>
    public event Action<RadiantPaneId>? MaximizeToggleRequested;

    /// <summary>Raised when the user clicks the axis-cycle button in <see cref="RadiantLayoutPreset.SingleOrtho"/> mode.</summary>
    public event Action? CycleAxisRequested;

    /// <summary>Raised whenever hover preview, drag state, commit, or refusal updates the status line.</summary>
    public event Action<RadiantActionStatus>? StatusChanged;

    public float HeaderHeightPx => BaseHeaderHeight * _hudScale;
    public float TopRulerHeightPx => BaseTopRulerHeight * _hudScale;
    public float LeftRulerWidthPx => BaseLeftRulerWidth * _hudScale;

    /// <summary>Inner drawing rect excluding the pane title bar and coordinate rulers.</summary>
    public Rect2D CanvasRect
    {
        get
        {
            float left = LeftRulerWidthPx;
            float top = HeaderHeightPx + TopRulerHeightPx;
            return new Rect2D(
                left,
                top,
                MathF.Max(1f, Size.X - left),
                MathF.Max(1f, Size.Y - top));
        }
    }

    public void ApplyHudScale(float scale)
    {
        float clamped = EditorHudStyle.ClampScale(scale);
        if (MathF.Abs(_hudScale - clamped) < 0.005f)
            return;
        _hudScale = clamped;
        QueueRedraw();
    }

    public void SetHeaderFlags(bool showCycleButton, bool isMaximized)
    {
        if (_showCycleButton == showCycleButton && _isMaximized == isMaximized)
            return;
        _showCycleButton = showCycleButton;
        _isMaximized = isMaximized;
        QueueRedraw();
    }

    public void ApplyViewState(in RadiantCanvasViewState state)
    {
        _viewState = state;
        QueueRedraw();
    }

    public void SetInteractive(bool interactive)
    {
        MouseFilter = interactive ? MouseFilterEnum.Stop : MouseFilterEnum.Ignore;
        if (!interactive)
            MouseDefaultCursorShape = CursorShape.Arrow;
    }

    // =========================================================================
    //  Input handling (R3)
    // =========================================================================

    public override void _GuiInput(InputEvent @event)
    {
        if (ControllerProvider?.Invoke() is not { Session: { } session } controller)
            return;

        Rect2D canvas = CanvasRect;

        if (@event is InputEventMouseButton mb)
        {
            _hasMousePos = true;
            _mouseLocalPos = mb.Position;

            // Header bar interaction: double-click maximizes/restores; [Cycle] cycles axis in SingleOrtho mode.
            if (mb.Position.Y < HeaderHeightPx)
            {
                if (mb.ButtonIndex == MouseButton.Left && mb.Pressed)
                {
                    if (_showCycleButton && _cycleChipRect.HasPoint(mb.Position))
                    {
                        CycleAxisRequested?.Invoke();
                        AcceptEvent();
                        return;
                    }
                    if (_maximizeChipRect.HasPoint(mb.Position) || mb.DoubleClick)
                    {
                        MaximizeToggleRequested?.Invoke(PaneId);
                        AcceptEvent();
                        return;
                    }
                }
                AcceptEvent();
                return;
            }

            // Mouse wheel: zoom toward pointer.
            if (mb.ButtonIndex == MouseButton.WheelUp && mb.Pressed)
            {
                RadiantInteractionResult zoomIn = Interaction.OnMouseWheel(Viewport, canvas, ToNum(mb.Position), +1);
                ApplyInteractionFeedback(zoomIn, redrawAll: false);
                AcceptEvent();
                return;
            }
            if (mb.ButtonIndex == MouseButton.WheelDown && mb.Pressed)
            {
                RadiantInteractionResult zoomOut = Interaction.OnMouseWheel(Viewport, canvas, ToNum(mb.Position), -1);
                ApplyInteractionFeedback(zoomOut, redrawAll: false);
                AcceptEvent();
                return;
            }

            if (!TryMapButton(mb.ButtonIndex, out RadiantMouseButton btn))
                return;

            var mods = new RadiantModifiers(mb.ShiftPressed, mb.CtrlPressed, mb.AltPressed);
            RadiantInteractionResult result = mb.Pressed
                ? Interaction.OnMouseDown(session, Viewport, canvas, ToNum(mb.Position), btn, mods, controller.Visibility, controller.Defs)
                : Interaction.OnMouseUp(session, Viewport, canvas, ToNum(mb.Position), btn, mods, controller.Visibility, controller.Defs, CommitOpSink);

            if (result.SelectionChanged)
                controller.NotifySelectionChangedExternal();

            bool redrawAll = result.CommittedOp is not null
                || result.SelectionChanged
                || Interaction.DragPreview.Active
                || Interaction.ClipPoints.Count > 0;
            ApplyInteractionFeedback(result, redrawAll);

            if (result.Handled)
                AcceptEvent();
            return;
        }

        if (@event is InputEventMouseMotion mm)
        {
            _hasMousePos = true;
            _mouseLocalPos = mm.Position;

            if (mm.Position.Y < HeaderHeightPx && Interaction.DragMode == RadiantDragMode.None)
            {
                MouseDefaultCursorShape = (_showCycleButton && _cycleChipRect.HasPoint(mm.Position))
                    || _maximizeChipRect.HasPoint(mm.Position)
                    ? CursorShape.PointingHand
                    : CursorShape.Arrow;
                QueueRedraw();
                return;
            }

            var mods = new RadiantModifiers(mm.ShiftPressed, mm.CtrlPressed, mm.AltPressed);
            RadiantInteractionResult result = Interaction.OnMouseMove(
                session, Viewport, canvas, ToNum(mm.Position), ToNum(mm.Relative), mods, controller.Visibility, controller.Defs);

            bool redrawAll = Interaction.DragPreview.Active;
            ApplyInteractionFeedback(result, redrawAll);

            // Always update ruler cursor tick smoothly while hovering.
            QueueRedraw();

            if (result.Handled)
                AcceptEvent();
        }
    }

    private void ApplyInteractionFeedback(RadiantInteractionResult result, bool redrawAll)
    {
        MouseDefaultCursorShape = MapCursor(result.Status.Cursor);
        StatusChanged?.Invoke(result.Status);

        if (redrawAll)
            AllPanesRedrawRequested?.Invoke();
        else if (result.NeedsRedraw)
            QueueRedraw();
    }

    // =========================================================================
    //  Custom 2D Rendering (R2)
    // =========================================================================

    public override void _Draw()
    {
        if (Size.X < 8f || Size.Y < 8f)
            return;

        Font? bodyFont = EditorHudStyle.BodyFont;
        Font? boldFont = EditorHudStyle.BoldFont ?? bodyFont;
        Rect2D canvas = CanvasRect;

        // 1) Pane backdrop
        Color bg = EditorHudPalette.HighContrast ? BgHighContrast : BgDefault;
        DrawRect(new Rect2(Vector2.Zero, Size), bg, filled: true);

        // 2) Adaptive coordinate grid + origin axes
        DrawGrid(canvas);

        // 3) Map geometry, entity links, jump-pad arcs, entities, selection & ghosts
        EditorController? controller = ControllerProvider?.Invoke();
        if (controller is { Document: { } doc, Session: { } session })
        {
            BuildSelectionSets(session);
            DrawWorldGeometry(doc, controller.Visibility, canvas);
            DrawEntityLinksAndArcs(doc, canvas, bodyFont);
            DrawEntities(doc, controller.Visibility, controller.Defs, canvas, bodyFont);
            DrawCameraMarker(canvas);
            DrawSelectionOverlay(session, controller.Defs, canvas, boldFont);
            DrawDragGhostAndClip(canvas, boldFont);
        }
        else
        {
            DrawCameraMarker(canvas);
        }

        // 4) Coordinate rulers along top & left edges (monospace 9.5px matching 04-radiant.html)
        DrawRulers(canvas, EditorHudStyle.MonoFont ?? bodyFont);

        // 5) Pane title bar
        DrawHeaderBar(boldFont, bodyFont);

        // 6) Crisp outer border (2px orange outline on active pane matching .pane.act)
        bool activeBorder = _hovered || Interaction.ActiveDragAxis == Viewport.Axis;
        Color borderColor = activeBorder ? EditorHudPalette.Accent : EditorHudPalette.Border;
        DrawRect(new Rect2(0.5f, 0.5f, Size.X - 1f, Size.Y - 1f), borderColor, filled: false, width: activeBorder ? 2f : 1f);
    }

    private readonly List<Vector2> _gridMinorSegs = new(256);
    private readonly List<Vector2> _gridMajorSegs = new(64);
    private readonly List<Vector2> _segStructural = new(4096);
    private readonly List<Vector2> _segDetail = new(1024);
    private readonly List<Vector2> _segEntity = new(1024);
    private readonly List<Vector2> _segTrigger = new(512);
    private readonly List<Vector2> _segTool = new(512);
    private readonly List<Vector2> _segSelected = new(1024);
    private readonly List<Vector2> _segPatch = new(512);
    private readonly List<Vector2> _segPatchSelected = new(256);

    private void FlushMultiline(List<Vector2> segs, Color color, float width)
    {
        if (segs.Count >= 2)
            DrawMultiline(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(segs), color, width);
    }

    private void DrawGrid(Rect2D canvas)
    {
        (NVec2 minUV, NVec2 maxUV) = Viewport.GetVisibleWorldBounds(canvas);
        (float minorStep, float majorStep) = Viewport.ComputeAdaptiveGridStep(
            _viewState.VisualGridSize, _viewState.GridMajorInterval, minMinorPixels: 12f * _hudScale);

        float x0 = canvas.X, x1 = canvas.Right;
        float y0 = canvas.Y, y1 = canvas.Bottom;

        _gridMinorSegs.Clear();
        _gridMajorSegs.Clear();

        // Vertical lines (constant U)
        float firstU = MathF.Floor(minUV.X / minorStep) * minorStep;
        int safetyU = 0;
        for (float u = firstU; u <= maxUV.X + minorStep * 0.5f && safetyU < 512; u += minorStep, safetyU++)
        {
            float sx = Viewport.World2DToScreen(new NVec2(u, 0f), canvas).X;
            if (sx < x0 || sx > x1)
                continue;
            List<Vector2> bucket = IsMultiple(u, majorStep) ? _gridMajorSegs : _gridMinorSegs;
            bucket.Add(new Vector2(sx, y0));
            bucket.Add(new Vector2(sx, y1));
        }

        // Horizontal lines (constant V)
        float firstV = MathF.Floor(minUV.Y / minorStep) * minorStep;
        int safetyV = 0;
        for (float v = firstV; v <= maxUV.Y + minorStep * 0.5f && safetyV < 512; v += minorStep, safetyV++)
        {
            float sy = Viewport.World2DToScreen(new NVec2(0f, v), canvas).Y;
            if (sy < y0 || sy > y1)
                continue;
            List<Vector2> bucket = IsMultiple(v, majorStep) ? _gridMajorSegs : _gridMinorSegs;
            bucket.Add(new Vector2(x0, sy));
            bucket.Add(new Vector2(x1, sy));
        }

        FlushMultiline(_gridMinorSegs, GridMinorColor, 1f);
        FlushMultiline(_gridMajorSegs, GridMajorColor, 1.2f);

        // World origin axes tinted with X/Y/Z axis palette
        (Color colX, Color colY, Color colZ) = EditorHudPalette.AxisColors(_viewState.ColorblindAxes);
        Color hAxisColor = Viewport.Axis == RadiantPaneAxis.SideYZ ? colY : colX;
        Color vAxisColor = Viewport.Axis == RadiantPaneAxis.TopXY ? colY : colZ;

        Vector2 origin = ToGodot(Viewport.World2DToScreen(NVec2.Zero, canvas));
        if (origin.Y >= y0 && origin.Y <= y1)
            DrawLine(new Vector2(x0, origin.Y), new Vector2(x1, origin.Y), EditorHudPalette.WithAlpha(hAxisColor, 0.50f), 1.5f);
        if (origin.X >= x0 && origin.X <= x1)
            DrawLine(new Vector2(origin.X, y0), new Vector2(origin.X, y1), EditorHudPalette.WithAlpha(vAxisColor, 0.50f), 1.5f);
    }

    private void DrawWorldGeometry(VmapDocument doc, VmapVisibility visibility, Rect2D canvas)
    {
        (NVec2 minUV, NVec2 maxUV) = Viewport.GetVisibleWorldBounds(canvas);
        float alphaScale = Math.Clamp(_viewState.WireAlpha, 0.15f, 1f);
        Color selFill = EditorHudPalette.WithAlpha(EditorHudPalette.Accent, 0.18f);
        Color selLine = EditorHudPalette.Accent;

        _segStructural.Clear();
        _segDetail.Clear();
        _segEntity.Clear();
        _segTrigger.Clear();
        _segTool.Clear();
        _segSelected.Clear();
        _segPatch.Clear();
        _segPatchSelected.Clear();

        for (int i = 0; i < RenderCache.Brushes.Count; i++)
        {
            RadiantDocumentRenderCache.CachedBrush cb = RenderCache.Brushes[i];
            if (!visibility.IsBrushVisible(cb.Brush))
                continue;

            float dLo = RadiantPaneAxisInfo.Depth(Viewport.Axis, cb.Mins);
            float dHi = RadiantPaneAxisInfo.Depth(Viewport.Axis, cb.Maxs);
            if (!Viewport.IsDepthInSlab(MathF.Min(dLo, dHi), MathF.Max(dLo, dHi)))
                continue;

            NVec2 bLo = RadiantPaneAxisInfo.Project2D(Viewport.Axis, cb.Mins);
            NVec2 bHi = RadiantPaneAxisInfo.Project2D(Viewport.Axis, cb.Maxs);
            if (bHi.X < minUV.X || bLo.X > maxUV.X || bHi.Y < minUV.Y || bLo.Y > maxUV.Y)
                continue;

            bool isSel = _selBrushSet.Contains(cb.Brush.Id);
            if (isSel)
            {
                Rect2D r = EditorRadiantInteraction.ProjectBoundsToScreenRect(Viewport, canvas, cb.Mins, cb.Maxs);
                DrawRect(new Rect2(r.X, r.Y, r.Width, r.Height), selFill, filled: true);
            }

            List<Vector2> bucket = isSel
                ? _segSelected
                : cb.IsTrigger
                    ? _segTrigger
                    : cb.Brush.IsToolBrush
                        ? _segTool
                        : cb.Brush.IsDetail
                            ? _segDetail
                            : cb.IsEntityBrush
                                ? _segEntity
                                : _segStructural;

            NVec3[] pairs = cb.EdgePairs;
            for (int e = 0; e + 1 < pairs.Length; e += 2)
            {
                Vector2 a = ToGodot(Viewport.WorldToScreen(pairs[e], canvas));
                Vector2 b = ToGodot(Viewport.WorldToScreen(pairs[e + 1], canvas));
                if ((b - a).LengthSquared() >= 0.25f)
                {
                    bucket.Add(a);
                    bucket.Add(b);
                }
            }
        }

        // Flush unselected brush buckets first, then selected brushes on top (single DrawMultiline per color bucket).
        FlushMultiline(_segStructural, EditorHudPalette.WithAlpha(StructuralBrushColor, StructuralBrushColor.A * alphaScale), 1.0f);
        FlushMultiline(_segDetail, EditorHudPalette.WithAlpha(DetailBrushColor, DetailBrushColor.A * alphaScale), 1.0f);
        FlushMultiline(_segEntity, EditorHudPalette.WithAlpha(EntityBrushColor, EntityBrushColor.A * alphaScale), 1.0f);
        FlushMultiline(_segTrigger, EditorHudPalette.WithAlpha(TriggerBrushColor, TriggerBrushColor.A * alphaScale), 1.0f);
        FlushMultiline(_segTool, EditorHudPalette.WithAlpha(ToolBrushColor, ToolBrushColor.A * alphaScale), 1.0f);
        FlushMultiline(_segSelected, selLine, 2.0f);

        // Bezier patches (control grid wireframe)
        for (int i = 0; i < RenderCache.Patches.Count; i++)
        {
            RadiantDocumentRenderCache.CachedPatch cp = RenderCache.Patches[i];
            if (!visibility.IsPatchVisible(cp.Patch))
                continue;

            float dLo = RadiantPaneAxisInfo.Depth(Viewport.Axis, cp.Mins);
            float dHi = RadiantPaneAxisInfo.Depth(Viewport.Axis, cp.Maxs);
            if (!Viewport.IsDepthInSlab(MathF.Min(dLo, dHi), MathF.Max(dLo, dHi)))
                continue;

            NVec2 bLo = RadiantPaneAxisInfo.Project2D(Viewport.Axis, cp.Mins);
            NVec2 bHi = RadiantPaneAxisInfo.Project2D(Viewport.Axis, cp.Maxs);
            if (bHi.X < minUV.X || bLo.X > maxUV.X || bHi.Y < minUV.Y || bLo.Y > maxUV.Y)
                continue;

            bool isSel = _selPatchSet.Contains(cp.Patch.Id);
            List<Vector2> bucket = isSel ? _segPatchSelected : _segPatch;

            VmapPatch patch = cp.Patch;
            int w = patch.Width;
            int h = patch.Height;
            if (w <= 0 || h <= 0 || patch.Controls.Count < w * h)
                continue;

            for (int r = 0; r < h; r++)
            {
                for (int c = 0; c < w; c++)
                {
                    Vector2 p0 = ToGodot(Viewport.WorldToScreen(patch.Controls[r * w + c], canvas));
                    if (c + 1 < w)
                    {
                        bucket.Add(p0);
                        bucket.Add(ToGodot(Viewport.WorldToScreen(patch.Controls[r * w + c + 1], canvas)));
                    }
                    if (r + 1 < h)
                    {
                        bucket.Add(p0);
                        bucket.Add(ToGodot(Viewport.WorldToScreen(patch.Controls[(r + 1) * w + c], canvas)));
                    }
                }
            }
        }

        FlushMultiline(_segPatch, EditorHudPalette.WithAlpha(PatchWireColor, PatchWireColor.A * alphaScale), 1.0f);
        FlushMultiline(_segPatchSelected, selLine, 2.0f);

        _ = doc;
    }

    private void DrawEntityLinksAndArcs(VmapDocument doc, Rect2D canvas, Font? bodyFont)
    {
        if (_viewState.ShowEntityLinks)
        {
            for (int i = 0; i < RenderCache.Links.Count; i++)
            {
                VmapEntityLink link = RenderCache.Links[i];
                if (_viewState.ShowJumpPadArcs && link.LinkKind == EntityLinkKind.JumpPad)
                    continue;

                Vector2 a = ToGodot(Viewport.WorldToScreen(link.SourcePos, canvas));
                Vector2 b = ToGodot(Viewport.WorldToScreen(link.TargetPos, canvas));
                if (!SegmentNearRect(a, b, canvas))
                    continue;

                Color color = link.LinkKind switch
                {
                    EntityLinkKind.Trigger => LinkTriggerColor,
                    EntityLinkKind.Teleporter => LinkTeleporterColor,
                    EntityLinkKind.JumpPad => LinkJumpPadColor,
                    _ => LinkGenericColor,
                };

                DrawArrow2D(a, b, color, 1.4f, headPx: 8f * _hudScale);
            }
        }

        if (_viewState.ShowJumpPadArcs)
        {
            int labelSize = EditorHudStyle.Px(10f, _hudScale);
            for (int i = 0; i < RenderCache.JumpPadArcs.Count; i++)
            {
                JumpPadArc arc = RenderCache.JumpPadArcs[i];
                if (arc.Points.Length < 2)
                    continue;

                bool blocked = arc.HitsCeiling || arc.MissesTarget;
                Color arcColor = blocked ? ArcBlockedColor : ArcClearColor;

                for (int p = 0; p + 1 < arc.Points.Length; p++)
                {
                    Vector2 pa = ToGodot(Viewport.WorldToScreen(arc.Points[p], canvas));
                    Vector2 pb = ToGodot(Viewport.WorldToScreen(arc.Points[p + 1], canvas));
                    if (!SegmentNearRect(pa, pb, canvas))
                        continue;

                    if (blocked || (p & 1) == 0)
                        DrawDashedLine(pa, pb, arcColor, 1.8f, dash: 6f * _hudScale, aligned: false);
                    else
                        DrawLine(pa, pb, arcColor, 1.8f, antialiased: true);
                }

                Vector2 land = ToGodot(Viewport.WorldToScreen(arc.LandingPos, canvas));
                if (canvas.Contains(ToNum(land)))
                    DrawArc(land, 6f * _hudScale, 0f, Mathf.Tau, 16, arcColor, 1.5f, antialiased: true);

                Vector2 apex = ToGodot(Viewport.WorldToScreen(arc.Apex, canvas));
                if (bodyFont is not null && arc.FlightTimeSeconds > 0.01f && canvas.Contains(ToNum(apex)))
                {
                    string flightText = string.Create(CultureInfo.InvariantCulture, $"{arc.FlightTimeSeconds:0.0}s");
                    DrawString(bodyFont, apex + new Vector2(5f, -4f), flightText, HorizontalAlignment.Left, -1f, labelSize, arcColor);
                }
            }
        }

        _ = doc;
    }

    private void DrawEntities(VmapDocument doc, VmapVisibility visibility, EntityDefs? defs, Rect2D canvas, Font? bodyFont)
    {
        (NVec2 minUV, NVec2 maxUV) = Viewport.GetVisibleWorldBounds(canvas);
        float diamondR = 5.5f * _hudScale;
        int fontSize = EditorHudStyle.Px(10f, _hudScale);
        bool drawLabels = bodyFont is not null && Viewport.UnitsPerPixel <= 4.5f;

        for (int i = 0; i < doc.Entities.Count; i++)
        {
            VmapEntity e = doc.Entities[i];
            if (e.IsBrushEntity || string.Equals(e.ClassName, "worldspawn", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!visibility.IsEntityVisible(e))
                continue;

            NVec3 origin = e.Origin();
            float depth = RadiantPaneAxisInfo.Depth(Viewport.Axis, origin);
            if (!Viewport.IsDepthInSlab(depth, depth))
                continue;

            NVec2 uv = RadiantPaneAxisInfo.Project2D(Viewport.Axis, origin);
            if (uv.X < minUV.X - 64f || uv.X > maxUV.X + 64f || uv.Y < minUV.Y - 64f || uv.Y > maxUV.Y + 64f)
                continue;

            EntityClassDef def = defs?.GetOrPlaceholder(e.ClassName) ?? new EntityClassDef { Name = e.ClassName };
            bool isSel = _selEntitySet.Contains(e.Id);
            Color baseColor = isSel
                ? EditorHudPalette.Accent
                : new Color(
                    Math.Clamp(def.Color.X, 0.25f, 1f),
                    Math.Clamp(def.Color.Y, 0.25f, 1f),
                    Math.Clamp(def.Color.Z, 0.25f, 1f),
                    0.95f);

            // Draw entity bounding box when zoomed in enough that the box is larger than the diamond icon.
            Rect2D boxRect = EditorRadiantInteraction.ProjectBoundsToScreenRect(
                Viewport, canvas, origin + def.DrawMins, origin + def.DrawMaxs);
            if (boxRect.Width >= 10f || boxRect.Height >= 10f)
            {
                DrawRect(
                    new Rect2(boxRect.X, boxRect.Y, boxRect.Width, boxRect.Height),
                    EditorHudPalette.WithAlpha(baseColor, isSel ? 0.24f : 0.12f),
                    filled: true);
                DrawRect(
                    new Rect2(boxRect.X, boxRect.Y, boxRect.Width, boxRect.Height),
                    baseColor,
                    filled: false,
                    width: isSel ? 2f : 1.1f);
            }

            Vector2 center = ToGodot(Viewport.WorldToScreen(origin, canvas));
            DrawDiamond(center, isSel ? diamondR * 1.25f : diamondR, baseColor, filled: true);
            DrawDiamond(center, isSel ? diamondR * 1.25f : diamondR, EditorHudPalette.KeyLip, filled: false);

            if (drawLabels || isSel)
            {
                string shortLabel = ShortEntityLabel(e.ClassName);
                DrawString(
                    bodyFont!,
                    center + new Vector2(diamondR + 4f, fontSize * 0.35f),
                    shortLabel,
                    HorizontalAlignment.Left,
                    -1f,
                    fontSize,
                    isSel ? EditorHudPalette.Bright : EditorHudPalette.WithAlpha(baseColor, 0.90f));
            }
        }
    }

    private void DrawCameraMarker(Rect2D canvas)
    {
        if (!_viewState.HasCamera)
            return;

        Vector2 eye = ToGodot(Viewport.WorldToScreen(_viewState.CameraPosQuake, canvas));
        if (!canvas.Contains(ToNum(eye)))
            return;

        // Project camera forward vector into this pane's 2D screen direction.
        NVec2 fwd2 = RadiantPaneAxisInfo.Project2D(Viewport.Axis, _viewState.CameraForwardQuake);
        Vector2 dirScreen = new(fwd2.X, -fwd2.Y); // screen Y grows downward
        float dirLen = dirScreen.Length();

        Color camColor = EditorHudPalette.Info;
        Color coneFill = EditorHudPalette.WithAlpha(camColor, 0.14f);

        if (dirLen > 0.05f)
        {
            Vector2 dir = dirScreen / dirLen;
            Vector2 perp = new(-dir.Y, dir.X);
            float coneLen = 34f * _hudScale;
            float halfAngle = Mathf.DegToRad(Math.Clamp(_viewState.CameraFovDeg * 0.5f, 20f, 65f));
            float halfSpread = coneLen * MathF.Tan(halfAngle) * 0.65f;

            Vector2 leftTip = eye + dir * coneLen + perp * halfSpread;
            Vector2 rightTip = eye + dir * coneLen - perp * halfSpread;
            DrawColoredPolygon(new[] { eye, leftTip, rightTip }, coneFill);
            DrawLine(eye, leftTip, EditorHudPalette.WithAlpha(camColor, 0.78f), 1.4f, antialiased: true);
            DrawLine(eye, rightTip, EditorHudPalette.WithAlpha(camColor, 0.78f), 1.4f, antialiased: true);
            DrawArrow2D(eye, eye + dir * (coneLen * 0.85f), camColor, 1.8f, headPx: 7f * _hudScale);
        }
        else
        {
            // Camera looking directly into/out of this pane: draw target ring.
            DrawArc(eye, 10f * _hudScale, 0f, Mathf.Tau, 18, camColor, 1.6f, antialiased: true);
        }

        DrawCircle(eye, 4.5f * _hudScale, camColor);
        DrawArc(eye, 4.5f * _hudScale, 0f, Mathf.Tau, 12, EditorHudPalette.Bright, 1f, antialiased: true);
    }

    private void DrawSelectionOverlay(VmapEditSession session, EntityDefs? defs, Rect2D canvas, Font? boldFont)
    {
        if (session.Selection.Count == 0)
            return;

        List<int> brushIds = session.SelectedBrushIds();
        var patchIds = new List<int>();
        var entityIds = new List<int>();
        foreach (VmapSelection s in session.Selection)
        {
            if (s.Kind == VmapSelectionKind.Patch && s.PatchId != 0 && !patchIds.Contains(s.PatchId))
                patchIds.Add(s.PatchId);
            else if (s.Kind == VmapSelectionKind.Entity && s.EntityId != 0 && !entityIds.Contains(s.EntityId))
                entityIds.Add(s.EntityId);
        }

        if (!VmapEdit.TryGetSelectionBounds(session.Document, brushIds, patchIds, entityIds, defs, out NVec3 mins, out NVec3 maxs))
            return;

        Rect2D selRect = EditorRadiantInteraction.ProjectBoundsToScreenRect(Viewport, canvas, mins, maxs);
        var godotRect = new Rect2(selRect.X, selRect.Y, MathF.Max(1f, selRect.Width), MathF.Max(1f, selRect.Height));

        // Dashed amber bounding frame around whole selection
        DrawDashedRect(godotRect, EditorHudPalette.Accent, 1.6f, dashPx: 6f * _hudScale);

        // Rotate ring when Rotate mode is active
        if (Interaction.ActiveMode == ToolMode.Rotate)
        {
            float ringR = EditorRadiantInteraction.ComputeRotateRingRadiusPx(selRect);
            Vector2 center = ToGodot(selRect.Center);
            Color ringColor = Interaction.DragMode == RadiantDragMode.RotateHandle
                ? EditorHudPalette.Good
                : EditorHudPalette.WithAlpha(EditorHudPalette.Accent, 0.80f);
            DrawArc(center, ringR, 0f, Mathf.Tau, 40, ringColor, 1.6f, antialiased: true);
            DrawCircle(center + new Vector2(ringR, 0f), 4f * _hudScale, ringColor);
        }

        // 8 corner & edge stretch handles
        float handleHalf = 3.5f * _hudScale;
        RadiantStretchHandle hoveredHandle = _hovered ? Interaction.LastHover.StretchHandle : RadiantStretchHandle.None;
        RadiantStretchHandle activeHandle = Interaction.DragPreview.Active ? Interaction.DragPreview.ActiveHandle : RadiantStretchHandle.None;
        var handles = EditorRadiantInteraction.GetHandlePositions(selRect);
        for (int i = 0; i < handles.Length; i++)
        {
            RadiantStretchHandle h = handles[i].Handle;
            Vector2 p = ToGodot(handles[i].ScreenPos);
            bool emphasized = h == activeHandle || h == hoveredHandle;
            float r = emphasized ? handleHalf * 1.35f : handleHalf;
            var hr = new Rect2(p.X - r, p.Y - r, r * 2f, r * 2f);
            DrawRect(hr, emphasized ? EditorHudPalette.Bright : EditorHudPalette.Accent, filled: true);
            DrawRect(hr, EditorHudPalette.KeyLip, filled: false, width: 1f);
        }

        // Live W × D dimension badges on the selection edges (honoring cl_editor_size_labels & cl_editor_units)
        bool showSize = _viewState.SizeLabelMode == EditorSizeLabelMode.Always
            || (_viewState.SizeLabelMode == EditorSizeLabelMode.WhileDragging && Interaction.DragPreview.Active);
        if (showSize && boldFont is not null && !Interaction.DragPreview.Active)
            DrawBoundsDimensionLabels(selRect, mins, maxs, EditorHudPalette.Accent, boldFont);
    }

    private void DrawDragGhostAndClip(Rect2D canvas, Font? boldFont)
    {
        RadiantDragPreview ghost = Interaction.DragPreview;
        if (ghost.Active)
        {
            if (ghost.HasBounds)
            {
                // Faint starting outline for Move/Stretch/Scale
                if (ghost.Mode != RadiantDragMode.CreateBrush)
                {
                    Rect2D origR = EditorRadiantInteraction.ProjectBoundsToScreenRect(Viewport, canvas, ghost.OriginalMins, ghost.OriginalMaxs);
                    DrawDashedRect(
                        new Rect2(origR.X, origR.Y, origR.Width, origR.Height),
                        EditorHudPalette.WithAlpha(EditorHudPalette.DimText, 0.55f),
                        1.2f,
                        dashPx: 4f * _hudScale);
                }

                Rect2D ghostR = EditorRadiantInteraction.ProjectBoundsToScreenRect(Viewport, canvas, ghost.GhostMins, ghost.GhostMaxs);
                var gr = new Rect2(ghostR.X, ghostR.Y, MathF.Max(1f, ghostR.Width), MathF.Max(1f, ghostR.Height));
                Color ghostAccent = ghost.Mode == RadiantDragMode.CreateBrush ? EditorHudPalette.Accent : EditorHudPalette.Good;
                DrawRect(gr, EditorHudPalette.WithAlpha(ghostAccent, 0.22f), filled: true);
                DrawRect(gr, ghostAccent, filled: false, width: 2f);

                if (boldFont is not null)
                    DrawBoundsDimensionLabels(ghostR, ghost.GhostMins, ghost.GhostMaxs, ghostAccent, boldFont);
            }
            else if (ghost.Mode == RadiantDragMode.RotateHandle && boldFont is not null)
            {
                Vector2 pivot = ToGodot(Viewport.WorldToScreen(ghost.RotationPivot, canvas));
                float r = 42f * _hudScale;
                float rad = Mathf.DegToRad(ghost.RotationDegrees);
                DrawArc(pivot, r, 0f, Mathf.Tau, 32, EditorHudPalette.Good, 1.6f, antialiased: true);
                DrawLine(pivot, pivot + new Vector2(MathF.Cos(-rad), MathF.Sin(-rad)) * r, EditorHudPalette.Bright, 2f, antialiased: true);
                string deg = string.Create(CultureInfo.InvariantCulture, $"{ghost.RotationDegrees:0.#}°");
                DrawPill(pivot + new Vector2(0f, -r - 12f * _hudScale), deg, boldFont, EditorHudStyle.Px(11f, _hudScale), EditorHudPalette.Good);
            }
        }

        // Clip points & cutting line (shown in the pane where they were placed)
        IReadOnlyList<NVec3> clipPts = Interaction.ClipPoints;
        if (clipPts.Count > 0 && Interaction.ClipAxis == Viewport.Axis)
        {
            Vector2 p0 = ToGodot(Viewport.WorldToScreen(clipPts[0], canvas));
            if (clipPts.Count >= 2)
            {
                Vector2 p1 = ToGodot(Viewport.WorldToScreen(clipPts[1], canvas));
                Vector2 dir = p1 - p0;
                float len = dir.Length();
                if (len > 1f)
                {
                    Vector2 unit = dir / len;
                    float extend = MathF.Max(canvas.Width, canvas.Height) * 1.5f;
                    DrawDashedLine(p0 - unit * extend, p1 + unit * extend, ClipLineColor, 1.8f, dash: 8f * _hudScale, aligned: false);

                    // Draw kept-side normal indicator arrow at midpoint
                    if (Interaction.TryGetClipPlane(out VmapPlane plane))
                    {
                        NVec2 n2 = RadiantPaneAxisInfo.Project2D(Viewport.Axis, -plane.Normal);
                        Vector2 keepDir = new(n2.X, -n2.Y);
                        if (keepDir.LengthSquared() > 1e-4f)
                        {
                            keepDir = keepDir.Normalized();
                            Vector2 mid = (p0 + p1) * 0.5f;
                            DrawArrow2D(mid, mid + keepDir * (20f * _hudScale), EditorHudPalette.Good, 1.8f, 6f * _hudScale);
                        }
                    }
                }
            }

            int badgeFont = EditorHudStyle.Px(10f, _hudScale);
            for (int i = 0; i < clipPts.Count; i++)
            {
                Vector2 pt = ToGodot(Viewport.WorldToScreen(clipPts[i], canvas));
                DrawCircle(pt, 5.5f * _hudScale, ClipLineColor);
                DrawArc(pt, 5.5f * _hudScale, 0f, Mathf.Tau, 14, EditorHudPalette.KeyLip, 1.4f, antialiased: true);
                if (boldFont is not null)
                {
                    DrawString(
                        boldFont,
                        pt + new Vector2(8f * _hudScale, -4f * _hudScale),
                        (i + 1).ToString(CultureInfo.InvariantCulture),
                        HorizontalAlignment.Left,
                        -1f,
                        badgeFont,
                        ClipLineColor);
                }
            }
        }
    }

    private void DrawBoundsDimensionLabels(Rect2D boxRect, NVec3 mins, NVec3 maxs, Color accent, Font boldFont)
    {
        NVec2 lo = RadiantPaneAxisInfo.Project2D(Viewport.Axis, mins);
        NVec2 hi = RadiantPaneAxisInfo.Project2D(Viewport.Axis, maxs);
        float spanU = MathF.Abs(hi.X - lo.X);
        float spanV = MathF.Abs(hi.Y - lo.Y);
        int fontSize = EditorHudStyle.Px(10.5f, _hudScale);

        if (spanU >= 0.5f && boxRect.Width >= 24f)
        {
            string uText = EditorDragReadoutModel.FormatDimension(spanU, _viewState.UnitMode);
            Vector2 topMid = new(boxRect.Center.X, boxRect.Y - 12f * _hudScale);
            DrawPill(topMid, uText, boldFont, fontSize, accent);
        }

        if (spanV >= 0.5f && boxRect.Height >= 22f)
        {
            string vText = EditorDragReadoutModel.FormatDimension(spanV, _viewState.UnitMode);
            Vector2 rightMid = new(boxRect.Right + 24f * _hudScale, boxRect.Center.Y);
            DrawPill(rightMid, vText, boldFont, fontSize, accent);
        }
    }

    private void DrawRulers(Rect2D canvas, Font? bodyFont)
    {
        float headerH = HeaderHeightPx;
        float topRulerH = TopRulerHeightPx;
        float leftRulerW = LeftRulerWidthPx;

        // Opaque ruler backdrops
        DrawRect(new Rect2(0f, headerH, Size.X, topRulerH), RulerBg, filled: true);
        DrawRect(new Rect2(0f, headerH + topRulerH, leftRulerW, Size.Y - headerH - topRulerH), RulerBg, filled: true);

        // Corner axis legend cell
        DrawLine(new Vector2(0f, headerH + topRulerH), new Vector2(Size.X, headerH + topRulerH), EditorHudPalette.Border, 1f);
        DrawLine(new Vector2(leftRulerW, headerH), new Vector2(leftRulerW, Size.Y), EditorHudPalette.Border, 1f);

        int tickFontPx = EditorHudStyle.Px(9.5f, _hudScale);
        if (bodyFont is not null)
        {
            string corner = $"{RadiantPaneAxisInfo.HorizontalName(Viewport.Axis)}/{RadiantPaneAxisInfo.VerticalName(Viewport.Axis)}";
            DrawString(
                bodyFont,
                new Vector2(5f * _hudScale, headerH + topRulerH - 4f * _hudScale),
                corner,
                HorizontalAlignment.Left,
                leftRulerW - 6f,
                tickFontPx,
                EditorHudPalette.FaintText);
        }

        (NVec2 minUV, NVec2 maxUV) = Viewport.GetVisibleWorldBounds(canvas);
        (_, float majorStep) = Viewport.ComputeAdaptiveGridStep(
            _viewState.VisualGridSize, _viewState.GridMajorInterval, minMinorPixels: 12f * _hudScale);

        // Choose label step wide enough that ruler numbers never collide horizontally or vertically.
        float labelStep = majorStep;
        while (labelStep / Viewport.UnitsPerPixel < 56f * _hudScale && labelStep < 32768f)
            labelStep *= 2f;
        while (labelStep / Viewport.UnitsPerPixel > 180f * _hudScale && labelStep > 16f)
            labelStep *= 0.5f;

        // Top horizontal ruler ticks
        float firstU = MathF.Floor(minUV.X / labelStep) * labelStep;
        int guardU = 0;
        for (float u = firstU; u <= maxUV.X + labelStep * 0.5f && guardU < 128; u += labelStep, guardU++)
        {
            float sx = Viewport.World2DToScreen(new NVec2(u, 0f), canvas).X;
            if (sx < canvas.X + 4f || sx > canvas.Right - 4f)
                continue;
            DrawLine(new Vector2(sx, headerH + topRulerH - 5f * _hudScale), new Vector2(sx, headerH + topRulerH), EditorHudPalette.BorderBright, 1f);
            if (bodyFont is not null)
            {
                string label = OrthoPaneViewport.FormatRulerTick(u, _viewState.UnitMode);
                DrawString(bodyFont, new Vector2(sx + 3f, headerH + topRulerH - 4f * _hudScale), label, HorizontalAlignment.Left, -1f, tickFontPx, EditorHudPalette.DimText);
            }
        }

        // Left vertical ruler ticks
        float firstV = MathF.Floor(minUV.Y / labelStep) * labelStep;
        int guardV = 0;
        for (float v = firstV; v <= maxUV.Y + labelStep * 0.5f && guardV < 128; v += labelStep, guardV++)
        {
            float sy = Viewport.World2DToScreen(new NVec2(0f, v), canvas).Y;
            if (sy < canvas.Y + 6f || sy > canvas.Bottom - 4f)
                continue;
            DrawLine(new Vector2(leftRulerW - 5f * _hudScale, sy), new Vector2(leftRulerW, sy), EditorHudPalette.BorderBright, 1f);
            if (bodyFont is not null)
            {
                string label = OrthoPaneViewport.FormatRulerTick(v, _viewState.UnitMode);
                DrawString(bodyFont, new Vector2(3f * _hudScale, sy + tickFontPx * 0.35f), label, HorizontalAlignment.Left, leftRulerW - 8f * _hudScale, tickFontPx, EditorHudPalette.DimText);
            }
        }

        // Live cursor tick indicator on both rulers
        if (_hovered && _hasMousePos && canvas.Contains(ToNum(_mouseLocalPos)))
        {
            DrawLine(new Vector2(_mouseLocalPos.X, headerH), new Vector2(_mouseLocalPos.X, headerH + topRulerH), EditorHudPalette.Accent, 1.5f);
            DrawLine(new Vector2(0f, _mouseLocalPos.Y), new Vector2(leftRulerW, _mouseLocalPos.Y), EditorHudPalette.Accent, 1.5f);
        }
    }

    private void DrawHeaderBar(Font? boldFont, Font? bodyFont)
    {
        float h = HeaderHeightPx;
        Color headerBg = _hovered || _isMaximized
            ? EditorHudPalette.SurfaceHeader.Lightened(0.06f)
            : EditorHudPalette.SurfaceHeader;

        DrawRect(new Rect2(0f, 0f, Size.X, h), headerBg, filled: true);
        DrawLine(new Vector2(0f, h), new Vector2(Size.X, h), EditorHudPalette.Border, 1f);

        int titlePx = EditorHudStyle.Px(11f, _hudScale);
        int metaPx = EditorHudStyle.Px(10f, _hudScale);
        float baseline = h * 0.5f + titlePx * 0.34f;

        // Left: pane title
        float x = 8f * _hudScale;
        string title = RadiantPaneAxisInfo.Title(Viewport.Axis);
        if (boldFont is not null)
        {
            DrawString(boldFont, new Vector2(x, baseline), title, HorizontalAlignment.Left, -1f, titlePx, EditorHudPalette.Bright);
            x += boldFont.GetStringSize(title, HorizontalAlignment.Left, -1f, titlePx).X + 8f * _hudScale;
        }

        // Optional [Cycle] chip when in SingleOrtho layout
        _cycleChipRect = default;
        if (_showCycleButton && bodyFont is not null)
        {
            const string cycleText = "Cycle View";
            Vector2 ts = bodyFont.GetStringSize(cycleText, HorizontalAlignment.Left, -1f, metaPx);
            float cw = ts.X + 12f * _hudScale;
            float ch = h - 6f * _hudScale;
            _cycleChipRect = new Rect2(x, 3f * _hudScale, cw, ch);
            bool chipHot = _hovered && _hasMousePos && _cycleChipRect.HasPoint(_mouseLocalPos);
            DrawRect(_cycleChipRect, chipHot ? EditorHudPalette.AccentSoft : EditorHudPalette.ButtonBg, filled: true);
            DrawRect(_cycleChipRect, chipHot ? EditorHudPalette.Accent : EditorHudPalette.BorderBright, filled: false, width: 1f);
            DrawString(bodyFont, new Vector2(_cycleChipRect.Position.X + 6f * _hudScale, baseline), cycleText, HorizontalAlignment.Left, -1f, metaPx, EditorHudPalette.Bright);
        }

        // Right: [Max]/[Restore] button + zoom readout
        float rightX = Size.X - 6f * _hudScale;
        string maxLabel = _isMaximized ? "Restore" : "Max";
        if (bodyFont is not null)
        {
            Vector2 ms = bodyFont.GetStringSize(maxLabel, HorizontalAlignment.Left, -1f, metaPx);
            float mw = ms.X + 10f * _hudScale;
            float mh = h - 6f * _hudScale;
            _maximizeChipRect = new Rect2(rightX - mw, 3f * _hudScale, mw, mh);
            bool maxHot = _hovered && _hasMousePos && _maximizeChipRect.HasPoint(_mouseLocalPos);
            DrawRect(_maximizeChipRect, maxHot || _isMaximized ? EditorHudPalette.AccentSoft : EditorHudPalette.ButtonBg, filled: true);
            DrawRect(_maximizeChipRect, maxHot || _isMaximized ? EditorHudPalette.AccentBorder : EditorHudPalette.Border, filled: false, width: 1f);
            DrawString(bodyFont, new Vector2(_maximizeChipRect.Position.X + 5f * _hudScale, baseline), maxLabel, HorizontalAlignment.Left, -1f, metaPx, EditorHudPalette.Text);
            rightX = _maximizeChipRect.Position.X - 8f * _hudScale;

            string zoomText = Viewport.FormatZoomReadout();
            Vector2 zs = bodyFont.GetStringSize(zoomText, HorizontalAlignment.Left, -1f, metaPx);
            DrawString(bodyFont, new Vector2(rightX - zs.X, baseline), zoomText, HorizontalAlignment.Left, -1f, metaPx, EditorHudPalette.DimText);
        }
    }

    private void DrawPill(Vector2 center, string text, Font font, int fontSize, Color borderColor)
    {
        Vector2 textSize = font.GetStringSize(text, HorizontalAlignment.Left, -1f, fontSize);
        float padH = 5f * _hudScale;
        float padV = 2.5f * _hudScale;
        Vector2 boxSize = new(textSize.X + padH * 2f, textSize.Y + padV * 2f);
        var rect = new Rect2(center - boxSize * 0.5f, boxSize);

        _pillBox.BgColor = EditorHudPalette.WithAlpha(EditorHudPalette.SurfaceRaised, 0.92f);
        _pillBox.BorderColor = EditorHudPalette.WithAlpha(borderColor, 0.85f);
        _pillBox.SetCornerRadiusAll(EditorHudStyle.Px(3f, _hudScale));
        DrawStyleBox(_pillBox, rect);

        float ascent = font.GetAscent(fontSize);
        DrawString(
            font,
            new Vector2(rect.Position.X + padH, rect.Position.Y + padV + ascent - 1f),
            text,
            HorizontalAlignment.Left,
            -1f,
            fontSize,
            EditorHudPalette.Bright);
    }

    private void DrawDashedRect(Rect2 r, Color color, float width, float dashPx)
    {
        Vector2 tl = r.Position;
        Vector2 tr = new(r.End.X, r.Position.Y);
        Vector2 br = r.End;
        Vector2 bl = new(r.Position.X, r.End.Y);
        DrawDashedLine(tl, tr, color, width, dashPx, aligned: false);
        DrawDashedLine(tr, br, color, width, dashPx, aligned: false);
        DrawDashedLine(br, bl, color, width, dashPx, aligned: false);
        DrawDashedLine(bl, tl, color, width, dashPx, aligned: false);
    }

    private void DrawArrow2D(Vector2 from, Vector2 to, Color color, float width, float headPx)
    {
        Vector2 diff = to - from;
        float len = diff.Length();
        if (len < 1f)
            return;
        DrawLine(from, to, color, width, antialiased: true);

        Vector2 dir = diff / len;
        Vector2 perp = new(-dir.Y, dir.X);
        float head = MathF.Min(headPx, len * 0.45f);
        Vector2 back = to - dir * head;
        DrawLine(to, back + perp * (head * 0.48f), color, width, antialiased: true);
        DrawLine(to, back - perp * (head * 0.48f), color, width, antialiased: true);
    }

    private void DrawDiamond(Vector2 center, float r, Color color, bool filled)
    {
        var pts = new[]
        {
            new Vector2(center.X, center.Y - r),
            new Vector2(center.X + r, center.Y),
            new Vector2(center.X, center.Y + r),
            new Vector2(center.X - r, center.Y),
        };
        if (filled)
        {
            DrawColoredPolygon(pts, color);
        }
        else
        {
            for (int i = 0; i < 4; i++)
                DrawLine(pts[i], pts[(i + 1) & 3], color, 1f, antialiased: true);
        }
    }

    // =========================================================================
    //  Small pure helpers
    // =========================================================================

    private void BuildSelectionSets(VmapEditSession session)
    {
        _selBrushSet.Clear();
        _selPatchSet.Clear();
        _selEntitySet.Clear();
        for (int i = 0; i < session.Selection.Count; i++)
        {
            VmapSelection s = session.Selection[i];
            switch (s.Kind)
            {
                case VmapSelectionKind.Brush:
                case VmapSelectionKind.Face:
                case VmapSelectionKind.Edge:
                case VmapSelectionKind.Vertex:
                    if (s.BrushId != 0) _selBrushSet.Add(s.BrushId);
                    break;
                case VmapSelectionKind.Patch:
                    if (s.PatchId != 0) _selPatchSet.Add(s.PatchId);
                    break;
                case VmapSelectionKind.Entity:
                    if (s.EntityId != 0) _selEntitySet.Add(s.EntityId);
                    break;
            }
        }
    }

    private void OnMouseEntered()
    {
        _hovered = true;
        QueueRedraw();
    }

    private void OnMouseExited()
    {
        _hovered = false;
        _hasMousePos = false;
        if (Interaction.DragMode == RadiantDragMode.None)
            MouseDefaultCursorShape = CursorShape.Arrow;
        QueueRedraw();
    }

    private static bool TryMapButton(MouseButton button, out RadiantMouseButton mapped)
    {
        switch (button)
        {
            case MouseButton.Left:
                mapped = RadiantMouseButton.Left;
                return true;
            case MouseButton.Right:
                mapped = RadiantMouseButton.Right;
                return true;
            case MouseButton.Middle:
                mapped = RadiantMouseButton.Middle;
                return true;
            default:
                mapped = RadiantMouseButton.Left;
                return false;
        }
    }

    private static CursorShape MapCursor(RadiantCursorHint hint) => hint switch
    {
        RadiantCursorHint.Move => CursorShape.Move,
        RadiantCursorHint.ResizeH => CursorShape.Hsize,
        RadiantCursorHint.ResizeV => CursorShape.Vsize,
        RadiantCursorHint.ResizeDiagNESW => CursorShape.Bdiagsize,
        RadiantCursorHint.ResizeDiagNWSE => CursorShape.Fdiagsize,
        RadiantCursorHint.Crosshair => CursorShape.Cross,
        RadiantCursorHint.Rotate => CursorShape.PointingHand,
        RadiantCursorHint.Pan => CursorShape.Drag,
        _ => CursorShape.Arrow,
    };

    private static bool IsMultiple(float value, float step)
    {
        if (step <= 0f)
            return false;
        float rem = MathF.Abs(value - MathF.Round(value / step) * step);
        return rem < step * 0.01f;
    }

    private static bool SegmentNearRect(Vector2 a, Vector2 b, Rect2D rect)
    {
        float minX = MathF.Min(a.X, b.X);
        float maxX = MathF.Max(a.X, b.X);
        float minY = MathF.Min(a.Y, b.Y);
        float maxY = MathF.Max(a.Y, b.Y);
        return maxX >= rect.X - 32f && minX <= rect.Right + 32f
            && maxY >= rect.Y - 32f && minY <= rect.Bottom + 32f;
    }

    private static string ShortEntityLabel(string className)
    {
        if (string.IsNullOrWhiteSpace(className))
            return "ent";
        if (className.StartsWith("info_player_", StringComparison.OrdinalIgnoreCase))
            return "spawn_" + className[12..];
        if (className.StartsWith("weapon_", StringComparison.OrdinalIgnoreCase))
            return className[7..];
        if (className.StartsWith("item_", StringComparison.OrdinalIgnoreCase))
            return className[5..];
        if (className.StartsWith("target_", StringComparison.OrdinalIgnoreCase))
            return className[7..];
        return className;
    }

    private static Vector2 ToGodot(NVec2 v) => new(v.X, v.Y);
    private static NVec2 ToNum(Vector2 v) => new(v.X, v.Y);
}
