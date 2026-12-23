using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    // Trim convex corners in physical units before going back to profile coordinates.
    // Preserve the back against the wall, narrow rebates and re-entrant corners.
    private static Vector2[] RoundOutline(Vector2[] path, Vector2 scale, float radius, bool molding = false)
    {
        var result = new List<Vector2>(path.Length * 2);
        for (int i = 0; i < path.Length; i++)
        {
            var p = path[i];
            Vector2 a = (path[(i + path.Length - 1) % path.Length] - p) * scale;
            Vector2 b = (path[(i + 1) % path.Length] - p) * scale;
            float r = Math.Min(radius, .31f * Math.Min(a.Length(), b.Length()));
            if (r < .16f || (molding && p.X < .74f) || a.X * b.Y - a.Y * b.X >= -.001f
                || Vector2.Dot(a, b) < -.93f * a.Length() * b.Length())
            {
                result.Add(p);
                continue;
            }
            Vector2 u = Vector2.Normalize(a) * r / scale;
            Vector2 v = Vector2.Normalize(b) * r / scale;
            result.Add(p + u);
            result.Add(p + (u + v) * .25f);
            result.Add(p + v);
        }
        return result.ToArray();
    }

    // Keep the rear contact plane and all mating dimensions. Only the four exposed
    // arrises of a jamb, capital or pier recede, with two facets catching the light.
    private static void AddDressedBox(DecorMeshData mesh, Vector3 origin, Vector3 right, Vector3 forward, Vector3 up,
        float x0, float x1, float y0, float y1, float z0, float z1, float uvScale, Vector4 color)
    {
        if (x1 < x0) (x0, x1) = (x1, x0);
        if (y1 < y0) (y0, y1) = (y1, y0);
        if (z1 < z0) (z0, z1) = (z1, z0);
        float r = Math.Min(1.65f, Math.Min((y1 - y0) * .42f, Math.Min(x1 - x0, z1 - z0) * .18f));
        if (r < .24f)
        {
            AddBox(mesh, origin, right, forward, up, x0, x1, y0, y1, z0, z1, uvScale, color);
            return;
        }
        Vector3 Point(int i, float inset, float depth) => origin + forward * depth
            + right * (i is 1 or 2 ? x1 - inset : x0 + inset) + up * (i >= 2 ? z1 - inset : z0 + inset);
        Vector2 Uv(Vector3 p) => new(Vector3.Dot(p, right) * uvScale, Vector3.Dot(p, up) * uvScale);
        void Face(float inset, float depth, Vector3 n)
        {
            var a = Point(0, inset, depth);
            var b = Point(1, inset, depth);
            var c = Point(2, inset, depth);
            var d = Point(3, inset, depth);
            AddFlatQuad(mesh, a, b, c, d, n, Uv(a), Uv(b), Uv(c), Uv(d), color);
        }
        Face(0, y0, -forward);
        Face(r, y1, forward);
        void Ring(float s, float t, float start, float end)
        {
            for (int i = 0; i < 4; i++)
            {
                int j = (i + 1) % 4;
                Vector3 n = i switch { 0 => -up, 1 => right, 2 => up, _ => -right };
                var a = Point(i, s, start);
                var b = Point(j, s, start);
                var c = Point(j, t, end);
                var d = Point(i, t, end);
                float l = (i % 2 == 0 ? x1 - x0 : z1 - z0) * uvScale;
                float v = (end - start) * uvScale;
                AddFlatQuad(mesh, a, b, c, d, n, new(s * uvScale, 0), new(l - s * uvScale, 0), new(l - t * uvScale, v), new(t * uvScale, v), color);
            }
        }
        Ring(0, 0, y0, y1 - r);
        Ring(0, .27f * r, y1 - r, y1 - .27f * r);
        Ring(.27f * r, r, y1 - .27f * r, y1);
    }

    // Convex corners wrap a rounded nose around the source edge. In an inside corner
    // a tangent cove joins the raised strips instead. Both return to the two backing
    // planes within the 6-unit margin left by the panels.
    internal static DecorMeshData GenerateReturn(Vector3 origin, Vector3 upright, Vector3 n1, Vector3 n2,
        Vector3 t1, Vector3 t2, bool inside, string profile, float uv, string mat, DecorColorGrade grade)
    {
        var mesh = new DecorMeshData { MaterialName = mat, ColorGrade = grade };
        var q = new List<Vector3>();
        const float rise = 1.55f;
        void Wing(Vector3 tangent, Vector3 normal, bool reverse)
        {
            Vector3[] points =
            [
                tangent*5.55f+normal*.06f, tangent*5.12f+normal*.85f,
                tangent*4.82f+normal*1.08f, tangent*4.16f+normal*1.08f,
                tangent*3.85f+normal*rise
            ];
            if (reverse) Array.Reverse(points);
            q.AddRange(points);
        }
        Wing(t1, n1, false);
        int segments = profile is "conduit" or "heat_sink" ? 3 : 6;
        if (inside)
        {
            var a = q[^1];
            var b = t2 * 3.85f + n2 * rise;
            var miter = (n1 + n2) * (rise / (1 + Vector3.Dot(n1, n2)));
            for (int i = 1; i < segments; i++)
            {
                float t = i / (float)segments;
                q.Add(Vector3.Lerp(Vector3.Lerp(a, miter, t), Vector3.Lerp(miter, b, t), t));
            }
        }
        else
        {
            for (int i = 0; i <= segments; i++)
                q.Add(Vector3.Normalize(Vector3.Lerp(n1, n2, i / (float)segments)) * rise);
        }
        Wing(t2, n2, true);
        float u = 0;
        var sky = Vector3.UnitZ;
        float v = upright.Length() * uv;
        var normal = Vector3.Normalize(n1 + n2);
        for (int i = 1; i < q.Count; i++)
        {
            Vector3 a = origin + q[i - 1], b = origin + q[i];
            float next = u + Vector3.Distance(a, b) * uv;
            int band = Math.Min(i, q.Count - i);
            float tone = band switch { 1 => .20f, 2 => .93f, 3 => .44f, 4 => .73f, _ => .65f };
            var tint = new Vector4(tone, tone, tone, 1);
            var hint = band > 4 ? normal : i <= 4 ? n1 : n2;
            AddFlatQuad(mesh, a, b, b + upright, a + upright, hint,
                new(u, 0), new(next, 0), new(next, v), new(u, v), tint);
            u = next;
        }
        // A fan from the old wall edge can fold across a deep cove. Ear-clip the
        // complete section (including the two rear contacts) for both end caps.
        q.Add(Vector3.Zero);
        var section = NormalizeSimplePolygonCcw(q.Select(p => new Vector2(p.X, p.Y)).ToArray());
        foreach (var (ia, ib, ic) in TriangulateSimplePolygon2D(section))
        {
            var a = section[ia];
            var b = section[ib];
            var c = section[ic];
            void Cap(Vector3 pos, Vector3 direction) =>
                AddTriangle(mesh, pos + new Vector3(a, 0), pos + new Vector3(b, 0), pos + new Vector3(c, 0),
                    direction, direction, direction, a * uv, b * uv, c * uv, White, White, White);
            Cap(origin, -sky);
            Cap(origin + upright, sky);
        }
        mesh.RecalculateBounds();
        return mesh;
    }
}
