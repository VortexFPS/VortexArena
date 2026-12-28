using System.Numerics;
using VortexArena.Formats.Lighting;

namespace VortexArena.Decor;

public readonly record struct DecorWindowCast(Vector3 Origin, Vector3 Travel, float Radius, bool Foliage);

/// <summary>View-independent anchors for a static room capture and a stained light projection.
/// All positions are in map space. Nothing depends on the player or on a review camera.</summary>
public static class DecorRoomLight
{
    public static DecorWindowCast? Window(IReadOnlyList<DecorSolvedPiece> pieces, MapLighting settings,
        int liveLights, bool preserve)
    {
        if (settings.Path != LightingPath.Enhanced || settings.Quality == 0 || preserve ||
            settings.Shadows < 2 || liveLights < 2) return null;

        DecorWindowCast? best = null;
        float bestScore = 0;
        foreach (var piece in pieces)
        {
            if (piece.TargetClass is not (DecorTargetClass.Panel or DecorTargetClass.WallField) || Math.Abs(piece.AnchorNormal.Z) > .1f ||
                piece.AnchorNormal.LengthSquared() < .9f) continue;
            var mesh = piece.Mesh;
            Vector3 min = new(float.MaxValue), max = new(float.MinValue);
            bool leaves = false;
            int count = 0;
            for (int i=0; i<mesh.Colors.Count && i<mesh.Vertices.Count; i++)
            {
                float alpha = mesh.Colors[i].W;
                if (MathF.Abs(alpha-.4375f)<.001f) leaves = true;
                else if (MathF.Abs(alpha-.5625f)>.001f) continue;
                min = Vector3.Min(min,mesh.Vertices[i]);
                max = Vector3.Max(max,mesh.Vertices[i]);
                count++;
            }
            if (count < 3) continue;
            var span = max-min;
            var width = new Vector2(span.X,span.Y).Length();
            var score = width * span.Z;
            if (width < 86 || span.Z < 72 || score <= bestScore) continue;

            bestScore = score;
            var n = Vector3.Normalize(piece.AnchorNormal);
            // Start beyond the glazing bars. The shadow map still sees balconies,
            // transoms, columns and every nearer intervening surface.
            best = new((min+max)*.5f+n*14+Vector3.UnitZ*(span.Z*.16f),
                Vector3.Normalize(n-Vector3.UnitZ*.68f),Math.Clamp(4.5f*span.Z,480,1160),leaves);
        }
        return best;
    }

    public readonly record struct TaskLight(Vector3 Origin, Vector3 Target);

    // Aim one existing pendant at a control panel or a vertical infestation.
    // Both the bake and the live build reserve the same slot. The live shadow
    // map clips the cone against the actual pipes, grate and intervening decks.
    public static TaskLight? Machinery(IReadOnlyList<DecorSolvedPiece> pieces, MapLighting settings,
        int liveLights, bool preserve)
    {
        if (settings.Path != LightingPath.Enhanced || settings.Quality == 0 || preserve ||
            settings.Shadows < 2 || liveLights < 2) return null;
        var targets = pieces.Where(p => p.TargetClass==DecorTargetClass.Panel &&
            p.AnchorKey.Contains(":housing:",StringComparison.Ordinal) &&
            p.AnchorKey.Contains(":pump:",StringComparison.Ordinal)).ToArray();
        if (targets.Length == 0)
            targets = pieces.Where(p => p.TargetClass==DecorTargetClass.Panel &&
                p.AnchorKey.Contains(":fitting:",StringComparison.Ordinal) &&
                p.BoundsMax.Z-p.BoundsMin.Z>=210 && Math.Abs(p.AnchorNormal.Z)<.1f).ToArray();
        if (targets.Length == 0) return null;
        var lamps = pieces.Where(p=>p.EmitsLight && p.ProfileOrModuleId=="ceiling_pendant").ToArray();
        float best = float.MaxValue;
        TaskLight? aim = null;
        foreach (var target in targets)
        {
            Vector3 n = target.AnchorNormal;
            if (n.LengthSquared()<.9f || Math.Abs(n.Z)>.1f) continue;
            Vector3 centre = (target.BoundsMin+target.BoundsMax)*.5f;
            foreach (var lamp in lamps)
            {
                var ray = lamp.LightPos-centre;
                float front = Vector3.Dot(ray,n);
                float side = Math.Abs(Vector3.Dot(ray,Vector3.Cross(n,Vector3.UnitZ)));
                if (front is < 80 or > 330 || ray.Z is < 90 or > 360 || side>162) continue;
                float score = Math.Abs(front-155)+Math.Abs(ray.Z-177)+.67f*side;
                if (score>=best) continue;
                best = score;
                aim = new(lamp.LightPos,centre);
            }
        }
        return aim;
    }

