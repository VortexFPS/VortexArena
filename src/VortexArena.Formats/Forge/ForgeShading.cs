using System.Numerics;

namespace VortexArena.Formats.Forge;

/// <summary>
/// Smooth normals for the human body and its clothes, which come without any. They are taken in the pose the
/// wardrobe was made in (tools/playerforge/wardrobe/fit.py), where armpits and elbows have their natural shape, and
/// turned back to the bind pose the way the game's skinning turns them out again. Vertices that only differ in their
/// place on the picture share one normal, so no texture seam shows as a crease.
/// </summary>
internal static class ForgeShading
{
    // Two sheets of one cloth back to back must not cancel out.
    private const float Together = .3f;

    public static Matrix4x4[] ReadPose(byte[] data, int joints)
    {
        if (data.Length != joints * 64)
            throw new InvalidDataException("The human's pose does not match the skeleton.");
        var pose = new Matrix4x4[joints];
        System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Matrix4x4>(data).CopyTo(pose);
        return pose;
    }

    public static ForgePart Smooth(ForgePart part, Matrix4x4[] pose)
    {
        int n = part.Points.Length;
        var stood = new Vector3[n];
        var back = new Matrix4x4[n];
        for (int i = 0; i < n; i++)
        {
            var m = new Matrix4x4();
            for (int k = i * 4; k < i * 4 + 4; k++)
                if (part.Weights[k] != 0)
                    m += pose[part.Bones[k]] * (part.Weights[k] / 255f);
            stood[i] = Vector3.Transform(part.Points[i], m);
            if (!Matrix4x4.Invert(m, out back[i]))
                back[i] = Matrix4x4.Identity;
        }
        Vector3[] normal = new Vector3[n],
            du = new Vector3[n],
            dv = new Vector3[n];
        for (int i = 0; i < part.Faces.Length; i += 3)
        {
            int a = part.Faces[i],
                b = part.Faces[i + 1],
                c = part.Faces[i + 2];
            Vector3 e = stood[b] - stood[a],
                f = stood[c] - stood[a],
                cross = Vector3.Cross(e, f);
            Vector2 u = part.Uv[b] - part.Uv[a],
                v = part.Uv[c] - part.Uv[a];
            int sign = Math.Sign(u.X * v.Y - u.Y * v.X);
            Vector3 s = sign * (e * v.Y - f * u.Y),
                t = sign * (f * u.X - e * v.X);
            foreach (int k in (ReadOnlySpan<int>)[a, b, c])
            {
                normal[k] += cross;
                du[k] += s;
                dv[k] += t;
            }
        }
        var places = new Dictionary<(int, int, int), Vector3>(n);
        (int, int, int) Place(int i)
        {
            var p = Vector3.Round(part.Points[i] * 512);
            return ((int)p.X, (int)p.Y, (int)p.Z);
        }
        for (int i = 0; i < n; i++)
            places[Place(i)] = places.GetValueOrDefault(Place(i)) + normal[i];
        static Vector3 Unit(Vector3 v) =>
            v.LengthSquared() > 1e-20f ? Vector3.Normalize(v) : Vector3.UnitZ;
        var normals = new Vector3[n];
        var tangents = new Vector4[n];
        for (int i = 0; i < n; i++)
        {
            Vector3 own = Unit(normal[i]),
                all = Unit(places[Place(i)]);
            if (Vector3.Dot(own, all) > Together)
                own = all;
            var t = du[i] - own * Vector3.Dot(own, du[i]);
            if (t.LengthSquared() < 1e-14f)
                t = Vector3.Cross(own, Math.Abs(own.X) < .9f ? Vector3.UnitX : Vector3.UnitZ);
            float hand = Vector3.Dot(Vector3.Cross(own, t), dv[i]) < 0 ? -1 : 1;
            normals[i] = Unit(Vector3.TransformNormal(own, back[i]));
            tangents[i] = new(Unit(Vector3.TransformNormal(t, back[i])), hand);
        }
        return part with { Normals = normals, Tangents = tangents };
    }
}
