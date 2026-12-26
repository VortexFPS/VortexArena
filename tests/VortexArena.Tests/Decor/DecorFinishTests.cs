using System.Numerics;
using VortexArena.Decor;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests.Decor;

/// <summary>Small things that made a decorated room look unfinished: scraps of wall colour in a ceiling, girders through walls, bare floors.</summary>
public sealed class DecorFinishTests
{
    private const int Solid = 1;

    private static VmapBrush Add(VmapDocument doc, params (Vector3 Normal, float Dist)[] sides)
    {
        var b = new VmapBrush { Id = doc.NextBrushId(), ContentFlags = Solid };
        foreach (var (n, d) in sides)
            b.Faces.Add(new VmapFace { Plane = new VmapPlane(n, d), Material = "textures/exx/base_wall01", Projection = VmapTexProjection.AxialFor(n), ContentFlags = Solid });
        doc.Brushes.Add(b);
        return b;
    }

    private static VmapBrush Box(VmapDocument doc, Vector3 min, Vector3 max) => Add(doc,
        (Vector3.UnitX, max.X), (-Vector3.UnitX, -min.X), (Vector3.UnitY, max.Y), (-Vector3.UnitY, -min.Y), (Vector3.UnitZ, max.Z), (-Vector3.UnitZ, -min.Z));

    // Rises along x from the front of the box at its bottom to the back at its top.
    private static void Wedge(VmapDocument doc, Vector3 min, Vector3 max)
    {
        var up = Vector3.Normalize(new Vector3(min.Z - max.Z, 0, max.X - min.X));
        Add(doc, (Vector3.UnitX, max.X), (Vector3.UnitY, max.Y), (-Vector3.UnitY, -min.Y), (-Vector3.UnitZ, -min.Z + 16), (-Vector3.UnitX, -min.X), (up, Vector3.Dot(up, min)));
    }

    /// <summary>A closed hall of 1024 by 768, 320 high, without its floor.</summary>
    private static VmapDocument Hall()
    {
        var doc = new VmapDocument();
        Box(doc, new(-32, -32, 320), new(1056, 800, 352));
        Box(doc, new(-32, -32, -64), new(0, 800, 320));
        Box(doc, new(1024, -32, -64), new(1056, 800, 320));
        Box(doc, new(0, -32, -64), new(1024, 0, 320));
        Box(doc, new(0, 768, -64), new(1024, 800, 320));
        var start = new VmapEntity { Id = 1, ClassName = "info_player_deathmatch" };
        start.Fields["classname"] = start.ClassName;
        start.SetOrigin(new(100, 100, 40));
        doc.Entities.Add(start);
        return doc;
    }

    private static DecorThemePack Theme(string id) => DecorThemeCatalog
        .LoadFromDirectories([Path.Combine(TestPaths.RepoRoot, "data", "decor", "themes")]).Packs.Single(p => p.Id == id);

    [Theory]
    [InlineData(12, true)]
    [InlineData(48, false)]
    public void PavingRunsOnOverAThresholdButNotUpARamp(float rise, bool joined)
    {
        var doc = Hall();
        Box(doc, new(0, 0, -32), new(480, 768, 0));
        Wedge(doc, new(480, 0, 0), new(544, 768, rise));
        Box(doc, new(544, 0, -32), new(1024, 768, rise));
        var map = MapInterpreter.Interpret(doc);
        var (plan, frames) = DecorFloorPlan.Draw(map, new DecorFieldSampler(doc, map), _ => 0);
        Assert.NotNull(plan);
        InterpretedSurfaceRun Level(float x) => map.Surfaces.Single(r => r.Class == SurfaceClass.Floor && r.Normal.Z > .99f && r.BoundsMin.X <= x && r.BoundsMax.X >= x && r.Area > 100_000);
        InterpretedSurfaceRun low = Level(200), high = Level(800), slope = map.Surfaces.Single(r => r.Normal.Z is > .5f and < .9999f);
        Assert.Equal(joined, DecorFloorPlan.Dished(slope));
        Assert.Equal(joined, frames[low.Id] == frames[high.Id]);
        Assert.Equal(joined, frames.TryGetValue(slope.Id, out var middle) && middle == frames[low.Id]);
        // Another district is another floor.
        if (joined)
        {
            var parted = DecorFloorPlan.Draw(map, new DecorFieldSampler(doc, map), r => r == high ? 1 : 0).Frames;
            Assert.NotEqual(parted[low.Id], parted[high.Id]);
        }
    }

