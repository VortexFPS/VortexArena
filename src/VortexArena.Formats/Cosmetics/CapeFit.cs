using System.Numerics;
using VortexArena.Formats.Iqm;

namespace VortexArena.Formats.Cosmetics;

/// <summary>The joints that carry a cape or push it around, in the order poses are handed to <see cref="CapeCloth"/>.</summary>
public enum CapeJoint { Chest, Waist, Hips, UpperArmL, UpperArmR, ForearmL, ForearmR, ThighL, ThighR, CalfL, CalfR, FootL, FootR }

/// <summary>
/// The measured back of a player model: where on the shoulders a cape hangs, how far the back stands out at each
/// height, and how thick the limbs behind it are. All of it is in the bind pose (Quake axes, the back towards +Y) and
/// moves with the joints.
/// </summary>
public sealed class CapeFit
{
    /// <summary>The joints of a model by <see cref="CapeJoint"/>.</summary>
    public static readonly string[] JointNames =
    [
        "spine4", "spine2", "spine1", "upperarm_L", "upperarm_R", "forearm_L", "forearm_R",
        "upperleg_L", "upperleg_R", "lowerleg_L", "lowerleg_R", "foot_L", "foot_R",
    ];

    /// <summary>A round limb the cloth lies against.</summary>
    public readonly record struct Limb(CapeJoint Joint, Vector3 From, Vector3 To, float Radius);

    /// <summary>One height of the back: how the joints share it, its middle, and how far out the back is across it.</summary>
    public readonly record struct Row(CapeJoint Upper, CapeJoint Lower, float Share, Vector3 Middle, float[] Depth);

    public const int Across = 13;
    /// <summary>Half the width that <see cref="Row.Depth"/> spans.</summary>
    public const float HalfSpan = 9;
    private const int Line = 17, Turns = 24;

    /// <summary>What a cloth keeps to where there is no back behind it: the wearer's middle plane, so it can swing
    /// round their side but never to their front.</summary>
    private const float Open = -.5f;

    public int[] Joints { get; private init; } = [];
    public Matrix4x4[] Bind { get; private init; } = [];
    public Row[] Back { get; private set; } = [];
    public Limb[] Limbs { get; private set; } = [];

    /// <summary>Half the width of the line a cape hangs from.</summary>
    public float Shoulder { get; private set; }

    /// <summary>The height of the soles.</summary>
    public float Sole { get; private set; }

    /// <summary>The joint the cloth's own space is centred on.</summary>
    public Vector3 Chest => Bind[(int)CapeJoint.Chest].Translation;

    /// <summary>The middle of the neck where a collar lies.</summary>
    public Vector3 Neck { get; private set; }

    /// <summary>What goes round the neck lies this much lower at the sides than behind, and twice that in front.</summary>
    public const float NeckTilt = 1;

    private readonly Vector3[] _line = new Vector3[Line];
    private readonly float[] _neck = new float[Turns];

