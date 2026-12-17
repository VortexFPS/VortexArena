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

    private bool _measure;

    public override async void _Ready()
    {
        try
        {
            string output = ProjectSettings.GlobalizePath("res://screenshots");
            Directory.CreateDirectory(output);
            AddChild(_camera);
            AddChild(new WorldEnvironment { Environment = _env });
            var sun = new DirectionalLight3D { RotationDegrees = new Vector3(-55, -35, 0) };
            AddChild(sun);
            string[] args = OS.GetCmdlineUserArgs();
            _measure = args.Contains("measure");
            if (_measure)
            {
                Godot.Engine.MaxFps = 0;
                RenderingServer.ViewportSetMeasureRenderTime(GetViewport().GetViewportRid(), true);
            }
            if (args.Length == 0) throw new ArgumentException("Expected maps [themes] [spawn index] [panel|survey|platform]");
            string data = DataPaths.Resolve("res://data");
            using var files = new VirtualFileSystem();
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
                    var world = VmapMapBuilder.BuildMap(doc, assets.Assets, lit: true);
                    AddChild(world);
                    if (!cycle) await Capture(map + "-original");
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
                        var timer = System.Diagnostics.Stopwatch.StartNew();
                        var solved = DecorSolver.Solve(doc, interpreted, pack, fields: fields);
                        if (_measure) GD.Print($"[Review] solveMs={timer.Elapsed.TotalMilliseconds:F2}");
                        GD.Print($"{map} {id} {solved.Pieces.Count} pieces, {solved.Fairness.SummaryBadge}");
                        renderer.ApplySolution(solved, doc, assets.Assets, _env, sun);
                        await Capture((cycle ? "cycle-" : "") + map + "-" + pack.Id);
                        foreach (var view in views)
                        {
                            _camera.Position = ToGodot(view.Eye);
                            _camera.LookAt(ToGodot(view.Target));
                            await Capture((cycle ? "cycle-" : "") + map + "-" + pack.Id + "-" + view.Kind);
                        }
                        if (map == "finalrage" && args.Contains("platform"))
                        {
                            foreach (var (name, x, y, z, yaw, pitch, fov) in PlatformViews)
                            {
                                float a = Mathf.DegToRad(yaw), b = Mathf.DegToRad(pitch);
                                _camera.Fov = fov;
                                _camera.Position = ToGodot(new Vec(x, y, z + 22));
                                _camera.LookAt(_camera.Position + new Vector3(Mathf.Cos(a), -Mathf.Tan(b), -Mathf.Sin(a)));
                                await Capture($"{map}-{id}-{name}");
                            }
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
                            panel.Free();
                        }
                    }
                    renderer.Clear();
                    renderer.Free();
                    world.Free();
                    VmapMapBuilder.ClearLiveWorld();
                    // Flush queued frees before the next large level enters the tree.
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                }
            }
            if (cycle)
                File.WriteAllText(Path.Combine(output, fullRun ? "decor-cycle.json" : "decor-cycle-partial.json"),
                    System.Text.Json.JsonSerializer.Serialize(captures));
            GetTree().Quit();
        }
        catch (Exception e)
        {
            GD.PushError(e.ToString());
            GetTree().Quit(1);
        }
    }

    // Rounded player origins and aim from the seven Final Rage reports. Approximate eye height and lens.
    private static readonly (string Name, int X, int Y, int Z, int Yaw, int Pitch, int Fov)[] PlatformViews =
    [
        ("atrium", -277, 196, 347, -25, 5, 74),
        ("soffit", 798, 1092, 187, 118, -20, 74),
        ("balcony", -475, 317, 481, -30, 22, 74),
        ("deck", -258, 226, 355, 6, 37, 74),
        ("radius", -258, 226, 355, -37, 21, 17),
        ("column", 208, -220, 251, 30, 49, 74),
        ("garden", -270, -298, -5, 175, 33, 74),
    ];

    private async Task Capture(string name)
    {
        for (int i = 0; i < 2; i++) await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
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
            GD.Print(FormattableString.Invariant($"[Review] {name} frames={times.Length} gpuMedian={times[59]:F3} gpuP95={times[113]:F3} intervalMean={mean:F3}"));
        }
        using Image frame = GetViewport().GetTexture().GetImage();
        string path = ProjectSettings.GlobalizePath($"res://screenshots/{name}.png");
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
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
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
