using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

public enum DecorSupport { Field, Pipe, Post, Sill, Vent, Curb, GuideHousing, GuideLens }

/// <summary>Shared paint datums for a room, in Quake Z. Choose the two most
/// substantial raised landings. An adjacent tread or a decorative lip cannot
/// start another stripe. A missing landing collapses onto the ground datum.</summary>
public static class DecorElevation
{
    // Preserve authored material *boundaries* where the map has identified
    // a fitting. Generic metal, aggregate and patch filler stay in the field.
    // Use a closed set of part classes so batching never splits by texture path.
    public static DecorSupport Support(DecorSolvedSurface skin)
    {
        if (skin.Finish.Material == DecorMaterialSet.None) return DecorSupport.Field;
        if (skin.Finish.PipeAxis != 0) return DecorSupport.Pipe;
        // A whole wall is a wall, whatever its texture was named after.
        if (skin.Finish.Broad) return DecorSupport.Field;
        string name = skin.OriginalMaterial;
        var part = name.AsSpan(name.LastIndexOf('/') + 1);
        if (skin.SurfaceRole == SurfaceRole.Ramp && part.StartsWith("trim-metalsupp", StringComparison.OrdinalIgnoreCase))
            return DecorSupport.Curb;
        if (skin.SurfaceRole is not (SurfaceRole.WallMain or SurfaceRole.WallLower or SurfaceRole.WallUpper))
            return DecorSupport.Field;
        if (part.Contains("rib", StringComparison.OrdinalIgnoreCase) && part.StartsWith("wall-", StringComparison.OrdinalIgnoreCase))
            return DecorSupport.Vent;
        // A flat face with a picture of pipes has no axis to wind a collar round.
        if (part.Contains("pipe", StringComparison.OrdinalIgnoreCase)) return skin.Finish.Rail > 0 ? DecorSupport.Field : DecorSupport.Pipe;
        if (part.StartsWith("trim-vert", StringComparison.OrdinalIgnoreCase) ||
            part.StartsWith("trim-metalsupp", StringComparison.OrdinalIgnoreCase) ||
            part.StartsWith("trim-support", StringComparison.OrdinalIgnoreCase)) return DecorSupport.Post;
        if (part.StartsWith("trim-baseboard", StringComparison.OrdinalIgnoreCase) ||
            part.StartsWith("trim-horz", StringComparison.OrdinalIgnoreCase)) return DecorSupport.Sill;
        return DecorSupport.Field;
    }

    // A small upward light sometimes shares a brush with an unlit back,
    // two cheeks and a bevel. Material roles alone treat the faces as a wall,
    // a tiny landing and two ramps. Keep them together as one piece of hardware.
    internal static int GuideLens(VmapBrush brush)
    {
        for (int i = 0; i < brush.Faces.Count; ++i)
        {
            var f = brush.Faces[i];
            if (f.Plane.Normal.Z is < .56f or > .98f) continue;
            string name = f.Material;
            if (!name.AsSpan(name.LastIndexOf('/') + 1).Contains("light", StringComparison.OrdinalIgnoreCase)) continue;
            var lens = VmapWinding.BuildFaceWinding(brush, i);
            if (lens.Length < 3) continue;
            float area = 0;
            for (int j = 2; j < lens.Length; ++j)
                area += Vector3.Cross(lens[j-1]-lens[0], lens[j]-lens[0]).Length() * .5f;
            if (area is < 32 or > 1056) continue;
            var lo = lens[0];
            var hi = lo;
            for (int j = 0; j < brush.Faces.Count; ++j)
            foreach (var corner in VmapWinding.BuildFaceWinding(brush, j))
            {
                lo = Vector3.Min(lo, corner);
                hi = Vector3.Max(hi, corner);
            }
            var size = hi - lo;
            if (size.Z is >= 3 and <= 20 && size.X <= 48 && size.Y <= 48) return i;
        }
        return -1;
    }

    internal static Vector4[] GuideCoordinates(DecorSurfaceSkinMesh source, bool lens)
    {
        // An oriented frame keeps a rotated marker's slot parallel to the
        // edge. Coordinates are local, independent of the source texture UV.
        var verts = source.VerticesQuake;
        var normal = source.NormalsQuake[0];
        var along = MathF.Abs(normal.Z) > .999f ? Vector3.UnitX :
            Vector3.Normalize(Vector3.Cross(Vector3.UnitZ, normal));
        var up = Vector3.Cross(normal, along);
        Vector2 Project(Vector3 p) => new(Vector3.Dot(p, along), Vector3.Dot(p, up));
        var lo = Project(verts[0]);
        var hi = lo;
        foreach (var point in verts)
        {
            var uv = Project(point);
            lo = Vector2.Min(lo, uv);
            hi = Vector2.Max(hi, uv);
        }
        var tag = lens ? DecorSupport.GuideLens : DecorSupport.GuideHousing;
        var span = Vector2.Max(hi-lo, new Vector2(.001f));
        // A thin toe strip has no space for fasteners. Reserve alpha below
        // the 0.5 ramp sentinel to encode the panel proportions.
        float ratio = Math.Clamp(span.X/span.Y, .25f, 4f);
        var attributes = new Vector4[verts.Count];
        for (int k=0; k<verts.Count; k++)
        {
            var uv = (Project(verts[k])-lo)/span;
            attributes[k] = new Vector4((int)tag/8f, uv.X, uv.Y, ratio*.12f);
        }
        return attributes;
    }

