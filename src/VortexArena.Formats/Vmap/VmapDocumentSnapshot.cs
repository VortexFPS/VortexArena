using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Flat-array immutable snapshot of an entire <see cref="VmapDocument"/> for fast, low-allocation main-thread
/// capture before offloading heavy background work (Enhanced/q3map2 lightmap bakes, procedural map decoration
/// interpretation) onto a worker thread.
///
/// <para>Deep-cloning a 5,400-brush document via <see cref="VmapDocument.Clone"/> allocates tens of thousands of
/// heap objects (<see cref="VmapBrush"/>, <see cref="VmapFace"/>, <see cref="List{T}"/>, <see cref="VmapFaceLayer"/>,
/// <see cref="VmapEntity"/> dictionaries) synchronously on the main thread, causing 40–100 ms GC hitches.
/// <see cref="Capture"/> copies the document into a handful of flat value-type arrays in ~2–3 ms, and
/// <see cref="Hydrate"/> reconstructs a private <see cref="VmapDocument"/> on the worker thread.</para>
/// </summary>
public sealed class VmapDocumentSnapshot
{
    private readonly record struct BrushSnap(
        int Id,
        int ContentFlags,
        int SubmodelIndex,
        bool IsDetail,
        bool IsToolBrush,
        int GroupId,
        VmapBrush.BoundsCacheEntry? CachedBounds,
        int FaceStart,
        int FaceCount);

    private readonly record struct FaceSnap(
        VmapPlane Plane,
        Q3FaceSource? CompilerSource,
        string Material,
        VmapTexProjection Projection,
        VmapBlend Blend,
        int WeightChannel,
        int SurfaceFlags,
        int ContentFlags,
        int BlendMapId,
        int ExtraStart,
        int ExtraCount);

    private readonly record struct LayerSnap(
        string Material,
        VmapTexProjection Projection,
        VmapBlend Blend,
        int WeightChannel);

    private readonly record struct PatchSnap(
        int Id,
        string Material,
        int Width,
        int Height,
        int SurfaceFlags,
        int ContentFlags,
        int GroupId,
        int ControlStart,
        int ControlCount,
        int UvStart,
        int UvCount);

    private readonly record struct EntitySnap(
        int Id,
        string ClassName,
        int GroupId,
        int FieldStart,
        int FieldCount,
        int BrushStart,
        int BrushCount,
        int PatchStart,
        int PatchCount);

    private readonly record struct GroupSnap(int Id, string Name, bool Hidden);

    private readonly int _formatVersion;
    private readonly VmapManifest _manifest;
    private readonly VmapBlockLayer _blocks;
    private readonly VmapDecorState _decor;
    private readonly BrushSnap[] _brushes;
    private readonly FaceSnap[] _faces;
    private readonly LayerSnap[] _extraLayers;
    private readonly PatchSnap[] _patches;
    private readonly Vector3[] _patchControls;
    private readonly Vector2[] _patchUvs;
    private readonly VmapMesh[] _meshes;
    private readonly EntitySnap[] _entities;
    private readonly (string Key, string Value)[] _entityFields;
    private readonly int[] _entityBrushIds;
    private readonly int[] _entityPatchIds;
    private readonly VmapBlendMap[] _blendMaps;
    private readonly GroupSnap[] _groups;

    private VmapDocumentSnapshot(
        int formatVersion,
        VmapManifest manifest,
        VmapBlockLayer blocks,
        VmapDecorState decor,
        BrushSnap[] brushes,
        FaceSnap[] faces,
        LayerSnap[] extraLayers,
        PatchSnap[] patches,
        Vector3[] patchControls,
        Vector2[] patchUvs,
        VmapMesh[] meshes,
        EntitySnap[] entities,
        (string Key, string Value)[] entityFields,
        int[] entityBrushIds,
        int[] entityPatchIds,
        VmapBlendMap[] blendMaps,
        GroupSnap[] groups)
    {
        _formatVersion = formatVersion;
        _manifest = manifest;
        _blocks = blocks;
        _decor = decor;
        _brushes = brushes;
        _faces = faces;
        _extraLayers = extraLayers;
        _patches = patches;
        _patchControls = patchControls;
        _patchUvs = patchUvs;
        _meshes = meshes;
        _entities = entities;
        _entityFields = entityFields;
        _entityBrushIds = entityBrushIds;
        _entityPatchIds = entityPatchIds;
        _blendMaps = blendMaps;
        _groups = groups;
    }

