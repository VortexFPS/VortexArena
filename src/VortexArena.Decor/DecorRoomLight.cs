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
            if (piece.TargetClass != DecorTargetClass.Panel || Math.Abs(piece.AnchorNormal.Z) > .1f ||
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
                Position=c.Point, Color=c.Hue, Radius=108+weight*73, Intensity=.95f*weight,
            });
            if (result.Count == 24) break;
        }
        return result;
    }

    public readonly record struct Capture(Vector3 Position, Vector3 Extents);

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
                if (area < 4800 || m.NormalsQuake[indices[j]].Z < .68f) continue;
                candidates.Add(((a+v+c)/3+Vector3.UnitZ*52,area));
            }
        }
        var selected = new List<Capture>();
        foreach (var (p,area) in candidates.OrderByDescending(x=>x.Area))
        {
            if (selected.Any(other=>Vector3.DistanceSquared(other.Position,p)<680*680)) continue;
            float r = Math.Clamp(MathF.Sqrt(area)*3.6f,490,912);
            selected.Add(new(p,new(r,r,Math.Min(500,.67f*r))));
            if (selected.Count >= (quality == 1 ? 3 : 5)) break;
        }
        return selected;
    }
}
