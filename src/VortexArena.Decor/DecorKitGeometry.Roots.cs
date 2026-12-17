using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    private static void AddRunner(DecorMeshData mesh, Vector3 start, Vector3 end,
        Vector3 front, Vector3 up, float girth)
    {
        for (int j = 0; j <= 6; j++)
        {
            float t = j / 6f;
            float radius = girth * (1 - t * .57f);
            var centre = Vector3.Lerp(start, end, t) + front * (4 * MathF.Sin(t * MathF.Tau))
                + up * (radius + 3.6f * MathF.Sin(t * MathF.PI));
            for (int k = 0; k <= 5; k++)
            {
                float theta = MathF.Tau * (k % 5) / 5 + t * 2;
                var n = front * MathF.Cos(theta) + up * MathF.Sin(theta);
                var shade = Vector4.Lerp(new(.056f,.036f,.007f,1), new(.32f,.19f,.065f,1), .5f + .5f * n.Z);
                int i = GrowthPoint(mesh, centre + n * radius, n, shade, BarkUvOffset + k / 5f, t);
                if (j > 0 && k > 0) GrowthQuad(mesh, i - 7, i - 6, i, i - 1);
            }
        }
    }

    // Older growth winds around the main aerial root. All strands start at
    // the same runner node and taper independently inside the probed volume.
    private static void AddBraid(DecorMeshData mesh, Vector3 root, Vector3 r, Vector3 f, Vector3 u,
        float margin, float depth, float length, ref DecorRng rng)
    {
        float phase = rng.Range(0, MathF.Tau);
        float angle = rng.Range(6, 9.6f);
        float girth = MathF.Min(rng.Range(7.4f, 10.8f), MathF.Min(margin * .41f, length * .095f));
        length *= rng.Range(.68f, 1f);
        float span = MathF.Min(MathF.Min(length * .16f, 39), margin - girth * 1.42f);
        int steps = Math.Clamp((int)(length / 10), 14, 22);
        Span<Vector3> forks = stackalloc Vector3[3];
        for (int arm = 0; arm < 3; arm++)
        {
            int sides = arm == 0 ? 8 : 5;
            float reach = arm == 0 ? 1 : rng.Range(.53f, .96f);
            float thickness = girth * (arm == 0 ? 1 : arm == 1 ? .41f : .29f);
            int count = (int)MathF.Ceiling(steps * reach);
            var umber = arm == 0 ? new Vector4(.23f,.108f,.046f,1) : new Vector4(.38f,.19f,.059f,1);
            for (int j = 0; j <= count; j++)
            {
                float progress = j / (float)count;
                float t = progress * reach;
                float wave = phase + t * angle;
                float taper = MathF.Pow(1 - progress, .74f);
                float orbit = arm == 0 ? 0 : girth * MathF.Min(1, t * 6) * (1 - t * .57f);
                float twist = t * (arm == 1 ? 15 : 19) + phase + arm * 2.6f;
                float sway = (.74f * MathF.Sin(wave) + .19f * MathF.Cos(wave * 1.65f)) * MathF.Sqrt(t);
                float x = span * sway + orbit * MathF.Sin(twist);
                float y = 12.8f + MathF.Sin(wave * 1.61f) * 1.5f + orbit * MathF.Cos(twist);
                float radius = thickness * (.024f + .93f * taper) * (.95f + .05f * MathF.Cos(wave * 2));
                y = Math.Clamp(y, radius + .2f, 26 - radius);
                var centre = root + r * x + f * (y - depth) - u * (length * t);
                if (arm == 0)
                {
                    if (j == steps / 4) forks[0] = centre;
                    if (j == steps / 2) forks[1] = centre;
                    if (j == steps * 2 / 3) forks[2] = centre;
                }
                int cap = j == 0 ? GrowthPoint(mesh, root, u, umber, BarkUvOffset + .5f, 0) : -1;
                for (int k = 0; k <= sides; k++)
                {
                    float tex = k / (float)sides;
                    float theta = (k % sides) * MathF.Tau / sides + t * 3.8f;
                    var n = r * MathF.Cos(theta) + f * MathF.Sin(theta);
                    float ridge = .84f + .16f * MathF.Cos(theta * 3 - wave * .72f);
                    var color = Vector4.Lerp(umber * new Vector4(.38f,.31f,.29f,1), umber, (ridge - .68f) * 3);
                    int index = GrowthPoint(mesh, centre + n * (radius * ridge), n,
                        color, BarkUvOffset + tex, progress);
                    if (j == 0 && k > 0) GrowthFace(mesh, cap, index - 1, index);
                    if (j != 0 && k != 0)
                        GrowthQuad(mesh, index - sides - 2, index - sides - 1, index, index - 1);
                }
            }
        }
        // A few small epiphytes interrupt the bare wood. Anchor them to
        // actual rings of the trunk so they follow the same changing curve.
        for (int j = 0; j < forks.Length; j++)
        {
            if (j > 0 && rng.NextFloat() > .68f) continue;
            var p = forks[j];
            float space = margin - MathF.Abs(Vector3.Dot(p - root, r));
            float scale = Math.Min(1, Math.Min(space / 19, length / 66));
            var green = new Vector4(.035f, .27f, .057f, 1);
            AddShootTip(mesh, p, r, f, u, green, scale, .39f, false, ref rng);
            AddShootTip(mesh, p, -r, f, u, green, scale, .33f, false, ref rng);
        }
    }

    // Broad, pleated outer blades break over the lip below the smaller heart
    // leaves. They curl forward first, then trail down into the shaded skirt.
    private static void AddDrapedFronds(DecorMeshData mesh, Vector3 root, Vector3 r, Vector3 f, Vector3 u,
        float margin, float height, float weight, ref DecorRng rng)
    {
        int count = weight > .65f ? 4 : 2;
        for (int j = 0; j < count; j++)
        {
            float side = (j % 2 == 0 ? 1 : -1) * rng.Range(.54f, 1);
            float reach = MathF.Min(margin * .65f, rng.Range(16, 35)) * side;
            float fall = MathF.Min(height * .78f, rng.Range(21, 39) * (.83f + .75f * weight));
            float width = MathF.Min(margin * .31f, rng.Range(7, 12));
            float fold = rng.Range(-.63f, .63f);
            var color = Vector4.Lerp(new(.008f,.078f,.036f,1), new(.091f,.39f,.025f,1), rng.NextFloat());
            for (int k = 0; k <= 4; k++)
            {
                float t = k / 4f;
                float curl = MathF.Sin(t * 2.47f);
                float w = width * (k == 4 ? .032f : .22f + .78f * MathF.Sin(t * MathF.PI));
                var centre = root + r * (reach * t) + f * (curl * 9) - u * (fall * t * t);
                var n = SafeNormalize(f + u * (1.35f - t * 2) + r * fold, f);
                var dark = color * new Vector4(.43f,.67f,.56f,1);
                var rib = Vector4.Lerp(color, new(.33f,.56f,.047f,1), .22f);
                for (int m = -1; m <= 1; m++)
                {
                    var pos = centre + r * (m * w) + f * (w * (fold * m * .45f - Math.Abs(m) * .24f));
                    int index = GrowthPoint(mesh, pos, n + r * (.43f * m),
                        m == 0 ? rib : dark, LeafUvOffset + t, .5f + m * .5f);
                    if (k > 0 && m > -1) GrowthQuad(mesh, index - 4, index - 3, index, index - 1);
                }
            }
        }
    }
}
