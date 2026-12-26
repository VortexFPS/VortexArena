using System.Numerics;
using VortexArena.Formats.Iqm;

namespace VortexArena.Formats.Forge;

/// <summary>The small things worn with everyday clothes, swept as faceted sections in bind space. Each follows its
/// physical mounting point. The gear of an outfit is sculpted instead: see <see cref="ForgeKit.Extras"/>.</summary>
internal static class ForgeGear
{
    public static void Attach(
        List<ForgeLayer> layers,
        ForgeDesign d,
        IqmData rig
    )
    {
        if (!d.Human)
            return;
        var joint = rig
            .Joints.Select((j, i) => (j.Name, i))
            .ToDictionary(x => x.Name, x => (byte)x.i);
        void Sweep(
            string slot,
            string bone,
            string paint,
            Vector3 a,
            Vector3 b,
            float width,
            float depth,
            float end = 1,
            int sides = 10
        )
        {
            Vector3 axis = Vector3.Normalize(b - a);
            Vector3 right = Vector3.Normalize(
                Vector3.Cross(Math.Abs(axis.Y) < .95f ? Vector3.UnitY : Vector3.UnitZ, axis)
            );
            Vector3 front = Vector3.Cross(axis, right);
            var points = new List<Vector3>();
            var uv = new List<Vector2>();
            var faces = new List<int>();
            float[] stations = [0, 0, .06f, .94f, 1, 1],
                bevel = [0, .84f, 1, 1, .84f, 0];
            for (int r = 0; r < stations.Length; r++)
            {
                float t = stations[r],
                    k = (1 + (end - 1) * t) * bevel[r];
                for (int i = 0; i <= sides; i++)
                {
                    float angle = (i + .5f) * MathF.Tau / sides;
                    points.Add(
                        Vector3.Lerp(a, b, t)
                            + k
                                * (
                                    width * MathF.Cos(angle) * right
                                    + depth * MathF.Sin(angle) * front
                                )
                    );
                    uv.Add(new((float)i / sides, t));
                    if (i == sides || r == 0)
                        continue;
                    int p = points.Count - 1,
                        q = p - sides - 1;
                    if (r != 1)
                        faces.AddRange([q, q + 1, p]);
                    if (r != stations.Length - 1)
                        faces.AddRange([q + 1, p + 1, p]);
                }
            }
            byte[] ids = new byte[points.Count * 4],
                w = new byte[ids.Length];
            for (int i = 0; i < ids.Length; i += 4)
            {
                ids[i] = joint[bone];
                w[i] = 255;
            }
            layers.Add(
                new(slot, paint, new(points.ToArray(), uv.ToArray(), ids, w, faces.ToArray()))
            );
        }

        const string back = "spine4",
            metal = "alloy",
            light = "light";
        float chest = -4.3f;
        if (d.Pick("Badge") != "")
        {
            // Fit the pin to the front of the dressed chest, including thick lapels.
            foreach (var layer in layers)
                if (layer.Slot is "Top" or "Suit" or "Under top")
                    foreach (var v in layer.Part.Points)
                        if (Math.Abs(v.X) < 2.4f && Math.Abs(v.Z - 23) < 2.1f)
                            chest = Math.Min(chest, Math.Max(-7, v.Y - .15f));
            Sweep(
                "Badge",
                back,
                metal,
                new(0, chest + .7f, 23),
                new(0, chest - .4f, 23),
                1.85f,
                1.85f,
                .86f,
                6
            );
            float depth = chest - .5f;
            void Stroke(float x1, float z1, float x2, float z2) =>
                Sweep(
                    "Badge",
                    back,
                    light,
                    new(x1, depth, 23 + z1),
                    new(x2, depth, 23 + z2),
                    .18f,
                    .16f,
                    1,
                    6
                );
            switch (d.Pick("Badge"))
            {
                case "Rescue":
                    Stroke(-1, 0, 1, 0);
                    Stroke(0, -1, 0, 1);
                    break;
                case "Warden":
                    Stroke(-.9f, .7f, 0, -.8f);
                    Stroke(0, -.8f, .9f, .7f);
                    Stroke(-.9f, .7f, .9f, .7f);
                    break;
                case "Pulsar":
                    Stroke(0, -1.25f, 0, 1.25f);
                    Stroke(-1, 0, 1, 0);
                    Stroke(-.6f, -.6f, .6f, .6f);
                    Stroke(-.6f, .6f, .6f, -.6f);
                    break;
                case "Arrow":
                    Stroke(-1, 0, 0, 1);
                    Stroke(0, 1, 1, 0);
                    Stroke(0, -1, 0, .9f);
                    break;
                case "Crown":
                    Stroke(-1, .6f, -.55f, -.6f);
                    Stroke(-.55f, -.6f, 0, .4f);
                    Stroke(0, .4f, .55f, -.6f);
                    Stroke(.55f, -.6f, 1, .6f);
                    break;
                case "Twin bars":
                    Stroke(-.85f, -.7f, -.12f, .7f);
                    Stroke(.12f, -.7f, .85f, .7f);
                    break;
                default:
                    Sweep(
                        "Badge",
                        back,
                        light,
                        new(0, chest - .4f, 23),
                        new(0, chest - .54f, 23),
                        1.1f,
                        1.1f,
                        1,
                        3
                    );
                    break;
            }
        }
        if (d.Pick("Neck") != "")
            Sweep(
                "Neck",
                "neck",
                metal,
                new(0, .95f, 29.2f),
                d.Pick("Neck") == "Choker" ? new(0, .55f, 30.1f) : new(0, .25f, 30.8f),
                2.85f,
                2.75f,
                .92f,
                20
            );
        foreach (int s in new[] { -1, 1 })
        {
            string side = s > 0 ? "_L" : "_R",
                fore = "forearm" + side,
                shin = "lowerleg" + side;
            if (d.Pick("Earrings") != "")
            {
                float z = d.Pick("Earrings") == "Hoops" ? 31.9f : 32.9f;
                Sweep(
                    "Earrings",
                    "head",
                    light,
                    new(s * 2.98f, -.2f, z),
                    new(s * 2.92f, -.2f, 33.4f),
                    .2f,
                    .2f
                );
            }
            bool Cyber(string slot) =>
                d.Pick(slot) == "Both" || d.Pick(slot) == (s > 0 ? "Left" : "Right");
            if (Cyber("Cyber arm"))
                for (int i = 0; i < 4; i++)
                {
                    Vector3 a = new(s * (18.3f + 2.3f * i), -.45f - i * .2f, 25.3f - i * .14f);
                    Sweep(
                        "Cyber arm",
                        fore,
                        metal,
                        a,
                        a + new Vector3(s * 2.5f, -.2f, -.15f),
                        2.55f - i * .24f,
                        2.55f - i * .22f,
                        .86f
                    );
                }
            if (d.Pick("Wrist") != "")
            {
                const float r = 1.55f;
                Vector3 a = new(24.9f * s, -.8f, 25),
                    b = new(27.4f * s, -1.3f, 24.75f);
                Sweep(
                    "Wrist",
                    fore,
                    metal,
                    d.Pick("Wrist") == "Band" ? Vector3.Lerp(a, b, .53f) : a,
                    b,
                    r,
                    r,
                    .9f
                );
                Sweep(
                    "Wrist",
                    fore,
                    light,
                    Vector3.Lerp(a, b, .76f),
                    Vector3.Lerp(a, b, .87f),
                    r,
                    r
                );
            }
            if (Cyber("Cyber legs"))
                for (int i = 0; i < 4; i++)
                {
                    Vector3 a = new(s * (6.1f + i * .53f), 1.8f + i * .38f, -9.2f - 3.3f * i);
                    Sweep(
                        "Cyber legs",
                        shin,
                        metal,
                        a,
                        a + new Vector3(s * .56f, .4f, -3.5f),
                        3.2f - i * .3f,
                        3.4f - i * .3f,
                        .89f
                    );
                }
            if (d.Pick("Knee pads") != "")
                Sweep(
                    "Knee pads",
                    shin,
                    metal,
                    new(6 * s, -.2f, -10.4f),
                    new(5.6f * s, -1, -6.4f),
                    2.5f,
                    1.9f,
                    1.1f,
                    d.Pick("Knee pads") == "Steel" ? 6 : 12
                );
        }
    }
}