    /// <summary>
    /// The light a lamp throws, given the colour its glass shows. Were the two the same, every wall, floor and
    /// moulding near a tinted lamp would take its hue, and a room would lose the contrast between its materials.
    /// The glass keeps the colour; the light keeps a hint of it.
    /// </summary>
    internal static Vector3 Cast(Vector3 glass, bool accent = false)
    {
        float high = Math.Max(glass.X, Math.Max(glass.Y, glass.Z)), low = Math.Min(glass.X, Math.Min(glass.Y, glass.Z));
        if (high <= 0 || low >= high) return glass;
        float keep = 1 / (1 + (accent ? 1 : 2.2f) * (1 - low / high));
        var pale = Vector3.Lerp(new(high), glass, keep);
        Vector3 luma = new(.2126f, .7152f, .0722f);
        return pale * (Vector3.Dot(glass, luma) / Vector3.Dot(pale, luma));
    }

    /// <summary>Sample area and colour from the actual luminous faces of machinery.
    /// The bounce bake can light nearby steps without spending a live shadow map per vent.</summary>
    public static IReadOnlyList<DecorSolvedLight> Spill(IReadOnlyList<DecorSolvedPiece> pieces)
    {
        var candidates = new List<(Vector3 Point, Vector3 Hue, float Area)>();
        foreach (var p in pieces)
        {
            if (p.TargetClass != DecorTargetClass.Panel || p.EmitsLight || p.IsSoft ||
                !(p.AnchorKey.Contains(":fitting:",StringComparison.Ordinal) ||
                  p.AnchorKey.Contains(":housing:",StringComparison.Ordinal) ||
                  p.AnchorKey.Contains(":kerb:",StringComparison.Ordinal))) continue;
            var m = p.Mesh;
            if (m.Colors.Count != m.Vertices.Count || m.Normals.Count != m.Vertices.Count) continue;
            var idx = m.Indices;
            for (int i=0; i+2<idx.Count; i+=3)
            {
                var x = idx[i];
                var tint = m.Colors[x];
                if (tint.W != 0 && Math.Abs(tint.W-.5f)>.001f) continue;
                var a = m.Vertices[x];
                var b = m.Vertices[idx[i+1]];
                var c = m.Vertices[idx[i+2]];
                float area = Vector3.Cross(b-a,c-a).Length()*.5f;
                if (area < 4) continue;
                // Place the source beyond the recess. The visibility test in
                // the bake still clips its contribution against obstacles.
                candidates.Add(((a+b+c)/3 + m.Normals[x]*5, new(tint.X,tint.Y,tint.Z), area));
            }
        }
        List<DecorSolvedLight> result = [];
        foreach (var c in candidates.OrderByDescending(c=>c.Area))
        {
            if (result.Any(o=>Vector3.DistanceSquared(o.Position,c.Point)<43*43)) continue;
            float weight = Math.Clamp(MathF.Sqrt(c.Area)/9,.38f,1.3f);
            result.Add(new()
            {
                Position=c.Point, Color=Cast(c.Hue, true), Radius=108+weight*73, Intensity=.95f*weight,
            });
            if (result.Count == 24) break;
        }
        return result;
    }

