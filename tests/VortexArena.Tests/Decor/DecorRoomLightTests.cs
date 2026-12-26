using System.Numerics;
using VortexArena.Decor;
using VortexArena.Formats.Lighting;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests.Decor;

public class DecorRoomLightTests
{
    [Fact]
    public void PendantNeedsAReachableFrontAboveTheMachineryAndAShadowSlot()
    {
        var panel = new DecorSolvedPiece { TargetClass = DecorTargetClass.Panel,
            AnchorKey="room:6:housing:14:pump:conduit", AnchorNormal=Vector3.UnitY,
            BoundsMin=new(-22,0,-61), BoundsMax=new(22,0,61) };
        var settings = new MapLighting(LightingPath.Enhanced,24,8,6,2);
        DecorSolvedPiece Lamp(float y,float h) => new() { EmitsLight=true,
            ProfileOrModuleId="ceiling_pendant",LightPos=new(0,y,h) };
        var lamps = new[] { panel, Lamp(-151,173), Lamp(155,20), Lamp(135,172), Lamp(195,192) };
        Assert.Null(DecorRoomLight.Machinery(lamps[..3],settings,6,false));
        Assert.Null(DecorRoomLight.Machinery(lamps,settings,6,true));
        Assert.Null(DecorRoomLight.Machinery(lamps,settings with { Shadows=1 },6,false));
        Assert.Null(DecorRoomLight.Machinery(lamps,settings,1,false));
        Assert.Null(DecorRoomLight.Machinery(lamps,settings with { Quality=0 },6,false));
        var spot = DecorRoomLight.Machinery(lamps,settings,6,false);
        Assert.Equal(lamps[3].LightPos,spot!.Value.Origin);
        Assert.Equal(Vector3.Zero,spot.Value.Target);
    }

    [Fact]
    public void DetailUsesTheSameSamplesForSlopeAndPoreAndDoesNotWrapBorders()
    {
        byte[] flat = Enumerable.Repeat((byte)145,19*7).ToArray();
        Assert.All(DecorRelief.Generate(flat,19,7), pixel=>Assert.Equal(128,pixel));
        Assert.Throws<ArgumentException>(()=>DecorRelief.Generate(flat,20,7));
        int centre = 3*19+9;
        flat[centre] = 67;
        var result = DecorRelief.Generate(flat,19,7);
        Assert.Equal(result,DecorRelief.Generate(flat,19,7));
        Assert.True(result[centre*4+2]<128);
        Assert.True(result[centre*4+3]>128);
        Assert.True(result[(centre-1)*4]>128 && result[(centre+1)*4]<128);
        Assert.True(result[(centre-19)*4+1]>128 && result[(centre+19)*4+1]<128);
        flat[0]=0;
        Assert.Equal(128,DecorRelief.Generate(flat,19,7)[18*4]);
    }

    [Fact]
    public void ProjectionSelectsOnlyTheLargestGlazingAndRespectsLiveBudget()
    {
        DecorSolvedPiece Panel(int w,float alpha)
        {
            var m=new DecorMeshData();
            m.Vertices.AddRange([Vector3.Zero,new(w,0,0),new(0,0,160), new(5120,0,600)]);
            for (int i=0; i<4; i++) m.Colors.Add(new(1,1,1,i<3?alpha:.75f));
            return new(){TargetClass=DecorTargetClass.Panel,AnchorNormal=Vector3.UnitY,Mesh=m};
        }
        var pieces = new[] { Panel(560,.5f), Panel(240,.4375f), Panel(119,.5625f) };
        var settings = new MapLighting(LightingPath.Enhanced,24,8,6,2);
        var selected = DecorRoomLight.Window(pieces,settings,6,false);
        Assert.True(selected is { Foliage: true });
        var cast = selected.Value;
        Assert.Equal(120,cast.Origin.X);
        Assert.True(cast.Origin.Y>0 && cast.Travel.Z<0 && cast.Travel.Y>0);
        Assert.Null(DecorRoomLight.Window(pieces,settings with { Quality=0 },6,false));
        Assert.Null(DecorRoomLight.Window(pieces,settings with { Shadows=1 },6,false));
        Assert.Null(DecorRoomLight.Window(pieces,settings with { Path=LightingPath.Legacy },6,false));
        Assert.Null(DecorRoomLight.Window(pieces,settings,1,false));
        Assert.Null(DecorRoomLight.Window(pieces,settings,6,true));
        Assert.Null(DecorRoomLight.Window([pieces[0]],settings,6,false));
    }

