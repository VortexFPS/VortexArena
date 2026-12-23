using System.Numerics;
using VortexArena.Decor;
using VortexArena.Formats.Vmap;
using Xunit;
using Xunit.Abstractions;

namespace VortexArena.Tests.Decor;

/// <summary>Which rooms of a map share a district, and what a team's side looks like.</summary>
public sealed class DecorDistrictTests(ITestOutputHelper log)
{
    private const float Side = 640, Wall = 32;

    private static VmapBrush Box(VmapDocument doc, Vector3 min, Vector3 max)
    {
        var b = new VmapBrush { Id = doc.NextBrushId(), ContentFlags = 1 };
        foreach (var (n, d) in new[] { (Vector3.UnitX, max.X), (-Vector3.UnitX, -min.X), (Vector3.UnitY, max.Y), (-Vector3.UnitY, -min.Y), (Vector3.UnitZ, max.Z), (-Vector3.UnitZ, -min.Z) })
            b.Faces.Add(new VmapFace { Plane = new VmapPlane(n, d), Material = "textures/exx/base_wall01", Projection = VmapTexProjection.AxialFor(n), ContentFlags = 1 });
        doc.Brushes.Add(b);
        return b;
    }

    private static void Point(VmapDocument doc, string name, Vector3 at)
    {
        var e = new VmapEntity { Id = doc.Entities.Count + 1, ClassName = name };
        e.Fields["classname"] = name;
        e.SetOrigin(at);
        doc.Entities.Add(e);
    }

    /// <summary>Square rooms in rows and columns, a doorway in the middle of every wall between two of them.</summary>
    private static VmapDocument Rooms(int columns, int rows, Func<int, float>? floor = null, Func<int, float>? height = null)
    {
        var doc = new VmapDocument();
        const float step = Side + Wall;
        float Floor(int i) => floor?.Invoke(i) ?? 0;
        float Height(int i) => height?.Invoke(i) ?? 256;
        var all = Enumerable.Range(0, columns * rows).ToArray();
        float low = all.Min(Floor) - 32, high = all.Max(i => Floor(i) + Height(i)) + 32;
        for (int row = 0; row < rows; row++)
        for (int column = 0; column < columns; column++)
        {
            int i = row * columns + column;
            var at = new Vector2(column * step, row * step);
            Box(doc, new(at.X - Wall, at.Y - Wall, low), new(at.X + Side + Wall, at.Y + Side + Wall, Floor(i)));
            Box(doc, new(at.X - Wall, at.Y - Wall, Floor(i) + Height(i)), new(at.X + Side + Wall, at.Y + Side + Wall, high));
            Point(doc, "info_player_deathmatch", new(at.X + 120, at.Y + 120, Floor(i) + 32));
        }
        void Between(bool alongX, float across, float from, float? sill)
        {
            void Part(float a, float b, float lo, float hi) => Box(doc,
                alongX ? new(across - Wall, from + a, lo) : new(from + a, across - Wall, lo), alongX ? new(across, from + b, hi) : new(from + b, across, hi));
            if (sill is not { } s) { Part(-Wall, Side + Wall, low, high); return; }
            Part(-Wall, Side / 2 - 56, low, high);
            Part(Side / 2 + 56, Side + Wall, low, high);
            Part(Side / 2 - 56, Side / 2 + 56, low, s);
            Part(Side / 2 - 56, Side / 2 + 56, s + 128, high);
        }
        for (int row = 0; row < rows; row++)
        for (int column = 0; column <= columns; column++)
            Between(true, column * step, row * step, column == 0 || column == columns ? null : MathF.Max(Floor(row * columns + column - 1), Floor(row * columns + column)));
        for (int column = 0; column < columns; column++)
        for (int row = 0; row <= rows; row++)
            Between(false, row * step, column * step, row == 0 || row == rows ? null : MathF.Max(Floor((row - 1) * columns + column), Floor(row * columns + column)));
        return doc;
    }

