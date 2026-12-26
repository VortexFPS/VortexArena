using System.Numerics;
using VortexArena.Decor;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests.Decor;

public sealed class DecorLandingTrimTests
{
    [Fact]
    public void RaisedFloorContactsMergeTilesAndStopAtMissingBackingOrFloor()
    {
        Vector3[] Panel(float a, float b) => [new(a,0,0), new(b,0,0), new(b,0,256), new(a,0,256)];
        var wall = new InterpretedSurfaceRun
        {
            Class = SurfaceClass.Wall, Normal = Vector3.UnitY, SpanLength = 512, Height = 256,
            BoundsMax = new(512,0,256), FootEnd = new(512,0,0), HeadStart = new(0,0,256),
            HeadEnd = new(512,0,256), Polygons = [Panel(0,288), Panel(352,512)]
        };
        Vector3[] Tile(float a, float b, float depth = 80) =>
            [new(a,0,96), new(b,0,96), new(b,depth,96), new(a,depth,96)];
        var floor = new InterpretedSurfaceRun
        {
            Class = SurfaceClass.Floor, Normal = Vector3.UnitZ, BoundsMin = new(0,-80,96), BoundsMax = new(480,80,96),
            Polygons = [Tile(0,64), Tile(64,128), Tile(128,192,-80), Tile(192,480)]
        };
        var strips = DecorWallLayout.LandingStrips(wall, [floor], 14).ToArray();
        Assert.Equal(3, strips.Length);
        Assert.Equal((new Vector3(0,0,96), new Vector3(128,0,96)), strips[0]);
        Assert.Equal((new Vector3(192,0,96), new Vector3(288,0,96)), strips[1]);
        Assert.Equal((new Vector3(352,0,96), new Vector3(480,0,96)), strips[2]);

        // At the underside the supporting face runs behind the fascia.
        // A ceiling projecting into the room must not extend its band.
        Vector3[] Soffit(float a, float b, float depth) =>
            Tile(a,b,depth).Select(p => p with { Z = 0 }).ToArray();
        var ceiling = new InterpretedSurfaceRun
        {
            Class = SurfaceClass.Ceiling, Normal = -Vector3.UnitZ, BoundsMin = new(0,-80,0),
            BoundsMax = new(512,80,0), Polygons = [Soffit(0,64,-80), Soffit(64,192,-80), Soffit(192,512,80)]
        };
        var underside = Assert.Single(DecorWallLayout.LandingStrips(wall, [ceiling], 14, true, underside: true));
        Assert.Equal((Vector3.Zero, new Vector3(192,0,0)), underside);
        Assert.Empty(DecorWallLayout.LandingStrips(wall, [ceiling], 14, true));
    }

