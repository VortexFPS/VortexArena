#if DEBUG
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using VortexArena.Decor;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vfs;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Loaders;
using VortexArena.Game.Vmap;
using Vec = System.Numerics.Vector3;

namespace VortexArena.Game.Decor;

/// <summary>Offline visual regression scene. Same import, solver, meshes and lighting as Decorate.</summary>
public partial class DecorReview : Node3D
{
    private readonly Camera3D _camera = new() { Near = 2, Far = 32000, Fov = 76 };
    private readonly Godot.Environment _env = new()
    {
        AmbientLightSource = Godot.Environment.AmbientSource.Color,
        AmbientLightColor = new Color(0.65f, 0.7f, 0.8f),
        BackgroundMode = Godot.Environment.BGMode.Color,
        BackgroundColor = new Color(0.05f, 0.07f, 0.1f),
        GlowEnabled = true, GlowIntensity = 0.8f, GlowBloom = 0.05f, GlowHdrThreshold = 1f,
        GlowBlendMode = Godot.Environment.GlowBlendModeEnum.Screen,
    };

    private bool _measure, _reel, _mist, _glint;
    private string _output = "";

    private readonly System.Diagnostics.Stopwatch _shutdown = new();

    public override async void _Ready()
    {
        // The world's own materials are made before the first style is applied.
        WorldTint.EnsureRegistered();
        int result = 0;
        try
        {
            await RunReview();
        }
        catch (Exception e)
        {
            GD.PushError(e.ToString());
            result = 1;
        }
        try
        {
            // Return from the capture task first. Its state machine holds the
            // loader and last map alive for the entire duration of RunReview.
            await ShutdownReview();
        }
        catch (Exception e)
        {
            GD.PushError(e.ToString());
            result = 1;
        }
        GD.Print($"[Review] Finished result={result} cleanupMs={_shutdown.ElapsedMilliseconds}");
        GetTree().Quit(result);
    }

