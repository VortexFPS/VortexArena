using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    internal static float PierStock(float width, float height) =>
        Math.Min(18, 9.2f * Math.Min(width, height) / 140);

    // Work in the local plane of the entire elevation. Real cuts in the source
    // wall stop the sill and head. There is no stamp pitch inside a field.
    internal static DecorMeshData GenerateFeatureScreen(string profile, DecorModuleSpec s,
        string material, DecorColorGrade grade, bool focal, int silhouette, Vector3 color, Vector2 pierDrops = default,
        string theme = "", bool principalRoom = false,int portalSide = 0)
    {
        var mesh = new DecorMeshData { MaterialName = material, ColorGrade = grade };
        var rng = new DecorRng(s.Seed);
        float w = s.Width * .5f, h = s.Height, d = s.ReliefDepth;
        float unit = Math.Min(2.4f, Math.Min(w * 2, h) / 140);
        bool timber = profile == "lattice";
        bool botanical = profile == "carapace";
        bool machine = profile is "heat_sink" or "conduit";
        var frame = timber ? new Vector4(.56f,.24f,.11f,1) : botanical ? new Vector4(.22f,.52f,.49f,1)
            : machine ? new Vector4(.41f,.53f,.62f,1) : new Vector4(.58f,.48f,.39f,1);
        var glint = timber ? new Vector4(1,.79f,.39f,1) : new Vector4(.89f,.95f,.93f,1);
        var pigment = Vector3.Clamp(color * color, new(.055f), Vector3.One);
        var lacquer = timber ? new Vector4(1,.12f,.033f,1) : new Vector4(pigment,1);
        if (theme == "dojo" && timber)
        {
            frame = new(.205f,.059f,.021f,.75f);
            glint = Brass;
        }
        if (theme == "cathedral" && profile == "lancet")
        {
            frame = new(.128f,.098f,.162f,.75f);
            glint = Brass;
        }
        var shadow = new Vector4(.10f,.13f,.17f,1);
        var lens = new Vector4(1,1,1,0);
        void Beam(float a, float b, float low, float high, float back, float front, Vector4 tint) =>
            AddDressedBox(mesh, s.Origin, s.Right, s.Normal, s.Up, a, b, back*d, front*d,
                low, high, s.UvScale, tint);
        void Rib(Vector2[] path, float radius, float back, float front, Vector4 tint) =>
            RaisedRib(mesh, s, path, radius * unit, back*d, front*d, tint);
        void Disc(float x, float y, float r, float back, float front, Vector4 tint) =>
            AddPrism(mesh, s.Origin + s.Up*y + s.Right*x + s.Normal*(back*d), s.Right, s.Up, s.Normal,
                r, r*.966f, (front-back)*d, 40, s.UvScale, tint, capBottom:false);
        // Ruled surface between two cross-sections. Keep the grain continuous
        // around the curved head and give the exposed lower edge a dark return.
        void Fascia(Vector2[] path, float top, float depth, Vector4 tint)
        {
            Vector3 P(Vector2 v, float z) => s.Origin + s.Right*v.X + s.Up*v.Y + s.Normal*(z*d);
            for (int i = 1; i < path.Length; i++)
            {
                var a = path[i-1];
                var b = path[i];
                var c = new Vector2(b.X,top);
                var e = new Vector2(a.X,top);
                AddFlatQuad(mesh, P(a,depth), P(b,depth), P(c,depth), P(e,depth), s.Normal,
                    a*s.UvScale,b*s.UvScale,c*s.UvScale,e*s.UvScale,tint);
                AddFlatQuad(mesh, P(a,0), P(b,0), P(b,depth), P(a,depth), top > a.Y ? -s.Up : s.Up,
                    a*s.UvScale,b*s.UvScale,(b+new Vector2(0,d))*s.UvScale,(a+new Vector2(0,d))*s.UvScale,shadow);
            }
        }

        var relief = new Relief(mesh,s);
        if (portalSide!=0) relief.ReceivingPost(theme,portalSide);
        bool crane = focal && principalRoom && timber && theme == "dojo";
        bool shoji = !crane && timber && theme=="dojo" && w>124 && h>=121 && w>.94f*h;
        bool greenhouse = botanical && theme == "canopy_lab";
        bool gothic = profile == "lancet" && theme is "cathedral" or "infernal" or "stone_keep";
        if (focal && ((machine && theme is "installation" or "foundry" or "tideglass" or "undercity" or "brassworks")
            || (theme == "infernal" && silhouette != 1) || theme is "hive" or "deco_tower"))
        {
            relief.Manifold(theme,silhouette);
            mesh.RecalculateBounds();
            return mesh;
        }
        if (gothic && focal)
        {
            relief.Tracery(theme=="infernal",silhouette);
            mesh.RecalculateBounds();
            return mesh;
        }
        if (greenhouse && (focal || (w > 118 && h >= 122)))
        {
            relief.Greenhouse(focal && principalRoom,silhouette);
            mesh.RecalculateBounds();
            return mesh;
        }
        float rise = Math.Min(h * .22f, w * .39f);
        float edge = w - 6*unit;
        if (!focal || crane || shoji)
        {
            // A short retaining wall takes a plinth. A blind wall is not
            // a doorway. Reserve full bays for wide fields with two seats,
            // and never choose the bearing side of an arch at random.
            int handed = rng.NextFloat() < .5f ? -1 : 1;
            float stock = PierStock(s.Width,h);
            bool shallow = !crane && h < 115 && w > 105;
            if (shallow)
            {
                float z = 4*stock;
                float gap = Math.Min(w*.28f,stock*4);
                float x = handed*w*.35f;
                Vector2[] step = [new(-edge,z),new(x-gap,z),new(x+gap,z*.52f),new(edge,z*.52f)];
                if (handed < 0) for (int i=0;i<step.Length;i++) step[i].Y = z*1.52f - step[i].Y;
                Fascia(step,stock*.88f,.38f,frame);
                Rib(step,2.15f,.36f,.84f,glint);
                Beam(-w,w,0,stock,.01f,.91f,shadow);
            }
            else
            {
                bool carved = timber && theme=="dojo" || gothic;
                bool pair = pierDrops.X>=0 && pierDrops.Y>=0;
                bool wide = w>102 && 2*w>h*.86f;
                if (!crane && !shoji && (!pair || !wide))
                {
                    // A suspended fabric has its own two pegged wall sockets.
                    // A single knee with no bearing on the other side reads
                    // as a broken doorway on narrow sections of plaster.
                    if (timber && theme=="dojo" && h>148 && w>46)
                    {
                        float b = Math.Min(w*.62f,h*.213f);
                        float top = h-3.17f*stock;
                        relief.Hanging(0,b,top,Math.Min(h*.63f,3.11f*b));
                        foreach (int side in new[]{-1,1})
                        {
                            float x=side*(b+.13f*stock);
                            Beam(x-.47f*stock,x+.47f*stock,top-stock,top+stock,.02f,.62f,Relief.Cedar);
                            Beam(x-.55f*stock,x+.55f*stock,top+.28f*stock,top+.61f*stock,.48f,.85f,Brass);
                        }
                    }
                    else if (gothic && h>186 && w>50)
                        relief.Pennant(0,w*.44f,h-2*stock,theme=="infernal");
                    else if (theme=="hive" && botanical)
                    {
                        // A tapered fan grows out of a low seam. It has no
                        // springing beam and no implication of a passage.
                        float root = handed*(w-1.65f*stock);
                        float height = h-1.5f*stock;
                        relief.Knee(theme,root,height-w*.75f,handed,stock,height,true);
                    }
                    else if (!carved && pair && h>2.4f*w && w>=45)
                    {
                        // Carry a narrow vertical rib between the two seats.
                        // Its finish comes from the host panel's palette.
                        float span=Math.Min(w*.36f,stock*2.3f);
                        Beam(-span,span,stock,h-stock,.01f,.46f,shadow);
                        Beam(-span*.54f,span*.54f,stock,h-stock,.41f,.72f,frame);
                        foreach (float z in new[]{stock,h-2*stock})
                            Beam(-span*1.3f,span*1.3f,z,z+stock,.02f,.92f,lacquer);
                    }
                    mesh.RecalculateBounds();
                    return mesh;
                }
                float radius = Math.Min(w*(carved ? .327f : .49f),Math.Min(72,h*.34f));
                float head = h-1.95f*stock;
                Beam(-w,w,head,h,.01f,.53f,frame);
                Beam(-w,w,head+.91f*stock,head+1.26f*stock,.52f,.82f,lacquer);
                if (timber && theme=="dojo") relief.TimberHead(head,stock);
                // Twin quarter-turns use the same radius and station as the
                // receiving beam. Square knees suit the machinery kit.
                foreach (int side in new[] { -1, 1 })
                {
                    float x = side*(w-1.6f*stock);
                    float y = head-radius;
                    float drop = side < 0 ? pierDrops.X : pierDrops.Y;
                    bool shaft = theme is "dojo" or "cathedral" && drop>=0 && y+drop>7.26f*stock;
                    var arm = new List<Vector2> { new(x,shaft ? y-.26f*stock : drop >= 0 ? -drop : y-1.35f*stock) };
                    int steps = machine ? 1 : 9;
                    for (int i=0;i<=steps;i++)
                    {
                        float t = MathF.PI*.5f*i/steps;
                        arm.Add(new(x-side*radius*(1-MathF.Cos(t)), y+radius*MathF.Sin(t)));
                    }
                    arm.Add(new(0,head));
                    var path = arm.ToArray();
                    Rib(path,11.8f,.015f,.69f,frame);
                    Rib(path,6.4f,.67f,.89f,botanical ? glint : frame);
                    Rib(path,1,.87f,.96f,timber ? lacquer : glint);
                    if (shaft) relief.Column(x,stock*1.41f,-drop,y,gothic);
                    else if (drop >= 0)
                    {
                        Beam(x-1.37f*stock,x+1.37f*stock,-drop,2.45f*stock-drop,.04f,.99f,shadow);
                        Beam(x-1.42f*stock,x+1.42f*stock,1.93f*stock-drop,2.34f*stock-drop,.98f,1,glint);
                    }
                    if ((timber && theme == "dojo") || gothic)
                        relief.Capital(x,y,side,stock,head,gothic);
                    if (theme is "hive" or "canopy_lab" or "installation" or "brassworks" or "foundry" or "tideglass")
                        relief.Knee(theme,x,y,side,stock,head,drop >= 0);
                    if (timber)
                    {
                        Beam(x-stock,x+stock,y-1.01f*stock,head+stock,.04f,.97f,frame);
                        Beam(x-1.24f*stock,x+1.24f*stock,y-.78f*stock,y-.13f*stock,.95f,1,glint);
                    }
                }
                // Tall, single-bay timber piers sometimes carry a split indigo
                // hanging. The cloth sits flat against the wall, away from play.
                if (crane) relief.Crane();
                if (shoji) relief.Shoji(head,stock,handed);
                bool arcade = theme=="cathedral" && gothic && w>132 && h>=121 && w>.94f*h;
                if (arcade) relief.BlindArcade(head,stock);
                if ((shoji || arcade || crane && h>=264) && w > 172 && h >= 121)
                    relief.GalleryRail(stock,arcade);
                bool longGallery = theme == "dojo" && w > 186 && h > 190 && h < w*1.26f;
                if (!crane && !shoji && timber && longGallery)
                    relief.Hanging(-handed*w*.48f,Math.Min(w*.18f,h*.156f),head-1.06f*stock,h*.625f);
            }
            mesh.RecalculateBounds();
            return mesh;
        }

        float spring = h - rise;
        Vector2[] Crown()
        {
            if (machine)
            {
                float cut = Math.Min(.42f * edge, rise * .64f);
                float run = silhouette == 2 ? edge * .54f : cut;
                return [new(-edge,spring), new(-edge+cut,spring+.43f*rise),
                    new(edge-run,spring+.43f*rise), new(edge,spring)];
            }
            var path = new Vector2[17];
            for (int i = 0; i < path.Length; i++)
            {
                float t = i / 8f - 1;
                float v = timber ? t*t*t*t : profile == "lancet" ? 1-Math.Abs(t) : 1-t*t;
                path[i] = new(t*edge, spring + (.07f + .47f*v) * rise);
            }
            return path;
        }
        var crown = Crown();
        Fascia(crown, h - 3*unit, .26f, shadow);
        Rib(crown, 4.25f, .16f, .75f, timber ? lacquer : frame);
        Rib(crown, 1.1f, .73f, .91f, glint);
        Beam(-w,w,h-5*unit,h,.015f,.90f,frame);
        Beam(-w,w,0,7*unit,.01f,.78f,frame);
        Beam(-w,w,6*unit,7.4f*unit,.72f,.89f,glint);

        // Flared shoes, tapering shafts and spring blocks terminate at the
        // same stations as the head. The room controls the pier rake.
        foreach (int side in new[] { -1, 1 })
        {
            float x = side * (edge - 3*unit);
            float a = x - side*unit*(silhouette == 1 ? 9 : 3);
            float b = x - side*unit*(silhouette == 2 ? 10 : 0);
            float y = side == 1 ? crown[^1].Y : crown[0].Y;
            Vector2[] shaft = [new(a,7*unit),new(a,h*.28f),new(b,y-9*unit),new(x,y)];
            Rib(shaft,5.6f,.015f,.67f,frame);
            Rib(shaft,1.35f,.66f,.84f,timber ? lacquer : glint);
            Beam(a-7*unit,a+7*unit,7*unit,17*unit,.02f,.98f,shadow);
            Beam(a-7*unit,a+7*unit,15*unit,17*unit,.95f,1,glint);
            Beam(x-8*unit,x+8*unit,y-6*unit,y+3*unit,.02f,.97f,frame);
        }

        float r = Math.Min(w * .52f, h * .31f);
        float axis = (w-r) * rng.Range(.04f,w > h ? .32f : .15f) * (rng.NextFloat() < .5f ? 1 : -1);
        float shoulder = edge - 20*unit;
        if (timber)
        {
            // One relief landscape spans the long wall. Two ridges in different
            // depth planes overlap the moon or the gate, like cut lacquer panels.
            float drift = rng.Range(-.18f,.18f);
            float y = h * .52f;
            if (silhouette == 0)
            {
                Disc(axis,y,r*.79f,.02f,.24f,glint);
                Disc(axis,y,r*.733f,.24f,.38f,lacquer);
            }
            if (silhouette == 1)
            {
                var arch = new Vector2[25];
                for (int i = 0; i < arch.Length; i++)
                {
                    float angle = MathF.PI * (1.5f - 2f*i/(arch.Length-1));
                    arch[i] = new(axis + MathF.Cos(angle)*r*.92f, y + MathF.Sin(angle)*r*.92f);
                }
                Rib(arch,4,.02f,.39f,lacquer);
                Rib(arch,1,.38f,.49f,glint);
            }
            if (silhouette == 2)
            {
                float rail = y+r*.56f;
                foreach (int side in new[] { -1, 1 })
                {
                    float x = axis + side * r * .73f;
                    Beam(x-3*unit,x+3*unit,h*.22f,rail,.015f,.39f,lacquer);
                }
                Beam(axis-r,axis+r,rail-.28f*r,rail-.18f*r,.02f,.42f,frame);
                Rib([new(axis-r,rail),new(axis-r*.64f,rail-3*unit),
                    new(axis+r*.64f,rail-3*unit),new(axis+r,rail)],3,.04f,.48f,lacquer);
            }
            Vector2[] ridge = [new(-shoulder,h*.17f), new(shoulder*(-.77f+drift), h*.27f),
                new(shoulder*(-.67f+drift),h*.29f),new(shoulder*(-.48f+drift),h*.44f),
                new(shoulder*(-.38f+drift),h*.40f),new(shoulder*(-.25f+drift),h*.32f),
                new(shoulder*.07f,h*.21f),new(shoulder*.36f,h*.30f),
                new(shoulder*.52f,h*.29f),new(shoulder*.72f,h*.37f),new(shoulder,h*.19f)];
            Fascia(ridge,7*unit,.51f,frame);
            Rib(ridge,1.25f,.50f,.63f,glint);
            Fascia([new(-shoulder,h*.23f),new(shoulder*drift,h*.124f),
                new(shoulder*.73f,h*.265f), new(shoulder,h*.16f)],7*unit,.69f,shadow);
        }
        else if (machine)
        {
            // Two load paths lead from the plinth to the overhead crane rail.
            // Keep one coloured return, with the intake on the principal wall.
            float y = h * .36f;
            float neck = Math.Min(shoulder*.63f,r*.9f);
            foreach (int side in new[] { -1, 1 })
            {
                float x = side * shoulder;
                float a = axis + side * neck;
                if (silhouette == 1) (a,x) = (x,a);
                Vector2[] spar = [new(a,7*unit),new(a,y),new(x,h*.65f),new(x,spring)];
                Rib(spar,6,.015f,.60f,shadow);
                Rib(spar,3.7f,.58f,.86f,side == 1 ? lacquer : frame);
            }
            float z = h * (silhouette == 2 ? .33f : .55f);
            float left = axis-neck*.81f, right = axis+neck*.81f;
            Beam(left,right,z-14*unit,z+14*unit,.01f,.47f,shadow);
            for (int i = -2; i <= 2; i++)
            {
                float cy = z + i*5*unit;
                Beam(left+unit,right-unit,cy-unit,cy+unit,.46f,.79f,i == 2 ? lens : glint);
            }
        }
        else
        {
            // Connect every branch to the actual underside of the crown,
            // interpolating along the same facets as the raised head moulding.
            Vector2 Socket(float x)
            {
                float t = (x/edge+1)*8;
                int i = Math.Clamp((int)t,0,crown.Length-2);
                return Vector2.Lerp(crown[i],crown[i+1],t-i);
            }
            var key = Socket(axis);
            foreach (int side in new[] { -1, 1 })
            {
                var curve = new Vector2[15];
                for (int i = 0; i < curve.Length; i++)
                {
                    float t = i / (curve.Length - 1f);
                    float v = botanical ? t*t*(3-2*t) : t*t*t;
                    float foot = side * shoulder;
                    float x = foot + (key.X-foot)*v;
                    float y = 7*unit + t*(key.Y-7*unit);
                    curve[i] = new(x,y);
                }
                Rib(curve,5.25f,.015f,.54f,frame);
                Rib(curve,1.6f,.53f,.72f,lacquer);
                // The secondary ribs spring from the same shoe. One crown forks
                // like a leaf, another follows a pointed or radial fan.
                float x0 = side * shoulder;
                float x1 = axis + side * r * .88f;
                Vector2[] branch = silhouette switch
                {
                    1 => [new(x0,8*unit),new(axis,h*.54f),Socket(x1)],
                    2 => [new(axis,8*unit),new(x1,h*.46f),key],
                    _ => [new(x0,8*unit),new(axis,h*.54f)]
                };
                Rib(branch,2.1f,.03f,.81f,glint);
            }
            if (silhouette == 0) Rib([new(axis,h*.54f),key],2.1f,.03f,.81f,glint);
            float mid = h * (silhouette == 2 ? .46f : .54f);
            Disc(axis,mid,r*.27f,.03f,.86f,shadow);
            Disc(axis,mid,r*.18f,.86f,1,lens);
        }
        mesh.RecalculateBounds();
        return mesh;
    }
}
