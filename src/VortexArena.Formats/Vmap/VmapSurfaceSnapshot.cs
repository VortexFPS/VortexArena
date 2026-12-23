using System;
using System.Collections.Generic;
using System.Threading;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Lightweight flat-struct snapshot of the visible portion of a <see cref="VmapDocument"/> for building
/// render surfaces (<see cref="VmapGeometryBuilder.BuildSurfaces"/>) on a worker thread without touching live
/// editor objects or allocating millions of <see cref="VmapFace"/> instances on the main thread.
/// </summary>
public sealed class VmapSurfaceSnapshot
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
        string Material,
        VmapTexProjection Projection,
        VmapBlend Blend,
        int WeightChannel,
        int SurfaceFlags,
        int ContentFlags,
        int BlendMapId,
        int ExtraStart,
        int ExtraCount);

    private readonly BrushSnap[] _brushes;
    private readonly FaceSnap[] _faces;
    private readonly VmapFaceLayer[] _extraLayers;
    private readonly VmapPatch[] _patches;
    private readonly VmapMesh[] _meshes;
    private readonly VmapBlendMap[] _blendMaps;

    private VmapSurfaceSnapshot(
        BrushSnap[] brushes,
        FaceSnap[] faces,
        VmapFaceLayer[] extraLayers,
        VmapPatch[] patches,
        VmapMesh[] meshes,
        VmapBlendMap[] blendMaps)
    {
        _brushes = brushes;
        _faces = faces;
        _extraLayers = extraLayers;
        _patches = patches;
        _meshes = meshes;
        _blendMaps = blendMaps;
    }

    public int BrushCount => _brushes.Length;

    /// <summary>
    /// Capture only brushes, patches and meshes visible under <paramref name="options"/> into flat arrays.
    /// Carries each brush's cached winding bounds so <see cref="VmapFaceCulling"/> on the worker avoids
    /// recomputing plane-triple intersections for unchanged brushes.
    /// </summary>
    public static VmapSurfaceSnapshot Capture(VmapDocument doc, VmapSurfaceOptions options)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(options);

        var visible = new List<VmapBrush>(doc.Brushes.Count);
        int totalFaces = 0;
        int totalExtras = 0;
        for (int i = 0; i < doc.Brushes.Count; i++)
        {
            VmapBrush b = doc.Brushes[i];
            if (!options.IsBrushVisible(b))
                continue;
            visible.Add(b);
            int fc = b.Faces.Count;
            totalFaces += fc;
            for (int f = 0; f < fc; f++)
            {
                int lc = b.Faces[f].Layers.Count;
                if (lc > 1)
                    totalExtras += lc - 1;
            }
        }

        var brushes = new BrushSnap[visible.Count];
        var faces = new FaceSnap[totalFaces];
        var extraLayers = totalExtras > 0 ? new VmapFaceLayer[totalExtras] : Array.Empty<VmapFaceLayer>();
        int fi = 0;
        int ei = 0;
        for (int i = 0; i < visible.Count; i++)
        {
            VmapBrush b = visible[i];
            int fc = b.Faces.Count;
            brushes[i] = new BrushSnap(
                b.Id, b.ContentFlags, b.SubmodelIndex, b.IsDetail, b.IsToolBrush, b.GroupId,
                Volatile.Read(ref b.CachedBounds), fi, fc);
            for (int f = 0; f < fc; f++)
            {
                VmapFace face = b.Faces[f];
                VmapFaceLayer baseLayer = face.Base;
                int lc = face.Layers.Count;
                int extraCount = lc > 1 ? lc - 1 : 0;
                int extraStart = ei;
                for (int l = 1; l < lc; l++)
                    extraLayers[ei++] = face.Layers[l].Clone();
                faces[fi++] = new FaceSnap(
                    face.Plane, baseLayer.Material, baseLayer.Projection, baseLayer.Blend, baseLayer.WeightChannel,
                    face.SurfaceFlags, face.ContentFlags, face.BlendMapId, extraStart, extraCount);
            }
        }

        var visPatches = new List<VmapPatch>(doc.Patches.Count);
        for (int i = 0; i < doc.Patches.Count; i++)
        {
            VmapPatch p = doc.Patches[i];
            if (options.IsPatchVisible(p))
                visPatches.Add(p.Clone());
        }

        var visMeshes = new List<VmapMesh>(doc.Meshes.Count);
        foreach (VmapMesh mesh in doc.Meshes)
            if (options.IsMeshVisible(mesh))
                visMeshes.Add(mesh.Clone());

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

        return new VmapSurfaceSnapshot(brushes, faces, extraLayers, visPatches.ToArray(), visMeshes.ToArray(), blendMaps);
    }

    /// <summary>Reconstruct a private <see cref="VmapDocument"/> on a worker thread.</summary>
    public VmapDocument Hydrate(CancellationToken cancellationToken = default)
    {
        var copy = new VmapDocument();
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
                    SurfaceFlags = fs.SurfaceFlags,
                    ContentFlags = fs.ContentFlags,
                    BlendMapId = fs.BlendMapId,
                };
                VmapFaceLayer baseLayer = face.Layers[0];
                baseLayer.Material = fs.Material;
                baseLayer.Projection = fs.Projection;
                baseLayer.Blend = fs.Blend;
                baseLayer.WeightChannel = fs.WeightChannel;
                for (int e = 0; e < fs.ExtraCount; e++)
                    face.Layers.Add(_extraLayers[fs.ExtraStart + e]);
                bc.Faces.Add(face);
            }
            copy.Brushes.Add(bc);
        }

        copy.Patches.AddRange(_patches);
        copy.Meshes.AddRange(_meshes);
        copy.BlendMaps.AddRange(_blendMaps);
        return copy;
    }
}
