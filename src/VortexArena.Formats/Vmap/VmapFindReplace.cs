using System.Globalization;
using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Search domain for map-editor Find &amp; Replace operations (backlog T8, overhaul plan §9).
/// </summary>
public enum FindReplaceScope
{
    /// <summary>Inspect every object in the document regardless of selection or view filters.</summary>
    Map,

    /// <summary>Restrict matches to the current selection (faces, brushes, patches, or brush entities).</summary>
    Selection,

    /// <summary>Restrict matches to objects currently visible under <see cref="VmapVisibility"/>.</summary>
    Visible,
}

/// <summary>One matched brush face or bezier patch returned by <see cref="VmapFindReplace.PreviewTextureReplace"/>.</summary>
public readonly record struct TextureMatchLocation(
    bool IsPatch,
    int BrushId,
    int FaceIndex,
    int PatchId,
    string Material)
{
    public static TextureMatchLocation ForFace(int brushId, int faceIndex, string material)
        => new(IsPatch: false, BrushId: brushId, FaceIndex: faceIndex, PatchId: 0, Material: material);

    public static TextureMatchLocation ForPatch(int patchId, string material)
        => new(IsPatch: true, BrushId: 0, FaceIndex: -1, PatchId: patchId, Material: material);

    /// <summary>Convert this match location into a selectable <see cref="VmapSelection"/>.</summary>
    public VmapSelection ToSelection()
        => IsPatch ? VmapSelection.OfPatch(PatchId) : VmapSelection.OfFace(BrushId, FaceIndex);
}

/// <summary>
/// Live preview result of a texture find query before committing any document change (backlog T8).
/// </summary>
public sealed record TextureReplacePreview(
    int FaceCount,
    int BrushCount,
    int PatchCount,
    IReadOnlyList<TextureMatchLocation> Matches)
{
    public static readonly TextureReplacePreview Empty =
        new(0, 0, 0, Array.Empty<TextureMatchLocation>());

    /// <summary>Total matched surfaces (brush faces plus bezier patches).</summary>
    public int TotalCount => FaceCount + PatchCount;

    /// <summary>Human-readable preview count line (e.g. <c>"Matches 14 faces on 5 brushes"</c>).</summary>
    public string FormatSummary()
    {
        if (TotalCount == 0)
            return "No matches";

        string facePart = FaceCount > 0
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"{FaceCount} {(FaceCount == 1 ? "face" : "faces")} on {BrushCount} {(BrushCount == 1 ? "brush" : "brushes")}")
            : string.Empty;

        string patchPart = PatchCount > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{PatchCount} {(PatchCount == 1 ? "patch" : "patches")}")
            : string.Empty;

        if (facePart.Length > 0 && patchPart.Length > 0)
            return $"Matches {facePart}, {patchPart}";
        if (facePart.Length > 0)
            return $"Matches {facePart}";
        return $"Matches {patchPart}";
    }
}

/// <summary>One matched entity returned by <see cref="VmapFindReplace.FindEntities"/>.</summary>
public sealed record EntityFindResult(
    int EntityId,
    string ClassName,
    string TargetName,
    Vector3 WorldPos,
    Vector3 FocusTargetPos,
    string Summary,
    bool IsBrushEntity);

/// <summary>
/// Single atomic undoable <see cref="IVmapOp"/> replacing materials across any combination of brush faces
/// and bezier patches (backlog T8). Declares every touched brush and patch id up front so
/// <see cref="VmapEditSession"/> snapshots and restores the entire replacement in one undo step.
/// </summary>
public sealed class ReplaceMaterialsOp : IVmapOp
{
    private readonly (int BrushId, int FaceIndex)[] _faces;
    private readonly int[] _patchIds;
    private readonly int[] _touchedBrushIds;
    private readonly string _replacementMaterial;
    private readonly string _description;

