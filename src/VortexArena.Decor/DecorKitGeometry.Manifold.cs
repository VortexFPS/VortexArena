using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    private sealed partial class Relief
    {
        // An inset service pipe has a circular projected width and a flattened
        // depth. All stations of a bend share the same elliptical cross section.
        // There is no cylinder hidden inside the collision wall.
        private void Duct(Vector2[] path,float radius,float back,float front,Vector4 tint)
        {
            const int sectors = 9;
            var points = new Vector3[sectors+1];
            var prev = new Vector3[sectors+1];
            float offset = 0;
            for (int i=0; i<path.Length; i++)
            {
                Vector2 tangent = path[Math.Min(path.Length-1,i+1)]-path[Math.Max(0,i-1)];
                tangent = Vector2.Normalize(tangent);
                var across = new Vector2(-tangent.Y,tangent.X);
                float next = offset + (i == 0 ? 0 : (path[i]-path[i-1]).Length()*_s.UvScale);
                for (int j=0; j<=sectors; j++)
                {
                    float a = MathF.PI*j/sectors;
                    points[j] = Point(path[i]+across*(radius*MathF.Cos(a)),back+(front-back)*MathF.Sin(a));
                    if (i==0 || j==0) continue;
                    float edge = MathF.Sin((j-.5f)*MathF.PI/sectors);
                    float k = .48f+.52f*edge;
                    AddFlatQuad(_mesh,prev[j-1],points[j-1],points[j],prev[j],_s.Normal,
                        new(offset,(j-1f)/sectors),new(next,(j-1f)/sectors),
                        new(next,(float)j/sectors),new(offset,(float)j/sectors),tint*new Vector4(k,k,k,1));
                }
                offset=next;
                (points,prev)=(prev,points);
            }
        }

        internal void Manifold(string theme,int silhouette)
        {
            bool hive = theme=="hive";
            bool ember = theme is "infernal" or "foundry";
            bool archive = theme is "deco_tower" or "tideglass";
            float pipe = Math.Min(W*.185f,H*.105f);
            var iron = new Vector4(.05f,.093f,.144f,.25f);
            var copper = new Vector4(.68f,.202f,.055f,.25f);
            var enamel = new Vector4(.91f,.45f,.022f,.25f);
            var steel = new Vector4(.35f,.43f,.47f,.25f);
            var coat = hive ? new Vector4(.185f,.038f,.076f,.25f) : ember ? iron : new Vector4(.038f,.34f,.31f,.25f);
            var strap = hive ? new Vector4(.68f,.43f,.29f,.75f) : archive ? Gold : ember ? Brass : enamel;
            var lit = hive ? new Vector4(.91f,.142f,.028f,.50f) : ember ? new Vector4(1,.114f,.003f,.50f)
                : archive ? new Vector4(.09f,.83f,.43f,.50f) : new Vector4(.013f,.50f,.92f,.50f);
            float sign = silhouette == 1 ? -1 : 1;
            float x = -.56f*W, outlet = .61f*W;
            float mid = H*(silhouette == 2 ? .36f : .48f);
            float radius = pipe*1.52f;
            void Collar(float axis,float z,float span)
            {
                float a = axis-1.14f*span, b = axis+1.14f*span;
                Box(a,b,z-span*.27f,z+span*.27f,.06f,.77f,iron);
                Duct([new(axis,z-span*.20f),new(axis,z+span*.20f)],span*1.13f,.61f,.92f,strap);
                foreach(float t in new[]{-.84f,.84f})
                    Stud(new(axis+t*span,z),span*.12f,.76f,.992f,steel,6);
            }
            // A recessed cavity, terminal blocks and one returning elbow.
            Box(-W,W,0,5*U,.01f,.51f,iron);
            Box(-W,W,H-5*U,H,.01f,.51f,iron);
            Box(x-pipe*1.41f,x+pipe*1.41f,5*U,H-5*U,.02f,.16f,iron);
            List<Vector2> elbow = [new(x,mid)];
            for(int i=0;i<=8;i++)
            {
                float a = i*MathF.PI/16;
                elbow.Add(new(outlet-radius+radius*MathF.Sin(a),mid+sign*radius*(1-MathF.Cos(a))));
            }
            elbow.Add(new(outlet,sign>0?H:0));
            Duct(elbow.ToArray(),.68f*pipe,.035f,.54f,hive?coat:archive?Bronze:copper);
            Collar(outlet,sign>0 ? H-pipe : pipe,pipe*.69f);
            Duct([new(x,0),new(x,H)],pipe,.17f,.71f,archive ? lit : coat);
            Collar(x,H*.10f,pipe);
            Collar(x,H*.90f,pipe);
            if (!hive)
            {
                Collar(x,mid,pipe);
                float cx = .22f*W;
                Box(cx-1.04f*pipe,cx+1.04f*pipe,mid-pipe,mid+pipe,.035f,.48f,iron);
                Box(cx-.92f*pipe,cx+.92f*pipe,mid-.79f*pipe,mid+.79f*pipe,.45f,.64f,steel);
                Stud(new(cx,mid),pipe*.71f,.60f,.75f,iron,16);
                Stud(new(cx,mid),pipe*.47f,.71f,.93f,lit,16);
                if (archive)
                {
                    // Fluted risers flank the illuminated reservoir.
                    foreach(int side in new[]{-1,1})
                    for(int i=0;i<3;i++)
                    {
                        float a = x+side*pipe*(1.34f+.24f*i);
                        Box(a-.1f*pipe,a+.1f*pipe,0,H*(.84f-.126f*i),.11f,.82f,Brass);
                    }
                }
            }
            else
            {
                // A bone spiral wraps the column, then pulls away into a nest.
                for (int i=0; i<3; i++)
                {
                    float z = H*(.22f+.224f*i);
                    Stroke(new(x-pipe,z),new(x,z+.21f*pipe),new(x+pipe,z+pipe),
                        .08f*pipe,.22f*pipe,.09f*pipe,.69f,.96f,strap,15);
                }
                var center = new Vector2(.14f*W,H*.54f);
                float pod = Math.Min(.274f*W,.21f*H);
                Stud(center,pod*.98f,.17f,.54f,coat,16);
                Stud(center,pod*.65f,.52f,.68f,lit,12);
                foreach(int side in new[]{-1,1})
                for(int i=0;i<3;i++)
                {
                    float reach = 1.33f+i*.57f;
                    Stroke(center-new Vector2(0,pod*1.5f),center+new Vector2(side*pod*reach,0),
                        center+new Vector2(0,pod*1.73f),.61f*U,3.6f*U,.5f*U,
                        .46f+i*.043f,.85f+i*.047f,strap,14);
                }
            }
        }
    }
}
