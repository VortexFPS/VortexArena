using System.Numerics;
using VortexArena.Formats.Iqm;

namespace VortexArena.Formats.Forge;

/// <summary>Source bind positions in mesh space. VRM semantic names take precedence over node names.</summary>
public readonly record struct ForgeJoint(string Name, int Parent, Vector3 Position);

/// <summary>Transfer a recognized skin to the fixed arena joints. Preserve the four strongest
/// influences after folding helpers (e.g. finger bones) into the closest mapped ancestor.</summary>
public record ForgeBinding(ForgeJoint[] Joints, int[] Indices, float[] Weights)
{
    private static string Match(string name)
    {
        string key = new(name.ToLowerInvariant().Where(char.IsAsciiLetterOrDigit).ToArray());
        if (key.StartsWith("mixamorig"))
            key = key[9..].TrimStart('0', '1');
        if (key.StartsWith("jbip"))
            key = key[4..];
        if (key is "hips" or "pelvis" or "chips")
            return "spine1";
        if (key is "neck" or "head")
            return key;
        if (key is "spine" or "cspine")
            return "spine2";
        if (key is "chest" or "cchest" or "spine1")
            return "spine3";
        if (key is "upperchest" or "cupperchest" or "spine2")
            return "spine4";
        if (key is "chead" or "cneck")
            return key[1..];
        if (key.StartsWith("left"))
            return Limb(key[4..], "_L");
        if (key.StartsWith("right"))
            return Limb(key[5..], "_R");
        // "lowerarm_l" starts with an l as well, so the end goes first; what is left has to be a limb.
        foreach (bool last in new[] { true, false })
        {
            char side = key.Length < 2 ? ' ' : last ? key[^1] : key[0];
            string limb = side is 'l' or 'r'
                ? Limb(last ? key[..^1] : key[1..], side == 'l' ? "_L" : "_R")
                : "";
            if (limb != "")
                return limb;
        }
        return "";
    }

    private static string Limb(string key, string side) =>
        key switch
        {
            "shoulder" or "clavicle" => "shoulder" + side,
            "arm" or "upperarm" => "upperarm" + side,
            "forearm" or "lowerarm" => "forearm" + side,
            "hand" or "wrist" => "hand" + side,
            "thigh" or "upperleg" or "upleg" => "upperleg" + side,
            "leg" or "lowerleg" or "shin" or "calf" => "lowerleg" + side,
            "ankle" or "foot" => "foot" + side,
            "toe" or "toes" or "toebase" => "toe" + side,
            _ => "",
        };

    public bool TryBind(ForgePart part, IqmData rig)
    {
        if (
            Joints.Length is 0 or > 2048
            || Indices.Length != Weights.Length
            || (
                Indices.Length != part.Points.Length * 4 && Indices.Length != part.Points.Length * 8
            )
            || Joints.Any(j => !float.IsFinite(j.Position.LengthSquared()))
        )
            return false;
        var target = new Dictionary<string, byte>();
        var bind = new Matrix4x4[rig.Joints.Length];
        for (int i = 0; i < bind.Length; i++)
        {
            var joint = rig.Joints[i];
            target.Add(joint.Name, (byte)i);
            var p = joint.Local;
            bind[i] =
                Matrix4x4.CreateScale(p.Scale)
                * Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(p.Rotate))
                * Matrix4x4.CreateTranslation(p.Translate);
            if (joint.Parent >= 0)
                bind[i] *= bind[joint.Parent];
        }
        bool native =
            Joints.Any(b => b.Name == "spine4") && Joints.Any(b => b.Name == "upperleg_L");
        string[] names = Joints.Select(j => native ? j.Name : Match(j.Name)).ToArray();
        var source = new Dictionary<string, Vector3>();
        for (int i = 0; i < Joints.Length; i++)
            if (target.ContainsKey(names[i]))
                source.TryAdd(names[i], Joints[i].Position);
        foreach (
            string joint in new[]
            {
                "head",
                "spine1",
                "upperleg_L",
                "upperleg_R",
                "foot_L",
                "foot_R",
                "hand_L",
                "hand_R",
                "upperarm_L",
                "upperarm_R",
                "forearm_L",
                "forearm_R",
                "lowerleg_L",
                "lowerleg_R",
            }
        )
            if (!source.ContainsKey(joint))
                return false;