    public int BrushCount => _brushes.Length;

    /// <summary>Brush count above which callers should prefer <see cref="IncrementalCapture"/> to avoid single-frame hitches.</summary>
    public const int IncrementalCaptureThreshold = 8192;

    /// <summary>
    /// Time-sliced main-thread capture of a large <see cref="VmapDocument"/> into an immutable
    /// <see cref="VmapDocumentSnapshot"/> over multiple frames (~0.4 ms/slice at 4096 brushes/frame)
    /// so huge maps (e.g. 75,000+ brushes) never hitch when launching background collision, lighting,
    /// or decoration jobs. Callers must discard the capture if the document mutates mid-flight.
    /// </summary>
    public sealed class IncrementalCapture
    {
        private readonly VmapDocument _doc;
        private readonly BrushSnap[] _brushes;
        private readonly FaceSnap[] _faces;
        private readonly LayerSnap[] _extraLayers;
        private int _cursor;
        private int _faceCursor;
        private int _extraCursor;
        private VmapDocumentSnapshot? _result;

        public IncrementalCapture(VmapDocument doc)
        {
            ArgumentNullException.ThrowIfNull(doc);
            _doc = doc;
            List<VmapBrush> docBrushes = doc.Brushes;
            int n = docBrushes.Count;
            int totalFaces = 0;
            int totalExtras = 0;
            for (int i = 0; i < n; i++)
            {
                List<VmapFace> bf = docBrushes[i].Faces;
                int fc = bf.Count;
                totalFaces += fc;
                for (int f = 0; f < fc; f++)
                {
                    int lc = bf[f].Layers.Count;
                    if (lc > 1)
                        totalExtras += lc - 1;
                }
            }
            _brushes = n > 0 ? new BrushSnap[n] : Array.Empty<BrushSnap>();
            _faces = totalFaces > 0 ? new FaceSnap[totalFaces] : Array.Empty<FaceSnap>();
            _extraLayers = totalExtras > 0 ? new LayerSnap[totalExtras] : Array.Empty<LayerSnap>();
        }

        public VmapDocument Document => _doc;
        public bool IsCompleted => _result is not null;
        public VmapDocumentSnapshot? Result => _result;

        /// <summary>Advance by at most <paramref name="brushBudget"/> brushes; returns true once <see cref="Result"/> is ready.</summary>
        public bool Step(int brushBudget = 4096)
        {
            if (_result is not null)
                return true;

            int budget = Math.Max(256, brushBudget);
            int total = _brushes.Length;
            int end = Math.Min(total, _cursor + budget);
            List<VmapBrush> docBrushes = _doc.Brushes;
            if (docBrushes.Count != total)
            {
                // Document mutated mid-capture; fall back to an atomic capture so the snapshot stays self-consistent.
                _result = Capture(_doc);
                return true;
            }

            for (int i = _cursor; i < end; i++)
            {
                VmapBrush b = docBrushes[i];
                List<VmapFace> bf = b.Faces;
                int fc = bf.Count;
                if (_faceCursor + fc > _faces.Length)
                {
                    _result = Capture(_doc);
                    return true;
                }
                int fiStart = _faceCursor;
                _brushes[i] = new BrushSnap(
                    b.Id, b.ContentFlags, b.SubmodelIndex, b.IsDetail, b.IsToolBrush, b.GroupId,
                    Volatile.Read(ref b.CachedBounds), fiStart, fc);
                for (int f = 0; f < fc; f++)
                {
                    VmapFace face = bf[f];
                    VmapFaceLayer baseLayer = face.Base;
                    int lc = face.Layers.Count;
                    int extraCount = lc > 1 ? lc - 1 : 0;
                    if (_extraCursor + extraCount > _extraLayers.Length)
                    {
                        _result = Capture(_doc);
                        return true;
                    }
                    int extraStart = _extraCursor;
                    for (int l = 1; l < lc; l++)
                    {
                        VmapFaceLayer layer = face.Layers[l];
                        _extraLayers[_extraCursor++] = new LayerSnap(layer.Material, layer.Projection, layer.Blend, layer.WeightChannel);
                    }
                    _faces[_faceCursor++] = new FaceSnap(
                        face.Plane, face.CompilerSource,
                        baseLayer.Material, baseLayer.Projection, baseLayer.Blend, baseLayer.WeightChannel,
                        face.SurfaceFlags, face.ContentFlags, face.BlendMapId, extraStart, extraCount);
                }
            }

            _cursor = end;
            if (_cursor < total)
                return false;

            if (_faceCursor != _faces.Length || _extraCursor != _extraLayers.Length)
            {
                _result = Capture(_doc);
                return true;
            }

            _result = FinishCapture(_doc, _brushes, _faces, _extraLayers);
            return true;
        }
    }

