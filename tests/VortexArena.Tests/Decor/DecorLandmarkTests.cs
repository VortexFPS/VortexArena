using System.Numerics;
using VortexArena.Decor;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests.Decor;

public sealed class DecorLandmarkTests
{
    // Two elevations, each nine columns by two courses. The small room containing
    // the eye is deliberately a different room from the large display walls.
    private static (VmapDocument Doc, InterpretedMap Map) Gallery(bool blockSouth,
        GameplayEntityKind? source, bool adjacent = true, bool split = false)
    {
        var doc = new VmapDocument();
        doc.Decor.Recipe.KeepCustomTextures = false;
        doc.Decor.Recipe.Detail = 1;
        void Solid(Vector3 min, Vector3 max)
        {
            var b = EditorRadiantInteraction.BuildBoxBrush(min,max,"textures/test/marble");
            b.Id = doc.NextBrushId();
            doc.Brushes.Add(b);
        }
        Solid(new(0,-24,-16),new(1152,792,0));
        Solid(new(0,-24,0),new(1152,0,384));
        Solid(new(0,768,0),new(1152,792,384));
        int y = blockSouth ? 192 : 576;
        Solid(new(0,y-8,0),new(1152,y+8,384));
        var cells = new Dictionary<VoxelCoord,PlayableAirCell>();
        for (int i = 0; i < 36; i++)
        for (int j = 0; j < 24; j++)
        for (int k = 0; k < 12; k++)
            cells[new(i,j,k)] = new((split ? j < 18 : j is 11 or 12) ? 2 : 1,32,k*32+16,384,false,false);
        InterpretedSurfaceRun Wall(int id, int plane, int sign) => new()
        {
            Id = id, RoomId = split && plane == 0 ? 2 : 1, Class = SurfaceClass.Wall, Normal = Vector3.UnitY * sign,
            BoundsMin = new(0,plane,0), BoundsMax = new(1152,plane,384),
            SpanLength = 1152, Height = 384, Area = 1152*384,
            Polygons = [[new(0,plane,0),new(1152,plane,0),new(1152,plane,384),new(0,plane,384)]],
        };
        var map = new InterpretedMap
        {
            Rooms = [
                new() { Id = 1, Key = "gallery", FootprintArea = 1000, VoxelCount = 9000, AdjacentRoomIds = adjacent ? [2] : [] },
                new() { Id = 2, Key = "route", FootprintArea = 2000, AdjacentRoomIds = adjacent ? [1] : [] }
            ],
            Voxels = new(32,Vector3.Zero,new(1152,768,384),cells,[]),
            Surfaces = [Wall(1,0,1), Wall(2,768,-1)],
            Entities = source.HasValue
                ? [new() { EntityId = 1, Kind = source.Value, RoomId = 2, Origin = new(576,384,32) }] : [],
            Portals = source.HasValue ? [] :
                [new() { RoomA = 1, RoomB = 2, Center = new(576,384,48), IsWalkable = true }],
        };
        return (doc,map);
    }

    private static DecorThemePack Pack(string profile, string theme = "gallery") => new()
    {
        Id = theme,
        KitRules = [new()
        {
            RuleId = "architecture", Kind = DecorKitRuleKind.Module, TargetClass = DecorTargetClass.Panel,
            ProfileOrModuleId = profile, Width = 128, Height = 160, ReliefDepth = 7,
            DensityWeight = 2, ScaleDial = DecorDialKind.Detail, MaterialRole = SurfaceRole.WallMain,
        }]
    };

    // The ivory feather tint is unique to the crane. Vertex shading varies
    // its brightness, but preserves the pigment's channel ratio.
    private static bool HasCrane(DecorSolvedPiece piece) => piece.Mesh.Colors.Any(c =>
        c.W == .25f && c.X > 0 && Math.Abs(c.Y/c.X-.87f) < .0001f);