    /// <summary>What no room sees gets no light. Warfare's lift left the ledge under it black once it rose.</summary>
    [Theory]
    [InlineData("func_plat", true)]
    [InlineData("func_wall", false)]
    public void ThePitUnderALiftBelongsToTheRoom(string lid, bool seen)
    {
        var doc = Hall();
        Box(doc, new(0, 0, -64), new(1024, 768, -48));
        Box(doc, new(0, 0, -48), new(400, 768, 0));
        Box(doc, new(592, 0, -48), new(1024, 768, 0));
        Box(doc, new(400, 0, -48), new(592, 300, 0));
        Box(doc, new(400, 492, -48), new(592, 768, 0));
        var owner = new VmapEntity { Id = 2, ClassName = lid };
        owner.Fields["classname"] = lid;
        owner.BrushIds.Add(Box(doc, new(400, 300, -16), new(592, 492, 0)).Id);
        doc.Entities.Add(owner);
        var fields = new DecorFieldSampler(doc, MapInterpreter.Interpret(doc));
        Assert.Equal(seen, fields.FacesRoom(new(496, 396, -48), Vector3.UnitZ));
        Assert.True(fields.FacesRoom(new(200, 396, 0), Vector3.UnitZ));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(4)]
    public void TheSidesOfAShallowNicheArePaintedWithTheRoom(float depth)
    {
        var doc = Hall();
        Box(doc, new(0, 0, -32), new(1024, 768, 0));
        // The wall at y = 0 becomes a thin front with an opening, and the wall behind it moves back.
        doc.Brushes.RemoveAt(3);
        Box(doc, new(0, -32, -64), new(1024, -depth, 320));
        var left = Box(doc, new(0, -depth, 0), new(480, 0, 320));
        var right = Box(doc, new(544, -depth, 0), new(1024, 0, 320));
        var sill = Box(doc, new(480, -depth, 0), new(544, 0, 72));
        var head = Box(doc, new(480, -depth, 232), new(544, 0, 320));
        // A gap between two walls that nothing leads to stays as it is.
        var shut = Box(doc, new(1100, 0, 0), new(1132, 768, 320));
        var map = MapInterpreter.Interpret(doc);
        int Room(VmapBrush b, Vector3 n) => map.Surfaces.Where(r => r.SourceFaces.Any(f => f.BrushId == b.Id && b.Faces[f.FaceIndex].Plane.Normal == n))
            .Select(r => r.RoomId).DefaultIfEmpty().Max();
        Assert.NotEqual(0, Room(left, Vector3.UnitX));
        Assert.NotEqual(0, Room(right, -Vector3.UnitX));
        Assert.NotEqual(0, Room(sill, Vector3.UnitZ));
        Assert.NotEqual(0, Room(head, -Vector3.UnitZ));
        Assert.Equal(0, Room(shut, -Vector3.UnitX));
    }

