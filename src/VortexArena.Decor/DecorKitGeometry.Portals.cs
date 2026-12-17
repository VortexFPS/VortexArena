using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    internal static DecorMeshData GeneratePortal(string profile, Vector3 origin, Vector3 right, Vector3 normal,
        List<Vector3> path, Vector3[] miters, float width, float depth, float uv, string material, DecorColorGrade grade,
        string theme = "", float reveal = 0)
    {
        var mesh = new DecorMeshData { MaterialName = material, ColorGrade = grade };
        var spec = new DecorModuleSpec(origin, right, Vector3.UnitZ, normal, 0, 0, depth, depth, width, uv);
        if (theme is "dojo" or "cathedral" or "canopy_lab")
        {
            bool cedar = theme=="dojo", vault=theme=="cathedral";
            var stone = cedar ? new Vector4(.30f,.076f,.024f,.75f) : vault ?
                new(.092f,.071f,.106f,.75f) : new(.83f,.70f,.52f,.75f);
            var dark = cedar ? new Vector4(.072f,.021f,.012f,.75f) : vault ?
                new(.035f,.028f,.047f,.75f) : new(.26f,.068f,.032f,.75f);
            var finish = cedar ? Lacquer : vault ? Bronze : stone;
            // Extrude the actual surveyed shoulder. Every cut stone and ferrule
            // stays in the tested strip, including the two sloping springers.
            float u=0;
            for (int i=1;i<path.Count;i++)
            {
                float length=Vector3.Distance(path[i-1],path[i]);
                var axis=Vector3.Normalize(path[i]-path[i-1]);
                var across=Vector3.Normalize(miters[i-1]+miters[i]);
                void Block(float from,float to,float start,float end,float rear,float face,Vector4 color)
                {
                    Vector3 P(float s,float x,float d) => Vector3.Lerp(path[i-1],path[i],s)+
                        Vector3.Lerp(miters[i-1],miters[i],s)*(1+width*x)+normal*(depth*d);
                    var a=P(from,start,face);
                    var b=P(to,start,face);
                    var c=P(to,end,face);
                    var e=P(from,end,face);
                    float p=u+length*from*uv, q=u+length*to*uv;
                    float f=start*width*uv, g=end*width*uv;
                    float back=(face-rear)*depth*uv;
                    AddFlatQuad(mesh,a,b,c,e,normal,new(p,f),new(q,f),new(q,g),new(p,g),color);
                    AddFlatQuad(mesh,a,b,P(to,start,rear),P(from,start,rear),-across,
                        new(p,0),new(q,0),new(q,back),new(p,back),color);
                    AddFlatQuad(mesh,e,c,P(to,end,rear),P(from,end,rear),across,
                        new(p,0),new(q,0),new(q,back),new(p,back),color);
                    if (from>0 || i==1) AddFlatQuad(mesh,a,e,P(from,end,rear),P(from,start,rear),-axis,
                        new(f,0),new(g,0),new(g,back),new(f,back),color);
                    if (to<1 || i==path.Count-1) AddFlatQuad(mesh,b,c,P(to,end,rear),P(to,start,rear),axis,
                        new(f,0),new(g,0),new(g,back),new(f,back),color);
                }
                if (reveal >= 8)
                {
                    // Finish the bevel just outside the opening. The stripe
                    // continuing into the passage is pigment on the existing
                    // wall and ceiling skins, so no vertex reduces clearance.
                    Vector3 Station(int index, float x, float t) =>
                        path[index]+miters[index]*x+normal*(depth*t);
                    void Return(float x,float t,float nextX,float nextT,Vector4 tint)
                    {
                        float end = u+length*uv;
                        var inward = Vector3.Normalize(Vector3.Cross(axis,normal));
                        var facing = inward*((t-nextT)*depth)+normal*(x-nextX);
                        AddFlatQuad(mesh,Station(i-1,x,t),Station(i,x,t),Station(i,nextX,nextT),
                            Station(i-1,nextX,nextT),facing,
                            new(u,t*uv),new(end,t*uv),new(end,nextT*uv),new(u,nextT*uv),tint);
                    }
                    Return(1,.54f,.34f,.49f,dark);
                    Return(.34f,.49f,.08f,.39f,Brass);
                    Return(.08f,.39f,.08f,0,stone);
                }
                Block(0,1,0,1,0,.56f,dark);
                Block(0,1,.015f,.27f,.52f,.73f,stone);
                Block(0,1,.27f,.35f,.53f,.82f,cedar ? Brass : Bronze);
                Block(0,1,.43f,.95f,.54f,.84f,finish);
                Block(0,1,.87f,.99f,.49f,.90f,stone);
                if (i==1 || i==path.Count-1)
                {
                    float pad=Math.Min(.16f,width/length);
                    foreach(float t in new[]{pad*.99f,1-pad*.99f})
                    {
                        Block(t-.77f*pad,t+.77f*pad,.03f,.99f,.50f,.94f,dark);
                        Block(t-.41f*pad,t+.41f*pad,.025f,.995f,.90f,1,cedar || vault ? Brass : stone);
                    }
                }
                else if (length>width*1.4f)
                {
                    float key=Math.Min(.27f,.44f*width/length);
                    Block(.5f-key,.5f+key,.025f,.98f,.51f,.94f,stone);
                    Block(.5f-.8f*key,.5f+.8f*key,.25f,.77f,.92f,1,vault ? Gold : Bronze);
                }
                u+=length*uv;
            }
            mesh.RecalculateBounds();
            return mesh;
        }
        // The path follows the actual inside edge. Shift each course outward
        // along the shared miter, leaving a one-unit reveal around the passage.
        void Course(float center, float radius, float back, float front, Vector4 tint)
        {
            var line = new Vector2[path.Count];
            for (int i = 0; i < path.Count; i++)
            {
                var p = path[i] - origin + miters[i] * (1 + width * center);
                line[i] = new(Vector3.Dot(p, right), p.Z);
            }
            RaisedRib(mesh, spec, line, width * radius, depth * back, depth * front, tint);
        }
        bool machine = profile is "industrial_frame" or "tech_bulkhead_frame";
        bool carved = profile is "round_arch" or "pointed_arch";
        Course(.5f, .5f, .015f, .72f, carved ? new(.87f,.82f,.77f,1) : new(.59f,.52f,.46f,1));
        if (carved)
        {
            Course(.36f, .13f, .716f, 1, White);
            Course(.69f, .09f, .716f, .89f, new(.64f,.61f,.55f,1));
        }
        else
        {
            Course(machine ? .65f : .31f, .085f, .716f, 1,
                machine ? new(.46f,.91f,.98f,1) : new(.99f,.74f,.39f,1));
        }
        mesh.RecalculateBounds();
        return mesh;
    }
}
