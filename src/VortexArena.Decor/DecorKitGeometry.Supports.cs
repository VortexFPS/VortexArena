using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    internal static DecorMeshData GenerateWallSupport(string theme,string type,DecorModuleSpec spec,
        string material, DecorColorGrade grade,int hand,float axis=0)
    {
        var mesh = new DecorMeshData { MaterialName=material,ColorGrade=grade };
        var relief=new Relief(mesh,spec);
        if (type=="carrier") relief.Carrier(theme);
        else if (type=="pier") relief.Pier(theme);
        else if (type=="lintel") relief.Lintel(theme,hand,axis);
        else if (type=="jamb") relief.Jamb(theme);
        else if (type=="pocket") relief.CopperPocket(hand);
        else relief.Dado(theme);
        mesh.RecalculateBounds();
        return mesh;
    }

    private sealed partial class Relief
    {
        private static Vector4 Stock(string theme) => theme=="dojo" ? Cedar : theme=="cathedral" ? Onyx : Clay;
        private static Vector4 Facing(string theme) => theme=="dojo" ? Lacquer : theme=="cathedral" ? Brass : Limestone;

        // Close the curved shoulder of the display against the adjoining
        // lintel. Only a framed opening on this same elevation gets a return.
        internal void ReceivingPost(string theme,int side)
        {
            float outer=W*side;
            float width=Math.Min(8.8f*U,W*.105f);
            float inner=outer-side*width;
            var body=Stock(theme);
            var face=Facing(theme);
            // The greenhouse shell sweeps out over this bed. Recess its post
            // so the projecting ceramic profile retains its continuous curve.
            float front=theme=="canopy_lab" ? .41f : .73f;
            Box(outer,inner,0,H,.01f,front,body);
            Box(outer,outer-side*width*.31f,0,H,front-.03f,front+.12f,face);
            Box(outer,inner,0,width*1.26f,.20f,.86f,body);
            Box(outer,inner,width,width*1.23f,.81f,.93f,Brass);
            float z=H-Math.Min(H*.3f,94);
            Box(outer,inner,z,z+width*.52f,front-.04f,front+.09f,face);
            Box(outer,inner,z+width*.48f,z+width*.59f,front+.06f,front+.15f,Brass);
        }

        // A solid gallery cheek only needs one shaft. A miniature arcade
        // here suggests an opening where there is no passage.
        internal void Carrier(string theme)
        {
            float r=Math.Min(W*.46f,H*.108f);
            float top=H-1.34f*r;
            Column(0,r,0,top,theme=="cathedral");
            Box(-1.29f*r,1.29f*r,top,top+.67f*r,.01f,.76f,Stock(theme));
            Box(-W,W,top+.67f*r,H,.01f,.86f,Stock(theme));
            Box(-W,W,top+.75f*r,top+.92f*r,.75f,.94f,Brass);
        }

        internal void Lintel(string theme,int hand,float axis)
        {
            var core=Stock(theme);
            var paint=theme=="dojo" ? Heartwood : theme=="cathedral" ? Porphyry : Facing(theme);
            float r=Math.Min(H,94)*.21f;
            float z=H-r*1.52f;
            Box(-W,W,z,H,.025f,.65f,core);
            Box(-W,W,H-r*.54f,H,.60f,.86f,paint);
            Box(-W,W,z,z+r*.18f,.62f,.87f,Brass);
            if (theme=="dojo")
            {
                // The adjacent mural already supplies a full-height post.
                // Seat the beam directly on it. Only the far end drops to
                // the new jamb. This also leaves the real portal as the
                // sole arch, even when it is offset beneath the eaves.
                float y = z-1.05f*r;
                Box(-W,W,y,z,.01f,.49f,Cedar);
                Box(-W,W,y,y+.22f*r,.47f,.71f,Heartwood);
                foreach(int side in new[]{-1,1})
                {
                    if (side!=hand)
                    {
                        Box(side*W,side*(W-1.45f*r),y-.41f*r,H,.01f,.82f,Cedar);
                        Box(side*W,side*(W-2.05f*r),y-.21f*r,y+.23f*r,.53f,.93f,Heartwood);
                        Box(side*W,side*(W-2.05f*r),y+.14f*r,y+.25f*r,.89f,.98f,Brass);
                        continue;
                    }
                    float x=side*(W-1.18f*r);
                    Box(x-r*.79f,x+r*.79f,.0f,H,.02f,.81f,Cedar);
                    Box(x-r*.91f,x+r*.91f,0,.49f*r,.72f,.93f,Brass);
                    Box(x-r,x+r,.49f*r,.82f*r,.51f,.95f,Heartwood);
                    Box(x-.68f*r,x+.68f*r,.78f*r,y,.72f,.882f,Heartwood);
                    float to=x-side*r*2.09f;
                    Box(x+side*.96f*r,to,y-.17f*r,y+.69f*r,.55f,.91f,Cedar);
                    Box(x+side*.96f*r,to,y+.51f*r,y+.67f*r,.88f,.99f,Brass);
                    Box(x+side*.99f*r,x-side*r*1.52f,y-.54f*r,y-.14f*r,.39f,.88f,Heartwood);
                    Box(x-.55f*r,x+.55f*r,y-.25f*r,z+.71f*r,.88f,.93f,Lacquer);
                    Stud(new(x,y+.24f*r),.217f*r,.92f,.999f,Gold,8);
                }
                return;
            }
            foreach(int side in new[]{-1,1})
            {
                bool returnToPanel=side!=hand;
                float x=side*(W-(returnToPanel ? 1.01f : 1.18f)*r);
                // Keep these braces local to their bearing, even on a very
                // deep spandrel. Joining them fabricates a second arch.
                float reach=Math.Min(W*.32f,r*2.83f);
                var start=new Vector2(x,Math.Max(r*.75f,z-3.02f*r));
                var end=new Vector2(x-side*reach,z);
                Stroke(start,new(x,z),end,r*.46f,r*.87f,r*.36f,.12f,.69f,core,16);
                Stroke(start,new(x,z),end,r*.25f,r*.55f,r*.16f,.66f,.92f,paint,16);
                Stroke(start,new(x,z),end,r*.06f,r*.10f,r*.06f,.86f,.97f,Brass,16);
                Box(x-r*.80f,x+r*.80f,r*.31f,H-.36f*r,.26f,.82f,core);
                Box(x-r,x+r,0,r*.52f,.39f,.88f,paint);
                Box(x-r,x+r,H-r*1.41f,H-r*.71f,.61f,.92f,Bronze);
                Stud(new(x,H-r*1.04f),.246f*r,.9f,.99f,Gold);
                if (returnToPanel)
                {
                    Box(side*W,x,0,H,.01f,.81f,core);
                    Box(side*W,x-side*r*.8f,r*.31f,r*.94f,.65f,.88f,core);
                    Box(side*W,x-side*r*.9f,r*.5f,r*.63f,.84f,.94f,Brass);
                    Box(side*W,x,H-r*.53f,H,.79f,.96f,paint);
                }
            }
            if(theme=="cathedral")
            {
                // Centre a small quatrefoil on the real portal, independently
                // of the unequal spans either side of it. Omit it if the
                // opening is too close to a bracket to seat the carving.
                float dia = Math.Min(H*.55f,W*.38f);
                if (Math.Abs(axis)+dia*.6f > W*.61f) return;
                var centre=new Vector2(axis,z-dia*.53f);
                Stud(centre,dia*.53f,.015f,.64f,Onyx,16);
                Stud(centre,dia*.488f,.624f,.76f,Brass,16);
                Stud(centre,dia*.448f,.748f,.81f,Porphyry,16);
                for (int i=0;i<4;i++)
                {
                    float a = MathF.PI*.5f*i;
                    var d = new Vector2(MathF.Cos(a),MathF.Sin(a));
                    var t = new Vector2(-d.Y,d.X);
                    foreach (int side in new[]{-1,1})
                        Stroke(centre+d*(dia*.07f),centre+(d*.34f+side*t*.21f)*dia,
                            centre+d*(dia*.39f),dia*.018f,dia*.046f,dia*.009f,.808f,.963f,Gold,7);
                }
                Stud(centre,dia*.10f,.82f,.98f,Gold,8);
                Stud(centre,dia*.072f,.968f,1,Lacquer,8);
            }
        }

        internal void Jamb(string theme)
        {
            if (theme is "dojo" or "cathedral" && H>5*W)
            {
                Column(0,W,0,H,theme=="cathedral");
                return;
            }
            var stock=Stock(theme);
            var facing=Facing(theme);
            float foot=Math.Min(H*.17f,W*1.48f);
            Box(-W*.86f,W*.86f,0,H,.01f,.46f,stock);
            Box(-W,W,0,foot,.06f,.83f,Slate);
            Box(-W,W,foot*.79f,foot,.80f,.95f,Brass);
            Duct([new(0,foot),new(0,H)],W*.67f,.43f,.87f,facing);
            Box(-W,W,H-foot*.59f,H,.41f,.87f,stock);
            Box(-W,W,H-foot*.50f,H-foot*.32f,.84f,.94f,Brass);
        }

        internal void CopperPocket(int hand)
        {
            float gauge=Math.Min(W*.089f,H*.089f);
            var recess=RoundWindow(W-gauge*1.12f,gauge*1.13f,H-gauge*1.13f,gauge*1.83f);
            Plate(recess,.01f,.218f,Clay);
            Rebate(recess,gauge,(-.03f,.12f,Bronze),(-.03f,.36f,Bronze),(.12f,.46f,Brass),
                (.19f,.48f,Brass),(.22f,.73f,Clay),(.48f,.91f,Limestone),(.88f,.92f,Limestone),
                (1,.73f,Limestone),(1,.02f,Clay));
            // The apron climbs to the side with the most free wall. A curved
            // handrail joins the low and high edges of the same ceramic panel.
            float z=H*.30f;
            float run=W-gauge*1.94f;
            Vector2[] lip=[new(-hand*run,z),new(-hand*W*.27f,z),new(-hand*W*.18f,z+H*.024f),
                new(hand*W*.061f,z+H*.226f),new(hand*W*.157f,z+H*.25f),new(hand*run,z+H*.25f)];
            Plate([new(-hand*run,gauge*1.65f),..lip,new(hand*run,gauge*1.65f)],.21f,.61f,Limestone);
            Line(lip,gauge*.32f,.56f,.83f,Bronze);
            Line(lip,gauge*.119f,.78f,.91f,Brass);
            foreach(int side in new[]{-1,1})
            {
                float x=run*.79f*side;
                Box(x-gauge*.52f,x+gauge*.52f,H-gauge*2,H-gauge*1.15f,.18f,.66f,Bronze);
                Box(x-gauge*.45f,x+gauge*.45f,H-gauge*1.95f,H-gauge*1.74f,.60f,.77f,
                    new(1,.39f,.068f,.50f));
            }
        }

        internal void Pier(string theme)
        {
            if (theme is "dojo" or "cathedral" && H>3*W)
            {
                Tower(theme=="cathedral");
                return;
            }
            var stone=Stock(theme);
            var finish=Facing(theme);
            float stock=Math.Min(W*.18f,H*.048f);
            float step=stock*1.9f;
            // Twin shafts sit on one stepped plinth with a common capital.
            // The long uninterrupted centre is left as a recess in the wall.
            Box(-W,W,0,step,.02f,.81f,stone);
            Box(-W,W,step*.74f,step*.90f,.73f,.95f,finish);
            Box(-W,W,H-step,H,.01f,.73f,stone);
            Box(-W,W,H-step,H-.84f*step,.62f,.91f,finish);
            foreach(int side in new[]{-1,1})
            {
                float x=side*(W-stock*1.32f);
                Box(x-stock,x+stock,step,H-step,.02f,.63f,stone);
                if (theme=="cathedral")
                {
                    foreach(int flute in new[]{-1,0,1})
                    {
                        float px=x+flute*.54f*stock;
                        Duct([new(px,step),new(px,H-step)],stock*.28f,.6f,.88f,flute==0?Slate:Onyx);
                    }
                }
                else Duct([new(x,step),new(x,H-step)],stock*.88f,.58f,.83f,finish);
                foreach(float y in new[]{step*1.23f,H-step*1.23f})
                {
                    Box(x-1.21f*stock,x+1.21f*stock,y-.46f*stock,y+.46f*stock,.38f,.91f,stone);
                    Box(x-1.22f*stock,x+1.22f*stock,y-.30f*stock,y+.21f*stock,.80f,.97f,Brass);
                    Stud(new(x,y),stock*.205f,.94f,1,Gold,8);
                }
            }
            if (theme=="canopy_lab")
            {
                float h=Math.Min(H*.235f,W*1.76f);
                var recess=RoundWindow(W*.51f,H*.53f,H*.53f+h,W*.19f);
                Plate(recess,.01f,.39f,Clay);
                Rebate(recess,stock*.57f,(0,.16f,Brass),(0,.61f,Bronze),(.43f,.82f,Limestone),
                    (.72f,.82f,Limestone),(1,.69f,Brass),(1,.02f,Clay));
                var center=new Vector2(0,H*.53f+.5f*h);
                Stud(center,W*.414f,.31f,.63f,Bronze,24);
                Stud(center,W*.361f,.62f,.79f,Clay,24);
            }
        }

        internal void Dado(string theme)
        {
            var edge=Facing(theme);
            var field=Stock(theme);
            float r=H*.10f;
            Box(-W,W,0,H-r,.01f,.24f,field);
            Box(-W,W,H-r*1.8f,H,.18f,.87f,edge);
            Box(-W,W,H-r*1.87f,H-r*1.57f,.67f,.95f,Brass);
            Box(-W,W,0,r*.97f,.16f,.59f,edge);
            foreach(int side in new[]{-1,1})
            {
                float x=side*(W-1.29f*r);
                Box(x-r,x+r,r*.44f,H-r,.18f,.74f,field);
                Box(x-r,x+r,H-2.54f*r,H-.27f*r,.41f,.91f,Bronze);
                Stud(new(x,H-1.24f*r),r*.48f,.88f,1,Gold);
            }
            if(theme=="canopy_lab")
            {
                var ring=RoundWindow(W-r*3,r*1.55f,H-2.5f*r,1.74f*r);
                Rebate(ring,r*.49f,(0,.22f,Bronze),(0,.52f,Clay),(.55f,.68f,Limestone),
                    (.83f,.68f,Limestone),(1,.47f,Brass),(1,.21f,Clay));
            }
        }
    }
}
