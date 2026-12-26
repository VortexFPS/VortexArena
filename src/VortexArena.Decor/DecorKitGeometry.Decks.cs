using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    // A flush deck nosing with a broad top, a recessed joint and a narrow
    // polished inner fillet. The outer bevel overlaps the side molding.
    internal static DecorMeshData DeckInlay(Vector3 a, Vector3 b, Vector3 u, Vector3 v,
        Vector3 normal, float offset, float scale, string material, DecorColorGrade grade)
    {
        var mesh = new DecorMeshData { MaterialName = material, ColorGrade = grade };
        ReadOnlySpan<(float Inset, float Rise, float Tone)> profile =
        [
            (-.08f, .02f, .75f), (0, .88f, .99f), (.61f, .88f, .64f),
            (.68f, .53f, .18f), (.77f, .53f, .69f), (.82f, .77f, .96f),
            (.94f, .77f, .41f), (1, .15f, .18f)
        ];
        float u0 = offset * scale;
        float u1 = (offset + Vector3.Distance(a,b)) * scale;
        for (int i = 1; i < profile.Length; i++)
        {
            var p = profile[i-1];
            var q = profile[i];
            var h = Vector3.UnitZ * p.Rise;
            var k = Vector3.UnitZ * q.Rise;
            float v0 = p.Inset * 12 * scale, v1 = q.Inset * 12 * scale;
            AddFlatQuad(mesh, a + u * p.Inset + h, b + v * p.Inset + h,
                b + v * q.Inset + k, a + u * q.Inset + k, normal,
                new(u0,v0), new(u1,v0), new(u1,v1), new(u0,v1), new(p.Tone,p.Tone,p.Tone,1));
        }
        mesh.RecalculateBounds();
        return mesh;
    }
}