    public ReplaceMaterialsOp(
        IReadOnlyList<(int BrushId, int FaceIndex)> faces,
        IReadOnlyList<int> patchIds,
        string replacementMaterial,
        string? description = null)
    {
        ArgumentNullException.ThrowIfNull(faces);
        ArgumentNullException.ThrowIfNull(patchIds);

        _faces = faces.ToArray();
        _patchIds = patchIds.Distinct().ToArray();
        _replacementMaterial = replacementMaterial ?? string.Empty;

        var brushSet = new HashSet<int>();
        var brushList = new List<int>();
        for (int i = 0; i < _faces.Length; i++)
        {
            if (brushSet.Add(_faces[i].BrushId))
                brushList.Add(_faces[i].BrushId);
        }
        _touchedBrushIds = brushList.ToArray();

        if (!string.IsNullOrWhiteSpace(description))
        {
            _description = description.Trim();
        }
        else
        {
            string shortMat = EditorStatusFormatter.FormatShortMaterial(_replacementMaterial);
            string target = shortMat.Length > 0 ? shortMat : _replacementMaterial;
            if (_faces.Length > 0 && _patchIds.Length > 0)
            {
                _description = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Replace texture on {_faces.Length} faces, {_patchIds.Length} patches -> {target}");
            }
            else if (_faces.Length > 0)
            {
                _description = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Replace texture on {_faces.Length} {(_faces.Length == 1 ? "face" : "faces")} -> {target}");
            }
            else
            {
                _description = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Replace texture on {_patchIds.Length} {(_patchIds.Length == 1 ? "patch" : "patches")} -> {target}");
            }
        }
    }

    public IReadOnlyList<int> TouchedBrushIds => _touchedBrushIds;
    public IReadOnlyList<int> TouchedPatchIds => _patchIds;
    public string ReplacementMaterial => _replacementMaterial;
    public int FaceTargetCount => _faces.Length;
    public int PatchTargetCount => _patchIds.Length;

    public string Describe() => _description;

    public bool Apply(VmapDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (_faces.Length == 0 && _patchIds.Length == 0)
            return false;

        bool changed = false;

        for (int i = 0; i < _faces.Length; i++)
        {
            (int brushId, int faceIndex) = _faces[i];
            if (doc.FindBrush(brushId) is not { } brush)
                continue;
            if (faceIndex < 0 || faceIndex >= brush.Faces.Count)
                continue;
            if (string.Equals(brush.Faces[faceIndex].Material, _replacementMaterial, StringComparison.Ordinal))
                continue;

            brush.Faces[faceIndex].Material = _replacementMaterial;
            changed = true;
        }

        for (int i = 0; i < _patchIds.Length; i++)
        {
            if (doc.FindPatch(_patchIds[i]) is not { } patch)
                continue;
            if (string.Equals(patch.Material, _replacementMaterial, StringComparison.Ordinal))
                continue;

            patch.Material = _replacementMaterial;
            changed = true;
        }

        return changed;
    }
}

/// <summary>
/// Pure Godot-free Find &amp; Replace engine for textures and entities (backlog T8, overhaul plan §9).
/// Supports whole-map, selection-scoped, and visibility-scoped texture search/preview, single-op undoable
/// batch material replacement (brush faces + bezier patches), and classname/key/value entity lookup.
/// </summary>
public static class VmapFindReplace
{
    private static readonly Vector3 DefaultFocusOffset = new(-160f, -120f, 80f);