    /// <summary>Measure a model, or null when it lacks the joints of a player.</summary>
    public static CapeFit? Measure(IqmData m)
    {
        if (m.BlendIndexes is not { } bones || m.BlendWeights is not { } weights)
            return null;
        int Find(string name) => Array.FindIndex(m.Joints, j => j.Name == name);
        int[] joints = JointNames.Select(Find).ToArray();
        int head = Find("head"), neck = Find("neck");
        if (joints.Contains(-1) || head < 0 || neck < 0)
            return null;
        Matrix4x4[] all = HeadFit.BindPose(m);

        // Which part of the body each joint moves: the nearest of these above it.
        var part = new int[all.Length];
        for (int i = 0; i < part.Length; i++)
        {
            int own = Array.IndexOf(joints, i), up = m.Joints[i].Parent;
            part[i] = i == head ? -2 : own >= 0 ? own : up >= 0 ? part[up] : (int)CapeJoint.Hips;
            // Boots hang from joints of their own at the root of the skeleton.
            if (m.Joints[i].Name is "leg_L" or "toe_L")
                part[i] = (int)CapeJoint.FootL;
            else if (m.Joints[i].Name is "leg_R" or "toe_R")
                part[i] = (int)CapeJoint.FootR;
        }
        int PartOf(int v)
        {
            int best = 0, most = -1;
            for (int k = v * 4; k < v * 4 + 4; k++)
                if (weights[k] > most && bones[k] < part.Length)
                    (best, most) = (bones[k], weights[k]);
            return part[best];
        }
        var points = new List<(Vector3 P, int Part)>();
        for (int t = 0; t + 2 < m.Triangles.Length; t += 3)
        {
            int a = m.Triangles[t], b = m.Triangles[t + 1], c = m.Triangles[t + 2], own = PartOf(a);
            Vector3 p = m.Positions[a], u = m.Positions[b] - p, v = m.Positions[c] - p;
            int n = Math.Clamp((int)MathF.Ceiling(MathF.Max(u.Length(), MathF.Max(v.Length(), (u - v).Length())) / .9f), 1, 8);
            for (int i = 0; i <= n; i++)
            for (int j = 0; j <= n - i; j++)
                points.Add((p + u * (i / (float)n) + v * (j / (float)n), own));
        }
        if (points.Count == 0)
            return null;
        var fit = new CapeFit { Joints = joints, Bind = joints.Select(j => all[j]).ToArray() };
        // Halfway up to the head joint, where the neck is free of the shoulders.
        fit.Neck = Vector3.Lerp(all[neck].Translation, all[head].Translation, .55f);
        fit.Sole = points.Min(p => p.P.Z);
        fit.MeasureLine(points);
        fit.MeasureBack(points);
        // A high collar lifts everything worn over it.
        fit.Neck = fit.Neck with { Z = Math.Clamp(fit.Hang(0).Z - .8f, fit.Neck.Z, fit.Neck.Z + 2) };
        fit.MeasureNeck(points);
        fit.MeasureLimbs(points, all, Find("toe_L"), Find("toe_R"), Find("hand_L"), Find("hand_R"));
        return fit;
    }

    private Vector3 At(CapeJoint j) => Bind[(int)j].Translation;

    // The cape hangs from what stands highest and furthest back on the shoulders, whether cloth, skin or armour.
    private void MeasureLine(List<(Vector3 P, int Part)> points)
    {
        Vector3 outward = Vector3.Normalize(new Vector3(0, .5f, .85f));
        Shoulder = Math.Clamp(At(CapeJoint.UpperArmL).X * .92f, 4.5f, 8);
        float low = Chest.Z - 2;
        // Wings and the like rise behind the shoulders, not on them. A broad back also stands out behind the shoulders,
        // but it falls away from the neck.
        float high = At(CapeJoint.UpperArmL).Z + 5, behind = At(CapeJoint.UpperArmL).Y + 4.5f, spine = 0, neck = float.MinValue;
        foreach (var (p, part) in points)
            if (part == (int)CapeJoint.Chest && MathF.Abs(p.X) < 3 && p.Z > low)
                (spine, neck) = (MathF.Max(spine, p.Y), MathF.Max(neck, Vector3.Dot(p, outward)));
        bool Worn(Vector3 p) => MathF.Abs(p.X) < 3
            || p.Z < high && (p.Y < behind || p.Y < spine + .5f && Vector3.Dot(p, outward) < neck - .12f * MathF.Abs(p.X) * MathF.Abs(p.X));
        var reach = new float[Line];
        for (int i = 0; i < Line; i++)
        {
            float x = Shoulder * (i * 2f / (Line - 1) - 1), best = float.MinValue;
            Vector3 at = new(x, Chest.Y + 3, At(CapeJoint.UpperArmL).Z);
            foreach (var (p, part) in points)
                if (part is >= 0 and <= (int)CapeJoint.UpperArmR && p.Z > low && MathF.Abs(p.X - x) < .9f
                    && Worn(p) && Vector3.Dot(p, outward) is var far && far > best)
                    (best, at) = (far, p with { X = x });
            _line[i] = at;
            reach[i] = Vector3.Dot(at, outward);
        }
        for (int pass = 0; pass < 4; pass++)
        {
            var old = (Vector3[])_line.Clone();
            for (int i = 0; i < Line; i++)
            {
                Vector3 p = (old[Math.Max(i - 1, 0)] + old[i] * 2 + old[Math.Min(i + 1, Line - 1)]) / 4;
                float inside = reach[i] - Vector3.Dot(p, outward);
                _line[i] = (p + outward * MathF.Max(0, inside)) with { X = old[i].X };
            }
        }
        // Ends that stood further back than the middle would fold the cape in two. They go forward along the slope, which
        // keeps them just as far off the body.
        for (int i = Line / 2 + 1; i < Line; i++)
            foreach (var (outer, inner) in new[] { (i, i - 1), (Line - 1 - i, Line - i) })
                if (_line[outer].Y - _line[inner].Y is > 0 and var over)
                    _line[outer] += new Vector3(0, -over, over * outward.Y / outward.Z);
        for (int i = 0; i < Line; i++)
            _line[i] += outward * .35f;
    }