    private static readonly DecorDistrict[] Three = [.. DecorThemeCatalog.LoadFromDirectories([Path.Combine(TestPaths.RepoRoot, "data", "decor", "themes")])
        .Packs.Single(p => p.Id == "foundry").Districts];

    /// <summary>The district of every room, after checking that all faces of a room agree.</summary>
    private int[] Plan(VmapDocument doc, int columns, int rows, DecorDistrictMode mode, float tint = 0)
    {
        var map = MapInterpreter.Interpret(doc);
        var fields = new DecorFieldSampler(doc, map);
        var plan = new DecorSolver.DistrictPlan(fields, map.Rooms.Where(r => !r.Ignored).Select(r => r.Id).ToHashSet(), Three, mode, tint);
        var rooms = new int[columns * rows];
        for (int i = 0; i < rooms.Length; i++)
        {
            var lo = new Vector2(i % columns, i / columns) * (Side + Wall);
            // A face belongs to the room it looks into.
            var faces = map.Surfaces.Where(r => !r.Ignored && r.Area > 4096 && (r.Center + r.Normal * 24) is var p && p.X > lo.X && p.Y > lo.Y && p.X < lo.X + Side && p.Y < lo.Y + Side).Select(plan.Of).ToArray();
            Assert.True(faces.Length >= 6, $"room {i} has {faces.Length} faces");
            rooms[i] = Assert.Single(faces.Distinct());
        }
        log.WriteLine($"{mode}: {string.Join(" ", rooms)}");
        return rooms;
    }

    [Fact]
    public void EveryFaceOfARoomWearsOneDistrictHoweverTheMapIsDivided()
    {
        var doc = Rooms(3, 2);
        foreach (var mode in Enum.GetValues<DecorDistrictMode>()) Plan(doc, 3, 2, mode);
    }

    [Fact]
    public void OneStyleLeavesTheMapWhole() => Assert.All(Plan(Rooms(3, 1), 3, 1, DecorDistrictMode.Single), d => Assert.Equal(0, d));

    [Fact]
    public void NoRoomLooksLikeTheOneNextDoorWhenEachHasItsOwn()
    {
        var d = Plan(Rooms(3, 2), 3, 2, DecorDistrictMode.Room);
        for (int i = 0; i < d.Length; i++)
        {
            if (i % 3 < 2) Assert.NotEqual(d[i], d[i + 1]);
            if (i < 3) Assert.NotEqual(d[i], d[i + 3]);
        }
    }

    [Fact]
    public void RoomsOnOneLevelShareADistrict()
    {
        var d = Plan(Rooms(4, 1, floor: i => i % 2 == 0 ? 0 : 192, height: _ => 384), 4, 1, DecorDistrictMode.Floor);
        Assert.Equal((d[0], d[1]), (d[2], d[3]));
        Assert.NotEqual(d[0], d[1]);
    }

    [Fact]
    public void RoomsOfOneHeightShareADistrict()
    {
        var d = Plan(Rooms(4, 1, height: i => i % 2 == 0 ? 160 : 640), 4, 1, DecorDistrictMode.Ceiling);
        Assert.Equal((d[0], d[1]), (d[2], d[3]));
        Assert.NotEqual(d[0], d[1]);
    }

    [Fact]
    public void QuartersOfAMapDifferFromTheirNeighbours()
    {
        var d = Plan(Rooms(4, 4), 4, 4, DecorDistrictMode.Quadrant);
        foreach (int corner in new[] { 0, 2, 8, 10 })
            Assert.Single(new[] { d[corner], d[corner + 1], d[corner + 4], d[corner + 5] }.Distinct());
        Assert.NotEqual(d[0], d[3]);
        Assert.NotEqual(d[0], d[12]);
        Assert.NotEqual(d[15], d[3]);
        Assert.NotEqual(d[15], d[12]);
    }

