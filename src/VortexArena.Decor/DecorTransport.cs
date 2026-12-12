using System.Numerics;
using VortexArena.Formats.Lighting;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

public sealed partial class DecorMaskFrame
{
    // Evaluate after fairness, so removed pieces cannot cast shadows. The same
    // deterministic budget selection is used by the renderer and by this bake.
    internal static void BakeLighting(VmapDocument doc, DecorRecipeState recipe, DecorVariantSpec variant,
        IReadOnlyList<DecorSolvedSurface> surfaces, IReadOnlyList<DecorSolvedPiece> pieces,
        IReadOnlyList<DecorSolvedLight> lights, DecorFieldSampler fields)
    {
        var settings = MapLighting.Read(doc);
        if (settings.Path == LightingPath.Legacy)
        {
            FinishLighting(surfaces, lights, fields);
            return;
        }

        bool enhanced = settings.Path == LightingPath.Enhanced;
        var config = DecorLightingPreviewConfig.Build(new() { EffectiveVariant = variant, Lights = lights },
            recipe.KeepCustomLights, settings.Lights);
        var live = config.DynamicPreviewLights.Take(settings.Shadows).Select(l => l.LightId).ToHashSet();
        var sources = lights.Where(l => l.SourceKind != DecorLightSourceKind.FairnessFill &&
            l.Intensity > 0 && l.Radius > 1 && !recipe.KeepCustomLights).ToArray();
        var authored = recipe.KeepCustomLights || !enhanced ? MapEmitter.Read(doc).ToArray() : [];
        var trace = new LightTrace(LightTrace.World(doc).Concat(Props()));
        Vector3 sun = config.SunDirectionToSunQuake;

        IEnumerable<LightTrace.Triangle> Props()
        {
            if (!enhanced) yield break;
            // Structural relief casts live shadows. Trace foreground props and
            // growth here as well to catch near-field contact under diffuse light.
            for (int i = 0; i < pieces.Count; i++)
            {
                var piece = pieces[i];
                if (piece.IsGlass || piece.EmitsLight ||
                    piece.LayerKind is not (DecorKitRuleKind.Prop or DecorKitRuleKind.FoliageCluster)) continue;
                var m = piece.Mesh;
                for (int k = 0; k < m.Indices.Count; k += 3)
                    yield return new(m.Vertices[m.Indices[k]], m.Vertices[m.Indices[k + 1]],
                        m.Vertices[m.Indices[k + 2]], i + 1);
            }
        }

        Vector3 Direct(Vector3 p, Vector3 normal, bool primary)
        {
            Vector3 rgb = default, direction = default;
            foreach (var e in authored) rgb += e.Sample(p, normal, trace, ref direction);
            // No room-id cutoff. Visibility decides whether a light reaches
            // around a doorway or across a seam in the interpreted layout.
            foreach (var light in sources)
            {
                Vector3 delta = light.Position - p;
                float d2 = delta.LengthSquared(), radius2 = light.Radius * light.Radius;
                if (d2 < .01f || d2 >= radius2 || Vector3.Dot(delta, normal) <= 0) continue;
                float distance = MathF.Sqrt(d2);
                var dir = delta / distance;
                if (trace.Blocked(p, dir, distance - .1f)) continue;
                float weight = light.Intensity * Vector3.Dot(normal, dir);
                if (enhanced)
                {
                    float fade = 1 - d2 / radius2;
                    weight *= fade * fade / (1 + 10 * d2 / radius2);
                    if (primary && live.Contains(light.LightId)) weight *= .65f;
                }
                else weight *= radius2 * 1.1f / (255 * Math.Max(256, d2));
                rgb += light.Color * weight;
            }
            return Vector3.Clamp(rgb, Vector3.Zero, Vector3.One);
        }

        Vector3 Reflect(Vector3 p, Vector3 n, int payload)
        {
            var incident = Direct(p, n, false);
            float cosine = Vector3.Dot(n, sun);
            if (!recipe.KeepCustomLights && config.HasSun && cosine > 0 && !trace.Blocked(p, sun, 16384))
                incident += variant.SunColor * (.57f * cosine);
            Vector3 albedo = payload == 0 ? new(.46f)
                : pieces[payload - 1].LayerKind == DecorKitRuleKind.FoliageCluster
                    ? new(.16f, .34f, .11f) : new(.32f);
            return incident * albedo;
        }

        DiffuseGather.Incident reflect = Reflect;
        Parallel.ForEach(surfaces, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, surface =>
        {
            if (surface.Probes is not { } frame) return;
            surface.Probes = null;
            for (int i = 0; i < frame._samples.Length; i++)
            {
                var (p, normal) = frame._samples[i];
                p += normal * (enhanced ? .4f : 1);
                var direct = Direct(p, normal, true);
                var bounce = DiffuseGather.Sample(trace, p, normal, settings.Rays, reflect, out float visibility);
                int k = i * 4;
                float ambient = frame.LightingRgba[k + 3] / 255f;
                frame.LightingRgba[k + 3] = (byte)MathF.Round(255 * visibility * (.35f + .65f * ambient));
                var rgb = direct * (.78f + .22f * visibility) + bounce;
                for (int c = 0; c < 3; c++)
                    frame.LightingRgba[k + c] = (byte)Math.Clamp(MathF.Round(255 * rgb[c]), 0, 255);
            }
        });
    }
}
