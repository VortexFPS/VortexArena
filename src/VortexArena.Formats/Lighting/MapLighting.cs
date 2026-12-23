using System.Globalization;
using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Formats.Lighting;

public enum LightingPath { Legacy, Q3Map2, Enhanced }

/// <summary>One undoable worldspawn field, included in document hashes and network edits.
/// Missing or unrecognized settings preserve existing maps and editor lighting controls, except on a map
/// whose decoration theme replaces its lights: those lights only exist in the traced path.</summary>
public readonly record struct MapLighting(LightingPath Path, int Luxel, int Rays, int Lights, int Shadows, int Quality = 1)
{
    // 0 Fast, 1 Balanced, 2 High. The live shadow count is independent of bake quality.
    public int AreaSamples => Rays == 0 ? 1 : Quality switch { 0 => 1, 1 => 4, _ => 8 };
    public const string Key = "_vx_lighting";
    public const string Usage = "q3map2 [spacing] | enhanced [spacing [rays [lights [shadows [quality 0..2]]]]] | legacy";
    public static MapLighting Read(VmapDocument? doc)
    {
        if (TryParse(doc?.Worldspawn()?.Fields.GetValueOrDefault(Key), out var result)) return result;
        if (doc is null || !ThemeLit(doc)) return default;
        TryParse("enhanced", out result);
        return result;
    }

    /// <summary>A decoration theme that brings its own lights, on a map nobody chose a lighting path for.</summary>
    private static bool ThemeLit(VmapDocument doc)
        => doc.Worldspawn() is not null && doc.Decor is { HasActiveRecipe: true, Recipe: { KeepCustomLights: false } recipe } &&
            !recipe.ThemeId.Trim().Equals("none", StringComparison.OrdinalIgnoreCase);

    /// <summary>The value to show or compare, in the form <see cref="TryParse"/> takes.</summary>
    public override string ToString() => Path switch
    {
        LightingPath.Legacy => "legacy",
        LightingPath.Q3Map2 => FormattableString.Invariant($"q3map2 {Luxel}"),
        _ => FormattableString.Invariant($"enhanced {Luxel} {Rays} {Lights} {Shadows} {Quality}"),
    };

    public static bool TryParse(string? text, out MapLighting result)
    {
        result = default;
        var args = (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (args.Length == 0) return false;
        if (args[0] == "legacy") return args.Length == 1;
        bool enhanced = args[0] == "enhanced";
        if (!enhanced && args[0] != "q3map2" || args.Length > (enhanced ? 6 : 2)) return false;
        Span<int> values = [enhanced ? 24 : 8, enhanced ? 8 : 0, enhanced ? 6 : 0, enhanced ? 2 : 0, 1];
        for (int i = 1; i < args.Length; i++)
            if (!int.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out values[i - 1])) return false;
        if (values[0] is < 4 or > 128 || values[1] > 32 || values[2] > 24 || values[3] > 8 || values[4] > 2) return false;
        result = new(enhanced ? LightingPath.Enhanced : LightingPath.Q3Map2,
            values[0], values[1], values[2], Math.Min(values[2], values[3]), values[4]);
        return true;
    }
}