    [Fact]
    public void RoomCaptureCountAndDensityRemainBoundedOnLargeMaps()
    {
        var skin = new DecorSurfaceSkinMesh();
        for (int i=0; i<60; i++)
        {
            var a = Vector3.UnitX*(i*260);
            skin.VerticesQuake.AddRange([a,a+Vector3.UnitX*220,a+Vector3.UnitY*220]);
            skin.NormalsQuake.AddRange([Vector3.UnitZ,Vector3.UnitZ,Vector3.UnitZ]);
            skin.Indices.AddRange([i*3,i*3+1,i*3+2]);
        }
        DecorSkinBatch[] skins = [new([new(){SurfaceRole=SurfaceRole.Floor}],skin,null,null,0)];
        Assert.Empty(DecorRoomLight.Reflections(skins,0));
        Assert.InRange(DecorRoomLight.Reflections(skins,1).Count,3,12);
        var selected=DecorRoomLight.Reflections(skins,2);
        Assert.InRange(selected.Count,5,16);
        Assert.All(selected,c=>{
            Assert.Equal(52,c.Position.Z);
            Assert.True(c.Extents.X<=912 && c.Extents.Z<=500);
            Assert.DoesNotContain(selected,d=>d!=c && Vector3.Distance(c.Position,d.Position)<330);
        });
    }

