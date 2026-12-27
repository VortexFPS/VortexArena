using System.Numerics;

namespace VortexArena.Formats.Forge;

/// <summary>
/// Makes room for a hat. The wardrobe's hats were modelled on a bald head and its hair on a bare one, so hair with
/// any volume stood up to 9 cm outside the hat and the hat looked as if it had sunk into the skull. A real hat
/// flattens what it covers, and so does this: hair and scalp under the hat are drawn in until they lie just inside
/// its lining. What hangs out below the rim, a fringe or a ponytail, keeps its shape.
/// </summary>
public static class ForgeHat
{
    /// <summary>The middle of the head in the stance the wardrobe was made in, before anyone grows taller.</summary>
    public static readonly Vector3 HeadCenter = new(0, .5f, 33.5f);

    /// <summary>How far inside the lining hair and scalp stay.</summary>
    public const float HairGap = .22f, SkinGap = .14f;

    // Nothing is pressed closer to the middle of the head than this.
    private const float Least = 1.5f;

    // Directions tried upwards from hair just below the rim, and how much further out it may stand at each.
    private static readonly (float Up, float Slack)[] Rim = [(.08f, .2f), (.17f, .45f), (.27f, .8f), (.4f, 1.3f), (.55f, 2)];

    // Around a direction, to keep a long triangle of hair from cutting through a crease between its corners.
    private static readonly Vector3[] Around = [new(.16f, 0, 0), new(-.16f, 0, 0), new(0, .16f, 0), new(0, -.16f, 0), new(0, 0, .16f)];

    // As much as that may add, so hair is never pressed through the scalp and leaves a bare strip.
    private const float Crease = .3f;

    // Hair is hidden for good where the hat covers it this far below as well. A brim standing further out does not
    // count: there is a view up under it.
    private const float Deep = .5f, Brim = 1;

    /// <summary>The cells <see cref="ForgeMesh"/> merges a hat's vertices in for the two distant versions. A hat lies
    /// so close to the head that cells as coarse as the body's cut through it.</summary>
    public static float Cell(int level) => level == 1 ? .3f : .6f;

    /// <summary>Press every layer that belongs under a hat (hair, scalp, brows) in below it.</summary>
    /// <param name="layers">The person's layers; one of them is the slot "Hat".</param>
    /// <param name="skin">The body, which the caller holds apart from the layers.</param>
    /// <param name="raised">How far the figure's height moved the head up.</param>
    public static void Cover(List<ForgeLayer> layers, ForgePart skin, float raised)
    {
        Vector3 center = HeadCenter + new Vector3(0, 0, raised);
        foreach (var hat in layers.Where(l => l.Slot == "Hat").ToArray())
        {
            var lining = new Lining(hat.Part, center);
            Press(skin, lining, center, SkinGap, rim: false);
            for (int i = 0; i < layers.Count; i++)
            {
                if (layers[i].Slot == "Brows")
                    Press(layers[i].Part, lining, center, HairGap, rim: false);
                if (layers[i].Slot != "Hair")
                    continue;
                var part = layers[i].Part;
                bool[] hidden = Press(part, lining, center, HairGap, rim: true);
                var faces = new List<int>(part.Faces.Length);
                for (int f = 0; f < part.Faces.Length; f += 3)
                    if (!(hidden[part.Faces[f]] && hidden[part.Faces[f + 1]] && hidden[part.Faces[f + 2]]))
                        faces.AddRange(part.Faces.AsSpan(f, 3));
                // A buzz cut can be out of sight altogether. Leave a sliver, since a layer needs a face.
                layers[i] = layers[i] with
                {
                    Part = part with { Faces = faces.Count > 0 ? faces.ToArray() : part.Faces[..3] },
                };
            }
        }
    }

    // Returns the points nobody can see from any side.
    private static bool[] Press(ForgePart part, Lining hat, Vector3 center, float gap, bool rim)
    {
        var hidden = new bool[part.Points.Length];
        for (int i = 0; i < part.Points.Length; i++)
        {
            Vector3 v = part.Points[i] - center;
            float far = v.Length();
            if (far < Least || v.Z < -4 || far > hat.Farthest + 4)
                continue;
            Vector3 dir = v / far;
            float limit = hat.Inside(dir) - gap;
            if (rim && !float.IsPositiveInfinity(limit))
            {
                hidden[i] = hat.Inside(Vector3.Normalize(dir - new Vector3(0, 0, Deep))) < limit + gap + Brim;
                float least = limit - Crease;
                if (!hidden[i])
                    foreach (Vector3 aside in Around)
                        limit = MathF.Max(least, MathF.Min(limit, hat.Inside(Vector3.Normalize(dir + aside)) - gap));
            }
            else if (rim)
                foreach (var (up, slack) in Rim)
                {
                    float above = hat.Inside(Vector3.Normalize(dir + new Vector3(0, 0, up)));
                    if (float.IsPositiveInfinity(above))
                        continue;
                    limit = above - gap + slack;
                    break;
                }
            if (far > limit)
                part.Points[i] = center + dir * MathF.Max(limit, Least);
        }
        return hidden;
    }

