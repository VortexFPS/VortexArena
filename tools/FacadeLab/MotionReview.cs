namespace FacadeLab;

sealed partial class Review
{
    public void Draw(byte[] bytes)
    {
        var data = System.Runtime.InteropServices.MemoryMarshal.Cast<byte,float>(bytes.AsSpan(4));
        Checks.Require(BitConverter.ToInt32(bytes) * 21 == data.Length, "bad scene stream");
        for (int i = 0; i < data.Length; i += 21)
            ProjectTriangle(new(data[i..]), new(data[(i+7)..]), new(data[(i+14)..]), new(data[(i+3)..]));
    }

    // A long strip can run behind the eye. Near-plane clipping can put a
    // projected vertex thousands of pixels off-screen. Use that projection for
    // bounds only. Compute coverage and depth in world space with doubles.
    void ProjectTriangle(Vector3 a, Vector3 b, Vector3 c, Vector3 tint)
    {
        var p = Camera(a-eye);
        var q = Camera(b-eye);
        var r = Camera(c-eye);
        if (Math.Max(p.Z,Math.Max(q.Z,r.Z)) < Near) return;
        float x0 = Width, y0 = Height, x1 = 0, y1 = 0;
        void Include(Vector3 v)
        {
            var s = Project(v,focal);
            x0 = Math.Min(x0,s.X); x1 = Math.Max(x1,s.X);
            y0 = Math.Min(y0,s.Y); y1 = Math.Max(y1,s.Y);
        }
        void Bound(Vector3 v, Vector3 w)
        {
            if (v.Z >= Near) Include(v);
            if ((v.Z >= Near) != (w.Z >= Near))
                Include(Vector3.Lerp(v,w,(Near-v.Z)/(w.Z-v.Z)) with { Z = Near });
        }
        Bound(p,q); Bound(q,r); Bound(r,p);
        if (x1 <= 0 || y1 <= 0 || x0 >= Width || y0 >= Height) return;
        (double dx, double dy, double origin, double det) Edge(Vector3 u, Vector3 v)
        {
            double ux = (double)u.X-eye.X, uy = (double)u.Y-eye.Y, uz = (double)u.Z-eye.Z;
            double vx = (double)v.X-eye.X, vy = (double)v.Y-eye.Y, vz = (double)v.Z-eye.Z;
            double x = uy*vz-uz*vy, y = uz*vx-ux*vz, z = ux*vy-uy*vx;
            double Dot(Vector3 d) => x*d.X + y*d.Y + z*d.Z;
            return (Dot(right)/focal,Dot(down)/focal,Dot(forward),
                x*((double)a.X-eye.X)+y*((double)a.Y-eye.Y)+z*((double)a.Z-eye.Z));
        }
        var e = Edge(b,c);
        var f = Edge(c,a);
        var g = Edge(a,b);
        var n = Vector3.Cross(q-p,r-p);
        if (e.det == 0 || n.LengthSquared() < 1e-12f) return;
        n = Vector3.Normalize(n) * (Vector3.Dot(n,p) > 0 ? -1 : 1);
        int left = Math.Max(0,(int)x0-1), last = Math.Min(Width-1,(int)x1+1);
        for (int y = Math.Max(0,(int)y0-1); y <= Math.Min(Height-1,(int)y1+1); y++)
        {
            double sy = y+.5-Height/2;
            double u = e.origin+e.dy*sy, v = f.origin+f.dy*sy, w = g.origin+g.dy*sy;
            for (int x = left; x <= last; x++)
            {
                double sx = x+.5-Width/2;
                double h = u+sx*e.dx, i = v+sx*f.dx, j = w+sx*g.dx;
                if (e.det > 0 ? h<0 || i<0 || j<0 : h>0 || i>0 || j>0) continue;
                float t = (float)(e.det/(h+i+j));
                int k = y*Width+x;
                if (t < Near || t >= depth[k]) continue;
                depth[k] = t;
                color[k] = tint;
                normal[k] = n;
            }
        }
    }

    // Compare unshaded coverage, depth and pigment before contact shading.
    public object Difference(Review before)
    {
        int lost = 0, gained = 0, moved = 0, repainted = 0;
        for (int k = 0; k < Pixels; k++)
        {
            if (depth[k] == 32000 && before.depth[k] != 32000) lost++;
            else if (depth[k] != 32000 && before.depth[k] == 32000) gained++;
            else if (Math.Abs(depth[k] - before.depth[k]) > .1f) moved++;
            if (color[k] != before.color[k]) repainted++;
        }
        return new { lost, gained, moved, repainted };
    }

