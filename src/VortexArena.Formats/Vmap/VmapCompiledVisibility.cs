using VortexArena.Formats.Bsp;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Whether the visibility data of a compiled map still holds for a document that was imported from it.
///
/// The compiler worked out which parts of a map can see each other from the solid brushes of the world. Paint,
/// decoration, lights, items and added brushes leave that true, for they open no new line of sight. A solid brush
/// that was moved, cut or deleted may have, and so may one that was made passable, turned into glass or handed to a
/// door. Then the data is not used and everything counts as visible.
/// </summary>
public static class VmapCompiledVisibility
{
    private const int ContentsSolid = 0x1;
    private const int ContentsTranslucent = 0x2000_0000;

    /// <summary>True when every brush of the world that can block sight in <paramref name="bsp"/> is still in
    /// <paramref name="doc"/>, with the planes it had, and still blocks it.</summary>
    /// <param name="seesThrough">Whether one can look through a material. Asked only for faces that were repainted.
    /// Without it a repainted face counts as one that can be looked through.</param>
    public static bool StillHolds(VmapDocument doc, BspData bsp, Func<string, bool>? seesThrough = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(bsp);
        if (!doc.Manifest.SourceKind.Equals("bsp", StringComparison.OrdinalIgnoreCase) || bsp.Models.Length == 0)
            return false;

        // The importer numbers a brush by its place in the file.
        var kept = new VmapBrush?[bsp.Brushes.Length];
        foreach (VmapBrush brush in doc.Brushes)
            if (brush.Id > 0 && brush.Id <= kept.Length)
                kept[brush.Id - 1] = brush;
        // A door opens, whoever built it.
        foreach (VmapEntity entity in doc.Entities)
            if (!entity.ClassName.Equals("worldspawn", StringComparison.OrdinalIgnoreCase))
                foreach (int id in entity.BrushIds)
                    if (id > 0 && id <= kept.Length)
                        kept[id - 1] = null;

        BspModel world = bsp.Models[0];
        int end = Math.Min(world.FirstBrush + world.BrushCount, bsp.Brushes.Length);
        for (int i = Math.Max(0, world.FirstBrush); i < end; i++)
        {
            BspBrush was = bsp.Brushes[i];
            if (was.SideCount < 4 || was.TextureIndex < 0 || was.TextureIndex >= bsp.Textures.Length)
                continue;
            int contents = bsp.Textures[was.TextureIndex].ContentFlags;
            if ((contents & ContentsSolid) == 0 || (contents & ContentsTranslucent) != 0)
                continue;
            if (kept[i] is not { } brush || !Blocks(brush) || !SameFaces(brush, bsp, was, seesThrough))
                return false;
        }
        return true;
    }

    // Zero stands for solid, see VmapBrush.ContentFlags.
    private static bool Blocks(VmapBrush brush) => brush.SubmodelIndex == 0
        && (brush.ContentFlags == 0 || (brush.ContentFlags & (ContentsSolid | ContentsTranslucent)) == ContentsSolid);

    private static bool SameFaces(VmapBrush brush, BspData bsp, BspBrush was, Func<string, bool>? seesThrough)
    {
        int face = 0;
        for (int s = was.FirstSide; s < was.FirstSide + was.SideCount; s++)
        {
            if (s < 0 || s >= bsp.BrushSides.Length)
                continue;
            BspBrushSide side = bsp.BrushSides[s];
            int index = side.PlaneIndex;
            if (index < 0 || index >= bsp.Planes.Length)
                continue;
            if (face >= brush.Faces.Count)
                return false;
            BspPlane plane = bsp.Planes[index];
            string material = brush.Faces[face].Material;
            int texture = (uint)side.TextureIndex < (uint)bsp.Textures.Length ? side.TextureIndex : was.TextureIndex;
            if (!material.Equals(bsp.Textures[texture].ShaderName, StringComparison.OrdinalIgnoreCase)
                && (seesThrough is null || seesThrough(material)))
                return false;
            VmapPlane now = brush.Faces[face++].Plane;
            // The text format rounds, so a plane read back is not the same to the last bit.
            if ((now.Normal - plane.Normal).LengthSquared() > 1e-8f || Math.Abs(now.Dist - plane.Distance) > .01f)
                return false;
        }
        return face == brush.Faces.Count;
    }
}