    // Six rooms in a row, cut in two by a filled doorway, and a warpzone from the first room to the last.
    private static VmapDocument Joined(bool warpzone)
    {
        var doc = Rooms(6, 1);
        const float step = Side + Wall, last = 6 * step - Wall;
        Box(doc, new(3 * step - Wall, Side / 2 - 56, 0), new(3 * step, Side / 2 + 56, 128));
        if (!warpzone) return doc;
        void Window(string name, string target, float x, Vector3 ahead)
        {
            var brush = Box(doc, new(Math.Min(x, x + 8 * ahead.X), Side / 2 - 96, 0), new(Math.Max(x, x + 8 * ahead.X), Side / 2 + 96, 160));
            foreach (var f in brush.Faces) f.Material = Vector3.Dot(f.Plane.Normal, ahead) > .9f ? "textures/common/warpzone" : "textures/common/trigger";
            var e = new VmapEntity { Id = doc.Entities.Count + 1, ClassName = "trigger_warpzone" };
            foreach (var (k, v) in new[] { ("classname", "trigger_warpzone"), ("targetname", name), ("target", target) }) e.Fields[k] = v;
            e.BrushIds.Add(brush.Id);
            doc.Entities.Add(e);
        }
        Window("a", "b", 0, Vector3.UnitX);
        Window("b", "a", last, -Vector3.UnitX);
        return doc;
    }

    [Fact]
    public void AWarpzoneLeadsFromTheFirstRoomToTheLast()
    {
        var found = DecorPassage.Find(Joined(true));
        Assert.Equal(2, found.Count);
        const float last = 6 * (Side + Wall) - Wall;
        // A step into the opening is a step out of the other one, and left stays left.
        var there = found[0].Through.TransformOrigin(new(8, Side / 2 + 40, 60));
        Assert.True(Vector3.Distance(there, new(last - 8, Side / 2 + 40, 60)) < .1f, $"{there}");
        Assert.True(Vector3.Distance(found[0].Through.Rotate(-Vector3.UnitX), -Vector3.UnitX) < .001f);

        Vector3 first = new(Side / 2, Side / 2, 40), end = new(last - Side / 2, Side / 2, 40);
        float Way(bool warpzone) => new DecorPlaces(MapInterpreter.Interpret(Joined(warpzone))).Ways([first])!(end);
        float around = Way(false);
        Assert.True(float.IsNaN(around), $"{around}");
        Assert.InRange(Way(true), Side - 64, Side + 96);
    }

    [Fact]
    public void BothEndsOfAWarpzoneShareADistrict()
    {
        var plan = Plan(Joined(true), 6, 1, DecorDistrictMode.Auto);
        log.WriteLine($"{string.Join(" ", plan)}, without {string.Join(" ", Plan(Joined(false), 6, 1, DecorDistrictMode.Auto))}");
        Assert.Equal(plan[0], plan[5]);
        Assert.True(plan.Distinct().Count() > 1);
    }

    [Theory]
    [InlineData("item_flag_team1", "item_flag_team2", true)]
    [InlineData("team_CTF_redflag", "team_CTF_blueflag", true)]
    [InlineData("info_player_team1", "info_player_team2", true)]
    [InlineData("item_flag_team1", "item_health_mega", false)]
    [InlineData("dom_controlpoint", "dom_team", false)]
    public void ATeamMapIsKnownByItsBases(string here, string there, bool teams)
    {
        var doc = Rooms(3, 1);
        Point(doc, here, new(320, 320, 24));
        Point(doc, there, new(320 + 2 * (Side + Wall), 320, 24));
        Assert.Equal(teams ? [1, 2] : [], DecorTeams.Find(doc).Select(b => b.Team).ToArray());
    }

