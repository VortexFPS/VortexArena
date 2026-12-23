using System.Numerics;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>
/// Lossless source indices, independent of room inference. A compiled mesh or invisible clip volume
/// need not have a drawable Vmap brush. Never infer "missing" from lack of a decoration target.
/// </summary>
public sealed class DecorMapInventory
{
    public sealed record Face(int Index, int Model, BspFaceType Geometry, string Material,
        string Role, Vector3 Min, Vector3 Max, int Component);
    public sealed record Volume(int Index, int Model, string Material, string Role, int FirstSide, int SideCount);
    public sealed record Side(int Index, int Brush, int Plane, string Material, int SurfaceFlags);
    public sealed record Entity(int Index, string Class, string Role, string Model, Vector3? Origin);
    public required Face[] Faces { get; init; }
    public required Volume[] Brushes { get; init; }
    public required Side[] Sides { get; init; }
    public required Entity[] Entities { get; init; }

    // Weld split render vertices at 1/16 unit. Only join like-labelled faces sharing a whole edge
    // within one model. Two structures touching at a point are distinct components.
    private readonly record struct Point(int X, int Y, int Z)
    {
        public Point(Vector3 p) : this((int)MathF.Round(p.X * 16), (int)MathF.Round(p.Y * 16), (int)MathF.Round(p.Z * 16)) { }
    }

    public static DecorMapInventory Read(BspData bsp)
    {
        var faceOwners = Enumerable.Repeat(-1, bsp.Faces.Length).ToArray();
        var brushOwners = Enumerable.Repeat(-1, bsp.Brushes.Length).ToArray();
        for (int i = 0; i < bsp.Models.Length; i++)
        {
            BspModel m = bsp.Models[i];
            Array.Fill(faceOwners, i, m.FirstFace, m.FaceCount);
            Array.Fill(brushOwners, i, m.FirstBrush, m.BrushCount);
        }

        var entities = new Entity[bsp.Entities.Count];
        for (int i = 0; i < entities.Length; i++)
        {
            var e = bsp.Entities[i];
            string name = e.GetValueOrDefault("classname", "");
            string model = e.GetValueOrDefault("model", "");
            string role = MapInterpreter.ClassifyEntityKind(name, out _).ToString();
            if (role == "Other")
                role = name.ToLowerInvariant() switch
                {
                    "func_door" or "func_door_rotating" or "func_plat" or "func_train" or "func_button"
                        or "func_bobbing" or "func_rotating" or "func_pendulum" => "Mover",
                    "worldspawn" => "World",
                    _ when name.StartsWith("trigger_", StringComparison.OrdinalIgnoreCase) => "Trigger",
                    _ when model.Length > 0 => "Model",
                    _ => name,
                };
            Vector3? origin = VmapEntity.TryParseVector(e.GetValueOrDefault("origin"), out Vector3 p) ? p : null;
            if (origin is null && model.StartsWith('*') && int.TryParse(model.AsSpan(1), out int id)
                && id > 0 && id < bsp.Models.Length)
                origin = (bsp.Models[id].Mins + bsp.Models[id].Maxs) * 0.5f;
            entities[i] = new(i, name, role, model, origin);
        }

        var sides = new Side[bsp.BrushSides.Length];
        for (int i = 0; i < sides.Length; i++)
        {
            var side = bsp.BrushSides[i];
            sides[i] = new(i, -1, side.PlaneIndex, bsp.Textures[side.TextureIndex].ShaderName, side.SurfaceFlags);
        }
        var volumes = new Volume[bsp.Brushes.Length];
        for (int i = 0; i < volumes.Length; i++)
        {
            BspBrush b = bsp.Brushes[i];
            BspTexture tex = bsp.Textures[b.TextureIndex];
            for (int j = b.FirstSide; j < b.FirstSide + b.SideCount; j++)
                sides[j] = sides[j] with { Brush = i };
            volumes[i] = new(i, brushOwners[i], tex.ShaderName, SpecialRole(tex)
                ?? ((tex.ContentFlags & 0x08000000) != 0 ? "Detail" : (tex.ContentFlags & 1) != 0 ? "Solid" : "NonSolid"),
                b.FirstSide, b.SideCount);
        }

        var faces = new Face[bsp.Faces.Length];
        var parents = Enumerable.Range(0, faces.Length).ToArray();
        var edges = new Dictionary<(int Model, string Role, Point A, Point B), int>();
        int Root(int i)
        {
            while (i != parents[i]) i = parents[i] = parents[parents[i]];
            return i;
        }

        for (int i = 0; i < faces.Length; i++)
        {
            BspFace f = bsp.Faces[i];
            BspTexture tex = bsp.Textures[f.TextureIndex];
            ReadOnlySpan<BspVertex> vertices = bsp.Vertices.AsSpan(f.FirstVertex, f.VertexCount);
            Vector3 min = vertices.IsEmpty ? Vector3.Zero : vertices[0].Position;
            Vector3 max = min, normal = Vector3.Zero;
            foreach (BspVertex v in vertices)
            {
                min = Vector3.Min(min, v.Position);
                max = Vector3.Max(max, v.Position);
                normal += v.Normal;
            }
            string role = SpecialRole(tex) ?? (f.Type switch
            {
                BspFaceType.Patch => "Curve",
                BspFaceType.Mesh => "Mesh",
                BspFaceType.Flare => "Flare",
                BspFaceType.Flat when normal.LengthSquared() > 1e-6f =>
                    MapInterpreter.ClassifyNormal(Vector3.Normalize(normal)).ToString(),
                _ => "Unknown",
            });
            faces[i] = new(i, faceOwners[i], f.Type, tex.ShaderName, role, min, max, i);
            void Link(int a, int b)
            {
                if ((uint)a >= f.VertexCount || (uint)b >= f.VertexCount)
                    throw new InvalidDataException($"Face {i} has an out-of-range index.");
                Point p = new(bsp.Vertices[f.FirstVertex + a].Position);
                Point q = new(bsp.Vertices[f.FirstVertex + b].Position);
                if (p == q) return;
                if ((p.X, p.Y, p.Z).CompareTo((q.X, q.Y, q.Z)) > 0) (p, q) = (q, p);
                var key = (faceOwners[i], role, p, q);
                if (!edges.TryAdd(key, i))
                {
                    int x = Root(i), y = Root(edges[key]);
                    parents[Math.Max(x, y)] = Math.Min(x, y);
                }
            }
            if (f.Type == BspFaceType.Patch)
            {
                int w = f.PatchWidth, h = f.PatchHeight;
                if (w < 3 || h < 3 || w * (long)h != f.VertexCount)
                    throw new InvalidDataException($"Face {i} has an invalid patch grid.");
                for (int x = 1; x < w; x++)
                {
                    Link(x - 1, x);
                    Link((h - 1) * w + x - 1, (h - 1) * w + x);
                }
                for (int y = 1; y < h; y++)
                {
                    Link((y - 1) * w, y * w);
                    Link(y * w - 1, (y + 1) * w - 1);
                }
            }
            else
            {
                var indices = bsp.Triangles.AsSpan(f.FirstIndex, f.IndexCount);
                for (int t = 0; t < indices.Length; t += 3)
                {
                    Link(indices[t], indices[t + 1]);
                    Link(indices[t + 1], indices[t + 2]);
                    Link(indices[t + 2], indices[t]);
                }
            }
        }
        for (int i = 0; i < faces.Length; i++)
            faces[i] = faces[i] with { Component = Root(i) };
        return new() { Faces = faces, Brushes = volumes, Sides = sides, Entities = entities };
    }

