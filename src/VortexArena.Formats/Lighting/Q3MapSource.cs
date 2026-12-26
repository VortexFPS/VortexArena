using System.Globalization;
using System.Numerics;
using System.Text;
using VortexArena.Formats.Vmap;

namespace VortexArena.Formats.Lighting;

/// <summary>Export an edited document for q3map2. The original .map bypasses
/// this conversion entirely. Unsupported geometry must not disappear.</summary>
public static class Q3MapSource
{
    /// <summary>
    /// A map for the compiler. A .map file has no triangles of its own, so the models go in files beside it.
    /// </summary>
    /// <param name="Map">The .map text.</param>
    /// <param name="Models">Model files, with their paths below the game data folder (<c>maps/NAME/...</c>).</param>
    /// <param name="Warnings">What the .map format could not hold as it was.</param>
    public sealed record Result(
        byte[] Map, IReadOnlyList<(string Path, byte[] Data)> Models, IReadOnlyList<string> Warnings);

    /// <summary>q3map2 keeps shader and model names in buffers of 64 bytes (<c>MAX_QPATH</c>), end mark included.</summary>
    private const int LongestName = 63;

    /// <summary>The .map text of a document without models. See <see cref="Export(VmapDocument, string)"/>.</summary>
    public static byte[] Export(VmapDocument doc) => doc.Meshes.Count == 0 ? Export(doc, "map").Map
        : throw new InvalidDataException("This map holds models. Export them beside it.");

    /// <param name="doc">The map to write.</param>
    /// <param name="name">The map's file name without extension. The compiler looks for its models by this name.</param>
    public static Result Export(VmapDocument doc, string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var world = doc.Worldspawn() ?? throw new InvalidDataException("Missing worldspawn.");
        if (doc.Blocks.TotalBlockCount != 0 || doc.BlendMaps.Count != 0 ||
            doc.Brushes.Any(b => b.Faces.Any(f => f.IsLayered)))
            throw new InvalidDataException("Convert blocks to brushes and flatten blended surfaces before compiling.");
        var brushes = doc.Brushes.ToDictionary(b => b.Id);
        var patches = doc.Patches.ToDictionary(p => p.Id);
        var ownedBrushes = doc.Entities.Where(e => e != world).SelectMany(e => e.BrushIds).ToHashSet();
        var ownedPatches = doc.Entities.Where(e => e != world).SelectMany(e => e.PatchIds).ToHashSet();
        // q3map2 requires one brush format for the map. Unmodified classic
        // texdefs allow the compiler to resolve shader dimensions itself.
        bool classic = doc.Brushes.All(b => b.Faces.All(f =>
            f.CompilerSource?.ForFace(f) is { Classic: true }));
        var text = new StringBuilder();
        foreach (var e in doc.Entities.OrderByDescending(e => e == world))
        {
            text.AppendLine("{");
            text.AppendLine($"\"classname\" \"{Field(e.ClassName)}\"");
            foreach (var (k, v) in e.Fields)
            {
                if (k.Equals("classname", StringComparison.OrdinalIgnoreCase) ||
                    k.Equals("model", StringComparison.OrdinalIgnoreCase) && v.StartsWith('*') && e.IsBrushEntity ||
                    k.StartsWith("_vx_", StringComparison.OrdinalIgnoreCase)) continue;
                text.AppendLine($"\"{Field(k)}\" \"{Field(v)}\"");
            }
            foreach (var b in e == world ? doc.Brushes.Where(b => !ownedBrushes.Contains(b.Id))
                                         : e.BrushIds.Select(id => brushes[id]))
            {
                text.AppendLine(classic ? "{" : "{\nbrushDef\n{");
                foreach (var f in b.Faces) Face(text, f, b.IsDetail, classic);
                text.AppendLine(classic ? "}" : "}\n}");
            }
            foreach (var p in e == world ? doc.Patches.Where(p => !ownedPatches.Contains(p.Id))
                                         : e.PatchIds.Select(id => patches[id]))
            {
                if (!p.IsValid) throw new InvalidDataException($"Invalid patch {p.Id}.");
                text.AppendLine("{\npatchDef2\n{");
                text.AppendLine(Texture(p.Material));
                text.AppendLine($"( {p.Width} {p.Height} 0 0 0 )\n(");
                for (int x = 0; x < p.Width; x++)
                {
                    text.Append("( ");
                    for (int y = 0; y < p.Height; y++)
                    {
                        int i = y * p.Width + x;
                        var uv = p.ControlUvs[i];
                        text.Append($"( {Vec(p.Controls[i])} {F(uv.X)} {F(uv.Y)} ) ");
                    }
                    text.AppendLine(")");
                }
                text.AppendLine(")\n}\n}");
            }
            text.AppendLine("}");
        }
        var models = new List<(string, byte[])>();
        var warnings = new List<string>();
        Models(doc, name, text, models, warnings);
        return new(Encoding.UTF8.GetBytes(text.ToString()), models, warnings);
    }