    [Fact]
    public void BothBasesMatchAndWearTheirOwnColours()
    {
        var doc = Rooms(5, 1);
        Point(doc, "item_flag_team1", new(320, 320, 24));
        Point(doc, "item_flag_team2", new(320 + 4 * (Side + Wall), 320, 24));
        var d = Plan(doc, 5, 1, DecorDistrictMode.Auto, .6f);
        int n = Three.Length;
        Assert.Equal(d[0] % n, d[4] % n);
        Assert.Equal(d[1] % n, d[3] % n);
        Assert.Equal([1, 2, 3], new[] { d[0] / n, d[4] / n, d[2] / n });
        // Without a tint the sides still match, and nobody is painted.
        Assert.All(Plan(doc, 5, 1, DecorDistrictMode.Auto), x => Assert.InRange(x, 0, n - 1));
    }

    /// <summary>No doors divide this map, so its style may change once, halfway, and nothing between the bases is common ground.</summary>
    [Fact]
    public void AnOpenTeamMapChangesStyleOnlyAtTheMiddleLine()
    {
        string pack = Path.Combine(TestPaths.Data, "maps", "implosion.pk3");
        if (!File.Exists(pack)) { log.WriteLine(TestPaths.NoMapsReason); return; }
        using var archive = System.IO.Compression.ZipFile.OpenRead(pack);
        using var file = archive.GetEntry("maps/implosion.bsp")!.Open();
        using var bytes = new MemoryStream();
        file.CopyTo(bytes);
        var doc = BspToVmap.Import(VortexArena.Formats.Bsp.BspReader.Read(bytes.ToArray()), "implosion");
        var map = MapInterpreter.Interpret(doc);
        var fields = new DecorFieldSampler(doc, map);
        var plan = new DecorSolver.DistrictPlan(fields, map.Rooms.Where(r => !r.Ignored).Select(r => r.Id).ToHashSet(), Three, DecorDistrictMode.Auto, .6f);
        Assert.True(plan.Halves, $"mixed {plan.Mixed}");
        int right = 0, all = 0;
        foreach (var run in map.Surfaces.Where(r => !r.Ignored && r.Area > 4096))
        {
            int district = plan.Of(run), side = district / Three.Length;
            Assert.InRange(side, 1, 2);
            Assert.Equal(side - 1, district % Three.Length);
            all++;
            if (side == fields.Teams!.HalfAt(run.Center + run.Normal * 24)) right++;
        }
        // A face across the line and its neighbours may go either way.
        Assert.True(right > all * .9f, $"{right} of {all}");
    }

    /// <summary>With four bases and two styles, a style says nothing about the side: a wall that changes style keeps its team's colour.</summary>
    [Fact]
    public void MoreTeamsThanStylesKeepEveryWallInItsOwnColour()
    {
        string pack = Path.Combine(TestPaths.Data, "maps", "runningmanctf.pk3");
        if (!File.Exists(pack)) { log.WriteLine(TestPaths.NoMapsReason); return; }
        using var archive = System.IO.Compression.ZipFile.OpenRead(pack);
        using var file = archive.GetEntry("maps/runningmanctf.bsp")!.Open();
        using var bytes = new MemoryStream();
        file.CopyTo(bytes);
        var doc = BspToVmap.Import(VortexArena.Formats.Bsp.BspReader.Read(bytes.ToArray()), "runningmanctf");
        // Two more bases, each at the start point farthest from the ones there are.
        var bases = DecorTeams.Find(doc).Select(b => b.Origin).ToList();
        var starts = doc.Entities.Where(e => e.ClassName.StartsWith("info_player", StringComparison.Ordinal)).Select(e => e.Origin()).ToArray();
        foreach (int team in new[] { 3, 4 })
        {
            var spot = starts.MaxBy(s => bases.Min(b => Vector3.Distance(b, s)));
            bases.Add(spot);
            Point(doc, $"item_flag_team{team}", spot);
        }
        var map = MapInterpreter.Interpret(doc);
        var fields = new DecorFieldSampler(doc, map);
        var plan = new DecorSolver.DistrictPlan(fields, map.Rooms.Where(r => !r.Ignored).Select(r => r.Id).ToHashSet(), Three[..2], DecorDistrictMode.Side, .6f);
        Assert.Equal(4, fields.Teams!.Teams.Count);
        Assert.True(plan.Halves, $"mixed {plan.Mixed}");
        int right = 0, all = 0;
        foreach (var run in map.Surfaces.Where(r => !r.Ignored && r.Area > 4096))
        {
            all++;
            if (plan.Of(run) / 2 == fields.Teams.HalfAt(run.Center + run.Normal * 24)) right++;
        }
        log.WriteLine($"{right} of {all}");
        Assert.True(right > all * .98f, $"{right} of {all}");
    }

