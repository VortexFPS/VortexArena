using System.Globalization;
using System.Numerics;
using System.Text;
using VortexArena.Formats.Md3;

namespace VortexArena.Formats.Wavefront;

/// <summary>Read map props using DarkPlaces Mod_OBJ_Load with Xonotic's mod_obj_orientation 0.
/// Reuse the single-frame mesh path. Material names are VFS shader keys, never external MTL files.</summary>
public static class ObjReader
{
    private sealed class Surface
    {
        public readonly List<Md3Vertex> Vertices = new();
        public readonly List<Vector2> Uvs = new();
        public readonly List<int> Triangles = new();

        public Md3Surface Build(string material) => new()
        {
            Name = material, Shaders = [material], VertexCount = Vertices.Count,
            TexCoords = Uvs.ToArray(), FrameVertices = [Vertices.ToArray()], Triangles = Triangles.ToArray(),
        };
    }

    public static Md3Data Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > 32 * 1024 * 1024)
            throw new AssetParseException("OBJ exceeds map model size limit");
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var uvs = new List<Vector2>();
        var surfaces = new Dictionary<string, Surface>(StringComparer.Ordinal);
        string material = "default";
        var mins = new Vector3(float.PositiveInfinity);
        var maxs = new Vector3(float.NegativeInfinity);
        int corners = 0;
        foreach (var raw in Encoding.UTF8.GetString(bytes).AsSpan().EnumerateLines())
        {
            int comment = raw.IndexOf('#');
            var line = (comment >= 0 ? raw[..comment] : raw).Trim();
            if (line.IsEmpty) continue;
            if (line.Length > 65536) throw new AssetParseException("Excessive OBJ line length");
            string[] fields = line.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            switch (fields[0])
            {
                case "usemtl" when fields.Length >= 2:
                    material = fields[1];
                    break;
                case "v" or "vn" when fields.Length >= 4:
                    (fields[0] == "v" ? positions : normals).Add(new Vector3(
                        Number(fields[1]), Number(fields[2]), Number(fields[3])));
                    break;
                case "vt" when fields.Length >= 3:
                    uvs.Add(new Vector2(Number(fields[1]), 1f - Number(fields[2])));
                    break;
                case "f":
                    corners += fields.Length - 1;
                    if (fields.Length < 4 || corners > 1 << 20)
                        throw new AssetParseException("Invalid OBJ face count or size");
                    if (!surfaces.TryGetValue(material, out var surface))
                    {
                        if (surfaces.Count >= 1024) throw new AssetParseException("Too many OBJ materials");
                        surfaces.Add(material, surface = new Surface());
                    }
                    int first = surface.Vertices.Count;
                    for (int i = 1; i < fields.Length; i++)
                    {
                        string[] indices = fields[i].Split('/');
                        var p = positions[Index(indices[0], positions.Count)];
                        var uv = indices.Length > 1 && indices[1].Length > 0
                            ? uvs[Index(indices[1], uvs.Count)] : Vector2.Zero;
                        var n = indices.Length > 2 && indices[2].Length > 0
                            ? normals[Index(indices[2], normals.Count)] : Vector3.Zero;
                        mins = Vector3.Min(mins, p);
                        maxs = Vector3.Max(maxs, p);
                        int current = surface.Vertices.Count;
                        surface.Vertices.Add(new Md3Vertex(p, n));
                        surface.Uvs.Add(uv);
                        if (i < 3) continue;
                        // DP reverses each triangle while keeping the coordinates in Quake space.
                        surface.Triangles.Add(first);
                        surface.Triangles.Add(current);
                        surface.Triangles.Add(current - 1);
                    }
                    var v = surface.Vertices;
                    var face = Vector3.Cross(v[first + 1].Position - v[first].Position, v[first + 2].Position - v[first].Position);
                    if (face.LengthSquared() > 0)
                    {
                        face = Vector3.Normalize(face);
                        for (int j = first; j < v.Count; j++)
                            if (v[j].Normal == Vector3.Zero) v[j] = new Md3Vertex(v[j].Position, face);
                    }
                    break;
            }
        }
        if (surfaces.Count == 0) throw new AssetParseException("OBJ has no faces");
        return new Md3Data
        {
            FrameCount = 1,
            Frames = [new Md3Frame(mins, maxs, Vector3.Zero, Vector3.Max(Vector3.Abs(mins), Vector3.Abs(maxs)).Length(), "")],
            Surfaces = surfaces.Select(pair => pair.Value.Build(pair.Key)).ToArray(),
        };
    }

    private static float Number(string value) =>
        float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float n) && float.IsFinite(n)
            ? n : throw new AssetParseException("Invalid OBJ coordinate");

    private static int Index(string value, int count)
    {
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
        {
            int index = n < 0 ? count + n : n - 1;
            if ((uint)index < count) return index;
        }
        throw new AssetParseException("Invalid OBJ index");
    }
}