    [Fact]
    public void NearbyEmissiveFacesShareABoundedSpillAndOrdinaryMetalIsDark()
    {
        DecorSolvedPiece Vent(float x,float tag)
        {
            var mesh=new DecorMeshData();
            mesh.Vertices.AddRange([new(x,0,10),new(x+4,0,10),new(x+4,0,60)]);
            mesh.Indices.AddRange([0,1,2]);
            for (int i=0;i<3;i++)
            {
                mesh.Colors.Add(new(1,.25f,.06f,tag));
                mesh.Normals.Add(Vector3.UnitY);
            }
            return new() { Mesh=mesh,TargetClass=DecorTargetClass.Panel,AnchorKey="room:1:fitting:2:sleeve:module" };
        }
        var spill = Assert.Single(DecorRoomLight.Spill([Vent(0,0),Vent(4,0),Vent(74,.25f)]));
        Assert.Equal(5,spill.Position.Y);
        Assert.True(spill.Color.X>spill.Color.Y && spill.Color.Y>spill.Color.Z);
        Assert.Equal(24,DecorRoomLight.Spill(Enumerable.Range(0,70).Select(i=>Vent(i*60,.5f)).ToArray()).Count);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void RadianceBakeIsLosslessAndRejectsStaleOrBrokenCache(int quality)
    {
        var floor = new DecorSurfaceSkinMesh();
        floor.VerticesQuake.AddRange([new(-320,-320,0),new(320,-320,0),new(0,640,0)]);
        floor.NormalsQuake.AddRange([Vector3.UnitZ,Vector3.UnitZ,Vector3.UnitZ]);
        floor.Uv2.AddRange([new(.5f),new(.5f),new(.5f)]);
        floor.Indices.AddRange([0,1,2]);
        DecorSkinBatch[] pages = [new([new(){SurfaceRole=SurfaceRole.Floor}],floor,null,[250,110,3,224],1)];
        var cache = new VmapBakedCache { DocumentHash = "map-a" };
        var solution = new DecorSolution { SolutionFingerprint = "design-a" };
        DecorRadiance? Load() => DecorRadiance.Read(cache, pages, solution, quality);
        Assert.Null(Load());
        DecorRadiance.Bake(cache, pages, solution, quality);
        var expected = Assert.IsType<DecorRadiance>(DecorRadiance.Build(pages, solution, quality));
        var loaded = Assert.IsType<DecorRadiance>(Load());
        Assert.Equal(expected.Sites, loaded.Sites);
        Assert.Equal(expected.Width, loaded.Width);
        Assert.Equal(expected.Rgba, loaded.Rgba);
        Assert.Null(DecorRadiance.Read(cache, pages, solution, 3 - quality));
        Assert.Null(DecorRadiance.Read(cache, [], solution, quality));
        Assert.Null(DecorRadiance.Read(cache, pages, new() { SolutionFingerprint = "design-b" }, quality));
        cache.DocumentHash = "map-b";
        Assert.Null(Load());
        cache.DocumentHash = "map-a";
        var (name, bytes) = Assert.Single(cache.Blobs);
        cache.SetBlob(name, bytes, 99);
        Assert.Null(Load());
        cache.SetBlob(name, bytes[..^1]);
        Assert.Null(Load());
        bytes[^12] ^= 0x10;
        cache.SetBlob(name, bytes);
        Assert.Null(Load());
        DecorRadiance.Bake(cache, pages, solution, 0);
        Assert.Empty(cache.Blobs);
    }

    [Fact]
    public void ReflectionsResolveAtlasHitsAndRejectOccludedOrFairnessLights()
    {
        var floor = new DecorSurfaceSkinMesh();
        floor.VerticesQuake.AddRange([new(-320,-320,0),new(320,-320,0),new(0,640,0)]);
        floor.NormalsQuake.AddRange([Vector3.UnitZ,Vector3.UnitZ,Vector3.UnitZ]);
        floor.Uv2.AddRange([new(.5f),new(.5f),new(.5f)]);
        floor.Indices.AddRange([0,1,2]);
        DecorSkinBatch[] scene = [new([new(){SurfaceRole=SurfaceRole.Floor}],floor,null,[250,110,3,224],1)];
        DecorRadiance Sample(params DecorSolvedLight[] lamps)
            => Assert.IsType<DecorRadiance>(DecorRadiance.Build(scene,new DecorSolution{Lights=lamps},1));
        Assert.Null(DecorRadiance.Build(scene,new(),0));
        var blank = Sample();
        Assert.Single(blank.Sites);
        Assert.Equal(96*48*4,blank.Rgba.Length);
        // The south pole sees the red floor and the north pole sees the sky.
        Assert.True(blank.Rgba[0]>blank.Rgba[1] && blank.Rgba[1]>blank.Rgba[2]);
        Assert.Equal(60f,blank.Rgba[3]);
        Assert.Equal(1024f,blank.Rgba[^1]);
        Assert.Equal(blank.Rgba,Sample(
            new DecorSolvedLight{Position=new(0,0,-60),Intensity=1},
            new DecorSolvedLight{Position=new(0,0,200),Intensity=1,SourceKind=DecorLightSourceKind.FairnessFill}).Rgba);
        var lamp = new DecorSolvedLight{Position=new(0,0,200),Intensity=1};
        var lit = Sample(lamp);
        Assert.Equal(lit.Rgba,Sample(lamp).Rgba);
        Assert.True(lit.Rgba[^4] > blank.Rgba[^4]+8);
        Assert.All(lit.Rgba,p=>Assert.True(float.IsFinite(p) && p>=0));
    }

    [Fact]
    public void EveryThemeHangsALampOfItsOwnInThreeSizes()
    {
        var catalog = DecorThemeCatalog.LoadFromDirectories([Path.Combine(TestPaths.RepoRoot, "data", "decor", "themes")]);
        var seen = new HashSet<string>();
        foreach (var theme in catalog.Packs.Where(t => t.Id != "none"))
        foreach (var form in Enum.GetValues<LampForm>())
        {
            var m = DecorKitGeometry.GenerateLamp(theme.LampStyle, form, Vector3.Zero, Vector3.UnitX, 40);
            Assert.True(m.ValidateGeometry(out var error), $"{theme.Id} {form} {error}");
            Assert.InRange(m.BoundsMax.Z, -.01f, .2f);
            float reach = DecorKitGeometry.LampRadius(theme.LampStyle, form);
            Assert.All(m.Vertices, v => Assert.True(Math.Max(Math.Abs(v.X), Math.Abs(v.Y)) <= reach + .5f, $"{theme.Id} {form} reaches {v}"));
            // Bright colours are glass and give the light of the lamp. The housing stays below them.
            Assert.True(m.Colors.Any(c => Math.Max(c.X, Math.Max(c.Y, c.Z)) >= .76f), $"{theme.Id} {form} has no glass");
            Assert.True(m.Colors.Any(c => Math.Max(c.X, Math.Max(c.Y, c.Z)) < .76f), $"{theme.Id} {form} has no housing");
            Assert.InRange(m.TriangleCount, 12, 6000);
            seen.Add(m.ComputeGeometryHash());
        }
        Assert.True(seen.Count >= 36, $"Only {seen.Count} different lamps");
    }
}