/// <summary>NetRadiant c00084bc, light.c CreateEntityLights and LightContributionToSample.
/// Independent native direct solver for the Xonotic profile. Shader emitters, styles,
/// surface filtering and radiosity need the offline compiler for reference output.</summary>
public readonly record struct MapEmitter(Vector3 Origin, Vector3 Color, float Photons,
    float AngleScale = 1, float ExtraDistance = 0, float LinearFade = 0,
    Vector3 SpotAxis = default, float Cone = 0)
{
    // The live rig creates omni lights only. Keep spot cones and subtractive
    // sources entirely in the bake, with no live omnidirectional spill.
    public bool LiveOmni => Cone == 0 && Color.X >= 0 && Color.Y >= 0 && Color.Z >= 0;

    public static float Linear(float c) => c <= .04045f ? c / 12.92f : MathF.Pow((c + .055f) / 1.055f, 2.4f);
    public static float Srgb(float c) => c <= .0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1 / 2.4f) - .055f;

    public static IEnumerable<MapEmitter> Read(VmapDocument doc)
    {
        foreach (var e in doc.Entities)
        {
            if (!e.ClassName.Equals("light", StringComparison.OrdinalIgnoreCase)) continue;
            float Number(string key, float fallback = 0)
                => float.TryParse(e.Fields.GetValueOrDefault(key), NumberStyles.Float, CultureInfo.InvariantCulture,
                    out float f) && float.IsFinite(f) && f != 0 ? f : fallback;
            int flags = (int)Number("spawnflags");
            float intensity = Number("_light", Number("light", 300)) * Number("scale", 1);
            var color = Vector3.One;
            if (VmapEntity.TryParseVector(e.Fields.GetValueOrDefault("_color"), out var rgb))
            {
                color = new(Linear(rgb.X), Linear(rgb.Y), Linear(rgb.Z));
                float peak = Math.Max(color.X, Math.Max(color.Y, color.Z));
                if (peak > 0 && (flags & 32) == 0) color /= peak;
            }
            var origin = e.Origin();
            Vector3 axis = default;
            float cone = 0;
            if (e.Fields.TryGetValue("target", out var name) && name.Length > 0 &&
                doc.Entities.Find(t => t.Fields.GetValueOrDefault("targetname") == name) is { } target)
            {
                var delta = target.Origin() - origin;
                if (delta.LengthSquared() > .001f)
                {
                    axis = Vector3.Normalize(delta);
                    cone = (Number("radius", 64) + 16) / delta.Length();
                }
            }
            bool linear = cone == 0 && (flags & 1) != 0;
            if (intensity < 0 || (flags & 12) != 0) color = -color;
            yield return new(origin, color, Math.Abs(intensity) * 7500,
                Number("_anglescale", (flags & 3) == 0 || cone > 0 ? 1 : 0), Number("_extradist"),
                linear ? Number("fade", 1) : 0, axis, cone);
        }
    }

    public Vector3 Sample(Vector3 p, Vector3 normal, LightTrace trace, ref Vector3 direction, int samples = 1)
    {
        var delta = Origin - p;
        float d2 = delta.LengthSquared();
        if (d2 < .0001f || LinearFade == 0 && d2 >= Photons) return default;
        float distance = MathF.Sqrt(d2);
        var dir = delta / distance;
        float dot = Vector3.Dot(normal, dir);
        if (dot < 0) return default;
        float angle = AngleScale == 0 ? 1 : Math.Min(1, dot / AngleScale);
        float r2 = Math.Max(256, d2 + ExtraDistance * ExtraDistance);
        float energy = LinearFade == 0 ? Photons / r2 * angle
            : angle * Photons / 8000 - MathF.Sqrt(r2) * LinearFade;
        if (Cone > 0)
        {
            float axial = -Vector3.Dot(delta, SpotAxis);
            float edge = Cone * axial - (delta + axial * SpotAxis).Length();
            energy *= Math.Clamp(edge / 32, 0, 1);
        }
        if (energy <= 1) return default;
        energy *= trace.DiskVisibility(p, dir, distance, Math.Min(6f, distance * .1f), samples);
        direction += dir * energy;
        return Color * (energy / 255);
    }
}

/// <summary>Cosine-weighted diffuse gather. Each secondary ray samples the nearest
/// surface, then tests its own visibility to the sources. No radius-only light transfer.</summary>
public static class DiffuseGather
{
    public delegate Vector3 Incident(Vector3 point, Vector3 normal, int payload);

    // Precompute the cosine hemisphere once per budget. Reusing the local
    // directions avoids temporal noise and seams between adjacent coplanar runs.
    private static readonly Vector3[][] Directions = Enumerable.Range(0, 33).Select(BuildDirections).ToArray();

    private static Vector3[] BuildDirections(int rays)
    {
        var result = new Vector3[rays];
        for (int i = 0; i < rays; i++)
        {
            float r2 = (i + .5f) / rays;
            var (sin, cos) = MathF.SinCos(i * 2.39996323f);
            result[i] = new(cos * MathF.Sqrt(r2), sin * MathF.Sqrt(r2), MathF.Sqrt(1 - r2));
        }
        return result;
    }

    public static Vector3 Sample(LightTrace trace, Vector3 point, Vector3 normal, int rays,
        Incident reflected, out float visibility, Vector3 sky = default)
    {
        visibility = 1;
        if (rays <= 0) return default;
        Vector3 x = Vector3.Normalize(Vector3.Cross(normal, Math.Abs(normal.Z) < .9f ? Vector3.UnitZ : Vector3.UnitY));
        Vector3 y = Vector3.Cross(normal, x);
        Vector3 sum = default;
        float contact = 0;
        bool sampleSky = sky != Vector3.Zero;
        var directions = Directions[Math.Min(rays, Directions.Length - 1)];
        foreach (var local in directions)
        {
            Vector3 dir = normal * local.Z + x * local.X + y * local.Y;
            // Integrate an upper-hemisphere sky gradient over visible directions.
            // A distant ceiling can block sky even beyond the diffuse bounce limit.
            if (!trace.Trace(point, dir, sampleSky && dir.Z > 0 ? 16384 : 768, out var hit))
            {
                if (sampleSky && dir.Z > 0) sum += sky * (.25f + .75f * dir.Z);
                continue;
            }
            if (hit.Distance > 768) continue;
            float near = Math.Max(0, 1 - hit.Distance / 56);
            float room = Math.Max(0, 1 - hit.Distance / 224);
            contact += .78f * near * near + .22f * room;
            Vector3 secondary = point + dir * hit.Distance + hit.Normal * Math.Min(.35f, hit.Distance * .25f);
            sum += reflected(secondary, hit.Normal, hit.Payload);
        }
        visibility = 1 - .9f * contact / directions.Length;
        return sum / directions.Length;
    }
}
