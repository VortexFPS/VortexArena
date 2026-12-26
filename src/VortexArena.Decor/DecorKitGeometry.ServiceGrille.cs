using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    // A shallow iron grate with the hot plate behind two tiers of bars.
    // The luminous faces are upward only, so the spill bake samples the
    // floor side of the opening and never illuminates the room below it.
    internal static void AddFurnaceApron(DecorMeshData mesh, Vector3 origin, Vector3 r, Vector3 n,
        float width, int seed)
    {
        float w = width*.5f;
        var z = Vector3.UnitZ;
        var iron = new Vector4(.038f,.026f,.021f,.25f);
        void Strip(float l,float h,float a,float b,float lo,float hi,Vector4 c) =>
            AddBox(mesh,origin,r,n,z,l,h,a,b,lo,hi,MachineUv,c);
        Strip(-w,w,0,48,.04f,.43f,Gasket);
        // Distribute temperature across the fuel bed. Joints hide behind the
        // crossbars. Vary the two sides independently to avoid a checker grid.
        int bays = Math.Clamp((int)MathF.Round((width-8)/11),4,16);
        float step = (width-8)/bays;
        Vector3 At(float x,float y) => origin+r*x+n*y+z*.53f;
        for (int i=0; i<bays; ++i)
        {
            float x = 4-w+step*i;
            float heat = .51f+.35f*MathF.Sin(i*1.27f+(seed&255));
            for (int j=0; j<2; j++)
            {
                float y = 4+20*j;
                float ember = j==0 ? .62f+heat*.52f : .91f-heat*.49f;
                AddFlatQuad(mesh,At(x,y),At(x+step,y),At(x+step,y+20),At(x,y+20),z,
                    Vector2.Zero,Vector2.UnitX,Vector2.One,Vector2.UnitY,new(ember,.22f*ember*ember,.008f,0));
            }
            if (i>0) Strip(x-1.6f,x+1.6f,3,45,1.15f,2.28f,iron);
        }
        foreach (float y in new[]{14,24,34})
            Strip(-w+3,w-3,y-1.25f,y+1.25f,.59f,1.48f,Gunmetal);
        foreach (float edge in new[]{-w,w-4})
            Strip(edge,edge+4,0,48,.38f,2.43f,iron);
        foreach (float y in new[]{0,44})
        {
            Strip(4-w,w-4,y,y+4,.38f,2.4f,iron);
            Strip(4-w,w-4,y+1.25f,y+2.3f,2.31f,2.52f,BronzeEdge);
            foreach (float x in new[]{2-w,w-2})
                AddPrism(mesh,origin+r*x+n*(y+2)+z*2.4f,r,n,z,1.27f,1.12f,.55f,6,MachineUv,BronzeEdge,capBottom:false);
        }
    }

    // An existing control box on a riser carries one open service cover.
    // The exposed wire ends and chipped rim disappear as wear is reduced.
    internal static void AddServiceDrum(DecorMeshData mesh, Vector3 origin, Vector3 r, Vector3 n,
        float width, float height, string style, float wear)
    {
        if (style is "installation" or "sun_temple" or "deco_tower" or "stone_keep" or "infernal")
        {
            AddRackCabinet(mesh,origin,r,n,width*.49f,height*.49f,style,wear);
            return;
        }
        var up = Vector3.UnitZ;
        var accent = ServiceEnamel(style);
        var cover = new Vector4(.024f,.078f,.151f,.25f);
        var edge = Brushed;
        float w = width*.49f, h = height*.49f;
        void Slab(float x0,float x1,float z0,float z1,float back,float front, Vector4 coat) =>
            AddDressedBox(mesh,origin,r,n,up,x0,x1,back,front,z0,z1,MachineUv,coat);
        Slab(-w,w,-h,h,-.18f,3.01f,Gasket);
        Slab(-w,w,h-18,h,2.33f,6.7f,cover);
        Slab(-w,w,-h,-h+12,2.35f,6.24f,cover);
        Slab(-w+4,w-4,h-17,h-15,6.5f,6.9f,edge);
        float left = -w+8, right = w-8;
        Slab(left,right,0,h-20,2.93f,4.1f,Gunmetal);
        Slab(left+1,right-1,7,h-22,4.05f,6.23f,cover);
        Slab(left+3,right-3,10,13,6.11f,6.53f,accent);
        // A broad, cylindrical control manifold, bedded in the dark backing.
        int sides = 12;
        var barrel = origin+n*3.55f+up;
        var copper = style == "brassworks" ? new Vector4(.7f,.164f,.028f,.25f) : accent;
        AddPrism(mesh,barrel-r*(w-2),n,up,r,2.86f,2.86f,2*w-4,sides,MachineUv,copper);
        for (int j=-1; j<=1; ++j)
            AddPrism(mesh,barrel+r*(j*(w-6)-1.8f),n,up,r,3.74f,3.74f,3.6f,sides,MachineUv,edge);
        foreach (int sign in new[]{-1,1})
        {
            Slab(sign*(w-7),sign*w,-h+11,h-17,2.8f,5.9f,cover);
            Slab(sign*(w-3),sign*(w-5),-h+16,h-21,5.58f,6.17f,edge);
            foreach (int end in new[]{-1,1})
                AddPrism(mesh,origin+r*sign*(w-4.1f)+up*end*(h-6.2f)+n*6.15f,r,up,n,
                    1.85f,1.66f,1.21f,6,MachineUv,edge,capBottom:false);
        }
        float baseZ = -h+13;
        if (wear < .22f)
            Slab(left,right,baseZ,-5,2.78f,5.4f,cover);
        else
        {
            for (int i=0; i<4; ++i)
            {
                float x = (i-1.5f)*6f;
                AddPrism(mesh,origin+r*x+n*3.88f+up*baseZ,r,n,up,1.2f,1.2f,-baseZ-2,
                    8,MachineUv,i == 2 ? copper : Pewter);
            }
            float tear = Math.Clamp(wear,.22f,.76f)*(-baseZ-6);
            AddExtruded2DPolygon(mesh,origin,r,up,n,[new(left,baseZ),new(right,baseZ),
                new(right,-6),new(right-5,-6),new(4,-tear),new(-2,-tear+1.8f),new(-6,-tear-5),
                new(-10,-tear+2),new(left,-8)],2.95f,5.84f,MachineUv,cover);
            Slab(left+4,right-4,baseZ+1.5f,baseZ+4,5.71f,6.26f,accent);
        }
    }

    internal static void AddSocketStrut(DecorMeshData mesh, Vector3 start, Vector3 right, Vector3 normal,
        float height, string style)
    {
        var z = Vector3.UnitZ;
        var steel = style is "brassworks" or "installation" ? Brushed : BronzeEdge;
        void Part(float width,float lo,float hi,float back,float face, Vector4 colour) =>
            AddDressedBox(mesh,start,right,normal,z,-width,width,back,face,lo,hi,MachineUv,colour);
        Part(8,0,height,-.17f,2.5f,Gunmetal);
        Part(4.56f,4,height-4,2.28f,4.92f,steel);
        Part(2.3f,6,height-6,4.72f,5.24f,Gunmetal);
        foreach (float at in new[]{9,height*.71f,height-9})
        {
            Part(9,at-7,at+7,1.65f,6.25f,ServiceEnamel(style));
            AddPrism(mesh,start+z*at+normal*6.1f,right,z,normal,2.58f,2.1f,1.17f,6,MachineUv,
                steel,capBottom:false);
        }
    }

    internal static void AddServiceBeam(DecorMeshData mesh, Vector3 a, Vector3 b, Vector3 n,
        float h, string style)
    {
        float length = Vector3.Distance(a,b);
        var r = (b-a)/length;
        var u = Vector3.UnitZ;
        var paint = ServiceEnamel(style);
        var metal = style switch
        {
            "stone_keep" or "infernal" => new Vector4(.126f,.072f,.046f,.25f),
            "sun_temple" or "deco_tower" => Patina,
            "brassworks" => new Vector4(.037f,.098f,.143f,.25f),
            _ => Gunmetal
        };
        void Beam(float lo, float hi, float z0, float z1, float offset, float depth, Vector4 coat) =>
            AddDressedBox(mesh,a,r,n,u,lo,hi,offset,depth,z0,z1,MachineUv,coat);
        Beam(0,length,.1f,h-.1f,-.25f,2.8f,metal);
        Beam(0,length,.1f,2.05f,1.9f,3.2f,Pewter);
        Beam(0,length,h-2.56f,h,1.9f,3.6f,paint);
        int count = Math.Clamp((int)MathF.Round(length/155),2,9);
        float step = length/count;
        for (int j=0; j<count; ++j)
        {
            float x = (j+.5f)*step;
            if (style is "brassworks" or "installation")
            {
                // At the far end of a gallery the fascia can project to just
                // four pixels. Leave a broad lens between the return lips.
                Beam(x-.32f*step,x+.32f*step,h*.215f,h*.755f,2.4f,3.25f,Gasket);
                Beam(x-.29f*step,x+.29f*step,h*.317f,h*.663f,3.1f,3.89f,RailLight(style));
            }
            if (j==0) continue;
            float joint = j*step;
            Beam(joint-7,joint+7,.4f,h-.3f,2.1f,4.84f,metal);
            Beam(joint-4.3f,joint+4.3f,1.15f,h-1,4.31f,5.54f,paint);
            AddPrism(mesh,a+r*joint+u*h*.5f+n*5.4f,r,u,n,2.1f,1.96f,.94f,6,MachineUv,Brushed,capBottom:false);
        }
    }

    // The fracture is an absence in the upper coat. The actual source wall,
    // a dark inner plate, recessed machinery and intact ribs stay behind it.
    internal static void AddServiceGrille(DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 n,
        float width, float height, string style, float wear, int seed)
    {
        bool furnace = style is "stone_keep" or "infernal";
        bool shrine = style is "sun_temple" or "deco_tower";
        bool vector = style == "installation";
        var rng = new DecorRng(seed);
        var z = Vector3.UnitZ;
        float w = Math.Min(91,width*.48f), h = Math.Min(96,height*.48f);
        var accent = ServiceEnamel(style);
        var casing = furnace ? new Vector4(.19f,.105f,.056f,.75f)
            : shrine ? new Vector4(.43f,.285f,.14f,.75f)
            : vector ? new Vector4(.56f,.57f,.58f,.25f) : new Vector4(.047f,.107f,.164f,.25f);
        var ferrule = furnace || shrine ? BronzeEdge : Pewter;
        var frame = shrine ? Patina : Gunmetal;
        void Bar(float left,float right,float bottom,float top,float back,float front,Vector4 coat) =>
            AddDressedBox(mesh,o,r,n,z,left,right,back,front,bottom,top,MachineUv,coat);
        void Plate(Vector2[] outline,float start,float end,Vector4 colour) =>
            AddExtruded2DPolygon(mesh,o,r,z,n,outline,start,end,MachineUv,colour);
        void Wire(Vector2 a,Vector2 b,float radius,Vector4 coat)
        {
            var t = r*(b.X-a.X)+z*(b.Y-a.Y);
            var along = Vector3.Normalize(t);
            AddPrism(mesh,o+r*a.X+z*a.Y+2.53f*n,Vector3.Cross(along,n),n,along,
                radius,radius,t.Length(),7,MachineUv,coat,true);
        }
        // Shield and casing have different heights and clipped shoulder corners.
        Plate([new(-w+9,-h),new(w-9,-h),new(w,-h+9),new(w,h-9),
            new(w-9,h),new(-w+9,h),new(-w,h-9),new(-w,-h+9)],-.11f,1.4f,Gasket);
        float left = -w+12, right = w*.13f, y = h-13;
        int slots = furnace ? 6 : 5;
        float pitch = (right-left)/slots;
        for (int i=0; i<slots; i++)
        {
            float x = left+i*pitch;
            float cut = furnace ? rng.Range(.05f,.26f)*y : 0;
            var light = furnace ? new Vector4(1,.16f+.13f*rng.NextFloat(),.012f,0)
                : shrine ? new Vector4(.054f,.57f,.37f,.5f) : Gasket;
            Bar(x+.5f,x+pitch-.5f,-y,y-cut,1.21f,1.76f,light);
            Bar(x-1.7f,x+1.7f,-y-.9f,y+1,1.15f,4.7f,ferrule);
        }
        Bar(right-2,right+2,-y-1,y+1,1.2f,4.7f,frame);
        if (furnace || shrine)
        {
            Bar(left-1,right+2,-.31f*y-2,-.31f*y+2,4.2f,5.92f,accent);
            Bar(left-1,right+2,.54f*y-2,.54f*y+2,4.2f,5.92f,accent);
        }
        else
        {
            int count = Math.Clamp((int)(2*y/12),5,10);
            for (int j=0; j<count; j++)
            {
                // Tilted metal blades have a real leading edge and a dark return.
                float span = 2*y/count;
                float at = -y+(j+.5f)*span;
                var tilt = Vector3.Normalize(n+z*.72f);
                var up = Vector3.Normalize(z-n*.72f);
                AddBox(mesh,o+z*at+n*3.4f,r,tilt,up,left-.5f,right+.5f,
                    -1.4f,1.4f,-2.78f,2.78f,MachineUv,j%3==1 ? frame : Pewter);
            }
        }

        float x0 = right+5, x1 = w-11, mid = (x0+x1)*.5f;
        float damage = wear < .05f ? 0 : Math.Clamp(.2f+wear,.23f,.82f);
        if (damage > 0)
        {
            // Three bent lines held by one terminal block. The upper and lower
            // cover plates conceal their ends and expose just the torn interval.
            for (int j=-1; j<=1; j++)
            {
                var colour = j == 0 ? accent : j < 0 ? ferrule : new Vector4(.075f,.28f,.29f,.25f);
                float x = mid+j*4;
                var a = new Vector2(x,-y*.86f);
                var b = new Vector2(x+3,-y*.16f);
                var c = new Vector2(x-2,y*.18f);
                var d = new Vector2(x-2,y*.86f);
                Wire(a,b,1.36f,colour);
                Wire(b,c,1.36f,colour);
                Wire(c,d,1.36f,colour);
            }
            float gap = y*.61f*damage, chip = rng.Range(-.12f,.12f)*y;
            Plate([new(x0,-y),new(x1,-y),new(x1,-gap+chip),new(mid+6,-gap-3),
                new(mid+2,-gap+2),new(mid-3,-gap+1),new(x0,-gap-5)],1.31f,5.4f,casing);
            Plate([new(x0,gap+1),new(mid-5,gap+4),new(mid+2,gap-1),new(mid+7,gap+5),
                new(x1,gap+chip),new(x1,y),new(x0,y)],1.31f,5.7f,casing);
            Bar(x0+2,x1-2,-.78f*y,-.71f*y,5.3f,6.11f,accent);
        }
        else Bar(x0,x1,-y,y,1.3f,5.3f,casing);

        foreach (int sign in new[]{-1,1})
        {
            Bar(-w+7,w-7,sign*(h-12),sign*h,1.22f,6.18f,casing);
            Bar(sign*w,sign*(w-11),-h+8,h-8,1.24f,6.21f,casing);
            Bar(-w+12,w-12,sign*(h-8),sign*(h-6),5.97f,6.62f,accent);
            foreach (int end in new[]{-1,1})
            {
                var pt = o+r*(sign*(w-6))+z*(end*(h-14))+n*6;
                AddPrism(mesh,pt,r,z,n,2.72f,2.66f,.39f,8,MachineUv,Gasket,capBottom:false);
                AddPrism(mesh,pt+n*.36f,r,z,n,1.98f,1.82f,.98f,6,MachineUv,ferrule,capBottom:false);
            }
        }
    }
}
