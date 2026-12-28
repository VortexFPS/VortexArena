using System.Numerics;
using System.Reflection;
using System.Text.Json;
using VortexArena.Common.Framework;
using VortexArena.Common.MapCameras;
using VortexArena.Common.Math;
using VortexArena.Common.Menu;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.MapCameras;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vfs;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// The fixed cameras of a map (docs/MAP-MEDIA-PIPELINE.md): their file, the solver that finds them, the director that
/// shows them behind the join menu, and the geometry of the captured minimap.
/// </summary>
public sealed class MapCameraTests
{
    private const float Wide = 16f / 9f;
    private static readonly Func<Vector3, Vector3, bool> Clear = (_, _) => true;
    private static readonly LobbyActor[] Nobody = [];

    private static MapCameraPoint Camera(string id, Vector3 origin, float yaw = 0f, float weight = 1f, bool hero = false) =>
        new() { Id = id, Label = id, Origin = origin, Angles = new Vector3(0f, yaw, 0f), ActionWeight = weight, IsHeroPreview = hero };

    private static LobbyActor At(float x, float y, float z = 0f, float speed = 0f) => new(new Vector3(x, y, z), new Vector3(speed, 0f, 0f));

    private static string NewFolder() => Directory.CreateTempSubdirectory("vx-map-cameras-").FullName;

    // ---- the file ----