    private async Task RunReview()
    {
        using (var files = new VirtualFileSystem())
        {
            string output = ProjectSettings.GlobalizePath("res://screenshots");
            // Keep one round of captures from overwriting the round it is compared with.
            if (OS.GetCmdlineUserArgs().FirstOrDefault(a => a.StartsWith("out=")) is { } folder)
                output = Path.Combine(output, Path.GetFileName(folder["out=".Length..]));
            Directory.CreateDirectory(output);
            _output = output;
            AddChild(_camera);
            AddChild(new WorldEnvironment { Environment = _env });
            var sun = new DirectionalLight3D { RotationDegrees = new Vector3(-55, -35, 0) };
            AddChild(sun);
            string[] args = OS.GetCmdlineUserArgs();
            _mist = args.Contains("mist") && EnhancedShadows.Forward;
            if (_mist)
                Client.SceneLightingSettings.ConfigureVolume(_env, true, .000012f, 1);
            _reel = args.Contains("reel");
            _glint = args.Contains("glint");
            bool travel = args.Contains("travel") || _reel || _glint;
            _measure = args.Contains("measure") || args.Contains("cost") || travel;
            if (_measure)
            {
                Godot.Engine.MaxFps = 0;
                RenderingServer.ViewportSetMeasureRenderTime(GetViewport().GetViewportRid(), true);
            }
            if (args.Length == 0) throw new ArgumentException("Expected maps [themes] [spawn index] [panel|survey|platform]");
            string data = DataPaths.Resolve("res://data");
            files.MountContentRoot(data);
            var assets = new AssetLoader(files);
            var catalog = DecorThemeCatalog.LoadFromDirectories([Path.Combine(data, "decor", "themes")]);
            var installed = assets.EnumerateMaps().Select(p => Path.GetFileNameWithoutExtension(p))
                .Order(StringComparer.Ordinal).ToArray();
            bool fullRun = args[0] == "all";
            var maps = fullRun ? installed : args[0].Split(',');
            bool cycle = args.Length > 1 && args[1] == "cycle";
            var captures = new List<object>();
            var sequence = DecorReviewSettings.Cycle(catalog);
            foreach (string map in maps)
            {
                if (map != Path.GetFileName(map)) throw new ArgumentException("Expected map name");
                BspData bsp = assets.ReadBsp($"maps/{map}.bsp") ?? throw new InvalidDataException(map);
                var poses = MapLoader.SpawnPoints(bsp).ToArray();
                if (poses.Length == 0)
                    poses = DecorMapInventory.Read(bsp).Entities.Where(e => e.Role == "Spawn" && e.Origin.HasValue)
                        .Select(e => (e.Class, e.Origin!.Value, 0f)).ToArray();
                if (poses.Length == 0) throw new InvalidDataException($"No camera for {map}");
                int spawn = args.Length > 2 ? int.Parse(args[2]) : 0;
                if ((uint)spawn >= poses.Length) throw new ArgumentException($"No spawn {spawn} in {map}");
                var pose = poses[spawn];
                float angle = Mathf.DegToRad(pose.angle);
                _camera.Position = ToGodot(pose.origin) + Vector3.Up * 22;
                _camera.LookAt(_camera.Position + new Vector3(Mathf.Cos(angle), -0.08f, -Mathf.Sin(angle)));
                var spawnTransform = _camera.Transform;
                var labels = BuildLabels(bsp);
                AddChild(labels);
                await Capture((cycle ? "cycle-" : "") + map + "-labels");
                labels.Free();
                if (args.Length > 1 && args[1] != "labels")
                {
                    var doc = BspToVmap.Import(bsp, map);
                    string? lighting = args.FirstOrDefault(a => a.StartsWith("lighting="));
                    if (lighting != null)
                    {
                        string mode = lighting["lighting=".Length..];
                        if (!Formats.Lighting.MapLighting.TryParse(mode, out _))
                            throw new ArgumentException(Formats.Lighting.MapLighting.Usage);
                        doc.Worldspawn()!.Fields[Formats.Lighting.MapLighting.Key] = mode;
                    }
                    var interpreted = MapInterpreter.Interpret(doc);
                    var fields = new DecorFieldSampler(doc, interpreted);
                    var views = args.Contains("survey") ? DecorReviewViews.Select(fields) : [];
                    // A match drops the brush models of other modes (Race barriers and the like).
                    var options = new VmapSurfaceOptions
                        { CullOccludedFaces = true, HiddenSubmodels = GameMapView.ComputeDroppedSubmodels(doc, "dm") };
                    Node3D? world = null;
                    if (!cycle)
                    {
                        AddChild(world = VmapMapBuilder.BuildMap(doc, assets.Assets, options, lit: true));
                        await Capture(map + "-original");
                    }
                    var renderer = new DecorRenderer();
                    AddChild(renderer);
                    // A retake must use the same theme as a complete run, regardless of request order.
                    int index = Array.IndexOf(installed, map);
                    if (cycle && index < 0) throw new InvalidDataException($"Map outside the review rotation: {map}");
                    string[] styles = cycle ? [sequence[index % sequence.Length].Id] : args[1].Split(',');
                    foreach (string id in styles)
                    {
                        if (!catalog.TryGetById(id, out var pack)) throw new InvalidDataException(id);
                        DecorReviewSettings.Configure(doc, pack);
                        if (args.FirstOrDefault(a => a.StartsWith("districts=")) is { } districts)
                            doc.Decor.Recipe.Districts = Enum.Parse<DecorDistrictMode>(districts["districts=".Length..], true);
                        if (args.FirstOrDefault(a => a.StartsWith("tint=")) is { } tint)
                            doc.Decor.Recipe.TeamColours = float.Parse(tint["tint=".Length..], System.Globalization.CultureInfo.InvariantCulture);
                        if (args.FirstOrDefault(a => a.StartsWith("variant=")) is { } variant)
                            doc.Decor.Recipe.VariantId = pack.FindVariant(variant["variant=".Length..])?.Id ?? throw new ArgumentException($"No {variant} in {id}");
                        if (id == styles[0])
                        {
                            // As a match builds it: under the theme's lighting and without the marks it paints over.
                            world?.QueueFree();
                            AddChild(world = VmapMapBuilder.BuildMap(doc, assets.Assets, options, lit: true));
                        }
                        var timer = System.Diagnostics.Stopwatch.StartNew();
                        var solved = DecorSolver.Solve(doc, interpreted, pack, fields: fields);
                        if (_measure) GD.Print($"[Review] solveMs={timer.Elapsed.TotalMilliseconds:F2}");
                        GD.Print($"{map} {id} {solved.Pieces.Count} pieces, {solved.Fairness.SummaryBadge}");
                        renderer.ApplySolution(solved, doc, assets.Assets, _env, sun);
                        if (args.Contains("census"))
                        {
                            Census(this);
                            continue;
                        }
                        await Capture((cycle ? "cycle-" : "") + map + "-" + pack.Id);
                        if (!cycle && args.Contains("check-models"))
                            CheckModelLight(output,map,pack.Id);
                        if (travel && map != "finalrage") await Traverse($"{map}-{id}");
                        foreach (var (name, origin, yaw, pitch, fov, picks) in Tour(args, map, poses))
                        {
                            GD.Print(FormattableString.Invariant($"[View] {map} {name} {origin.X},{origin.Y},{origin.Z},{yaw},{pitch},{fov}"));
                            float a = Mathf.DegToRad(yaw), b = Mathf.DegToRad(pitch);
                            _camera.Fov = fov;
                            _camera.Position = ToGodot(origin);
                            _camera.LookAt(_camera.Position + new Vector3(Mathf.Cos(a), -Mathf.Tan(b), -Mathf.Sin(a)));
                            await Capture($"{map}-{id}-{name}");
                            if (args.Contains("compare"))
                            {
                                // The views of the editor that cut decoration open, then the plain view again.
                                renderer.SetCompareMode(DecorCompareMode.SplitWipeV);
                                await Capture($"{map}-{id}-{name}-split");
                                renderer.SetCompareMode(DecorCompareMode.OriginalHoldC);
                                await Capture($"{map}-{id}-{name}-original");
                                renderer.SetCompareMode(DecorCompareMode.Decorated);
                                renderer.ApplyCutaway(true, origin.Z + 24);
                                await Capture($"{map}-{id}-{name}-cutaway");
                                renderer.ApplyCutaway(false, float.PositiveInfinity);
                                await Capture($"{map}-{id}-{name}-restored");
                            }
                            foreach (var pick in picks) Identify(solved, pick);
                            _camera.Fov = 76;
                        }
                        foreach (var view in views)
                        {
                            _camera.Position = ToGodot(view.Eye);
                            _camera.LookAt(ToGodot(view.Target));
                            await Capture((cycle ? "cycle-" : "") + map + "-" + pack.Id + "-" + view.Kind);
                        }
                        if (map == "finalrage" && (args.Contains("platform") || travel || args.Contains("atrium")))
                        {
                            foreach (var (name, x, y, z, yaw, pitch, fov) in PlatformViews)
                            {
                                float a = Mathf.DegToRad(yaw), b = Mathf.DegToRad(pitch);
                                _camera.Fov = fov;
                                _camera.Position = ToGodot(new Vec(x, y, z + 22));
                                _camera.LookAt(_camera.Position + new Vector3(Mathf.Cos(a), -Mathf.Tan(b), -Mathf.Sin(a)));
                                await Capture($"{map}-{id}-{name}");
                                if (travel && name == "atrium") await Traverse($"{map}-{id}");
                                if (!args.Contains("platform")) break;
                            }
                            _camera.Fov = 76;
                        }
                        if (args.Contains("hearth"))
                        {
                            var grate = solved.Pieces.First(p => p.AnchorKey.Contains(":hearth:", StringComparison.Ordinal));
                            var centre = ToGodot((grate.BoundsMin+grate.BoundsMax)*.5f);
                            var outward = (centre-ToGodot(grate.AnchorPos)).Normalized();
                            _camera.Position = centre+outward*99+Vector3.Up*64;
                            _camera.LookAt(centre+Vector3.Up*19);
                            await Capture($"{map}-{id}-hearth");
                            if (_reel) await Traverse($"{map}-{id}-hearth");
                        }
                        if (args.Contains("threshold"))
                        {
                            // Sight back down the nearest ramp at the seam the
                            // spawn view sees almost edge-on.
                            var entries = DecorSkinBatcher.Build(doc, solved.Surfaces)
                                .SelectMany(page => page.RampEnds).ToArray();
                            if (entries.Length == 0) throw new InvalidDataException($"No sloping deck in {map}");
                            var end = entries.MinBy(e => ToGodot(e.Centre).DistanceSquaredTo(spawnTransform.Origin));
                            var centre = ToGodot(end.Centre);
                            var axis = ToGodot(end.Outward);
                            _camera.Position = centre - axis*76 + Vector3.Up*100;
                            _camera.LookAt(centre + axis*26);
                            GD.Print($"[Review] {map} threshold {centre}, axis {axis}, width {end.Width}");
                            await Capture($"{map}-{id}-threshold");
                        }
                        if (args.Contains("litter") && DecorReviewViews.Scatter(fields,solved) is { } close)
                        {
                            _camera.Fov = 46;
                            _camera.Position = ToGodot(close.Eye);
                            _camera.LookAt(ToGodot(close.Target));
                            GD.Print($"[Review] detail {close.Source}");
                            await Capture($"{map}-{id}-{close.Kind}");
                            _camera.Fov = 76;
                        }
                        _camera.Transform = spawnTransform;
                        if (cycle)
                        {
                            captures.Add(new { name = map, spawn, theme = pack.Id, seed = doc.Decor.Recipe.Seed,
                                variant = doc.Decor.Recipe.VariantId, faces = bsp.Faces.Length, pieces = solved.Pieces.Count,
                                views = views.Select(v => new { kind = v.Kind, source = v.Source,
                                    eye = new[] { v.Eye.X, v.Eye.Y, v.Eye.Z },
                                    target = new[] { v.Target.X, v.Target.Y, v.Target.Z } }).ToArray() });
                        }
                        if (args.Length > 3 && args[3] == "panel" && id == styles[0])
                        {
                            var panel = new EditorDecorStylePanel();
                            AddChild(panel);
                            panel.Sync(doc, catalog, pack, solved, visible: true);
                            panel.SetInteractive(true);
                            await Capture(map + "-style-panel");
                            foreach (var scroll in panel.FindChildren("*", nameof(ScrollContainer), owned: false).OfType<ScrollContainer>())
                                scroll.ScrollVertical = (int)scroll.GetVScrollBar().MaxValue;
                            await Capture(map + "-style-panel-end");
                            panel.Free();
                        }
                    }
                    // Capture completes inside FramePostDraw. Unload on the
                    // scene thread's next tick, outside the rendering callback.
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                    var release = System.Diagnostics.Stopwatch.StartNew();
                    GD.Print($"[Review] Releasing scene map={map} children={GetChildCount()}");
                    renderer.Clear();
                    renderer.QueueFree();
                    world!.QueueFree();
                    VmapMapBuilder.ClearMaterialCache();
                    // Drain the deletion queue and present the empty viewport
                    // before starting the next import or shutting down the host.
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                    await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                    if (IsInstanceValid(renderer) || IsInstanceValid(world))
                        throw new InvalidOperationException($"Review nodes still alive after releasing {map}.");
                    GD.Print($"[Review] Map released map={map} children={GetChildCount()} ms={release.ElapsedMilliseconds}");
                }
            }
            if (cycle)
                File.WriteAllText(Path.Combine(output, fullRun ? "decor-cycle.json" : "decor-cycle-partial.json"),
                    System.Text.Json.JsonSerializer.Serialize(captures));
        }
    }

