using System.Globalization;
using System.Numerics;
using System.Text;
using VortexArena.Formats.Vmap;

namespace VortexArena.Formats.Lighting;

/// <summary>Export an edited document for q3map2. The original .map bypasses
/// this conversion entirely. Unsupported geometry must not disappear.</summary>
public static class Q3MapSource
{
    public static byte[] Export(VmapDocument doc)
    {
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
            f.CompilerSource is { Classic: true } src && src.Matches(f)));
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
        if (face.CompilerSource is { } src && src.Classic == classic && src.Matches(face))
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
