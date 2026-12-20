using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Captured face texture attributes (material, shift, scale, rotation, raw planar projection, flags, and
/// complete layer stack) for copy/paste across brush faces (backlog T16).
/// </summary>
public sealed class FaceTextureStamp
{
    public string Material { get; init; } = string.Empty;

    /// <summary>Horizontal texture shift (U offset in repeats).</summary>
    public float ShiftX { get; init; }

    /// <summary>Vertical texture shift (V offset in repeats).</summary>
    public float ShiftY { get; init; }

    /// <summary>Horizontal texture scale in world units per repeat (default 64).</summary>
    public float ScaleX { get; init; } = 64f;

    /// <summary>Vertical texture scale in world units per repeat (default 64).</summary>
    public float ScaleY { get; init; } = 64f;

    /// <summary>In-plane texture rotation in degrees relative to the face's axial U axis.</summary>
    public float RotationDegrees { get; init; }

    /// <summary>Exact world-space planar projection captured from the source face.</summary>
    public VmapTexProjection Projection { get; init; }

    /// <summary>Outward plane normal of the source face, used to detect coplanar vs re-oriented paste targets.</summary>
    public Vector3 SourceNormal { get; init; } = Vector3.UnitZ;

    /// <summary>Complete cloned layer stack (base layer first).</summary>
    public IReadOnlyList<VmapFaceLayer> Layers { get; init; } = Array.Empty<VmapFaceLayer>();

    public int SurfaceFlags { get; init; }

    public int ContentFlags { get; init; }
}

/// <summary>
/// Phase 1 QoL texture tools (backlog T16): copy/paste texture stamps across faces, align texture axes to
/// a face polygon edge, fit texture tiles cleanly to face bounds, and mark completely buried solid faces as
/// <c>common/caulk</c> in one undoable op.
/// </summary>
public static class VmapTexTools
{
    private const float DefaultUnitsPerRepeat = 64f;
    private const int ContentsSolid = 0x1;
    private const int ContentsTranslucent = 0x2000_0000;

    /// <summary>Capture a detached <see cref="FaceTextureStamp"/> from <paramref name="face"/>.</summary>
    public static FaceTextureStamp CopyFaceTexture(VmapFace face)
    {
        ArgumentNullException.ThrowIfNull(face);

        VmapTexProjection proj = face.Projection.IsValid
            ? face.Projection
            : VmapTexProjection.AxialFor(face.Plane.Normal);

        Vector2 scale = VmapTexAlign.ScaleOf(proj);
        float scaleX = scale.X > 1e-4f ? scale.X : DefaultUnitsPerRepeat;
        float scaleY = scale.Y > 1e-4f ? scale.Y : DefaultUnitsPerRepeat;

        Vector3 normal = NormalizeOrFallback(face.Plane.Normal, Vector3.UnitZ);
        float rotDeg = ExtractRotationDegrees(proj, normal);

        var clonedLayers = new List<VmapFaceLayer>(Math.Max(1, face.Layers.Count));
        foreach (VmapFaceLayer layer in face.Layers)
            clonedLayers.Add(layer.Clone());
        if (clonedLayers.Count == 0)
            clonedLayers.Add(new VmapFaceLayer { Material = face.Material, Projection = proj });

        return new FaceTextureStamp
        {
            Material = face.Material,
            ShiftX = proj.OffsetU,
            ShiftY = proj.OffsetV,
            ScaleX = scaleX,
            ScaleY = scaleY,
            RotationDegrees = rotDeg,
            Projection = proj,
            SourceNormal = normal,
            Layers = clonedLayers,
            SurfaceFlags = face.SurfaceFlags,
            ContentFlags = face.ContentFlags,
        };
    }

    /// <summary>
    /// Paste <paramref name="stamp"/> onto every valid <c>(BrushId, FaceIndex)</c> in
    /// <paramref name="targetFaces"/> in a single undoable <see cref="SetObjectsOp"/>.
    /// When <paramref name="includeAlignment"/> is true, scale, rotation, shift, and world-space alignment
    /// (on parallel faces) are applied alongside the material and layer stack; when false, only materials
    /// and layer composition are copied while preserving each target face's existing UV alignment.
    /// </summary>
    public static SetObjectsOp? BuildPasteFaceTextureOp(
        VmapDocument doc,
        IReadOnlyList<(int BrushId, int FaceIndex)> targetFaces,
        FaceTextureStamp stamp,
        bool includeAlignment = true)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(targetFaces);
        ArgumentNullException.ThrowIfNull(stamp);

        if (targetFaces.Count == 0)
            return null;

        var modifiedById = new Dictionary<int, VmapBrush>();
        var ordered = new List<VmapBrush>();
        int pastedFaces = 0;

        foreach ((int brushId, int faceIndex) in targetFaces)
        {
            if (!modifiedById.TryGetValue(brushId, out VmapBrush? brush))
            {
                if (doc.FindBrush(brushId) is not { } live)
                    continue;
                brush = live.Clone();
                modifiedById[brushId] = brush;
                ordered.Add(brush);
            }

            if (faceIndex < 0 || faceIndex >= brush.Faces.Count)
                continue;

            VmapFace target = brush.Faces[faceIndex];
            Vector3 targetNormal = NormalizeOrFallback(target.Plane.Normal, Vector3.UnitZ);

            VmapTexProjection baseProj = includeAlignment
                ? ResolveProjectionForTarget(stamp, targetNormal)
                : (target.Projection.IsValid ? target.Projection : VmapTexProjection.AxialFor(targetNormal));

            target.Layers.Clear();
            if (stamp.Layers.Count > 0)
            {
                for (int i = 0; i < stamp.Layers.Count; i++)
                {
                    VmapFaceLayer layer = stamp.Layers[i].Clone();
                    if (i == 0)
                    {
                        layer.Material = stamp.Material;
                        layer.Projection = baseProj;
                    }
                    else if (!includeAlignment || IsProjectionEdgeOn(layer.Projection, targetNormal))
                    {
                        layer.Projection = baseProj;
                    }
                    target.Layers.Add(layer);
                }
            }
            else
            {
                target.Layers.Add(new VmapFaceLayer
                {
                    Material = stamp.Material,
                    Projection = baseProj,
                });
            }

            brush.IsToolBrush = brush.ClassifyToolBrush();
            pastedFaces++;
        }

        if (pastedFaces == 0 || ordered.Count == 0)
            return null;

        return new SetObjectsOp(
            ordered,
            Array.Empty<VmapPatch>(),
            Array.Empty<VmapEntity>(),
            Array.Empty<int>(),
            Array.Empty<int>(),
            Array.Empty<int>(),
            description: $"Paste texture onto {pastedFaces} face{(pastedFaces == 1 ? "" : "s")}");
    }

    /// <summary>
    /// Build a single undoable op rotating and shifting a face's texture axes so the U axis runs cleanly
    /// along polygon edge <paramref name="edgeIndex"/> (with <c>u = 0, v = 0</c> at the edge start and
    /// <c>v = 0</c> along the full edge) while preserving current texture scale.
    /// </summary>
    public static SetFaceProjectionOp? BuildAlignTextureToEdgeOp(
        VmapDocument doc,
        int brushId,
        int faceIndex,
        int edgeIndex = 0)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (doc.FindBrush(brushId) is not { } brush)
            return null;
        if (faceIndex < 0 || faceIndex >= brush.Faces.Count)
            return null;

        Vector3[] winding = VmapWinding.BuildFaceWinding(brush, faceIndex);
        if (winding.Length < 3)
            return null;

        int idx = ((edgeIndex % winding.Length) + winding.Length) % winding.Length;
        Vector3 p0 = winding[idx];
        Vector3 p1 = winding[(idx + 1) % winding.Length];

        VmapFace face = brush.Faces[faceIndex];
        Vector3 normal = NormalizeOrFallback(face.Plane.Normal, Vector3.UnitZ);

        Vector3 edge = p1 - p0;
        // Project edge onto face plane to remove any tiny floating-point off-plane residual.
        edge -= normal * Vector3.Dot(edge, normal);
        float edgeLen = edge.Length();
        if (edgeLen < 1e-5f)
            return null;

        Vector3 uDir = edge / edgeLen;
        Vector3 vDir = Vector3.Cross(normal, uDir);
        float vLen = vDir.Length();
        if (vLen < 1e-5f)
            return null;
        vDir /= vLen;

        // Keep V direction consistent with the face's current V orientation when not perpendicular, avoiding
        // unexpected upside-down flips.
        VmapTexProjection current = face.Projection.IsValid
            ? face.Projection
            : VmapTexProjection.AxialFor(normal);
        float dotV = Vector3.Dot(vDir, current.AxisV);
        if (dotV < -1e-6f)
            vDir = -vDir;

        float magU = current.AxisU.Length();
        float magV = current.AxisV.Length();
        if (magU < 1e-9f) magU = 1f / DefaultUnitsPerRepeat;
        if (magV < 1e-9f) magV = 1f / DefaultUnitsPerRepeat;

        Vector3 axisU = uDir * magU;
        Vector3 axisV = vDir * magV;
        float offsetU = -Vector3.Dot(p0, axisU);
        float offsetV = -Vector3.Dot(p0, axisV);

        return new SetFaceProjectionOp(brushId, faceIndex, new VmapTexProjection(axisU, axisV, offsetU, offsetV));
    }

    /// <summary>
    /// Build a single undoable op scaling and shifting a face's texture so exactly
    /// <paramref name="tilesU"/> × <paramref name="tilesV"/> texture tiles span the face polygon bounds.
    /// </summary>
    public static SetFaceProjectionOp? BuildFitTextureOp(
        VmapDocument doc,
        int brushId,
        int faceIndex,
        float tilesU = 1f,
        float tilesV = 1f)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (!float.IsFinite(tilesU) || !float.IsFinite(tilesV)
            || MathF.Abs(tilesU) < 1e-5f || MathF.Abs(tilesV) < 1e-5f)
        {
            return null;
        }

        if (doc.FindBrush(brushId) is not { } brush)
            return null;
        if (faceIndex < 0 || faceIndex >= brush.Faces.Count)
            return null;

        Vector3[] winding = VmapWinding.BuildFaceWinding(brush, faceIndex);
        if (winding.Length < 3)
            return null;

        VmapFace face = brush.Faces[faceIndex];
        Vector3 normal = NormalizeOrFallback(face.Plane.Normal, Vector3.UnitZ);

        VmapTexProjection seed = face.Projection.IsValid && !IsProjectionEdgeOn(face.Projection, normal)
            ? face.Projection
            : VmapTexProjection.AxialFor(normal);

        VmapTexProjection fitted = VmapTexAlign.Fit(seed, winding, tilesU, tilesV);
        if (!fitted.IsValid)
            return null;

        return new SetFaceProjectionOp(brushId, faceIndex, fitted);
    }

    /// <summary>
    /// Use <see cref="VmapFaceCulling"/> to find every drawable solid brush face completely buried or flush-occluded
    /// against neighboring opaque solid brushes and assign it <paramref name="unseenMaterial"/> (default
    /// <c>common/caulk</c>) in a single undoable op.
    /// </summary>
    public static (IVmapOp? Op, int HiddenCount) BuildHideUnseenFacesOp(
        VmapDocument doc,
        string unseenMaterial = "common/caulk")
    {
        ArgumentNullException.ThrowIfNull(doc);
        string targetMaterial = string.IsNullOrWhiteSpace(unseenMaterial) ? "common/caulk" : unseenMaterial.Trim();

        var culler = new VmapFaceCulling(doc);
        var modifiedBrushes = new List<VmapBrush>();
        int hiddenCount = 0;

        foreach (VmapBrush brush in doc.Brushes)
        {
            if (brush.IsToolBrush)
                continue;
            if ((brush.ContentFlags & ContentsSolid) == 0 || (brush.ContentFlags & ContentsTranslucent) != 0)
                continue;

            Vector3[][] windings = VmapWinding.BuildBrushWindings(brush);
            VmapBrush? clone = null;

            int faceCount = Math.Min(brush.Faces.Count, windings.Length);
            for (int fi = 0; fi < faceCount; fi++)
            {
                Vector3[] winding = windings[fi];
                if (winding.Length < 3)
                    continue;

                VmapFace face = brush.Faces[fi];
                if (string.Equals(face.Material, targetMaterial, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (VmapBrush.IsToolMaterial(face.Material)
                    || (face.SurfaceFlags & VmapGeometryBuilder.SurfaceNoDraw) != 0
                    || (face.SurfaceFlags & VmapGeometryBuilder.SurfaceSky) != 0)
                {
                    continue;
                }

                List<List<Vector3>> surviving = culler.Subtract(brush, face.Plane, winding);
                if (surviving.Count > 0)
                    continue;

                clone ??= brush.Clone();
                VmapFace hiddenFace = clone.Faces[fi];
                VmapTexProjection baseProj = hiddenFace.Projection.IsValid
                    ? hiddenFace.Projection
                    : VmapTexProjection.AxialFor(hiddenFace.Plane.Normal);

                // Drop extra overlay layers on hidden faces so buried surfaces carry zero shader/blend cost.
                hiddenFace.Layers.Clear();
                hiddenFace.Layers.Add(new VmapFaceLayer
                {
                    Material = targetMaterial,
                    Projection = baseProj,
                });
                hiddenFace.BlendMapId = 0;
                hiddenCount++;
            }

            if (clone is not null)
            {
                clone.IsToolBrush = clone.ClassifyToolBrush();
                modifiedBrushes.Add(clone);
            }
        }

        if (hiddenCount == 0 || modifiedBrushes.Count == 0)
            return (null, 0);

        var op = new SetObjectsOp(
            modifiedBrushes,
            Array.Empty<VmapPatch>(),
            Array.Empty<VmapEntity>(),
            Array.Empty<int>(),
            Array.Empty<int>(),
            Array.Empty<int>(),
            description: $"Hide {hiddenCount} unseen face{(hiddenCount == 1 ? "" : "s")}");
        return (op, hiddenCount);
    }

    // =============================================================================================
    //  Projection helpers
    // =============================================================================================

    private static VmapTexProjection ResolveProjectionForTarget(FaceTextureStamp stamp, Vector3 targetNormal)
    {
        // Parallel faces reuse the exact world-space projection so textures flow seamlessly across adjacent solids.
        if (stamp.Projection.IsValid
            && MathF.Abs(Vector3.Dot(targetNormal, stamp.SourceNormal)) > 0.999f
            && !IsProjectionEdgeOn(stamp.Projection, targetNormal))
        {
            return stamp.Projection;
        }

        float repU = stamp.ScaleX > 1e-4f ? 1f / stamp.ScaleX : 1f / DefaultUnitsPerRepeat;
        float repV = stamp.ScaleY > 1e-4f ? 1f / stamp.ScaleY : 1f / DefaultUnitsPerRepeat;

        (Vector3 baseU, Vector3 baseV) = BuildPlaneAxialBasis(targetNormal);
        if (MathF.Abs(stamp.RotationDegrees) > 1e-4f)
        {
            Quaternion q = Quaternion.CreateFromAxisAngle(targetNormal, stamp.RotationDegrees * (MathF.PI / 180f));
            baseU = Vector3.Transform(baseU, q);
            baseV = Vector3.Transform(baseV, q);
        }

        return new VmapTexProjection(baseU * repU, baseV * repV, stamp.ShiftX, stamp.ShiftY);
    }

    private static (Vector3 BasisU, Vector3 BasisV) BuildPlaneAxialBasis(Vector3 normal)
    {
        VmapTexProjection axial = VmapTexProjection.AxialFor(normal, 1f);
        Vector3 u = axial.AxisU - normal * Vector3.Dot(axial.AxisU, normal);
        if (u.LengthSquared() < 1e-8f)
            u = MathF.Abs(normal.Z) < 0.9f ? Vector3.Cross(Vector3.UnitZ, normal) : Vector3.UnitX;
        u = Vector3.Normalize(u);

        Vector3 v = axial.AxisV - normal * Vector3.Dot(axial.AxisV, normal);
        v -= u * Vector3.Dot(v, u);
        if (v.LengthSquared() < 1e-8f)
            v = Vector3.Cross(normal, u);
        v = Vector3.Normalize(v);

        return (u, v);
    }

    private static float ExtractRotationDegrees(VmapTexProjection proj, Vector3 normal)
    {
        (Vector3 refU, _) = BuildPlaneAxialBasis(normal);
        Vector3 refPerp = Vector3.Cross(normal, refU);

        Vector3 uInPlane = proj.AxisU - normal * Vector3.Dot(proj.AxisU, normal);
        float len = uInPlane.Length();
        if (len < 1e-8f)
            return 0f;
        uInPlane /= len;

        float rad = MathF.Atan2(Vector3.Dot(uInPlane, refPerp), Vector3.Dot(uInPlane, refU));
        return rad * (180f / MathF.PI);
    }

    private static bool IsProjectionEdgeOn(VmapTexProjection proj, Vector3 normal)
    {
        if (!proj.IsValid)
            return true;
        Vector3 uInPlane = proj.AxisU - normal * Vector3.Dot(proj.AxisU, normal);
        Vector3 vInPlane = proj.AxisV - normal * Vector3.Dot(proj.AxisV, normal);
        if (uInPlane.LengthSquared() < 1e-12f || vInPlane.LengthSquared() < 1e-12f)
            return true;
        Vector3 cross = Vector3.Cross(Vector3.Normalize(uInPlane), Vector3.Normalize(vInPlane));
        return cross.LengthSquared() < 1e-4f;
    }

    private static Vector3 NormalizeOrFallback(Vector3 v, Vector3 fallback)
    {
        float len = v.Length();
        return len > 1e-6f ? v / len : fallback;
    }
}