    [Fact]
    public void FinalRageTrimRunsOnAroundCornersRoundsAndStairs()
    {
        string path = Path.Combine(TestPaths.Data, "maps", "finalrage.pk3");
        if (!File.Exists(path)) return;
        using var archive = System.IO.Compression.ZipFile.OpenRead(path);
        using var stream = archive.GetEntry("maps/finalrage.bsp")!.Open();
        using var data = new MemoryStream();
        stream.CopyTo(data);
        var doc = BspToVmap.Import(BspReader.Read(data.ToArray()), "finalrage");
        var map = MapInterpreter.Interpret(doc);
        var catalog = DecorThemeCatalog.LoadFromDirectories([Path.Combine(TestPaths.RepoRoot, "data", "decor", "themes")]);
        var theme = catalog.Packs.Single(t => t.Id == "dojo");
        DecorReviewSettings.Configure(doc, theme);
        var solved = DecorSolver.Solve(doc, map, theme);
        Assert.True(solved.Fairness.Passed);
        // Two narrow pieces of solid wall aligned with the rear stair were
        // mistaken for freestanding posts. Their caps floated in the soffit.
        Assert.DoesNotContain(solved.Pieces,p => p.ProfileOrModuleId == "pillar_plinth_cap" &&
            (p.AnchorKey.Contains(":pillar:12:") || p.AnchorKey.Contains(":pillar:13:")));
        // Where a moulding ends, it meets the next one, a frame or a solid wall. It never stops on an open face.
        var ends = DecorTrimAudit.Measure(solved, new DecorFieldSampler(doc, map));
        Assert.True(ends.Count > 1500, $"Only {ends.Count} ends");
        Assert.DoesNotContain(ends, e => e.Kind == DecorTrimEnd.Dead);
        Assert.InRange(ends.Count(e => e.Kind is DecorTrimEnd.Mismatched or DecorTrimEnd.Corner or DecorTrimEnd.Step), 0, 8);
        Assert.InRange(ends.Count(e => e.Kind == DecorTrimEnd.Interrupted), 0, ends.Count / 50);

        // The rounds of the atrium and the sills on both sides of the Vortex carry a closed chain of short lengths.
        foreach (var arc in solved.Pieces.Where(p => p.PieceId.Contains(":patch:") && p.Trim != null)
            .GroupBy(p => string.Join(':', p.PieceId.Split(':').Take(5))))
        {
            var chain = arc.OrderBy(p => p.PieceId, StringComparer.Ordinal).ToArray();
            foreach (var p in chain) Assert.True(p.Mesh.ValidateGeometry(out var error), $"{p.PieceId} {error}");
        }
        var rails = solved.Pieces.Where(p => p.PieceId.Contains(":stair:37:")).ToArray();
        Assert.Equal(2, rails.Length);
        foreach (var rail in rails)
        {
            Assert.Equal(512, rail.BoundsMin.X, 2);
            Assert.Equal(576, rail.BoundsMax.X, 2);
            // On this flight the stone stringer runs from (576,256) to
            // (512,288) in XZ. The lower bevel seats just into that plane.
            float Gap(Vector3 v) => v.Z - (256 + (576 - v.X) * .5f);
            Assert.InRange(rail.Mesh.Vertices.Min(Gap), -.2f, 0);
            Assert.InRange(rail.Mesh.Vertices.Max(Gap), 5, 6);
        }
        // Both bevelled frames stay outside the actual cross-section of the
        // corridor, including its narrowing walls and the shallow roof slopes.
        var frames = solved.Pieces.Where(p => p.PieceId.Contains(":portal:")).OrderBy(p => p.PieceId, StringComparer.Ordinal).ToArray();
        Assert.Equal(3, frames.Length);
        foreach (float y in new[] { 448f, 672f })
        {
            var frame = Assert.Single(frames, p => Math.Abs(p.AnchorPos.Y - y) < 1);
            Assert.Equal(DecorTargetClass.Doorway, frame.TargetClass);
            Assert.Equal(SurfaceRole.DoorFrame, frame.MaterialRole);
            Assert.Equal(new Vector3(96,98,20),frame.PortalReveal);
            Assert.True(frame.Mesh.ValidateGeometry(out var error), error);
            Assert.Equal(302, frame.BoundsMin.Z, 2);
            Assert.InRange(frame.BoundsMax.Z, 405, 417);
            Assert.All(frame.Mesh.Vertices, v =>
            {
                Assert.InRange(Math.Abs(v.Y - y), 0, 8);
                float x = Math.Abs(v.X + 288);
                Assert.True(v.Z >= 400 || x >= 96 || x + (v.Z-320) * .25f >= 96 ||
                    x + (v.Z-384) * 4 >= 80, $"Intruding frame at {v}");
            });
        }

        Assert.True(DecorCacheCodec.TryDecode(DecorCacheCodec.Encode(solved),out var loaded,out var reason),reason);
        foreach (var p in solved.Pieces.Where(p=>p.PortalReveal.Z>0))
            Assert.Equal(p.PortalReveal, loaded!.Pieces.Single(q=>q.PieceId==p.PieceId).PortalReveal);
        // The two straight markers and the rotated one are built from the
        // same tapered housing and a slanted light. Keep the lens coordinates
        // normalized even when an original winding has extra bevel planes.
        foreach (int id in new[] { 15956, 15650, 16210 })
        {
            var brush = doc.Brushes.Single(b => b.Id == id);
            int lens = brush.Faces.FindIndex(f => f.Material.EndsWith("/light-metal_light08a", StringComparison.Ordinal));
            Assert.InRange(lens, 0, brush.Faces.Count - 1);
            var surfaces = loaded!.Surfaces.Where(s => s.SourceFaces.Count == 1 &&
                s.SourceFaces[0].BrushId == id).ToArray();
            var skins = DecorSkinBatcher.Build(doc,surfaces).ToArray();
            var front = Assert.Single(skins.Where(b => b.Runs.Any(r => r.SourceFaces[0].FaceIndex == lens)));
            var coords = front.Skin.SurfaceAttributes.Where(p => p.X == (int)DecorSupport.GuideLens / 8f).ToArray();
            Assert.True(coords.Length >= 4);
            Assert.Equal(0f, coords.Min(p => p.Y), 3);
            Assert.Equal(1f, coords.Max(p => p.Y), 3);
            Assert.Equal(0f, coords.Min(p => p.Z), 3);
            Assert.Equal(1f, coords.Max(p => p.Z), 3);
            var tags = skins.SelectMany(b => b.Skin.SurfaceAttributes).ToArray();
            Assert.Contains(tags, p => p.X == (int)DecorSupport.GuideHousing / 8f);
            Assert.All(tags, p => Assert.True(p.X >= .75f && p.W < .5f));
        }
        doc.Decor.Recipe.PieceOverrides.Add(new() { PieceId = frames.Single(p => Math.Abs(p.AnchorPos.Y - 448) < 1).PieceId, Removed = true });
        doc.Decor.Recipe.PaintedMasks.Add(new() { Channel = "clear", Center = new(-392,672,311), Radius = 24, Strength = 1 });

        // The third arch has an unobstructed centre ray. A player-only clip
        // just inside one shoulder must still disqualify the route.
        string third = frames.Single(p => p.AnchorPos.X > 400).PieceId;
        var clip = new VmapBrush { Id = doc.NextBrushId(), ContentFlags = 0x10000 };
        foreach (var axis in new[] { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ })
        foreach (var normal in new[] { axis, -axis })
            clip.Faces.Add(new VmapFace
            {
                Plane = new(normal, Vector3.Dot(normal, new(426,44,432)) + 3),
                Material = "textures/common/playerclip", Projection = VmapTexProjection.AxialFor(normal),
                ContentFlags = clip.ContentFlags,
            });
        clip.IsToolBrush = clip.ClassifyToolBrush();
        doc.Brushes.Add(clip);
        var changed = DecorSolver.Solve(doc, map, theme);
        Assert.DoesNotContain(changed.Pieces, p => frames.Any(f => f.PieceId == p.PieceId));
        Assert.Contains(frames, f => f.PieceId == third);
    }

