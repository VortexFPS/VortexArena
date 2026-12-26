using System.Numerics;
using VortexArena.Decor;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Lighting;
using VortexArena.Formats.Vmap;
using Xunit;
using Xunit.Abstractions;

namespace VortexArena.Tests.Decor;

/// <summary>Five shipped maps, each dressed once in a theme of a different order. Empty where the maps are not installed.</summary>
public sealed class DressedMaps
{
    public sealed record Dressed(string Name, DecorThemePack Theme, InterpretedMap Map, DecorFieldSampler Fields, DecorSolution Solved, VmapDocument Doc)
    {
        public override string ToString() => $"{Name}/{Theme.Id}";
    }

    public IReadOnlyList<Dressed> All { get; }

    public DressedMaps()
    {
        var packs = DecorThemeCatalog.LoadFromDirectories([Path.Combine(TestPaths.RepoRoot, "data", "decor", "themes")]).Packs;
        All = new[] { ("stormkeep", "stone_keep"), ("warfare", "neon_district"), ("opium", "jungle_ruin"), ("fuse", "foundry"), ("finalrage", "dojo") }
            .AsParallel().AsOrdered().WithDegreeOfParallelism(2).Select(x => Dress(x.Item1, packs.Single(p => p.Id == x.Item2))).OfType<Dressed>().ToArray();
    }

    private static Dressed? Dress(string name, DecorThemePack theme)
    {
        string pack = Path.Combine(TestPaths.Data, "maps", name + ".pk3");
        if (!File.Exists(pack)) return null;
        using var archive = System.IO.Compression.ZipFile.OpenRead(pack);
        using var stream = archive.GetEntry($"maps/{name}.bsp")!.Open();
        using var data = new MemoryStream();
        stream.CopyTo(data);
        var doc = BspToVmap.Import(BspReader.Read(data.ToArray()), name);
        DecorReviewSettings.Configure(doc, theme);
        var map = MapInterpreter.Interpret(doc);
        var fields = new DecorFieldSampler(doc, map);
        return new(name, theme, map, fields, DecorSolver.Solve(doc, map, theme, fields: fields), doc);
    }
}

public sealed class DecorOrderTests(DressedMaps maps, ITestOutputHelper log) : IClassFixture<DressedMaps>
{
    private static readonly OrderPaint Paint = new(new(.4f), new(.12f), new(.3f), new(.42f, .22f, .07f), new(.06f, .17f, .2f), new(1, .8f, .5f));

    private static string[] Key(DecorSolvedPiece p) => p.PieceId.Split(':');
    private static bool Slot(DecorSolvedPiece p, params string[] names) => Key(p) is { Length: >= 5 } k && k[2] == "wallrun" && names.Contains(k[4]);

    // ---- Shipped maps ---------------------------------------------------------------------------

    [Fact]
    public void MouldingsEndAtSomethingThatStopsThem()
    {
        foreach (var m in maps.All)
        {
            var ends = DecorTrimAudit.Measure(m.Solved, m.Fields);
            log.WriteLine($"{m}: " + string.Join(" ", ends.GroupBy(e => e.Kind).OrderBy(g => g.Key).Select(g => $"{g.Key}={g.Count()}")));
            Assert.True(ends.Count > 1000, $"{m}: {ends.Count} ends");
            int Of(params DecorTrimEnd[] kinds) => ends.Count(e => kinds.Contains(e.Kind));
            Assert.InRange(Of(DecorTrimEnd.Dead, DecorTrimEnd.Corner, DecorTrimEnd.Step), 0, ends.Count / 200);
            Assert.InRange(Of(DecorTrimEnd.Mismatched), 0, ends.Count / 50);
            Assert.InRange(Of(DecorTrimEnd.Interrupted), 0, ends.Count / 20);
            Assert.True(Of(DecorTrimEnd.Joined) > ends.Count * .6f, $"{m}: most lengths run on into the next");
        }
    }

