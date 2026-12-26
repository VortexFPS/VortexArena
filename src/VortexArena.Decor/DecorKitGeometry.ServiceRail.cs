using System.Numerics;

namespace VortexArena.Decor;

// A raised curb is narrower than a route. It has its own sloped top and
// either or both cheeks can be exposed beside the running surface.
internal readonly record struct ServiceCurb(Vector3 Low, Vector3 Along, Vector3 Across, Vector3 Normal,
    float Length, float Width, int Sides, float Toe)
{
    internal Vector3 Out => Vector3.Normalize(new Vector3(Normal.X,Normal.Y,0));
    internal Vector3 Front => Low + Out * Toe;

    internal static bool TryFit(InterpretedSurfaceRun face, DecorFieldSampler sampler, out ServiceCurb result)
    {
        result = default;
        if (face.Class != SurfaceClass.Slope || face.IsPatch || face.Normal.Z is < .72f or > .98f ||
            face.Polygons.Count != 1 || face.Polygons[0].Length != 4 ||
            !face.DominantMaterial.Contains("trim-metalsupp",StringComparison.OrdinalIgnoreCase)) return false;
        var corners = face.Polygons[0].OrderBy(p => p.Z).ToArray();
        if (corners[1].Z-corners[0].Z > .05f || corners[3].Z-corners[2].Z > .05f) return false;
        var low = (corners[0]+corners[1])*.5f;
        var high = (corners[2]+corners[3])*.5f;
        var n = face.Normal;
        var across = Vector3.Normalize(new Vector3(n.Y,-n.X,0));
        var along = Vector3.Cross(across,n);
        float width = Vector3.Distance(corners[0],corners[1]);
        float length = Vector3.Dot(high-low,along);
        if (width is < 14 or > 40 || length is < 96 or > 1080 ||
            Math.Abs(width-Vector3.Distance(corners[2],corners[3]))>.05f ||
            Vector3.Distance(low+along*length,high)>.05f) return false;

        // A narrow continuation of a wide ramp is not a curb. Check a
        // vertical contact and its clearance from the adjacent tread along
        // the full length, not just at the foot.
        int sides = 3;
        int samples = (int)MathF.Ceiling(length/24);
        for (int i=0; i<samples; i++)
        {
            var p = low + along * ((i+.5f)*length/samples);
            if (!sampler.HasBacking(p,n,4)) return false;
            foreach (int side in new[]{-1,1})
            {
                var outward = across * side;
                var edge = p + outward * (width*.5f);
                if (!sampler.HasBacking(edge - Vector3.UnitZ*6.2f,outward) ||
                    !sampler.HasBacking(edge - Vector3.UnitZ*1.5f,outward)) sides &= side < 0 ? 2 : 1;
            }
        }
        if (sides == 0) return false;
        // A square toe interrupts the incline. Fit the end plate only on a
        // real horizontal pad with a solid vertical face, never across a step.
        var front = Vector3.Normalize(new Vector3(n.X,n.Y,0));
        float toe = 0;
        foreach (float depth in new[]{16f,24f,12f,32f,8f})
        {
            bool pad = true;
            for (int i=-1; i<=1; i++)
            {
                var p = low + across*i*(width*.5f-1);
                var q = p + front*depth;
                if (!sampler.HasBacking(p + front*2,Vector3.UnitZ) ||
                    !sampler.HasBacking(q - front,Vector3.UnitZ) ||
                    !sampler.HasBacking(q - Vector3.UnitZ*2,front) ||
                    !sampler.HasBacking(q - Vector3.UnitZ*13,front)) { pad = false; break; }
            }
            if (pad) { toe = depth; break; }
        }
        result = new(low,along,across,n,length,width,sides,toe);
        return true;
    }
}

public static partial class DecorKitGeometry
{
    private static Vector4 RailLight(string theme) => theme switch
    {
        "brassworks" => new(.045f,.755f,.98f,0),
        "installation" => new(.12f,.38f,1,0),
        "hive" => new(.75f,.14f,.04f,.5f),
        "sun_temple" or "deco_tower" => new(.057f,.65f,.43f,.5f),
        _ => new(.83f,.274f,.044f,.5f)
    };

    private static Vector4 RailCover(string theme) => theme switch
    {
        "brassworks" => new(.5f,.49f,.43f,.25f),
        "installation" => new(.27f,.31f,.35f,.25f),
        "hive" => new(.66f,.455f,.315f,.75f),
        "sun_temple" or "deco_tower" => new(.84f,.61f,.33f,.75f),
        _ => new(.172f,.131f,.114f,.25f)
    };