    /// <summary>
    /// Preview all brush faces (and optionally patches) matching <paramref name="findMaterial"/> within
    /// <paramref name="scope"/>, using a multi-item selection list.
    /// </summary>
    public static TextureReplacePreview PreviewTextureReplace(
        VmapDocument doc,
        string? findMaterial,
        FindReplaceScope scope = FindReplaceScope.Map,
        IReadOnlyList<VmapSelection>? selection = null,
        VmapVisibility? vis = null,
        bool exactMatch = false,
        bool includePatches = true)
    {
        ArgumentNullException.ThrowIfNull(doc);

        string needle = findMaterial?.Trim() ?? string.Empty;
        if (needle.Length == 0)
            return TextureReplacePreview.Empty;

        SelectionScopeFilter? selFilter = scope == FindReplaceScope.Selection
            ? BuildSelectionFilter(doc, selection)
            : null;
        if (scope == FindReplaceScope.Selection && selFilter!.IsEmpty)
            return TextureReplacePreview.Empty;

        var matches = new List<TextureMatchLocation>();
        var matchedBrushes = new HashSet<int>();
        int faceCount = 0;
        int patchCount = 0;

        for (int bi = 0; bi < doc.Brushes.Count; bi++)
        {
            VmapBrush brush = doc.Brushes[bi];
            if (scope == FindReplaceScope.Visible && vis is not null && !vis.IsBrushVisible(brush))
                continue;

            bool wholeBrushSelected = selFilter is null || selFilter.WholeBrushIds.Contains(brush.Id);
            HashSet<int>? selectedFaces = null;
            if (!wholeBrushSelected && !selFilter!.SelectedFacesByBrush.TryGetValue(brush.Id, out selectedFaces))
                continue;

            for (int fi = 0; fi < brush.Faces.Count; fi++)
            {
                if (!wholeBrushSelected && !selectedFaces!.Contains(fi))
                    continue;

                string mat = brush.Faces[fi].Material;
                if (!MaterialMatches(mat, needle, exactMatch))
                    continue;

                matches.Add(TextureMatchLocation.ForFace(brush.Id, fi, mat));
                matchedBrushes.Add(brush.Id);
                faceCount++;
            }
        }

        if (includePatches)
        {
            for (int pi = 0; pi < doc.Patches.Count; pi++)
            {
                VmapPatch patch = doc.Patches[pi];
                if (scope == FindReplaceScope.Visible && vis is not null && !vis.IsPatchVisible(patch))
                    continue;
                if (selFilter is not null && !selFilter.PatchIds.Contains(patch.Id))
                    continue;

                if (!MaterialMatches(patch.Material, needle, exactMatch))
                    continue;

                matches.Add(TextureMatchLocation.ForPatch(patch.Id, patch.Material));
                patchCount++;
            }
        }

        if (matches.Count == 0)
            return TextureReplacePreview.Empty;

        return new TextureReplacePreview(faceCount, matchedBrushes.Count, patchCount, matches);
    }

    /// <summary>
    /// Preview all brush faces (and optionally patches) matching <paramref name="findMaterial"/> within
    /// <paramref name="scope"/>, scoped to a single <see cref="VmapSelection"/>.
    /// </summary>
    public static TextureReplacePreview PreviewTextureReplace(
        VmapDocument doc,
        string? findMaterial,
        FindReplaceScope scope,
        VmapSelection selection,
        VmapVisibility? vis = null,
        bool exactMatch = false,
        bool includePatches = true)
    {
        IReadOnlyList<VmapSelection>? list = selection.IsEmpty ? null : new[] { selection };
        return PreviewTextureReplace(doc, findMaterial, scope, list, vis, exactMatch, includePatches);
    }

    /// <summary>
    /// Build a single undoable <see cref="IVmapOp"/> that replaces every matching surface's material with
    /// <paramref name="replaceMaterial"/>. Returns <c>null</c> when nothing would change or inputs are empty.
    /// </summary>
    public static IVmapOp? BuildTextureReplaceOp(
        VmapDocument doc,
        string? findMaterial,
        string? replaceMaterial,
        FindReplaceScope scope = FindReplaceScope.Map,
        IReadOnlyList<VmapSelection>? selection = null,
        VmapVisibility? vis = null,
        bool exactMatch = false,
        bool includePatches = true)
    {
        ArgumentNullException.ThrowIfNull(doc);

        string replacement = replaceMaterial?.Trim() ?? string.Empty;
        if (replacement.Length == 0)
            return null;

        TextureReplacePreview preview = PreviewTextureReplace(
            doc, findMaterial, scope, selection, vis, exactMatch, includePatches);
        return BuildTextureReplaceOp(preview, replacement);
    }