    [Fact]
    public void RoofSeatsJoinStackedBrushesWithoutBridgingARecess()
    {
        static Vector3[] Course(float x0,float x1,float z0,float z1) =>
            [new(x0,0,z0),new(x1,0,z0),new(x1,0,z1),new(x0,0,z1)];
        var wall=new InterpretedSurfaceRun
        {
            Class=SurfaceClass.Wall,Normal=Vector3.UnitY,SpanLength=620,Height=384,
            FootEnd=new(620,0,0),HeadStart=new(0,0,384),HeadEnd=new(620,0,384),
            Polygons = [
                Course(0,620,0,344),
                Course(0,224,344,352),Course(281,413,344,352),Course(413,620,344,352),
                Course(12,607,352,384)]
        };
        var seats=DecorWallLayout.StackedStrips(wall,333,50);
        Assert.Equal(2,seats.Count);
        Assert.Equal((new Vector3(12,0,333),new Vector3(224,0,333)),seats[0]);
        Assert.Equal((new Vector3(281,0,333),new Vector3(607,0,333)),seats[1]);
        Assert.Empty(DecorWallLayout.StackedStrips(wall,344,44));
    }

    [Fact]
    public void FinalRageSeatsThePierAndJoinsTheEavesOutsideTheDoorway()
    {
        var file=Path.Combine(TestPaths.Data,"maps","finalrage.pk3");
        if (!File.Exists(file)) return;
        using var archive=System.IO.Compression.ZipFile.OpenRead(file);
        using var stream=archive.GetEntry("maps/finalrage.bsp")!.Open();
        using var buffer=new MemoryStream();
        stream.CopyTo(buffer);
        var doc=BspToVmap.Import(BspReader.Read(buffer.ToArray()),"finalrage");
        var map=MapInterpreter.Interpret(doc);
        var themes=DecorThemeCatalog.LoadFromDirectories([Path.Combine(TestPaths.Data,"decor","themes")]);
        var theme=themes.Packs.Single(p=>p.Id=="dojo");
        DecorReviewSettings.Configure(doc,theme);
        var result=DecorSolver.Solve(doc,map,theme);
        Assert.True(result.Fairness.Passed);
        DecorSolvedPiece Piece(int id,string slot) => Assert.Single(result.Pieces,
            p=>p.AnchorKey.Contains($":wallrun:{id}:{slot}",StringComparison.Ordinal));
        var crane=Assert.Single(result.Pieces,HasCrane);
        var beam=Piece(444,"lintel");
        var arch=Piece(444,"portal");
        var jamb=Piece(444,"jamb");
        Assert.InRange(crane.BoundsMin.Y-beam.BoundsMax.Y,0,.25f);
        Assert.Equal(crane.BoundsMax.Z,beam.BoundsMax.Z,2);
        Assert.True(beam.BoundsMin.Z>arch.BoundsMax.Z);
        Assert.Equal(beam.BoundsMin.Z,jamb.BoundsMax.Z,2);
        Assert.True(jamb.BoundsMax.Y<arch.BoundsMin.Y);
        Assert.Equal(arch.BoundsMin.Z,jamb.BoundsMin.Z,2);
        var pier=Piece(274,"pier");
        Assert.Equal(Piece(274,"foot").BoundsMax.Z,pier.BoundsMin.Z,2);
        Assert.Equal(Piece(274,"head").BoundsMin.Z,pier.BoundsMax.Z,2);
        Assert.InRange(pier.BoundsMax.X-pier.BoundsMin.X,5,8);
        // Two adjacent returns sit in different rooms. They have the
        // same local rise, regardless of the room's nominal floor.
        foreach (var (id, z) in new[] { (273, 224), (277, 224), (340, 256), (342, 256) })
        {
            var rim=Piece(id,"head");
            Assert.Equal(z-5f,rim.BoundsMin.Z,2);
            Assert.Equal(z,rim.BoundsMax.Z,2);
            var inlay=Piece(id,"inlay_head");
            Assert.Equal(z+.02f,inlay.BoundsMin.Z,2);
            Assert.Equal(z+.88f,inlay.BoundsMax.Z,2);
        }
        var cornice=Piece(274,"head");
        Assert.Equal(18f,cornice.BoundsMax.Z-cornice.BoundsMin.Z,2);
        var left=Piece(443,"eave");
        var right=Piece(444,"eave");
        Assert.InRange(right.BoundsMax.X-right.BoundsMin.X,16,24);
        Assert.Equal(beam.BoundsMax.Z,right.BoundsMin.Z,2);
        Assert.InRange(right.BoundsMax.Z-right.BoundsMin.Z,47,50);
        Assert.InRange(right.Mesh.TriangleCount,1,4200);
        // Each glazed profile must slope back to the ridge and have a
        // sculpted soffit. A flat fascia with end studs cannot pass this.
        var tiles=right.Mesh.Vertices.Where(v=>v.X<right.BoundsMin.X+.01f).ToArray();
        Assert.True(tiles.Length>90);
        Assert.True(tiles.Max(v=>v.Z)-tiles.Min(v=>v.Z)>7);
        Assert.True(right.BoundsMax.Z-tiles.Max(v=>v.Z)>3);
        Assert.True(left.Mesh.Vertices.Count(a=>right.Mesh.Vertices.Any(b=>Vector3.DistanceSquared(a,b)<.001f))>=10);
        var shoji=Assert.Single(result.Pieces,p=>p.AnchorKey.Contains(":panel:516:arcade:"));
        var glazing=shoji.Mesh.Uvs.Where((_,i)=>shoji.Mesh.Colors[i].W==.625f).ToArray();
        Assert.NotEmpty(glazing);
        Assert.Equal(Vector2.Zero,glazing.Aggregate(Vector2.Min));
        Assert.Equal(Vector2.One,glazing.Aggregate(Vector2.Max));
        // No half-arch at either of the small marked walls. The cloth
        // clears the staircase. Only the true outer jamb descends to
        // the bottom of the lintel. Its other end sits on the crane post.
        var hanging=Assert.Single(result.Pieces,p=>p.AnchorKey.Contains(":panel:272:"));
        Assert.InRange(hanging.BoundsMin.X,-48,0);
        Assert.InRange(hanging.BoundsMax.X,90,135);
        Assert.True(hanging.BoundsMin.Z>245);
        Assert.DoesNotContain(result.Pieces,p=>p.AnchorKey.Contains(":panel:2096:"));
        var lower=beam.Mesh.Vertices.Where(v=>v.Z<beam.BoundsMin.Z+2);
        Assert.All(lower,v=>Assert.InRange(v.Y,jamb.BoundsMin.Y-1,jamb.BoundsMax.Y+1));
        var carrier=Piece(129,"carrier");
        var lateral=Vector3.Cross(carrier.AnchorNormal,Vector3.UnitZ);
        var extent=Vector3.Dot(Vector3.Abs(lateral),carrier.BoundsMax-carrier.BoundsMin);
        Assert.True(carrier.Mesh.ValidateGeometry(out var reason),reason);
        var baseVertices = carrier.Mesh.Vertices.Where(v=>v.Z<carrier.BoundsMin.Z+1).ToList();
        Assert.NotEmpty(baseVertices);
        Assert.All(baseVertices,v=>Assert.True(Math.Abs(Vector3.Dot(v-carrier.AnchorPos,lateral))<extent*.33f));

        // A different kit on the same opening should centre the quatrefoil
        // on the door, even when its neighbouring window is much wider.
        var chapel=themes.Packs.Single(p=>p.Id=="cathedral");
        DecorReviewSettings.Configure(doc,chapel);
        result=DecorSolver.Solve(doc,map,chapel);
        var lintel=Piece(444,"lintel");
        var passage=Piece(444,"portal");
        Assert.True(lintel.Mesh.ValidateGeometry(out reason),reason);
        // The red stone alone uses lacquer here. Match its pigment
        // independently of the baked contact shadow on each vertex.
        var stone=lintel.Mesh.Vertices.Where((_,i)=>
        {
            var c=lintel.Mesh.Colors[i];
            return c.W==.25f && c.X>0 && Math.Abs(c.Y/c.X-.042f/.68f)<.0001f;
        }).ToList();
        Assert.NotEmpty(stone);
        float middle=(stone.Min(v=>v.Y)+stone.Max(v=>v.Y))*.5f;
        Assert.Equal(passage.AnchorPos.Y,middle,2);
        Assert.InRange(stone.Min(v=>v.Z),passage.BoundsMax.Z+24,lintel.BoundsMax.Z);
    }

