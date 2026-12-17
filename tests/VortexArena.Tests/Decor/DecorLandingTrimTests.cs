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
    public void FinalRageVortexSillsTurnBothCornersAndUpperCopingCrossesTheCompoundSlope()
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
        DecorSolvedPiece Piece(int wall, string kind, int? index = null) =>
            Assert.Single(solved.Pieces, p => p.PieceId.Contains($":wallrun:{wall}:{kind}:") &&
                (!index.HasValue || p.PieceId.EndsWith($":{index}")));
        void Joined(params DecorSolvedPiece[] chain)
        {
            foreach (var (a, b) in chain.Zip(chain.Skip(1)))
            {
                Assert.Equal(a.Mesh.MaterialName, b.Mesh.MaterialName);
                var common = a.Mesh.Vertices.Zip(a.Mesh.Uvs).Intersect(b.Mesh.Vertices.Zip(b.Mesh.Uvs));
                Assert.True(common.Select(v => v.First).Distinct().Count() >= 8, $"Gap at {a.PieceId} and {b.PieceId}");
            }
        }
        var left = Piece(396, "landing");
        var right = Piece(397, "landing");
        Assert.Equal(288, left.BoundsMin.Z, 2);
        Assert.Equal(302, right.BoundsMax.Z, 2);
        Joined(Piece(154, "landing"), Piece(395, "foot", 0), left, Piece(399, "foot", 1), Piece(398, "foot"));
        Joined(Piece(395, "foot", 1), right, Piece(399, "foot", 0), Piece(400, "foot"));
        Joined(Piece(395, "head"), Piece(395, "ramp"), Piece(395, "ledge"));

        // The atrium has a concave and a convex bend. Its deck and soffit
        // belong to different rooms, on different courses of the same wall.
        DecorSolvedPiece[] Round(int patch, string kind)
        {
            var arc = solved.Pieces.Where(p => p.PieceId.Contains($":patch:{patch}:{kind}:"))
                .OrderBy(p => p.PieceId, StringComparer.Ordinal).ToArray();
            Assert.Equal(VmapGeometryBuilder.DefaultPatchSubdivisions, arc.Length);
            return arc;
        }
        Joined([Piece(114, "inlay_head"), .. Round(38, "inlay_head"), Piece(130, "inlay_head"),
            .. Round(46, "inlay_head"), Piece(164, "inlay_ledge"), Piece(164, "inlay_ramp"),
            Piece(164, "inlay_head"), .. Round(97, "inlay_head"), Piece(218, "inlay_head"),
            .. Round(90, "inlay_head"), Piece(217, "inlay_ledge"), Piece(217, "inlay_ramp")]);
        Joined([Piece(114, "head"), .. Round(38, "head"), Piece(130, "head"), .. Round(46, "head"),
            Piece(164, "ledge"), Piece(164, "ramp"), Piece(164, "head")]);
        Joined([Piece(114, "soffit"), .. Round(38, "foot"), Piece(130, "soffit"),
            .. Round(46, "foot"), Piece(2399, "soffit"), .. Round(96, "foot"), Piece(2395, "foot"),
            .. Round(89, "foot"), Piece(2393, "foot")]);
        Joined([Piece(171, "inlay_head"), .. Round(132, "inlay_head"), Piece(173, "inlay_ledge")]);
        Joined([Piece(2400, "soffit"), .. Round(131, "foot"), Piece(2401, "soffit")]);
        // A 32-unit return either side of this broad turn is too short to
        // fund on its own. It completes a much longer rim around the stairs.
        Joined([Piece(953, "ledge"), Piece(954, "head"), .. Round(22, "head"),
            Piece(1850, "head"), Piece(956, "head")]);
        Joined([Piece(953, "inlay_ledge"), Piece(954, "inlay_head"), .. Round(22, "inlay_head"),
            Piece(1850, "inlay_head"), Piece(956, "inlay_head")]);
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
        foreach (var p in Round(97, "inlay_head").Concat(Round(90, "inlay_head")))
        {
            Assert.True(p.Mesh.ValidateGeometry(out var error), error);
            Assert.InRange(p.BoundsMin.Z, 192.01f, 192.05f);
            Assert.InRange(p.BoundsMax.Z, 192.75f, 193);
            Assert.Contains(p.Mesh.Normals, n => n.Z > .99f);
        }

        // Both bevelled frames stay outside the actual cross-section of the
        // corridor, including its narrowing walls and the shallow roof slopes.
        foreach (int wall in new[] { 395, 399 })
        {
            var frame = Piece(wall, "portal");
            Assert.Equal(DecorTargetClass.Doorway, frame.TargetClass);
            Assert.Equal(SurfaceRole.DoorFrame, frame.MaterialRole);
            Assert.Equal(new Vector3(96,98,20),frame.PortalReveal);
            Assert.True(frame.Mesh.ValidateGeometry(out var error), error);
            Assert.Equal(left.BoundsMax.Z, frame.BoundsMin.Z, 2);
            Assert.InRange(frame.BoundsMax.Z, 405, 417);
            Assert.All(frame.Mesh.Vertices, v =>
            {
                Assert.InRange(Math.Abs(v.Y - (wall == 395 ? 448 : 672)), 0, 8);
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
        var landing = solved.Surfaces.Single(s => s.SurfaceRunId == 34);
        Assert.DoesNotContain(DecorSkinBatcher.Build(doc, [landing]).SelectMany(b => b.Skin.SurfaceAttributes),
            p => p.W == 0 && p.X >= .75f);
        doc.Decor.Recipe.PieceOverrides.Add(new() { PieceId = Piece(395, "portal").PieceId, Removed = true });
        doc.Decor.Recipe.PieceOverrides.Add(new() { PieceId = Piece(218, "inlay_head").PieceId, Removed = true });
        doc.Decor.Recipe.PaintedMasks.Add(new() { Channel = "clear", Center = new(-392,672,311), Radius = 24, Strength = 1 });

        // The third arch has an unobstructed centre ray. A player-only clip
        // just inside one shoulder must still disqualify the route.
        string third = Piece(444, "portal").PieceId;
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
        Assert.DoesNotContain(changed.Pieces, p => p.PieceId.Contains(":wallrun:218:inlay_head:") ||
            p.PieceId.Contains(":patch:97:inlay_head:") || p.PieceId.Contains(":patch:90:inlay_head:"));
        Assert.Contains(changed.Pieces, p => p.PieceId.Contains(":patch:97:head:"));
        Assert.DoesNotContain(changed.Pieces, p => p.PieceId.Contains(":wallrun:395:portal:") ||
            p.PieceId.Contains(":wallrun:399:portal:") || p.PieceId == third);
    }
}