    private async Task ShutdownReview()
    {
        _shutdown.Restart();
        var tree = GetTree();
        await ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        if (_measure) RenderingServer.ViewportSetMeasureRenderTime(GetViewport().GetViewportRid(), false);
        foreach (var node in GetChildren()) node.QueueFree();
        await ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        await ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        if (GetChildCount() != 0) throw new InvalidOperationException("Review scene did not drain.");
        _env.Dispose();
        DecorRenderer.ReleaseReviewLibrary();
        GD.Print($"[Review] Released camera, materials and render targets ms={_shutdown.ElapsedMilliseconds}");

        // A synchronous wait here can deadlock when a Godot wrapper finalizer
        // needs to queue a render command. Keep pumping frames until the
        // already unreachable resources have gone through the finalizer queue.
        GC.Collect();
        var drain = Task.Run(GC.WaitForPendingFinalizers);
        while (!drain.IsCompleted)
        {
            if (_shutdown.Elapsed.TotalSeconds > 20)
                throw new TimeoutException("Review finalizer queue did not drain.");
            await ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
        await drain;
        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        await ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        GD.Print($"[Review] Finalizers and final draw drained ms={_shutdown.ElapsedMilliseconds} children={GetChildCount()}");
    }

    public override void _ExitTree()
    {
        GD.Print($"[Review] Exit tree ms={_shutdown.ElapsedMilliseconds}");
    }

    // A submodel (for example, a mode-specific wall) is excluded from the
    // static decoration solver. It still has to survive the themed environment.
    // Identify these pixels from the compiled face labels so this check does
    // not depend on a hard-coded rectangle or on a specific map.
    private static void CheckModelLight(string output,string map,string style)
    {
        using var mask = Image.LoadFromFile(Path.Combine(output,map+"-labels.png"));
        using var source = Image.LoadFromFile(Path.Combine(output,map+"-original.png"));
        using var themed = Image.LoadFromFile(Path.Combine(output,map+"-"+style+".png"));
        if (mask.IsEmpty() || mask.GetSize() != source.GetSize() || source.GetSize() != themed.GetSize())
            throw new InvalidDataException($"Invalid comparison frames for {map}");
        int reference = 0, crushed = 0;
        for (int y=1;y<mask.GetHeight();y+=3)
        for (int x=1;x<mask.GetWidth();x+=3)
        {
            var c = mask.GetPixel(x,y);
            if (c.R < .62f || c.R < c.G*1.55f || c.B < c.G || c.B > c.R*.82f) continue;
            if (source.GetPixel(x,y).Luminance < .115f) continue;
            ++reference;
            if (themed.GetPixel(x,y).Luminance < .025f) ++crushed;
        }
        GD.Print($"[ModelLight] {map}-{style} dark={crushed} of {reference} lit submodel samples");
        if (reference >= 500 && crushed > reference*.6f)
            throw new InvalidDataException($"Lighting lost on the original brush models in {map}-{style}.");
    }

    // Rounded player origins and aim from the seven Final Rage reports. Approximate eye height and lens.
    private static readonly (string Name, int X, int Y, int Z, int Yaw, int Pitch, int Fov)[] PlatformViews =
    [
        ("atrium", -277, 196, 347, -25, 5, 74),
        ("soffit", 798, 1092, 187, 118, -20, 74),
        ("balcony", -475, 317, 481, -30, 22, 74),
        ("deck", -258, 226, 355, 6, 37, 74),
        ("radius", -258, 226, 355, -37, 21, 17),
        ("guides", 154, -94, 203, 136, 22, 35),
        ("column", 208, -220, 251, 30, 49, 74),
        ("garden", -270, -298, -5, 175, 33, 74),
        ("vortex-entry", -276, 214, 312, 93, -2, 74),
        ("vortex-return", -288, 622, 312, -86, 4, 74),
    ];

    /// <summary>Extra cameras: <c>tour=N</c> spreads N views over the map's spawn points, and
    /// <c>views=file</c> reads "map name x y z yaw pitch fov [px,py ...]" lines, where each pixel
    /// pair prints the decoration under it. <c>compare</c> adds the split view, the original and the cutaway.</summary>
    private static IEnumerable<(string Name, Vec Eye, float Yaw, float Pitch, float Fov, Vector2[] Picks)> Tour(
        string[] args, string map, IReadOnlyList<(string Class, Vec Origin, float Angle)> spawns)
    {
        if (args.FirstOrDefault(a => a.StartsWith("tour=")) is { } tour)
        {
            int count = Math.Min(int.Parse(tour["tour=".Length..]), spawns.Count);
            for (int i = 0; i < count; i++)
            {
                var (_, origin, angle) = spawns[i * spawns.Count / count];
                yield return ($"tour{i}", origin + new Vec(0, 0, 26), angle, 2, 84, []);
            }
        }
        if (args.FirstOrDefault(a => a.StartsWith("views=")) is not { } file) yield break;
        foreach (string line in File.ReadLines(file["views=".Length..]))
        {
            string[] f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 8 || f[0] != map) continue;
            float N(int i) => float.Parse(f[i], System.Globalization.CultureInfo.InvariantCulture);
            yield return (f[1], new Vec(N(2), N(3), N(4)), N(5), N(6), N(7),
                f.Skip(8).Select(p => p.Split(',')).Select(p => new Vector2(float.Parse(p[0]), float.Parse(p[1]))).ToArray());
        }
    }

