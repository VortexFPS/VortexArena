using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    private sealed partial class Relief
    {
        private static readonly Vector4 Heartwood = new(.31f,.093f,.031f,.75f);
        private static readonly Vector4 Porphyry = new(.163f,.132f,.20f,.75f);

        // Stack horizontal profiles over the same shaft. Each row describes
        // the half-width, elevation, face depth and material of the band
        // immediately above. The chamfers turn the light at low view angles.
        private void Moulding(float x,float z,float r,
            params (float Span,float Height,float Depth,Vector4 Tint)[] rings)
        {
            Vector3 At(int i,int side,bool front)
            {
                var ring=rings[i];
                return Point(new(x+side*r*ring.Span,z+r*ring.Height),front ? ring.Depth : .18f);
            }
            for (int i=1;i<rings.Length;i++)
            {
                void Quad(Vector3 a,Vector3 b,Vector3 c,Vector3 d,Vector3 outward) =>
                    AddFlatQuad(_mesh,a,b,c,d,outward,Vector2.Zero,Vector2.UnitX,Vector2.One,
                        Vector2.UnitY,rings[i-1].Tint);
                var left = At(i,-1,true);
                var right = At(i,1,true);
                var priorLeft = At(i-1,-1,true);
                var priorRight = At(i-1,1,true);
                Quad(priorLeft,priorRight,right,left,_s.Normal);
                Quad(At(i-1,-1,false),priorLeft,left,At(i,-1,false),-_s.Right);
                Quad(At(i-1,1,false),priorRight,right,At(i,1,false),_s.Right);
            }
        }

        // An engaged post occupies the complete approved strip, including a
        // splayed stone foot and the springer that takes the load overhead.
        internal void Column(float x,float r,float bottom,float top,bool chapel)
        {
            float h=top-bottom;
            if(h<5*r) return;
            var body=chapel ? Onyx : Cedar;
            var core=chapel ? Porphyry : Heartwood;
            Box(x-r*.76f,x+r*.76f,bottom,top,.01f,.61f,body);
            if (chapel)
            {
                // Flanking rolls and narrow bronze fillets frame the rounded
                // face. These continue through the neck to the springing.
                foreach(int d in new[]{-1,1})
                {
                    float t=x+d*.69f*r;
                    Duct([new(t,bottom),new(t,top)],r*.19f,.48f,.73f,core);
                    float u=x+d*.485f*r;
                    Box(u-r*.039f,u+r*.039f,bottom,top,.5f,.72f,Brass);
                }
                Duct([new(x,bottom),new(x,top)],r*.46f,.598f,.856f,core);
            }
            else
            {
                Duct([new(x,bottom),new(x,top)],r*.744f,.59f,.829f,core);
                foreach(int d in new[]{-1,1})
                {
                    float t=x+d*.598f*r;
                    Box(t-r*.041f,t+r*.041f,bottom,top,.66f,.824f,Cedar);
                }
            }

            Moulding(x,bottom,r,(1,0,.95f,Slate),(1,.39f,.95f,Brass),(.98f,.46f,.971f,body),
                (.97f,1.3f,.936f,core),(.88f,1.62f,.885f,Brass),(.91f,1.74f,.948f,Gold),
                (.91f,1.86f,.946f,Bronze),(.75f,1.99f,.822f,body));
            Moulding(x,top,r,(.75f,-1.74f,.805f,core),(.84f,-1.31f,.911f,Gold),
                (.95f,-1.16f,.973f,Bronze),(.89f,-1.02f,.934f,Brass),
                (.94f,-.43f,.95f,Gold),(1,-.31f,.994f,body),(1,0,.995f,body));
            if(chapel)
            {
                // Acanthus fans curl out of the neck and resolve at the corner
                // of the abacus. The small lancet is cut into the bell below.
                foreach(int side in new[]{-1,1})
                {
                    Stroke(new(x,top-1.16f*r),new(x+side*.38f*r,top-.54f*r),new(x+side*.84f*r,top-.45f*r),
                        .01f,.152f*r,.01f,.908f,.999f,Gold,5);
                    Stroke(new(x+side*.59f*r,top-2.52f*r),new(x+side*.58f*r,top-1.65f*r),new(x,top-1.31f*r),
                        .01f,.095f*r,.02f,.69f,.966f,Brass,6);
                }
            }
            else
            {
                foreach(int d in new[]{-1,1})
                    Stud(new(x+d*.64f*r,top-.738f*r),.105f*r,.93f,.999f,Gold,6);
                Stud(new(x,top-.738f*r),.241f*r,.936f,.994f,Bronze,8);
            }
        }

        private void Tower(bool chapel)
        {
            var body=chapel ? Onyx : Cedar;
            var face=chapel ? Porphyry : Heartwood;
            float r=Math.Min(W*.318f,H*.07f);
            float b=1.84f*r, top=H-1.86f*r;
            float x=W-r;
            Box(-W,W,0,b,.01f,.73f,body);
            Box(-W,W,b*.75f,b*.88f,.718f,.875f,Brass);
            Box(-W,W,top,H,.012f,.697f,body);
            Box(-W,W,top,top+.26f*r,.61f,.92f,Brass);
            // On a tall timber return a hollow, round-topped recess reads
            // as yet another entrance. Run the two posts through to a
            // shared header over a recessed cedar back instead.
            float shoulder=chapel ? top-Math.Min(H*.185f,4.79f*r) : top;
            if (!chapel)
            {
                Box(-x,x,b,top,.01f,.28f,Cedar);
                Box(-x+.73f*r,x-.73f*r,b,top,.26f,.37f,Heartwood);
                Box(-W,W,top-.61f*r,top,.55f,.92f,Heartwood);
                Box(-W,W,top-.53f*r,top-.43f*r,.88f,.97f,Brass);
            }
            foreach(int side in new[]{-1,1})
            {
                float px=side*x;
                Column(px,r,b,shoulder,chapel);
                if (!chapel)
                {
                    Box(side*W,px-side*1.34f*r,top-1.02f*r,top-.42f*r,.21f,.878f,Heartwood);
                    Box(px-.39f*r,px+.39f*r,top-1.54f*r,top+.59f*r,.69f,.965f,Cedar);
                    Stud(new(px,top-.746f*r),.221f*r,.94f,1,Gold);
                    continue;
                }
                Box(px-.673f*r,px+.673f*r,shoulder,top,.01f,.574f,body);
                Vector2 start = new(px,shoulder);
                Vector2 control = new(px,top-r*2.67f);
                Vector2 end = new(0,top-.14f*r);
                Stroke(start,control,end,.8f*r,.49f*r,.38f*r,.11f,.86f,face,12);
                Stroke(start,control,end,.21f*r,.23f*r,.12f*r,.717f,.942f,Brass,12);
            }

            float span=x-.75f*r;
            float rail=b+Math.Min(.118f*H,3.42f*r);
            Box(-span,span,rail-.361f*r,rail,.013f,.642f,body);
            Box(-span,span,rail-.074f*r,rail,.586f,.758f,Brass);
            if(chapel)
            {
                float y=rail+r*.56f;
                var niche=Lancet(0,y,span*.807f,shoulder+.633f*r);
                Plate(niche,.008f,.139f,Onyx);
                Rebate(niche,.29f*r,(0,.096f,Slate),(.35f,.548f,Porphyry),
                    (.48f,.54f,Brass),(.65f,.58f,Porphyry),(1,.02f,Onyx));
                // Cast a tall taper down the central bay from a single ruby
                // roundel. Its pointed ends follow the geometry of the niche.
                float size=span*.64f;
                float center=shoulder-3.12f*r;
                Stud(new(0,center),size,.134f,.526f,Bronze,20);
                Stud(new(0,center),size*.80f,.512f,.664f,new(.36f,.018f,.012f,.25f),20);
                foreach(int side in new[]{-1,1})
                    Stroke(new(0,center-.47f*size),new(side*size*.78f,center-1.31f*size),
                        new(0,y+(center-y)*.376f),r*.031f,r*.098f,.025f,.144f,.714f,Brass,9);
            }
            else
            {
                Box(-span,span,rail-.99f*r,rail-.84f*r,.01f,.48f,Cedar);
                foreach(int side in new[]{-1,1})
                {
                    float px=side*span*.712f;
                    Box(px-.114f*r,px+.114f*r,b,rail,.004f,.627f,Heartwood);
                    Box(px-.18f*r,px+.18f*r,rail-.94f*r,rail-.63f*r,.584f,.697f,Brass);
                }
            }
        }
    }
}