    [Theory]
    [InlineData("dojo","lattice")]
    [InlineData("cathedral","lancet")]
    [InlineData("brassworks","conduit")]
    [InlineData("canopy_lab","carapace")]
    public void BlindBayNeverInventsAnUnpairedDoorJamb(string theme,string profile)
    {
        var (doc,source) = Gallery(true,GameplayEntityKind.Spawn);
        var map = new InterpretedMap
        {
            Voxels = source.Voxels, Rooms = source.Rooms, Entities = source.Entities,
            Surfaces = [source.Surfaces[1],new()
            {
                Id = 3, RoomId = 1, Class = SurfaceClass.Wall, Normal = Vector3.UnitY,
                BoundsMin = new(513,0,0), BoundsMax = new(638,0,159),
                SpanLength = 125, Height = 159, Area = 125*159,
                Polygons = [[new(513,0,0),new(638,0,0),new(638,0,159),new(513,0,159)]],
            }]
        };
        var pieces=DecorSolver.Solve(doc,map,Pack(profile,theme)).Pieces;
        Assert.Contains(pieces,p=>p.AnchorKey.Contains(":panel:2:"));
        Assert.DoesNotContain(pieces,p=>p.AnchorKey.Contains(":panel:3:"));
    }

    [Fact]
    public void ExteriorAirVolumesDoNotClaimTheOnlyCrane()
    {
        var (doc,map) = Gallery(false,GameplayEntityKind.Spawn,split:true);
        var result = DecorSolver.Solve(doc,map,Pack("lattice","dojo"));
        var crane = Assert.Single(result.Pieces,HasCrane);
        Assert.Equal(2,crane.RoomId);
    }

