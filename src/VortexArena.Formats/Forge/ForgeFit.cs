using System.Numerics;
using VortexArena.Formats.Iqm;

namespace VortexArena.Formats.Forge;

/// <summary>Fit a standing Y-up humanoid, facing +Z. Estimate both wrist positions before fitting
/// each arm to the reference skeleton. Input is always the rest mesh, even for a rigged file.</summary>
public static class ForgeFit
{
    public static void Bind(List<ForgeLayer> layers, IqmData rig)
    {
        var points = layers.SelectMany(l => l.Part.Points).ToArray();
        if (
            points.Length is 0 or > 250000
            || layers.Count > 32
            || points.Any(v => !float.IsFinite(v.LengthSquared()))
        )
            throw new InvalidDataException(
                "Use a humanoid under 250,000 vertices and 32 surfaces."
            );
        var min = points.Aggregate(Vector3.Min);
        var max = points.Aggregate(Vector3.Max);
        float scale = 66.6f / (max.Y - min.Y);
        if (
            !float.IsFinite(scale)
            || (max.X - min.X) * scale is < 21 or > 115
            || (max.Z - min.Z) * scale > 70
        )
            throw new InvalidDataException("Use a standing Y-up humanoid with arms extended.");
        Vector3 center = new((min.X + max.X) / 2, min.Y, (min.Z + max.Z) / 2);
        Vector3 Local(Vector3 v)
        {
            var p = (v - center) * scale;
            return new(p.X, 1.5f - p.Z, p.Y - 26.39f);
        }
        var hands = points
            .Select(Local)
            .Where(p => Math.Abs(p.X) > (max.X - min.X) * scale * .46f)
            .ToArray();
        Vector2 direction = new(
            (max.X - min.X) * scale * .5f - 6.6f,
            hands.Average(p => p.Z) - 26.9f
        );
        float reach = direction.Length();
        direction /= reach;
        var names = rig
            .Joints.Select((j, i) => (j.Name, i))
            .ToDictionary(v => v.Name, v => (byte)v.i);
        foreach (var (_, _, p) in layers)
        {
            for (int i = 0; i < p.Points.Length; i++)
            {
                Vector3 v = Local(p.Points[i]);
                float x = Math.Abs(v.X),
                    side = Math.Sign(v.X);
                string suffix = side > 0 ? "_L" : "_R";
                void Pair(string a, string b, float t)
                {
                    t = Math.Clamp(t, 0, 1);
                    p.Bones[4 * i] = names[a];
                    p.Bones[4 * i + 1] = names[b];
                    p.Weights[4 * i + 1] = (byte)MathF.Round(255 * t);
                    p.Weights[4 * i] = (byte)(255 - p.Weights[4 * i + 1]);
                }
                if (x > 6.3f && v.Z > 0 && v.Z < 31 && (x > 9 || v.Z > 19))
                {
                    Vector2 rel = new(x - 6.6f, v.Z - 26.9f);
                    float t = Vector2.Dot(direction, rel) / reach;
                    float distance = t < .4f ? t * 23.5f : 9.4f + (t - .4f) * 31.5f;
                    v.X = side * (6.6f + distance);
                    v.Z = 26.9f + direction.X * rel.Y - direction.Y * rel.X - distance * .1f;
                    v.Y -= Math.Clamp(t - .4f, 0, .45f) * 7;
                    if (t < .6f)
                        Pair("upperarm" + suffix, "forearm" + suffix, (t - .32f) / .16f);
                    else
                        Pair("forearm" + suffix, "hand" + suffix, (t - .76f) / .09f);
                }
                else if (v.Z < 7)
                {
                    v.X += side * Math.Clamp((6 - v.Z) / 31, 0, 1) * 4;
                    if (v.Z < -23)
                        Pair("foot" + suffix, "toe" + suffix, (1 - v.Y) / 4);
                    else if (v.Z < -15)
                        Pair("lowerleg" + suffix, "foot" + suffix, (-v.Z - 17) / 6);
                    else
                        Pair("upperleg" + suffix, "lowerleg" + suffix, (-v.Z - 5) / 6);
                }
                else if (v.Z > 27)
                    Pair("neck", "head", (v.Z - 27) / 4);
                else if (v.Z > 21)
                    Pair("spine4", "neck", (v.Z - 24) / 3);
                else if (v.Z > 16)
                    Pair("spine3", "spine4", (v.Z - 16) / 5);
                else if (v.Z > 12)
                    Pair("spine2", "spine3", (v.Z - 12) / 4);
                else
                    Pair("spine1", "spine2", (v.Z - 8) / 4);
                p.Points[i] = v;
            }
        }
    }
}
