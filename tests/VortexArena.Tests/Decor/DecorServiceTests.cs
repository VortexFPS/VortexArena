using System.Numerics;
using VortexArena.Decor;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests.Decor;

public sealed class DecorServiceTests
{
    [Theory]
    [InlineData("installation")]
    [InlineData("sun_temple")]
    public void FuseRiserFitsTheRecessAndClearsItsNativeJoint(string themeId)
    {
        string path = Path.Combine(TestPaths.Data, "maps", "fuse.pk3");
        if (!File.Exists(path)) return;
        using var archive = System.IO.Compression.ZipFile.OpenRead(path);
        using var stream = archive.GetEntry("maps/fuse.bsp")!.Open();
        using var data = new MemoryStream();
        stream.CopyTo(data);
        var doc = BspToVmap.Import(BspReader.Read(data.ToArray()), "fuse");
        var map = MapInterpreter.Interpret(doc);
        var catalog = DecorThemeCatalog.LoadFromDirectories([Path.Combine(TestPaths.RepoRoot, "data", "decor", "themes")]);
        var theme = catalog.Packs.Single(t => t.Id == themeId);
        DecorReviewSettings.Configure(doc,theme);
        var solved = DecorSolver.Solve(doc,map,theme);
        Assert.True(solved.Fairness.Passed);
        DecorMeshData Mesh(string id)
        {
            var piece = Assert.Single(solved.Pieces,p => p.AnchorKey.Contains(id));
            Assert.True(piece.Mesh.ValidateGeometry(out var reason),reason);
            Assert.InRange(piece.Mesh.TriangleCount,100,3200);
            return piece.Mesh;
        }
        var vessel = Mesh(":fitting:138:sleeve:");
        Assert.InRange(vessel.BoundsMin.Z,-152,-150);
        Assert.InRange(vessel.BoundsMin.Y,-31.5f,-30);
        Assert.InRange(vessel.BoundsMax.Y,38,39.5f);
        var cabinet = Mesh(":pump:");
        Assert.InRange(cabinet.BoundsMin.X,-1095.5f,-1094);
        var baseRing = Mesh(":plinth:");
        Assert.InRange(baseRing.BoundsMin.Z,-240,-239);
        Assert.InRange(baseRing.BoundsMax.Z,-185,-184);
        var header = Mesh(":header:");
        Assert.InRange(header.BoundsMin.X,-839.5f,-838.5f);
        if (themeId=="installation")
        {
            var well = Mesh(":well:");
            Assert.InRange(well.BoundsMin.Z,-256,-255.9f);
            Assert.InRange(well.BoundsMax.Z,-254,-253);
            Assert.Contains(cabinet.Colors,c => c.X>.5f && c.Y<.1f);
            Assert.Contains(vessel.Colors,c => c.W==0 && c.Z>.8f);
            // The kit-wide wear pass can dim the white enamel by up to 14%.
            Assert.Contains(vessel.Colors,c => c.W==.75f && c.X>.67f && c.Y>.69f && c.Z>.71f);
        }
        else
        {
            Assert.DoesNotContain(solved.Pieces,p => p.AnchorKey.Contains(":well:"));
            Assert.Contains(cabinet.Colors,c => c.W==.5f && c.Y>.4f);
            var radii = DecorSkinBatcher.Build(doc,solved.Surfaces)
                .SelectMany(batch=>batch.Skin.SurfaceAttributes)
                .Where(v=>v.X==.125f && v.Y==.75f && v.W==0)
                .Select(v=>v.Z*128f).ToArray();
            // The pump's closed nine-point ring spans Y = -24..32.
            // Its skin sits one normal offset beyond the 28-unit radius.
            float offset=DecorSurfaceSkinBuilder.DefaultNormalOffset;
            foreach (float r in new[] { 8f, 16f, 28f })
                Assert.Contains(radii,v=>Math.Abs(v-r-offset)<.01f);
            Assert.All(radii,r=>Assert.InRange(r,4f,30f));
            // The original 16-unit ferrule belongs to a different room than
            // the riser. Its front edge still needs an uninterrupted hoop.
            Assert.Contains(vessel.Vertices,p => p.X < -1087 && Math.Abs(p.Z+32)<7);
        }
    }

