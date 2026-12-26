using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    /// <summary>Names that a theme may give for its lamps: those of the built-in themes, and three that belong to no theme.</summary>
    public static IReadOnlyList<string> LampStyles { get; } = [.. CrestThemes, "silk_lantern", "chandelier", "sputnik"];

    private sealed partial class LampBuilder
    {
        private static readonly Vector4 RedLacquer = new(.36f, .035f, .022f, .75f);

        // Round lanterns of oiled silk with gilt caps and a tassel. A hall gets a tree of five.
        public void Silk(bool grand, float drop)
        {
            Rose(Gilt, 6);
            if (!grand) { SilkLantern(P(0, 0, drop + 6), P(0, 0, 3), 15.5f); return; }
            float hub = drop + 10;
            Rod(P(0, 0, 3), P(0, 0, hub), 1.3f, RedLacquer, 6);
            Turned(P(0, 0, hub), 8, Gilt, false, new(-4, 1.6f), new(-2, 4.4f), new(1, 4.4f), new(4, 2), new(7, .3f));
            SilkLantern(P(0, 0, hub + 12), P(0, 0, hub), 19);
            for (int i = 0; i < 4; i++)
            {
                var (px, py) = Turn(i, 4, 1, .5f);
                // An arm that rises to its end like the corner of a roof.
                Vector3 last = P(0, 0, hub);
                for (int k = 1; k <= 4; k++)
                {
                    float t = k / 4f;
                    var point = P(px * 32 * t, py * 32 * t, hub + 3 * MathF.Sin(t * MathF.PI) - 7 * t * t);
                    Rod(last, point, 1.2f - .3f * t, RedLacquer, 6);
                    last = point;
                }
                Turned(P(px * 32, py * 32, hub - 7), 6, Gilt, false, new(-2.6f, .4f), new(-1, 2), new(1, 2), new(2.4f, .6f));
                SilkLantern(P(px * 32, py * 32, hub + 2), P(px * 32, py * 32, hub - 6), 9.6f);
            }
        }

        private void SilkLantern(Vector3 at, Vector3 from, float r)
        {
            Rod(from, at, .5f, Gilt);
            float h = r * 1.5f, cap = r * .16f;
            Turned(at, 12, Gilt, false, new(-1, r * .16f), new(0, r * .46f), new(cap, r * .46f));
            const int bands = 6;
            Vector2 Profile(float t) => new(cap + t * h, r * (.44f + .56f * MathF.Pow(MathF.Sin(MathF.PI * (.04f + t * .92f)), .7f)));
            for (int i = 0; i < bands; i++) Turned(at, 16, LampGlass, true, Profile(i / (float)bands), Profile((i + 1) / (float)bands));
            // The ribs run from cap to cap.
            for (int i = 0; i < 8; i++)
            {
                var (px, py) = Turn(i, 8, 1);
                Vector3 last = default;
                for (int k = 0; k <= bands; k++)
                {
                    var v = Profile(k / (float)bands);
                    var point = at + (X(px, py) * (v.Y + .15f) + Down * v.X) * Scale;
                    if (k > 0) Rod(last, point, .38f, RedLacquer, 3);
                    last = point;
                }
            }
            float foot = cap + h;
            Turned(at, 12, Gilt, false, new(foot, r * .46f), new(foot + cap, r * .46f), new(foot + cap + 1, r * .16f), new(foot + cap + r * .22f, r * .13f));
            Turned(at, 8, RedLacquer, true, new(foot + cap + r * .22f, r * .15f), new(foot + cap + r * .34f, r * .2f), new(foot + cap + r * .95f, r * .14f));
        }

        // Candle arms in two tiers with strings of cut glass between them.
        public void Chandelier(bool grand, float drop)
        {
            float r = grand ? 40 : 16.5f, k = grand ? 1.8f : 1, hub = drop + 6, z = hub + (grand ? 32 : 17);
            int arms = grand ? 10 : 6;
            Rose(Gilt, 7);
            Rod(P(0, 0, 3), P(0, 0, hub), .8f, Gilt, 6);
            Turned(P(0, 0, hub), 10, Gilt, false, new(-2, .8f), new(0, 3.2f * k), new(3 * k, 3.6f * k), new(4 * k, 1.5f * k), new(8 * k, 1.1f * k), new(10 * k, 2.6f * k), new(13 * k, 2.8f * k), new(15 * k, 1.2f * k));
            Turned(P(0, 0, z), 12, Gilt, false, new(-3 * k, 1.4f * k), new(-k, 4.4f * k), new(2 * k, 4.4f * k), new(4 * k, 2 * k), new(7 * k, .5f));
            Arms(z, r, arms, 3 * k, .0f);
            if (grand) Arms(z - 15, r * .56f, 5, 4.4f, .5f);
            // Swags of beads hang from the crown to the arms, and drops under every arm.
            for (int i = 0; i < arms; i++)
            {
                var (px, py) = Turn(i, arms, r);
                Vector3 from = P(px * .08f, py * .08f, hub + 3 * k), to = P(px * .93f, py * .93f, z - 2.4f * k);
                const int beads = 7;
                for (int b = 1; b < beads; b++)
                {
                    float t = b / (float)beads;
                    var at = Vector3.Lerp(from, to, t) + Down * (MathF.Sin(t * MathF.PI) * r * .13f * Scale);
                    Turned(at, 4, LampGlass, false, new(-.85f * k, .05f), new(0, .75f * k), new(.85f * k, .05f));
                }
                Turned(P(px * .72f, py * .72f, z + 1.8f * k), 4, LampGlass, false, new(0, .1f), new(1.6f * k, 1.2f * k), new(4.6f * k, .1f));
            }
            Turned(P(0, 0, z + 6 * k), 6, LampGlass, false, new(0, .4f), new(2.6f * k, 2.5f * k), new(7.6f * k, .1f));

            void Arms(float at, float reach, int n, float cup, float phase)
            {
                for (int i = 0; i < n; i++)
                {
                    var (px, py) = Turn(i, n, 1, phase);
                    Vector3 last = P(px * 2, py * 2, at);
                    for (int j = 1; j <= 6; j++)
                    {
                        // Down, out and up again.
                        float t = j / 6f, d = 5 * k * MathF.Sin(t * 4.1f) * (1 - t * .25f);
                        var point = P(px * (2 + (reach - 2) * t), py * (2 + (reach - 2) * t), at + d);
                        Rod(last, point, .62f * MathF.Sqrt(k), Gilt, 4);
                        last = point;
                    }
                    Turned(last, 8, Gilt, false, new(-1.4f * k, cup * .9f), new(-.7f * k, cup * .9f), new(.5f * k, cup * .3f));
                    Turned(last, 6, Wax, false, new(-6 * k, .62f * k), new(-1.4f * k, .75f * k));
                    Turned(last, 6, LampGlass, true, new(-10.4f * k, .05f), new(-8 * k, .85f * k), new(-6.6f * k, .95f * k), new(-6 * k, .4f * k));
                }
            }
        }

        // Rods with a small globe at every end, thrown out of one ball.
        public void Sputnik(bool grand, float drop)
        {
            float r = grand ? 40 : 17.5f, k = grand ? 1.7f : 1, z = drop + (grand ? 34 : 17);
            var brass = new Vector4(.62f, .40f, .15f, 1);
            Rose(brass);
            Rod(P(0, 0, 3), P(0, 0, z - 4 * k), 1.1f, brass, 6);
            Ball(P(0, 0, z), 4.6f * k, brass, 12);
            int n = grand ? 26 : 14;
            for (int i = 0; i < n; i++)
            {
                // Points set out evenly on a sphere. The one that would run up the rod is left out.
                float h = 1 - (i + .5f) * 2 / n;
                if (h < -.86f) continue;
                float flat = MathF.Sqrt(1 - h * h), a = i * 2.399963f, reach = r * (i % 3 == 0 ? .74f : 1);
                var d = X(MathF.Cos(a) * flat, MathF.Sin(a) * flat) + Down * (h * .8f);
                Vector3 c = P(0, 0, z), tip = c + d * (reach - 3) * Scale;
                Rod(c, tip, .5f * MathF.Sqrt(k), brass, 4);
                Ball(tip, (i % 3 == 0 ? 1.7f : 2.4f) * k, LampGlass, 8);
                Ball(c + d * (reach - 3 - 3.1f * k) * Scale, .95f * k, brass, 6);
            }
        }

        private void Ball(Vector3 at, float r, Vector4 colour, int sides)
        {
            var ring = new Vector2[6];
            for (int i = 0; i < ring.Length; i++) { float a = -MathF.PI * .5f + MathF.PI * i / (ring.Length - 1); ring[i] = new(r * MathF.Sin(a), Math.Max(.02f, r * MathF.Cos(a))); }
            Turned(at, sides, colour, true, ring);
        }
    }
}
