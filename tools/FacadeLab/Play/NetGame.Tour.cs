// Included only by the opt-in Debug build in FacadeTour.targets.
using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Godot;
using VortexArena.Game.Loaders;
using VortexArena.Game.Client;
using VortexArena.Game.Console;
using VortexArena.Game.Hud;

namespace VortexArena.Game.Net;

public sealed partial class NetGame
{
    private static readonly string[] TourStyles = ["stock", "tide", "basalt", "porcelain"];
    private static readonly string[] TourMaps = ["finalrage", "runningman", "solarium", "fuse",
        "catharsis", "afterslime", "atelier", "stormkeep"];
    private static string? _preferredTourStyle;
    private static string? _smokeDestination;
    private Node3D[]? _tourViews;
    private Label? _tourHint;
    private int _tourIndex;
    private string? _nextTourMap;

    public override void _EnterTree()
    {
        string? root = System.Environment.GetEnvironmentVariable("VORTEX_FACADE_TOUR");
        if (string.IsNullOrEmpty(root) || !Path.IsPathFullyQualified(root)) return;
        string[] args = OS.GetCmdlineArgs();
        int m = Array.IndexOf(args, "--map");
        if (m < 0 || m + 1 >= args.Length ||
            args.Any(a => a is "--connect" or "--host" or "--dedicated" || a.StartsWith("--legacy-", StringComparison.Ordinal)))
            return;
        if (!TourMaps.Contains(args[m + 1])) return;

        ChildEnteredTree += OnChild;
        void OnChild(Node node)
        {
            if (node != _mapRoot) return;
            ChildEnteredTree -= OnChild;
            // Wait until AddChild has finished and the BSP has attached its own cullers.
            Callable.From(() =>
            {
                if (GodotObject.IsInstanceValid(this) && IsInsideTree() && !IsQueuedForDeletion()
                    && _mapRoot == node && TourMaps.Contains(_map) && _isListenServer && !_dedicatedNoClient
                    && !_dedicatedSlim && !IsEditorGametype && !HasRemoteClients && _bsp != null)
                {
                    // On changelevel the original command line still names the first map.
                    _nextTourMap = Enumerable.Range(1,TourMaps.Length-1)
                        .Select(i => TourMaps[(Array.IndexOf(TourMaps,_map)+i)%TourMaps.Length])
                        .FirstOrDefault(map => File.Exists(Path.Combine(root,map,"tour.json")));
                    AttachTour(Path.Combine(root, _map), (Node3D)node);
                }
            }).CallDeferred();
        }
    }