    [Fact]
    public void Catalog_ReadsBackWhatItWrote()
    {
        var catalog = new MapCameraCatalog("arena", [
            new MapCameraPoint
            {
                Id = "mega", Label = "The \"mega\" é", Origin = new Vector3(12.5f, -300.1f, 64f), Angles = new Vector3(20f, -135.5f, 3f),
                Fov = 75f, ActionWeight = 2.25f, IsHeroPreview = true, Tags = ["mega", "jumppad"],
            },
            Camera("mid", new Vector3(1f, 2f, 3f)),
        ], generated: true);

        MapCameraCatalog back = MapCameraCatalog.Parse("arena", catalog.ToJson())!;

        Assert.True(back.Generated);
        Assert.Equal(2, back.Cameras.Count);
        MapCameraPoint mega = back.Cameras[0];
        Assert.Equal(catalog.Cameras[0] with { Tags = mega.Tags }, mega);
        Assert.Equal(new[] { "mega", "jumppad" }, mega.Tags);
        Assert.Null(back.Cameras[1].Fov);
        Assert.Same(mega, back.Hero);
        Assert.Equal(catalog.ToJson(), back.ToJson());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"cameras\": 3}")]
    public void Catalog_BadFileIsNoCatalog(string? text) => Assert.Null(MapCameraCatalog.Parse("arena", text));

    [Fact]
    public void Catalog_LeavesOutCamerasThatMakeNoSense()
    {
        MapCameraCatalog catalog = MapCameraCatalog.Parse("arena", """
            { "cameras": [
              { "id": "no-place" },
              { "id": "short", "origin": [1, 2] },
              { "id": "upside-down", "origin": [0, 0, 0], "angles": [0, 0, 180] },
              { "id": "", "origin": [0, 0, 0] },
              7,
              { "id": "good", "origin": [1, 2, 3], }, // edited by hand
            ] }
            """)!;
        MapCameraPoint good = Assert.Single(catalog.Cameras);
        Assert.Equal("good", good.Id);
        Assert.Equal(1f, good.ActionWeight);
        Assert.False(catalog.Generated);
    }

    [Fact]
    public void Catalog_SaveNamesMovesAndMarks()
    {
        var catalog = new MapCameraCatalog("arena", generated: true);
        MapCameraPoint first = catalog.Save("", new Vector3(1.234f, 0f, 0f), new Vector3(-350f, 540f, 7f));
        Assert.Equal("camera-1", first.Id);
        Assert.True(first.IsHeroPreview);   // the only one
        Assert.False(catalog.Generated);
        Assert.Equal(1.2f, first.Origin.X, 3);
        Assert.Equal(10f, first.Angles.X, 3);
        Assert.Equal(180f, MathF.Abs(first.Angles.Y), 3);
        Assert.Equal(0f, first.Angles.Z);

        Assert.Equal("camera-2", catalog.Save(" ", Vector3.One, Vector3.Zero).Id);
        catalog.Save("Mega armor!", Vector3.One, Vector3.Zero, hero: true);
        Assert.Equal("mega-armor", catalog.Hero!.Id);
        Assert.Single(catalog.Cameras, c => c.IsHeroPreview);

        MapCameraPoint moved = catalog.Save("mega ARMOR", new Vector3(9f, 9f, 9f), Vector3.Zero);
        Assert.Equal(3, catalog.Cameras.Count);
        Assert.Equal(new Vector3(9f, 9f, 9f), moved.Origin);
        Assert.True(moved.IsHeroPreview);
    }

    [Fact]
    public void Catalog_PlayersFileStandsBeforeTheShippedOne()
    {
        string root = NewFolder();
        try
        {
            string shipped = new MapCameraCatalog("arena", [Camera("shipped", Vector3.Zero)]).ToJson();
            string? Read(string path) => path == "maps/cameras/arena.json" ? shipped : null;

            Assert.Equal("shipped", MapCameraCatalog.Load("arena", root, Read)!.Cameras[0].Id);
            Assert.Null(MapCameraCatalog.Load("other", root, Read));

            string file = new MapCameraCatalog("arena", [Camera("mine", Vector3.Zero)]).WriteTo(root);
            Assert.Equal(Path.Combine(root, "maps", "cameras", "arena.json"), file);
            Assert.Equal("mine", MapCameraCatalog.Load("arena", root, Read)!.Cameras[0].Id);

            File.WriteAllText(file, "{ broken");
            Assert.Equal("shipped", MapCameraCatalog.Load("arena", root, Read)!.Cameras[0].Id);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("..")]
    [InlineData("")]
    public void Catalog_MapNameCannotLeaveTheFolder(string map)
    {
        Assert.Null(MapCameraCatalog.FileFor(map));
        Assert.Throws<ArgumentException>(() => new MapCameraCatalog(map).WriteTo(Path.GetTempPath()));
    }

    // ---- which camera ----

    [Fact]
    public void Score_ActionInThePictureCounts()
    {
        MapCameraPoint camera = Camera("a", Vector3.Zero);
        float Of(params LobbyActor[] actors) => LobbyCameraDirector.ScoreViewpoint(camera, actors, Clear, Wide);

        float empty = Of();
        Assert.Equal(empty, Of(At(-500f, 0f)), 4);            // behind it
        Assert.Equal(empty, Of(At(100f, 500f)), 4);           // beside it
        Assert.Equal(empty, Of(At(9000f, 0f)), 4);            // too far to be seen
        Assert.Equal(empty, LobbyCameraDirector.ScoreViewpoint(camera, [At(500f, 0f)], (_, _) => false, Wide), 4);   // behind a wall
        Assert.True(Of(At(500f, 0f)) > empty + 0.5f);
        Assert.True(Of(At(500f, 0f)) > Of(At(3000f, 0f)));                       // near
        Assert.True(Of(At(500f, 0f)) > Of(At(500f, 400f)));                      // in the middle
        Assert.True(Of(At(500f, 0f, speed: 400f)) > Of(At(500f, 0f)));           // moving
        Assert.True(Of(At(600f, 0f), At(600f, 100f)) > Of(At(600f, 0f), At(3000f, 100f)));   // fighting
    }

    [Fact]
    public void Score_WeightDecidesOnlyAnEmptyMap()
    {
        MapCameraPoint dull = Camera("dull", Vector3.Zero, weight: 0f), busy = Camera("busy", Vector3.Zero, yaw: 180f, weight: 3f);
        Assert.True(LobbyCameraDirector.ScoreViewpoint(busy, Nobody, Clear, Wide) > LobbyCameraDirector.ScoreViewpoint(dull, Nobody, Clear, Wide));
        LobbyActor[] one = [At(500f, 0f)];
        Assert.True(LobbyCameraDirector.ScoreViewpoint(dull, one, Clear, Wide) > LobbyCameraDirector.ScoreViewpoint(busy, one, Clear, Wide));
    }

    // ---- the director ----

    private static LobbyCameraDirector Director(params MapCameraPoint[] cameras)
    {
        var director = new LobbyCameraDirector();
        director.SetCameras(cameras);
        return director;
    }

    /// <summary>The cameras in the order they came on.</summary>
    private static List<string> Watch(LobbyCameraDirector director, float seconds, params LobbyActor[] actors)
    {
        var shown = new List<string>();
        for (float t = 0f; t < seconds; t += 0.05f)
        {
            if (shown.Count == 0 || shown[^1] != director.Current!.Id) shown.Add(director.Current!.Id);
            director.Update(0.05f, actors, Clear, Wide);
        }
        return shown;
    }

    [Fact]
    public void Director_BeginsWithThePreviewShotAndVisitsAll()
    {
        LobbyCameraDirector director = Director(Camera("a", Vector3.Zero), Camera("b", new(9000f, 0f, 0f), hero: true), Camera("c", new(0f, 9000f, 0f)));
        director.Enter(null, Nobody, Clear, Wide);
        Assert.Equal(1f, director.Fade);   // comes up from black

        List<string> shown = Watch(director, 14f * 6f + 1f);
        Assert.Equal("b", shown[0]);
        Assert.Equal(3, shown.Take(3).Distinct().Count());
        Assert.InRange(shown.Count, 6, 7);   // one every 14 seconds, and never the same one twice running
    }

    [Fact]
    public void Director_GoesWhereTheActionIs()
    {
        LobbyCameraDirector director = Director(Camera("start", new(0f, 0f, 5000f), hero: true), Camera("quiet", new(0f, 0f, 9000f), weight: 3f), Camera("busy", Vector3.Zero));
        director.Enter(null, Nobody, Clear, Wide);
        Assert.Equal(new[] { "start", "busy" }, Watch(director, 20f, At(600f, 0f), At(700f, 80f)));
    }

    [Fact]
    public void Director_ZeroIntervalKeepsTheCamera()
    {
        LobbyCameraDirector director = Director(Camera("a", Vector3.Zero), Camera("b", new(9000f, 0f, 0f)));
        director.Interval = 0f;
        director.Enter(null, Nobody, Clear, Wide);
        Assert.Single(Watch(director, 120f));
        Assert.Equal(0f, director.Fade);
    }

    [Fact]
    public void Director_ChangesOnlyInTheDark()
    {
        LobbyCameraDirector director = Director(Camera("a", Vector3.Zero), Camera("b", new(9000f, 0f, 0f)));
        director.Interval = 4f;
        director.Enter(null, Nobody, Clear, Wide);
        Vector3 eye = director.Eye;
        int cuts = 0;
        for (int i = 0; i < 60 * 20; i++)
        {
            director.Update(1f / 60f, Nobody, Clear, Wide);
            if (Vector3.Distance(eye, director.Eye) > 5f)
            {
                cuts++;
                Assert.Equal(1f, director.Fade);
            }
            eye = director.Eye;
        }
        Assert.InRange(cuts, 4, 5);
    }

    [Fact]
    public void Director_DriftStaysInTheRoomTheSolverLeft()
    {
        MapCameraPoint camera = Camera("a", new(100f, 200f, 300f));
        LobbyCameraDirector open = Director(camera), walled = Director(camera);
        open.Enter(null, Nobody, Clear, Wide);
        walled.Enter(null, Nobody, (_, _) => false, Wide);
        float far = 0f;
        for (int i = 0; i < 2000; i++)
        {
            open.Update(0.05f, Nobody, Clear, Wide);
            walled.Update(0.05f, Nobody, Clear, Wide);
            far = MathF.Max(far, Vector3.Distance(open.Eye, camera.Origin));
            Assert.Equal(camera.Origin, walled.Eye);
        }
        Assert.InRange(far, 10f, MapCameraGenerator.Clearance);
    }

    [Fact]
    public void Director_MovementKeysHandTheViewOverUntilTheNextReturn()
    {
        LobbyCameraDirector director = Director(Camera("a", Vector3.Zero));
        director.Enter(null, Nobody, Clear, Wide);
        director.Release();
        Assert.False(director.Active);
        Assert.True(director.Released);
        Assert.Equal(0f, director.Fade);
        director.Enter(null, Nobody, Clear, Wide);
        Assert.False(director.Active);      // still flying

        director.Leave();                   // joined, or watched somebody
        director.Enter(null, Nobody, Clear, Wide);
        Assert.True(director.Active);
    }

    [Fact]
    public void Director_FliesFromAPlayerNearbyAndFadesFromOneFarAway()
    {
        var player = (Eye: new Vector3(600f, 0f, 0f), Angles: new Vector3(0f, 170f, 0f));
        LobbyCameraDirector near = Director(Camera("a", Vector3.Zero, yaw: -170f));
        near.Enter(player, Nobody, Clear, Wide);
        Assert.Equal(player.Eye, near.Eye);
        for (float t = 0f; t < LobbyCameraDirector.GlideTime + 0.1f; t += 0.02f)
        {
            Vector3 before = near.Eye;
            near.Update(0.02f, Nobody, Clear, Wide);
            Assert.Equal(0f, near.Fade);
            Assert.True(Vector3.Distance(before, near.Eye) < 25f);
            Assert.True(MathF.Abs(MathF.IEEERemainder(near.Angles.Y - 180f, 360f)) < 11f);   // the short way round
        }
        Assert.True(near.Eye.Length() < 10f);

        LobbyCameraDirector far = Director(Camera("a", new(9000f, 0f, 0f)));
        far.Enter(player, Nobody, Clear, Wide);
        far.Update(LobbyCameraDirector.FadeTime * 0.5f, Nobody, Clear, Wide);
        Assert.Equal(player.Eye, far.Eye);
        Assert.InRange(far.Fade, 0.4f, 0.6f);
        far.Update(LobbyCameraDirector.FadeTime, Nobody, Clear, Wide);
        Assert.Equal(1f, far.Fade);
        Assert.Equal(9000f, far.Eye.X, 1);
    }

    [Fact]
    public void Director_WithoutCamerasDoesNothing()
    {
        LobbyCameraDirector director = Director();
        director.Enter(null, Nobody, Clear, Wide);
        director.Update(1f, Nobody, Clear, Wide);
        Assert.False(director.Active);
        Assert.Null(director.Following());
    }

    [Fact]
    public void Director_AuthorGoesThroughTheListInOrder()
    {
        LobbyCameraDirector director = Director(Camera("a", Vector3.Zero), Camera("b", Vector3.One), Camera("c", Vector3.UnitX));
        var order = new List<string>();
        for (int i = 0; i < 4; i++)
        {
            director.Cut(director.Following()!);
            order.Add(director.Current!.Id);
        }
        Assert.Equal(new[] { "a", "b", "c", "a" }, order);
    }

    // ---- the minimap's geometry ----

    [Fact]
    public void Projection_NorthIsUpAndEastIsRight()
    {
        MinimapProjection p = MinimapProjection.Fit("arena", new(-1000f, -500f, 0f), new(1000f, 500f, 200f), 0f, tilt: 0f);
        Assert.Equal(2160f, p.OrthoSize);
        Near(new(0.5f, 0.5f), p.WorldToUv(new(0f, 0f, 123f)));
        Near(new(0.5f + 1000f / 2160f, 0.5f), p.WorldToUv(new(1000f, 0f, 0f)));
        Near(new(0.5f, 0.5f - 500f / 2160f), p.WorldToUv(new(0f, 500f, 0f)));
        Assert.Equal(0f, p.NorthShift(500f));
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(15f)]
    [InlineData(35f)]
    public void Projection_HoldsTheWholeBoxAndGoesBothWays(float tilt)
    {
        Vector3 mins = new(-3000f, 100f, -900f), maxs = new(-500f, 2300f, 1500f);
        MinimapProjection p = MinimapProjection.Fit("arena", mins, maxs, 64f, tilt);
        Assert.True(p.IsValid);
        for (int i = 0; i < 8; i++)
        {
            var corner = new Vector3((i & 1) == 0 ? mins.X : maxs.X, (i & 2) == 0 ? mins.Y : maxs.Y, (i & 4) == 0 ? mins.Z : maxs.Z);
            Vector2 uv = p.WorldToUv(corner);
            Assert.InRange(uv.X, 0f, 1f);
            Assert.InRange(uv.Y, 0f, 1f);
            Assert.True(Vector3.Distance(corner, p.UvToWorld(uv, corner.Z)) < 0.05f);
            Assert.True(Vector3.Dot(corner - p.Eye, p.Forward) > 0f);   // in front of the camera

            // The radar draws a flat map, and moves a marker north instead.
            Near(uv, p.WorldToUv(new Vector3(corner.X, corner.Y + p.NorthShift(corner.Z), p.ReferenceZ)));
        }
        QMath.AngleVectors(p.Angles, out Vector3 forward, out Vector3 right, out Vector3 up);
        Assert.True(Vector3.Distance(forward, p.Forward) < 1e-4f);
        Assert.True(Vector3.Distance(right, Vector3.UnitX) < 1e-4f);
        Assert.True(Vector3.Distance(up, p.Up) < 1e-4f);
    }

    [Fact]
    public void Projection_FileHoldsTheSameSums()
    {
        MinimapProjection p = MinimapProjection.Fit("arena", new(-1234f, 77f, -90f), new(2000f, 2500f, 700f), 32f);
        string json = p.ToJson();
        Assert.Equal(p, MinimapProjection.Parse(json));

        using JsonDocument doc = JsonDocument.Parse(json);
        var at = new Vector4(321f, 1500f, 250f, 1f);
        Vector2 uv = p.WorldToUv(new(at.X, at.Y, at.Z));
        Near(uv, new(Row("u_from_xyz1"), Row("v_from_xyz1")));
        float Row(string name)
        {
            float[] r = doc.RootElement.GetProperty(name).EnumerateArray().Select(e => e.GetSingle()).ToArray();
            return Vector4.Dot(new Vector4(r[0], r[1], r[2], r[3]), at);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("nonsense")]
    public void Projection_BadFileIsNone(string text) => Assert.Null(MinimapProjection.Parse(text));

    [Fact]
    public void Projection_FileWithAnImpossibleSizeIsNone() =>
        Assert.Null(MinimapProjection.Parse((MinimapProjection.Fit("a", Vector3.Zero, Vector3.One * 100f, 0f) with { OrthoSize = 0f }).ToJson()));

    private static void Near(Vector2 expected, Vector2 actual) =>
        Assert.True(Vector2.Distance(expected, actual) < 2e-4f, $"expected {expected}, got {actual}");

    [Fact]
    public void Brighten_LiftsADarkPictureAndLeavesABrightOne()
    {
        byte[] dark = Enumerable.Range(0, 100).SelectMany(_ => new byte[] { 100, 100, 100, 255 }).Concat(new byte[] { 255, 255, 255, 0 }).ToArray();
        Assert.Equal(2.04f, PictureLevels.Brighten(dark), 2);
        Assert.InRange(dark[0], 203, 205);
        Assert.Equal(255, dark[3]);
        Assert.Equal(0, dark[^1]);          // clear stays clear

        byte[] black = [10, 10, 10, 255], bright = [230, 230, 230, 255], clear = [9, 9, 9, 0];
        Assert.Equal(3f, PictureLevels.Brighten(black));
        Assert.Equal(1f, PictureLevels.Brighten(bright));
        Assert.Equal(1f, PictureLevels.Brighten(clear));
        Assert.Equal(230, bright[0]);
    }

    // ---- where pictures are looked for ----

    [Fact]
    public void Previews_WideOnesComeFirst()
    {
        var there = new HashSet<string> { "maps/arena", "levelshots/arena" };
        Assert.Equal("maps/arena", MapPreviewPaths.Preview("arena", there.Contains));
        foreach (string better in new[] { "maps/arena_preview", "maps/previews/arena_preview", "maps/previews/arena" })
        {
            there.Add(better);
            Assert.Equal(better, MapPreviewPaths.Preview("arena", there.Contains));
            Assert.True(MapPreviewPaths.IsWide(better));
            Assert.Equal(better, MapVotePictures.Map("arena", "", there.Contains));
            Assert.Equal("/" + better, new MapInfoBackend(_ => null, p => there.Contains(p.TrimStart('/'))).PreviewImage("arena"));
        }
        Assert.False(MapPreviewPaths.IsWide("maps/arena"));
        Assert.Equal("levelshots/old", MapPreviewPaths.Preview("old", p => p == "levelshots/old"));
        Assert.Equal("maps/none", MapPreviewPaths.Preview("none", _ => false));
        Assert.Equal("", MapPreviewPaths.Preview("", _ => true));
    }

    [Fact]
    public void Previews_AServersOwnPictureFolderStillWins() =>
        Assert.Equal("custom/arena", MapVotePictures.Map("arena", "custom maps", p => p is "custom/arena" or "maps/previews/arena"));

    [Fact]
    public void Previews_AreWhereTheCaptureScriptPutsThem()
    {
        string script = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "tools", "capture-map-media.py"));
        foreach (string folder in new[] { "previews", "minimaps", "cameras" }) Assert.Contains($"\"{folder}\"", script);
        Assert.Contains("maps/minimaps/arena_minimap", MapPreviewPaths.Minimaps("arena"));
        Assert.Contains("maps/previews/arena_preview", MapPreviewPaths.Wide("arena"));
    }

    // ---- real maps ----

    private static BspData? Read(string map)
    {
        using var vfs = new VirtualFileSystem();
        if (TestPaths.HasData && vfs.MountContentRoot(TestPaths.Data) && vfs.Exists($"maps/{map}.bsp"))
            return BspReader.Read(vfs.ReadBytes($"maps/{map}.bsp"));
        Assert.False(File.Exists(Path.Combine(TestPaths.Data, "maps", map + ".pk3")), $"{map}.pk3 is installed, but its map was not found");
        return null;
    }

    [Theory]
    [InlineData("xoylent")]
    [InlineData("space-elevator")]
    public void Solver_FindsClearViewsOfRealMaps(string map)
    {
        if (Read(map) is not { } bsp) return;
        MapSpace space = MapSpace.FromBsp(map, bsp);
        PlayableSpace floor = PlayableSpace.Build(space)!;
        MapCameraCatalog catalog = MapCameraGenerator.Generate(space, floor);

        Assert.True(catalog.Generated);
        Assert.InRange(catalog.Cameras.Count, MapCameraGenerator.MinCameras, MapCameraGenerator.MaxCameras);
        Assert.Single(catalog.Cameras, c => c.IsHeroPreview);
        Assert.Equal(catalog.Cameras.Count, catalog.Cameras.Select(c => c.Id).Distinct().Count());
        foreach (MapCameraPoint c in catalog.Cameras)
        {
            string who = $"{map} {c.Id} at {c.Origin} looking {c.Angles}";
            Assert.True(c.IsValid, who);
            Assert.Equal(0f, c.Angles.Z);
            Assert.InRange(c.Angles.X, -30f, 60f);
            Assert.True(Vector3.Clamp(c.Origin, space.Mins, space.Maxs) == c.Origin, $"{who}: outside the map");
            Assert.True(space.Open(c.Origin, LobbyCameraDirector.DriftSide), $"{who}: too close to a wall");
            MapCameraGenerator.View view = MapCameraGenerator.Examine(space, c);
            Assert.True(view.Middle >= MapCameraGenerator.WallDistance, $"{who}: stares at a wall {view.Middle:0} away");
            Assert.True(view.Interest > 0f, $"{who}: shows nothing of interest");
            Assert.True(view.Near < 0.2f && view.Bare < 0.1f, $"{who}: {view}");
        }
        Assert.Equal(catalog.ToJson(), MapCameraGenerator.Generate(space, floor).ToJson());   // the same every time

        MinimapProjection picture = floor.Minimap(map);
        Assert.True(picture.IsValid);
        foreach (Vector3 p in floor.Floor)
            Assert.True(picture.WorldToUv(p) is { X: > 0f and < 1f, Y: > 0f and < 1f });
        foreach (MapInterest i in space.Interests)
            Assert.True(picture.WorldToUv(i.Position) is { X: > 0f and < 1f, Y: > 0f and < 1f }, $"{map}: {i} is not on the minimap");

        BspData open = RoofSlicer.Slice(bsp, floor);
        Assert.Equal(bsp.Faces.Length, open.Faces.Length);
        int before = Triangles(bsp), after = Triangles(open);
        Assert.InRange(after, before / 5, before - 1);
        foreach (BspFace f in open.Faces)
            Assert.True(f.IndexCount == 0 || f.FirstIndex >= 0 && f.FirstIndex + f.IndexCount <= open.Triangles.Length);

        static int Triangles(BspData b) => b.Faces.Where(f => f.Type is BspFaceType.Flat or BspFaceType.Mesh).Sum(f => f.IndexCount / 3);
    }

    /// <summary>The copy without roofs is written out by hand: a property added to the map later must be in it.</summary>
    [Fact]
    public void WithFaces_CarriesEverythingButVisibility()
    {
        if (Read("xoylent") is not { } bsp) return;
        BspFace[] faces = [bsp.Faces[0]];
        int[] triangles = [0, 1, 2];
        BspData copy = bsp.WithFaces(faces, triangles);
        Assert.Same(faces, copy.Faces);
        Assert.Same(triangles, copy.Triangles);
        foreach (PropertyInfo p in typeof(BspData).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (p.Name is nameof(BspData.Faces) or nameof(BspData.Triangles) or "Vis" || !p.CanWrite) continue;
            Assert.True(Equals(p.GetValue(bsp), p.GetValue(copy)), $"WithFaces drops {p.Name}");
        }
    }

    /// <summary>Cameras in the repository must be usable, and named after their map.</summary>
    [Fact]
    public void ShippedCamerasAreGood()
    {
        string folder = Path.Combine(TestPaths.CorePk3Dir, "maps", "cameras");
        if (!Directory.Exists(folder)) return;
        foreach (string file in Directory.GetFiles(folder, "*.json"))
        {
            string text = File.ReadAllText(file), map = Path.GetFileNameWithoutExtension(file);
            using JsonDocument doc = JsonDocument.Parse(text);
            MapCameraCatalog catalog = MapCameraCatalog.Parse(map, text)!;
            Assert.Equal(map, doc.RootElement.GetProperty("map").GetString());
            Assert.NotEmpty(catalog.Cameras);
            Assert.Equal(doc.RootElement.GetProperty("cameras").GetArrayLength(), catalog.Cameras.Count);
            Assert.Single(catalog.Cameras, c => c.IsHeroPreview);
        }
    }
}