    [Fact]
    public void NothingIsBuiltTwiceInOnePlace()
    {
        static Vector3 Round(Vector3 v) => new(MathF.Round(v.X), MathF.Round(v.Y), MathF.Round(v.Z));
        foreach (var m in maps.All)
            Assert.All(m.Solved.Pieces.Where(p => p.Mesh.Vertices.Count > 0).GroupBy(p => (p.ProfileOrModuleId, Round(p.BoundsMin), Round(p.BoundsMax), Round(p.AnchorNormal * 8))),
                same => Assert.True(same.Count() == 1, $"{m}: {string.Join(" = ", same.Select(p => p.PieceId))}"));
    }

    /// <summary>Work that is bent round a curve or leaned back has thin slivers where it is cut. None may turn over, since a turned one is a hole.</summary>
    [Fact]
    public void EveryPieceIsASoundMesh()
    {
        foreach (var m in maps.All)
            Assert.All(m.Solved.Pieces.Where(p => p.Mesh.Vertices.Count > 0), p => Assert.True(p.Mesh.ValidateGeometry(out string? error), $"{m}: {p.PieceId}: {error}"));
    }

    [Fact]
    public void EveryOrderedWallIsSetOutOnceAcrossItsWholeLength()
    {
        foreach (var m in maps.All)
        {
            int members = 0, over = 0;
            foreach (var wall in m.Solved.Pieces.Where(p => Slot(p, "bay", "pier") && p.Mesh.Vertices.Count > 0).GroupBy(p => Key(p)[3]))
            {
                var along = Vector3.Cross(wall.First().AnchorNormal, Vector3.UnitZ);
                var spans = wall.Where(p => Vector3.Dot(p.AnchorNormal, wall.First().AnchorNormal) > .99f).Select(p =>
                {
                    var t = p.Mesh.Vertices.Select(v => Vector3.Dot(v, along)).ToArray();
                    return (From: t.Min(), To: t.Max(), Piece: p);
                }).OrderBy(s => s.From).ToArray();
                members += spans.Length;
                for (int i = 0; i < spans.Length; i++)
                    for (int j = i + 1; j < spans.Length && spans[j].From < spans[i].To - 6; j++)
                        if (Math.Min(spans[i].Piece.BoundsMax.Z, spans[j].Piece.BoundsMax.Z) - Math.Max(spans[i].Piece.BoundsMin.Z, spans[j].Piece.BoundsMin.Z) > 8) over++;
            }
            log.WriteLine($"{m}: {members} members, {over} overlaps");
            Assert.True(members > 200, $"{m}: {members} members");
            Assert.InRange(over, 0, members / 100);
        }
    }

    [Fact]
    public void EveryQuarterOfAMapGetsItsShareOfTheTheme()
    {
        foreach (var m in maps.All)
        {
            var walls = m.Map.Surfaces.Where(r => r.Class == SurfaceClass.Wall).ToDictionary(r => r.Id, r => r.Area);
            var shares = m.Solved.Surfaces.Where(s => walls.ContainsKey(s.SurfaceRunId) && s.BrushId != 0).DistinctBy(s => s.SurfaceRunId)
                .GroupBy(s => s.Finish.District).ToDictionary(g => g.Key, g => g.Sum(s => walls[s.SurfaceRunId]));
            float all = shares.Values.Sum();
            log.WriteLine($"{m}: " + string.Join(" ", shares.OrderBy(s => s.Key).Select(s => $"{s.Key}={s.Value / all:P0}")));
            Assert.True(shares.Count(s => s.Value > all * .1f) >= 3, $"{m}: fewer than three districts in use");
            Assert.All(shares.Values, s => Assert.InRange(s / all, 0, .7f));
        }
    }

