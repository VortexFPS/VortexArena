using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    /// <summary>Relief surrounds fit inside the bay with an open centre for fixtures and paint.</summary>
    private static void BuildFacade(DecorMeshData mesh, string id, DecorModuleSpec spec,
        Vector3 right, Vector3 up, Vector3 normal)
    {
        var rng = new DecorRng(spec.Seed);
        float half = spec.Width * 0.5f, h = spec.Height, relief = spec.ReliefDepth;
        float unit = MathF.Min(half / 64, h / 128);
        float uv = spec.UvScale;
        Vector3 P(float x, float y, float d) => spec.Origin + right * x + up * y + normal * (relief * d);
        var recess = new Vector4(0.19f, 0.22f, 0.25f, 1);
        var edge = new Vector4(0.87f, 0.87f, 0.82f, 1);
        var patina = new Vector4(rng.Range(0.52f, 0.78f), 0.61f, rng.Range(0.46f, 0.73f), 1);
        void Bar(float x0, float x1, float y0, float y1, float back, float front, Vector4 color) =>
            AddDressedBox(mesh, spec.Origin, right, normal, up, x0, x1, relief * back, relief * front, y0, y1, uv, color);

        // Concentric chamfered rings. The changes in slope catch grazing highlights. No coplanar
        // stacked rectangles and no face behind the central opening.
        void Band(Vector2[] path, float inset, float width, float back, float front, Vector4 tint)
        {
            Vector3 Ring(int i, float amount, float depth)
            {
                Vector2 p = path[i];
                return P(p.X * (1 - amount / half), p.Y + amount * (1 - 2 * p.Y / h), depth);
            }
            float arc = 0;
            for (int i = 0; i < path.Length; i++)
            {
                int j = (i + 1) % path.Length;
                Vector3 a = Ring(i, inset, back), b = Ring(j, inset, back);
                Vector3 c = Ring(j, inset + width, front), d = Ring(i, inset + width, front);
                float next = arc + Vector3.Distance(a, b) * uv;
                AddFlatQuad(mesh, a, b, c, d, normal, new(arc, 0), new(next, 0),
                    new(next, width * uv), new(arc, width * uv), tint);
                arc = next;
            }
        }

        float cut = unit * rng.Range(8, 16);
        bool stone = id == "reliquary";
        Vector2[] outline = stone
            ? [new(-half, 0), new(half, 0), new(half, h * 0.68f), new(half * 0.86f, h * 0.81f),
               new(half * 0.55f, h * 0.9f), new(0, h), new(-half * 0.55f, h * 0.9f),
               new(-half * 0.86f, h * 0.81f), new(-half, h * 0.68f)]
            : [new(-half + cut, 0), new(half - cut, 0), new(half, cut), new(half, h - cut),
               new(half - cut, h), new(-half + cut, h), new(-half, h - cut), new(-half, cut)];
        outline = RoundOutline(outline, Vector2.One, unit * 3);
        Band(outline, 0, 2 * unit, 0, 0.48f, recess);
        Band(outline, 2 * unit, 4 * unit, 0.48f, 0.52f, patina);
        Band(outline, 6 * unit, unit, 0.52f, 0.19f, recess);
        Band(outline, 7 * unit, 2 * unit, 0.19f, 0.72f, edge);
        Band(outline, 9 * unit, 3 * unit, 0.72f, 0.68f, patina);
        Band(outline, 12 * unit, 2 * unit, 0.68f, 0, recess);

        foreach (int side in new[] { -1, 1 })
        {
            float x = side * (half - 4 * unit);
            if (stone)
            {
                // Fluted half-columns, square capitals and paired rings.
                for (int k = -1; k <= 1; k++)
                {
                    float cx = side * (half - (7 + k * 3) * unit);
                    AddPrism(mesh, P(cx, 12 * unit, 0.53f), right, normal, up,
                        MathF.Min(unit * 1.5f, relief * 0.4f), MathF.Min(unit * 1.3f, relief * 0.4f),
                        h * 0.63f - 12 * unit, 8, uv, edge, smoothNormals: true);
                }
                foreach (float y in new[] { 10 * unit, h * 0.63f })
                {
                    Bar(side * half, side * (half - 16 * unit), y - 3 * unit, y + 3 * unit, 0, 1, edge);
                    Bar(side * half, side * (half - 14 * unit), y + 4 * unit, y + 6 * unit, 0, 0.89f, patina);
                }
            }
            else
            {
                int studs = Math.Clamp((int)(h / 42), 3, 8);
                for (int i = 0; i < studs; i++)
                {
                    float y = 20 * unit + (h - 40 * unit) * i / (studs - 1);
                    AddPrism(mesh, P(x, y, 0.48f), right, up, normal, 1.8f * unit, 1.55f * unit,
                        relief * 0.15f, 10, uv, recess, capBottom: false);
                    AddPrism(mesh, P(x, y, 0.63f), right, up, normal, 1.1f * unit, unit,
                        relief * 0.17f, 6, uv, edge, capBottom: false);
                }
            }
        }

        if (stone)
        {
            // A segmented wheel of voussoirs around a small inset rosette.
            float y = h * 0.72f;
            int petals = rng.NextFloat() > 0.5f ? 10 : 14;
            for (int i = 0; i < petals; i++)
            {
                float angle = i * MathF.Tau / petals;
                Vector2 Pt(float da, float radius) => new(MathF.Cos(angle + da) * radius * unit,
                    y + MathF.Sin(angle + da) * radius * unit);
                float a = 2.8f / petals;
                AddExtruded2DPolygon(mesh, spec.Origin, right, up, normal,
                    [Pt(-a, 7), Pt(-a, 14), Pt(0, 18), Pt(a, 14), Pt(a, 7)], 0,
                    relief * (i % 2 == 0 ? 0.61f : 0.48f), uv, i % 2 == 0 ? edge : patina, capBack: false);
            }
        }
        else
        {
            // Recessed service grille with individually sloped louvres and chamfered end blocks.
            float w = half * rng.Range(0.32f, 0.57f);
            Bar(-w, w, h - 22 * unit, h - 4 * unit, 0, 0.76f, recess);
            for (int i = 0; i < 6; i++)
            {
                float y = h - (6 + 2.8f * i) * unit;
                AddFlatQuad(mesh, P(-w, y, 0.77f), P(w, y, 0.77f), P(w, y - 1.7f * unit, 1),
                    P(-w, y - 1.7f * unit, 1), normal, new(0, 0), new(w * uv, 0), new(w * uv, 0.1f), new(0, 0.1f), edge);
            }
            foreach (int s in new[] { -1, 1 })
            {
                float x = w * s;
                AddExtruded2DPolygon(mesh, spec.Origin, right, up, normal,
                    [new(x, h - 22 * unit), new(x + s * unit * 8, h - 14 * unit),
                     new(x + s * unit * 8, h - 4 * unit), new(x, h - 4 * unit)], 0, relief * 0.86f, uv, edge);
            }
        }
    }
}