    /// <summary>Print which solved pieces a pixel of the current view looks at, nearest first.</summary>
    private void Identify(DecorSolution solved, Vector2 pixel)
    {
        var from = _camera.ProjectRayOrigin(pixel);
        var dir = _camera.ProjectRayNormal(pixel);
        var hits = new List<(float Distance, DecorSolvedPiece Piece)>();
        foreach (var piece in solved.Pieces)
        {
            float best = float.PositiveInfinity;
            var mesh = piece.Mesh;
            for (int i = 0; i + 2 < mesh.Indices.Count; i += 3)
            {
                var hit = Geometry3D.RayIntersectsTriangle(from, dir, ToGodot(mesh.Vertices[mesh.Indices[i]]),
                    ToGodot(mesh.Vertices[mesh.Indices[i + 1]]), ToGodot(mesh.Vertices[mesh.Indices[i + 2]]));
                if (hit.VariantType == Variant.Type.Vector3)
                    best = Math.Min(best, from.DistanceTo(hit.AsVector3()));
            }
            if (float.IsFinite(best)) hits.Add((best, piece));
        }
        GD.Print($"[Pick] {pixel.X},{pixel.Y} from {from}");
        foreach (var (distance, piece) in hits.OrderBy(h => h.Distance).Take(3))
            GD.Print(FormattableString.Invariant($"[Pick]   {distance:F0} {piece.RuleId} {piece.ProfileOrModuleId} {piece.PieceId} {piece.BoundsMin} {piece.BoundsMax}"));
    }