    [Theory]
    [InlineData(1, 0, .25f, 10)]
    [InlineData(1, 0, -.4f, 9)]
    [InlineData(1, 1, 0, 7)]
    [InlineData(1, -.5f, 0, 9)]
    public void NoRoomLeaksThroughAThinWallThatLeans(float x, float y, float z, float thick)
    {
        var doc = Hall();
        Box(doc, new(0, 0, -32), new(1024, 768, 0));
        // Cuts the hall in two. Its bounding box is deep, but the wall is thinner than a cell of the grid.
        var n = Vector3.Normalize(new(x, y, z));
        float at = Vector3.Dot(n, new(624, 384, 160));
        var wall = Add(doc, (n, at + thick), (-n, -at), (Vector3.UnitY, 768), (-Vector3.UnitY, 0), (Vector3.UnitZ, 320), (-Vector3.UnitZ, 0));
        var map = MapInterpreter.Interpret(doc);
        int Room(Vector3 side) => map.Surfaces.Where(r => r.SourceFaces.Any(f => f.BrushId == wall.Id && Vector3.Dot(wall.Faces[f.FaceIndex].Plane.Normal, side) > .99f))
            .Select(r => r.RoomId).DefaultIfEmpty().Max();
        // The player starts on the near side, and nothing leads to the other one.
        var start = doc.Entities.First(e => e.ClassName.StartsWith("info_player")).Origin();
        bool ahead = Vector3.Dot(n, start) > at;
        Assert.NotEqual(0, Room(ahead ? n : -n));
        Assert.Equal(0, Room(ahead ? -n : n));
    }

    [Fact]
    public void AGirderEndsInTheWallItMeets()
    {
        var doc = Hall();
        Box(doc, new(0, 0, -32), new(1024, 768, 0));
        // A pier under the ceiling stands in the way on one side.
        Box(doc, new(700, 300, 200), new(760, 460, 320));
        var map = MapInterpreter.Interpret(doc);
        var fields = new DecorFieldSampler(doc, map);
        var middle = new Vector3(512, 384, 320);
        float right = DecorSolver.CeilingReach(fields, middle, Vector3.UnitX, Vector3.UnitY, 1024);
        float left = DecorSolver.CeilingReach(fields, middle, -Vector3.UnitX, Vector3.UnitY, 1024);
        Assert.InRange(right, 188, 190);
        Assert.InRange(left, 512, 514);
        Assert.Equal(-1, DecorSolver.CeilingReach(fields, new(730, 384, 320), Vector3.UnitX, Vector3.UnitY, 1024));
        // Under the open sky at its end it would hang on nothing.
        Assert.Equal(-1, DecorSolver.CeilingReach(fields, new(512, 384, 290), Vector3.UnitX, Vector3.UnitY, 1024));
    }

    [Fact]
    public void TheSideOfACeilingBeamIsPaintedWithTheCeiling()
    {
        var doc = Hall();
        Box(doc, new(0, 0, -32), new(1024, 768, 0));
        int beam = Box(doc, new(496, 0, 300), new(528, 768, 320)).Id;
        int step = Box(doc, new(200, 300, 0), new(300, 400, 20)).Id;
        var map = MapInterpreter.Interpret(doc);
        var solved = DecorSolver.Solve(doc, map, Theme("foundry"));
        float[] Rail(int brush) => [.. map.Surfaces.Where(r => r.Class == SurfaceClass.Wall && r.SourceFaces.Any(f => f.BrushId == brush))
            .SelectMany(r => solved.Surfaces.Where(s => s.SurfaceRunId == r.Id)).Select(s => s.Finish.Rail)];
        Assert.NotEmpty(Rail(beam));
        Assert.All(Rail(beam), r => Assert.Equal(-1, r));
        Assert.All(Rail(step), r => Assert.NotEqual(-1, r));
    }

