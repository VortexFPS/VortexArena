using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    private sealed partial class Relief
    {
        // Two quadratics share a point at the crown. The gradient stays in the
        // glass while the leadwork and gilded archivolt project into the room.
        private static Vector2[] Lancet(float x,float bottom,float width,float top)
        {
            float spring = top - Math.Min(width*1.61f,(top-bottom)*.55f);
            List<Vector2> path = [new(x-width,bottom)];
            var left = new Vector2(x-width,spring);
            var apex = new Vector2(x,top);
            for (int i=0;i<=9;i++)
            {
                float t = i/9f;
                var control = new Vector2(x-width,spring+(top-spring)*.54f);
                path.Add(Vector2.Lerp(Vector2.Lerp(left,control,t),Vector2.Lerp(control,apex,t),t));
            }
            for (int i=9;i>=0;i--) path.Add(new(2*x-path[i].X,path[i].Y));
            return path.ToArray();
        }

        internal void Tracery(bool infernal, int silhouette)
        {
            var stone = new Vector4(.105f,.084f,.149f,.75f);
            var gutter = new Vector4(.038f,.024f,.073f,.25f);
            var rim = infernal ? new Vector3(.12f,.013f,.005f) : new Vector3(.028f,.008f,.090f);
            var glow = infernal ? new Vector3(1,.22f,.012f) : new Vector3(.39f,.127f,.69f);
            float extent = Math.Min(H*.329f,W*.64f);
            float spacing = extent + 8*U;
            float baseY = H*.085f, apex = H*.906f;
            float light = H*(.43f + silhouette*.045f);
            void Window(float x,float span,float high,float ray,float weight)
            {
                var arch = Lancet(x,baseY,span,high);
                // Keep every pane in unit UVs. These three material codes
                // select the two side lights and the brighter central rose.
                Pane(arch,new(x,ray),rim,glow,x < 0 ? .53125f : x > 0 ? .59375f : .5625f);
                float band = Math.Min(span*.36f,7.8f*weight);
                Rebate(arch,band,(-.08f,.05f,gutter),(-.08f,.38f,gutter),(.11f,.51f,stone),
                    (.19f,.56f,Brass),(.25f,.57f,Gold),(.32f,.47f,Brass),
                    (.32f,.37f,gutter),(.49f,.37f,gutter),(.56f,.67f,stone),
                    (.70f,.82f,stone),(.81f,.82f,Brass),(1,.69f,stone),(1,.015f,gutter));
            }
            Window(0,extent,apex,light,U);
            foreach (int side in new[]{-1,1})
            {
                float remaining = W-spacing;
                if (remaining > 23*U)
                {
                    float span = Math.Min((remaining-11*U)*.48f,extent*.55f);
                    Window(side*(spacing+remaining*.5f),span,H*.76f,H*.39f,U*.68f);
                    float sx = side*(spacing+remaining*.5f);
                    // Each side light divides under its own shouldered arch.
                    if (span > 12*U)
                    {
                        foreach(int direction in new[]{-1,1})
                            Line(Lancet(sx+direction*.385f*span,baseY,.377f*span,H*.61f),
                                .79f*U,.16f,.48f,gutter);
                        Box(sx-.70f*span,sx+.70f*span,H*.34f,H*.34f+1.1f*U,.17f,.39f,Brass);
                    }
                }
                float offset = side*extent*.405f;
                var inner = Lancet(offset,baseY,.39f*extent,H*.63f);
                // A slender bifurcation returns into each central light. The
                // lead branches begin at the central shaft, never in free air.
                var trunk = new Vector2(0,H*.35f);
                var spring = new Vector2(offset+side*.345f*extent,H*.37f);
                Stroke(trunk,new(offset,H*.592f),spring,.91f*U,1.79f*U,.61f*U,.21f,.42f,gutter,16);
                Stroke(trunk,new(offset,H*.58f),spring,.13f*U,.58f*U,.12f*U,.42f,.55f,Brass,16);
                Stroke(new(0,H*.63f),new(side*extent*.33f,H*.77f),new(side*extent*.675f,H*.724f),
                    1.43f*U,1.90f*U,.92f*U,.25f,.56f,gutter,14);
                Line(inner,2.05f*U,.18f,.55f,gutter);
                Line(inner,.54f*U,.53f,.70f,Brass);
                // A bundled shaft, gilded collar and projecting abacus under
                // each springer give the arch a clear load path into the sill.
                float x = side*spacing;
                float z = apex-Math.Min(extent*1.61f,(apex-baseY)*.55f);
                if(!infernal && z>40*U)
                    Column(x,8*U,0,z,true);
                else
                {
                    Box(x-6*U,x+6*U,0,z,.025f,.66f,stone);
                    foreach (int slot in new[]{-1,0,1})
                    {
                        float flute = x+slot*3.5f*U;
                        Line([new(flute,0),new(flute,z)],1.69f*U,.61f,.85f,slot==0?Brass:stone);
                    }
                    Box(x-8*U,x+8*U,0,10*U,.41f,.92f,gutter);
                    Box(x-8*U,x+8*U,9*U,10.3f*U,.84f,.96f,Gold);
                    Capital(x,z,side,5*U,apex,true);
                }
                // Bundles separate above the capital, echoing the arch profile.
                Stroke(new(x,z),new(x-side*U,H*.77f),new(side*extent*.22f,apex),
                    2.85f*U,3.2f*U,.24f*U,.41f,.73f,stone,15);
                Stroke(new(x,z),new(x-side*U,H*.77f),new(side*extent*.22f,apex),
                    .85f*U,.98f*U,.12f*U,.72f,.85f,Brass,15);
            }
            float y = H*.63f, radius = Math.Min(extent*.35f,H*.142f);
            Vector2[] jewel = [new(0,y-radius),new(-radius*.64f,y),new(0,y+radius),new(radius*.64f,y),new(0,y-radius)];
            Line([new(0,y+radius),new(0,apex)],1.8f*U,.17f,.46f,Brass);
            Line(jewel,2.6f*U,.41f,.72f,gutter);
            Line(jewel,.77f*U,.71f,.88f,Gold);
            for(int i=0;i<8;i++)
            {
                float a = i*MathF.PI*.25f;
                var p = new Vector2(0,y);
                var v = new Vector2(MathF.Cos(a)*.55f,MathF.Sin(a)*.84f)*radius;
                var petal = infernal ? new Vector3(1,.35f,.04f) :
                    i%2==0 ? new(.33f,.64f,1) : new(.96f,.15f,.47f);
                Stroke(p,p+v*.71f,p+v,U*.19f,radius*.089f,.1f,.27f,.4f,new(petal,.5f),5);
            }
            Stud(new(0,y),radius*.21f,.46f,.92f,Gold,8);
            Stud(new(0,y),radius*.13f,.89f,.96f,new(1,.77f,.38f,.5f),8);
            Box(-W,W,0,5*U,.01f,.73f,gutter);
            Box(-W,W,4*U,5*U,.71f,.83f,Gold);
        }

        // A blind arcade is opaque. Recessed stone and a fine copper rail
        // echo the main window without a second source of coloured light.
        internal void BlindArcade(float spring,float stock)
        {
            float w = Math.Min(W-4.7f*stock,H*1.18f);
            float low = H*.17f;
            float high = spring-stock*1.64f;
            float wa = w*.391f;
            float wb = w*.227f;
            float gauge = Math.Min(stock*.53f,wb*.26f);
            void Light(float x,float span,float top)
            {
                var curve = Lancet(x,low,span,top);
                Plate(curve,.014f,.176f,Onyx);
                Rebate(curve,gauge,(0,.13f,Slate),(.02f,.45f,Slate),(.26f,.68f,Onyx),
                    (.31f,.81f,Brass),(.54f,.81f,Brass),(.64f,.68f,Onyx),
                    (.81f,.53f,Onyx),(1,.19f,Slate),(1,.015f,Slate));
            }
            Light(0,wa,high);
            foreach(int side in new[]{-1,1})
            {
                Light(side*w*.714f,wb,high-stock*1.68f);
                float x = side*(wa+wb*.22f);
                float top=high-stock*3.28f;
                float shaft=Math.Min(1.47f*gauge,.15f*(top-low));
                Column(x,shaft,low,top,true);
                // Each mullion divides into two different vaults. One rises
                // to the main crown, the other meets a lower side chapel.
                foreach(int d in new[]{-1,1})
                {
                    float u=d>0 ? side*w*.714f : 0;
                    float z=d>0 ? high-stock*1.68f : high;
                    var endPoint=new Vector2(u,z);
                    Stroke(new(x,top),new(x,top+(z-top)*.79f),endPoint,
                        shaft*.71f,shaft*.62f,shaft*.39f,.383f,.90f,Porphyry,8);
                    Stroke(new(x,top),new(x,top+(z-top)*.79f),endPoint,
                        shaft*.13f,shaft*.15f,shaft*.064f,.79f,.944f,Brass,8);
                }
            }
            float end=W-stock*1.62f;
            Box(-end,end,low-stock,low,.01f,.61f,Onyx);
            Box(-end,end,low-stock*.29f,low,.56f,.82f,Brass);
        }

        internal void Pennant(float x,float width, float y,bool ember)
        {
            var cloth = ember ? new Vector4(.036f,.053f,.23f,.75f) : new Vector4(.34f,.009f,.031f,.75f);
            float len = .64f*H;
            Box(x-width*1.18f,x+width*1.18f,y-U,y+U,.03f,.64f,Brass);
            Plate([new(x-width,y),new(x-width*.93f,y-len*.78f),new(x-width*.62f,y-len*.68f),
                new(x-width*.56f,y-len*.91f),new(x-width*.31f,y-len*.80f),new(x,y-len),
                new(x+width*.46f,y-len*.72f),new(x+width*.69f,y-len*.88f),new(x+width,y-len*.66f),
                new(x+width,y)],.03f,.22f,cloth);
            Line([new(x-width*.86f,y-4*U),new(x-width*.79f,y-len*.53f),new(x,y-len*.65f),
                new(x+width*.79f,y-len*.53f),new(x+width*.86f,y-4*U)],.83f*U,.2f,.38f,Gold);
            float mid=y-.32f*len;
            Line([new(x,mid+len*.2f),new(x,mid-len*.18f)],U,.18f,.42f,Gold);
            foreach (int side in new[]{-1,1})
                Stroke(new(x,mid-len*.1f), new(x+side*width*.08f,mid),new(x+side*width*.58f,mid+.08f*len),
                    .1f,1.7f*U,.1f,.24f,.43f,Gold);
        }
    }
}