    [Fact]
    public void CentrepiecesNeverRepeatWithinOneView()
    {
        foreach (var m in maps.All)
        {
            var crests = m.Solved.Pieces.Where(p => Slot(p, "crest")).Select(p => (p.PieceId, At: (p.BoundsMin + p.BoundsMax) / 2)).ToArray();
            log.WriteLine($"{m}: {crests.Length} centrepieces");
            Assert.True(crests.Length > 1, $"{m}: {crests.Length} centrepieces");
            for (int i = 0; i < crests.Length; i++)
                for (int j = i + 1; j < crests.Length; j++)
                    Assert.True(Vector3.Distance(crests[i].At, crests[j].At) > 500, $"{m}: {crests[i].PieceId} and {crests[j].PieceId}");
        }
    }

    [Fact]
    public void EmblemsMarkAFewWallsAndTheRestIsPanelling()
    {
        foreach (var m in maps.All)
        {
            var fields = m.Solved.Pieces.Where(p => Slot(p, "bay", "crest")).ToArray();
            var marks = fields.Where(p => p.Emblem || Slot(p, "crest")).Select(p => (p.PieceId, At: (p.BoundsMin + p.BoundsMax) / 2)).ToArray();
            log.WriteLine($"{m}: {marks.Length} emblems and centrepieces on {fields.Length} fields");
            Assert.InRange(marks.Length, 2, Math.Max(2, fields.Length / 8));
            for (int i = 0; i < marks.Length; i++)
                for (int j = i + 1; j < marks.Length; j++)
                    Assert.True(Vector3.Distance(marks[i].At, marks[j].At) > 400, $"{m}: {marks[i].PieceId} at {marks[i].At:F0} and {marks[j].PieceId} at {marks[j].At:F0}");
        }
    }

    [Fact]
    public void CeilingLampsHangFreeAndApart()
    {
        foreach (var m in maps.All)
        {
            var lamps = m.Solved.Pieces.Where(p => p.ProfileOrModuleId == "ceiling_pendant").ToArray();
            log.WriteLine($"{m}: {lamps.Length} lamps");
            Assert.True(lamps.Length > 5, $"{m}: {lamps.Length} lamps");
            foreach (var lamp in lamps)
            {
                Assert.True(lamp.EmitsLight && lamp.LightIntensity > 0, $"{m}: {lamp.PieceId} is dark");
                Assert.All(lamps, o => Assert.True(o == lamp || Vector3.Distance(o.AnchorPos, lamp.AnchorPos) > 100, $"{m}: {o.PieceId} beside {lamp.PieceId}"));
            }
        }
    }

    [Fact]
    public void RockStaysRock()
    {
        foreach (var m in maps.All)
        {
            var wild = m.Map.Surfaces.Where(r => r.IsNatural).Select(r => r.Id).ToHashSet();
            log.WriteLine($"{m}: {wild.Count} natural faces");
            Assert.DoesNotContain(m.Solved.Pieces, p => Slot(p, "bay", "pier", "rail", "crest") && wild.Contains(int.Parse(Key(p)[3])));
            Assert.All(m.Solved.Surfaces.Where(s => wild.Contains(s.SurfaceRunId) && !s.PreservedCustomTexture), s => Assert.True(DecorGround.Is(s.Finish.Material), $"{m}: {s.TargetKey} is {s.Finish.Material}"));
        }
        if (maps.All.Count > 0) Assert.Contains(maps.All, m => m.Map.Surfaces.Any(r => r.IsNatural));
    }

