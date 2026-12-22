using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    private sealed partial class Relief
    {
        internal void Knee(string theme, float x, float y, int side, float stock, float head, bool supported)
        {
            // The gusset and terminal block share the spring of the bracket.
            // A cantilever terminates in a bolted shoe against the original wall.
            float radius = head-y;
            // Leave room for the projected half-width at the angled tendon root.
            float foot = supported ? .25f*stock : y-stock;
            if (theme == "hive")
            {
                var ivory = new Vector4(.76f,.47f,.26f,.75f);
                var bone = new Vector4(.38f,.152f,.080f,.75f);
                var marrow = new Vector4(.29f,.019f,.035f,.25f);
                for (int i=0;i<3;i++)
                {
                    float z = foot+(y-foot)*(.15f+.32f*i);
                    var root = new Vector2(x+side*stock*.69f,z);
                    var tip = new Vector2(x-side*radius*(.61f+.5f*i),head-radius*(.48f-.21f*i));
                    Stroke(root,new(x-side*stock*.22f,head-.44f*radius),tip,
                        stock*.22f,stock*.48f,.075f,.55f+i*.036f,.84f+i*.045f,i==1 ? ivory : bone);
                }
                Stroke(new(x,foot),new(x-side*stock*.11f,head),new(x-side*radius*1.4f,head),
                    stock*.19f,stock*.24f,.1f,.73f,.985f,marrow);
                return;
            }
            float reach = radius*1.13f;
            var steel = new Vector4(.082f,.119f,.158f,.25f);
            var paint = theme switch
            {
                "installation" => new Vector4(.66f,.034f,.011f,.25f),
                "canopy_lab" => new Vector4(.76f,.77f,.62f,.75f),
                "brassworks" or "tideglass" => new Vector4(.043f,.32f,.29f,.25f),
                _ => new Vector4(.62f,.26f,.042f,.25f)
            };
            var cap = new Vector4(.59f,.57f,.49f,.25f);
            float a = x+side*1.31f*stock;
            float b = x-side*1.31f*stock;
            Plate([new(a,y-stock),new(a,head+stock),new(x-side*reach,head+stock),
                new(x-side*reach,head-stock),new(b,y-stock*.23f),new(b,y-stock)],.03f,.72f,steel);
            Line([new(x,y-.77f*stock),new(x,y),new(x-side*radius,head),new(x-side*reach,head)],
                stock*.58f,.72f,.96f,paint);
            Box(a,b,y-stock*1.33f,y-stock*.39f,.71f,.97f,steel);
            Box(a,b,y-stock*1.30f,y-stock*1.12f,.93f,.985f,paint);
            foreach(int sign in new[]{-1,1})
                Stud(new(x+sign*.82f*stock,y-.77f*stock),.20f*stock,.965f,1,cap,6);
        }

        internal void Hanging(float x,float width,float top,float height)
        {
            var silk = new Vector4(.92f,.63f,.22f,.75f);
            var pale = new Vector4(1,.83f,.55f,.75f);
            var cloth = new Vector4(.027f,.047f,.175f,.75f);
            float rod = Math.Min(2.2f*U,width*.19f);
            Box(x-width-rod,x+width+rod,top-rod,top+rod,.055f,.79f,Brass);
            // A split pair of drapes with a flared opening, scalloped lower
            // hems and cool alternating fold normals. A row of narrow loops
            // physically ties each leaf to the projecting brass rail.
            foreach(int hand in new[]{-1,1})
            {
                const int folds=14;
                Vector3 Gather(int k,bool hem)
                {
                    float t=(float)k/folds;
                    float u=hem ? .159f+.815f*t : .028f+.942f*t;
                    float z=hem ? top-height*(.89f+.093f*t+.018f*MathF.Cos(t*9+hand)) : top;
                    float crease = MathF.Cos(t*18.85f+hand*.46f);
                    return Point(new(x+hand*width*u,z),.32f+crease*(hem ? .138f : .102f));
                }
                for(int i=0;i<folds;i++)
                {
                    float t=i/(float)folds;
                    var a=Gather(i,false);
                    var b=Gather(i+1,false);
                    var c=Gather(i+1,true);
                    var d=Gather(i,true);
                    AddFlatQuad(_mesh,a,b,c,d,_s.Normal,new(t,1),new(t+1f/folds,1),
                        new(t+1f/folds,0),new(t,0),cloth);
                }
                for(int i=0;i<3;i++)
                {
                    float axis=x+hand*width*(.13f+i*.36f);
                    Box(axis-.45f*rod,axis+.45f*rod,top-rod*2.6f,top+rod*1.44f,.28f,.84f,cloth);
                    Stud(new(axis,top),rod*.32f,.83f,.93f,Gold,6);
                }
                // A spray of climbing plum blossoms on the left, one smaller
                // spray on the other side. Never bridge the split with a stem.
                Vector2 Q(float u,float v) => new(x+hand*width*u,top-height*v);
                float shift = hand==1 ? -.23f : .11f;
                var root = Q(.88f,.711f+shift);
                var bend = Q(.42f,.53f+shift);
                var tip = Q(.26f,.367f+shift);
                Stroke(root,bend,tip,U*.77f,.66f*U,.09f,.49f,.56f,silk);
                Stroke(Q(.59f,.585f+shift),Q(.62f,.45f+shift),Q(.79f,.358f+shift),
                    U*.52f,U*.42f,.10f,.48f,.56f,silk);
                foreach(var (u,v,scale) in new[]{(.30f,.39f,.104f),(.53f,.54f,.162f),(.76f,.39f,.111f)})
                {
                    var center = Q(u,v+shift);
                    float size = width*scale;
                    for(int petal=0;petal<5;petal++)
                    {
                        float a=petal*MathF.PI*.4f+u*2;
                        var axis = new Vector2(MathF.Cos(a),MathF.Sin(a))*size;
                        Stroke(center,center+axis*.7f,center+axis,.07f*size,.38f*size,.12f*size,
                            .55f,.63f,petal%2==0?silk:pale,3);
                    }
                    Stud(center,.23f*size,.61f,.69f,Brass,6);
                }
            }
        }

        internal void TimberHead(float head,float stock)
        {
            Box(-W,W,H-.54f*stock,H,.42f,.73f,Lacquer);
            Box(-W,W,H-.61f*stock,H-.54f*stock,.48f,.81f,Gold);
            Box(-W,W,head+.07f*stock,head+.50f*stock,.45f,.87f,Bronze);
            // A string of partially buried gilded beam ends belongs only
            // under the widest eaves. Count is bounded regardless of length.
            if (W < 117 || H < 132) return;
            int count = Math.Clamp((int)(2*W/32),6,17);
            float step = (2*W-6*stock)/count;
            float radius = Math.Min(step*.23f,stock*.39f);
            for (int i=0;i<count;i++)
            {
                float x = -W+3*stock+(i+.5f)*step;
                Box(x-radius,x+radius,head+.45f*stock,head+1.15f*stock,.48f,.91f,Lacquer);
                Box(x-radius*.68f,x+radius*.68f,head+.51f*stock,head+.73f*stock,.89f,.94f,Gold);
            }
        }

        internal void Capital(float x, float y, int side, float stock, float head,bool gothic)
        {
            float r = stock;
            float outer = x + side*r*1.34f;
            float inner = x - side*r*1.34f;
            float z = y+.07f*r;
            var column = gothic ? new Vector4(.13f,.112f,.166f,.25f) : new Vector4(.35f,.086f,.032f,.75f);
            // A stepped impost, a projecting cross-timber and a gilded end plate.
            Box(outer,inner,z-.75f*r,z+.43f*r,.43f,.98f,column);
            Box(outer,inner,z-.76f*r,z-.53f*r,.975f,.993f,Gold);
            Box(outer,inner,z+.21f*r,z+.43f*r,.978f,.989f,Brass);
            Stud(new(x,z-.13f*r),r*.30f,.977f,1,Gold,8);
            if (gothic)
            {
                foreach (int sign in new[]{-1,1})
                {
                    float t = x+sign*r*.71f;
                    Plate([new(t-.24f*r,z-.72f*r),new(t+.24f*r,z-.72f*r),new(t,z-1.39f*r)],
                        .93f,.995f,Gold);
                }
                return;
            }
            // The long shoe overlaps the curved arm. Keep the carved brass
            // rivets just proud of the lacquered column head.
            float span = Math.Min(r*2.86f,W*.43f);
            float t0 = head - .67f*r;
            Box(outer,x-side*span,t0,t0+.60f*r,.64f,.98f,column);
            Box(outer,x-side*span,t0,t0+.14f*r,.978f,.992f,Brass);
            Box(x-.67f*r,x+.67f*r,t0-.76f*r,t0+1.71f*r,.90f,.99f,Lacquer);
            Stud(new(x,t0+.43f*r),.41f*r,.975f,1,Gold);
        }
    }
}
