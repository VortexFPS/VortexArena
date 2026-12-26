using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    private static readonly Vector4 Ceramic = new(.79f,.81f,.83f,.75f);
    private static readonly Vector4 IceBlue = new(.09f,.44f,1,0);
    private static readonly Vector4 JadeInlay = new(.044f,.52f,.32f,.5f);

    // Sweep a folded sheet around a measured quadratic tube. The horizontal
    // coordinate follows the tessellated ring (32 stations per revolution).
    // The vertical path can jog in and out without flattening the pipe or
    // pulling the trim off its skin at the corners.
    private sealed class RiserSkin
    {
        private readonly PipeMount _tube;
        private readonly DecorMeshData _mesh;
        private readonly int _front;

        public RiserSkin(DecorMeshData mesh, PipeMount tube, Vector3 facing)
        {
            _mesh = mesh;
            _tube = tube;
            _front = Enumerable.Range(0,tube.Ring.Length)
                .MaxBy(i => Vector3.Dot(facing,Vector3.Normalize(tube.Ring[i]-tube.Start)));
        }

        private Vector3 Point(float u,float z,float lift)
        {
            int n = _tube.Ring.Length;
            float at = n + _front + u*n/32;
            int i = (int)at;
            var p = Vector3.Lerp(_tube.Ring[i%n],_tube.Ring[(i+1)%n],at-i);
            return p + Vector3.UnitZ*z + Vector3.Normalize(p-_tube.Start)*lift;
        }

        // A single profiled sweep, with one continuous leading edge. Even the
        // bevel and its gasket use the exact same vertices around the bends.
        public void Sweep(ReadOnlySpan<(float U,float Z)> path,
            ReadOnlySpan<(float U, float Lift, Vector4 Finish)> profile)
        {
            for (int j=1; j<path.Length; j++)
            {
                var a = path[j-1];
                var b = path[j];
                for (int i=1; i<profile.Length; i++)
                {
                    var p = profile[i-1];
                    var q = profile[i];
                    int count = Math.Max(1,(int)MathF.Ceiling(Math.Abs(p.U-q.U)));
                    for (int k=0; k<count; k++)
                    {
                        Vector3 Edge((float U,float Z) row,int t)
                        {
                            float f = (float)t/count;
                            return Point(row.U+p.U+(q.U-p.U)*f,row.Z,p.Lift+(q.Lift-p.Lift)*f);
                        }
                        var pa = Edge(a,k);
                        var qa = Edge(a,k+1);
                        var pb = Edge(b,k);
                        var qb = Edge(b,k+1);
                        var normal = Vector3.Cross(qa-pa,pb-pa);
                        var uv = new Vector2((a.U+p.U)*.1f,a.Z*MachineUv);
                        var du = Vector2.UnitX*Vector3.Distance(pa,qa)*MachineUv;
                        var dv = Vector2.UnitY*(b.Z-a.Z)*MachineUv;
                        AddFlatQuad(_mesh,pa,qa,qb,pb,normal,uv+k*du,uv+(k+1)*du,
                            uv+(k+1)*du+dv,uv+k*du+dv,q.Finish);
                        if (j==1) Cap(pa,qa,a.Z,-Vector3.UnitZ);
                        if (j==path.Length-1) Cap(pb,qb,b.Z,Vector3.UnitZ);
                        void Cap(Vector3 left,Vector3 right,float z,Vector3 dir)
                        {
                            // Project each facet back to the host at the two ends.
                            if (Math.Abs(q.U-p.U)<.001f) return;
                            var o = _tube.Start+z*Vector3.UnitZ;
                            var l = left-Vector3.Normalize(left-o)*(p.Lift+(q.Lift-p.Lift)*k/count+.24f);
                            var r = right-Vector3.Normalize(right-o)*(p.Lift+(q.Lift-p.Lift)*(k+1)/count+.24f);
                            AddFlatQuad(_mesh,left,right,r,l,dir,Vector2.Zero,Vector2.UnitX,
                                Vector2.One,Vector2.UnitY,q.Finish);
                        }
                    }
                }
            }
        }

        public void Flute(float u,float half,float lo,float hi,float depth,Vector4 face,Vector4 side)
        {
            Sweep([(u,lo),(u,hi)],[(-half,-.18f,side),(-half,depth-.85f,side),
                (-half*.75f,depth,face),(half*.75f,depth,face),(half,depth-.85f,face),(half,-.18f,side)]);
        }

        public void Cowl()
        {
            float h = _tube.Length;
            (float U,float Z)[] path =
            [
                (-2.95f,1),(-2.9f,h*.095f),(-2.7f,h*.14f),(-2.2f,h*.18f),
                (-1.45f,h*.209f),(-.7f,h*.238f),(.05f,h*.267f),(.58f,h*.307f),(.8f,h*.35f),(.8f,h*.769f),
                (.59f,h*.812f),(-.04f,h*.85f),(-.76f,h*.874f),(-1.48f,h*.898f),(-2.19f,h*.921f),
                (-2.75f,h*.96f),(-3,h-1)
            ];
            // The intake is a curved inner surface. White porcelain returns
            // around the black baffle; the blue seal is recessed in the lip.
            Sweep(path,[(-3.22f,-.17f,Gasket),(-3.22f,3.62f,Gasket),(3.22f,3.62f,Gasket),(3.22f,-.17f,Gasket)]);
            Sweep(path,[(-8.55f,-.15f,Pewter),(-8.55f,4.38f,Pewter),(-8.2f,6.93f,Ceramic),
                (-4.01f,6.93f,Ceramic),(-3.6f,6.28f,Brushed),(-3.56f,4.36f,Gunmetal),
                (-3.25f,4.36f,IceBlue),(-3.02f,3.54f,Gunmetal),(-3.02f,-.22f,Gasket)]);
            Sweep(path,[(3.02f,-.22f,Gasket),(3.02f,3.54f,Gunmetal),(3.25f,4.36f,Gunmetal),
                (3.56f,4.36f,IceBlue),(3.6f,5.86f,Gunmetal),(4.15f,7.16f,Brushed),
                (8.45f,7.16f,Ceramic),(8.69f,6.49f,Brushed),(8.85f,6.49f,Pewter),
                (9.06f,7.15f,Ceramic),(10.16f,7.15f,Ceramic),(10.6f,5.41f,Brushed),(10.6f,-.24f,Brushed)]);
            float span = h*.41f;
            int blades = Math.Clamp((int)(span/12),6,12);
            for (int j=0; j<blades; ++j)
            {
                float z = h*.354f+span*j/blades;
                Flute(.8f,2.89f,z,z+span*.51f/blades,5.69f,j==1 || j==blades-2 ? IceBlue : Pewter,Gunmetal);
            }
        }

        public void Reliquary()
        {
            float h = _tube.Length;
            // Keep the whole centre of the vessel transparent. Cast ribs
            // step down toward the viewing aperture and sit proud of the hoops.
            foreach (int sign in new[]{-1,1})
            {
                for (int j=0; j<3; j++)
                {
                    float u = sign*(3.84f+j*1.69f);
                    float hi = h*(.635f+j*.151f);
                    Sweep([(u,.4f),(u,hi-9),(u+sign*.2f,hi)],[
                        (-.87f,-.18f,Patina),(-.87f,5.89f,Patina),(-.69f,7.18f,BronzeEdge),
                        (-.48f,7.18f,BronzeEdge),(-.34f,6.24f,Patina),(.34f,6.24f,Patina),
                        (.48f,7.18f,BronzeEdge),(.69f,7.18f,BronzeEdge),(.87f,5.89f,BronzeEdge),(.87f,-.18f,Patina)]);
                }
            }
        }
    }
}