    // A fixed, faceted 69-unit figure in map space. Render separately for the
    // unclipped denominator, then depth-test against each style independently.
    public void Figure(Vector3 foot, Vector3 side)
    {
        Vector3 P(float x, float z) => foot + x * side + z * Vector3.UnitZ;
        var charcoal = new Vector3(.18f,.22f,.26f);
        var copper = new Vector3(.91f,.35f,.14f);
        void Segment(Vector3 a, Vector3 b, float r, float s, Vector3 paint)
        {
            var axis = Vector3.Normalize(b-a);
            var u = Vector3.Normalize(Vector3.Cross(side,axis));
            var v = Vector3.Cross(axis,u);
            Vector3 Radius(int i) => u*MathF.Cos(i*MathF.Tau/12)+v*MathF.Sin(i*MathF.Tau/12);
            for (int i = 0; i < 12; i++)
            {
                var p = Radius(i);
                var q = Radius((i+1)%12);
                ProjectTriangle(a+r*p,b+s*p,b+s*q,paint);
                ProjectTriangle(a+r*p,b+s*q,a+r*q,paint);
                ProjectTriangle(a,a+r*p,a+r*q,paint);
                ProjectTriangle(b,b+s*p,b+s*q,paint);
            }
        }
        foreach (int k in new[] { -1, 1 })
        {
            Segment(P(8*k,1),P(6*k,18),3.2f,3.6f,charcoal);
            Segment(P(6*k,18),P(4*k,34),3.8f,4.6f,charcoal);
            Segment(P(9*k,51),P(13*k,41),3.6f,2.8f,copper);
            Segment(P(13*k,41),P(11*k,32),2.8f,2.2f,charcoal);
        }
        Segment(P(0,30),P(0,41),7,7.8f,charcoal);
        Segment(P(0,41),P(0,52),8,10,copper);
        Segment(P(0,52),P(0,57),9,4,charcoal);
        Segment(P(0,56),P(0,61),3.9f,5.5f,charcoal);
        Segment(P(0,61),P(0,66),5.5f,5.2f,copper);
        Segment(P(0,66),P(0,69),5.2f,2.2f,charcoal);
    }

    public object Score(Review figure, Review before, string dir, string image)
    {
        var edges = new List<float>();
        int shown = 0, total = 0, changed = 0;
        bool Inside(int i) => figure.depth[i] < 32000;
        static float Y(Vector3 c) => Vector3.Dot(Vector3.Clamp(c,Vector3.Zero,Vector3.One),
            new Vector3(.2126f,.7152f,.0722f));
        var rgb = new byte[Pixels*3];
        for (int k = 0; k < Pixels; k++)
        {
            bool show = figure.depth[k] < depth[k];
            if (show != (figure.depth[k] < before.depth[k])) changed++;
            if (Inside(k)) total++;
            var pixel = show ? figure.Shade(k) : Shade(k);
            if (show)
            {
                shown++;
                // Only a true projected outline counts. Occluders slicing
                // through the model should never improve its contrast score.
                if (k > Width && k < Pixels-Width && k%Width is > 0 and < Width-1 &&
                    (!Inside(k-1) || !Inside(k+1) || !Inside(k-Width) || !Inside(k+Width)))
                    edges.Add(Math.Abs(Y(pixel)-Y(Shade(k))));
            }
            var c = Vector3.Clamp(pixel * 255,Vector3.Zero,new(255));
            rgb[3*k] = (byte)c.X;
            rgb[3*k+1] = (byte)c.Y;
            rgb[3*k+2] = (byte)c.Z;
        }
        Checks.Require(total > 0 && shown > 0 && edges.Count > 0, $"invisible figure in {image}");
        edges.Sort();
        using var file = File.Create(Path.Combine(dir,image));
        file.Write(System.Text.Encoding.ASCII.GetBytes($"P6\n{Width} {Height}\n255\n"));
        file.Write(rgb);
        return new { image, visible = (double)shown/total, contrast = edges[edges.Count/2],
            outline = edges.Count, low = edges.Count(x => x < .10f), total, shown, changed };
    }
}