    /// <summary>Capture <paramref name="doc"/> into flat arrays on the caller's thread.</summary>
    public static VmapDocumentSnapshot Capture(VmapDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);

        int brushCount = doc.Brushes.Count;
        int totalFaces = 0;
        int totalExtras = 0;
        for (int i = 0; i < brushCount; i++)
        {
            List<VmapFace> bf = doc.Brushes[i].Faces;
            int fc = bf.Count;
            totalFaces += fc;
            for (int f = 0; f < fc; f++)
            {
                int lc = bf[f].Layers.Count;
                if (lc > 1)
                    totalExtras += lc - 1;
            }
        }

        var brushes = brushCount > 0 ? new BrushSnap[brushCount] : Array.Empty<BrushSnap>();
        var faces = totalFaces > 0 ? new FaceSnap[totalFaces] : Array.Empty<FaceSnap>();
        var extraLayers = totalExtras > 0 ? new LayerSnap[totalExtras] : Array.Empty<LayerSnap>();
        int fi = 0;
        int ei = 0;
        for (int i = 0; i < brushCount; i++)
        {
            VmapBrush b = doc.Brushes[i];
            List<VmapFace> bf = b.Faces;
            int fc = bf.Count;
            brushes[i] = new BrushSnap(
                b.Id, b.ContentFlags, b.SubmodelIndex, b.IsDetail, b.IsToolBrush, b.GroupId,
                Volatile.Read(ref b.CachedBounds), fi, fc);
            for (int f = 0; f < fc; f++)
            {
                VmapFace face = bf[f];
                VmapFaceLayer baseLayer = face.Base;
                int lc = face.Layers.Count;
                int extraCount = lc > 1 ? lc - 1 : 0;
                int extraStart = ei;
                for (int l = 1; l < lc; l++)
                {
                    VmapFaceLayer layer = face.Layers[l];
                    extraLayers[ei++] = new LayerSnap(layer.Material, layer.Projection, layer.Blend, layer.WeightChannel);
                }
                faces[fi++] = new FaceSnap(
                    face.Plane, face.CompilerSource,
                    baseLayer.Material, baseLayer.Projection, baseLayer.Blend, baseLayer.WeightChannel,
                    face.SurfaceFlags, face.ContentFlags, face.BlendMapId, extraStart, extraCount);
            }
        }