    private static string? SpecialRole(BspTexture texture)
    {
        int contents = texture.ContentFlags;
        if ((contents & 0x40000000) != 0) return "Trigger";
        if ((contents & 0x30000) != 0) return "Clip";
        if ((contents & 8) != 0) return "Lava";
        if ((contents & 16) != 0) return "Slime";
        if ((contents & 32) != 0) return "Water";
        if ((texture.SurfaceFlags & VmapGeometryBuilder.SurfaceSky) != 0) return "Sky";
        if ((texture.SurfaceFlags & VmapGeometryBuilder.SurfaceNoDraw) != 0) return "NoDraw";
        if (MapInterpreter.IsGlassMaterial(texture.ShaderName)) return "Glass";
        return null;
    }
}

/// <summary>Common scene and CLI settings for reproducible cross-map reviews.</summary>
public static class DecorReviewSettings
{
    public static DecorThemePack[] Cycle(DecorThemeCatalog catalog) => catalog.Packs
        .Where(p => p.Id != "none").OrderBy(p => p.Id, StringComparer.Ordinal).ToArray();

    public static void Configure(VmapDocument doc, DecorThemePack theme)
    {
        var recipe = doc.Decor.Recipe;
        recipe.ThemeId = theme.Id;
        recipe.VariantId = theme.DefaultVariant!.Id;
        recipe.Seed = 47;
        recipe.Detail = 0.92f;
        recipe.Greenery = 0.86f;
        recipe.Wear = 0.72f;
        recipe.Clutter = 0.36f;
        recipe.KeepCustomTextures = recipe.KeepCustomLights = false;
    }
}