    // Repeatable local strafe and pan. Time stamp reads are delayed by a few
    // frames. Warm through an entire pass and keep readback outside the sample.
    private async Task Traverse(string name)
    {
        var origin = _camera.Transform;
        var viewport = GetViewport().GetViewportRid();
        const int frames = 180;
        var samples = new double[frames];
        var timer = new System.Diagnostics.Stopwatch();
        for (int i = -frames; i < (_reel ? frames*2 : frames); i++)
        {
            float t = i * Mathf.Tau / frames;
            Vector3 strafe = new(30 * Mathf.Sin(t), 6 * Mathf.Sin(2 * t), 22 * (Mathf.Cos(t) - 1));
            _camera.Transform = origin * new Transform3D(Basis.FromEuler(
                new Vector3(.11f * Mathf.Sin(t * 2), .33f * Mathf.Sin(t), 0)), strafe);
            if (i == 0) timer.Start();
            await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
            if (i == frames-1) timer.Stop();
            if (i >= 0 && i < frames) samples[i] = RenderingServer.ViewportGetMeasuredRenderTimeGpu(viewport);
            if (i >= frames && i % 2 == 0)
            {
                // Record a separate pass at 30 fps for visual inspection. Camera and
                // materials run at the same fixed step as in the benchmark.
                using Image frame = GetViewport().GetTexture().GetImage();
                var path = Path.Combine(_output, $"{name}-{(i-frames)/2:D3}.webp");
                if (frame.SaveWebp(path,true,.89f) != Error.Ok) throw new IOException(path);
            }
        }
        double mean = timer.Elapsed.TotalMilliseconds / frames;
        _camera.Transform = origin;
        if (_glint) await SampleGlints(name);
        Array.Sort(samples);
        GD.Print(FormattableString.Invariant($"[Travel] {name} frames={frames} gpuMedian={samples[89]:F3} gpuP95={samples[170]:F3} intervalMean={mean:F3}"));
    }