    [Fact]
    public void NarrowHiveTendonsStayAboveTheSill()
    {
        var (doc,source) = Gallery(true,GameplayEntityKind.Spawn);
        var map = new InterpretedMap
        {
            Voxels = source.Voxels, Rooms = source.Rooms, Entities = source.Entities,
            Surfaces = [new()
            {
                Id = 1, RoomId = 1, Class = SurfaceClass.Wall, Normal = -Vector3.UnitY,
                BoundsMin = new(513,768,0), BoundsMax = new(638,768,135),
                SpanLength = 125, Height = 135, Area = 125*135,
                Polygons = [[new(513,768,0),new(638,768,0),new(638,768,135),new(513,768,135)]],
            }]
        };
        var field = Assert.Single(DecorSolver.Solve(doc,map,Pack("carapace","hive")).Pieces);
        Assert.All(field.Mesh.Vertices,v => Assert.InRange(v.Z,15.999f,116.001f));
    }

    [Theory]
    [InlineData("dojo","lattice")]
    [InlineData("cathedral","lancet")]
    [InlineData("infernal","lancet")]
    [InlineData("canopy_lab","carapace")]
    [InlineData("hive","carapace")]
    [InlineData("installation","conduit")]
    [InlineData("tideglass","conduit")]
    [InlineData("deco_tower","sunburst")]
    public void NamedArchitectureStaysInsideTheWholeElevation(string theme, string profile)
    {
        var (doc,map) = Gallery(true,GameplayEntityKind.Spawn);
        var result = DecorSolver.Solve(doc,map,Pack(profile,theme));
        var landmark = Assert.Single(result.Pieces,p => p.AnchorPos.Y == 768);
        Assert.True(landmark.Mesh.ValidateGeometry(out var error),error);
        Assert.Contains(landmark.Mesh.Colors,c => c.W == .25f);
        Assert.All(landmark.Mesh.Vertices,v =>
        {
            Assert.InRange(v.Y,760.99f,768.01f);
            Assert.InRange(v.X,7.49f,1144.51f);
            Assert.InRange(v.Z,15.99f,365.01f);
        });
        if (theme == "dojo") Assert.Same(landmark,Assert.Single(result.Pieces,HasCrane));
        else if (theme == "canopy_lab") AssertAperture(landmark.Mesh,.4375f);
        else if (theme == "cathedral")
        {
            foreach (float finish in new[] { .53125f, .5625f, .59375f })
                AssertAperture(landmark.Mesh,finish);
        }
        else Assert.Contains(landmark.Mesh.Colors,c => c.W == .50f);
    }

