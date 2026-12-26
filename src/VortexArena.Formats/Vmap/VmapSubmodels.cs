namespace VortexArena.Formats.Vmap;

/// <summary>
/// Takes a document's inline models apart. Brushes and meshes name their submodel; a patch only appears in the
/// list of the entity that owns it.
/// </summary>
public static class VmapSubmodels
{
    /// <summary>The patches owned by the entities whose <c>model "*N"</c> is in <paramref name="submodels"/>.</summary>
    public static HashSet<int> PatchIds(VmapDocument doc, IReadOnlySet<int> submodels)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(submodels);
        var ids = new HashSet<int>();
        foreach (VmapEntity entity in doc.Entities)
            if (entity.PatchIds.Count > 0 && TryGetSubmodel(entity, out int index) && submodels.Contains(index))
                ids.UnionWith(entity.PatchIds);
        return ids;
    }

    /// <summary>
    /// One small document per submodel that has anything in it, in index order. The parts are the source's own
    /// objects, not copies: draw from them, do not edit them.
    /// </summary>
    public static IEnumerable<(int Submodel, VmapDocument Part)> Extract(VmapDocument doc, IReadOnlySet<int> submodels)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(submodels);
        var parts = new SortedDictionary<int, VmapDocument>();
        VmapDocument Part(int index)
        {
            if (!parts.TryGetValue(index, out VmapDocument? part))
            {
                parts[index] = part = new VmapDocument { Manifest = doc.Manifest };
                part.BlendMaps.AddRange(doc.BlendMaps);
            }
            return part;
        }

        foreach (VmapBrush brush in doc.Brushes)
            if (brush.SubmodelIndex > 0 && submodels.Contains(brush.SubmodelIndex))
                Part(brush.SubmodelIndex).Brushes.Add(brush);
        foreach (VmapMesh mesh in doc.Meshes)
            if (mesh.SubmodelIndex > 0 && submodels.Contains(mesh.SubmodelIndex))
                Part(mesh.SubmodelIndex).Meshes.Add(mesh);

        var owner = new Dictionary<int, int>();
        foreach (VmapEntity entity in doc.Entities)
            if (entity.PatchIds.Count > 0 && TryGetSubmodel(entity, out int index) && submodels.Contains(index))
                foreach (int id in entity.PatchIds)
                    owner[id] = index;
        if (owner.Count > 0)
            foreach (VmapPatch patch in doc.Patches)
                if (owner.TryGetValue(patch.Id, out int index))
                    Part(index).Patches.Add(patch);

        foreach ((int index, VmapDocument part) in parts)
            yield return (index, part);
    }

    /// <summary>
    /// The parts that move or go away in play: doors, lifts, spinning wheels, crates to break. The map's own light
    /// compiler lets none of them cast a baked shadow, since the shadow would stay when they leave.
    /// </summary>
    public static bool Moves(string? className)
        => className is not null && (className.StartsWith("func_door", StringComparison.OrdinalIgnoreCase)
            || className.StartsWith("func_assault", StringComparison.OrdinalIgnoreCase)
            || className.ToLowerInvariant() is "func_plat" or "func_button" or "func_train" or "func_pendulum" or "func_bobbing"
                or "func_rotating" or "func_fourier" or "func_vectormamamam" or "func_breakable");

    /// <summary>The submodels, brushes and patches of every entity that <see cref="Moves"/>.</summary>
    public static (HashSet<int> Submodels, HashSet<int> Brushes, HashSet<int> Patches) Moving(VmapDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var found = (Submodels: new HashSet<int>(), Brushes: new HashSet<int>(), Patches: new HashSet<int>());
        foreach (VmapEntity entity in doc.Entities)
        {
            if (!Moves(entity.ClassName)) continue;
            if (TryGetSubmodel(entity, out int index)) found.Submodels.Add(index);
            found.Brushes.UnionWith(entity.BrushIds);
            found.Patches.UnionWith(entity.PatchIds);
        }
        return found;
    }

    private static bool TryGetSubmodel(VmapEntity entity, out int index)
    {
        index = 0;
        return entity.Fields.TryGetValue("model", out string? model) && model.Length > 1 && model[0] == '*'
            && int.TryParse(model.AsSpan(1), out index) && index > 0;
    }
}
