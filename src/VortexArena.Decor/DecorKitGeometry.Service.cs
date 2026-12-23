using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    private const float MachineUv = 1f / 64;
    private static readonly Vector4 Gasket = new(.013f,.017f,.024f,.75f);
    private static readonly Vector4 Gunmetal = new(.068f,.083f,.103f,.25f);
    private static readonly Vector4 Brushed = new(.51f,.53f,.51f,.25f);
    private static readonly Vector4 Pewter = new(.24f,.26f,.27f,.25f);
    private static readonly Vector4 Patina = new(.017f,.094f,.086f,.25f);
    private static readonly Vector4 BronzeEdge = new(.85f,.49f,.145f,.25f);

    private static Vector4 ServiceEnamel(string theme) => theme switch
    {
        "installation" => new(.65f,.031f,.021f,.25f),
        "stone_keep" or "infernal" => new(.43f,.225f,.080f,.25f),
        "sun_temple" or "deco_tower" => new(.78f,.41f,.082f,.25f),
        "hive" => new(.68f,.46f,.29f,.75f),
        _ => new(.92f,.418f,.015f,.25f)
    };

    internal static void AddServiceSleeve(DecorMeshData mesh, PipeMount tube, string style, int seed,
        bool socket, bool top, Vector3 facing = default,float joint = 0)
    {
        bool archive = style is "sun_temple" or "deco_tower";
        bool foundry = style is "stone_keep" or "infernal";
        bool racing = style == "installation";
        bool vertical = tube.Axis.Z > .999f;
        bool large = Vector3.Distance(tube.Start,tube.Ring[0]) >= 22;
        var coat = ServiceEnamel(style);
        var steel = archive || foundry ? BronzeEdge : Brushed;
        var iron = archive ? Patina : Gunmetal;
        var ring = tube.Ring;
        var axis = tube.Axis;
        int n = ring.Length;
        int Wrap(int i) => (i % n + n) % n;
        Vector3 Out(int i) => Vector3.Normalize(ring[Wrap(i)] - tube.Start);
        Vector3 Point(int i,float z,float d) => ring[Wrap(i)] + z*axis + d*Out(i);

        // Sweep a stepped section all the way around the skin. The rear of
        // the flange returns into the host. Never cap through an open pipe.
        void Skirt(float z, ReadOnlySpan<(float At, float Radius, Vector4 Finish)> profile)
        {
            // Sixteen sides resolve the stepped casting at this scale. Sample
            // exact points on the quadratic skin and let the inner lip sink
            // into it; retain the finer ring for larger pipes.
            int step = Vector3.Distance(tube.Start,tube.Ring[0]) <= 32 ? 2 : 1;
            for (int j=1; j<profile.Length; j++)
            {
                var a = profile[j-1];
                var b = profile[j];
                for (int i=0; i<n; i+=step)
                {
                    int end = i+step;
                    Vector3 face = (Out(i)+Out(end)) * (.5f*(b.At-a.At)) - axis*(b.Radius-a.Radius);
                    AddFlatQuad(mesh,Point(i,z+a.At,a.Radius),Point(end,z+a.At,a.Radius),
                        Point(end,z+b.At,b.Radius), Point(i,z+b.At,b.Radius),face,
                        new(i*.1f,a.At*MachineUv),new(end*.1f,a.At*MachineUv),
                        new(end*.1f,b.At*MachineUv),new(i*.1f,b.At*MachineUv),b.Finish);
                }
            }
        }

        void Lug(int i,float z,float h,float halfWidth,float inset,float depth,Vector4 col)
        {
            var outward = Out(i);
            var side = Vector3.Cross(axis,outward);
            AddDressedBox(mesh,Point(i,z,0),side,outward,axis,-halfWidth,halfWidth,inset,depth,-h*.5f,h*.5f,MachineUv,col);
        }

        if (foundry && !socket && tube.Length < 60)
        {
            // Bell and collar of a short furnace return. Carry the reflective
            // edges across its existing joint without extending onto the floor.
            Skirt(0,[(.05f,-.2f,iron),(.34f,4.1f,iron),(3.9f,4.1f,iron),
                (5,3.2f,steel),(7,3.2f,iron),(9,-.22f,iron)]);
            Skirt(tube.Length,[(-24,-.22f,iron),(-23,2.9f,steel),(-21,3.4f,iron),
                (-13,3.4f,iron),(-12,2.6f,steel),(-3,2.6f,coat),(-1,4.1f,steel),
                (-.12f,4.1f,iron),(-.06f,-.2f,iron)]);
            for (int i=0; i<n; i+=4)
                AddPrism(mesh,Point(i,tube.Length-17,3.2f),axis,Vector3.Cross(Out(i),axis),Out(i),
                    1.72f,1.51f,1.67f,6,MachineUv,steel,capBottom:false);
            return;
        }
        if (!socket && tube.Length < 60)
        {
            var ceramic = racing ? Ceramic : archive ? Patina : new Vector4(.022f,.075f,.08f,.25f);
            var led = racing ? IceBlue : archive ? BronzeEdge : coat;
            Skirt(0,[(.05f,-.25f,iron),(.4f,6,iron),(4,6,iron),(6,5,steel),
                (10,5,iron),(12.5f,5,led),(14,3.8f,steel),(tube.Length-5,3.8f,ceramic),
                (tube.Length-3,5.6f,steel),(tube.Length-.5f,5.6f,iron),(tube.Length-.1f,-.2f,iron)]);
            for (int i=0; i<n; i+=4)
            {
                Lug(i,tube.Length*.5f+4,tube.Length-14,archive?3.36f:1.3f,2.42f,5.7f,iron);
                if (archive) Lug(i,tube.Length*.5f+4,tube.Length-17,1.53f,4.3f,6.33f,BronzeEdge);
            }
            return;
        }
        if (socket)
        {
            float z = top ? 10 : tube.Length-10;
            Skirt(z,[(-9.9f,-.18f,iron),(-9,3.3f,steel),(-7.2f,4.2f,iron),(-5,4.2f,coat),
                (-4.3f,3.48f,iron),(-1,3.48f,iron),(1,3.48f,RailLight(style)),(4.3f,3.48f,iron),
                (5,4.2f,steel),(7.2f,4.2f,coat),(9,3.3f,iron),(9.9f,-.18f,iron)]);
            for (int i=0;i<n;i+=4)
            {
                Lug(i,z,17,2.5f,2.71f,5.08f,coat);
                AddPrism(mesh,Point(i,z,4.93f),axis,Vector3.Cross(Out(i),axis),Out(i),
                    1.8f,1.5f,1.31f,6,MachineUv,steel,capBottom:false);
            }
            return;
        }
        if (facing != default && racing)
        {
            new RiserSkin(mesh,tube,facing).Cowl();
            return;
        }
        var collars = tube.Collars(seed).ToArray();
        if (collars.Length == 0) collars = [tube.Length*.5f];
        // A short, faceted brush ferrule may interrupt an otherwise continuous
        // patch. Dress that existing joint, even when assigned to another room.
        if (joint>0 && (archive || style=="brassworks") && collars.All(z => Math.Abs(z-joint)>21))
            Skirt(joint,[(-10,-.2f,iron),(-9,4.57f,steel),(-6.5f,4.91f,steel),(-5.6f,4.28f,iron),
                (5.6f,4.28f,iron),(6.5f,4.91f,steel),(9,4.57f,coat),(10,-.2f,steel)]);
        if (facing != default && archive)
        {
            foreach (float z in collars)
            {
                Skirt(z,[(-9,-.25f,iron),(-8,4.2f,steel),(-6,4.48f,coat),(-5,3.7f,steel),
                    (-.75f,3.7f,Patina),(.75f,3.85f,BronzeEdge),(5,3.7f,Patina),(6,4.48f,steel),
                    (8,4.2f,coat),(9,-.25f,steel)]);
                for (int i=0; i<n; i+=2)
                    Lug(i,z,10,.68f,3.45f,4.2f,coat);
            }
            new RiserSkin(mesh,tube,facing).Reliquary();
            return;
        }
        foreach (float z in collars)
        {
            if (!large)
            {
                Skirt(z,[(-9,-.2f,iron),(-8,2,iron),(-6,2.8f,steel),(6,2.8f,coat),(8,2,iron),(9,-.2f,iron)]);
                continue;
            }
            // Split cast halves, polished shoulders and a black gasket between.
            var enamel = racing ? Pewter : coat;
            Skirt(z,[(-10,-.3f,iron),(-9,1.75f,iron),(-8,3.55f,steel),(-6.8f,4.1f,enamel),
                (-1.1f,4.1f,enamel),(-.65f,3.3f,iron),(.65f,3.3f,Gasket),(1.1f,4.1f,steel),
                (7,4.1f,enamel),(8,3.35f,steel),(9,1.75f,iron),(10,-.3f,iron)]);
            int stride = vertical ? 4 : 8;
            for (int i=0; i<n; i+=stride)
            {
                var radial = Out(i);
                var tangent = Vector3.Cross(radial,axis);
                if (i%8 == 0)
                {
                    Lug(i,z,19,3.15f,2.15f,5.15f,archive ? Patina : enamel);
                    if (archive) Lug(i,z,12,1.2f,4.9f,5.85f,BronzeEdge);
                }
                float seat = i%8 == 0 ? 5.02f : 3.91f;
                float position = z + (i%8 == 0 ? -3.7f : 3.7f);
                AddPrism(mesh,Point(i,position,seat),axis,tangent,radial,2.1f,2,.45f,8,MachineUv,Gasket,capBottom:false);
                AddPrism(mesh,Point(i,position,seat+.38f),axis,tangent,radial,1.51f,1.38f,1.1f,6,MachineUv,steel,capBottom:false);
            }
        }
        if (!large || tube.Length < 130) return;
        foreach (float z in new[]{ 9f, tube.Length - 9 })
        {
            if (collars.Any(f => Math.Abs(f-z)<20)) continue;
            Skirt(z,[(-8.7f,-.2f,iron),(-7.5f,4,steel),(-6,5.1f,steel),
                (3,5.1f,iron),(5,4.7f,coat),(7,2,steel),(8,-.2f,iron)]);
        }
        if (!vertical || (facing != default && style == "brassworks")) return;

        // One long, unbroken span carries the working mechanism. Changing
        // the seed moves it to another real gap, never across a gasket.
        var gaps = new[] { 0f }.Concat(collars).Zip(collars.Append(tube.Length))
            .OrderByDescending(g => g.Second-g.First).First();
        float height = Math.Min(gaps.Second-gaps.First-34,105);
        if (height < 45) return;
        float mid = (gaps.First+gaps.Second)*.5f;
        if (archive)
        {
            // Stepped brass fins attached by shorter dark shoes.
            for (int i=0; i<n; i+=8)
                for (int j=-1; j<=1; j++)
                {
                    float h = height*(j==0 ? 1 : .68f);
                    float z = mid-(height-h)*.5f;
                    Lug(i+j,z,h,1.98f,-.3f,4.4f,Patina);
                    Lug(i+j,z,h-2,1.38f,4,6.3f,coat);
                    Lug(i+j,z,h-8,.61f,6,6.66f,BronzeEdge);
                }
        }
        else if (foundry || racing)
        {
            // An insert over a solid shell has real recessed bars. Its warm
            // channels never open a sightline through a hazard or a wall.
            for (int i=0; i<n; i+=8)
            {
                Lug(i,mid,height,8.6f,-1.25f,2.1f,iron);
                Lug(i,mid,height-6,7.4f,1.9f,2.45f,Gasket);
                if (foundry)
                {
                    for (int j=-1; j<=1; j++)
                    {
                        float x = j*4.57f;
                        AddBox(mesh,Point(i,mid,0),Vector3.Cross(axis,Out(i)),Out(i),axis,
                            x-1.32f,x+1.32f,2.36f,2.7f,-height*.37f,height*.34f,MachineUv,
                            new(1,.121f,.012f,0));
                    }
                    for (int j=-1;j<=1;j++) Lug(i,mid+j*height*.37f,4.5f,9,1.6f,5.3f,j==0 ? coat : iron);
                }
                else
                {
                    for (int j=-3;j<=3;j++) Lug(i,mid+j*height*.086f,3.2f,6.88f,2.4f,3.6f,Pewter);
                    for (int j=-1;j<=1;j+=2) Lug(i,mid+j*height*.415f,9,9,1,5.6f,coat);
                    Lug(i,mid-height*.415f,1.48f,6,5.3f,5.8f,new(.055f,.382f,.94f,0));
                }
            }
        }
        else
        {
            // A pair of long tie rods on a low, navy steel channel. Each
            // terminates in cast yellow saddles rather than an abrupt cut.
            var blue = new Vector4(.022f,.084f,.157f,.25f);
            for (int i=0;i<n;i+=8)
            {
                Lug(i,mid,height,5.84f,-.9f,2.24f,blue);
                Lug(i,mid,height-9,3.92f,2.14f,2.63f,Gasket);
                foreach (int sign in new[]{-1,1})
                {
                    var radial = Out(i);
                    var side = Vector3.Cross(radial,axis);
                    var foot = Point(i,mid-height*.44f,3.69f)+side*(sign*2.24f);
                    AddPrism(mesh,foot,radial,side,axis,1.39f,1.39f,height*.88f,8,MachineUv,Brushed);
                    float end = mid+sign*(height*.5f-4);
                    Lug(i,end,8,6.28f,1.26f,5.45f,coat);
                    AddPrism(mesh,Point(i,end,5.28f),axis,side,radial,
                        2.1f,1.89f,1,6,MachineUv,steel,capBottom:false);
                }
            }
        }
    }
}