    [Fact]
    public void FloorsKnowTheirWalls()
    {
        foreach (var m in maps.All)
        {
            Assert.NotNull(m.Solved.FloorPlan);
            int known = 0, wrong = 0;
            foreach (var floor in m.Solved.Surfaces.Where(s => s.Plan.Valid))
            {
                var run = m.Map.Surfaces.FirstOrDefault(r => r.Id == floor.SurfaceRunId);
                if (run == null) continue;
                foreach (var face in run.Polygons)
                {
                    // Narrow strips are all border, and what lies under a wall or a crate is not on the plan.
                    if (Width(face) < 80) continue;
                    var middle = face.Aggregate(Vector3.Zero, (a, b) => a + b) / face.Length;
                    if (m.Fields.Occupied(middle + run.Normal * 8)) continue;
                    var (edge, half) = m.Solved.FloorPlan!.Sample(floor.Plan, middle);
                    known++;
                    if (half <= 0 || edge > half + 8) wrong++;
                }
            }
            log.WriteLine($"{m}: {known} faces, {wrong} without a border");
            Assert.True(known > 25, $"{m}: {known} faces are on the plan");
            Assert.InRange(wrong, 0, known / 20);
        }

        // The side of a square with the same proportion of area to outline.
        static float Width(Vector3[] face)
        {
            float area = 0, outline = 0;
            for (int i = 0; i < face.Length; i++)
            {
                area += Vector3.Cross(face[i] - face[0], face[(i + 1) % face.Length] - face[0]).Length() / 2;
                outline += Vector3.Distance(face[i], face[(i + 1) % face.Length]);
            }
            return area / outline * 4;
        }
    }

    /// <summary>A round wall built from several courses is one wall: its mouldings have the whole height to stand on, and its paint has no seam.</summary>
    [Fact]
    public void StackedCurvesAreOneWall()
    {
        foreach (var m in maps.All)
        {
            var district = m.Solved.Surfaces.DistinctBy(s => s.SurfaceRunId).ToDictionary(s => s.SurfaceRunId, s => s.Finish.District);
            var height = m.Map.Surfaces.ToDictionary(r => r.Id, r => r.Height);
            var seen = m.Fields.Courses.Where(c => !m.Fields.Occupied(c.Joint) && district.ContainsKey(c.Lower) && district.ContainsKey(c.Upper)).ToArray();
            int parted = seen.Count(c => district[c.Lower] != district[c.Upper]);
            log.WriteLine($"{m}: {m.Fields.Courses.Count} joints between courses, {seen.Length} in view, {parted} with a change of paint");
            Assert.InRange(parted, 0, seen.Length / 20);
            foreach (var (lower, _, _) in m.Fields.Courses)
                Assert.All(m.Fields.TrimLines.Where(l => l.Patch > 0 && l.Run.Id == lower && l.Edge == TrimEdge.Underside), l => Assert.True(l.MinClear > height[lower] + 4, $"{m}: line {l.Id}"));
        }
    }

    /// <summary>
    /// Map makers cut floors where a pillar or a stair meets them, and an offcut must not show the paving of the room next door.
    /// A closet that meets the hall in its doorway only, and a floor large enough to be one of its own, both keep theirs.
    /// </summary>
    [Fact]
    public void OffcutsOfAFloorWearItsPaving()
    {
        static InterpretedSurfaceRun Floor(int id, float z, params (float X, float Y, float W, float D)[] parts)
        {
            Vector3[][] faces = [.. parts.Select(p => new Vector3[] { new(p.X, p.Y, z), new(p.X + p.W, p.Y, z), new(p.X + p.W, p.Y + p.D, z), new(p.X, p.Y + p.D, z) })];
            return new()
            {
                Id = id, Class = SurfaceClass.Floor, Normal = Vector3.UnitZ, Polygons = faces, Area = parts.Sum(p => p.W * p.D),
                BoundsMin = faces.SelectMany(f => f).Aggregate(Vector3.Min), BoundsMax = faces.SelectMany(f => f).Aggregate(Vector3.Max),
            };
        }
        InterpretedSurfaceRun[] runs =
        [
            Floor(0, 0, (0, 0, 900, 1000), (900, 0, 100, 900)),
            Floor(1, 0, (900, 900, 60, 100)),       // An offcut in the corner of the hall,
            Floor(2, 0, (960, 900, 40, 100)),       // in two pieces.
            Floor(3, 0, (1000, 400, 16, 64)),       // The threshold of a closet,
            Floor(4, 0, (1016, 300, 180, 180)),     // and the closet.
            Floor(5, 0, (0, 1000, 1000, 300)),      // The next hall.
            Floor(6, 16, (900, 900, 100, 100)),     // A step above the offcut belongs to nobody.
        ];
        int[] Paint(params int[] colour)
        {
            int[] quarters = [0, 1, 1, 1, 1, 2, 1];
            DecorSolver.DistrictPlan.Mend(runs, quarters, colour);
            return [.. quarters.Select(q => colour[q])];
        }
        Assert.Equal([0, 0, 0, 1, 1, 0, 1], Paint(0, 1, 0));
        Assert.Equal([0, 0, 0, 1, 1, 2, 1], Paint(0, 1, 2));
        // Where the offcut runs on into the next hall in one paint, that is the hall it belongs to.
        Assert.Equal([0, 1, 1, 1, 1, 1, 1], Paint(0, 1, 1));
    }

