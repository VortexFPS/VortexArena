using System.Numerics;
using VortexArena.Formats.Iqm;

namespace VortexArena.Formats.Cosmetics;

/// <summary>
/// The measured head of a player model, which is what a hat is cut to. The eleven stock models and the Forge
/// characters share their joint names but not their heads: from the head joint to the crown is 5 units on one and 13
/// on another, so no fixed offset can put a hat on all of them.
/// </summary>
public sealed class HeadFit
{
    /// <summary>Directions around and up that the head's outline is kept in.</summary>
    public const int Around = 48, Up = 30;

    /// <summary>The lowest direction kept, a little below the ears.</summary>
    public const float Lowest = -55 * MathF.PI / 180;

    private const float Gap = .2f;
    private readonly float[] _reach = new float[Around * (Up + 1)];
    private readonly float[] _ring = new float[Around];

    /// <summary>The joint a hat moves with.</summary>
    public int Joint { get; private init; }

    /// <summary>From the head joint's space in the bind pose to the model's.</summary>
    public Matrix4x4 Bind { get; private init; }

    /// <summary>The middle of the skull at the height of a hat's band.</summary>
    public Vector3 Center { get; private set; }

    /// <summary>Half the width of the skull there. Hats are drawn in this unit.</summary>
    public float Radius { get; private set; }

    /// <summary>The highest point of the skull above <see cref="Center"/>, in units of <see cref="Radius"/>.</summary>
    public float Top { get; private set; }

    /// <summary>Points of the head's surface that a hat has to stay outside of.</summary>
    public Vector3[] Surface { get; private set; } = [];

