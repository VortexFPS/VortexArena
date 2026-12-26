using System.Globalization;
using System.Numerics;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>
/// One opening of a warpzone, and where it leads. The rooms on both sides are seen together and walked through in one go, though
/// they may lie at opposite ends of the map.
/// </summary>
/// <param name="Window">The opening's faces.</param>
/// <param name="Through">Turns a point or a direction on this side into the one on the other.</param>
public sealed record DecorPassage(IReadOnlyList<Vector3[]> Window, WarpzoneTransform Through)
{
    /// <summary>
    /// The openings of a map that lead to one certain other. The game pairs them in the same way: by target, or by whatever
    /// targets them. One that moves, or whose faces do not agree on a plane, is left out.
    /// </summary>
    public static IReadOnlyList<DecorPassage> Find(VmapDocument doc)
    {
        static string Field(VmapEntity e, string key) => e.Fields.GetValueOrDefault(key) ?? "";
        var ends = new List<(string Name, string Target, Vector3[][] Window, Vector3 Origin, Vector3 Angles)>();
        foreach (var e in doc.Entities)
        {
            if (!e.ClassName.Equals("trigger_warpzone", StringComparison.OrdinalIgnoreCase)) continue;
            string name = Field(e, "targetname"), target = Field(e, "target");
            if (name.Length == 0 && target.Length == 0 || name == target) continue;
            var window = new List<Vector3[]>();
            Vector3 sum = Vector3.Zero, middle = Vector3.Zero;
            float area = 0;
            foreach (int id in e.BrushIds)
            {
                if (doc.FindBrush(id) is not { } brush) continue;
                for (int f = 0; f < brush.Faces.Count; f++)
                {
                    if (!VmapBrush.IsWarpzoneWindow(brush.Faces[f].Base.Material)) continue;
                    var face = VmapWinding.BuildFaceWinding(brush, f);
                    if (face.Length < 3) continue;
                    window.Add(face);
                    for (int i = 2; i < face.Length; i++)
                    {
                        float part = Vector3.Cross(face[i - 1] - face[0], face[i] - face[0]).Length();
                        area += part;
                        middle += part * (face[0] + face[i - 1] + face[i]) / 3;
                        sum += part * brush.Faces[f].Plane.Normal;
                    }
                }
            }
            if (area <= 0 || sum.Length() < .99f * area) continue;
            var normal = Vector3.Normalize(sum);
            middle /= area;
            string aimed = Field(e, "killtarget");
            var aim = doc.Entities.FirstOrDefault(a => aimed.Length > 0 && Field(a, "targetname") == aimed)
                ?? doc.Entities.FirstOrDefault(a => name.Length > 0 && a.ClassName is "trigger_warpzone_position" or "misc_warpzone_position" && Field(a, "target") == name);
            var angles = QMath.FixedVecToAngles(normal);
            if (aim is not null)
            {
                if (!VmapEntity.TryParseVector(Field(aim, "angles"), out var turn) || turn == Vector3.Zero)
                    turn = float.TryParse(Field(aim, "angle"), CultureInfo.InvariantCulture, out float yaw) ? new(0, yaw, 0) : default;
                QMath.AngleVectors(turn, out _, out _, out var up);
                angles = QMath.FixedVecToAngles2(normal, up);
                middle = aim.Origin() - Vector3.Dot(aim.Origin() - middle, normal) * normal;
            }
            ends.Add((name, target, [.. window], middle, angles));
        }
        var found = new List<DecorPassage>();
        for (int i = 0; i < ends.Count; i++)
        {
            var end = ends[i];
            var partners = ends.Where(o => end.Target.Length > 0 ? o.Name == end.Target : o.Target == end.Name).ToArray();
            if (partners.Length == 1 && partners[0].Window != end.Window)
                found.Add(new(end.Window, new WarpzoneTransform(end.Origin, end.Angles, partners[0].Origin, partners[0].Angles)));
        }
        return found;
    }
}
