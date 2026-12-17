using System.Numerics;

namespace VortexArena.Decor;

internal readonly record struct ServiceLintel(Vector3 Origin, Vector3 Normal, Vector3 Right,
    float Width, float Height, float LeftPost, float RightPost, int WallId)
{
    // Look for the service chase directly beneath a horizontal supply. Only
    // the exposed part of that chase can carry the bar and its two hangers.
    internal static bool TryFit(PipeMount pipe,List<InterpretedSurfaceRun> surfaces,DecorFieldSampler sampler,
        out ServiceLintel result)
    {
        result = default;
        float radius = Vector3.Distance(pipe.Ring[0],pipe.Start);
        if (pipe.Axis.Z != 0 || pipe.Length < 180 || radius < 22) return false;
        var middle = pipe.Start+pipe.Axis*(pipe.Length*.5f);
        foreach (var wall in surfaces)
        {
            if (wall.Class != SurfaceClass.Wall || wall.IsPatch || Math.Abs(wall.Normal.Z)>.001f ||
                Math.Abs(Vector3.Dot(wall.Normal,pipe.Axis))>.001f ||
                !wall.DominantMaterial.Contains("panel-q20",StringComparison.OrdinalIgnoreCase)) continue;
            var n = wall.Normal;
            var r = Vector3.Cross(n,Vector3.UnitZ);
            float depth = Vector3.Dot(middle-wall.Center,n);
            if (depth-radius is < 3 or > 16 || wall.BoundsMax.Z-middle.Z < radius ||
                wall.BoundsMax.Z-middle.Z > 2*radius) continue;
            float h = Math.Min(56,2*radius);
            var centre = middle-n*depth-Vector3.UnitZ*(6.45f*radius);
            bool Support(float x,float z)
            {
                var p = centre+r*x+Vector3.UnitZ*z;
                return Vector3.DistanceSquared(p,Vector3.Clamp(p,wall.BoundsMin,wall.BoundsMax)) < .001f &&
                    sampler.HasBacking(p,n,7.5f);
            }
            bool Section(float x)
            {
                for (int j=-3;j<=3;j++) if (!Support(x,j*h/6)) return false;
                return true;
            }
            if (!Section(0)) continue;
            float Extent(int sign)
            {
                float x=0;
                while (x<Math.Min(pipe.Length,185) && Section(sign*(x+8))) x+=8;
                return x-3;
            }
            float left = Extent(-1), right = Extent(1);
            if (Math.Min(left,right)<48 || left+right<165) continue;
            float Post(float x)
            {
                float z = h*.5f;
                while (z+6<radius*5.45f && Support(x-8,z+6) && Support(x,z+6) && Support(x+8,z+6)) z+=6;
                return z-h*.5f<24 ? 0 : z;
            }
            result = new(centre+r*((right-left)*.5f),n,r,left+right,h,Post(14-left),Post(right-14),wall.Id);
            return true;
        }
        return false;
    }
}

public static partial class DecorKitGeometry
{
    internal static void AddServiceLintel(DecorMeshData mesh,ServiceLintel lintel,string style,float wear)
    {
        var o = lintel.Origin;
        var n = lintel.Normal;
        var r = lintel.Right;
        var z = Vector3.UnitZ;
        float w = lintel.Width*.5f, h = lintel.Height*.5f;
        bool track = style=="installation";
        bool shrine = style is "sun_temple" or "deco_tower";
        bool fire = style is "stone_keep" or "infernal";
        bool hive = style=="hive";
        var accent = ServiceEnamel(style);
        var baseCoat = shrine ? Patina : track ? Gunmetal : fire ? new Vector4(.107f,.051f,.023f,.25f)
            : hive ? new Vector4(.15f,.05f,.053f,.75f) : new Vector4(.023f,.074f,.132f,.25f);
        var edge = fire || shrine ? BronzeEdge : track ? Ceramic : Pewter;
        void Slab(float a,float b,float low,float high,float rear,float face,Vector4 paint) =>
            AddDressedBox(mesh,o,r,n,z,a,b,rear,face,low,high,MachineUv,paint);
        void Plate(Vector2[] p,float back,float front,Vector4 paint) =>
            AddExtruded2DPolygon(mesh,o,r,z,n,p,back,front,MachineUv,paint);
        // The ends turn up toward the register. The black kick below the
        // chamfer keeps the header legible over a darker doorway.
        Plate([new(-w,h),new(w,h),new(w,6-h),new(w-9,-h),new(9-w,-h),new(-w,6-h)],-.17f,2.3f,Gasket);
        Slab(-w,w,h-7,h,1.77f,5.91f,baseCoat);
        Slab(9-w,w-9,-h,6-h,1.93f,6.37f,baseCoat);
        Slab(10-w,w-10,3-h,5-h,6.16f,6.74f,edge);
        foreach (int sign in new[]{-1,1})
        {
            float x = sign*(w-14);
            float top = sign<0 ? lintel.LeftPost : lintel.RightPost;
            if (top>0)
            {
                Slab(x-8,x+8,h-1,top,-.1f,4.19f,baseCoat);
                Slab(x-3,x+3,h+2,top,4,5.18f,edge);
                Slab(x-6,x+6,top-8,top,4.06f,6.21f,accent);
            }
            Slab(x-10,x+10,6-h,h-5,1.99f,6.33f,baseCoat);
            foreach (float at in new[]{h-10,11-h})
                AddPrism(mesh,o+r*x+z*at+n*6.1f,r,z,n,2.87f,2.43f,1.2f,6,MachineUv,edge,capBottom:false);
        }
        float span = w-26;
        if (track)
        {
            Plate([new(-span,h-8),new(span,h-8),new(span,1),new(span-16,7-h),
                new(-span+14,7-h),new(-span,-2)],2.11f,5.48f,Ceramic);
            Plate([new(-span,3),new(-.45f*span,3),new(16,h-8),new(span,h-8),
                new(span,6),new(15,6),new(-.43f*span,-8),new(-span+7,-8)],5.24f,5.94f,Oxblood);
            Slab(-span+9,-.56f*span,-3,.52f,5.81f,6.16f,IceBlue);
        }
        else if (shrine)
        {
            Slab(-span,span,6-h,h-7,2.03f,4.58f,Patina);
            Slab(-span,span,-1.8f,1.8f,4.26f,5.58f,BronzeEdge);
            for (int j=-3; j<=3; j++)
            {
                float x = j*8;
                Plate([new(j*4-2,7-h),new(x-2,h-7),new(x+2,h-7),new(j*4+2,7-h)],4.15f,6.18f,BronzeEdge);
            }
            Plate([new(-10,0),new(0,14),new(10,0),new(0,-14)],6,7.3f,JadeInlay);
        }
        else if (fire)
        {
            // The firebox is asymmetrical. The remaining stone voussoirs
            // have chipped lower edges, while the entire rear plate stays intact.
            for (int i=0; i<6; i++)
            {
                float x = -span+6+i*span*.128f;
                Slab(x-3,x+3,7-h,h-9,2.2f,3,new(1,.197f,.019f,0));
                Slab(x+4,x+7,6-h,h-7,2.17f,6.68f,baseCoat);
            }
            float chip = wear*13;
            float start = -.21f*span;
            Plate([new(start,h-7),new(span,h-7),new(span,6-h),new(17,6-h),
                new(8,6-h+chip),new(2,6-h+chip*.73f),new(-5,6-h),new(start,6-h)],2.15f,5.47f,baseCoat);
            Slab(start+3,span,h-11,h-8,5.18f,6.31f,accent);
        }
        else
        {
            Slab(-span,span,6-h,h-7,2.17f,4.91f,baseCoat);
            var p = o+n*4.85f;
            AddPrism(mesh,p-r*span,n,z,r,2.39f,2.39f,2*span,10,MachineUv,edge);
            foreach (int sign in new[]{-1,1})
            {
                float x = sign*span*.78f;
                Slab(x-5,x+5,6-h,h-7,4.02f,7.42f,accent);
            }
        }
    }
}