    [Fact]
    public void FuseFurnaceNeedsARealHousingAndASupportedFloor()
    {
        string path = Path.Combine(TestPaths.Data, "maps", "fuse.pk3");
        if (!File.Exists(path)) return;
        using var archive = System.IO.Compression.ZipFile.OpenRead(path);
        using var stream = archive.GetEntry("maps/fuse.bsp")!.Open();
        using var data = new MemoryStream();
        stream.CopyTo(data);
        var doc = BspToVmap.Import(BspReader.Read(data.ToArray()), "fuse");
        var map = MapInterpreter.Interpret(doc);
        var fields = new DecorFieldSampler(doc,map);
        var catalog = DecorThemeCatalog.LoadFromDirectories([Path.Combine(TestPaths.RepoRoot, "data", "decor", "themes")]);
        var theme = catalog.Packs.Single(t => t.Id == "stone_keep");
        DecorReviewSettings.Configure(doc,theme);
        var solved = DecorSolver.Solve(doc,map,theme,fields: fields);
        Assert.True(solved.Fairness.Passed);
        var hearth = Assert.Single(solved.Pieces,p => p.AnchorKey.Contains(":hearth:"));
        var ferrule = Assert.Single(solved.Pieces,p => p.AnchorKey.Contains(":ferrule:"));
        Assert.True(ferrule.Mesh.ValidateGeometry(out var issue),issue);
        Assert.InRange(ferrule.BoundsMin.Z,-240,-239);
        Assert.InRange(ferrule.BoundsMax.Z,-185,-184);
        Assert.True(hearth.Mesh.ValidateGeometry(out var error),error);
        Assert.InRange(hearth.Mesh.TriangleCount, 120, 500);
        Assert.InRange(hearth.BoundsMin.Z,-256,-255.6f);
        Assert.InRange(hearth.BoundsMax.Z,-254,-253);
        Assert.True(hearth.BoundsMin.X < -1130 && hearth.BoundsMax.X < -1090);
        Assert.All(hearth.Mesh.Colors.Select((c,i) => (c,i)).Where(a => a.c.W == 0),
            a => Assert.True(hearth.Mesh.Normals[a.i].Z > .99f));
        var spill = DecorRoomLight.Spill([hearth]);
        Assert.NotEmpty(spill);
        Assert.All(spill, light => Assert.True(light.Position.Z > hearth.BoundsMax.Z));
        Assert.True(DecorCacheCodec.TryDecode(DecorCacheCodec.Encode(solved),out var loaded,out var reason),reason);
        var cached = Assert.Single(loaded!.Pieces,p => p.AnchorKey == hearth.AnchorKey);
        Assert.True(cached.Mesh.Vertices.SequenceEqual(hearth.Mesh.Vertices));
        var pump = Assert.Single(solved.Pieces,p => p.AnchorKey.Contains(":pump:"));
        doc.Decor.Recipe.PieceOverrides.Add(new(){ PieceId = pump.PieceId, Removed = true });
        var cleared = DecorSolver.Solve(doc,map,theme,fields: fields);
        Assert.DoesNotContain(cleared.Pieces,p => p.AnchorKey.Contains(":hearth:"));
    }