    // Tube sections are often labelled as panels. Find the longitudinal axis
    // on a pair of equal radial spans. Restrict inference to machine skins so
    // a rounded masonry return cannot acquire collars or bleed onto a deck.
    public static byte PipeAxis(InterpretedSurfaceRun run)
    {
        if (!run.IsPatch) return 0;
        string name = run.DominantMaterial;
        var part = name.AsSpan(name.LastIndexOf('/') + 1);
        if (!(part.StartsWith("panel-",StringComparison.OrdinalIgnoreCase) ||
              part.StartsWith("wall-bigrib",StringComparison.OrdinalIgnoreCase) ||
              part.Contains("pipe",StringComparison.OrdinalIgnoreCase))) return 0;
        var s = run.BoundsMax - run.BoundsMin;
        for (int i=0; i<3; ++i)
        {
            float radius = s[(i+1)%3];
            if (radius >= 6 && radius <= 96 && Math.Abs(radius-s[(i+2)%3]) < .25f &&
                s[i] >= radius * 1.9f) return (byte)(i+1);
        }
        return 0;
    }

    /// <summary>
    /// A crisp painted stripe can cross a corner shared by several interpreted
    /// rooms. Infer one set of elevations across those partitions. Rank real
    /// horizontal floor area, excluding ramps, tiny steps and the gaps inside
    /// concave polygons. The same triangles exist on cached and live paths.
    /// </summary>
    public static Vector3? PaintLevels(IReadOnlyList<DecorSkinBatch> batches)
    {
        var area = new Dictionary<float, double>();
        foreach (var batch in batches)
        {
            if (batch.Runs.Length == 0 || batch.Runs[0].SurfaceRole != SurfaceRole.Floor) continue;
            var vertices = batch.Skin.VerticesQuake;
            var indices = batch.Skin.Indices;
            for (int i = 0; i + 2 < indices.Count; i += 3)
            {
                Vector3 a = vertices[indices[i]], b = vertices[indices[i+1]], c = vertices[indices[i+2]];
                if (MathF.Abs(a.Z-b.Z) > .1f || MathF.Abs(a.Z-c.Z) > .1f) continue;
                float z = MathF.Round((a.Z+b.Z+c.Z)/3 - DecorSurfaceSkinBuilder.DefaultNormalOffset);
                float footprint = MathF.Abs(Vector3.Cross(b-a, c-a).Z)*.5f;
                if (float.IsFinite(z) && float.IsFinite(footprint))
                    area[z] = area.GetValueOrDefault(z) + footprint;
            }
        }
        Vector3? courses = null;
        int n = 0;
        foreach (var (z, extent) in area.OrderByDescending(a => a.Value).ThenBy(a => a.Key))
        {
            if (extent < 192*128) break;
            if (courses is not { } prior) courses = new Vector3(z);
            else
            {
                if (MathF.Abs(z-prior.X) < 124 || MathF.Abs(z-prior.Y) < 124) continue;
                prior[n] = z;
                courses = prior;
            }
            if (++n == 3) break;
        }
        return courses;
    }

    public static Vector3 Levels(float ground, IReadOnlyList<InterpretedSurfaceRun> surfaces)
    {
        var area = new Dictionary<float, float>();
        foreach (var run in surfaces)
        {
            if (run.Class != SurfaceClass.Floor || run.Area < 64*64 ||
                run.BoundsMax.Z - run.BoundsMin.Z > 1 || run.Center.Z < ground + 84) continue;
            float z = MathF.Round(run.Center.Z);
            area[z] = area.GetValueOrDefault(z) + run.Area;
        }
        float first = ground, second = ground;
        foreach (var floor in area.OrderByDescending(e => e.Value).ThenBy(e => e.Key))
        {
            if (floor.Value < 128*96 || MathF.Abs(floor.Key - first) < 96) continue;
            if (first == ground) first = floor.Key;
            else { second = floor.Key; break; }
        }
        return new(ground, first, second);
    }
}