    /// <summary>The joints' places in the bind pose.</summary>
    public static Matrix4x4[] BindPose(IqmData m)
    {
        var world = new Matrix4x4[m.Joints.Length];
        for (int i = 0; i < world.Length; i++)
        {
            IqmJoint j = m.Joints[i];
            Matrix4x4 local = Matrix4x4.CreateScale(j.Scale) * Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(j.Rotate))
                * Matrix4x4.CreateTranslation(j.Translate);
            world[i] = j.Parent < 0 ? local : local * world[j.Parent];
        }
        return world;
    }

    /// <summary>Measure a model, or null when it has no head to measure (a monster, a prop, an unskinned model).</summary>
    public static HeadFit? Measure(IqmData m)
    {
        int head = Array.FindIndex(m.Joints, j => j.Name == "head");
        if (head < 0 || m.BlendIndexes is not { } bones || m.BlendWeights is not { } weights)
            return null;
        var under = new bool[m.Joints.Length];
        for (int i = head; i < under.Length; i++)
            under[i] = i == head || m.Joints[i].Parent >= 0 && under[m.Joints[i].Parent];
        bool Mine(int v)
        {
            int sum = 0;
            for (int k = v * 4; k < v * 4 + 4; k++)
                if (bones[k] < under.Length && under[bones[k]])
                    sum += weights[k];
            return sum > 127;
        }
        // Not only corners: between them a large face is flat, and a hat has to clear its middle as well.
        var points = new List<Vector3>();
        for (int t = 0; t + 2 < m.Triangles.Length; t += 3)
        {
            int a = m.Triangles[t], b = m.Triangles[t + 1], c = m.Triangles[t + 2];
            if (!Mine(a) || !Mine(b) || !Mine(c))
                continue;
            Vector3 p = m.Positions[a], u = m.Positions[b] - p, v = m.Positions[c] - p;
            int n = Math.Clamp((int)MathF.Ceiling(MathF.Max(u.Length(), MathF.Max(v.Length(), (u - v).Length())) / .35f), 1, 12);
            for (int i = 0; i <= n; i++)
            for (int j = 0; j <= n - i; j++)
                points.Add(p + u * (i / (float)n) + v * (j / (float)n));
        }
        if (points.Count < 24)
            return null;
        var fit = new HeadFit { Joint = head, Bind = BindPose(m)[head] };
        return fit.Outline(points) ? fit : null;
    }

    private bool Outline(List<Vector3> points)
    {
        // Pointed ears and antennas may stand higher than the crown. The crown is what is highest near the middle.
        float mid = (points.Min(p => p.X) + points.Max(p => p.X)) / 2;
        var column = points.Where(p => MathF.Abs(p.X - mid) < 1.2f).ToArray();
        if (column.Length == 0)
            return false;
        float top = column.Max(p => p.Z);
        var skull = points.Where(p => p.Z > top - 4.2f && p.Z < top - 1.4f).ToArray();
        if (skull.Length == 0)
            return false;
        float Middle(Func<Vector3, float> of, IEnumerable<Vector3> set)
        {
            float[] v = set.Select(of).Order().ToArray();
            return (v[(int)(v.Length * .03f)] + v[Math.Min(v.Length - 1, (int)(v.Length * .97f))]) / 2;
        }
        Vector3[] profile = skull.Where(p => MathF.Abs(p.X - mid) < 1.6f).DefaultIfEmpty(skull[0]).ToArray();
        float middle = Middle(p => p.Y, profile), brow = profile.Min(p => p.Y);
        Center = new(mid, middle, top - 3.4f);
        for (int pass = 0; pass < 2; pass++)
        {
            Trace(points);
            // The band goes where the skull is about as wide as it is high above the band.
            Radius = Math.Clamp(Median(0, MathF.PI / 7), 2, 7);
            // A bun or a crest at the back is not skull: the middle never lies further behind the brow than it does
            // on a long head.
            Center = Center with { Y = MathF.Min(middle, brow + Radius * 1.25f), Z = top - Radius * .97f };
        }
        Trace(points);
        Top = (top - Center.Z) / Radius;
        // A hat goes around the skull and lets what sticks out of it stick out.
        float most = Radius * 1.4f;
        for (int i = 0; i < _reach.Length; i++)
            _reach[i] = MathF.Min(_reach[i], most);
        Bridge();
        Smooth();
        for (int a = 0; a < Around; a++)
        for (int u = 0; u <= Up; u++)
            if (Angle(u) > -.12f)
                _ring[a] = MathF.Max(_ring[a], _reach[a * (Up + 1) + u] * MathF.Cos(Angle(u)));
        Surface = points.Where(p => p.Z > Center.Z && (p - Center).Length() < most).ToArray();
        return true;
    }

    private static float Angle(int u) => Lowest + (MathF.PI / 2 - Lowest) * u / Up;

    private void Trace(List<Vector3> points)
    {
        Array.Clear(_reach);
        foreach (Vector3 p in points)
        {
            Vector3 d = p - Center;
            float far = d.Length(), up = MathF.Asin(Math.Clamp(d.Z / MathF.Max(far, 1e-4f), -1, 1));
            if (up < Lowest)
                continue;
            float a = Turn(d) / MathF.Tau * Around, u = (up - Lowest) / (MathF.PI / 2 - Lowest) * Up;
            // Near the crown one step up spans all the way round.
            int wide = up > 1.35f ? Around / 2 : up > 1.1f ? 3 : 1;
            for (int i = (int)a - wide + 1; i <= (int)a + wide; i++)
            for (int k = (int)u; k <= Math.Min((int)u + 1, Up); k++)
            {
                ref float r = ref _reach[(i % Around + Around) % Around * (Up + 1) + k];
                r = MathF.Max(r, far);
            }
        }
    }

    // A hat is taut cloth or metal over the head, not its cast: where the straight line between two places runs
    // outside of the head, the hat runs along it.
    private void Bridge()
    {
        const int Span = 9;
        float around = MathF.Tau / Around, up = (MathF.PI / 2 - Lowest) / Up;
        int low = (int)(-Lowest / up);
        // Past the crown, down the other side.
        float At(float[] from, int a, int u)
        {
            if (u > Up)
                (a, u) = (a + Around / 2, 2 * Up - u);
            return from[(a % Around + Around) % Around * (Up + 1) + u];
        }
        static float Chord(float p, float q, float half) => p > 0 && q > 0 ? 2 * p * q * MathF.Cos(half) / (p + q) : 0;
        for (int pass = 0; pass < 3; pass++)
        {
            var old = (float[])_reach.Clone();
            for (int a = 0; a < Around; a++)
            for (int u = low; u <= Up; u++)
            {
                ref float r = ref _reach[a * (Up + 1) + u];
                for (int k = 1; k <= Span; k++)
                {
                    r = MathF.Max(r, Chord(At(old, a, u + k), u - k < low ? 0 : At(old, a, u - k), k * up));
                    if (Angle(u) < 1.1f)
                        r = MathF.Max(r, Chord(At(old, a + k, u), At(old, a - k, u), k * around * MathF.Cos(Angle(u))));
                }
            }
        }
    }

    // Rounds off what is left, and nothing gets smaller.
    private void Smooth()
    {
        for (int pass = 0; pass < 6; pass++)
        {
            var old = (float[])_reach.Clone();
            float At(int a, int u) => old[(a + Around) % Around * (Up + 1) + Math.Clamp(u, 0, Up)];
            for (int a = 0; a < Around; a++)
            for (int u = 0; u <= Up; u++)
            {
                float mean = (At(a - 1, u) + At(a + 1, u) + At(a, u - 1) + At(a, u + 1)) / 4;
                ref float r = ref _reach[a * (Up + 1) + u];
                r = r == 0 ? mean : MathF.Max(r, mean);
            }
        }
        float peak = 0;
        for (int a = 0; a < Around; a++)
            peak = MathF.Max(peak, _reach[a * (Up + 1) + Up]);
        for (int a = 0; a < Around; a++)
            _reach[a * (Up + 1) + Up] = peak;
    }

    private float Median(float from, float to)
    {
        var all = new List<float>();
        for (int a = 0; a < Around; a++)
        for (int u = 0; u <= Up; u++)
            if (Angle(u) >= from && Angle(u) <= to && _reach[a * (Up + 1) + u] > 0)
                all.Add(_reach[a * (Up + 1) + u] * MathF.Cos(Angle(u)));
        all.Sort();
        return all.Count > 0 ? all[all.Count / 2] : 3.4f;
    }

    /// <summary>The turn of a direction: 0 is the face, a quarter the model's left.</summary>
    private static float Turn(Vector3 d)
    {
        float a = MathF.Atan2(d.X, -d.Y);
        return a < 0 ? a + MathF.Tau : a;
    }

    /// <summary>How far out a cap lies in a direction, with room for hair to breathe.</summary>
    public float Reach(float turn, float up)
    {
        float a = turn / MathF.Tau * Around, u = Math.Clamp((up - Lowest) / (MathF.PI / 2 - Lowest) * Up, 0, Up);
        int a0 = (int)MathF.Floor(a), u0 = Math.Min((int)u, Up - 1);
        float At(int i, int k) => _reach[(i % Around + Around) % Around * (Up + 1) + k];
        float s = a - a0, t = u - u0;
        return float.Lerp(float.Lerp(At(a0, u0), At(a0 + 1, u0), s), float.Lerp(At(a0, u0 + 1), At(a0 + 1, u0 + 1), s), t) + Gap;
    }

    /// <summary>How far out a stiff hat's wall has to stand to go down over everything above the band.</summary>
    public float Ring(float turn)
    {
        float a = turn / MathF.Tau * Around;
        int i = (int)MathF.Floor(a);
        return float.Lerp(_ring[(i % Around + Around) % Around], _ring[((i + 1) % Around + Around) % Around], a - i) + Gap;
    }
}