    // Shift only the projection by 1/4 pixel. Adjacent samples cover the
    // same physical surfaces without camera translation or disocclusion.
    private async Task SampleGlints(string name)
    {
        float fov = _camera.Fov;
        float size = 2 * _camera.Near * Mathf.Tan(Mathf.DegToRad(fov * .5f));
        float pitch = size / GetViewport().GetVisibleRect().Size.Y;
        byte[]? previous = null, middle = null;
        long samples = 0, jumps = 0, large = 0, sum = 0, contrast = 0;
        try
        {
            for (int i = 0; i <= 16; ++i)
            {
                _camera.SetFrustum(size, Vector2.Right * ((i - 8) * .25f * pitch), _camera.Near, _camera.Far);
                await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
                using var frame = GetViewport().GetTexture().GetImage();
                string path = Path.Combine(_output, $"{name}-glint-{i:D2}.webp");
                if (frame.SaveWebp(path, false) != Error.Ok) throw new IOException(path);

                // Count only excursions past BOTH neighbours, so a smoothly
                // moving edge contributes zero. Exclude the viewport border.
                byte[] current = Luma(frame);
                if (previous != null && middle != null)
                {
                    int width = frame.GetWidth();
                    for (int y = 8; y < frame.GetHeight() - 8; y++)
                    for (int x = 8; x < width - 8; x++)
                    {
                        int j = y * width + x;
                        int a = previous[j], b = middle[j], c = current[j];
                        int error = Math.Max(b - Math.Max(a, c), Math.Min(a, c) - b);
                        samples++;
                        if (error > 8) jumps++;
                        if (error > 24) large++;
                        sum += b;
                        contrast += Math.Abs(b - middle[j + 1]);
                    }
                }
                previous = middle;
                middle = current;
            }
            if (samples > 0)
                GD.Print(FormattableString.Invariant($"[Glint] {name} n={samples} over8={jumps} over24={large} mean={(double)sum / samples:F4} contrast={(double)contrast / samples:F4}"));
        }
        finally
        {
            _camera.SetPerspective(fov, _camera.Near, _camera.Far);
        }
    }

