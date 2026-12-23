using System.Numerics;

namespace VortexArena.Decor;

/// <summary>Centre and horizontal direction away from the end of a sloped deck.</summary>
public readonly record struct DecorRampEnd(Vector3 Centre, Vector3 Outward, float Width);

public static class DecorRamp
{
    /// <summary>Map a planar ramp to transverse distance and uphill progress.
    /// A thin curb, infill triangle, multi-plane patch or split tread cannot
    /// start another lane. The unit square survives an RGBA8 vertex stream.</summary>
    public static Vector4[]? Coordinates(DecorSurfaceSkinMesh skin, List<DecorRampEnd>? ends = null)
    {
        var vertices = skin.VerticesQuake;
        if (vertices.Count < 4 || skin.NormalsQuake.Count != vertices.Count) return null;
        Vector3 n = skin.NormalsQuake[0];
        if (n.Z is < .68f or > .994f) return null;
        var left = Vector3.Normalize(new Vector3(n.Y,-n.X,0));
        var up = Vector3.Cross(left,n);
        float x0 = float.MaxValue, x1 = float.MinValue, y0 = x0, y1 = x1;
        for (int i=0; i<vertices.Count; i++)
        {
            if (Vector3.Dot(skin.NormalsQuake[i],n) < .9999f ||
                Math.Abs(Vector3.Dot(vertices[i] - vertices[0],n)) > .25f) return null;
            float x = Vector3.Dot(vertices[i],left), y = Vector3.Dot(vertices[i],up);
            x0 = Math.Min(x0,x); x1 = Math.Max(x1,x);
            y0 = Math.Min(y0,y); y1 = Math.Max(y1,y);
        }
        float width = x1 - x0, length = y1 - y0;
        if (width < 80 || length < 112) return null;
        int corners = 0;
        var marks = new Vector4[vertices.Count];
        for (int i=0; i<marks.Length; i++)
        {
            float x = x1-Vector3.Dot(vertices[i],left), y = Vector3.Dot(vertices[i],up)-y0;
            marks[i] = new(x/width,y/length,Math.Min(width/1024,1),1);
            if (Math.Min(x,width-x)<1 && Math.Min(y,length-y)<1)
                corners |= 1 << ((x<1?0:1)+(y<1?0:2));
        }
        if (corners != 15) return null;
        if (ends != null)
        {
            // Project the centre of each edge onto the ramp's plane. Recover
            // the authored surface beneath the small anti-fighting offset.
            float plane = Vector3.Dot(vertices[0], n) - DecorSurfaceSkinBuilder.DefaultNormalOffset;
            var mid = left*((x0+x1)*.5f) + plane*n;
            var heading = Vector3.Normalize(new Vector3(up.X, up.Y, 0));
            ends.Add(new(mid + y0*up, -heading, width));
            ends.Add(new(mid + y1*up, heading, width));
        }
        return marks;
    }
}