    /// <summary>Light strips in rails, panels and piers. Each lights the floor and the wall around it, so that
    /// a glowing line in a wall is a lamp and not a stripe of white paint. For the bake only.</summary>
    internal static IReadOnlyList<DecorSolvedLight> Strips(IReadOnlyList<DecorSolvedPiece> pieces)
    {
        const float Step = 104;
        var taken = new Dictionary<(int, int, int), List<Vector3>>();
        List<DecorSolvedLight> result = [];
        foreach (var p in pieces)
        {
            if (p.TargetClass != DecorTargetClass.WallField || p.EmitsLight || p.IsSoft) continue;
            var m = p.Mesh;
            if (m.Colors.Count != m.Vertices.Count || m.Normals.Count != m.Vertices.Count) continue;
            for (int i = 0; i + 2 < m.Indices.Count; i += 3)
            {
                int x = m.Indices[i], y = m.Indices[i + 1], z = m.Indices[i + 2];
                var tint = m.Colors[x];
                if (Math.Abs(tint.W - .5f) > .001f || Math.Max(tint.X, Math.Max(tint.Y, tint.Z)) < .55f) continue;
                Vector3 a = m.Vertices[x], b = m.Vertices[y], c = m.Vertices[z];
                if (Vector3.Cross(b - a, c - a).Length() < 48) continue;
                // The longest side runs from one end of the strip to the other.
                if (Vector3.DistanceSquared(b, c) > Vector3.DistanceSquared(a, b)) (a, c) = (c, a);
                if (Vector3.DistanceSquared(a, c) > Vector3.DistanceSquared(a, b)) (b, c) = (c, b);
                float length = Vector3.Distance(a, b);
                int count = Math.Max(1, (int)MathF.Round(length / Step));
                for (int k = 0; k < count; k++)
                {
                    var at = Vector3.Lerp(a, b, (k + .5f) / count) + m.Normals[x] * 7;
                    if (Close(at)) continue;
                    float weight = Math.Clamp(length / count / Step, .3f, 1);
                    result.Add(new() { Position = at, Color = Cast(new(tint.X, tint.Y, tint.Z)), Radius = 150 + 90 * weight, Intensity = .62f * weight });
                }
            }
        }
        return result;

        bool Close(Vector3 p)
        {
            var (x, y, z) = ((int)MathF.Floor(p.X / Step), (int)MathF.Floor(p.Y / Step), (int)MathF.Floor(p.Z / Step));
            for (int i = x - 1; i <= x + 1; i++)
            for (int j = y - 1; j <= y + 1; j++)
            for (int k = z - 1; k <= z + 1; k++)
                if (taken.TryGetValue((i, j, k), out var list) && list.Any(q => Vector3.DistanceSquared(p, q) < Step * Step * .5f)) return true;
            if (!taken.TryGetValue((x, y, z), out var own)) taken[(x, y, z)] = own = [];
            own.Add(p);
            return false;
        }
    }

    public readonly record struct Capture(Vector3 Position, Vector3 Extents);

    /// <summary>Size of the shader's list of capture centres.</summary>
    public const int MaxCaptures = 16;

    private static bool Within(Vector3 a, Vector3 b)
        => Math.Abs(a.Z-b.Z) < 200 && (a.X-b.X)*(a.X-b.X)+(a.Y-b.Y)*(a.Y-b.Y) < 460*460;

    public static IReadOnlyList<Capture> Reflections(IReadOnlyList<DecorSkinBatch> skins, int quality)
    {
        if (quality <= 0) return [];
        // Large actual floor triangles work where AABB centres land in walls or
        // vertical shafts. Restrict the influence of one capture to its own vicinity.
        var candidates = new List<(Vector3 At,float Area)>();
        foreach (var b in skins)
        {
            if (b.Runs.Length == 0 || b.Runs[0].SurfaceRole is not (SurfaceRole.Floor or SurfaceRole.Ramp)) continue;
            var m = b.Skin;
            var indices = m.Indices;
            for (int j=0; j+2<indices.Count; j+=3)
            {
                var a = m.VerticesQuake[indices[j]];
                var v = m.VerticesQuake[indices[j+1]];
                var c = m.VerticesQuake[indices[j+2]];
                float area = Math.Abs(Vector3.Cross(v-a,c-a).Z)*.5f;
                if (area < 1800 || m.NormalsQuake[indices[j]].Z < .68f) continue;
                candidates.Add(((a+v+c)/3+Vector3.UnitZ*52,area));
            }
        }
        // Take the spot with the most floor around it that no capture serves yet, until the map
        // is served. Its room is its own reflection, so a storey above or below does not count.
        candidates = candidates.OrderByDescending(x=>x.Area).ThenBy(x=>x.At.X).ThenBy(x=>x.At.Y).ThenBy(x=>x.At.Z)
            .Take(900).ToList();
        var open = candidates.Select(x=>x.Area).ToArray();
        float all = open.Sum(), served = 0;
        var selected = new List<Capture>();
        int limit = quality == 1 ? MaxCaptures*3/4 : MaxCaptures;
        while (selected.Count < limit && served < all*.97f)
        {
            int best = -1;
            float most = 0;
            for (int i=0; i<candidates.Count; i++)
            {
                var (p,area) = candidates[i];
                if (area < 4800 || selected.Any(other=>Vector3.DistanceSquared(other.Position,p)<330*330)) continue;
                float sum = 0;
                for (int k=0; k<candidates.Count; k++)
                    if (open[k]>0 && Within(p,candidates[k].At)) sum += open[k];
                if (sum > most) (best,most) = (i,sum);
            }
            if (best < 0) break;
            var at = candidates[best].At;
            for (int k=0; k<candidates.Count; k++)
                if (open[k]>0 && Within(at,candidates[k].At)) { served += open[k]; open[k] = 0; }
            float r = Math.Clamp(MathF.Sqrt(candidates[best].Area)*3.6f,520,912);
            selected.Add(new(at,new(r,r,Math.Min(500,.67f*r))));
        }
        return selected;
    }