    /// <summary>
    /// Build a single undoable <see cref="IVmapOp"/> scoped to a single <see cref="VmapSelection"/>.
    /// </summary>
    public static IVmapOp? BuildTextureReplaceOp(
        VmapDocument doc,
        string? findMaterial,
        string? replaceMaterial,
        FindReplaceScope scope,
        VmapSelection selection,
        VmapVisibility? vis = null,
        bool exactMatch = false,
        bool includePatches = true)
    {
        IReadOnlyList<VmapSelection>? list = selection.IsEmpty ? null : new[] { selection };
        return BuildTextureReplaceOp(doc, findMaterial, replaceMaterial, scope, list, vis, exactMatch, includePatches);
    }

    /// <summary>
    /// Build a single undoable <see cref="IVmapOp"/> from a previously computed <see cref="TextureReplacePreview"/>.
    /// Returns <c>null</c> when no target actually differs from <paramref name="replaceMaterial"/>.
    /// </summary>
    public static IVmapOp? BuildTextureReplaceOp(TextureReplacePreview preview, string? replaceMaterial)
    {
        ArgumentNullException.ThrowIfNull(preview);
        string replacement = replaceMaterial?.Trim() ?? string.Empty;
        if (replacement.Length == 0 || preview.TotalCount == 0)
            return null;

        var faces = new List<(int BrushId, int FaceIndex)>(preview.FaceCount);
        var patches = new List<int>(preview.PatchCount);

        for (int i = 0; i < preview.Matches.Count; i++)
        {
            TextureMatchLocation m = preview.Matches[i];
            if (string.Equals(m.Material, replacement, StringComparison.Ordinal))
                continue;

            if (m.IsPatch)
                patches.Add(m.PatchId);
            else
                faces.Add((m.BrushId, m.FaceIndex));
        }

        if (faces.Count == 0 && patches.Count == 0)
            return null;

        return new ReplaceMaterialsOp(faces, patches, replacement);
    }

    /// <summary>
    /// Find entities matching optional case-insensitive substring filters on classname, key name, and value
    /// (backlog T8). When both <paramref name="keyFilter"/> and <paramref name="valueFilter"/> are set, they
    /// must match on the SAME key/value pair of the entity.
    /// </summary>
    public static IReadOnlyList<EntityFindResult> FindEntities(
        VmapDocument doc,
        string? classnameFilter,
        string? keyFilter,
        string? valueFilter,
        FindReplaceScope scope = FindReplaceScope.Map,
        IReadOnlyList<VmapSelection>? selection = null,
        VmapVisibility? vis = null)
    {
        ArgumentNullException.ThrowIfNull(doc);

        string clsNeedle = classnameFilter?.Trim() ?? string.Empty;
        string keyNeedle = keyFilter?.Trim() ?? string.Empty;
        string valNeedle = valueFilter?.Trim() ?? string.Empty;

        bool explicitWorldspawn = clsNeedle.Length > 0
            && "worldspawn".Contains(clsNeedle, StringComparison.OrdinalIgnoreCase);

        HashSet<int>? selectedEntityIds = null;
        if (scope == FindReplaceScope.Selection)
        {
            selectedEntityIds = CollectSelectedEntityIds(doc, selection);
            if (selectedEntityIds.Count == 0)
                return Array.Empty<EntityFindResult>();
        }

        var results = new List<EntityFindResult>();
        for (int i = 0; i < doc.Entities.Count; i++)
        {
            VmapEntity ent = doc.Entities[i];
            bool isWorldspawn = string.Equals(ent.ClassName, "worldspawn", StringComparison.OrdinalIgnoreCase);

            // Hide worldspawn from general browsing unless explicitly matched by classname or key/value filters.
            if (isWorldspawn && !explicitWorldspawn && keyNeedle.Length == 0 && valNeedle.Length == 0)
                continue;

            if (scope == FindReplaceScope.Visible && vis is not null && !vis.IsEntityVisible(ent))
                continue;

            if (selectedEntityIds is not null && !selectedEntityIds.Contains(ent.Id))
                continue;

            if (clsNeedle.Length > 0
                && !ent.ClassName.Contains(clsNeedle, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!EntityMatchesKeyValue(ent, keyNeedle, valNeedle))
                continue;

            Vector3 worldPos = ResolveEntityWorldPos(doc, ent);
            Vector3 focusPos = worldPos + DefaultFocusOffset;
            string targetName = ent.Fields.TryGetValue("targetname", out string? tn) ? tn.Trim() : string.Empty;
            string summary = FormatEntitySummary(ent, targetName, worldPos, keyNeedle, valNeedle);

            results.Add(new EntityFindResult(
                EntityId: ent.Id,
                ClassName: ent.ClassName,
                TargetName: targetName,
                WorldPos: worldPos,
                FocusTargetPos: focusPos,
                Summary: summary,
                IsBrushEntity: ent.IsBrushEntity));
        }

        return results;
    }

    /// <summary>Collect all distinct non-empty material paths present in <paramref name="doc"/>, sorted alphabetically.</summary>
    public static IReadOnlyList<string> CollectDistinctMaterials(VmapDocument doc, bool includeToolMaterials = false)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int bi = 0; bi < doc.Brushes.Count; bi++)
        {
            VmapBrush b = doc.Brushes[bi];
            for (int fi = 0; fi < b.Faces.Count; fi++)
            {
                string m = b.Faces[fi].Material;
                if (string.IsNullOrWhiteSpace(m))
                    continue;
                if (!includeToolMaterials && VmapBrush.IsToolMaterial(m))
                    continue;
                set.Add(m);
            }
        }