    /// <summary>The chords of a bent moulding are lit as one curve: where two meet, both face the same way.</summary>
    // Rock that runs out over the head of a wall is not a ceiling, and a cornice under it would hang in the open.
    [Theory]
    [InlineData(0, nameof(TrimEdge.Ceiling))]
    [InlineData(40, nameof(TrimEdge.Coping))]
    public void ACorniceNeedsAFlatCeiling(float swell, string expected)
    {
        var doc = Hall();
        Box(doc, new(0, 0, -32), new(1024, 768, 0));
        Box(doc, new(640, 0, 0), new(672, 768, 192));
        var deck = new VmapPatch { Id = 1, Width = 3, Height = 3, Material = "textures/exx/base_wall01" };
        for (int v = 0; v < 3; v++)
            for (int u = 0; u < 3; u++)
            {
                deck.Controls.Add(new(256 + v * 384, u * 384, 192 + (v == 1 ? swell : 0)));
                deck.ControlUvs.Add(new(u, v));
            }
        doc.Patches.Add(deck);
        var lines = new DecorFieldSampler(doc, MapInterpreter.Interpret(doc)).TrimLines;
        var head = Assert.Single(lines, l => l.Head && l.Normal.X < -.9f && Math.Abs(l.A.X - 640) < 1);
        Assert.Equal(expected, head.Edge.ToString());
    }

    // The wall behind a ledge may stand close to its edge along one part. The coping of the ledge runs on in front of that part, but the
    // foot of a wall that stands close to the edge everywhere gets none.
    [Theory]
    [InlineData(256, 512, true)]
    [InlineData(8, 760, false)]
    public void ACopingRunsThroughWhereTheWallStandsClose(float from, float to, bool through)
    {
        var doc = Hall();
        Box(doc, new(0, 0, -32), new(1024, 768, 0));
        Box(doc, new(640, 0, 0), new(1024, 768, 128));
        Box(doc, new(652, from, 128), new(1024, to, 320));
        var edge = new DecorFieldSampler(doc, MapInterpreter.Interpret(doc)).TrimLines
            .Where(l => l.Edge == TrimEdge.Coping && l.Normal.X < -.9f && Math.Abs(l.A.X - 640) < 1).ToArray();
        float middle = (from + to) * .5f;
        Assert.NotEmpty(edge);
        Assert.Equal(through, edge.Any(l => Math.Min(l.A.Y, l.B.Y) < middle && Math.Max(l.A.Y, l.B.Y) > middle));
        if (!through) return;
        Assert.Equal(768, edge.Sum(l => l.Length), 0);
        Assert.Single(edge, l => l.Prev == null || !edge.Contains(l.Prev));
    }

    [Fact]
    public void ABentMouldingHasNoFacets()
    {
        Vector3 a = new(0, 0, 0), b = new(40, 0, 0), normal = -Vector3.UnitY;
        Vector3 start = Vector3.Normalize(new(-.2f, -1, 0)), end = Vector3.Normalize(new(.2f, -1, 0));
        var mesh = new DecorMeshData();
        foreach (float x in new[] { 0f, 20, 40 })
        {
            mesh.Vertices.Add(new(x, -4, 0));
            mesh.Normals.Add(normal);
            mesh.Vertices.Add(new(x, -4, 9));
            mesh.Normals.Add(Vector3.UnitZ);
        }
        DecorKitGeometry.RoundSweep(mesh, a, b, normal, start, end);
        void Near(Vector3 expected, Vector3 actual) => Assert.InRange(Vector3.Distance(expected, actual), 0, .001f);
        Near(start, mesh.Normals[0]);
        Near(normal, mesh.Normals[2]);
        Near(end, mesh.Normals[4]);
        for (int i = 1; i < 6; i += 2) Near(Vector3.UnitZ, mesh.Normals[i]);
    }

