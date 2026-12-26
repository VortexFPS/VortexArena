using System.Numerics;
using System.Text;
using VortexArena.Formats;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vfs;
using VortexArena.Formats.Wavefront;
using Xunit;

namespace VortexArena.Tests;

public sealed class MapPropTests
{
    [Fact]
    public void ObjUsesQuakeAxesFlippedVAndReversedTriangleFans()
    {
        var model = ObjReader.Read("""
            mtllib ignored.mtl
            v 0 0 2
            v 3 0 2
            v 3 4 2
            v 0 4 2
            vn 0 0 1
            vt 0.2 0.75
            usemtl textures/test/one
            f -4/1/1 -3/1/1 -2/1/1 -1/1/1
            usemtl textures/test/two
            f 1 2 3
            """u8);
        var frame = Assert.Single(model.Frames);
        Assert.Equal(new Vector3(0, 0, 2), frame.Mins);
        Assert.Equal(new Vector3(3, 4, 2), frame.Maxs);
        Assert.Equal(2, model.Surfaces.Length);
        var surface = model.Surfaces[0];
        Assert.Equal("textures/test/one", Assert.Single(surface.Shaders));
        Assert.Equal(new[] { 0, 2, 1, 0, 3, 2 }, surface.Triangles);
        Assert.Equal(new Vector2(0.2f, 0.25f), surface.TexCoords[0]);
        Assert.All(model.Surfaces, s => Assert.All(s.FrameVertices[0], v => Assert.Equal(Vector3.UnitZ, v.Normal)));
    }

    [Theory]
    [InlineData("v 0 0 0\nf 1 1 2")]
    [InlineData("v 0 0 0\nf 1 1 1/1")]
    [InlineData("v NaN 0 0\nf 1 1 1")]
    [InlineData("# no faces")]
    public void InvalidObjIsARecoverableParseFailure(string text)
        => Assert.Throws<AssetParseException>(() => ObjReader.Read(Encoding.UTF8.GetBytes(text)));

    [Fact]
    public void DarkzoneExternalPropsResolveAndParse()
    {
        using var vfs = new VirtualFileSystem();
        if (!vfs.MountContentRoot(TestPaths.Data) || !vfs.Exists("maps/darkzone.bsp")) return;
        var models = BspReader.Read(vfs.ReadBytes("maps/darkzone.bsp")).Entities
            .Where(e => e.TryGetValue("model", out string? name) && name.EndsWith(".obj"))
            .Select(e => e["model"]).ToArray();
        Assert.Equal(12, models.Length);
        int triangles = 0;
        foreach (string path in models.Distinct())
        {
            Assert.True(vfs.Exists(path), $"Missing {path}. Run ./vx maps --only darkzone.");
            var model = ObjReader.Read(vfs.ReadBytes(path));
            foreach (var surface in model.Surfaces)
            {
                Assert.StartsWith("textures/", Assert.Single(surface.Shaders));
                triangles += surface.Triangles.Length / 3;
            }
        }
        Assert.Equal(545, triangles);
    }
}