    /// <summary>A place on the line across the shoulders, from the right one (-1) to the left one (1).</summary>
    public Vector3 Hang(float across)
    {
        float f = Math.Clamp((across + 1) / 2, 0, 1) * (Line - 1);
        int i = Math.Min((int)f, Line - 2);
        return Vector3.Lerp(_line[i], _line[i + 1], f - i);
    }

    private void MeasureBack(List<(Vector3 P, int Part)> points)
    {
        const int Measured = 12, Rows = Measured + 2;
        const float Low = 2, Step = 2 * HalfSpan / (Across - 1);
        float top = MathF.Max(At(CapeJoint.UpperArmL).Z + 2, _line.Max(p => p.Z)), tall = (top - Low) / (Measured - 1);
        var depth = new float[Rows, Across];
        for (int k = 0; k < Rows; k++)
        for (int i = 0; i < Across; i++)
            depth[k, i] = Open;
        foreach (var (p, part) in points)
        {
            if (part is not ((int)CapeJoint.Chest or (int)CapeJoint.Waist or (int)CapeJoint.Hips or (int)CapeJoint.ThighL or (int)CapeJoint.ThighR))
                continue;
            float k = (top - p.Z) / tall, i = (p.X + HalfSpan) / Step;
            if (k < -.5f || k > Measured - .5f || i < 0 || i > Across - 1)
                continue;
            // It lies over a hump or a pack between the shoulders. What stands out beside them, like wings, sticks out
            // past the cloth.
            float y = MathF.Min(p.Y - Chest.Y, MathF.Abs(p.X) < Shoulder ? 13 : 6);
            for (int a = Math.Max(0, (int)k); a <= Math.Min(Measured - 1, (int)k + 1); a++)
            for (int b = (int)i; b <= Math.Min(Across - 1, (int)i + 1); b++)
                depth[a, b] = MathF.Max(depth[a, b], y);
        }
        for (int i = 0; i < Across; i++)
            depth[Measured, i] = float.Lerp(depth[Measured - 1, i], Open, .55f);
        for (int pass = 0; pass < 3; pass++)
        {
            var old = (float[,])depth.Clone();
            float Of(int k, int i) => old[Math.Clamp(k, 0, Rows - 1), Math.Clamp(i, 0, Across - 1)];
            for (int k = 0; k < Rows - 1; k++)
            for (int i = 0; i < Across; i++)
                depth[k, i] = MathF.Max(depth[k, i], (Of(k - 1, i) + Of(k + 1, i) + Of(k, i - 1) + Of(k, i + 1)) / 4);
        }
        // Nothing on the back stands out past the slope the line across the shoulders was found with, so a height that
        // took on some of a hump below it must not either: cloth cannot follow a ledge right under where it hangs.
        for (int i = 0; i < Across; i++)
        {
            Vector3 hang = Hang(Math.Clamp((i * Step - HalfSpan) / Shoulder, -1, 1)) - Chest;
            for (int k = 0; k < Rows; k++)
                depth[k, i] = MathF.Min(depth[k, i], MathF.Max(Open, hang.Y - 1 + 1.7f * MathF.Max(0, hang.Z + Chest.Z - top + tall * k)));
        }
        Back = new Row[Rows];
        float chest = Chest.Z - 1, waist = At(CapeJoint.Waist).Z, hips = At(CapeJoint.Hips).Z;
        for (int k = 0; k < Rows; k++)
        {
            float z = top - tall * k;
            float[] line = Enumerable.Range(0, Across).Select(i => depth[k, i]).ToArray();
            var middle = new Vector3(0, Chest.Y, z);
            Back[k] = z >= chest ? new(CapeJoint.Chest, CapeJoint.Chest, 0, middle, line)
                : z >= waist ? new(CapeJoint.Chest, CapeJoint.Waist, (chest - z) / (chest - waist), middle, line)
                : new(CapeJoint.Waist, CapeJoint.Hips, Math.Clamp((waist - z) / MathF.Max(waist - hips, 1), 0, 1), middle, line);
        }
    }

