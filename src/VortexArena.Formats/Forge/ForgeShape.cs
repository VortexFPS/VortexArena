using System.Numerics;
using VortexArena.Formats.Iqm;

namespace VortexArena.Formats.Forge;

/// <summary>One texture that several kits share: each fills the tiles of the slots it is worn in.</summary>
public sealed record ForgeSheet(
    string[] Slots,
    (int X, int Y, int Width, int Height)[] Tiles,
    string[] Ids,
    ForgeKit?[] Kits
)
{
    public bool Bare => Kits.All(k => k == null);
}

/// <summary>The outfit files behind one design: which kit fills each armour slot, and the garment below.</summary>
public sealed record ForgeOutfit(ForgeSheet Plates, string SuitId, ForgeKit Suit, string Frame)
{
    public string[] Ids => Plates.Ids;
    public ForgeKit?[] Kits => Plates.Kits;
}

/// <summary>
/// The build sliders. Every joint moves its own share of a vertex, by the skin weights, so plates stay
/// rigid and cloth stretches evenly between them. Joints, hands, feet and sole height never move.
/// </summary>
internal sealed class ForgeShape
{
    private readonly (Vector3 At, Vector3 Along)?[] _limbs;
    private readonly bool[] _trunk,
        _thighs;
    private readonly Vector3 _head;

    public ForgeShape(IqmData rig)
    {
        var world = new Matrix4x4[rig.Joints.Length];
        var place = new Dictionary<string, Vector3>();
        for (int i = 0; i < world.Length; i++)
        {
            var j = rig.Joints[i];
            var local =
                Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(j.Local.Rotate))
                * Matrix4x4.CreateTranslation(j.Local.Translate);
            world[i] = j.Parent < 0 ? local : local * world[j.Parent];
            place[j.Name] = world[i].Translation;
        }
        _limbs = new (Vector3, Vector3)?[world.Length];
        _trunk = new bool[world.Length];
        _thighs = rig.Joints.Select(j => j.Name.StartsWith("upperleg") || j.Name.StartsWith("mid_hip")).ToArray();
        _head = place["head"] + new Vector3(0, 0, 3.6f);
        for (int i = 0; i < world.Length; i++)
        {
            string name = rig.Joints[i].Name,
                side = name.Length > 2 ? name[^2..] : "";
            string next = name.Length > 2 ? name[..^2] switch
            {
                "upperarm" or "mid_arm" => "forearm",
                "forearm" or "mid_elbow" => "hand",
                "upperleg" or "mid_hip" => "lowerleg",
                "lowerleg" or "mid_knee" => "foot",
                _ => "",
            } : "";
            if (next != "")
                _limbs[i] = (place[name], Vector3.Normalize(place[next + side] - place[name]));
            _trunk[i] =
                name.StartsWith("spine") || name.StartsWith("hip_") || name.StartsWith("shoulder_");
        }
    }

    public ForgePart Fit(ForgePart part, ForgeDesign d, bool helmet)
    {
        float bulk = .13f * Math.Clamp(d.Amount("Bulk"), -1, 1),
            width = .08f * Math.Clamp(d.Amount("Width"), -1, 1),
            waist = .25f * Math.Clamp(d.Amount("Waist"), -1, 1),
            thighs = .2f * Math.Clamp(d.Amount("Thighs"), -1, 1),
            size = 1 + .1f * Math.Clamp(d.Amount("Helmet size"), -1, 1);
        if (helmet ? size == 1 : bulk == 0 && width == 0 && waist == 0 && thighs == 0)
            return part;
        var points = (Vector3[])part.Points.Clone();
        for (int i = 0; i < points.Length; i++)
        {
            Vector3 v = points[i];
            if (helmet)
            {
                points[i] = _head + (v - _head) * size;
                continue;
            }
            var move = Vector3.Zero;
            float middle = waist * Rise(4, 13, v.Z) * (1 - Rise(15, 23, v.Z));
            for (int k = i * 4; k < i * 4 + 4; k++)
            {
                float share = part.Weights[k] / 255f;
                if (share == 0)
                    continue;
                if (_limbs[part.Bones[k]] is (var at, var along))
                {
                    var off = v - at;
                    move += share * (bulk + (_thighs[part.Bones[k]] ? thighs : 0)) * (off - along * Vector3.Dot(off, along));
                }
                else if (_trunk[part.Bones[k]])
                    move += share * new Vector3(v.X * (width + middle), (v.Y - 1) * (bulk + middle) * .5f, 0);
            }
            points[i] = v + move;
        }
        return part with { Points = points };
    }

    // From 0 at one height to 1 at another, without a crease at either end.
    private static float Rise(float from, float to, float at)
    {
        float t = Math.Clamp((at - from) / (to - from), 0, 1);
        return t * t * (3 - 2 * t);
    }
}