    /// <summary>The inner surface of a hat, seen from the middle of the head.</summary>
    public sealed class Lining
    {
        // Directions are sorted into the cells of a cube around the head, and each cell knows the faces it can meet.
        private const int Side = 12;
        private readonly (Vector3 A, Vector3 E1, Vector3 E2, Vector3 Axis, float Cos)[] _faces;
        private readonly int[][] _cells = new int[6 * Side * Side][];

        public float Farthest { get; }

        public Lining(ForgePart hat, Vector3 center) : this(hat.Points, hat.Faces, center) { }

        public Lining(Vector3[] points, int[] faces, Vector3 center)
        {
            _faces = new (Vector3, Vector3, Vector3, Vector3, float)[faces.Length / 3];
            for (int i = 0; i < _faces.Length; i++)
            {
                Vector3 a = points[faces[i * 3]] - center,
                    b = points[faces[i * 3 + 1]] - center,
                    c = points[faces[i * 3 + 2]] - center;
                Farthest = MathF.Max(Farthest, MathF.Max(a.Length(), MathF.Max(b.Length(), c.Length())));
                // The cone around a face lets nearly every ray skip it with one product.
                Vector3 na = Unit(a), nb = Unit(b), nc = Unit(c), axis = Unit(na + nb + nc);
                float cos = MathF.Min(Vector3.Dot(axis, na), MathF.Min(Vector3.Dot(axis, nb), Vector3.Dot(axis, nc)));
                _faces[i] = (a, b - a, c - a, axis, cos - 1e-4f);
            }
            var met = new List<int>();
            for (int cell = 0; cell < _cells.Length; cell++)
            {
                int face = cell / (Side * Side);
                Vector3 Corner(float u, float v)
                {
                    u = (cell / Side % Side + u) * 2 / Side - 1;
                    v = (cell % Side + v) * 2 / Side - 1;
                    float w = face % 2 == 0 ? 1 : -1;
                    return Vector3.Normalize((face / 2) switch { 0 => new(w, u, v), 1 => new(u, w, v), _ => new Vector3(u, v, w) });
                }
                Vector3 middle = Corner(.5f, .5f);
                float wide = 1;
                for (int k = 0; k < 4; k++)
                    wide = MathF.Min(wide, Vector3.Dot(middle, Corner(k & 1, k >> 1)));
                float open = MathF.Acos(wide) + .01f;
                met.Clear();
                for (int i = 0; i < _faces.Length; i++)
                    if (MathF.Acos(Math.Clamp(Vector3.Dot(middle, _faces[i].Axis), -1, 1))
                        <= open + MathF.Acos(Math.Clamp(_faces[i].Cos, -1, 1)))
                        met.Add(i);
                _cells[cell] = met.ToArray();
            }
        }

        private static Vector3 Unit(Vector3 v) => v / MathF.Max(v.Length(), 1e-6f);

        private static int Cell(Vector3 d)
        {
            Vector3 a = Vector3.Abs(d);
            int axis = a.X >= a.Y && a.X >= a.Z ? 0 : a.Y >= a.Z ? 1 : 2;
            (float w, float u, float v) = axis switch { 0 => (d.X, d.Y, d.Z), 1 => (d.Y, d.X, d.Z), _ => (d.Z, d.X, d.Y) };
            float scale = 1 / MathF.Abs(w);
            int At(float x) => Math.Clamp((int)((x * scale + 1) * .5f * Side), 0, Side - 1);
            return (axis * 2 + (w < 0 ? 1 : 0)) * Side * Side + At(u) * Side + At(v);
        }

        /// <summary>Distance to the lining in a direction; infinite where the hat does not cover the head.</summary>
        public float Inside(Vector3 dir) => Meet(dir).Near;

        /// <summary>Distance to the hat's outermost surface in a direction; zero where there is none.</summary>
        public float Outside(Vector3 dir) => Meet(dir).Far;

        private (float Near, float Far) Meet(Vector3 dir)
        {
            float nearest = float.PositiveInfinity, farthest = 0;
            foreach (int i in _cells[Cell(dir)])
            {
                ref readonly var f = ref _faces[i];
                if (Vector3.Dot(dir, f.Axis) < f.Cos)
                    continue;
                Vector3 h = Vector3.Cross(dir, f.E2);
                float det = Vector3.Dot(f.E1, h);
                if (MathF.Abs(det) < 1e-9f)
                    continue;
                float u = -Vector3.Dot(f.A, h) / det;
                if (u < -1e-4f || u > 1.0001f)
                    continue;
                Vector3 q = Vector3.Cross(-f.A, f.E1);
                float v = Vector3.Dot(dir, q) / det;
                if (v < -1e-4f || u + v > 1.0001f)
                    continue;
                float t = Vector3.Dot(f.E2, q) / det;
                if (t <= 0)
                    continue;
                nearest = MathF.Min(nearest, t);
                farthest = MathF.Max(farthest, t);
            }
            return (nearest, farthest);
        }
    }
}