    /// <summary>
    /// A wall that turns a corner in short slanted steps is one wall, and a step must not show the paint of the room it is seen from.
    /// A wall beyond a square corner, a wall of the next room, and a wall that is no scrap each keep theirs.
    /// </summary>
    [Fact]
    public void StepsOfACornerWearThePaintOfTheirWall()
    {
        static InterpretedSurfaceRun Wall(int id, float x0, float y0, float x1, float y1, float height)
        {
            Vector3 a = new(x0, y0, 0), b = new(x1, y1, 0), up = new(0, 0, height);
            return new()
            {
                Id = id, RoomId = id / 4, Class = SurfaceClass.Wall, Normal = Vector3.Normalize(Vector3.Cross(b - a, up)), Polygons = [new[] { a, b, b + up, a + up }],
                Area = Vector3.Distance(a, b) * height, BoundsMin = Vector3.Min(a, b), BoundsMax = Vector3.Max(a, b) + up,
            };
        }
        InterpretedSurfaceRun[] runs =
        [
            Wall(0, 0, 0, 600, 0, 128),             // A long wall,
            Wall(1, 600, 0, 660, 60, 128),          // the slanted step at its corner,
            Wall(2, 660, 60, 660, 560, 128),        // and the wall behind that.
            Wall(3, 660, 560, 600, 560, 128),       // Round a square corner from it.
            Wall(4, -60, -30, 0, 0, 128),           // The long wall runs on into the next room.
        ];
        int[] Paint(params int[] quarters)
        {
            DecorSolver.DistrictPlan.Mend(runs, quarters, [0, 1, 2]);
            return quarters;
        }
        Assert.Equal([0, 0, 0, 1, 1], Paint(0, 1, 0, 1, 1));
        Assert.Equal([0, 0, 0, 0, 1], Paint(0, 2, 0, 0, 1));
        // Between two walls of different paint the step goes with one of them.
        Assert.Contains(Paint(0, 2, 1, 1, 1)[1], new[] { 0, 1 });
        // Two large walls keep what they have.
        Assert.Equal([0, 0, 1], Paint(0, 0, 1, 1, 1)[..3]);
    }