    /// <summary>Players know such a map by heart from one side, and expect to find the same rooms on the other.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheSecondSideOfATurnedMapRepeatsTheFirst(bool turned)
    {
        // Levels that make the rooms of one side differ from each other.
        float[] floor = [0, 96, 0, 160, 0, 0, 32, 64];
        var doc = Rooms(4, 4, floor: i => floor[i < 8 ? i : turned ? 15 - i : 12 - i / 4 * 4 + i % 4], height: _ => 320);
        Point(doc, "item_flag_team1", new(320, 320, 24));
        Point(doc, "item_flag_team2", new(turned ? 320 + 3 * (Side + Wall) : 320, 320 + 3 * (Side + Wall), 24));
        var d = Plan(doc, 4, 4, DecorDistrictMode.Auto, .6f);
        int n = Three.Length;
        for (int i = 0; i < 8; i++)
        {
            int o = turned ? 15 - i : 12 - i / 4 * 4 + i % 4;
            Assert.Equal((d[i] % n, (d[i] / n) switch { 1 => 2, 2 => 1, var side => side }), (d[o] % n, d[o] / n));
        }
    }

    [Fact]
    public void PipesTakeTheColourOfTheSideTheyRunThrough()
    {
        var sides = DecorTeams.Paint(Three, [1, 2], .6f);
        var orange = new Vector4(.92f, .418f, .015f, .25f);
        Assert.Equal(orange, DecorTeams.Enamel(orange, sides[0]));
        var blue = DecorTeams.Enamel(orange, sides[2 * Three.Length]);
        Assert.True(blue.Z > blue.X * 1.5f, $"{blue}");
        Assert.Equal(orange.W, blue.W);
        // Bare steel and glowing parts keep their own colour.
        foreach (var other in new Vector4[] { new(.51f, .53f, .51f, .25f), new(1, .114f, .003f, .5f) })
            Assert.Equal(other, DecorTeams.Enamel(other, sides[2 * Three.Length]));
    }

    [Fact]
    public void BannersNeverNameTheOtherSide()
    {
        var sides = DecorTeams.Paint(Three, [1, 2], .6f);
        var red = new Vector4(.76f, .20f, .22f, 1);
        Assert.Equal(red, DecorTeams.Cloth(red, sides[0]));
        for (int i = 0; i < Three.Length; i++)
        {
            Vector3 On(int side) { var c = DecorTeams.Cloth(red, sides[side * Three.Length + i]); return new(c.X, c.Y, c.Z); }
            Assert.True(On(1).X > On(1).Z * 1.5f, $"red base {On(1)}");
            Assert.True(On(2).Z > On(2).X * 1.5f, $"blue base {On(2)}");
            Assert.True(MathF.Max(DecorTeams.Claims(On(3), 1), DecorTeams.Claims(On(3), 2)) < .5f, $"between {On(3)}");
        }
        var rod = new Vector4(.44f, .36f, .26f, 1);
        Assert.Equal(rod, DecorTeams.Cloth(rod, sides[2 * Three.Length]));
    }

    public static IEnumerable<object[]> Themes => DecorThemeCatalog.LoadFromDirectories([Path.Combine(TestPaths.RepoRoot, "data", "decor", "themes")])
        .Packs.Where(p => p.Districts.Count > 0).Select(p => new object[] { p.Id });

