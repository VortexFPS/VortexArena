using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    private static readonly Vector4 Oxblood = new(.39f,.016f,.007f,.25f);

    // The cable bundle bends as a single harness. Adjacent stations share a
    // frame and a ring, so there are no capped cylinders or gaps at a turn.
    private static void Loom(DecorMeshData mesh,Vector3 start,Vector3 r,Vector3 n,Vector3 along,
        float width,float length,float radius,int lanes)
    {
        Vector4[] colours = [Pewter,Gunmetal,Oxblood,new(.015f,.138f,.38f,.25f),Gasket];
        for (int j=0; j<lanes; ++j)
        {
            float x = (j-(lanes-1)*.5f)*width/lanes;
            Vector3 At(float t)
            {
                float bend = MathF.Sin(t*MathF.PI);
                return start+r*(x+bend*(width*.13f*MathF.Cos(5*t)-x*.24f))+
                    n*radius*(.13f*bend*MathF.Cos(j+t*6))+along*(length*t);
            }

            Vector3 Ring(float t,float angle)
            {
                var side = Vector3.Normalize(Vector3.Cross(n,At(t+.01f)-At(t-.01f)));
                return At(t)+radius*(n*MathF.Cos(angle)+side*MathF.Sin(angle));
            }
            for (int i=0; i<7; i++)
            for (int k=0; k<6; k++)
            {
                float t = i/7f, next = (i+1)/7f;
                float a = MathF.Tau*k/6, b = MathF.Tau*(k+1)/6;
                var p = Ring(t,a);
                AddFlatQuad(mesh,p,Ring(next,a),Ring(next,b),Ring(t,b),p-At(t),
                    new(t,a),new(next,a),new(next,b),new(t,b),colours[j%colours.Length]);
            }
        }
    }

    internal static void AddCableWell(DecorMeshData mesh, Vector3 site, Vector3 r, Vector3 n, float width)
    {
        var up = Vector3.UnitZ;
        float w = Math.Min(width*.48f,31);
        void Part(float x,float y,float a,float b,float near,float far,Vector4 finish) =>
            AddDressedBox(mesh,site,r,up,n,x,y,near,far,a,b,MachineUv,finish);
        Part(-w,w,0,45,.04f,.52f,Gasket);
        Part(-w,-w+3,0,45,.25f,2.58f,Brushed);
        Part(w-3,w,0,45,.25f,2.58f,Brushed);
        Loom(mesh,site+n*5+up*1.43f,r,up,n,w*1.44f,35,.92f,10);
        foreach(float z in new[]{.1f,38})
        {
            Part(-w+2,w-2,z,z+6.74f,.25f,2.75f,Gunmetal);
            Part(-w+6,w-6,z+1,z+3,2.61f,2.92f,Oxblood);
        }
    }

    private static void AddRackCabinet(DecorMeshData mesh,Vector3 o,Vector3 r,Vector3 n,
        float w,float h,string style,float wear)
    {
        var up = Vector3.UnitZ;
        void Slab(float a,float b,float x,float y,float back,float face,Vector4 paint) =>
            AddDressedBox(mesh,o,r,n,up,a,b,back,face,x,y,MachineUv,paint);
        void Plate(Vector2[] poly,float back,float face,Vector4 paint) =>
            AddExtruded2DPolygon(mesh,o,r,up,n,poly,back,face,MachineUv,paint);
        bool shrine = style is "sun_temple" or "deco_tower";
        bool track = style=="installation";
        var steel = shrine ? BronzeEdge : track ? Brushed : Pewter;
        var frame = shrine ? Patina : track ? Oxblood : new Vector4(.084f,.042f,.026f,.25f);
        Slab(-w,w,-h,h,-.15f,1.65f,Gasket);
        foreach (int s in new[]{-1,1})
        {
            Slab(s*w,s*(w-5),-h,h,1.4f,4.7f,frame);
            Slab(s*(w-4),s*(w-6),-h+3,h-3,1.44f,5.09f,steel);
        }

        if (track)
        {
            // A white sliding door parks above its open wire chase, secured
            // by two red castings with cut shoulders and an inset blue status lens.
            Loom(mesh,o-up*(h-13)+n*2.97f,r,n,up,w*1.26f,h+9,1.21f,7);
            Slab(-w+6,w-6,-4,h-5,1.57f,3.2f,Gunmetal);
            Plate([new(-w+6,3),new(-w+6,h-5),new(w-6,h-5),new(w-6,12),new(w-15,3)],3.1f,4.69f,Ceramic);
            Slab(-w+7,w-7,h-13,h-10,4.56f,5.36f,Pewter);
            foreach(float z in new[]{-h+11,h-28})
            {
                Plate([new(-w,z-5),new(-w+4,z-10),new(w-4,z-10),new(w,z-5),
                    new(w,z+9),new(-w,z+9)],3.12f,6.54f,ServiceEnamel(style));
                Slab(-w+6,w-6,z-6,z+6,6.38f,7.09f,frame);
                Slab(-w+9,w-9,z-2.6f,z+2.6f,6.96f,7.21f,Gasket);
                if (z<0) Slab(-w+11,w-11,z-.99f,z+.99f,7.14f,7.36f,IceBlue);
                else Slab(-w+10,w-10,z-.68f,z+.68f,7.15f,7.31f,Pewter);
            }
        }
        else if (shrine)
        {
            // A faceted jade column with a fan of stepped, chased gold uprights.
            float a = w-6;
            for (int j=-2;j<=2;j++)
            {
                float x = j*a*.4f;
                Slab(x-a*.2f,x+a*.2f,-h+5,h-5,1.46f,5.14f-.82f*Math.Abs(j),JadeInlay);
                if (j == 0) continue;
                float span = Math.Abs(j) == 1 ? .42f*h : .67f*h;
                Slab(x-3,x+3,-h+6,span,3.13f,6.18f,frame);
                Slab(x-2,x+2,-h+6,span-1,5.63f,7.21f,steel);
                Slab(x-.67f,x+.67f,-h+9,span-6,7.1f,7.41f,frame);
            }
            foreach(int s in new[]{-1,1})
            {
                Slab(-w,w,s*h,s*(h-11),1.48f,6.5f,frame);
                Slab(-w,w,s*(h-8),s*(h-5),6.2f,7.35f,steel);
            }
        }
        else
        {
            // Deep firebox with hand-cut bars and two fractured jambs. Chips
            // affect the outer casting only, never the intact host behind it.
            var glow = new Vector4(1,.164f,.016f,0);
            for (int i=-2;i<=2;i++)
            {
                float x = i*(w-6)*.37f;
                Slab(x-1.65f,x+1.65f,-.53f*h,h*(.43f-.065f*Math.Abs(i)),1.53f,2.53f,glow);
                Slab(x+1.86f,x+4.06f,-.62f*h,h*.46f,1.49f,5.5f,frame);
            }
            foreach(int s in new[]{-1,1})
            {
                float chip = Math.Min(10,wear*12);
                Plate([new(-w,s*h),new(w,s*h),new(w,s*(h-23)),new(12,s*(h-27)),
                    new(8,s*(h-24+chip)),new(4,s*(h-24+chip*.45f)),new(2,s*(h-27)),
                    new(-w,s*(h-21))],1.49f,6.24f,frame);
                Slab(-w,w,s*(h-8),s*(h-13),6.06f,7.32f,BronzeEdge);
            }
        }
    }
}
