using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    // One composition per fitted wall field. Reserve the width of the centrepiece
    // first. Only the unadorned side screens stretch to fit the remaining span.
    internal static DecorMeshData GenerateFeatureScreen(string profile, DecorModuleSpec s,
        string material, DecorColorGrade grade, bool focal)
    {
        var mesh = new DecorMeshData { MaterialName = material, ColorGrade = grade };
        var rng = new DecorRng(s.Seed);
        float w = s.Width / 2, h = s.Height, d = s.ReliefDepth;
        float unit = Math.Clamp(Math.Min(w * 2, h) / 130, .6f, 1.45f);
        bool timber = profile == "lattice";
        var frame = timber ? new Vector4(.52f,.27f,.15f,1) : new Vector4(.24f,.45f,.46f,1);
        var glint = timber ? new Vector4(1,.73f,.35f,1) : new Vector4(.77f,.99f,.93f,1);
        var accent = timber ? new Vector4(1,.21f,.07f,1) : new Vector4(1,1,1,0);
        var shadow = new Vector4(.15f,.16f,.18f,1);
        void Beam(float a, float b, float low, float high, float back, float front, Vector4 tint) =>
            AddDressedBox(mesh, s.Origin, s.Right, s.Normal, s.Up, a, b, back*d, front*d,
                low, high, s.UvScale, tint);
        void Edge(Vector2[] path, float width, float back, float front, Vector4 tint) =>
            RaisedRib(mesh, s, path, width * unit, back*d, front*d, tint);

        float rail = 5 * unit;
        Beam(-w,w,0,rail,.02f,.92f,frame);
        Beam(-w,w,h-rail,h,.02f,.92f,frame);
        Beam(-w,w,h-rail,h-rail+unit,.91f,1,glint);
        float r = Math.Min(w * .70f, h * .37f);
        float offset = w > h ? (w - r) * rng.Range(.12f,.46f) * (rng.NextFloat() < .5f ? 1 : -1) : 0;
        foreach (int side in new[] { -1, 1 })
        {
            float x = side * (w - rail);
            Beam(x-rail*.5f,x+rail*.5f,rail,h-rail,.04f,.76f,frame);
            if (!focal) continue;
            float edge = offset + side * r;
            if (Math.Abs(x - edge) > rail * 3)
            {
                Beam(edge-unit,edge+unit,rail,h-rail,.04f,.64f,glint);
                // Short transoms define the shoulders without filling them with bars.
                float y = h * (timber ? .76f : .27f);
                Beam(Math.Min(x,edge),Math.Max(x,edge),y-unit,y+unit,.08f,.57f,frame);
            }
        }
        if (!focal)
        {
            // Side lights have a single high transom. An offset stile and a cluster
            // of fine battens give direction to the broad, unmarked lower field.
            float y = h * rng.Range(.65f, .79f);
            Beam(-w+rail,w-rail,y-unit*1.8f,y+unit*1.8f,.06f,.67f,frame);
            int sign = rng.NextFloat() < .5f ? -1 : 1;
            float post = sign * w * rng.Range(.26f,.49f);
            Beam(post-2*unit,post+2*unit,rail,h-rail,.04f,.78f,frame);
            if (timber)
            {
                int count = Math.Clamp((int)(w / 12), 3, 12);
                for (int i = 1; i < count; i++)
                {
                    float x = (w-rail) * (2f*i/count-1);
                    if (Math.Abs(x-post) < 4*unit) continue;
                    Beam(x-unit,x+unit,y+unit,h-rail,.02f,.49f,frame);
                }
            }
            else
            {
                for (int i = 1; i <= 3; i++)
                {
                    float x = post + sign * i * unit * 4;
                    if (Math.Abs(x) + unit >= w-rail) break;
                    Beam(x-unit,x+unit,rail,y-unit,.04f,.60f,glint);
                }
            }
        }
        else if (timber)
        {
            // A round vermilion seal in a timber reveal, with a narrow brass rim.
            var center = s.Origin + s.Up * (h*.54f) + s.Right * offset;
            float size = r * rng.Range(.58f,.81f);
            AddPrism(mesh, center, s.Right, s.Up, s.Normal, size, size*.96f, d*.41f, 40, s.UvScale, glint, capBottom:false);
            AddPrism(mesh, center+s.Normal*(d*.41f), s.Right, s.Up, s.Normal, size*.90f, size*.87f, d*.22f,
                40, s.UvScale, accent, capBottom:false);
            for (int i = 0; i < 3; i++)
            {
                float y = h * .17f + i * unit * 3;
                Beam(offset-r,offset+r,y,y+unit,.03f,.48f,i == 0 ? glint : frame);
            }
        }
        else
        {
            // Botanical window. Two bowed mullions meet the same crown and shoe.
            float mid = h * rng.Range(.42f,.58f);
            foreach (int side in new[] { -1, 1 })
            {
                var arc = new Vector2[17];
                for (int i = 0; i < arc.Length; i++)
                {
                    float t = i / 16f;
                    arc[i] = new(offset + side * r * .84f * 4*t*(1-t),
                        rail + (h-2*rail)*t + (mid - h*.5f)*4*t*(1-t));
                }
                Edge(arc,3,.02f,.59f,shadow);
                Edge(arc,1.24f,.58f,.74f,glint);
            }
            Beam(offset-2*unit,offset+2*unit,rail,h-rail,.03f,.81f,frame);
            Beam(offset-unit,offset+unit,mid-h*.12f,mid+h*.12f,.8f,.97f,accent);
        }
        mesh.RecalculateBounds();
        return mesh;
    }
}