    private static byte[] Luma(Image frame)
    {
        frame.Convert(Image.Format.Rgb8);
        byte[] rgb = frame.GetData();
        var luma = new byte[frame.GetWidth() * frame.GetHeight()];
        for (int j = 0, k = 0; j < luma.Length; j++, k += 3)
            luma[j] = (byte)((54 * rgb[k] + 183 * rgb[k + 1] + 19 * rgb[k + 2] + 128) >> 8);
        return luma;
    }

    /// <summary>What the last frame submitted: processor time, then draw calls and thousands of triangles for
    /// the picture and for the shadow maps.</summary>
    /// <summary>What the scene holds to draw, by kind of node. It needs no window, so it runs headless.</summary>
    private static void Census(Node root)
    {
        var groups = new SortedDictionary<string, (int Nodes, int Surfaces, long Triangles)>(StringComparer.Ordinal);
        var materials = new HashSet<Material>();
        void Visit(Node node)
        {
            foreach (var child in node.GetChildren()) Visit(child);
            if (node is not GeometryInstance3D shape || !shape.IsVisibleInTree()) return;
            string name = new(((string)node.Name).TakeWhile(c => c is not ('_' or '@' or ':') && !char.IsDigit(c)).ToArray());
            var mesh = (shape as MeshInstance3D)?.Mesh ?? (shape as MultiMeshInstance3D)?.Multimesh?.Mesh;
            int copies = (shape as MultiMeshInstance3D)?.Multimesh?.InstanceCount ?? 1, surfaces = mesh?.GetSurfaceCount() ?? 0;
            long triangles = 0;
            for (int i = 0; i < surfaces; i++)
            {
                if (mesh is ArrayMesh list)
                    triangles += (list.SurfaceGetArrayIndexLen(i) is > 0 and var n ? n : list.SurfaceGetArrayLen(i)) / 3L * copies;
                if ((shape as MeshInstance3D)?.GetActiveMaterial(i) is { } material) materials.Add(material);
            }
            string key = $"{name} shadow={shape.CastShadow}";
            var was = groups.GetValueOrDefault(key);
            groups[key] = (was.Nodes + 1, was.Surfaces + surfaces, was.Triangles + triangles);
        }
        Visit(root);
        foreach (var (key, (nodes, surfaces, triangles)) in groups)
            GD.Print($"[Census] {key} nodes={nodes} surfaces={surfaces} kTris={triangles / 1000f:F1}");
        GD.Print($"[Census] materials={materials.Count}");
    }

    private static string Load(Rid viewport)
    {
        int Info(RenderingServer.ViewportRenderInfoType pass, RenderingServer.ViewportRenderInfo what) =>
            RenderingServer.ViewportGetRenderInfo(viewport, pass, what);
        const RenderingServer.ViewportRenderInfo calls = RenderingServer.ViewportRenderInfo.DrawCallsInFrame,
            primitives = RenderingServer.ViewportRenderInfo.PrimitivesInFrame;
        const RenderingServer.ViewportRenderInfoType picture = RenderingServer.ViewportRenderInfoType.Visible,
            shadow = RenderingServer.ViewportRenderInfoType.Shadow;
        double cpu = RenderingServer.ViewportGetMeasuredRenderTimeCpu(viewport) + RenderingServer.GetFrameSetupTimeCpu();
        return FormattableString.Invariant($"cpu={cpu:F2} draws={Info(picture, calls)} kTris={Info(picture, primitives) / 1000} shadowDraws={Info(shadow, calls)} shadowKTris={Info(shadow, primitives) / 1000}");
    }