    private void AttachTour(string dir, Node3D world)
    {
        var preview = new Node3D { Name = "FacadeTour", Visible = false };
        try
        {
            string initial = _preferredTourStyle ?? System.Environment.GetEnvironmentVariable("VORTEX_FACADE_STYLE") ?? "tide";
            int start = Array.IndexOf(TourStyles, initial);
            if (start < 0) throw new InvalidDataException($"Unknown style {initial}");
            using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir, "tour.json")));
            var manifest = doc.RootElement;
            if (_vfs == null || manifest.GetProperty("name").GetString() != _map)
                throw new InvalidDataException("Map name mismatch or VFS unavailable");
            string bsp = MapVPathCandidates(_map).First(_vfs.Exists);
            if (TourHash(_vfs.ReadBytes(bsp)) != manifest.GetProperty("bspHash").GetString())
                throw new InvalidDataException($"BSP digest mismatch for {bsp}");
            var styles = manifest.GetProperty("styles").EnumerateArray()
                .ToDictionary(s => s.GetProperty("name").GetString()!, s => s.GetProperty("digest").GetString());
            if (styles.Count != 3) throw new InvalidDataException("Expected three styles");

            var cells = world.GetChildren().OfType<MeshInstance3D>()
                .Where(n => n.Name.ToString().StartsWith("Geometry_", StringComparison.Ordinal)).ToArray();
            if (cells.Length == 0) throw new InvalidDataException("No stock BSP cells");
            var material = TourMaterial(Path.Combine(dir, "surface.gdshader"));
            var views = new Node3D[TourStyles.Length];
            // Build every style before touching the live map. Digests and file names come
            // from separate sources so a manifest cannot request arbitrary paths.
            for (int i = 1; i < views.Length; i++)
            {
                string name = TourStyles[i];
                var mesh = LoadTourMesh(Path.Combine(dir, name + ".bin"), styles[name]);
                views[i] = new MeshInstance3D
                {
                    Name = name, Mesh = mesh, MaterialOverride = material, Visible = false,
                    Layers = cells[0].Layers | ShadowSettings.WorldCellLayer,
                    CastShadow = GeometryInstance3D.ShadowCastingSetting.DoubleSided
                };
                preview.AddChild(views[i]);
            }
            // Keep the game sky, camera, ambient light and main sun. The extra warm key
            // affects only the world layer and goes away when showing the stock map.
            preview.AddChild(new DirectionalLight3D
            {
                Name = "FacadeKey", RotationDegrees = new Vector3(-52, -37, 0),
                LightColor = new Color(1, .89f, .76f), LightEnergy = .85f,
                LightCullMask = ShadowSettings.WorldCellLayer, ShadowCasterMask = ShadowSettings.WorldCellLayer,
                ShadowEnabled = true, DirectionalShadowMaxDistance = 1536
            });
            var hint = new Label
            {
                Position = new Vector2(16, 14), MouseFilter = Control.MouseFilterEnum.Ignore,
                LabelSettings = new LabelSettings { FontSize = 16, OutlineSize = 5, OutlineColor = Colors.Black }
            };
            var overlay = new CanvasLayer { Name = "FacadeHint", Layer = 10 };
            overlay.AddChild(hint);
            world.AddChild(overlay);
            world.AddChild(preview);
            // PVS still owns visibility on each stock cell. Only toggle their parent,
            // leaving portals, movers, collision and entity rendering on their normal paths.
            views[0] = new Node3D { Name = "StockCells" };
            world.AddChild(views[0]);
            foreach (var cell in cells) cell.Reparent(views[0], keepGlobalTransform: false);
            _tourViews = views;
            _tourHint = hint;
            GD.Print($"[FacadeTour] ready map={_map} cells={cells.Length} bsp={bsp}");
            ShowTour(start);

            bool smoke = System.Environment.GetEnvironmentVariable("VORTEX_FACADE_SMOKE") == "1";
            string? shots = System.Environment.GetEnvironmentVariable("VORTEX_FACADE_SHOTS");
            if (smoke && !string.IsNullOrEmpty(shots) && _smokeDestination == null)
            {
                using var study = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir,"study.json")));
                var pose = study.RootElement.GetProperty("shots").EnumerateArray()
                    .Single(p => p.GetProperty("path").GetString() == $"{_map}-stairs-tide.png");
                string V(string key) => string.Join(" ", pose.GetProperty(key).EnumerateArray().Select(n => n.GetRawText()));
                if (!ObserverCamera.Configure(V("eye"), V("target"))) throw new InvalidDataException("Invalid stair camera");
            }
            int step = 0;
            var timer = new Godot.Timer { WaitTime = .25, Autostart = true };
            preview.AddChild(timer);
            timer.Timeout += () =>
            {
                if (HasRemoteClients)
                {
                    ShowTour(0);
                    _tourViews = null;
                    _tourHint = null;
                    overlay.QueueFree();
                    preview.QueueFree();
                    GD.Print("[FacadeTour] disabled remote client joined");
                    return;
                }
                if (!smoke || !_captureMarked || _client?.Accepted != true) return;
                // Let the loading curtain clear. Drive the same style and map
                // handlers as the shortcuts, through one real server restart.
                if (++step < 4) return;
                if (step <= 4 + views.Length)
                {
                    if (views.Count(v => v.IsVisibleInTree()) != 1 || !views[_tourIndex].IsVisibleInTree())
                        throw new InvalidOperationException("Unexpected tour visibility");
                    if (!string.IsNullOrEmpty(shots) && step < 4 + views.Length)
                    {
                        using var frame = GetViewport().GetTexture().GetImage();
                        if (frame.SavePng(Path.Combine(shots, $"{_map}-{TourStyles[_tourIndex]}.png")) != Error.Ok)
                            throw new IOException("Tour capture failed");
                    }
                    if (step < 4 + views.Length) { CycleStyle(); return; }
                }
                smoke = false;
                if (_tourIndex != start) throw new InvalidOperationException("Failed to restore tour style");
                GD.Print($"[FacadeTour] smoke complete map={_map} restored={initial}");
                if (_smokeDestination == null && _nextTourMap != null)
                {
                    ObserverCamera.Disarm(); // second map tests an ordinary player spawn
                    _smokeDestination = _nextTourMap;
                    RequestMapChange(_nextTourMap);
                }
                else if (_smokeDestination == _map)
                {
                    GD.Print($"[FacadeTour] transition passed map={_map} style={initial}");
                    GetTree().Quit();
                }
                else GetTree().Quit(1);
            };
        }
        catch (Exception ex)
        {
            if (_tourViews != null) _tourViews[0].Visible = true;
            _tourViews = null;
            _tourHint = null;
            preview.Free();
            GD.PrintErr($"[FacadeTour] disabled map={_map} error={ex.Message}");
            if (System.Environment.GetEnvironmentVariable("VORTEX_FACADE_SMOKE") == "1") GetTree().Quit(1);
        }
    }

    private void ShowTour(int index)
    {
        var views = _tourViews!;
        _tourIndex = index;
        ((Node3D)views[1].GetParent()).Visible = index != 0;
        for (int i = 0; i < views.Length; i++) views[i].Visible = i == index;
        string next = _nextTourMap == null ? "" : $"     Ctrl+K  {_nextTourMap}";
        _tourHint!.Text = $"Facade Lab   /   {_map}   /   {TourStyles[index]}\nCtrl+J  style{next}     Ctrl+H  hide";
        GD.Print($"[FacadeTour] style={TourStyles[index]} map={_map} visible={views[index].IsVisibleInTree()}");
    }

    public override void _Input(InputEvent @event)
    {
        if (_tourViews == null || _tourHint == null || ConsoleState.IsOpen || ChatPrompt.IsOpen
            || GetTree().Paused || HasRemoteClients || @event is not InputEventKey
                { CtrlPressed: true, Keycode: Key.J or Key.H or Key.K } key) return;
        GetViewport().SetInputAsHandled();
        if (!key.Pressed || key.Echo) return;
        if (key.Keycode == Key.H) _tourHint.Visible = !_tourHint.Visible;
        else if (key.Keycode == Key.K)
        {
            if (_nextTourMap != null) RequestMapChange(_nextTourMap);
        }
        else CycleStyle();
    }

    private void CycleStyle()
    {
        ShowTour((_tourIndex + 1) % _tourViews!.Length);
        _preferredTourStyle = TourStyles[_tourIndex];
    }

    private static string TourHash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static ShaderMaterial TourMaterial(string path)
    {
        string source = File.ReadAllText(path);
        if (!source.Contains("uniform bool tour")) throw new InvalidDataException("Re-export the lab shader");
        var material = new ShaderMaterial { Shader = new Shader { Code = source } };
        material.SetShaderParameter("tour", true);
        return material;
    }

    private static ArrayMesh LoadTourMesh(string path, string? digest)
    {
        const int stride = 7 * sizeof(float);
        using var stream = File.OpenRead(path);
        if (stream.Length is < 4 or > 268435456) throw new InvalidDataException($"Invalid file size for {path}");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (TourHash(bytes) != digest) throw new InvalidDataException($"Digest mismatch for {path}");
        int count = checked(BinaryPrimitives.ReadInt32LittleEndian(bytes) * 3);
        if (count <= 0 || 4 + (long)count * stride != bytes.Length)
            throw new InvalidDataException($"Invalid triangle count for {path}");
        var vertices = new Vector3[count];
        var normals = new Vector3[count];
        var colors = new Color[count];
        int offset = 4;
        float Next()
        {
            float value = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(offset));
            offset += sizeof(float);
            if (!float.IsFinite(value)) throw new InvalidDataException($"Non-finite vertex data in {path}");
            return value;
        }
        for (int i = 0; i < count; i++)
        {
            vertices[i] = Coords.ToGodot(new System.Numerics.Vector3(Next(), Next(), Next()));
            colors[i] = new Color(Next(), Next(), Next(), Next()); // Alpha encodes emission.
        }
        for (int i = 0; i < count; i += 3)
            normals[i] = normals[i+1] = normals[i+2] =
                (vertices[i+2] - vertices[i]).Cross(vertices[i+1] - vertices[i]).Normalized();
        // SceneFile is a flat diagnostic stream. Index the actual GPU upload too.
        // Limit dictionary size for large maps and preserve hard normals and paint.
        var table = new System.Collections.Generic.Dictionary<(Vector3,Vector3,Color),int>();
        var indices = new int[count];
        int unique = 0;
        for (int i = 0; i < count; i++)
        {
            if (i % 65535 == 0) table.Clear();
            var key = (vertices[i],normals[i],colors[i]);
            if (!table.TryGetValue(key, out int j))
            {
                table.Add(key, j = unique++);
                (vertices[j],normals[j],colors[j]) = key;
            }
            indices[i] = j;
        }
        Array.Resize(ref vertices, unique);
        Array.Resize(ref normals, unique);
        Array.Resize(ref colors, unique);
        GD.Print($"[FacadeTour] {Path.GetFileName(path)} vertices={unique}/{count}");
        using var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = vertices;
        arrays[(int)Mesh.ArrayType.Normal] = normals;
        arrays[(int)Mesh.ArrayType.Color] = colors;
        arrays[(int)Mesh.ArrayType.Index] = indices;
        var mesh = new ArrayMesh();
        mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays);
        if (mesh.GetSurfaceCount() != 1) throw new InvalidDataException($"Mesh upload failed for {path}");
        return mesh;
    }
}