    /// <summary>A hall without lamps is raised and a glaring one lowered, but the light within each keeps its shape.</summary>
    [Fact]
    public void RoomsComeCloserInBrightness()
    {
        static DecorMaskFrame Floor(float x)
        {
            var frame = new DecorMaskFrame(new() { Normal = Vector3.UnitZ, Area = 512 * 512, BoundsMin = new(x, 0, 0), BoundsMax = new(x + 512, 512, 0) }, 8);
            for (int i = 0; i < 64; i++) frame.Store(i, default, new(x + 32 + 64 * (i % 8), 32 + 64 * (i / 8), 0), Vector3.UnitZ);
            return frame;
        }
        static Vector4[] Light(float dim, float bright) => [.. Enumerable.Range(0, 64).Select(i => new Vector4(new Vector3(i % 8 == 4 ? bright : dim), .7f))];
        static float Mean(Vector4[] light) => light.Average(v => v.X);
        Vector4[] dark = Light(.04f, .08f), glaring = Light(.7f, .95f);
        float before = Mean(glaring) / Mean(dark);
        DecorMaskFrame.Balance([Floor(0), Floor(8000), null], [dark, glaring, null]);
        Assert.InRange(Mean(glaring) / Mean(dark), 2, before * .6f);
        Assert.InRange(dark[4].X / dark[3].X, 1.7f, 2.1f);
        Assert.True(glaring[4].X > glaring[3].X);
        Assert.All(dark.Concat(glaring), v => { Assert.InRange(v.X, 0, 1); Assert.Equal(.7f, v.W); });
    }

    [Theory]
    [InlineData("paint \"nowhere\" { wall .5 .5 .5 }", "UNKNOWN_DISTRICT")]
    [InlineData("paint \"machine\" { wall .5 .5 2.5 }", null)]
    public void PaintForAMissingDistrictOrInAnImpossibleColourIsReported(string line, string? code)
    {
        var pack = Theme("foundry");
        string text = DecorThemeParser.Serialize(pack);
        string district = pack.Districts[0].Id;
        int at = text.IndexOf("variant ", StringComparison.Ordinal);
        at = text.IndexOf('{', at) + 1;
        var changed = DecorThemeParser.Parse(text.Insert(at, "\n" + line.Replace("machine", district) + "\n"));
        var found = DecorThemeValidator.Validate(changed).Diagnostics;
        Assert.Contains(found, d => d.Path.Contains(".paint.") && (code is null || d.Code == code));
    }

    [Theory]
    [InlineData("paint \"a\" { wall .5 .5 .5 } paint \"a\" { wall .5 .5 .5 }")]
    [InlineData("paint \"a\" { carpet .5 .5 .5 }")]
    public void PaintWithAMistakeInItDoesNotLoad(string line)
    {
        string text = DecorThemeParser.Serialize(Theme("foundry"));
        int at = text.IndexOf('{', text.IndexOf("variant ", StringComparison.Ordinal)) + 1;
        Assert.Throws<DecorThemeParseException>(() => DecorThemeParser.Parse(text.Insert(at, "\n" + line + "\n")));
    }

    /// <summary>The grid that answers "is there a wall here" agrees with asking every brush.</summary>
    [Fact]
    public void ThePackedGridOfSolidsFindsWhatEveryBrushWouldGive()
    {
        var dice = new Random(11);
        float Any(float size) => (dice.NextSingle() - .5f) * size;
        var doc = new VmapDocument();
        var boxes = new List<(Vector3 Min, Vector3 Max)>();
        for (int i = 0; i < 300; i++)
        {
            var at = new Vector3(Any(3000), Any(3000), Any(900));
            var half = new Vector3(8 + dice.Next(120), 8 + dice.Next(120), 8 + dice.Next(60));
            boxes.Add((at - half, at + half));
            Box(doc, at - half, at + half);
        }
        var fields = new DecorFieldSampler(doc);
        int inside = 0, blocked = 0;
        for (int i = 0; i < 4000; i++)
        {
            var p = new Vector3(Any(3200), Any(3200), Any(1000));
            if (boxes.Any(b => Near(p, b.Min) || Near(p, b.Max))) continue; // on the very edge either answer is right
            bool held = boxes.Any(b => Vector3.Min(p, b.Min) == b.Min && Vector3.Max(p, b.Max) == b.Max);
            Assert.Equal(held, fields.Occupied(p));
            inside += held ? 1 : 0;
            if (held) continue;
            var dir = Vector3.Normalize(new Vector3(Any(2), Any(2), Any(2)));
            const float far = 700;
            float nearest = boxes.Min(b => Enter(p, dir, b));
            if (Math.Abs(nearest - (far - .5f)) < 1) continue;
            Assert.Equal(nearest < far - .5f, fields.BlocksLight(p, dir, far));
            blocked += nearest < far ? 1 : 0;
        }
        Assert.InRange(inside, 100, 3900);
        Assert.InRange(blocked, 100, 3900);

        static bool Near(Vector3 a, Vector3 b) => Math.Abs(a.X - b.X) < .1f || Math.Abs(a.Y - b.Y) < .1f || Math.Abs(a.Z - b.Z) < .1f;

        static float Enter(Vector3 p, Vector3 dir, (Vector3 Min, Vector3 Max) box)
        {
            Vector3 a = (box.Min - p) / dir, b = (box.Max - p) / dir, lo = Vector3.Min(a, b), hi = Vector3.Max(a, b);
            float first = Math.Max(lo.X, Math.Max(lo.Y, lo.Z)), last = Math.Min(hi.X, Math.Min(hi.Y, hi.Z));
            return first <= last && first > 0 ? first : float.MaxValue;
        }
    }

