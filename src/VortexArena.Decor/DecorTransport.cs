using System.Numerics;
using VortexArena.Formats.Lighting;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

public sealed partial class DecorMaskFrame
{
    // Place the emitter-side sample on the actual shadow triangle. On
    // concave patches, the tessellated chord sits in front of the smooth
    // surface, sometimes by more than the ray bias. Reproduce the diagonal
    // split of VmapGeometryBuilder.TessellateBiquadratic, keeping its smooth
    // normal for the hemisphere. A larger global bias would leak at thin walls.
    internal static Vector3 ShadowSample(VmapPatch patch, float u, float v)
    {
        int nx = patch.Width / 2 * LightTrace.PatchSteps;
        int ny = patch.Height / 2 * LightTrace.PatchSteps;
        int i = Math.Min(nx-1, (int)(u*nx)), j = Math.Min(ny-1, (int)(v*ny));
        float s = u*nx-i, t = v*ny-j;
        Vector3 At(int x, int y) => SamplePatch(patch, x/(float)nx, y/(float)ny).Position;
        Vector3 b = At(i+1,j), c = At(i,j+1);
        return s+t <= 1
            ? At(i,j)*(1-s-t) + b*s + c*t
            : At(i+1,j+1)*(s+t-1) + b*(1-t) + c*(1-s);
    }

    // Evaluate after fairness, so removed pieces cannot cast shadows. The same
    // deterministic budget selection is used by the renderer and by this bake.
    internal static void BakeLighting(VmapDocument doc, DecorRecipeState recipe, DecorVariantSpec variant,
        IReadOnlyList<DecorSolvedSurface> surfaces, IReadOnlyList<DecorSolvedPiece> pieces,
        IReadOnlyList<DecorSolvedLight> lights, DecorFieldSampler fields)
    {
        var settings = MapLighting.Read(doc);
        if (settings.Path != LightingPath.Enhanced)
        {
            FinishLighting(surfaces, lights, fields);
            return;
        }

        var config = DecorLightingPreviewConfig.Build(new() { EffectiveVariant = variant, Lights = lights },
            recipe.KeepCustomLights, settings.Lights);
        var window = DecorRoomLight.Window(pieces, settings, config.DynamicPreviewLights.Count, recipe.KeepCustomLights);
        var taskLight = DecorRoomLight.Machinery(pieces, settings, config.DynamicPreviewLights.Count, recipe.KeepCustomLights);
        int slots = Math.Min(settings.Shadows, config.DynamicPreviewLights.Count)
            - (window.HasValue ? 1 : 0) - (taskLight.HasValue ? 1 : 0);
        var live = config.DynamicPreviewLights.Take(slots).Select(l => l.LightId).ToHashSet();
        var sources = recipe.KeepCustomLights ? [] :
            lights.Where(l => l.SourceKind != DecorLightSourceKind.FairnessFill && l.Intensity > 0 && l.Radius > 1)
                .Concat(DecorRoomLight.Spill(pieces)).ToArray();
        var authored = recipe.KeepCustomLights ? MapEmitter.Read(doc).ToArray() : [];
        var trace = new LightTrace(LightTrace.World(doc).Concat(Props()));
        Vector3 sun = config.SunDirectionToSunQuake;
        bool daylight = !recipe.KeepCustomLights && config.HasSun;
        var sky = daylight ? variant.AmbientColor * .65f : Vector3.Zero;
        // Match the direct sun to the live rig. When shadows are disabled,
        // bake its visibility instead of letting daylight disappear or leak indoors.
        Vector3 Sunlight(Vector3 p, Vector3 normal, int taps)
        {
            float cosine = Vector3.Dot(normal, sun);
            if (!daylight || cosine <= 0) return default;
            float visible = trace.DiskVisibility(p, sun, 16384, 76, taps);
            return variant.SunColor * (cosine * visible * .4f);
        }

        IEnumerable<LightTrace.Triangle> Props()
        {
            // High includes the architectural relief in the diffuse and
            // visibility bake as well as the live sun shadow map.
            for (int i = 0; i < pieces.Count; i++)
            {
                var piece = pieces[i];
                if (piece.IsGlass || piece.EmitsLight) continue;
                if (piece.LayerKind is not (DecorKitRuleKind.Prop or DecorKitRuleKind.FoliageCluster) &&
                    (settings.Quality < 2 || piece.LayerKind == DecorKitRuleKind.LightFixture)) continue;
                var m = piece.Mesh;
                for (int k = 0; k < m.Indices.Count; k += 3)
                    yield return new(m.Vertices[m.Indices[k]], m.Vertices[m.Indices[k + 1]],
                        m.Vertices[m.Indices[k + 2]], i + 1);
            }
        }

        Vector3 Direct(Vector3 p, Vector3 normal, bool primary)
        {
            Vector3 rgb = default, direction = default;
            foreach (var e in authored) rgb += e.Sample(p, normal, trace, ref direction, primary ? settings.AreaSamples : 1);
            // No room-id cutoff. Visibility decides whether a light reaches
            // around a doorway or across a seam in the interpreted layout.
            foreach (var light in sources)
            {
                Vector3 delta = light.Position - p;
                float d2 = delta.LengthSquared(), radius2 = light.Radius * light.Radius;
                if (d2 < .01f || d2 >= radius2 || Vector3.Dot(delta, normal) <= 0) continue;
                float distance = MathF.Sqrt(d2);
                var dir = delta / distance;
                float weight = light.Intensity * Vector3.Dot(normal, dir);
                float fade = 1 - d2 / radius2;
                weight *= fade * fade / (1 + 10 * d2 / radius2);
                if (weight < .001f) continue;
                int taps = primary && weight >= .012f ? settings.AreaSamples : 1;
                float radius = Math.Min(distance * .1f, Math.Clamp(light.Radius * .035f, 2, 10));
                weight *= trace.DiskVisibility(p, dir, distance, radius, taps);
                if (primary && live.Contains(light.LightId)) weight *= .65f;
                rgb += light.Color * weight;
            }
            return Vector3.Clamp(rgb, Vector3.Zero, Vector3.One);
        }

        Vector3 Reflect(Vector3 p, Vector3 n, int payload)
        {
            var incident = Direct(p, n, false) + Sunlight(p, n, 1);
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
            var patch = frame.Run.IsPatch ? fields.Patches.GetValueOrDefault(frame.Run.SourceFaces[0].FaceIndex) : null;
            int size = surface.MaskRes;
            for (int i = 0; i < frame._samples.Length; i++)
            {
                var (p, normal) = frame._samples[i];
                if (patch != null)
                    p = ShadowSample(patch, (i%size+.5f)/size, (i/size+.5f)/size);
                p += normal * .4f;
                var direct = Direct(p, normal, true);
                if (settings.Shadows == 0) direct += Sunlight(p, normal, settings.AreaSamples);
                var bounce = DiffuseGather.Sample(trace, p, normal, settings.Rays, reflect, out float visibility, sky);
                int k = i * 4;
                float ambient = frame.LightingRgba[k + 3] / 255f;
                frame.LightingRgba[k + 3] = (byte)MathF.Round(255 * visibility * (.35f + .65f * ambient));
                // Occlusion belongs to ambient light. The explicit source and bounce
                // segments already tested visibility. Keep their energy and hue.
                var rgb = direct + bounce;
                rgb /= Math.Max(1, Math.Max(rgb.X, Math.Max(rgb.Y, rgb.Z)));
                for (int c = 0; c < 3; c++)
                    frame.LightingRgba[k + c] = (byte)Math.Clamp(MathF.Round(255 * rgb[c]), 0, 255);
            }
        });
    }
}