    internal static void AddServiceRail(DecorMeshData mesh, ServiceCurb c, string style)
    {
        var steel = RailCover(style);
        var seam = style is "sun_temple" or "deco_tower" or "stone_keep" ? BronzeEdge : Brushed;
        var guide = RailLight(style);
        float half = .5f*c.Width;
        int count = Math.Clamp((int)MathF.Round(c.Length / 107),1,8);
        float step = c.Length/count;
        var p = c.Low;
        AddBox(mesh,p,c.Across,c.Normal,c.Along,-half,half,-.17f,.83f,0,c.Length,MachineUv,Gasket);
        for (int i=0; i<count; i++)
        {
            float a = i*step, b = a+step;
            AddDressedBox(mesh,p,c.Across,c.Normal,c.Along,-half,half,.5f,2.1f,a+.15f,b-.15f,MachineUv,steel);
            foreach (int side in new[]{-1,1})
            {
                float x = side*(half-2.9f);
                AddBox(mesh,p,c.Across,c.Normal,c.Along,x-.37f,x+.37f,2.01f,2.24f,a+8,b-8,MachineUv,seam);
                var pin = p + c.Across*x + c.Along*(a+4.5f) + c.Normal*2.05f;
                AddPrism(mesh,pin,c.Across,c.Along,c.Normal,1.35f,1.33f,.15f,8,MachineUv,Gasket,capBottom:false);
                AddPrism(mesh,pin+c.Normal*.11f,c.Across,c.Along,c.Normal,.91f,.78f,.39f,6,MachineUv,seam,capBottom:false);
                if ((c.Sides & (side<0 ? 1 : 2)) == 0) continue;
                var e = p + c.Across * (side*half);
                var outboard = c.Across * side;
                // The vertical cheeks keep the light window parallel to the slope.
                AddDressedBox(mesh,e,c.Along,outboard,c.Normal,a+.12f,b-.12f,-.22f,1.43f,-5.94f,1.56f,MachineUv,Gunmetal);
                float mid = (a+b)*.5f;
                float l = Math.Min(28,step*.29f);
                AddDressedBox(mesh,e,c.Along,outboard,c.Normal,mid-l-2,mid+l+2,1.28f,1.94f,-4.68f,-.29f,MachineUv,Gasket);
                AddBox(mesh,e,c.Along,outboard,c.Normal,mid-l,mid+l,1.87f,2.05f,-3.46f,-1.59f,MachineUv,guide);
                AddBox(mesh,e,c.Along,outboard,c.Normal,a+1,b-1,1.32f,1.56f,.42f,1.1f,MachineUv,seam);
            }
        }
    }

    internal static void AddServiceToe(DecorMeshData mesh, ServiceCurb c, string style)
    {
        var p = c.Front;
        var r = c.Across;
        var f = c.Out;
        var z = Vector3.UnitZ;
        var steel = RailCover(style);
        float w = c.Width*.5f;
        AddDressedBox(mesh,p,r,z,f,-w,w,-.18f,2.2f,-c.Toe-.14f,1.5f,MachineUv,steel);
        AddDressedBox(mesh,p,r,f,z,-w-.12f,w+.12f,-.25f,2,-14,1.54f,MachineUv,steel);
        // A recessed latch turns the raised deck strip onto the front shoe.
        // Keep the cap below the 3-unit lip of the adjoining running rail.
        float latch = Math.Min(c.Toe*.51f,8);
        AddDressedBox(mesh,p,r,z,f,-w+1,w-1,2.03f,2.42f,-latch-1.9f,-latch+1.9f,MachineUv,Gunmetal);
        AddDressedBox(mesh,p,r,z,f,-w+2,w-2,2.33f,2.61f,-latch-1.02f,-latch+1.02f,MachineUv,Brushed);
        AddDressedBox(mesh,p,r,z,f,-3,3,2.4f,2.89f,-latch-1.78f,-latch+1.78f,MachineUv,ServiceEnamel(style));
        AddDressedBox(mesh,p,r,f,z,-w+4,w-4,1.91f,2.23f,-12.78f,-11.51f,MachineUv,Brushed);
        AddDressedBox(mesh,p,r,f,z,-w+1.4f,w-1.4f,1.72f,2.35f,-9.6f,-3.08f,MachineUv,Gunmetal);
        AddBox(mesh,p,r,f,z,-w+2.61f,w-2.61f,2.27f,2.46f,-8.67f,-4.15f,MachineUv,Gasket);
        if (style is "sun_temple" or "deco_tower")
        {
            for (int i=-2;i<=2;i++)
            {
                float x = i*w*.22f;
                AddDressedBox(mesh,p,r,f,z,x-.74f,x+.74f,2.35f,3.1f,-11,-1-Math.Abs(i)*2,MachineUv,BronzeEdge);
            }
        }
        else
        {
            AddDressedBox(mesh,p,r,f,z,-w+3.45f,w-3.45f,2.4f,2.8f,-7.35f,-5.43f,MachineUv,RailLight(style));
        }
        foreach (int sign in new[]{-1,1})
        {
            var center = p + r*(sign*(w-2.28f))+f*1.93f-z*11.58f;
            AddPrism(mesh,center,r,z,f,1.13f,1.13f,.22f,8,MachineUv,Gasket,capBottom:false);
            AddPrism(mesh,center+f*.18f,r,z,f,.84f,.76f,.56f,6,MachineUv,Brushed,capBottom:false);
        }
    }
}