    private static void Models(
        VmapDocument doc, string name, StringBuilder text, List<(string, byte[])> models, List<string> warnings)
    {
        foreach (var group in doc.Meshes.GroupBy(m => m.SubmodelIndex).OrderBy(g => g.Key))
        {
            string path = $"maps/{name}/{(group.Key == 0 ? "world" : $"part{group.Key.ToString(CultureInfo.InvariantCulture)}")}.ase";
            if (path.Any(char.IsWhiteSpace) || Encoding.UTF8.GetByteCount(path) > LongestName)
                throw new InvalidDataException(
                    $"The compiler cannot open '{path}'. Give the map a shorter name without spaces.");
            // The compiler joins a model to a door by the door's own name. Without one the model can only stand still.
            string? target = null;
            if (group.Key != 0)
            {
                var ids = doc.Brushes.Where(b => b.SubmodelIndex == group.Key).Select(b => b.Id).ToHashSet();
                var owner = doc.Entities.Find(e => e.IsBrushEntity && e.ClassName != "worldspawn" &&
                    (e.BrushIds.Exists(ids.Contains) || e.Fields.GetValueOrDefault("model") == $"*{group.Key}"));
                target = owner?.Fields.GetValueOrDefault("targetname");
                if (string.IsNullOrEmpty(target) ||
                    doc.Entities.Count(e => e.IsBrushEntity && e.Fields.GetValueOrDefault("targetname") == target) > 1)
                {
                    target = null;
                    warnings.Add($"The model on {owner?.ClassName ?? "an entity"} (inline model {group.Key}) will stand " +
                        "still when the entity moves: a .map file can only attach it to an entity whose targetname no other has.");
                }
            }
            models.Add((path, Ase(group)));
            text.AppendLine("{\n\"classname\" \"misc_model\"\n\"origin\" \"0 0 0\"");
            text.AppendLine($"\"model\" \"{Field(path)}\"");
            if (target != null) text.AppendLine($"\"target\" \"{Field(target)}\"");
            // 4 lights the model with a lightmap like the walls. 2 would add clip brushes, which the map already has.
            text.AppendLine("\"spawnflags\" \"4\"\n}");
        }
    }