    [Fact]
    public void CurvesJoinTheWallsTheyRunInto()
    {
        string path = Path.Combine(TestPaths.Data, "maps", "courtfun.pk3");
        if (!File.Exists(path)) return;
        using var archive = System.IO.Compression.ZipFile.OpenRead(path);
        using var source = archive.GetEntry("maps/courtfun.bsp")!.Open();
        using var bytes = new MemoryStream();
        source.CopyTo(bytes);
        var doc = BspToVmap.Import(BspReader.Read(bytes.ToArray()), "courtfun");
        var lines = new DecorFieldSampler(doc, MapInterpreter.Interpret(doc)).TrimLines;
        // The straight wall used to run on behind the end of the round before the two were joined.
        var joint = new Vector3(-512, 1472, 64);
        Assert.Contains(lines, l => l.Patch > 0 && Vector3.Distance(l.B, joint) < 1 && l.Next is { Patch: 0 }
            || l.Patch > 0 && Vector3.Distance(l.A, joint) < 1 && l.Prev is { Patch: 0 });
        // A crack in a floor is not the underside of the wall above it.
        Assert.DoesNotContain(lines, l => l is { Edge: TrimEdge.Underside, Length: <= 8, Prev.Edge: TrimEdge.Floor, Next.Edge: TrimEdge.Floor });
    }
}