    /// <summary>Faces of different resolution share one texture, and each still finds its own light in it.</summary>
    [Fact]
    public void EveryFaceReadsItsOwnTileOfASharedPage()
    {
        foreach (var m in maps.All)
        {
            // Give every face one flat colour of its own.
            var faces = m.Solved.Surfaces.Where(s => !s.PreservedCustomTexture && s.SourceFaces.Count > 0).Select((s, n) => new DecorSolvedSurface
            {
                RoomId = s.RoomId, SurfaceRunId = n, SourceFaces = s.SourceFaces, SurfaceRole = s.SurfaceRole, ResolvedMaterial = s.ResolvedMaterial, MaskRes = s.MaskRes, MaskProjection = s.MaskProjection,
                BlendMaskRgba = [.. Enumerable.Repeat(new[] { (byte)n, (byte)(n >> 8), (byte)(n >> 16), (byte)255 }, s.MaskRes * s.MaskRes).SelectMany(c => c)],
            }).ToArray();
            var brushes = DecorSurfaceSkinBuilder.IndexBrushes(m.Doc);
            var patches = m.Doc.Patches.ToDictionary(p => p.Id);
            var pages = DecorSkinBatcher.Build(m.Doc, faces).ToArray();
            Assert.Contains(pages, p => p.Runs.Select(r => r.MaskRes).Distinct().Count() > 2);
            foreach (var page in pages)
            {
                int at = 0;
                foreach (var run in page.Runs)
                {
                    int count = DecorSurfaceSkinBuilder.Build(brushes, patches, run, DecorSurfaceSkinBuilder.DefaultNormalOffset).VerticesQuake.Count;
                    for (int k = 0; k < count; k++, at++)
                    {
                        var uv = page.Skin.Uv2[at] * page.Size - new Vector2(.5f);
                        // All four texels a filtered lookup reads.
                        for (int c = 0; c < 4; c++)
                        {
                            int x = (int)MathF.Floor(uv.X + .001f) + (c & 1), y = (int)MathF.Floor(uv.Y + .001f) + (c >> 1), t = (y * page.Size + x) * 4;
                            Assert.True((page.Atlas![t] | page.Atlas[t + 1] << 8 | page.Atlas[t + 2] << 16) == run.SurfaceRunId, $"{m}: face {run.SurfaceRunId}, vertex {k}");
                        }
                    }
                }
                Assert.Equal(page.Skin.Uv2.Count, at);
            }
            log.WriteLine($"{m}: {faces.Length} faces on {pages.Length} pages, largest {pages.Max(p => p.Size)}");
        }
    }

    // ---- Members --------------------------------------------------------------------------------

    public static IEnumerable<object[]> Orders => DecorKitGeometry.OrderIds.Select(o => new object[] { o });

    [Theory]
    [MemberData(nameof(Orders))]
    public void MembersFitEveryBayTheyAreGiven(string order)
    {
        for (int motif = 0; motif < DecorKitGeometry.OrderMotifs; motif++)
            foreach (float width in new[] { 15f, 28, 64, 112, 200, 420 })
                foreach (float height in new[] { 18f, 40, 72, 128, 288, 640 })
                    foreach (var (accent, figure) in new[] { (false, false), (false, true), (true, true) })
                    {
                        var at = new OrderLevels(0, 8, height > 90 ? 44 : 0, height - 8, height);
                        var bay = DecorKitGeometry.GenerateBay(order, Vector3.Zero, Vector3.UnitX, Vector3.UnitY, 0, width, 6, at, Paint, motif, accent, "test", DecorColorGrade.Identity, 64, figure: figure);
                        Check(bay, $"{order} {motif} {width}x{height}");
                        if (bay.Vertices.Count == 0) continue;
                        Assert.True(bay.BoundsMin.X >= -.5f && bay.BoundsMax.X <= width + .5f && bay.BoundsMin.Z >= -.1f && bay.BoundsMax.Z <= height + .1f,
                            $"{order} {motif} {width}x{height} spills to {bay.BoundsMin:F1} {bay.BoundsMax:F1}");
                        Assert.InRange(bay.BoundsMax.Y, 0, 8);
                    }
        foreach (float height in new[] { 40f, 128, 640 })
            Check(DecorKitGeometry.GeneratePier(order, Vector3.Zero, Vector3.UnitX, Vector3.UnitY, 10, 6, new(0, 8, height > 90 ? 44 : 0, height - 8, height), Paint, true, "test", DecorColorGrade.Identity, 64), $"{order} pier {height}");
    }

