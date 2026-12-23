using System.Numerics;
using VortexArena.Decor;
using Xunit;

namespace VortexArena.Tests.Decor;

public class DecorWeatherTests
{
    [Fact]
    public void AtlasIsStableSparseAndWrapsWithoutHardBorders()
    {
        byte[] rgba = DecorWeather.Generate();
        int n = DecorWeather.Size;
        Assert.Equal(4*n*n,rgba.Length);
        Assert.True(rgba.AsSpan().SequenceEqual(DecorWeather.Generate()));
        for (int c=0; c<4; c++)
        {
            int At(int x,int y) => rgba[4*((y%n)*n+x%n)+c];
            int count = 0;
            long wrapX=0, wrapY=0, dx=0, dy=0;
            for (int y=0; y<n; y++)
            for (int x=0; x<n; x++)
            {
                int value = At(x,y);
                if (value >= 85) count++;
                int a = Math.Abs(value-At(x+1,y)), b = Math.Abs(value-At(x,y+1));
                dx += a;
                dy += b;
                if (x == n-1) wrapX += a;
                if (y == n-1) wrapY += b;
            }
            Assert.InRange(count, n*n/400, c == 3 ? n*n-1 : n*n/3);
            Assert.InRange(wrapX*n,1L,dx*3);
            Assert.InRange(wrapY*n,1L,dy*3);
            if (c == 2) Assert.True(dx > 2*dy); // drips must run down a wall
        }
    }

    [Fact]
    public void InferPipeDirectionsEvenWhenImportedAsCeilingOrWallPanel()
    {
        static byte Axis(Vector3 size,string name="panel-rs01",int brush=0) =>
            DecorElevation.PipeAxis(new InterpretedSurfaceRun
            {
                DominantMaterial="textures/exx/"+name, BoundsMax=size, SourceFaces=[(brush,1)]
            });
        Assert.Equal(1,Axis(new(564,56,56)));
        Assert.Equal(2,Axis(new(56,404,56)));
        Assert.Equal(3,Axis(new(56,56,264)));
        Assert.Equal(3,Axis(new(56,56,264),"wall-bigrib02"));
        Assert.Equal(0,Axis(new(56,56,264),"wall-crete"));
        Assert.Equal(0,Axis(new(56,56,264),brush:41));
        Assert.Equal(0,Axis(new(56,0,264)));
        Assert.Equal(0,Axis(new(56,56,56)));
    }

    [Fact]
    public void StripeFollowsTheLeftShoulderEvenOnRotatedRamps()
    {
        foreach (float angle in new[] { 0f, .64f, 1.57f, 2.42f, MathF.PI })
        {
            var m = new DecorSurfaceSkinMesh();
            var rot = Matrix4x4.CreateRotationZ(angle);
            var n = Vector3.TransformNormal(Vector3.Normalize(new Vector3(-.5f,0,1)),rot);
            var offset = new Vector3(-1780, 310, 277);
            foreach (var v in new Vector3[] { new(0,192,0),new(0,0,0),new(384,0,192),new(384,192,192) })
            {
                m.VerticesQuake.Add(Vector3.Transform(v,rot)+offset+n*DecorSurfaceSkinBuilder.DefaultNormalOffset);
                m.NormalsQuake.Add(n);
            }
            var ends = new List<DecorRampEnd>();
            var coords = Assert.IsType<Vector4[]>(DecorRamp.Coordinates(m,ends));
            Assert.Equal(2, ends.Count);
            Assert.True(Vector3.Distance(ends[0].Centre, offset+Vector3.Transform(new Vector3(0,96,0), rot)) < .002f);
            Assert.True(Vector3.Distance(ends[1].Centre, offset+Vector3.Transform(new Vector3(384,96,192), rot)) < .002f);
            Assert.Equal(-ends[0].Outward, ends[1].Outward);
            Assert.True(Vector3.Dot(ends[1].Outward,Vector3.TransformNormal(Vector3.UnitX,rot)) > .999f);
            Assert.All(ends, end => Assert.Equal(192,end.Width,2));
            Assert.True(coords[0].X < .001f && coords[0].Y < .001f);
            Assert.True(coords[2].X > .999f && coords[2].Y > .999f);
            Assert.InRange(coords[2].Z*1024,191.99f,192.01f);
            m.VerticesQuake[1] += n;
            Assert.Null(DecorRamp.Coordinates(m, ends));
            Assert.Equal(2, ends.Count);
            m.VerticesQuake.RemoveAt(1);
            m.NormalsQuake.RemoveAt(1);
            Assert.Null(DecorRamp.Coordinates(m, ends));
            Assert.Equal(2, ends.Count);
        }
    }
}
