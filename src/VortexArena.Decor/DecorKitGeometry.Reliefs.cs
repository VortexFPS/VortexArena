using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    // RGB stores linear pigment. On rigid kit parts alpha selects a response
    // inside the shared shader, so the inlay never needs a separate draw.
    private static readonly Vector4 Gold = new(.98f,.56f,.105f,.25f);
    private static readonly Vector4 Brass = new(.54f,.245f,.052f,.25f);
    private static readonly Vector4 Bronze = new(.23f,.086f,.026f,.25f);
    private static readonly Vector4 Lacquer = new(.68f,.042f,.012f,.25f);

    // Bas-relief coordinates stay inside a single solver-approved rectangle.
    // The depth argument is always a fraction of the allowed relief.
    private sealed partial class Relief(DecorMeshData mesh, DecorModuleSpec s)
    {
        private readonly DecorMeshData _mesh = mesh;
        private readonly DecorModuleSpec _s = s;
        private float W => _s.Width*.5f;
        private float H => _s.Height;
        private float U => Math.Min(2.7f, Math.Min(_s.Width,H)/145);
        private Vector3 Point(Vector2 p, float z) =>
            _s.Origin + _s.Right*p.X + _s.Up*p.Y + _s.Normal*(_s.ReliefDepth*z);

        private void Box(float x0,float x1,float y0,float y1,float back,float front,Vector4 color) =>
            AddDressedBox(_mesh,_s.Origin,_s.Right,_s.Normal,_s.Up,x0,x1,
                back*_s.ReliefDepth,front*_s.ReliefDepth,y0,y1,_s.UvScale,color);
        private void Plate(Vector2[] path,float back,float front, Vector4 color) =>
            AddExtruded2DPolygon(_mesh,_s.Origin,_s.Right,_s.Up,_s.Normal,path,
                back*_s.ReliefDepth,front*_s.ReliefDepth,_s.UvScale,color,capBack:false);
        private void Stud(Vector2 p,float radius,float back,float front, Vector4 color,int sides=8) =>
            AddPrism(_mesh,Point(p,back),_s.Right,_s.Up,_s.Normal,radius,radius*.86f,
                (front-back)*_s.ReliefDepth,sides,_s.UvScale,color,capBottom:false);
        private void Line(Vector2[] path,float radius,float back,float front,Vector4 color) =>
            RaisedRib(_mesh,_s,path,radius,back*_s.ReliefDepth,front*_s.ReliefDepth,color);

        // Two ruled facets along a quadratic curve. Each feather, leaf or vein
        // has a changing cross section and its own ridge to catch grazing light.
        private void Stroke(Vector2 a, Vector2 control, Vector2 b, float start, float middle, float end,
            float back, float front, Vector4 color, int steps = 10)
        {
            Vector3 left = default, center = default, right = default;
            var shade = color * new Vector4(.68f,.62f,.58f,1);
            for (int i=0; i<=steps; i++)
            {
                float t = (float)i/steps;
                var p = Vector2.Lerp(a,control,t);
                var q = Vector2.Lerp(control,b,t);
                var v = Vector2.Lerp(p,q,t);
                var tangent = q-p;
                if (tangent.LengthSquared() < 1e-7f) tangent = b-a;
                float width = Math.Min(start+(end-start)*t + (middle-(start+end)*.5f)*4*t*(1-t),
                    Math.Max(start,Math.Max(middle,end)));
                var offset = new Vector2(-tangent.Y,tangent.X) * (Math.Max(.04f,width)/tangent.Length());
                var l = Point(v+offset,back);
                var c = Point(v,front);
                var r = Point(v-offset,back);
                if (i > 0)
                {
                    AddFlatQuad(_mesh,left,l,c,center,_s.Normal,Vector2.Zero,Vector2.UnitX,Vector2.One,Vector2.UnitY,color);
                    AddFlatQuad(_mesh,center,c,r,right,_s.Normal,Vector2.Zero,Vector2.UnitX,Vector2.One,Vector2.UnitY,shade);
                }
                left=l;
                center=c;
                right=r;
            }
        }

        internal void Crane()
        {
            // Draw in a local illustration frame. Only the long trailing winds
            // stretch with the wall. Body, neck and feathers keep their aspect.
            float extent = Math.Min(W*.80f,H*.655f);
            float cy = H*.43f;
            var rng = new DecorRng(_s.Seed);
            float x0 = rng.Range(-.065f,.065f) * W;
            Vector2 P(float x,float y) => new(x0+x*extent,cy+y*extent);
            var ivory = new Vector4(1,.87f,.54f,.25f);
            var warm = new Vector4(1,.70f,.24f,.25f);
            var black = new Vector4(.058f,.031f,.024f,.25f);
            void Feather(Vector2 start, Vector2 ctrl,Vector2 end, float width,float z,Vector4 color) =>
                Stroke(start,ctrl,end,.002f*extent,width*extent,.0005f*extent,z-.075f,z,color);

            // Fine wind ribbons thread behind the bird and over the empty field.
            float reach = W*.81f;
            for (int i=0; i<3; i++)
            {
                float y = H*((H>=264 && W>172 ? .17f : .12f) + i*.045f);
                Stroke(new(-reach,y),new(-W*.3f,y+H*.19f),new(W*.19f,y+H*.093f),.01f,1.1f*U,.03f,
                    .04f,.235f,Brass,16);
                Stroke(new(W*.19f,y+H*.093f),new(W*.48f,y+H*.22f),new(reach,y+H*.16f),
                    .04f,.93f*U,.02f,.04f,.236f,Gold,12);
            }
            // Far wing fans up and out from the shoulder.
            for (int i=0;i<9;i++)
            {
                float t = i/8f;
                Feather(P(-.10f,-.02f),P(.14f-.12f*t,.02f+.22f*t),P(.43f-.35f*t,.31f+.22f*t),
                    .034f,.32f+i*.013f,i%2==0 ? Brass : Gold);
            }
            for (int i=0; i<4; i++)
                Feather(P(-.10f,-.014f*i),P(-.53f,-.04f-.02f*i),P(-.94f+.055f*i,-.25f-.024f*i),
                    .014f,.45f+i*.011f, i==1 ? ivory : Gold);
            // The near wing changes from russet secondaries to long gilt tips.
            for (int i=0;i<13;i++)
            {
                float t = i/12f;
                Feather(P(-.045f+.08f*t,.01f),P(-.56f+.17f*t,-.13f+.27f*t),
                    P(-.77f+.57f*t,.04f+.51f*t), .049f-.012f*t, .50f+i*.012f, i%3==0 ? warm : Gold);
            }
            for (int i=0;i<8;i++)
            {
                float t = i/7f;
                Feather(P(-.03f,.008f),P(-.30f,-.01f+.09f*t),P(-.48f+.29f*t,.06f+.21f*t),
                    .031f,.66f+i*.013f,i%2==0 ? ivory : warm);
            }
            // Tapered body, long S-neck, crimson crown, eye and needle beak.
            Feather(P(-.41f,-.03f),P(-.08f,-.065f),P(.13f,.018f),.078f,.83f,warm);
            Stroke(P(.01f,-.025f),P(.21f,-.098f),P(.325f,.072f),
                .065f*extent,.047f*extent,.026f*extent,.69f,.86f,ivory);
            Stroke(P(.325f,.072f),P(.436f,.24f),P(.587f,.245f),
                .026f*extent,.022f*extent,.024f*extent,.69f,.86f,ivory);
            Feather(P(.517f,.222f),P(.59f,.263f),P(.69f,.249f),.04f,.87f,black);
            Feather(P(.555f,.27f),P(.598f,.306f),P(.661f,.26f),.014f,.89f,Lacquer);
            Feather(P(.632f,.241f),P(.735f,.252f),P(.922f,.268f),.014f,.88f,Gold);
            Stud(P(.621f,.255f),extent*.008f,.85f,.97f,ivory);
        }
    }
}
