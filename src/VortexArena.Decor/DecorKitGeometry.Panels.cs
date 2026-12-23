using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    public static bool IsPanel(string id) => id.ToLowerInvariant() is
        "lancet" or "sunburst" or "lattice" or "carapace" or "conduit" or "heat_sink";

    /// <summary>
    /// A recessed coffer assembled from bevels, ribs and inlaid lenses. Coordinates in the
    /// panel plane range from -1 to +1. The backing material shows through all the open work.
    /// </summary>
    private static void BuildPanel(DecorMeshData mesh, string id, DecorModuleSpec spec,
        Vector3 right, Vector3 up, Vector3 normal)
    {
        var rng = new DecorRng(spec.Seed);
        float w = spec.Width * .5f, h = spec.Height * .5f, d = spec.ReliefDepth;
        bool floor = normal.Z > .45f, ceiling = normal.Z < -.45f;
        bool masonry = id is "sunburst" or "lancet" or "lattice";
        var recess = new Vector4(.085f, .11f, .145f, 1);
        var aged = masonry ? new Vector4(.68f, .51f, .34f, 1) : new Vector4(.38f, .47f, .54f, 1);
        var edge = new Vector4(.98f, .96f, .88f, 1);
        var metal = Vector4.Lerp(aged, edge, rng.Range(.15f, .72f));
        // Alpha zero marks the opaque, self-lit enamel inlay. It is converted to a UV2
        // flag on upload, so inlays can share a single material and batch with the frame.
        var lens = new Vector4(1, 1, 1, 0);
        Vector3 P(Vector2 v, float z) => spec.Origin + right * (w * v.X) + up * (h * (1 + v.Y)) + normal * (d * z);
        void Strip(Vector2 a, Vector2 b, Vector2 c, Vector2 e, float z0, float z1, Vector4 tint)
        {
            var p = P(a,z0);
            var q = P(b,z0);
            var t = P(c,z1);
            var s = P(e,z1);
            float length = Vector3.Distance(p,q) * spec.UvScale;
            float width = Vector3.Distance(p,s) * spec.UvScale;
            AddFlatQuad(mesh, p,q,t,s,normal, new(0,0), new(length,0), new(length,width), new(0,width), tint);
        }
        void Band(Vector2[] path, float outer, float inner, float z0, float z1, Vector4 tint)
        {
            for (int i = 0; i < path.Length; i++)
            {
                var a = path[i];
                var b = path[(i+1) % path.Length];
                Strip(a * outer,b * outer,b * inner,a * inner,z0,z1,tint);
            }
        }
        // A trapezoid in section, including chamfered ends. Thickness is uniform in world
        // units regardless of panel aspect ratio. Both the web and the crown catch light.
        void Rib(Vector2 a, Vector2 b, float width, float back, float front, Vector4 tint)
        {
            var v = Vector2.Normalize((b - a) * new Vector2(w,h));
            Vector2 offset = new Vector2(-v.Y, v.X) * (width * Math.Min(w,h)) / new Vector2(w,h);
            Vector2 inset = v * (width * .48f * Math.Min(w,h)) / new Vector2(w,h);
            var o = offset * .54f;
            var c = a + inset;
            var e = b - inset;
            Strip(a-offset,b-offset,e-o,c-o,back,front,aged);
            Strip(b+offset,a+offset,c+o,e+o,back,front,metal);
            Strip(a+offset,a-offset,c-o,c+o,back,front,recess);
            Strip(b-offset,b+offset,e+o,e-o,back,front,aged);
            Strip(c-o,e-o,e+o,c+o,front,front,tint);
        }

        Vector2[] frame = id switch
        {
            "lancet" when !floor && !ceiling =>
                [new(-1,-1),new(1,-1),new(1,.28f),new(.85f,.57f),new(.48f,.82f),new(0,1),
                 new(-.48f,.82f),new(-.85f,.57f),new(-1,.28f)],
            "carapace" => [new(-.97f,-.62f),new(0,-1),new(.97f,-.62f),new(.97f,.62f),new(0,1),new(-.97f,.62f)],
            "lattice" => [new(-1,-1),new(1,-1),new(1,1),new(-1,1)],
            _ => [new(-.76f,-1),new(.76f,-1),new(1,-.76f),new(1,.76f),new(.76f,1),
                  new(-.76f,1),new(-1,.76f),new(-1,-.76f)]
        };
        frame = RoundOutline(frame, new(w,h), Math.Min(3.8f, .085f*Math.Min(w,h)));
        Band(frame,1,.968f,.04f,.38f,recess);
        Band(frame,.968f,.908f,.38f,.76f,metal);
        Band(frame,.908f,.89f,.76f,.81f,edge);
        Band(frame,.89f,.854f,.81f,.05f,recess);
        // Socketed fasteners on the flat returns. Taper both the socket and the bolt head so
        // the hardware has a readable silhouette without another material or draw call.
        if (id is "conduit" or "heat_sink" or "lattice")
        {
            float radius = Math.Min(w,h) * .048f;
            foreach (int s in new[] {-1,1})
            foreach (int t in new[] {-1,1})
            {
                var pos = P(new Vector2(.92f*s,.63f*t),.31f);
                AddPrism(mesh,pos,right,up,normal,radius,radius*.81f,d*.54f,8,spec.UvScale,recess,capBottom:false);
                AddPrism(mesh,pos+normal*(d*.54f),right,up,normal,
                    radius*.66f,radius*.52f,d*.14f,6,spec.UvScale,edge,capBottom:false);
            }
        }
        if (floor)
        {
            // Inlaid paving leaves the walking surface readable, with paired end keys.
            foreach (int s in new[] { -1, 1 })
                Rib(new(-.25f,s*.90f),new(.25f,s*.90f),.067f,.18f,1, masonry ? edge : lens);
            return;
        }
        if (id is "conduit" or "heat_sink")
        {
            bool vent = id == "heat_sink" ? rng.NextFloat() > .2f : rng.NextFloat() > .76f;
            int count = vent ? 7 : 3;
            for (int i = 0; i < count; i++)
            {
                float y = -.56f + i * 1.12f / (count - 1);
                if (vent)
                {
                    // Individually pitched slats with a polished return lip.
                    Strip(new(-.49f,y-.073f),new(.49f,y-.073f),new(.49f,y+.05f),new(-.49f,y+.05f),.17f,.82f,metal);
                    Strip(new(-.49f,y+.05f),new(.49f,y+.05f),new(.49f,y+.08f),new(-.49f,y+.08f),.82f,.47f,edge);
                }
                else
                {
                    float x = .47f + i * .105f;
                    float end = .42f + i * .105f;
                    Vector2 Local(float px, float py) => new(px*w,(1+py)*h);
                    RaisedRib(mesh,spec,[Local(-x,-.64f),Local(-x,.32f),Local(-x+.25f,end),Local(.26f,end)],
                        .039f*Math.Min(w,h),.08f*d,.52f*d,metal);
                }
            }
            foreach (int s in new[] { -1, 1 })
            {
                float x = vent ? s * .56f : s * .79f;
                Rib(new(x,-.68f),new(x,.68f),.078f,.06f,.84f,metal);
                Rib(new(x,-.48f),new(x,ceiling ? .48f : -.22f),.031f,.8f,.96f,lens);
            }
            if (!vent)
            {
                Rib(new(.41f,-.75f),new(.41f,.73f),.153f,.08f,.85f,aged);
                for (int i = 0; i < 5; i++)
                    Rib(new(.26f,-.53f+i*.225f),new(.56f,-.53f+i*.225f),.048f,.7f,1,i == 3 ? lens : edge);
            }
            return;
        }
        if (id == "lattice")
        {
            for (int i = -2; i <= 2; i++)
            {
                float v = i * .31f;
                Rib(new(v,-.86f),new(v,.86f),.045f,0,.58f,metal);
                Rib(new(-.86f,v),new(.86f,v),.036f,.12f,.81f,i == 2 && ceiling ? lens : edge);
            }
            return;
        }

        // Radiating lancets, sun disks and organic shells share a segmented boss. The
        // circular hub is independent of the aspect ratio of the outer tracery.
        int rays = id == "carapace" ? 6 : id == "sunburst" ? 12 : 8;
        float shift = id == "lancet" ? .26f : 0;
        Vector2 Pt(float angle, float radius) => new(MathF.Sin(angle) * radius * Math.Min(1,h/w),
            shift + MathF.Cos(angle) * radius * Math.Min(1,w/h));
        if (id == "lancet")
        {
            Band(frame,.82f,.79f,.08f,.60f,aged);
            Band(frame,.79f,.75f,.60f,.04f,metal);
            foreach (int s in new[] { -1,1 })
            {
                for (int i = 0; i < 4; i++)
                {
                    float y = -.68f + i * .22f;
                    Rib(new(s*.51f,y-.08f),new(s*.67f,y+.08f),.035f,.04f,.51f,metal);
                }
            }
            foreach (int s in new[] { -1,1 })
            {
                Rib(new(s*.34f,-.86f),new(s*.34f,-.06f),.073f,0,.79f,edge);
                Rib(new(s*.65f,-.86f),new(s*.65f,.26f),.043f,0,.67f,aged);
            }
        }
        for (int i = 0; i < rays; i++)
        {
            float a = MathF.Tau * i / rays, k = MathF.PI / rays;
            float length = id == "lancet" ? .39f : (i % 2 == 0 ? .81f : .61f);
            var tip = Pt(a,length);
            var start = Pt(a,.17f);
            var left = Pt(a-k*.91f,.31f);
            var rightTip = Pt(a+k*.91f,.31f);
            var ridge = Pt(a,.30f);
            Strip(left,start,ridge,tip,.08f,.77f,i%2 == 0 ? metal : aged);
            Strip(start,rightTip,tip,ridge,.08f,.77f,edge);
            Strip(Pt(a-k,.17f),Pt(a+k,.17f),Pt(a+k,.095f),Pt(a-k,.095f),.08f,.85f,metal);
            var c = P(Pt(0,0),.9f);
            AddTriangle(mesh,c,P(Pt(a-k,.095f),.85f),P(Pt(a+k,.095f),.85f),normal,normal,normal,
                Vector2.Zero,Vector2.UnitX,Vector2.UnitY,lens,lens,lens);
        }
    }
}
