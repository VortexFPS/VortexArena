using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Spatial and attribute-based selection queries over a <see cref="VmapDocument"/> (backlog T14):
/// select touching, select inside, select by material, and select by entity class.
///
/// Pure and Godot-free so the queries are unit-testable and reusable across Fly, Radiant, and console commands.
/// </summary>
public static class VmapSelectionQueries
{
    private const float BoundsEpsilon = 0.01f;

    /// <summary>
    /// Return all visible brushes, patches, and point entities whose axis-aligned bounds intersect or touch
    /// the union bounds of <paramref name="currentSelection"/>.
    /// </summary>
    public static List<VmapSelection> SelectTouching(
        VmapDocument doc,
        IReadOnlyList<VmapSelection> currentSelection,
        VmapVisibility? visibility = null,
        EntityDefs? defs = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(currentSelection);

        if (!TryGetQueryBounds(doc, currentSelection, defs, out Vector3 qMin, out Vector3 qMax))
            return new List<VmapSelection>();

        return QueryByBounds(doc, qMin, qMax, requireContained: false, visibility, defs);
    }

    /// <summary>
    /// Return all visible brushes, patches, and point entities whose axis-aligned bounds lie completely
    /// inside the union bounds of <paramref name="currentSelection"/>.
    /// </summary>
    public static List<VmapSelection> SelectInside(
        VmapDocument doc,
        IReadOnlyList<VmapSelection> currentSelection,
        VmapVisibility? visibility = null,
        EntityDefs? defs = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(currentSelection);

        if (!TryGetQueryBounds(doc, currentSelection, defs, out Vector3 qMin, out Vector3 qMax))
            return new List<VmapSelection>();

        return QueryByBounds(doc, qMin, qMax, requireContained: true, visibility, defs);
    }

    /// <summary>
    /// Return all visible brushes (and optionally individual face selections when <paramref name="selectFaces"/>
    /// is true, plus patches when selecting objects) using <paramref name="material"/> (case-insensitive).
    /// Matches both base-layer and overlay-layer materials on brush faces.
    /// </summary>
    public static List<VmapSelection> SelectByMaterial(
        VmapDocument doc,
        string material,
        bool selectFaces = false,
        VmapVisibility? visibility = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var results = new List<VmapSelection>();
        if (string.IsNullOrWhiteSpace(material))
            return results;

        string target = material.Trim();

        foreach (VmapBrush brush in doc.Brushes)
        {
            if (visibility is not null && !visibility.IsBrushVisible(brush))
                continue;

            bool brushMatched = false;
            for (int fi = 0; fi < brush.Faces.Count; fi++)
            {
                if (!FaceUsesMaterial(brush.Faces[fi], target))
                    continue;

                if (selectFaces)
                {
                    results.Add(VmapSelection.OfFace(brush.Id, fi));
                }
                else
                {
                    brushMatched = true;
                    break;
                }
            }

            if (brushMatched)
                results.Add(VmapSelection.OfBrush(brush.Id));
        }

        if (!selectFaces)
        {
            foreach (VmapPatch patch in doc.Patches)
            {
                if (visibility is not null && !visibility.IsPatchVisible(patch))
                    continue;
                if (MaterialMatches(patch.Material, target))
                    results.Add(VmapSelection.OfPatch(patch.Id));
            }
        }

        return results;
    }

