using System.Numerics;
using VortexArena.Formats.Lighting;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>What the light bake measured before it evened out and rounded the light, kept so that the next bake can start from it.</summary>
/// <param name="Sources">Every lamp and glowing strip, and whether it shines in the scene as well as in the bake.</param>
internal sealed record DecorLightSamples(MapLighting Settings, HashSet<DecorLightSamples.Source> Sources, Dictionary<int, DecorLightSamples.Face> Faces)
{
    internal readonly record struct Source(Vector3 Position, Vector3 Color, float Intensity, float Radius, bool Live);

    /// <param name="Ambient">Visibility of the open air per texel, 0 to 255.</param>
    internal sealed record Face(DecorMaskFrame Frame, byte[] Ambient, (Vector3 Light, float Visible)[] Samples);
}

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
    /// <param name="before">An earlier bake of the same map. Surfaces without <see cref="DecorSolvedSurface.Probes"/> come from it.</param>
    /// <param name="near">With <paramref name="before"/>: the rooms to measure again. So are all surfaces in reach of a lamp that has changed.
    /// The others keep what they had, though the brightness of the whole map is balanced again.</param>
    internal static DecorLightSamples? BakeLighting(VmapDocument doc, DecorRecipeState recipe, DecorVariantSpec variant,
        IList<DecorSolvedSurface> surfaces, IReadOnlyList<DecorSolvedPiece> pieces,
        IReadOnlyList<DecorSolvedLight> lights, DecorFieldSampler fields,
        DecorLightSamples? before = null, IReadOnlySet<int>? near = null, Action<string>? progress = null)
    {
        var settings = MapLighting.Read(doc);
        if (settings.Path != LightingPath.Enhanced)
        {
            FinishLighting(surfaces, lights, fields);
            return null;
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
                .Concat(DecorRoomLight.Spill(pieces)).Concat(DecorRoomLight.Strips(pieces)).ToArray();
        var nearby = new Dictionary<(int, int, int), List<DecorSolvedLight>>();
        static (int X, int Y, int Z) Cell(Vector3 p, float size)
            => ((int)MathF.Floor(p.X / size), (int)MathF.Floor(p.Y / size), (int)MathF.Floor(p.Z / size));
        const float Reach = 256;
        foreach (var light in sources)
        {
            var lo = Cell(light.Position - new Vector3(light.Radius), Reach);
            var hi = Cell(light.Position + new Vector3(light.Radius), Reach);
            for (int x = lo.X; x <= hi.X; x++)
            for (int y = lo.Y; y <= hi.Y; y++)
            for (int z = lo.Z; z <= hi.Z; z++)
            {
                if (!nearby.TryGetValue((x, y, z), out var list)) nearby[(x, y, z)] = list = [];
                list.Add(light);
            }
        }
        var authored = recipe.KeepCustomLights ? MapEmitter.Read(doc).ToArray() : [];
        var trace = new LightTrace(LightTrace.World(doc).Concat(Props()));
        Vector3 sun = config.SunDirectionToSunQuake;
        // A map that keeps its own lights still gets the light of a procedural sky, and all of it goes in the bake.
        bool skyLit = SkyBake.Of(doc) != null;
        bool daylight = config.HasSun && (skyLit || !recipe.KeepCustomLights);
        var sky = daylight || skyLit ? variant.AmbientColor * .65f : Vector3.Zero;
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
            if (nearby.TryGetValue(Cell(p, Reach), out var lamps)) foreach (var light in lamps)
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
        var results = new (Vector3 Light, float Visible)[surfaces.Count][];
        var frames = surfaces.Select(s => s.Probes ?? before?.Faces.GetValueOrDefault(s.SurfaceRunId)?.Frame).ToArray();
        // A lamp that begins or stops to shine in the scene leaves a different share for the bake.
        var shining = sources.Select(l => new DecorLightSamples.Source(l.Position, l.Color, l.Intensity, l.Radius, live.Contains(l.LightId))).ToHashSet();
        var changed = before == null ? [] : shining.Except(before.Sources).Concat(before.Sources.Except(shining)).ToArray();
        bool Stale(DecorSolvedSurface surface, InterpretedSurfaceRun run) => near?.Contains(surface.RoomId) == true || Array.Exists(changed, l =>
            Vector3.DistanceSquared(l.Position, Vector3.Clamp(l.Position, run.BoundsMin, run.BoundsMax)) < l.Radius * l.Radius);
        int finished = 0;
        Parallel.For(0, surfaces.Count, index =>
        {
            Measure(index);
            if (progress != null)
            {
                // Multiple workers finish out of order. Serialize only the short publication.
                lock (results)
                {
                    finished++;
                    if (finished % Math.Max(1, surfaces.Count / 100) == 0)
                        progress($"Baking light · {100 * finished / surfaces.Count}%");
                }
            }
        });
        progress?.Invoke("Balancing light");

        void Measure(int index)
        {
            var surface = surfaces[index];
            if (frames[index] is not { } frame) return;
            if (surface.Probes == null && before!.Faces[surface.SurfaceRunId] is var kept && !Stale(surface, frame.Run))
            {
                results[index] = kept.Samples;
                return;
            }
            var patch = Patch(frame);
            int size = surface.MaskRes;
            var result = results[index] = new (Vector3, float)[frame._samples.Length];
            for (int i = 0; i < result.Length; i++)
            {
                if (frame.Hidden(i)) continue;
                var (p, normal) = frame._samples[i];
                if (patch != null)
                    p = ShadowSample(patch, (i%size+.5f)/size, (i/size+.5f)/size);
                p += normal * .4f;
                var direct = Direct(p, normal, true);
                if (settings.Shadows == 0 || recipe.KeepCustomLights) direct += Sunlight(p, normal, settings.AreaSamples);
                var bounce = DiffuseGather.Sample(trace, p, normal, settings.Rays, reflect, out float visibility, sky);
                result[i] = (direct + bounce, visibility);
            }
        }
        VmapPatch? Patch(DecorMaskFrame frame) => frame.Run.IsPatch ? fields.Patches.GetValueOrDefault(frame.Run.SourceFaces[0].FaceIndex) : null;

        // One bounce leaves the far side of a room black. The light that is still under way after it has lost its
        // direction: spread it evenly around where it falls, inside the same room, and dim it in tight corners.
        const float Spread = 144;
        var pool = new Dictionary<(int Room, int X, int Y, int Z), Vector4>();
        for (int s = 0; s < surfaces.Count; s++)
        {
            if (results[s] is not { } result) continue;
            var frame = frames[s]!;
            float weight = MathF.Max(1, frame.Run.Area) / result.Length;
            for (int i = 0; i < result.Length; i++)
            {
                if (frame.Hidden(i)) continue;
                var c = Cell(frame._samples[i].Position + frame._samples[i].Normal * 24, Spread);
                var key = (surfaces[s].RoomId, c.X, c.Y, c.Z);
                pool[key] = pool.GetValueOrDefault(key) + new Vector4(result[i].Light, 1) * weight;
            }
        }
        for (int axis = 0; axis < 3; axis++)
            for (int pass = 0; pass < 2; pass++)
            {
                var next = new Dictionary<(int, int, int, int), Vector4>(pool.Count * 2);
                foreach (var (k, v) in pool)
                    for (int d = -1; d <= 1; d++)
                    {
                        var to = axis switch { 0 => (k.Room, k.X + d, k.Y, k.Z), 1 => (k.Room, k.X, k.Y + d, k.Z), _ => (k.Room, k.X, k.Y, k.Z + d) };
                        next[to] = next.GetValueOrDefault(to) + v * (d == 0 ? .5f : .25f);
                    }
                pool = next;
            }
        // It has met many surfaces, and has the mixed colour of the air more than that of one lamp. Shadows then
        // differ from lit walls in hue as well as in depth.
        var air = variant.AmbientColor / MathF.Max(.05f, Vector3.Dot(variant.AmbientColor, new(.2126f, .7152f, .0722f)));
        Vector3 Pool(int room, Vector3 p)
        {
            p = p / Spread - new Vector3(.5f);
            var (x, y, z) = Cell(p, 1);
            Vector3 f = p - new Vector3(x, y, z);
            Vector4 sum = default;
            for (int i = 0; i < 8; i++)
                if (pool.TryGetValue((room, x + (i & 1), y + (i >> 1 & 1), z + (i >> 2)), out var v))
                    sum += v * ((i & 1) == 0 ? 1 - f.X : f.X) * ((i & 2) == 0 ? 1 - f.Y : f.Y) * ((i & 4) == 0 ? 1 - f.Z : f.Z);
            if (sum.W <= 0) return default;
            var rgb = new Vector3(sum.X, sum.Y, sum.Z) / sum.W;
            return Vector3.Lerp(rgb, air * Vector3.Dot(rgb, new(.2126f, .7152f, .0722f)), .55f);
        }

        // A floor, a ceiling or a long wall can run on from one room into the next. The colour of the air changes gradually there.
        const float Passing = 224;
        var joins = new List<(int Room, Vector3 Min, Vector3 Max)>[surfaces.Count];
        foreach (var plane in Enumerable.Range(0, surfaces.Count).Where(i => results[i] != null).GroupBy(i =>
        {
            var n = frames[i]!.Run.Normal;
            return ((int)MathF.Round(n.X * 64), (int)MathF.Round(n.Y * 64), (int)MathF.Round(n.Z * 64), (int)MathF.Round(Vector3.Dot(n, frames[i]!.Run.BoundsMin) / 2));
        }))
        {
            var level = plane.ToArray();
            for (int a = 0; a < level.Length; a++)
                for (int b = a + 1; b < level.Length; b++)
                {
                    var (one, two) = (surfaces[level[a]], surfaces[level[b]]);
                    if (one.RoomId == two.RoomId) continue;
                    var (first, second) = (frames[level[a]]!.Run, frames[level[b]]!.Run);
                    var lo = Vector3.Max(first.BoundsMin, second.BoundsMin);
                    var hi = Vector3.Min(first.BoundsMax, second.BoundsMax);
                    if (lo.X > hi.X + 1 || lo.Y > hi.Y + 1 || lo.Z > hi.Z + 1) continue;
                    (joins[level[a]] ??= []).Add((two.RoomId, Vector3.Min(lo, hi), Vector3.Max(lo, hi)));
                    (joins[level[b]] ??= []).Add((one.RoomId, Vector3.Min(lo, hi), Vector3.Max(lo, hi)));
                }
        }
        Vector3 Fill(int surface, Vector3 p, Vector3 normal)
        {
            var at = p + normal * 24;
            var sum = Pool(surfaces[surface].RoomId, at);
            if (joins[surface] is not { } next) return sum;
            float total = 1;
            foreach (var (room, min, max) in next)
            {
                float near = 1 - Vector3.Distance(p, Vector3.Clamp(p, min, max)) / Passing;
                if (near <= 0) continue;
                sum += Pool(room, at) * (near * near);
                total += near * near;
            }
            return sum / total;
        }

        var faces = new Dictionary<int, DecorLightSamples.Face>(surfaces.Count);
        var final = new Vector4[]?[surfaces.Count];
        for (int s = 0; s < surfaces.Count; s++)
        {
            if (results[s] is not { } result) continue;
            var frame = frames[s]!;
            byte[] open;
            if (surfaces[s].Probes == null) open = before!.Faces[surfaces[s].SurfaceRunId].Ambient;
            else
            {
                open = new byte[result.Length];
                for (int i = 0; i < open.Length; i++) open[i] = frame.LightingRgba[i * 4 + 3];
            }
            faces[surfaces[s].SurfaceRunId] = new(frame, open, result);
            var lit = final[s] = new Vector4[result.Length];
            for (int i = 0; i < result.Length; i++)
            {
                var (light, visibility) = result[i];
                float ambient = open[i] / 255f;
                // Occlusion belongs to ambient light. The explicit source and bounce
                // segments already tested visibility. Keep their energy and hue.
                var rgb = light + Fill(s, frame._samples[i].Position, frame._samples[i].Normal) * (.38f * visibility);
                rgb /= Math.Max(1, Math.Max(rgb.X, Math.Max(rgb.Y, rgb.Z)));
                lit[i] = new(rgb, visibility * (.35f + .65f * ambient));
            }
        }
        Balance(frames, final);
        final = Weld(frames, final, (from, to) => fields.BlocksLight(from, Vector3.Normalize(to - from), Vector3.Distance(from, to)));
        for (int s = 0; s < surfaces.Count; s++)
        {
            if (final[s] is not { } lit) continue;
            // A surface of the earlier bake may be on show. Leave its picture alone and make another.
            var rgba = surfaces[s].Probes != null ? frames[s]!.LightingRgba : new byte[lit.Length * 4];
            for (int i = 0; i < lit.Length; i++)
                for (int c = 0; c < 4; c++)
                    rgba[i * 4 + c] = (byte)Math.Clamp(MathF.Round(255 * lit[i][c]), 0, 255);
            frames[s]!.Fill(rgba);
            if (surfaces[s].Probes == null && !rgba.AsSpan().SequenceEqual(surfaces[s].LightingRgba)) surfaces[s] = surfaces[s].Relit(rgba);
        }
        foreach (var surface in surfaces) if (surface.Probes != null) surface.Probes = null;
        return new(settings, shining, faces);
    }

    /// <summary>
    /// Evens out how bright the parts of a map are, the way an eye gets used to the room it is in. Lamps are placed
    /// by room size, so a small corridor ends up with several times the light of the hall beside it. The factor
    /// comes from a coarse grid over the whole map, not from rooms: it can only change slowly, and two surfaces that
    /// meet always get the same one. Light and shadow within a room keep their contrast.
    /// </summary>
    internal static void Balance(IReadOnlyList<DecorMaskFrame?> frames, IReadOnlyList<Vector4[]?> lights)
    {
        const float Cell = 384;
        static float Luma(Vector4 c) => .2126f * c.X + .7152f * c.Y + .0722f * c.Z;
        var grid = new Dictionary<(int X, int Y, int Z), Vector2>();
        Vector2 all = default;
        for (int s = 0; s < lights.Count; s++)
        {
            if (lights[s] is not { } lit) continue;
            var frame = frames[s]!;
            float weight = MathF.Max(1, frame.Run.Area) / lit.Length;
            for (int i = 0; i < lit.Length; i++)
            {
                if (frame.Hidden(i)) continue;
                var p = (frame._samples[i].Position + frame._samples[i].Normal * 48) / Cell;
                var key = ((int)MathF.Floor(p.X), (int)MathF.Floor(p.Y), (int)MathF.Floor(p.Z));
                var add = new Vector2(Luma(lit[i]), 1) * weight;
                grid[key] = grid.GetValueOrDefault(key) + add;
                all += add;
            }
        }
        if (all.Y <= 0) return;
        for (int axis = 0; axis < 3; axis++)
        {
            var next = new Dictionary<(int, int, int), Vector2>(grid.Count * 2);
            foreach (var (k, v) in grid)
                for (int d = -1; d <= 1; d++)
                {
                    var to = axis switch { 0 => (k.X + d, k.Y, k.Z), 1 => (k.X, k.Y + d, k.Z), _ => (k.X, k.Y, k.Z + d) };
                    next[to] = next.GetValueOrDefault(to) + v * (d == 0 ? .5f : .25f);
                }
            grid = next;
        }

        // A night scheme stays darker than a daylight one, but not so dark that its open halls are black.
        float target = .2f + .5f * all.X / all.Y;
        for (int s = 0; s < lights.Count; s++)
        {
            if (lights[s] is not { } lit) continue;
            var frame = frames[s]!;
            for (int i = 0; i < lit.Length; i++)
            {
                var p = (frame._samples[i].Position + frame._samples[i].Normal * 48) / Cell - new Vector3(.5f);
                var (x, y, z) = ((int)MathF.Floor(p.X), (int)MathF.Floor(p.Y), (int)MathF.Floor(p.Z));
                var f = p - new Vector3(x, y, z);
                Vector2 sum = default;
                for (int c = 0; c < 8; c++)
                    if (grid.TryGetValue((x + (c & 1), y + (c >> 1 & 1), z + (c >> 2)), out var v))
                        sum += v * ((c & 1) == 0 ? 1 - f.X : f.X) * ((c & 2) == 0 ? 1 - f.Y : f.Y) * ((c & 4) == 0 ? 1 - f.Z : f.Z);
                if (sum.Y <= 0) continue;
                float ratio = target / MathF.Max(.02f, sum.X / sum.Y);
                float gain = Math.Clamp(MathF.Pow(ratio, ratio < 1 ? .75f : .6f), .6f, 1.9f);
                var rgb = new Vector3(lit[i].X, lit[i].Y, lit[i].Z) * gain;
                // What is bright already does not get much brighter: a lamp's pool keeps its shape instead of becoming a white patch.
                float peak = Math.Max(rgb.X, Math.Max(rgb.Y, rgb.Z));
                if (gain > 1 && peak > .6f) rgb *= Math.Max(peak / gain, .6f + .4f * (1 - MathF.Exp((.6f - peak) / .4f))) / peak;
                lit[i] = new(rgb, lit[i].W);
            }
        }
    }
}