        var ankle = (source["foot_L"] + source["foot_R"]) * .5f;
        var vertical = source["head"] - ankle;
        var up = Vector3.Normalize(vertical);
        var forward = Vector3.Normalize(
            Vector3.Cross(source["upperleg_L"] - source["upperleg_R"], up)
        );
        var left = Vector3.Cross(up, forward);
        float scale =
            (bind[target["head"]].Translation.Z - bind[target["foot_L"]].Translation.Z)
            / vertical.Length();
        if (!float.IsFinite(left.LengthSquared()) || !float.IsFinite(scale))
            return false;
        Vector3 Orient(Vector3 v) =>
            native
                ? new(v.X, -v.Z, v.Y)
                : new Vector3(Vector3.Dot(v, left), -Vector3.Dot(v, forward), Vector3.Dot(v, up))
                    * scale;

        // Each point is aligned relative to its own joints, including the rotation out of an A-pose.
        var rotations = new Dictionary<string, Quaternion>();
        var stretch = new Dictionary<string, (Vector3 Axis, float Ratio)>();
        foreach (string side in new[] { "_L", "_R" })
        foreach (
            var (start, end) in new[]
            {
                ("upperarm", "forearm"),
                ("forearm", "hand"),
                ("upperleg", "lowerleg"),
                ("lowerleg", "foot"),
            }
        )
        {
            var a = start + side;
            var b = end + side;
            var v = Orient(source[b] - source[a]);
            var t = bind[target[b]].Translation - bind[target[a]].Translation;
            if (v.LengthSquared() < .0001f)
                return false;
            var axis = Vector3.Normalize(v);
            var dest = Vector3.Normalize(t);
            var q = new Quaternion(Vector3.Cross(axis, dest), 1 + Vector3.Dot(axis, dest));
            if (q.LengthSquared() < 1e-8f)
                return false;
            rotations[a] = Quaternion.Normalize(q);
            if (end == "hand")
                rotations[b] = rotations[a];
            stretch[a] = (axis, Math.Clamp(t.Length() / v.Length(), .35f, 3f) - 1);
        }
        var mapped = new string[Joints.Length];
        for (int i = 0; i < mapped.Length; i++)
        {
            int j = i;
            for (
                int depth = 0;
                depth < 128 && (uint)j < Joints.Length;
                depth++, j = Joints[j].Parent
            )
                if (source.ContainsKey(names[j]))
                {
                    mapped[i] = names[j];
                    break;
                }
        }
        var points = new Vector3[part.Points.Length];
        var bones = new byte[part.Bones.Length];
        var weights = new byte[part.Weights.Length];
        if (points.Length == 0)
            return false;
        int step = Indices.Length / points.Length;
        var amounts = new Dictionary<string, float>();
        for (int i = 0; i < points.Length; i++)
        {
            amounts.Clear();
            for (int j = i * step; j < (i + 1) * step; j++)
            {
                if (
                    Weights[j] <= 0
                    || !float.IsFinite(Weights[j])
                    || (uint)Indices[j] >= mapped.Length
                )
                    continue;
                if (mapped[Indices[j]] is string k)
                    amounts[k] = amounts.GetValueOrDefault(k) + Weights[j];
            }
            if (amounts.Count == 0)
                return false;
            int n = 0;
            float total = 0;
            foreach (var (name, w) in amounts.OrderByDescending(pair => pair.Value).Take(4))
            {
                byte bone = target[name];
                var v = Orient(part.Points[i] - source[name]);
                if (stretch.TryGetValue(name, out var seg))
                    v += seg.Axis * (Vector3.Dot(seg.Axis, v) * seg.Ratio);
                if (rotations.TryGetValue(name, out var rot))
                    v = Vector3.Transform(v, rot);
                points[i] += (bind[bone].Translation + v) * w;
                bones[i * 4 + n++] = bone;
                total += w;
            }
            points[i] /= total;
            if (!(points[i].LengthSquared() < 180 * 180))
                return false;
            int remaining = 255;
            for (int j = 1; j < n; j++)
            {
                int slot = i * 4 + j;
                weights[slot] = (byte)
                    Math.Round(255 * amounts[rig.Joints[bones[slot]].Name] / total);
                remaining -= weights[slot];
            }
            weights[i * 4] = (byte)remaining;
        }
        points.CopyTo(part.Points, 0);
        bones.CopyTo(part.Bones, 0);
        weights.CopyTo(part.Weights, 0);
        return true;
    }
}