public static partial class DecorKitGeometry
{
    // Turn the front of a broad gallery header onto the soffit. Both leaves
    // are clipped to their own backing so a projecting vent interrupts only
    // the face, without losing the continuous underside.
    internal static bool AddServiceCanopy(DecorMeshData mesh,Vector3 a,Vector3 b,Vector3 n,
        DecorFieldSampler sampler,string style)
    {
        float length = Vector3.Distance(a,b);
        var along = (b-a)/length;
        var up = Vector3.UnitZ;
        int count = (int)MathF.Ceiling(length/10);
        float step = length/count;
        var paint = style switch
        {
            "installation" => Oxblood,
            "sun_temple" or "deco_tower" => Patina,
            "brassworks" => new Vector4(.021f,.067f,.136f,.25f),
            "hive" => new Vector4(.15f,.055f,.053f,.25f),
            _ => new Vector4(.095f,.047f,.022f,.25f)
        };
        var rim = style is "sun_temple" or "stone_keep" or "infernal" or "deco_tower" ? BronzeEdge : Brushed;
        bool emitted = false;
        foreach (bool face in new[] {false,true})
        {
            // The front is on the wall, the return on the horizontal stone.
            var forward = face ? n : -up;
            var across = face ? up : -n;
            var origin = a + across*(face ? .5f : 30);
            bool Supported(float x)
            {
                for (int i=0; i<=4; ++i)
                    if (!sampler.HasBacking(origin+along*x+across*(1+i*9),forward,7.5f)) return false;
                return true;
            }
            int start = 0;
            for (int i=0; i<=count; ++i)
            {
                if (i<count && Supported((i+.5f)*step)) continue;
                float left = start*step+5, right = i*step-5;
                start=i+1;
                if (right-left<144) continue;
                emitted=true;
                void Part(float lo,float hi,float y,float height,float back,float depth,Vector4 finish) =>
                    AddDressedBox(mesh,origin,along,forward,across,lo,hi,back,depth,y,y+height,MachineUv,finish);
                Part(left,right,0,38,-.16f,3.42f,Gunmetal);
                Part(left+1,right-1,3,31,3.12f,5.36f,paint);
                Part(left,right,.32f,2.49f,3.04f,5.98f,rim);
                Part(left+1,right-1,33,4,3.15f,5.99f,Pewter);
                int bays = Math.Clamp((int)MathF.Round((right-left)/180),1,6);
                float pitch = (right-left)/bays;
                for (int j=0; j<bays; ++j)
                {
                    float x = left+j*pitch;
                    if (!face)
                    {
                        Part(x+9,x+pitch-9,11,14,5,5.82f,Gasket);
                        Part(x+20,x+pitch-20,16,3,5.65f,6.33f,style=="installation" ? IceBlue : rim);
                    }
                    if (j==0) continue;
                    Part(x-6,x+6,.36f,37,4.8f,6.94f,paint);
                    foreach(float y in new[]{7,30})
                        AddPrism(mesh,origin+along*x+across*y+forward*6.81f,along,across,forward,1.89f,1.6f,.61f,
                            6,MachineUv,rim,capBottom:false);
                }
            }
        }
        return emitted;
    }
}
