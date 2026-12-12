using System.Numerics;
using VortexArena.Formats.Bsp;

namespace VortexArena.Formats.Lighting;

/// <summary>Reproject actual q3map2 pages onto editable brush charts. The BSP may split
/// or merge faces, so match by world-space triangle, never by brush or face ordinal.</summary>
public sealed class CompiledLight
{
    private readonly record struct Chart(int Page, Vector2 A, Vector2 B, Vector2 C);
    private readonly List<Chart> _charts = new();
    private readonly LightTrace _tree;
    private readonly byte[][] _lightmaps, _deluxemaps;
    private readonly int _width, _height;

    /// <param name="externalDeluxeRgb">Optional packed RGB8 square pages in lm_NNNN order.
    /// The Xonotic external -deluxe layout pairs each lightmap with its direction map.</param>
    public CompiledLight(BspData bsp, byte[]? externalDeluxeRgb = null)
    {
        (_lightmaps, _deluxemaps) = (bsp.Lightmaps, bsp.Deluxemaps);
        (_width, _height) = (bsp.LightmapWidth, bsp.LightmapHeight);
        if (externalDeluxeRgb != null)
        {
            int last = bsp.Faces.Select(f => f.LightmapIndex).DefaultIfEmpty(-1).Max();
            if (_lightmaps.Length != 0 || last is < 0 or > 4094 ||
                bsp.Faces.Any(f => f.LightmapIndex >= 0 && (f.LightmapIndex & 1) != 0))
                throw new InvalidDataException("Expected a BSP with external paired -deluxe pages.");
            int count = last / 2 + 1;
            int side = (int)Math.Sqrt(externalDeluxeRgb.Length / (6 * count));
            if (side is < 2 or > 4096 || !int.IsPow2(side) || 6L * count * side * side != externalDeluxeRgb.Length)
                throw new InvalidDataException($"Expected {count} square RGB8 lightmap and direction pairs.");
            _width = _height = side;
            _lightmaps = new byte[count][];
            _deluxemaps = new byte[count][];
            int stride = 3 * side * side;
            for (int i = 0; i < count; i++)
            {
                _lightmaps[i] = externalDeluxeRgb.AsSpan(2 * i * stride, stride).ToArray();
                _deluxemaps[i] = externalDeluxeRgb.AsSpan((2 * i + 1) * stride, stride).ToArray();
            }
        }
        var tris = new List<LightTrace.Triangle>();
        foreach (var face in bsp.Faces)
        {
            int page = externalDeluxeRgb == null ? bsp.RealLightmapIndex(face.LightmapIndex) : face.LightmapIndex >> 1;
            if ((uint)page >= _lightmaps.Length || face.Type is not (BspFaceType.Flat or BspFaceType.Mesh)) continue;
            BspVertex Vertex(int i) => bsp.Vertices[face.FirstVertex + bsp.Triangles[face.FirstIndex + i]];
            for (int i = 0; i + 2 < face.IndexCount; i += 3)
            {
                var a = Vertex(i);
                var b = Vertex(i + 1);
                var c = Vertex(i + 2);
                tris.Add(new(a.Position, b.Position, c.Position, _charts.Count));
                _charts.Add(new(page, a.LightmapCoord, b.LightmapCoord, c.LightmapCoord));
            }
        }
        if (tris.Count == 0) throw new InvalidDataException("No lightmapped BSP triangles. For external -deluxe pages supply --deluxe-rgb.");
        _tree = new(tris);
    }

    public bool Sample(Vector3 p, Vector3 normal, out Vector3 linear, out Vector3 direction)
    {
        linear = default;
        direction = normal;
        if (!_tree.Trace(p + normal * .125f, -normal, .25f, out var hit) ||
            Vector3.Dot(hit.Normal, normal) < .995f) return false;
        var t = _charts[hit.Payload];
        var uv = t.A * (1 - hit.U - hit.V) + t.B * hit.U + t.C * hit.V;
        var rgb = Read(_lightmaps[t.Page], uv);
        linear = new(MapEmitter.Linear(rgb.X), MapEmitter.Linear(rgb.Y), MapEmitter.Linear(rgb.Z));
        if (t.Page < _deluxemaps.Length)
            direction = Read(_deluxemaps[t.Page], uv) * 2 - Vector3.One;
        return true;
    }

    private Vector3 Read(byte[] page, Vector2 uv)
    {
        int w = _width, h = _height;
        float x = Math.Clamp(uv.X * w - .5f, 0, w - 1), y = Math.Clamp(uv.Y * h - .5f, 0, h - 1);
        Vector3 Pixel(int u, int v)
        {
            int offset = 3 * (Math.Min(v, h - 1) * w + Math.Min(u, w - 1));
            return new Vector3(page[offset], page[offset + 1], page[offset + 2]) / 255;
        }
        int i = (int)x, j = (int)y;
        return Vector3.Lerp(Vector3.Lerp(Pixel(i, j), Pixel(i + 1, j), x - i),
            Vector3.Lerp(Pixel(i, j + 1), Pixel(i + 1, j + 1), x - i), y - j);
    }
}