    [Fact]
    public void FuseHardwareFollowsTheHostAndWorldPaintAcrossRoomRerolls()
    {
        string path = Path.Combine(TestPaths.Data, "maps", "fuse.pk3");
        if (!File.Exists(path)) return;
        using var archive = System.IO.Compression.ZipFile.OpenRead(path);
        using var stream = archive.GetEntry("maps/fuse.bsp")!.Open();
        using var data = new MemoryStream();
        stream.CopyTo(data);
        var doc = BspToVmap.Import(BspReader.Read(data.ToArray()), "fuse");
        var map = MapInterpreter.Interpret(doc);
        var fields = new DecorFieldSampler(doc,map);
        var catalog = DecorThemeCatalog.LoadFromDirectories([Path.Combine(TestPaths.RepoRoot, "data", "decor", "themes")]);
        var theme = catalog.Packs.Single(t => t.Id == "brassworks");
        DecorReviewSettings.Configure(doc,theme);
        var recipe = doc.Decor.Recipe;
        var solved = DecorSolver.Solve(doc,map,theme,fields: fields,keepEditable: true);
        Assert.True(solved.Fairness.Passed);
        DecorSolvedPiece Piece(string key) => Assert.Single(solved.Pieces,p => p.PieceId.Contains(key));

        // A coupling on the curved host must sit over the shader's painted
        // shoulder. Use the renderer's Godot coordinates and mask phase.
        void CheckTube(int id, int axis)
        {
            var piece = Piece($":fitting:{id}:sleeve:");
            Assert.True(piece.Mesh.ValidateGeometry(out var error),error);
            var patch = doc.Patches.Single(p => p.Id == id);
            var ring = patch.Controls.Take(9).ToArray();
            float lo = patch.Controls.Min(v => v[axis]), hi = patch.Controls.Max(v => v[axis]);
            var vertices = piece.Mesh.Vertices;
            Assert.InRange(piece.BoundsMin[axis],lo-.02f,hi);
            Assert.InRange(piece.BoundsMax[axis],lo,hi+.02f);
            Assert.Contains(piece.Mesh.Colors,c => c.W == .25f);
            // Real quadratic tubes bulge beyond the nominal radius along the
            // diagonal. Measure to the same tessellated skin used by the BSP.
            int subdivisions = VmapGeometryBuilder.DefaultPatchSubdivisions;
            var rim = Enumerable.Range(0,4*subdivisions).Select(k =>
            {
                int i = 2*(k/subdivisions);
                float u = k%subdivisions/(float)subdivisions;
                return (1-u)*(1-u)*ring[i] + 2*u*(1-u)*ring[i+1] + u*u*ring[i+2];
            }).ToArray();
            foreach (var point in vertices.Distinct())
            {
                var p = point;
                p[axis] = rim[0][axis];
                float nearest = float.PositiveInfinity;
                for (int i=0; i<rim.Length; ++i)
                {
                    var a = rim[i];
                    var edge = rim[(i+1)%rim.Length]-a;
                    float k = Math.Clamp(Vector3.Dot(edge,p-a)/edge.LengthSquared(),0,1);
                    nearest = Math.Min(nearest,Vector3.Distance(p,a+k*edge));
                }
                Assert.InRange(nearest,0,7.51f);
            }
            int seed = solved.Seed;
            var weather = new Vector3(seed & 1023,(seed>>10)&1023,(seed>>20)&1023)*3.73f;
            float offset = axis == 0 ? weather.X : axis == 1 ? -weather.Z : weather.Y;
            int checks = 0;
            for (int i=(int)MathF.Floor((lo+offset)/139)-1; i<=(int)MathF.Ceiling((hi+offset)/139); i++)
            {
                float at = 139*i+69.5f-11-offset;
                if (at<lo+14 || at>=hi-14) continue;
                foreach (float lip in new[]{-.65f,.65f})
                    Assert.Contains(vertices,p => Math.Abs(p[axis]-(at+lip)) < .01f);
                checks++;
            }
            Assert.True(checks>0);
        }
        CheckTube(138,2);
        CheckTube(429,0);
        CheckTube(295,1);
        // Real elbow (427), liquid (202) and capped end discs stay untouched.
        Assert.DoesNotContain(solved.Pieces,p => p.PieceId.Contains(":fitting:427:") || p.PieceId.Contains(":fitting:202:"));
        var top = Piece(":fitting:201:");
        var bottom = Piece(":fitting:237:");
        Assert.True(top.BoundsMin.Z >= 72 && bottom.BoundsMax.Z <= 28);
        Assert.Contains(top.Mesh.Colors,c => c.W == 0);
        Assert.Contains(bottom.Mesh.Colors,c => c.W == 0);
        Assert.True(Piece(":housing:201:right:").BoundsMax.Z < Piece(":housing:201:left:").BoundsMax.Z);
        Assert.DoesNotContain(solved.Pieces,p => p.AnchorKey.Contains(":hearth:"));
        var pump = Piece(":pump:");
        Assert.InRange(pump.BoundsMin.X,-1095.5f,-1094);
        // The first 24 units of the beam are obstructed by the ramp.
        // Both long sides of the deck are bare, and each carries its own channel.
        var beams = solved.Pieces.Where(p => p.PieceId.Contains(":beam:")).ToArray();
        Assert.Equal(2,beams.Length);
        var beam = Assert.Single(beams,p => p.AnchorNormal.Y > 0);
        Assert.InRange(beam.BoundsMin.X,-1640,-1628);
        Assert.InRange(beam.BoundsMax.X,-950,-944);
        Assert.InRange(beam.BoundsMax.Y,-496,-488.5f);
        var curb = Assert.Single(solved.Pieces,p => p.PieceId.Contains(":runner:") && p.BoundsMax.X < -1600);
        var shoe = Piece(":shoe:");
        foreach (var point in curb.Mesh.Vertices)
        {
            Assert.InRange(point.X,-1666.1f,-1637.9f);
            var slope = Vector3.Normalize(new Vector3(0,.5f,1));
            Assert.InRange(Vector3.Dot(point-new Vector3(-1652,-144,-112),slope),-6.1f,2.7f);
        }
        Assert.InRange(shoe.BoundsMax.Y,-126,-124);
        Assert.InRange(shoe.BoundsMin.Z,-126.1f,-125.9f);
        Assert.Contains(solved.Pieces,p => p.PieceId.Contains(":grille:") && p.Mesh.ValidateGeometry(out _));

        var old = Piece(":fitting:138:").Mesh.Vertices;
        recipe.RoomOverrides.Add(new(){ RoomKey = map.Rooms.Single(r => r.Id==5).Key, Seed = 987654 });
        recipe.PieceOverrides.Add(new(){ PieceId = shoe.PieceId, Removed = true });
        recipe.PaintedMasks.Add(new(){ Channel="clear", TargetKey="world", Center=curb.Mesh.Vertices[^1], Radius=4, Strength=1 });
        solved = DecorSolver.SolveRoom(doc,map,5,theme,solved,fields,keepEditable: true);
        Assert.DoesNotContain(solved.Pieces,p => p.PieceId == shoe.PieceId || p.PieceId == curb.PieceId);
        Assert.True(old.SequenceEqual(Piece(":fitting:138:").Mesh.Vertices));
        CheckTube(429,0);

        // Exercise positive and negative components of a non-trivial world phase.
        recipe.Seed = 0x3e45575;
        recipe.Wear = 0;
        solved = DecorSolver.Solve(doc,map,theme,fields: fields);
        Assert.True(Piece(":pump:").Mesh.TriangleCount < pump.Mesh.TriangleCount);
        CheckTube(138,2);
        CheckTube(429,0);
        CheckTube(295,1);
    }
}
