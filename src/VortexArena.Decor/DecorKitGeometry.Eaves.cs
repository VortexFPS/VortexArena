using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    internal static DecorMeshData GenerateEaves(string theme, DecorModuleSpec spec,
        string material, DecorColorGrade grade,float? left,float? right)
    {
        var mesh = new DecorMeshData { MaterialName = material, ColorGrade = grade };
        new Relief(mesh,spec).Cornice(theme,left,right);
        mesh.RecalculateBounds();
        return mesh;
    }

    private sealed partial class Relief
    {
        internal static readonly Vector4 Cedar = new(.18f,.052f,.018f,.75f);
        private static readonly Vector4 Slate = new(.049f,.048f,.068f,.25f);
        private static readonly Vector4 Onyx = new(.069f,.052f,.086f,.75f);

        // The base course beds into the wall. Every course above it rests on
        // a narrower one. The exposed soffit and tile ends face down the room.
        internal void Cornice(string theme,float? left,float? right)
        {
            bool dojo = theme=="dojo", chapel = theme=="cathedral";
            var baseTint = chapel ? Onyx : Clay;
            var edge = chapel ? Brass : Limestone;
            var coping = chapel ? Slate : Limestone;
            void Course(float lo,float hi,float rear,float front,Vector4 tint)
            {
                Vector3 P(int side,float depth,float z)
                {
                    var cut = side<0 ? left : right;
                    float x=side*W;
                    if(cut is float tangent)
                        x+=side*(_s.ReliefDepth+1)+depth*_s.ReliefDepth*tangent;
                    return Point(new(x,z),depth);
                }
                void Face(float a,float b,float c,float d,Vector3 n) =>
                    AddFlatQuad(_mesh,P(-1,a,b),P(1,a,b),P(1,c,d),P(-1,c,d),n,
                        new(0,b*_s.UvScale),new(2*W*_s.UvScale,b*_s.UvScale),
                        new(2*W*_s.UvScale,(d+Math.Abs(c-a)*_s.Depth)*_s.UvScale),
                        new(0,(d+Math.Abs(c-a)*_s.Depth)*_s.UvScale),tint);
                Face(front,lo,front,hi,_s.Normal);
                Face(rear,lo,front,lo,-_s.Up);
                Face(rear,hi,front,hi,_s.Up);
                foreach(int side in new[]{-1,1})
                    if ((side<0 ? left : right)==null)
                        AddFlatQuad(_mesh,P(side,rear,lo),P(side,front,lo),P(side,front,hi),P(side,rear,hi),
                            _s.Right*side,Vector2.Zero,Vector2.UnitX,Vector2.One,Vector2.UnitY,tint);
            }
            if (dojo)
            {
                Course(0,H*.68f,.02f,.39f,Cedar);
                Course(0,H*.12f,.36f,.52f,Lacquer);
                Course(H*.41f,H*.64f,.33f,.72f,Lacquer);
                Course(H*.57f,H*.64f,.54f,.76f,Brass);
                if (H>=40)
                {
                    Course(H*.62f,H*.81f,.02f,.89f,Slate);
                    Course(H*.62f,H*.67f,.85f,.91f,Bronze);
                    TileRoof();
                }
                else
                {
                    // Under a gallery the carriers support the deck directly.
                    Course(H*.62f,H,.02f,.94f,Cedar);
                    Course(H*.73f,H*.96f,.92f,1,Lacquer);
                }
                TimberCorbels();
                return;
            }
            Course(0,H*.85f,.02f,.42f,baseTint);
            Course(H*.17f,H*.57f,.37f,.60f,edge);
            Course(H*.47f,H*.75f,.44f,.86f,baseTint);
            Course(H*.68f,H*.78f,.75f,.91f,edge);
            Course(H*.76f,H*.94f,.02f,.94f,coping);
            Course(H*.66f,H*.69f,.82f,.915f,Brass);
            Course(H*.15f,H*.22f,.51f,.61f,Brass);
            if (chapel) StoneCorbels();
        }

        // Each pan runs from a raised ridge against the wall to a scalloped
        // drip edge. Roll the joint up over the next pan and return the lip
        // beneath the ridge. Adjacent pans share their endpoints exactly.
        private void TileRoof()
        {
            int count=Math.Clamp((int)MathF.Round(2*W/27),4,54);
            float pitch=2*W/count;
            var glaze = new Vector4(.083f,.115f,.16f,.25f);
            ReadOnlySpan<float> x = [0,.07f,.16f,.25f,.32f,.48f,.66f,.84f,1];
            ReadOnlySpan<float> y = [.04f,.124f,.16f,.124f,.04f,.007f,0,.007f,.04f];
            for (int i=0;i<count;i++)
            {
                Vector3 prevRear=default,prevLip=default,prevBase=default;
                for (int j=0;j<x.Length;j++)
                {
                    float u=-W+(i+x[j])*pitch;
                    float lift=.047f*MathF.Pow(u/W,6);
                    var rear=Point(new(u,(.815f+lift+.78f*y[j])*H),.32f);
                    var lip=Point(new(u,(.716f+lift+y[j])*H),1);
                    var bottom=Point(new(u,(.584f+lift+.44f*y[j])*H),.914f);
                    if (j>0)
                    {
                        void Strip(Vector3 a,Vector3 b,Vector3 c,Vector3 d,Vector3 face,Vector4 tint) =>
                            AddFlatQuad(_mesh,a,b,c,d,face,Vector2.Zero,Vector2.UnitX,Vector2.One,Vector2.UnitY,tint);
                        Strip(prevRear,rear,lip,prevLip,_s.Up,j<5 ? glaze : Slate);
                        Strip(prevLip,lip,bottom,prevBase,_s.Normal,j==2 || j==3 ? glaze : Slate);
                        Strip(prevBase,bottom,Point(new(u,.70f*H),.80f),
                            Point(new(-W+(i+x[j-1])*pitch,.70f*H),.80f),-_s.Up,Slate);
                    }
                    prevRear=rear;
                    prevLip=lip;
                    prevBase=bottom;
                }
            }
        }

        // The shoulders share the wall beam, with fewer and heavier brackets
        // at roof height. Paired rafters sit inside each stepped cantilever.
        private void TimberCorbels()
        {
            int bays=Math.Clamp((int)MathF.Round(2*W/(H>=40?146:106)),1,8);
            float pitch=2*W/bays;
            float r=Math.Min(.44f*pitch,H*.99f);
            for (int i=0;i<bays;i++)
            {
                float x=-W+pitch*(i+.5f);
                Plate([new(x-.34f*r,0),new(x+.34f*r,0),new(x+.46f*r,.21f*H),
                    new(x+r,.42f*H),new(x+r,.54f*H),new(x-r,.54f*H),new(x-r,.42f*H),
                    new(x-.46f*r,.21f*H)],.24f,.766f,Cedar);
                Plate([new(x-.63f*r,.18f*H),new(x+.63f*r,.18f*H),new(x+.76f*r,.31f*H),
                    new(x+.76f*r,.37f*H),new(x-.76f*r,.37f*H),new(x-.76f*r,.31f*H)],.71f,.82f,Lacquer);
                Box(x-r*.28f,x+r*.28f,.04f*H,.31f*H,.72f,.85f,Brass);
                foreach(int side in new[]{-1,1})
                {
                    float t=x+side*r*.49f;
                    Box(t-r*.155f,t+r*.155f,.295f*H,.629f*H,.46f,.946f,Lacquer);
                    Stud(new(t,.445f*H),.088f*r,.932f,.982f,Gold,6);
                }
            }
        }

        private void StoneCorbels()
        {
            int count=Math.Clamp((int)(2*W/236),1,5);
            float step=2*W/count;
            for(int i=0;i<count;i++)
            {
                float x=-W+(i+.5f)*step;
                float span=Math.Min(step*.27f,H*.69f);
                Plate([new(x-span,H*.54f),new(x-span*.6f,H*.15f),new(x,0),
                    new(x+span*.6f,H*.15f),new(x+span,H*.54f)],.31f,.908f,Onyx);
                foreach(int side in new[]{-1,1})
                    Stroke(new(x,H*.086f),new(x+side*span*.19f,H*.36f),new(x+side*step*.497f,H*.47f),
                        .1f,span*.097f,.05f,.871f,.976f,Brass,6);
                Stud(new(x,H*.368f),span*.159f,.898f,.985f,Brass,6);
            }
        }

        // A low balcony rail is always backed by the fitted wall rectangle.
        // Never dress an open jump edge with bars that imply an obstacle.
        internal void GalleryRail(float stock, bool gothic)
        {
            float extent = W-2.52f*stock;
            float h = Math.Min(44,H*(gothic ? .235f : .214f));
            float post = Math.Min(2.92f,h*.083f);
            var dark = gothic ? Onyx : Cedar;
            var rail = gothic ? Brass : Lacquer;
            int bays = Math.Clamp((int)MathF.Round(extent*2/(gothic?59:86)),3,9);
            float step = 2*extent/bays;
            Box(-extent,extent,0,h*.15f,.14f,.87f,dark);
            Box(-extent,extent,h*.12f,h*.16f,.8f,.94f,Brass);
            Box(-extent,extent,h*.83f,h*.95f,.66f,.945f,rail);
            Box(-extent,extent,h*.935f,h*.968f,.76f,.96f,Gold);
            if (!gothic) Box(-extent,extent,h*.41f,h*.493f,.67f,.9f,Lacquer);
            for (int i=0;i<=bays;i++)
            {
                float x = -extent+step*i;
                Box(x-post,x+post,h*.1f,h,.51f,.989f,gothic?Onyx:Lacquer);
                Box(x-post*1.43f,x+post*1.43f,h*.11f,h*.27f,.71f,1,Brass);
                Box(x-post*1.25f,x+post*1.25f,h*.82f,h*.94f,.82f,.999f,Gold);
                if (!gothic)
                {
                    Stud(new(x,h*.19f),post*.51f,.96f,1,Gold,6);
                    continue;
                }
                if (i==bays) continue;
                // Each pair of ribs meets at one shared brass keystone.
                float mid = x+step*.5f;
                foreach (int d in new[]{-1,1})
                    Stroke(new(mid+d*step*.47f,h*.24f),new(mid+d*step*.47f,h*.63f),new(mid,h*.86f),
                        post*.76f,post*.48f,post*.29f,.7f,.94f,Brass,6);
                Stud(new(mid,h*.82f),post*.94f,.88f,.985f,Gold,4);
            }
        }

        internal void Shoji(float head,float stock,int hand)
        {
            float w = Math.Min(W*.57f,H*.78f);
            float x = hand*Math.Min(W*.094f,W-w-stock*4);
            float b = .125f*H, t = head-stock*1.94f;
            float trim = Math.Min(.68f*stock,(t-b)*.092f);
            Vector2[] opening = [new(x-w,b),new(x-w,t),new(x+w,t),new(x+w,b)];
            Pane(opening,new(x+w*.13f,(b+t)*.5f),new(.105f,.047f,.018f),new(.67f,.41f,.21f),.625f);
            Rebate(opening,trim,(-.08f,.085f,Cedar),(-.08f,.42f,Slate),(.12f,.61f,Bronze),
                (.28f,.77f,Cedar),(.60f,.77f,Cedar),(.66f,.67f,Gold),(.78f,.61f,Cedar),(1,.52f,Cedar),(1,.01f,Slate));
            // Two carefully fitted leaves, set at different depths within the
            // frame. The muntins share the same datum as the sliding handles.
            var u = Math.Min(trim*.16f,w*.044f);
            float z = b+(t-b)*.45f;
            foreach(int sign in new[]{-1,1})
            {
                float depth=sign==hand ? .41f : .3f;
                int bars=Math.Clamp((int)(w/29),2,5);
                for(int i=1;i<bars;i++)
                {
                    float px=x+sign*w*i/bars;
                    Box(px-u*.55f,px+u*.55f,b,t,.12f,depth,Cedar);
                }
                foreach(float level in new[]{b+.84f*(t-b),z})
                    Box(x,x+sign*w,level-u*.6f,level+u*.6f,.16f,depth+.075f,Cedar);
                Box(x,x+sign*w,b,b+.175f*(t-b),.15f,depth+.03f,Cedar);
                Box(x,x+sign*2.35f*u,b,t,.2f,depth+.16f,Bronze);
                Box(x+sign*1.06f*u,x+sign*1.92f*u,z-3.21f*u,z+2.8f*u,.4f,depth+.26f,Gold);
            }
            Box(x-w-trim*1.8f,x+w+trim*1.8f,b-trim,b-trim*.08f,.13f,.95f,Cedar);
            Box(x-w-trim*1.5f,x+w+trim*1.5f,b-trim,b-trim*.72f,.93f,1,Brass);
        }
    }
}