    [Theory]
    [MemberData(nameof(Orders))]
    public void FieldsFollowStairsLeaningAndCurvedWalls(string order)
    {
        var at = new OrderLevels(0, 8, 44, 180, 188);
        DecorMeshData Bay(float width, float rise = 0, float pitch = 0) => DecorKitGeometry.GenerateBay(order, Vector3.Zero, Vector3.UnitX, Vector3.UnitY,
            0, width, 6, at, Paint, 1, false, "test", DecorColorGrade.Identity, 64, rise, pitch);
        foreach (var (rise, pitch) in new[] { (.5f, .5f), (-.5f, 0f), (0f, .8f), (.7f, -.7f) })
            foreach (float width in new[] { 40f, 96, 340 })
                Check(Bay(width, rise, pitch), $"{order} {width} rising {rise} under {pitch}");

        var leaning = DecorKitGeometry.Lean(Bay(96), Vector3.UnitY, .25f, 0);
        Check(leaning, order + " leaning");
        Assert.All(leaning.Vertices, v => Assert.InRange(v.Y - v.Z * .25f, -.1f, 8.1f));

        // A quarter round of radius 128 in eight chords, seen from inside.
        const int chords = 8;
        const float radius = 128;
        var path = new (float T, Vector3 P, Vector3 Normal)[chords + 1];
        for (int i = 0; i <= chords; i++)
        {
            var (sin, cos) = MathF.SinCos(MathF.PI / 2 * i / chords);
            var (mid, across) = MathF.SinCos(MathF.PI / 2 * (Math.Min(i, chords - 1) + .5f) / chords);
            var p = new Vector3(cos * radius, sin * radius, 0);
            path[i] = (i == 0 ? 0 : path[i - 1].T + Vector3.Distance(path[i - 1].P, p), p, new(-across, -mid, 0));
        }
        // The bay is drawn along its own right-hand side, which runs against the clock here.
        var round = DecorKitGeometry.Bend(Bay(path[^1].T), Vector3.UnitX, Vector3.UnitY, path);
        Assert.True(round.Vertices.Count > 0);
        Assert.All(round.Vertices, v => Assert.InRange(radius - new Vector2(v.X, v.Y).Length(), -.2f, 10.7f));
        Assert.All(round.Normals, n => Assert.InRange(n.Length(), .99f, 1.01f));
    }

    private static void Check(DecorMeshData mesh, string what)
    {
        if (mesh.Vertices.Count == 0) return;
        Assert.True(mesh.ValidateGeometry(out var error), $"{what}: {error}");
    }

    // ---- Rules ----------------------------------------------------------------------------------

    [Theory]
    [InlineData("textures/stone/rock_cliff2", DecorMaterialSet.Rock)]
    [InlineData("textures/map/sand01", DecorMaterialSet.Soil)]
    [InlineData("textures/map/ground_rocky", DecorMaterialSet.Rock)]
    [InlineData("textures/map/rock_wall", DecorMaterialSet.None)]
    [InlineData("textures/map/sandstone_tile", DecorMaterialSet.None)]
    [InlineData("textures/rock/metal01", DecorMaterialSet.None)]
    [InlineData(null, DecorMaterialSet.None)]
    public void TexturesNameTheirNature(string? texture, DecorMaterialSet kind) => Assert.Equal(kind, DecorGround.Kind(texture));

    [Theory]
    [InlineData("textures/logos/team_red", true)]
    [InlineData("textures/exx/decal-crack", true)]
    [InlineData("textures/map/wall_mesh", true)]
    [InlineData("textures/map/wall_meshed", false)]
    [InlineData("textures/logos/arrow_wing", false)]
    [InlineData("", false)]
    public void OldPaintGoesWithItsWall(string material, bool mark) => Assert.Equal(mark, MapInterpreter.IsPaintedMark(material));

    [Fact]
    public void LampsKeepTheirBrightnessButThrowPaleLight()
    {
        Vector3 luma = new(.2126f, .7152f, .0722f), amber = new(1, .5f, .1f);
        static float Tint(Vector3 c) => 1 - Math.Min(c.X, Math.Min(c.Y, c.Z)) / Math.Max(c.X, Math.Max(c.Y, c.Z));
        var plain = DecorRoomLight.Cast(amber);
        var accent = DecorRoomLight.Cast(amber, accent: true);
        Assert.Equal(Vector3.Dot(amber, luma), Vector3.Dot(plain, luma), 3);
        Assert.True(Tint(plain) < Tint(accent) && Tint(accent) < Tint(amber));
        Assert.True(plain.X > plain.Y && plain.Y > plain.Z);
        Assert.Equal(Vector3.One, DecorRoomLight.Cast(Vector3.One));
    }