    private static void AssertAperture(DecorMeshData mesh,float finish)
    {
        var uv = mesh.Uvs.Where((_,i) => mesh.Colors[i].W == finish).ToArray();
        Assert.NotEmpty(uv);
        Assert.Equal(Vector2.Zero,uv.Aggregate(Vector2.Min));
        Assert.Equal(Vector2.One,uv.Aggregate(Vector2.Max));
        Assert.All(uv,p => Assert.True(float.IsFinite(p.X+p.Y)));
        var depths = mesh.Vertices.Where((_,i) => mesh.Colors[i].W == finish).Select(p => p.Y);
        Assert.True(depths.Min()-mesh.BoundsMin.Y>5);
    }

    [Theory]
    [InlineData(GameplayEntityKind.Spawn)]
    [InlineData(GameplayEntityKind.Weapon)]
    [InlineData(GameplayEntityKind.Item)]
    [InlineData(null)]
    public void CrossRoomSightlinesChooseTheUnobscuredElevation(GameplayEntityKind? eye)
    {
        foreach (bool blockSouth in new[] { true, false })
        {
            var (doc,map) = Gallery(blockSouth,eye);
            var result = DecorSolver.Solve(doc,map,Pack("conduit"));
            Assert.Equal(2,result.Pieces.Count);
            var landmark = Assert.Single(result.Pieces,p => p.Mesh.Colors.Any(c => c.W == 0));
            Assert.Equal(blockSouth ? 768 : 0,landmark.AnchorPos.Y);
            Assert.All(result.Pieces, p =>
            {
                Assert.True(p.BoundsMax.X-p.BoundsMin.X > 1130);
                Assert.True(p.BoundsMax.Z-p.BoundsMin.Z > 345);
            });
        }
    }

    [Theory]
    [InlineData("lattice")]
    [InlineData("carapace")]
    [InlineData("lancet")]
    [InlineData("sunburst")]
    [InlineData("conduit")]
    [InlineData("heat_sink")]
    public void AdjacentHallsChangeTheSilhouetteWithoutSplittingTheWall(string profile)
    {
        var pack = Pack(profile);
        string Shape(bool adjacent)
        {
            var (doc,map) = Gallery(true,GameplayEntityKind.Spawn,adjacent);
            var result = DecorSolver.Solve(doc,map,pack);
            var landmark = Assert.Single(result.Pieces,p => p.AnchorPos.Y == 768);
            Assert.True(landmark.Mesh.ValidateGeometry(out var error),error);
            Assert.All(landmark.Mesh.Vertices,v =>
            {
                Assert.InRange(v.Y,760.99f,768.01f);
                Assert.InRange(v.X,7.49f,1144.51f);
                Assert.InRange(v.Z,15.99f,365.01f);
            });
            var partial = DecorSolver.SolveRoom(doc,map,1,pack,existing:result);
            Assert.Equal(result.SolutionFingerprint,partial.SolutionFingerprint);
            return landmark.Mesh.ComputeGeometryHash();
        }
        Assert.NotEqual(Shape(true), Shape(false));
    }
}
