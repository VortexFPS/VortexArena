using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    private sealed partial class Relief
    {
        // One continuous coordinate frame per aperture. The interior shader sees
        // exactly the same landscape on both sides of an intervening mullion.
        private void Pane(Vector2[] outline,Vector2 center,Vector3 rim,Vector3 glow,float finish)
        {
            const float depth = .135f;
            var min = outline.Aggregate(Vector2.Min);
            var size = outline.Aggregate(Vector2.Max)-min;
            Vector2 Uv(Vector2 v) => (v-min)/size;
            var c = Point(center,depth);
            for (int i=0;i<outline.Length;i++)
            {
                var a = outline[i];
                var b = outline[(i+1)%outline.Length];
                AddTriangle(_mesh,Point(a,depth),Point(b,depth),c,_s.Normal,_s.Normal,_s.Normal,
                    Uv(a),Uv(b),Uv(center),new(rim,finish),new(rim,finish),new(glow,finish));
            }
        }

        // Sweep a rebated frame over a closed contour. Each bevel, reveal and
        // projecting lip shares vertices at the corners of the previous course.
        // Unlike nested line strokes this leaves solid, shaded side returns.
        private void Rebate(Vector2[] path, float width,
            params (float Offset,float Depth,Vector4 Colour)[] profile)
        {
            int n = path.Length;
            var outward = new Vector2[n];
            float area = 0;
            for (int i=0;i<n;i++)
            {
                var a = path[i];
                var b = path[(i+1)%n];
                var v = b-a;
                outward[i] = Vector2.Normalize(new Vector2(v.Y,-v.X));
                area += a.X*b.Y-a.Y*b.X;
            }
            if (area<0) for (int i=0;i<n;i++) outward[i] = -outward[i];
            var joint = new Vector2[n];
            for (int i=0;i<n;i++)
            {
                var a = outward[(i+n-1)%n];
                var b = outward[i];
                joint[i] = (a+b)/Math.Max(.5f,1+Vector2.Dot(a,b));
            }
            Vector3 Station(int index,int tier) =>
                Point(path[index]+joint[index]*(width*profile[tier].Offset),profile[tier].Depth);
            float u=0;
            for(int i=0;i<n;i++)
            {
                int j=(i+1)%n;
                float end=u+Vector2.Distance(path[i],path[j])*_s.UvScale;
                var axis = _s.Right*outward[i].X + _s.Up*outward[i].Y;
                float v=0;
                for(int k=1;k<profile.Length;k++)
                {
                    float dx=(profile[k].Offset-profile[k-1].Offset)*width;
                    float dy=(profile[k].Depth-profile[k-1].Depth)*_s.ReliefDepth;
                    float top=v+MathF.Sqrt(dx*dx+dy*dy)*_s.UvScale;
                    AddFlatQuad(_mesh,Station(i,k-1),Station(j,k-1),Station(j,k),Station(i,k),
                        _s.Normal*dx-axis*dy,new(u,v),new(end,v),new(end,top),new(u,top),profile[k].Colour);
                    v=top;
                }
                u=end;
            }
        }

        private static Vector2[] RoundWindow(float halfWidth, float bottom, float top, float radius)
        {
            var path = new List<Vector2>();
            for (int corner=0; corner<4; corner++)
            {
                float x = corner is 1 or 2 ? radius-halfWidth : halfWidth-radius;
                float y = corner < 2 ? top-radius : bottom+radius;
                for (int i=0; i<=8; i++)
                {
                    float a = (corner+i/8f)*MathF.PI*.5f;
                    path.Add(new(x+radius*MathF.Cos(a),y+radius*MathF.Sin(a)));
                }
            }
            return path.ToArray();
        }

        private static readonly Vector4 Limestone = new(.74f,.63f,.46f,.75f);
        private static readonly Vector4 Clay = new(.295f,.084f,.037f,.75f);
        private static readonly Vector4 Seal = new(.022f,.036f,.031f,.25f);

        internal void Greenhouse(bool principal, int silhouette)
        {
            var rng = new DecorRng(_s.Seed);
            float gap = Math.Min(W*.21f,H*.134f);
            float w = W-gap;
            float bottom = H*(principal ? .124f : .17f);
            float top = H*(principal ? .866f : .818f);
            float h = top-bottom;
            float radius = Math.Min(w*.46f,h*(principal ? .29f : .31f));
            float gauge = Math.Min(gap*.86f,14*U);
            var opening = RoundWindow(w,bottom,top,radius);
            var center = new Vector2(w*rng.Range(-.39f,.39f),bottom+h*.58f);
            Pane(opening,center,new(.003f,.026f,.024f),new(.037f,.27f,.189f),.4375f);
            // The bronze glazing shoe sits inside a thick, curved ceramic seat.
            // Leave the recess walls exposed at glancing angles.
            Rebate(opening,gauge,(-.05f,.065f,Seal),(-.05f,.38f,Seal),(.04f,.51f,Brass),
                (.13f,.53f,Bronze),(.13f,.32f,Seal),(.22f,.32f,Clay),(.25f,.74f,Clay),
                (.37f,.87f,Limestone),(.72f,.89f,Limestone),(.78f,.84f,Limestone),
                (.78f,.58f,Clay),(.92f,.58f,Bronze),(1,.48f,Limestone),(1,.01f,Clay));

            // One high clerestory breaks into smaller lights. Only selected posts
            // reach the floor. Keep the central prospect open across the room.
            int bays = Math.Clamp((int)MathF.Ceiling(2*w/(principal ? 112 : 139)),2,6);
            float level = bottom+h*(silhouette==2?.70f:.75f);
            float step = 2*(w-radius)/(bays-.48f);
            for (int i=1;i<bays;i++)
            {
                float x = step*(i-bays*.5f);
                bool full = bays<=3 || i%2==1;
                float z = full ? bottom : level;
                float half = U*(full?1.43f:1.09f);
                Box(x-half,x+half,z,top,.125f,.52f,Seal);
                Box(x-.36f*half,x+.36f*half,z,top,.51f,.59f,Brass);
                foreach(float y in new[]{z+2.2f*U,top-2.2f*U})
                    Box(x-1.43f*half,x+1.43f*half,y-1.25f*U,y+1.25f*U,.36f,.63f,Bronze);
            }
            Box(-w,w,level-1.38f*U,level+1.38f*U,.17f,.62f,Seal);
            Box(-w,w,level+.71f*U,level+1.36f*U,.58f,.69f,Brass);
            float sill = bottom-gauge;
            float run = w-radius;
            Box(-run,run,sill,bottom-gauge*.24f,.25f,.931f,Limestone);
            Box(-run,run,sill,sill+.14f*gauge,.919f,.984f,Brass);
            if (principal)
            {
                // A split apron returns up at either end. Cast hinges mark its
                // actual ends instead of a repeating bolt texture.
                foreach(int side in new[]{-1,1})
                {
                    float x = side*run;
                    float cut = x*.534f;
                    Plate([new(x,sill),new(cut,sill),new(cut*.77f,sill+.38f*gauge),
                        new(x,sill+.38f*gauge)],.921f,.977f,Bronze);
                    Stud(new(x*.925f,sill+.21f*gauge),.13f*gauge,.966f,1,Gold,6);
                }
            }
        }
    }
}