    [Theory]
    [InlineData("lamps \"candelabra-of-dreams\"", "UNKNOWN_CRAFT")]
    [InlineData("crest \"nothing\"", "UNKNOWN_CRAFT")]
    [InlineData("walls carpet", null)]
    [InlineData("roofs \"slate\"", null)]
    public void ACraftThatDoesNotExistIsReported(string line, string? code)
    {
        string text = System.Text.RegularExpressions.Regex.Replace(DecorThemeParser.Serialize(Theme("foundry")), @"\n  craft \{.*?\n  \}", "", System.Text.RegularExpressions.RegexOptions.Singleline);
        int at = text.IndexOf("\n  district ", StringComparison.Ordinal);
        string changed = text.Insert(at, "\n  craft {\n    " + line + "\n  }\n");
        if (code is null)
            Assert.Throws<DecorThemeParseException>(() => DecorThemeParser.Parse(changed));
        else
            Assert.Contains(DecorThemeValidator.Validate(DecorThemeParser.Parse(changed)).Diagnostics, d => d.Code == code);
    }

    /// <summary>
    /// The renderer writes a shader for each material by turning its switches into constants. That works on the text, so
    /// the text has to keep the form it looks for.
    /// </summary>
    [Fact]
    public void TheShaderKeepsTheFormThatIsRewrittenForEachMaterial()
    {
        string folder = Path.Combine(TestPaths.RepoRoot, "game", "decor");
        string whole = File.ReadAllText(Path.Combine(folder, "EditorDecorShader.cs")), exact = File.ReadAllText(Path.Combine(folder, "EditorDecorShader.Exact.cs"));
        var switches = System.Text.RegularExpressions.Regex.Matches(whole, @"^uniform (?:bool|int) (\w+)(?: = \w+)?;", System.Text.RegularExpressions.RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value).ToHashSet();
        Assert.Equal(System.Text.RegularExpressions.Regex.Matches(whole, @"^\s*uniform (?:bool|int) ", System.Text.RegularExpressions.RegexOptions.Multiline).Count, switches.Count);
        string counts = exact[exact.IndexOf("Counts = [", StringComparison.Ordinal)..];
        Assert.All(System.Text.RegularExpressions.Regex.Matches(counts[..counts.IndexOf(']')], "\"(\\w+)\"").Select(m => m.Groups[1].Value), name => Assert.Contains(name, switches));
        Assert.Contains("baked_light", switches);
        Assert.Contains("depth_draw_opaque;\\n", whole, StringComparison.Ordinal);
        Assert.Contains("ifdef DECOR_OWN_AMBIENT", whole, StringComparison.Ordinal);
    }
}