    /// <summary>
    /// Return all visible entities matching <paramref name="classname"/> (case-insensitive; supports a
    /// trailing <c>*</c> prefix wildcard such as <c>weapon_*</c> or <c>trigger_*</c>).
    /// </summary>
    public static List<VmapSelection> SelectByEntityClass(
        VmapDocument doc,
        string classname,
        VmapVisibility? visibility = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var results = new List<VmapSelection>();
        if (string.IsNullOrWhiteSpace(classname))
            return results;

        string pattern = classname.Trim();
        bool wildcardPrefix = pattern.EndsWith('*') && pattern.Length > 1;
        string prefix = wildcardPrefix ? pattern[..^1] : pattern;
        bool explicitWorldspawn = string.Equals(pattern, "worldspawn", StringComparison.OrdinalIgnoreCase);

        foreach (VmapEntity entity in doc.Entities)
        {
            if (!explicitWorldspawn
                && string.Equals(entity.ClassName, "worldspawn", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (visibility is not null && !visibility.IsEntityVisible(entity))
                continue;

            bool matched = wildcardPrefix
                ? entity.ClassName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                : string.Equals(entity.ClassName, pattern, StringComparison.OrdinalIgnoreCase);

            if (matched)
                results.Add(VmapSelection.OfEntity(entity.Id));
        }

        return results;
    }

    // =============================================================================================
    //  Helpers
    // =============================================================================================

    private static bool TryGetQueryBounds(
        VmapDocument doc,
        IReadOnlyList<VmapSelection> selection,
        EntityDefs? defs,
        out Vector3 mins,
        out Vector3 maxs)
    {
        var brushIds = new List<int>();
        var patchIds = new List<int>();
        var entityIds = new List<int>();

        foreach (VmapSelection s in selection)
        {
            if (s.IsEmpty)
                continue;

            switch (s.Kind)
            {
                case VmapSelectionKind.Brush:
                case VmapSelectionKind.Face:
                case VmapSelectionKind.Edge:
                case VmapSelectionKind.Vertex:
                    if (s.BrushId != 0 && !brushIds.Contains(s.BrushId))
                        brushIds.Add(s.BrushId);
                    break;
                case VmapSelectionKind.Patch:
                    if (s.PatchId != 0 && !patchIds.Contains(s.PatchId))
                        patchIds.Add(s.PatchId);
                    break;
                case VmapSelectionKind.Entity:
                    if (s.EntityId != 0 && !entityIds.Contains(s.EntityId))
                        entityIds.Add(s.EntityId);
                    break;
            }
        }

        return VmapEdit.TryGetSelectionBounds(doc, brushIds, patchIds, entityIds, defs, out mins, out maxs);
    }

    private static List<VmapSelection> QueryByBounds(
        VmapDocument doc,
        Vector3 qMin,
        Vector3 qMax,
        bool requireContained,
        VmapVisibility? visibility,
        EntityDefs? defs)
    {
        var results = new List<VmapSelection>();

        foreach (VmapBrush brush in doc.Brushes)
        {
            if (visibility is not null && !visibility.IsBrushVisible(brush))
                continue;
            if (!VmapWinding.TryGetBounds(brush, out Vector3 lo, out Vector3 hi))
                continue;
            if (MatchesBounds(lo, hi, qMin, qMax, requireContained))
                results.Add(VmapSelection.OfBrush(brush.Id));
        }

        foreach (VmapPatch patch in doc.Patches)
        {
            if (visibility is not null && !visibility.IsPatchVisible(patch))
                continue;
            if (!TryGetPatchBounds(patch, out Vector3 lo, out Vector3 hi))
                continue;
            if (MatchesBounds(lo, hi, qMin, qMax, requireContained))
                results.Add(VmapSelection.OfPatch(patch.Id));
        }

        foreach (VmapEntity entity in doc.Entities)
        {
            if (entity.IsBrushEntity)
                continue;
            if (string.Equals(entity.ClassName, "worldspawn", StringComparison.OrdinalIgnoreCase))
                continue;
            if (visibility is not null && !visibility.IsEntityVisible(entity))
                continue;

            EntityClassDef def = defs?.GetOrPlaceholder(entity.ClassName)
                ?? new EntityClassDef { Name = entity.ClassName };
            Vector3 origin = entity.Origin();
            Vector3 lo = origin + def.DrawMins;
            Vector3 hi = origin + def.DrawMaxs;
            if (MatchesBounds(lo, hi, qMin, qMax, requireContained))
                results.Add(VmapSelection.OfEntity(entity.Id));
        }

        return results;
    }

    private static bool MatchesBounds(Vector3 lo, Vector3 hi, Vector3 qMin, Vector3 qMax, bool requireContained)
    {
        if (requireContained)
        {
            return lo.X >= qMin.X - BoundsEpsilon && hi.X <= qMax.X + BoundsEpsilon
                && lo.Y >= qMin.Y - BoundsEpsilon && hi.Y <= qMax.Y + BoundsEpsilon
                && lo.Z >= qMin.Z - BoundsEpsilon && hi.Z <= qMax.Z + BoundsEpsilon;
        }

        return lo.X <= qMax.X + BoundsEpsilon && hi.X >= qMin.X - BoundsEpsilon
            && lo.Y <= qMax.Y + BoundsEpsilon && hi.Y >= qMin.Y - BoundsEpsilon
            && lo.Z <= qMax.Z + BoundsEpsilon && hi.Z >= qMin.Z - BoundsEpsilon;
    }

    private static bool TryGetPatchBounds(VmapPatch patch, out Vector3 mins, out Vector3 maxs)
    {
        if (patch.Controls.Count == 0)
        {
            mins = maxs = Vector3.Zero;
            return false;
        }

        Vector3 lo = patch.Controls[0];
        Vector3 hi = patch.Controls[0];
        for (int i = 1; i < patch.Controls.Count; i++)
        {
            lo = Vector3.Min(lo, patch.Controls[i]);
            hi = Vector3.Max(hi, patch.Controls[i]);
        }
        mins = lo;
        maxs = hi;
        return true;
    }

    private static bool FaceUsesMaterial(VmapFace face, string material)
    {
        if (MaterialMatches(face.Material, material))
            return true;
        for (int i = 1; i < face.Layers.Count; i++)
            if (MaterialMatches(face.Layers[i].Material, material))
                return true;
        return false;
    }

    private static bool MaterialMatches(string candidate, string query)
    {
        if (string.IsNullOrEmpty(candidate))
            return false;
        return string.Equals(candidate, query, StringComparison.OrdinalIgnoreCase);
    }
}