    /// <summary>Maximum live theme OmniLight3D nodes spawned at runtime on Original (Legacy) lighting.</summary>
    public const int LegacyRuntimeMaxDynamicLights = 8;

    /// <summary>Maximum live theme lights allowed to illuminate world geometry on Original (Legacy) lighting.</summary>
    public const int LegacyRuntimeMaxWorldLights = 4;

    /// <summary>A live world-affecting theme light in Quake coordinates for per-material light reach checks.</summary>
    /// <param name="CenterQuake">Light origin in Quake units.</param>
    /// <param name="Range">Maximum attenuation radius in Quake units.</param>
    /// <param name="SpotDirQuake">Unit spotlight forward direction in Quake units, or <see cref="Vector3.Zero"/> for omnidirectional lights.</param>
    public readonly record struct LiveWorldLight(Vector3 CenterQuake, float Range, Vector3 SpotDirQuake = default);

    /// <summary>Conservative SpotRange (Quake units) for a machinery task spotlight.</summary>
    public static float MachineLightRange(TaskLight lamp)
        => Math.Clamp(Vector3.Distance(lamp.Origin, lamp.Target) * 2.42f, 420f, 800f);

    /// <summary>
    /// Returns true if a material's Quake-space axis-aligned bounding box can receive live world lighting from
    /// either the directional sun or any world-affecting local theme light (shadowed omni/spot lights).
    /// When <see cref="LiveWorldLight.SpotDirQuake"/> is non-zero, boxes strictly behind the spotlight's emission plane are excluded.
    /// </summary>
    public static bool MaterialReceivesLiveWorldLight(
        bool receivesSun,
        Vector3 boundsMin,
        Vector3 boundsMax,
        IReadOnlyList<LiveWorldLight> worldLights)
    {
        if (receivesSun) return true;
        for (int i = 0; i < worldLights.Count; i++)
        {
            LiveWorldLight light = worldLights[i];
            if (light.Range <= 0f) continue;
            float cx = Math.Clamp(light.CenterQuake.X, boundsMin.X, boundsMax.X);
            float cy = Math.Clamp(light.CenterQuake.Y, boundsMin.Y, boundsMax.Y);
            float cz = Math.Clamp(light.CenterQuake.Z, boundsMin.Z, boundsMax.Z);
            float dx = light.CenterQuake.X - cx, dy = light.CenterQuake.Y - cy, dz = light.CenterQuake.Z - cz;
            if (dx * dx + dy * dy + dz * dz > light.Range * light.Range)
                continue;
            if (light.SpotDirQuake.LengthSquared() > 1e-4f)
            {
                // Farthest AABB corner along SpotDirQuake must lie in front of the spotlight origin.
                float fx = (light.SpotDirQuake.X >= 0f ? boundsMax.X : boundsMin.X) - light.CenterQuake.X;
                float fy = (light.SpotDirQuake.Y >= 0f ? boundsMax.Y : boundsMin.Y) - light.CenterQuake.Y;
                float fz = (light.SpotDirQuake.Z >= 0f ? boundsMax.Z : boundsMin.Z) - light.CenterQuake.Z;
                if (fx * light.SpotDirQuake.X + fy * light.SpotDirQuake.Y + fz * light.SpotDirQuake.Z <= 0f)
                    continue;
            }
            return true;
        }
        return false;
    }

    /// <summary>Caps live dynamic theme lights on Original (Legacy) runtime matches while leaving editor preview uncapped.</summary>
    public static int ResolveLegacyDynamicLightBudget(int requested, bool editable)
        => editable ? Math.Max(0, requested) : Math.Clamp(requested, 0, LegacyRuntimeMaxDynamicLights);

    /// <summary>Computes the Godot LightCullMask for a theme OmniLight3D, restricting excess lights off world geometry.</summary>
    public static uint ResolveDynamicLightCullMask(
        bool enhanced,
        bool shadow,
        bool editable,
        int legacyWorldLightIndex,
        uint worldLayersMask)
    {
        const uint AllLayers = 0xFFFFFu;
        if (enhanced)
            return shadow ? AllLayers : AllLayers & ~worldLayersMask;
        if (!editable && legacyWorldLightIndex >= LegacyRuntimeMaxWorldLights)
            return AllLayers & ~worldLayersMask;
        return AllLayers;
    }
}