    /// <summary>
    /// The meshes as an ASCII Scene Export file, the text format that both q3map2 and the map editors read. Its
    /// triangles run counter-clockwise and its texture rows count from the bottom, the opposite of a compiled map.
    /// </summary>
    private static byte[] Ase(IEnumerable<VmapMesh> meshes)
    {
        var all = meshes.ToList();
        var materials = all.Select(m => m.Material).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var text = new StringBuilder("*3DSMAX_ASCIIEXPORT\t200\n*MATERIAL_LIST {\n");
        text.Append($"\t*MATERIAL_COUNT {materials.Count}\n");
        for (int i = 0; i < materials.Count; i++)
        {
            string shader = Field(materials[i]);
            if (shader.Length == 0 || Encoding.UTF8.GetByteCount(shader) > LongestName)
                throw new InvalidDataException($"Unsupported shader name '{shader}' on a model.");
            text.Append($"\t*MATERIAL {i} {{\n\t\t*MATERIAL_NAME \"{shader}\"\n");
            text.Append($"\t\t*MAP_DIFFUSE {{\n\t\t\t*BITMAP \"{shader}\"\n\t\t}}\n\t}}\n");
        }
        text.Append("}\n");
        foreach (var mesh in all)
        {
            if (!mesh.IsValid) throw new InvalidDataException($"Invalid model {mesh.Id}.");
            int points = mesh.Positions.Count, faces = mesh.Indices.Count / 3;
            text.Append($"*GEOMOBJECT {{\n\t*NODE_NAME \"mesh{mesh.Id}\"\n\t*MESH {{\n");
            text.Append($"\t\t*MESH_NUMVERTEX {points}\n\t\t*MESH_NUMFACES {faces}\n\t\t*MESH_VERTEX_LIST {{\n");
            for (int i = 0; i < points; i++)
                text.Append($"\t\t\t*MESH_VERTEX {i} {Vec(mesh.Positions[i])}\n");
            text.Append("\t\t}\n\t\t*MESH_FACE_LIST {\n");
            for (int i = 0; i < faces; i++)
                text.Append($"\t\t\t*MESH_FACE {i}: A: {mesh.Indices[i * 3 + 2]} B: {mesh.Indices[i * 3 + 1]} " +
                    $"C: {mesh.Indices[i * 3]} AB: 1 BC: 1 CA: 1 *MESH_SMOOTHING 1 *MESH_MTLID 0\n");
            text.Append($"\t\t}}\n\t\t*MESH_NUMTVERTEX {points}\n\t\t*MESH_TVERTLIST {{\n");
            for (int i = 0; i < points; i++)
                text.Append($"\t\t\t*MESH_TVERT {i} {F(mesh.Uvs[i].X)} {F(1f - mesh.Uvs[i].Y)} 0\n");
            text.Append($"\t\t}}\n\t\t*MESH_NUMTVFACES {faces}\n\t\t*MESH_TFACELIST {{\n");
            for (int i = 0; i < faces; i++)
                text.Append($"\t\t\t*MESH_TFACE {i} {mesh.Indices[i * 3 + 2]} {mesh.Indices[i * 3 + 1]} {mesh.Indices[i * 3]}\n");
            text.Append("\t\t}\n\t\t*MESH_NORMALS {\n");
            for (int i = 0; i < points; i++)
                text.Append($"\t\t\t*MESH_VERTEXNORMAL {i} {Vec(mesh.Normals[i])}\n");
            int material = materials.FindIndex(m => m.Equals(mesh.Material, StringComparison.OrdinalIgnoreCase));
            text.Append($"\t\t}}\n\t}}\n\t*MATERIAL_REF {material}\n}}\n");
        }
        return Encoding.UTF8.GetBytes(text.ToString());
    }

    private static string Field(string s) => s.IndexOfAny(['"', '\r', '\n', '\0']) < 0 ? s
        : throw new InvalidDataException("Unsupported quote or line break in a map field.");

    private static string Texture(string s)
    {
        if (s.StartsWith("textures/", StringComparison.OrdinalIgnoreCase)) s = s[9..];
        if (s.Length == 0 || s.Any(char.IsWhiteSpace) || s.IndexOfAny(['{', '}', '(', ')']) >= 0)
            throw new InvalidDataException($"Unsupported shader name '{s}'.");
        return Field(s);
    }

    private static string F(float value) => float.IsFinite(value)
        ? value.ToString("R", CultureInfo.InvariantCulture) : throw new InvalidDataException("Nonfinite brush data.");
    private static string Vec(Vector3 p) => $"{F(p.X)} {F(p.Y)} {F(p.Z)}";

    private static void Face(StringBuilder text, VmapFace face, bool detail, bool classic)
    {
        string texture = Texture(face.Material);
        int contents = detail ? 0x08000000 : 0;
        if (face.CompilerSource?.ForFace(face) is { } src && src.Classic == classic)
        {
            text.Append($"( {Vec(src.A)} ) ( {Vec(src.B)} ) ( {Vec(src.C)} ) ");
            if (classic)
                text.AppendLine($"{texture} {Vec(src.U)} {F(src.V.X)} {F(src.V.Y)} {contents} 0 0");
            else
                text.AppendLine($"( ( {Vec(src.U)} ) ( {Vec(src.V)} ) ) {texture} {contents} 0 0");
            return;
        }
        var n = Vector3.Normalize(face.Plane.Normal);
        var center = n * face.Plane.Dist;
        // q3map2 ComputeAxisBase. Cross(s,t) points into the solid. Remove the
        // projection's normal component and carry its constant offset into the matrix.
        var (s, t) = MapSourceReader.BrushPrimitiveAxes(n);
        string Row(Vector3 axis, float offset) =>
            $"( {F(Vector3.Dot(s, axis))} {F(Vector3.Dot(t, axis))} {F(offset + Vector3.Dot(center, axis))} )";
        var uv = face.Projection;
        text.Append($"( {Vec(center + s * 128)} ) ( {Vec(center)} ) ( {Vec(center - t * 128)} ) ");
        text.Append($"( {Row(uv.AxisU, uv.OffsetU)} {Row(uv.AxisV, uv.OffsetV)} ) ");
        text.AppendLine($"{texture} {contents} 0 0");
    }
}