        for (int pi = 0; pi < doc.Patches.Count; pi++)
        {
            string m = doc.Patches[pi].Material;
            if (string.IsNullOrWhiteSpace(m))
                continue;
            if (!includeToolMaterials && VmapBrush.IsToolMaterial(m))
                continue;
            set.Add(m);
        }

        var list = set.ToList();
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list;
    }

    // ---- Internal helpers ----

    private static bool MaterialMatches(string? candidate, string needle, bool exactMatch)
    {
        if (string.IsNullOrEmpty(candidate))
            return false;

        return exactMatch
            ? string.Equals(candidate, needle, StringComparison.OrdinalIgnoreCase)
            : candidate.Contains(needle, StringComparison.OrdinalIgnoreCase);
    }

    private static bool EntityMatchesKeyValue(VmapEntity ent, string keyNeedle, string valNeedle)
    {
        if (keyNeedle.Length == 0 && valNeedle.Length == 0)
            return true;

        bool hasKey = keyNeedle.Length > 0;
        bool hasVal = valNeedle.Length > 0;

        foreach (KeyValuePair<string, string> kv in ent.Fields)
        {
            bool keyOk = !hasKey || kv.Key.Contains(keyNeedle, StringComparison.OrdinalIgnoreCase);
            bool valOk = !hasVal || kv.Value.Contains(valNeedle, StringComparison.OrdinalIgnoreCase);
            if (keyOk && valOk)
                return true;
        }

        // Also match synthesized classname if Fields did not mirror it explicitly.
        if ((!hasKey || "classname".Contains(keyNeedle, StringComparison.OrdinalIgnoreCase))
            && (!hasVal || ent.ClassName.Contains(valNeedle, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private static Vector3 ResolveEntityWorldPos(VmapDocument doc, VmapEntity ent)
    {
        if (ent.IsBrushEntity
            && VmapEdit.TryGetSelectionBounds(doc, ent.BrushIds, ent.PatchIds, null, null, out Vector3 mins, out Vector3 maxs))
        {
            return (mins + maxs) * 0.5f;
        }

        return ent.Origin();
    }

    private static string FormatEntitySummary(
        VmapEntity ent,
        string targetName,
        Vector3 worldPos,
        string keyNeedle,
        string valNeedle)
    {
        string cls = string.IsNullOrEmpty(ent.ClassName) ? $"entity #{ent.Id}" : ent.ClassName;
        string namePart = targetName.Length > 0 ? $" \"{targetName}\"" : string.Empty;

        string extra = string.Empty;
        if (keyNeedle.Length > 0 || valNeedle.Length > 0)
        {
            foreach (KeyValuePair<string, string> kv in ent.Fields)
            {
                if (string.Equals(kv.Key, "classname", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(kv.Key, "origin", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                bool keyOk = keyNeedle.Length == 0 || kv.Key.Contains(keyNeedle, StringComparison.OrdinalIgnoreCase);
                bool valOk = valNeedle.Length == 0 || kv.Value.Contains(valNeedle, StringComparison.OrdinalIgnoreCase);
                if (keyOk && valOk)
                {
                    extra = $" [{kv.Key}={kv.Value}]";
                    break;
                }
            }
        }
        else if (ent.Fields.TryGetValue("target", out string? target) && !string.IsNullOrWhiteSpace(target))
        {
            extra = $" -> {target.Trim()}";
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{cls}{namePart}{extra} ({worldPos.X:0}, {worldPos.Y:0}, {worldPos.Z:0})");
    }

    private static HashSet<int> CollectSelectedEntityIds(VmapDocument doc, IReadOnlyList<VmapSelection>? selection)
    {
        var ids = new HashSet<int>();
        if (selection is null)
            return ids;

        for (int i = 0; i < selection.Count; i++)
        {
            VmapSelection s = selection[i];
            if (s.Kind == VmapSelectionKind.Entity && s.EntityId != 0)
            {
                ids.Add(s.EntityId);
            }
            else if (s.Kind is VmapSelectionKind.Brush or VmapSelectionKind.Face or VmapSelectionKind.Edge or VmapSelectionKind.Vertex
                     && s.BrushId != 0
                     && doc.OwnerOfBrush(s.BrushId) is { } brushOwner)
            {
                ids.Add(brushOwner.Id);
            }
            else if (s.Kind == VmapSelectionKind.Patch
                     && s.PatchId != 0
                     && doc.OwnerOfPatch(s.PatchId) is { } patchOwner)
            {
                ids.Add(patchOwner.Id);
            }
        }
        return ids;
    }

    private sealed class SelectionScopeFilter
    {
        public HashSet<int> WholeBrushIds { get; } = new();
        public Dictionary<int, HashSet<int>> SelectedFacesByBrush { get; } = new();
        public HashSet<int> PatchIds { get; } = new();

        public bool IsEmpty => WholeBrushIds.Count == 0 && SelectedFacesByBrush.Count == 0 && PatchIds.Count == 0;
    }

    private static SelectionScopeFilter BuildSelectionFilter(VmapDocument doc, IReadOnlyList<VmapSelection>? selection)
    {
        var filter = new SelectionScopeFilter();
        if (selection is null || selection.Count == 0)
            return filter;

        for (int i = 0; i < selection.Count; i++)
        {
            VmapSelection s = selection[i];
            if (s.IsEmpty)
                continue;

            switch (s.Kind)
            {
                case VmapSelectionKind.Face:
                    if (s.BrushId != 0 && s.FaceIndex >= 0)
                    {
                        if (!filter.SelectedFacesByBrush.TryGetValue(s.BrushId, out HashSet<int>? set))
                        {
                            set = new HashSet<int>();
                            filter.SelectedFacesByBrush[s.BrushId] = set;
                        }
                        set.Add(s.FaceIndex);
                    }
                    break;

                case VmapSelectionKind.Brush:
                case VmapSelectionKind.Edge:
                case VmapSelectionKind.Vertex:
                    if (s.BrushId != 0)
                        filter.WholeBrushIds.Add(s.BrushId);
                    break;

                case VmapSelectionKind.Patch:
                    if (s.PatchId != 0)
                        filter.PatchIds.Add(s.PatchId);
                    break;

                case VmapSelectionKind.Entity:
                    if (s.EntityId != 0 && doc.FindEntity(s.EntityId) is { IsBrushEntity: true } ent)
                    {
                        for (int bi = 0; bi < ent.BrushIds.Count; bi++)
                            filter.WholeBrushIds.Add(ent.BrushIds[bi]);
                        for (int pi = 0; pi < ent.PatchIds.Count; pi++)
                            filter.PatchIds.Add(ent.PatchIds[pi]);
                    }
                    break;
            }
        }

        return filter;
    }
}