    [Theory]
    [MemberData(nameof(Themes))]
    public void NoBaseWearsTheColourOfTheOtherTeam(string id)
    {
        var districts = DecorThemeCatalog.LoadFromDirectories([Path.Combine(TestPaths.RepoRoot, "data", "decor", "themes")]).Packs.Single(p => p.Id == id).Districts;
        var all = DecorTeams.Paint([.. districts], [1, 2], .6f);
        int n = districts.Count;
        Assert.Equal(4 * n, all.Length);
        for (int i = 0; i < n; i++)
        {
            var (red, blue, common) = (all[n + i], all[2 * n + i], all[3 * n + i]);
            foreach (var (side, own, other) in new[] { (red, 1, 2), (blue, 2, 1) })
            {
                var paint = new[] { side.Wall, side.Dado, side.Frame, side.Accent, side.Floor, side.Tile };
                Assert.All(paint, c => Assert.True(DecorTeams.Claims(c, other) < .2f, $"{id} {i}: {c} on the side of team {own}"));
                Assert.True(DecorTeams.Claims(side.Accent, own) > .5f, $"{id} {i}: the accent {side.Accent} does not name team {own}");
            }
            Assert.All(new[] { common.Wall, common.Dado, common.Tile }, c => Assert.True(MathF.Max(DecorTeams.Claims(c, 1), DecorTeams.Claims(c, 2)) < .6f, $"{id} {i}: {c} on common ground"));
        }
    }

    [Fact]
    public void AMapRemembersHowItIsDivided()
    {
        var doc = Rooms(1, 1);
        var op = DecorWorkspaceModel.BuildSetDistrictsOp(doc, DecorDistrictMode.Ceiling, .25f);
        Assert.True(VmapOpWire.Deserialize(VmapOpWire.Serialize(op)!, doc)!.Apply(doc));
        Assert.Equal((DecorDistrictMode.Ceiling, .25f), (doc.Decor.Recipe.Districts, doc.Decor.Recipe.TeamColours));
        doc.Decor.Recipe.ThemeId = "foundry";
        var read = VmapText.Read(VmapText.Write(doc)).Decor.Recipe;
        Assert.Equal((DecorDistrictMode.Ceiling, .25f), (read.Districts, read.TeamColours));
        // A map that never chose keeps the defaults and says nothing about them.
        var plain = new VmapDocument();
        plain.Decor.Recipe.ThemeId = "foundry";
        string text = VmapText.Write(plain);
        Assert.DoesNotContain("districts", text);
        Assert.DoesNotContain("teamtint", text);
        Assert.Equal(DecorRecipeState.DefaultTeamColours, VmapText.Read(text).Decor.Recipe.TeamColours);
    }

    /// <summary>Hand placement and the way a map is divided are both optional parts of one line.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void TheRecipeCrossesTheWireWithAnyOfItsOptionalParts(bool placed, bool divided)
    {
        var state = new VmapDecorState();
        state.Recipe.ThemeId = "foundry";
        if (placed)
            state.Recipe.PlacedPieces.Add(DecorHandEdits.NewPlaced("crate_box", new(80, 100, 0), Vector3.UnitZ));
        if (divided)
            (state.Recipe.Districts, state.Recipe.TeamColours) = (DecorDistrictMode.Ceiling, .25f);
        string line = Assert.IsType<string>(VmapOpWire.Serialize(new SetDecorStateOp(state)));
        Assert.Equal(divided, line.Contains(" districts ", StringComparison.Ordinal));
        var other = Rooms(1, 1);
        Assert.True(Assert.IsAssignableFrom<IVmapOp>(VmapOpWire.Deserialize(line)).Apply(other));
        Assert.True(other.Decor.ContentEquals(state));
        Assert.Equal(state.Recipe.Districts, other.Decor.Recipe.Districts);
        Assert.Equal(state.Recipe.PlacedPieces.Count, other.Decor.Recipe.PlacedPieces.Count);
    }
}