    private void MeasureNeck(List<(Vector3 P, int Part)> points)
    {
        foreach (var (p, part) in points)
        {
            Vector3 d = p - Neck;
            float far = MathF.Sqrt(d.X * d.X + d.Y * d.Y);
            d.Z += NeckTilt * (1 - d.Y / MathF.Max(far, .1f));
            if (part is not ((int)CapeJoint.Chest or -2) || MathF.Abs(d.Z) > 1 || far > 5.5f)
                continue;
            int i = (int)MathF.Round(Turn(d) / MathF.Tau * Turns) % Turns;
            _neck[i] = MathF.Max(_neck[i], far);
        }
        for (int i = 0; i < Turns; i++)
            _neck[i] = Math.Clamp(_neck[i], 2.8f, 6);
        for (int pass = 0; pass < 6; pass++)
        {
            var old = (float[])_neck.Clone();
            for (int i = 0; i < Turns; i++)
                _neck[i] = MathF.Max(_neck[i], (old[(i + 1) % Turns] + old[(i + Turns - 1) % Turns]) / 2);
        }
    }

    private static float Turn(Vector3 d) => MathF.Atan2(d.X, -d.Y) is var a && a < 0 ? a + MathF.Tau : a;

    /// <summary>How far the neck and what is worn around it reach in a direction: 0 is the front.</summary>
    public float NeckReach(float turn)
    {
        float f = (turn / MathF.Tau % 1 + 1) % 1 * Turns;
        int i = (int)f;
        return float.Lerp(_neck[i % Turns], _neck[(i + 1) % Turns], f - i);
    }

    private void MeasureLimbs(List<(Vector3 P, int Part)> points, Matrix4x4[] all, int toeL, int toeR, int handL, int handR)
    {
        var limbs = new List<Limb>();
        void Measure(CapeJoint joint, Vector3 to, float most)
        {
            Vector3 from = At(joint), along = to - from;
            float length = along.Length();
            if (length < 1)
                return;
            along /= length;
            float[] far = points.Where(p => p.Part == (int)joint)
                .Select(p => (Up: Vector3.Dot(p.P - from, along), p.P)).Where(p => p.Up > 0 && p.Up < length)
                .Select(p => (p.P - from - along * p.Up).Length()).Order().ToArray();
            float radius = far.Length == 0 ? 2 : far[(int)(far.Length * .85f)];
            limbs.Add(new(joint, from, to, Math.Clamp(radius, 1, most)));
        }
        Measure(CapeJoint.UpperArmL, At(CapeJoint.ForearmL), 2.6f);
        Measure(CapeJoint.UpperArmR, At(CapeJoint.ForearmR), 2.6f);
        if (handL >= 0 && handR >= 0)
        {
            Measure(CapeJoint.ForearmL, all[handL].Translation, 2.4f);
            Measure(CapeJoint.ForearmR, all[handR].Translation, 2.4f);
        }
        Measure(CapeJoint.ThighL, At(CapeJoint.CalfL), 4.2f);
        Measure(CapeJoint.ThighR, At(CapeJoint.CalfR), 4.2f);
        Measure(CapeJoint.CalfL, At(CapeJoint.FootL), 3.4f);
        Measure(CapeJoint.CalfR, At(CapeJoint.FootR), 3.4f);
        if (toeL >= 0 && toeR >= 0)
        {
            Measure(CapeJoint.FootL, all[toeL].Translation, 2.4f);
            Measure(CapeJoint.FootR, all[toeR].Translation, 2.4f);
        }
        Limbs = limbs.ToArray();
    }
}