    private async Task Capture(string name)
    {
        if (OS.GetCmdlineUserArgs().Contains("census")) return;
        for (int i = 0; i < (_mist ? 18 : 3); i++) await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        if (_measure && !name.EndsWith("-original") && !name.EndsWith("-labels"))
        {
            // Discard camera cuts, lazy shader compilation and GPU timestamp latency.
            var viewport = GetViewport().GetViewportRid();
            for (int i = 0; i < 60; i++) await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
            var times = new double[120];
            var timer = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < times.Length; i++)
            {
                await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
                times[i] = RenderingServer.ViewportGetMeasuredRenderTimeGpu(viewport);
            }
            double mean = timer.Elapsed.TotalMilliseconds / times.Length;
            Array.Sort(times);
            GD.Print(FormattableString.Invariant($"[Review] {name} frames={times.Length} gpuMedian={times[59]:F3} gpuP95={times[113]:F3} intervalMean={mean:F3} {Load(viewport)}"));
        }
        if (OS.GetCmdlineUserArgs().Contains("cost") && !name.EndsWith("-original")) await Ablate(name);
        // Stands still for the engine's own pass timer (--gpu-profile), which reports once a second.
        if (OS.GetCmdlineUserArgs().Contains("hold"))
        {
            if (OS.GetCmdlineUserArgs().Contains("prepass"))
                ProjectSettings.SetSetting("rendering/driver/depth_prepass/enable", true);
            GD.Print($"[Hold] {name}");
            await ToSignal(GetTree().CreateTimer(2.3), SceneTreeTimer.SignalName.Timeout);
            GD.Print("[Hold] end");
        }
        using Image frame = GetViewport().GetTexture().GetImage();
        string path = Path.Combine(_output, name + ".png");
        if (frame.SavePng(path) != Error.Ok) throw new IOException(path);
        GD.Print(path);
    }

    private static Vector3 ToGodot(Vec v) => new(v.X, v.Z, -v.Y);

    private static MeshInstance3D BuildLabels(BspData bsp)
    {
        var positions = new List<Vector3>();
        var colors = new List<Color>();
        var indices = new List<int>();
        foreach (var face in DecorMapInventory.Read(bsp).Faces)
        {
            if (face.Role is "NoDraw" or "Clip" or "Trigger" or "Sky") continue;
            BspFace f = bsp.Faces[face.Index];
            int start = positions.Count;
            if (f.Type == BspFaceType.Patch)
            {
                var patch = BezierPatch.Tessellate(f, bsp.Vertices, 4);
                if (patch == null) continue;
                foreach (var v in patch.Vertices) positions.Add(ToGodot(v.Position));
                foreach (int j in patch.Indices) indices.Add(start + j);
            }
            else
            {
                foreach (var v in bsp.Vertices.AsSpan(f.FirstVertex, f.VertexCount)) positions.Add(ToGodot(v.Position));
                foreach (int j in bsp.Triangles.AsSpan(f.FirstIndex, f.IndexCount)) indices.Add(start + j);
            }
            Color color = face.Model > 0 ? new("ff4455") : new(face.Role switch
            {
                "Wall" => "598bbe", "Floor" => "48c69b", "Slope" => "ffc559", "Ceiling" => "596081",
                "Mesh" => "f38a5a", "Curve" => "b684ef", "Glass" => "9cdcf9", _ => "d6ea51",
            });
            // Retain the category hue and distinguish adjoining components.
            color = color.Darkened((face.Component * 17 % 7) * 0.035f);
            while (colors.Count < positions.Count) colors.Add(color);
        }
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = positions.ToArray();
        arrays[(int)Mesh.ArrayType.Color] = colors.ToArray();
        arrays[(int)Mesh.ArrayType.Index] = indices.ToArray();
        var mesh = new ArrayMesh();
        mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays);
        return new MeshInstance3D
        {
            Mesh = mesh,
            MaterialOverride = new StandardMaterial3D
            {
                VertexColorUseAsAlbedo = true, ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            },
        };
    }
}
#endif
