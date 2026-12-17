using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    // Keep the pendant's clearance envelope. The diffuser sits between a flared
    // cap and foot ring. The cage intercepts light at the extremities of each facet.
    private static bool BuildCagedLantern(DecorMeshData m, Vector3 o, Vector3 r, Vector3 f, Vector3 u,
        float s, float uv, string theme)
    {
        bool silk = theme == "dojo";
        bool iron = theme is "cathedral" or "stone_keep" or "infernal";
        bool foundry = theme is "brassworks" or "foundry" or "undercity";
        bool archive = theme is "sun_temple" or "deco_tower";
        if (!silk && !iron && !foundry && !archive) return false;
        Vector4 metal = new(.097f,.065f,.049f,1);
        Vector4 edge = new(.71f,.392f,.108f,1);
        Vector4 body = silk ? new(.36f,.052f,.016f,1) : foundry ? new(.15f,.19f,.21f,1) : metal;
        Vector4 lens = new(1,.81f,.49f,1);
        int sides = silk ? 4 : iron ? 6 : 8;
        Vector3 down = -u;
        Vector3 x = silk ? Vector3.Normalize(r+f) : r;
        Vector3 y = Vector3.Cross(down,x);
        // Omit only hidden faces at flush joins. Keep the larger of
        // two end plates wherever the silhouette steps out or in.
        void Ring(float z, float h, float a, float b, Vector4 color, int n,
            bool top = true, bool bottom = true)
            => AddPrism(m,o+down*(s*z),x,y,down,a*s,b*s,h*s,n,uv,color,
                capBottom:top, capTop:bottom);

        Ring(0,3,5.6f,3.4f,metal,8,top:false);
        Ring(3,10,.96f,.96f,body,5,top:false,bottom:false);
        Ring(12.5f,1.9f,3.1f,3.1f,edge,sides,bottom:false);
        Ring(14.4f,5,4,13,body,sides,bottom:false);
        Ring(19.4f,1.4f,13,12.8f,edge,sides,top:false);
        float radius = foundry ? 8.7f : 10.1f;
        Ring(20.8f,11.6f,radius,radius-.6f,lens,sides,top:false,bottom:false);
        Ring(32.4f,1.4f,radius+1,radius+1,metal,sides,bottom:false);
        Ring(33.8f,1.3f,radius+1,radius-1,edge,sides,top:false);
        Ring(35.1f,.4f,radius-2,radius-2,lens,sides,top:false);
        if (iron || foundry) Ring(27.4f,.84f,radius+.8f,radius+.8f,body,sides);
        for (int i=0; i<sides; i++)
        {
            var angle = i*MathF.Tau/sides;
            Vector3 radial = x*MathF.Cos(angle)+y*MathF.Sin(angle);
            Vector3 tangent = Vector3.Cross(down,radial);
            AddBox(m,o,tangent,radial,down,-s,s,(radius-1)*s,(radius+1.08f)*s,20*s,33*s,uv,body);
        }
        return true;
    }
}
