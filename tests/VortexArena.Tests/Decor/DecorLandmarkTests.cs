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

    [Theory]
    [InlineData("dojo")]
    [InlineData("cathedral")]
    [InlineData("installation")]
    public void FinalRageWallsAreSetOutInWholeBaysBetweenPiers(string id)
    {
        var file=Path.Combine(TestPaths.Data,"maps","finalrage.pk3");
        if (!File.Exists(file)) return;
        using var archive=System.IO.Compression.ZipFile.OpenRead(file);
        using var stream=archive.GetEntry("maps/finalrage.bsp")!.Open();
        using var buffer=new MemoryStream();
        stream.CopyTo(buffer);
        var doc=BspToVmap.Import(BspReader.Read(buffer.ToArray()),"finalrage");
        var map=MapInterpreter.Interpret(doc);
        var theme=DecorThemeCatalog.LoadFromDirectories([Path.Combine(TestPaths.Data,"decor","themes")]).Packs.Single(p=>p.Id==id);
        DecorReviewSettings.Configure(doc,theme);
        var result=DecorSolver.Solve(doc,map,theme);
        Assert.True(result.Fairness.Passed);
        static bool Slot(DecorSolvedPiece p,string name) => p.PieceId.Split(':') is { Length: >= 5 } k && k[2]=="wallrun" && k[4]==name;
        var piers=result.Pieces.Where(p=>Slot(p,"pier")).ToArray();
        var bays=result.Pieces.Where(p=>Slot(p,"bay")).ToArray();
        Assert.True(piers.Length>80 && bays.Length>200,$"{piers.Length} piers, {bays.Length} bays");
        int walls=0;
        foreach (var wall in piers.Concat(bays).GroupBy(p=>p.PieceId.Split(':')[3]))
        {
            var pieces=wall.ToArray();
            var along=Vector3.Cross(pieces[0].AnchorNormal,Vector3.UnitZ);
            (float From,float To,DecorSolvedPiece Piece)[] spans=pieces.Select(p=>
            {
                var t=p.Mesh.Vertices.Select(v=>Vector3.Dot(v,along)).ToArray();
                return (t.Min(),t.Max(),p);
            }).OrderBy(s=>s.Item1).ToArray();
            // Neighbours meet and never lie over each other. A pier may cover the edge of the field beside it.
            for (int i=0; i<spans.Length; i++)
            for (int j=i+1; j<spans.Length && spans[j].From<spans[i].To-6; j++)
            {
                var (a,b)=(spans[i].Piece,spans[j].Piece);
                float overlap=Math.Min(a.BoundsMax.Z,b.BoundsMax.Z)-Math.Max(a.BoundsMin.Z,b.BoundsMin.Z);
                Assert.False(overlap>8,$"{a.PieceId} lies over {b.PieceId}");
            }
            if (bays.Any(b=>b.PieceId.Split(':')[3]==wall.Key)) walls++;
        }
        Assert.True(walls>60,$"Only {walls} walls have fields");
        Assert.DoesNotContain(result.Pieces,p=>p.TargetClass==DecorTargetClass.CornerEdge);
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
            var result = DecorSolver.Solve(doc,map,pack,keepEditable: true);
            var landmark = Assert.Single(result.Pieces,p => p.AnchorPos.Y == 768);
            Assert.True(landmark.Mesh.ValidateGeometry(out var error),error);
            Assert.All(landmark.Mesh.Vertices,v =>
            {
                Assert.InRange(v.Y,760.99f,768.01f);
                Assert.InRange(v.X,7.49f,1144.51f);
                Assert.InRange(v.Z,15.99f,365.01f);
            });
            var partial = DecorSolver.SolveRoom(doc,map,1,pack,existing:result,keepEditable: true);
            Assert.Equal(result.SolutionFingerprint,partial.SolutionFingerprint);
            return landmark.Mesh.ComputeGeometryHash();
        }
        Assert.NotEqual(Shape(true), Shape(false));
    }
}