    [Fact]
    public void ADecoratedMapIsLitByItsThemeUnlessItSaysOtherwise()
    {
        var doc = new VmapDocument();
        doc.Entities.Add(new VmapEntity { ClassName = "worldspawn" });
        Assert.Equal(LightingPath.Legacy, MapLighting.Read(doc).Path);
        doc.Decor.Recipe.ThemeId = "dojo";
        doc.Decor.Recipe.KeepCustomLights = false;
        Assert.Equal(LightingPath.Enhanced, MapLighting.Read(doc).Path);
        doc.Decor.Recipe.KeepCustomLights = true;
        Assert.Equal(LightingPath.Legacy, MapLighting.Read(doc).Path);
        doc.Decor.Recipe.KeepCustomLights = false;
        doc.Decor.Recipe.ThemeId = "none";
        Assert.Equal(LightingPath.Legacy, MapLighting.Read(doc).Path);
        doc.Decor.Recipe.ThemeId = "dojo";
        doc.Worldspawn()!.Fields[MapLighting.Key] = "legacy";
        Assert.Equal(LightingPath.Legacy, MapLighting.Read(doc).Path);
    }

    [Fact]
    public void WallsOfOtherModesAreNotDressed()
    {
        var doc = new VmapDocument();
        int Wall(string type, params (string, string)[] fields)
        {
            var brush = EditorRadiantInteraction.BuildBoxBrush(Vector3.Zero, new(64), "textures/test/wall");
            brush.Id = doc.NextBrushId();
            doc.Brushes.Add(brush);
            var entity = new VmapEntity { ClassName = type };
            entity.BrushIds.Add(brush.Id);
            foreach (var (k, v) in fields) entity.Fields[k] = v;
            doc.Entities.Add(entity);
            return doc.Brushes.Count - 1;
        }
        int race = Wall("func_wall", ("gametypefilter", "+rc")), always = Wall("func_wall"), door = Wall("func_door"), trigger = Wall("trigger_push");
        var parts = new DecorEntityBrushes(doc);
        Assert.True(parts.Absent(doc.Brushes[race]));
        Assert.False(parts.Absent(doc.Brushes[always]) || parts.Detached(doc.Brushes[always]));
        Assert.True(!parts.Absent(doc.Brushes[door]) && parts.Detached(doc.Brushes[door]));
        Assert.True(parts.Absent(doc.Brushes[trigger]));
    }

    [Fact]
    public void EveryThemeCrownsItsWallsWithACorniceAndNotOnlyWithPipes()
    {
        string[] service = ["pipe_single", "pipe_twin", "cable_bundle"];
        var packs = DecorThemeCatalog.LoadFromDirectories([Path.Combine(TestPaths.RepoRoot, "data", "decor", "themes")]).Packs.Where(p => p.Id != "none").ToArray();
        Assert.Equal(40, packs.Length);
        Assert.All(packs, p =>
        {
            var heads = p.KitRules.Where(r => r.TargetClass == DecorTargetClass.WallHead && DecorKitGeometry.SweepProfileIds.Contains(r.ProfileOrModuleId)).Select(r => r.ProfileOrModuleId).ToArray();
            Assert.True(heads.Except(service).Any(), $"{p.Id}: {string.Join(", ", heads)}");
            Assert.True(p.Districts.Count >= 3, $"{p.Id}: {p.Districts.Count} districts");
            Assert.True(p.Districts.Select(d => d.Paving).Distinct().Count() > 1, $"{p.Id}: one floor for all districts");
        });
    }
}