        return FinishCapture(doc, brushes, faces, extraLayers);
    }

    private static VmapDocumentSnapshot FinishCapture(
        VmapDocument doc,
        BrushSnap[] brushes,
        FaceSnap[] faces,
        LayerSnap[] extraLayers)
    {
        int patchCount = doc.Patches.Count;
        int totalControls = 0;
        int totalUvs = 0;
        for (int i = 0; i < patchCount; i++)
        {
            VmapPatch p = doc.Patches[i];
            totalControls += p.Controls.Count;
            totalUvs += p.ControlUvs.Count;
        }
        var patches = patchCount > 0 ? new PatchSnap[patchCount] : Array.Empty<PatchSnap>();
        var patchControls = totalControls > 0 ? new Vector3[totalControls] : Array.Empty<Vector3>();
        var patchUvs = totalUvs > 0 ? new Vector2[totalUvs] : Array.Empty<Vector2>();
        int ci = 0;
        int ui = 0;
        for (int i = 0; i < patchCount; i++)
        {
            VmapPatch p = doc.Patches[i];
            int cc = p.Controls.Count;
            int uc = p.ControlUvs.Count;
            patches[i] = new PatchSnap(p.Id, p.Material, p.Width, p.Height, p.SurfaceFlags, p.ContentFlags, p.GroupId, ci, cc, ui, uc);
            if (cc > 0)
            {
                p.Controls.CopyTo(patchControls, ci);
                ci += cc;
            }
            if (uc > 0)
            {
                p.ControlUvs.CopyTo(patchUvs, ui);
                ui += uc;
            }
        }

        int entCount = doc.Entities.Count;
        int totalFields = 0;
        int totalEntBrushes = 0;
        int totalEntPatches = 0;
        for (int i = 0; i < entCount; i++)
        {
            VmapEntity e = doc.Entities[i];
            totalFields += e.Fields.Count;
            totalEntBrushes += e.BrushIds.Count;
            totalEntPatches += e.PatchIds.Count;
        }
        var entities = entCount > 0 ? new EntitySnap[entCount] : Array.Empty<EntitySnap>();
        var entityFields = totalFields > 0 ? new (string Key, string Value)[totalFields] : Array.Empty<(string, string)>();
        var entityBrushIds = totalEntBrushes > 0 ? new int[totalEntBrushes] : Array.Empty<int>();
        var entityPatchIds = totalEntPatches > 0 ? new int[totalEntPatches] : Array.Empty<int>();
        int efi = 0;
        int ebi = 0;
        int epi = 0;
        for (int i = 0; i < entCount; i++)
        {
            VmapEntity e = doc.Entities[i];
            int fc = e.Fields.Count;
            int bc = e.BrushIds.Count;
            int pc = e.PatchIds.Count;
            entities[i] = new EntitySnap(e.Id, e.ClassName, e.GroupId, efi, fc, ebi, bc, epi, pc);
            foreach (KeyValuePair<string, string> kv in e.Fields)
                entityFields[efi++] = (kv.Key, kv.Value);
            if (bc > 0)
            {
                e.BrushIds.CopyTo(entityBrushIds, ebi);
                ebi += bc;
            }
            if (pc > 0)
            {
                e.PatchIds.CopyTo(entityPatchIds, epi);
                epi += pc;
            }
        }

        VmapMesh[] meshes;
        if (doc.Meshes.Count > 0)
        {
            meshes = new VmapMesh[doc.Meshes.Count];
            for (int i = 0; i < doc.Meshes.Count; i++)
                meshes[i] = doc.Meshes[i].Clone();
        }
        else
        {
            meshes = Array.Empty<VmapMesh>();
        }

        VmapBlendMap[] blendMaps;
        if (doc.BlendMaps.Count > 0)
        {
            blendMaps = new VmapBlendMap[doc.BlendMaps.Count];
            for (int i = 0; i < doc.BlendMaps.Count; i++)
                blendMaps[i] = doc.BlendMaps[i].Clone();
        }
        else
        {
            blendMaps = Array.Empty<VmapBlendMap>();
        }

        GroupSnap[] groups;
        if (doc.Groups.Count > 0)
        {
            groups = new GroupSnap[doc.Groups.Count];
            for (int i = 0; i < doc.Groups.Count; i++)
            {
                VmapGroup g = doc.Groups[i];
                groups[i] = new GroupSnap(g.Id, g.Name, g.Hidden);
            }
        }
        else
        {
            groups = Array.Empty<GroupSnap>();
        }

        var decorCopy = new VmapDecorState();
        decorCopy.CopyFrom(doc.Decor);

        return new VmapDocumentSnapshot(
            doc.FormatVersion,
            doc.Manifest.Clone(),
            doc.Blocks.Clone(),
            decorCopy,
            brushes,
            faces,
            extraLayers,
            patches,
            patchControls,
            patchUvs,
            meshes,
            entities,
            entityFields,
            entityBrushIds,
            entityPatchIds,
            blendMaps,
            groups);
    }

    /// <summary>Reconstruct a private <see cref="VmapDocument"/> (safe to call on a worker thread).</summary>
    public VmapDocument Hydrate(CancellationToken cancellationToken = default)
    {
        var copy = new VmapDocument
        {
            FormatVersion = _formatVersion,
            Manifest = _manifest.Clone(),
            Blocks = _blocks.Clone(),
        };

        copy.Brushes.Capacity = _brushes.Length;
        for (int i = 0; i < _brushes.Length; i++)
        {
            if ((i & 1023) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            BrushSnap b = _brushes[i];
            var bc = new VmapBrush
            {
                Id = b.Id,
                IsDetail = b.IsDetail,
                ContentFlags = b.ContentFlags,
                SubmodelIndex = b.SubmodelIndex,
                IsToolBrush = b.IsToolBrush,
                GroupId = b.GroupId,
                CachedBounds = b.CachedBounds,
            };
            bc.Faces.Capacity = b.FaceCount;
            int end = b.FaceStart + b.FaceCount;
            for (int f = b.FaceStart; f < end; f++)
            {
                FaceSnap fs = _faces[f];
                var face = new VmapFace
                {
                    Plane = fs.Plane,
                    CompilerSource = fs.CompilerSource,
                    SurfaceFlags = fs.SurfaceFlags,
                    ContentFlags = fs.ContentFlags,
                    BlendMapId = fs.BlendMapId,
                };
                VmapFaceLayer baseLayer = face.Base;
                baseLayer.Material = fs.Material;
                baseLayer.Projection = fs.Projection;
                baseLayer.Blend = fs.Blend;
                baseLayer.WeightChannel = fs.WeightChannel;
                if (fs.ExtraCount > 0)
                {
                    face.Layers.Capacity = 1 + fs.ExtraCount;
                    int eEnd = fs.ExtraStart + fs.ExtraCount;
                    for (int l = fs.ExtraStart; l < eEnd; l++)
                    {
                        LayerSnap ls = _extraLayers[l];
                        face.Layers.Add(new VmapFaceLayer
                        {
                            Material = ls.Material,
                            Projection = ls.Projection,
                            Blend = ls.Blend,
                            WeightChannel = ls.WeightChannel,
                        });
                    }
                }
                bc.Faces.Add(face);
            }
            copy.Brushes.Add(bc);
        }

        cancellationToken.ThrowIfCancellationRequested();

        copy.Patches.Capacity = _patches.Length;
        for (int i = 0; i < _patches.Length; i++)
        {
            PatchSnap ps = _patches[i];
            var pc = new VmapPatch
            {
                Id = ps.Id,
                Material = ps.Material,
                Width = ps.Width,
                Height = ps.Height,
                SurfaceFlags = ps.SurfaceFlags,
                ContentFlags = ps.ContentFlags,
                GroupId = ps.GroupId,
            };
            if (ps.ControlCount > 0)
            {
                pc.Controls.Capacity = ps.ControlCount;
                int end = ps.ControlStart + ps.ControlCount;
                for (int c = ps.ControlStart; c < end; c++)
                    pc.Controls.Add(_patchControls[c]);
            }
            if (ps.UvCount > 0)
            {
                pc.ControlUvs.Capacity = ps.UvCount;
                int end = ps.UvStart + ps.UvCount;
                for (int u = ps.UvStart; u < end; u++)
                    pc.ControlUvs.Add(_patchUvs[u]);
            }
            copy.Patches.Add(pc);
        }

        if (_meshes.Length > 0)
        {
            copy.Meshes.Capacity = _meshes.Length;
            for (int i = 0; i < _meshes.Length; i++)
                copy.Meshes.Add(_meshes[i].Clone());
        }

        copy.Entities.Capacity = _entities.Length;
        for (int i = 0; i < _entities.Length; i++)
        {
            EntitySnap es = _entities[i];
            var ec = new VmapEntity
            {
                Id = es.Id,
                ClassName = es.ClassName,
                GroupId = es.GroupId,
            };
            if (es.FieldCount > 0)
            {
                ec.Fields.EnsureCapacity(es.FieldCount);
                int end = es.FieldStart + es.FieldCount;
                for (int f = es.FieldStart; f < end; f++)
                {
                    (string k, string v) = _entityFields[f];
                    ec.Fields[k] = v;
                }
            }
            if (es.BrushCount > 0)
            {
                ec.BrushIds.Capacity = es.BrushCount;
                int end = es.BrushStart + es.BrushCount;
                for (int b = es.BrushStart; b < end; b++)
                    ec.BrushIds.Add(_entityBrushIds[b]);
            }
            if (es.PatchCount > 0)
            {
                ec.PatchIds.Capacity = es.PatchCount;
                int end = es.PatchStart + es.PatchCount;
                for (int p = es.PatchStart; p < end; p++)
                    ec.PatchIds.Add(_entityPatchIds[p]);
            }
            copy.Entities.Add(ec);
        }

        if (_blendMaps.Length > 0)
        {
            copy.BlendMaps.Capacity = _blendMaps.Length;
            for (int i = 0; i < _blendMaps.Length; i++)
                copy.BlendMaps.Add(_blendMaps[i].Clone());
        }

        if (_groups.Length > 0)
        {
            copy.Groups.Capacity = _groups.Length;
            for (int i = 0; i < _groups.Length; i++)
            {
                GroupSnap gs = _groups[i];
                copy.Groups.Add(new VmapGroup { Id = gs.Id, Name = gs.Name, Hidden = gs.Hidden });
            }
        }

        copy.Decor.CopyFrom(_decor);
        return copy;
    }
}
