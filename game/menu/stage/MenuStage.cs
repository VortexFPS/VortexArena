using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Framework;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vfs;
using VortexArena.Game.Client;
using VortexArena.Game.Loaders;
using VortexArena.Game.Loaders.Models;

namespace VortexArena.Game.Menu.Stage;

/// <summary>
/// The frozen battle behind the main menu: one player standing in a real map corner while an explosion, rockets
/// and debris hang in the air around them, moving so slowly that they read as stopped. Each menu tab has its own
/// framed camera position (<see cref="ShowShot"/>), the camera glides between them, and the mouse nudges it.
///
/// <para>The Vortex menu puts it behind its pages (<see cref="Background"/>). <c>--menu-stage [shot]</c> opens it on
/// its own: keys 1-9 switch shots, and <c>--menu-stage-capture &lt;dir&gt;</c> saves every shot as a PNG and quits. It is built from
/// <see cref="StageDef"/>, loads its map through the ordinary loader and swaps the materials for
/// <see cref="StageShaders.Surface"/>, because the match renderer's baked look cannot be relit.</para>
/// </summary>
public sealed partial class MenuStage : Node3D
{
    private const float Metres = 1f / 38f;          // a 69-unit player stands about 1.8 m tall
    private const string DefPath = "menu/stage.json";
    private const float GlideSeconds = 1.25f;

    public VirtualFileSystem? SharedVfs { get; set; }
    /// <summary>Shot to open on, "tour" to glide through all of them (needs a capture
    /// folder), "measure" to time every shot at every quality, or "scout" to photograph every spawn point of the
    /// map instead.</summary>
    public string StartShot { get; set; } = "home";
    public string? CaptureDir { get; set; }
    /// <summary>True behind the menu: the saved picture of the first shot is up at once, the live scene is built a
    /// piece per frame beneath it, and the picture fades away when the scene is ready.</summary>
    public bool Background { get; set; }
    /// <summary>A stage file on disk to use in place of the gamedir's (tuning without a rebuild).</summary>
    public string? DefFile { get; set; }

    private readonly List<(PlayerModel Model, Entity Body, StageDef.Figure Def)> _figures = new();
    private readonly List<(Light3D Light, float Energy, float Flicker, float Phase)> _flickers = new();
    private readonly List<(MultiMesh Mesh, Transform3D[] Pose, Vector3[] Spin, Vector3[] Drift)> _debris = new();
    private readonly List<string> _shotNames = new();
    private StageDef _def = new();
    private AssetLoader _assets = null!;
    private Texture3D _noise = null!;
    private ShaderMaterial? _sky;
    private Camera3D? _camera;
    private readonly CameraAttributesPractical _lens = new() { DofBlurFarEnabled = true, DofBlurAmount = 0.04f };
    private Node3D? _map;
    private Vector3 _fromPos, _fromLook, _toPos, _toLook, _pos, _look;
    private float _fromFov = 40, _toFov = 40, _fov = 40, _fromFocus = 4, _toFocus = 4, _focus = 4, _roll, _fromRoll, _toRoll;
    private int _wanted = -1;                       // last value read from the cvar; the scene may have had to settle for less
    private float _glide = 1f, _sway = 1f, _clock;
    private Vector2 _mouse;

    public IReadOnlyList<string> ShotNames => _shotNames;

    public override void _Ready()
    {
        s_alive++;
        _counted = true;
        if (Background) ClientSettings.SetMenuScene(MenuState.Cvars, true);
        if (!Background) GetTree().Root.FindChild("FrameProfiler", recursive: true, owned: false)?.QueueFree();
        if (SharedVfs is null)
        {
            GD.PrintErr("[MenuStage] no game data mounted.");
            CaptureGate.MarkReady();
            return;
        }
        _assets = new AssetLoader(SharedVfs);
        string json = DefFile is not null ? System.IO.File.ReadAllText(DefFile)
            : System.Text.Encoding.UTF8.GetString(SharedVfs.ReadBytes(DefPath));
        _def = StageDef.Parse(json);
        _shotNames.AddRange(_def.Shots.Keys);
        SetQuality(StartShot == "measure" || Background ? Still : WantedQuality);
        ShowShot(_def.Shots.ContainsKey(StartShot) ? StartShot : _shotNames[0], instant: true);
        CaptureGate.MarkReady();
        if (CaptureDir is not null || StartShot == "measure")
            Capture();
    }

    private void BuildScene()
    {
        ulong t = Time.GetTicksMsec();
        Prepared set = Prepare(System.Threading.CancellationToken.None);
        _work = System.Threading.Tasks.Task.FromResult(set);
        foreach (Action step in BuildSteps(set)) step();
        _built = true;
        GD.Print($"[MenuStage] built in {Time.GetTicksMsec() - t} ms");
    }

    /// <summary>What can be made away from the main thread: files read and parsed, geometry, and textures.</summary>
    private sealed record Prepared(Godot.Collections.Array<Image> Noise, BspData? Bsp, MapLoader.PreparedLightmapPages? Light, MapLoader.PreparedWorldGeometry? World, float? Floor);

    /// <summary>Safe on any thread, as long as nothing else uses <see cref="_assets"/> meanwhile.</summary>
    private Prepared Prepare(System.Threading.CancellationToken ct)
    {
        var emptyNoise = new Godot.Collections.Array<Image>();
        if (ct.IsCancellationRequested) return new Prepared(emptyNoise, null, null, null, null);
        Godot.Collections.Array<Image> noise = NoiseSlices();
        if (ct.IsCancellationRequested) return new Prepared(noise, null, null, null, null);
        // Figures, weapons and rockets come out of the loader's caches afterwards.
        var figures = new List<StageDef.Figure> { _def.Hero };
        figures.AddRange(_def.Figures);
        foreach (StageDef.Figure f in figures)
        {
            if (ct.IsCancellationRequested) return new Prepared(noise, null, null, null, null);
            if (_assets.ParseSkeletalModel($"models/player/{f.Model}.iqm", f.Skin) is { } parse) Warm(AssetLoader.EffectiveMaterials(parse), ct);
            if (ct.IsCancellationRequested) return new Prepared(noise, null, null, null, null);
            if (f.Weapon.Length > 0) Warm(_assets.PrepareModel($"models/weapons/{f.Weapon}.md3"), ct);
        }
        if (ct.IsCancellationRequested) return new Prepared(noise, null, null, null, null);
        if (_def.Rockets.Count > 0) Warm(_assets.PrepareModel("models/rocket.md3"), ct);
        if (ct.IsCancellationRequested) return new Prepared(noise, null, null, null, null);

        string path = $"maps/{_def.Map}.bsp";
        BspData? bsp = _def.Map.Length == 0 ? null : _assets.ReadBsp(path);
        if (bsp is null || ct.IsCancellationRequested) return new Prepared(noise, bsp, null, null, null);
        AssetSystem assets = _assets.Assets;
        MapLoader.PreparedLightmapPages? light = MapLoader.PreloadExternalLightmaps(bsp, assets, path, maxDop: 2);
        if (ct.IsCancellationRequested) return new Prepared(noise, bsp, light, null, null);
        MapLoader.PreparedWorldGeometry world = MapLoader.PrepareWorldGeometry(bsp, assets, path, null, false,
            MapLoader.ReadSubdivisionTolerance(), MapLoader.ReadCellSize(bsp), () => light, maxDop: 1, mergeBelow: MapLoader.ReadCellMergeTriangles());
        // One mesh per texture, not the match renderer's texture-array batches: the materials get swapped below.
        world.MegaBatchAttempted = true;
        // Warm world surface textures and cubemaps off-thread; Godot Material/Shader construction stays on the
        // main thread in BuildMap so worker threads never race on Godot 4.6's global MaterialStorage state.
        if (!ct.IsCancellationRequested && assets.SupportsParallelTextureUploads)
            MapLoader.WarmWorldSurfaceTexturesOffThread(bsp, assets, world, ct);
        if (ct.IsCancellationRequested) return new Prepared(noise, bsp, light, world, null);
        return new Prepared(noise, bsp, light, world, FindFloor(bsp, StageDef_Origin()));
    }

    private void Warm(IReadOnlyList<string> materials, System.Threading.CancellationToken ct)
    {
        AssetSystem assets = _assets.Assets;
        if (!assets.SupportsParallelTextureUploads) return;
        foreach (string m in materials)
        {
            if (ct.IsCancellationRequested) return;
            foreach (string t in assets.EnumerateMaterialTextureNames(m))
            {
                if (ct.IsCancellationRequested) return;
                assets.WarmTextureOffThread(t);
            }
        }
    }

    private void AddCamera()
    {
        AddChild(_camera = new Camera3D { Name = "StageCamera", Near = 0.05f, Far = 400f, Current = true, Attributes = _lens });
        BuildEnvironment();
    }

    private IEnumerable<Action> BuildSteps(Prepared set)
    {
        if (_camera is null) yield return AddCamera;
        yield return () =>
        {
            _noise = Own(BuildNoise(set.Noise));
            _sky?.SetShaderParameter("noise_tex", _noise);
        };
        if (set.Bsp is not null && set.World is not null)
        {
            string path = $"maps/{_def.Map}.bsp";
            List<MapLoader.SurfaceKey> keys = MapLoader.CollectUniqueWorldMaterialKeys(set.Bsp, _assets.Assets, set.World);
            int nextKey = 0;
            while (nextKey < keys.Count)
            {
                yield return () =>
                {
                    ulong deadline = Time.GetTicksMsec() + 8;
                    while (nextKey < keys.Count)
                    {
                        MapLoader.PrebuildWorldMaterialOnMainThread(set.Bsp, _assets.Assets, path, set.World, keys[nextKey++]);
                        if (Time.GetTicksMsec() >= deadline)
                            break;
                    }
                };
            }
        }
        yield return () => BuildMap(set);
        foreach (Action step in RelightMap()) yield return step;
        yield return () => AddFigure(_def.Hero);
        foreach (StageDef.Figure f in _def.Figures) yield return () => AddFigure(f);
        yield return () =>
        {
            foreach (StageDef.Lamp l in _def.Lamps) AddLamp(l);
            foreach (StageDef.Blast b in _def.Blasts) AddBlast(b);
        };
        yield return () => { foreach (StageDef.Rocket r in _def.Rockets) AddRocket(r); };
        yield return () =>
        {
            foreach (StageDef.Beam b in _def.Beams) AddBeam(b);
            foreach (StageDef.Burst b in _def.Sparks) AddSparks(b);
        };
        yield return () => { foreach (StageDef.Burst b in _def.Debris) AddDebris(b); };
    }

    /// <summary>Build the live scene behind the picture so the menu keeps answering: most of it on another thread, then
    /// what has to be done here a step per frame.</summary>
    private async void BuildLater()
    {
        _building = true;
        // The first frame with these effects costs the renderer most of a second, even with nothing in it. Spend that
        // behind the picture while the game is still starting, where nobody is pressing anything yet. Drawing stays on
        // while the scene is put together, so what is added is made ready for the graphics card as it comes.
        if (_camera is null) AddCamera();
        SetEffects(GetViewport(), _env!, Math.Max(Low, WantedQuality));
        GetViewport().Disable3D = false;
        for (int i = 0; i < 20; i++)        // let the menu itself come up first
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        if (!IsInstanceValid(this) || !IsInsideTree() || _released) return;
        ulong slowest = 0, total = 0, start = Time.GetTicksMsec();
        System.Threading.Tasks.Task<Prepared>? work = StartPrepare();
        if (work is null) return;
        while (!work.IsCompleted)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            if (!IsInstanceValid(this) || !IsInsideTree() || _released) return;
        }
        if (work.IsFaulted)
        {
            GD.PrintErr($"[MenuStage] the scene could not be loaded, keeping the picture: {work.Exception?.InnerException?.Message}");
            _building = false;
            GetViewport().Disable3D = true;
            return;
        }
        if (work.Result.Bsp is null && _def.Map.Length > 0)
        {
            GD.Print($"[MenuStage] map '{_def.Map}' is not installed, keeping the picture");
            _building = false;
            GetViewport().Disable3D = true;
            return;
        }
        ulong prepared = Time.GetTicksMsec() - start;
        foreach (Action step in BuildSteps(work.Result))
        {
            if (!IsInstanceValid(this) || !IsInsideTree() || _released) return;
            ulong t = Time.GetTicksMsec();
            step();
            t = Time.GetTicksMsec() - t;
            (slowest, total) = (Math.Max(slowest, t), total + t);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        if (!IsInstanceValid(this) || !IsInsideTree() || _released) return;
        (_building, _built) = (false, true);
        GD.Print($"[MenuStage] prepared in {prepared} ms on another thread, built in {total} ms over several frames, the longest {slowest} ms");
        GetViewport().Disable3D = WantedQuality == Still;
        SetQuality(WantedQuality);
    }

    // ---------------------------------------------------------------------------------------------- camera

    /// <summary>Glide the camera to a named shot. Unknown names are ignored, so a tab without a shot stays put.</summary>
    public void ShowShot(string name, bool instant = false)
    {
        if (!_def.Shots.TryGetValue(name, out StageDef.Shot? s))
            return;
        (_fromPos, _fromLook, _fromFov, _fromFocus, _fromRoll) = (_pos, _look, _fov, _focus, _roll);
        (_toPos, _toLook, _toFov, _toFocus, _toRoll) = (StageDef.V(s.Pos), StageDef.V(s.Look), s.Fov, s.Focus, s.Roll);
        _sway = s.Sway;
        _lens.DofBlurAmount = s.Blur;
        _glide = instant ? 1f : 0f;
        _shot = name;
        if (_quality == Still) StillShot(name, instant);
    }

    public override void _Process(double delta)
    {
        if (_quality < 0)
            return;
        using var _ = Prof.Sample("menustage");
        if (StartShot != "measure" && WantedQuality is var q && q != _wanted && !_building)
        {
            _wanted = q;
            if (Background && q != Still && !_built) BuildLater(); else SetQuality(q);
        }
        float dt = (float)delta;
        _clock += dt;

        _glide = Mathf.Min(1f, _glide + dt / GlideSeconds);
        float k = _glide * _glide * _glide * (_glide * (_glide * 6f - 15f) + 10f);
        // Swing around the player instead of cutting through them: blend the direction and the distance apart.
        Vector3 pivot = new(0f, 1.1f, 0f);
        Vector3 a = _fromPos - pivot, b = _toPos - pivot;
        _pos = a.LengthSquared() > 0.01f && b.LengthSquared() > 0.01f && a.Normalized().Dot(b.Normalized()) > -0.98f
            ? pivot + a.Normalized().Slerp(b.Normalized(), k) * Mathf.Lerp(a.Length(), b.Length(), k)
            : _fromPos.Lerp(_toPos, k);
        _look = _fromLook.Lerp(_toLook, k);
        _fov = Mathf.Lerp(_fromFov, _toFov, k);
        _focus = Mathf.Lerp(_fromFocus, _toFocus, k);
        _roll = Mathf.Lerp(_fromRoll, _toRoll, k);

        Vector2 size = GetViewport().GetVisibleRect().Size;
        Vector2 want = CaptureDir is null && size.X > 0
            ? (GetViewport().GetMousePosition() / size * 2f - Vector2.One).Clamp(-Vector2.One, Vector2.One)
            : StartShot == "tour" ? new Vector2(Mathf.Sin(_clock * 1.3f), Mathf.Sin(_clock * 0.9f) * 0.6f) : Vector2.Zero;
        _mouse = _mouse.Lerp(want, 1f - Mathf.Exp(-dt * 3.5f));

        if (_quality == Still || _camera is null)
        {
            if (_building && _camera is not null)
                _camera.LookAtFromPosition(_pos, _look, Vector3.Up);
            MoveStills(k);
            return;
        }
        if (_reveal > 0f)
        {
            _reveal = Mathf.Max(0f, _reveal - dt / 0.7f);
            MoveStills(1f);
            if (_reveal <= 0f) DropStills();
        }

        _camera.Position = _pos;
        _camera.LookAt(_look, Vector3.Up);
        // Mouse and breathing move the camera sideways and re-aim it at the subject, so near things slide
        // against far things; a pure rotation would only pan the picture.
        float breathe = Mathf.Sin(_clock * 0.23f) * 0.012f;
        Vector3 off = _camera.Basis.X * (_mouse.X * 0.10f * _sway + breathe)
                    + _camera.Basis.Y * (-_mouse.Y * 0.05f * _sway + Mathf.Sin(_clock * 0.31f) * 0.006f);
        _camera.Position = _pos + off * Mathf.Max(1f, (_pos - _look).Length() * 0.35f);
        _camera.LookAt(_look, Vector3.Up);
        _camera.RotateObjectLocal(Vector3.Back, Mathf.DegToRad(_roll));
        _camera.Fov = _fov;
        _lens.DofBlurFarDistance = _focus;
        _lens.DofBlurFarTransition = _focus * 1.6f;

        foreach (var (model, body, def) in _figures)
            PoseFigure(model, body, def, dt * 0.45f);
        foreach (var (light, energy, flicker, phase) in _flickers)
            light.LightEnergy = energy * (1f + flicker * (Mathf.Sin(_clock * 1.7f + phase) * 0.5f + Mathf.Sin(_clock * 4.3f + phase * 2f) * 0.25f));
        foreach (var (mesh, rest, spin, drift) in _debris)
            for (int i = 0; i < rest.Length; i++)
            {
                float turn = spin[i].Length();
                mesh.SetInstanceTransform(i, new Transform3D(
                    new Basis(spin[i] / turn, _clock * turn) * rest[i].Basis,
                    rest[i].Origin + drift[i] * (Mathf.Sin(_clock * 0.11f + i) * 0.5f)));
            }
    }

    public override void _UnhandledKeyInput(InputEvent e)
    {
        if (!Background && e is InputEventKey { Pressed: true, Echo: false } key && key.Keycode is >= Key.Key1 and <= Key.Key9)
        {
            int i = (int)(key.Keycode - Key.Key1);
            if (i < _shotNames.Count)
                ShowShot(_shotNames[i]);
        }
    }

    private async void Capture()
    {
        if (CaptureDir is not null) System.IO.Directory.CreateDirectory(CaptureDir);
        MenuState.Cvars.Set("cl_showfps", "1");   // a debug build shows the readout until the cvar has been touched
        MenuState.Cvars.Set("showfps", "0");
        foreach (Node n in GetTree().Root.FindChildren("*", "", recursive: true, owned: false))
            if (n is VortexArena.Game.Hud.EngineOverlay) n.QueueFree();
        if (StartShot == "measure")
        {
            await Measure();
        }
        else if (StartShot == "scout")
        {
            await Scout();
        }
        else if (StartShot == "tour")
        {
            await Tour();
        }
        else
        {
            foreach (string name in _shotNames)
            {
                if (StartShot != "all" && StartShot != name) continue;
                ShowShot(name, instant: true);
                await Snap(name, 50);
            }
        }
        VortexArena.Main.Quit(GetTree(), 0);
    }

    private async System.Threading.Tasks.Task Snap(string name, int settle)
    {
        for (int i = 0; i < settle; i++)
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        Image img = GetViewport().GetTexture().GetImage();
        img.SavePng(System.IO.Path.Combine(CaptureDir!, name + ".png"));
        GD.Print($"[MenuStage] captured {name}");
    }

    /// <summary>Glide through every shot as the tabs would, with a wandering mouse. Record it with Godot's
    /// <c>--write-movie file.avi --fixed-fps 30</c>.</summary>
    private async System.Threading.Tasks.Task Tour()
    {
        ShowShot(_shotNames[0], instant: true);
        for (int i = 0; i <= _shotNames.Count; i++)
        {
            for (float until = _clock + GlideSeconds + 1.3f; _clock < until;)
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            if (i < _shotNames.Count)
                ShowShot(_shotNames[(i + 1) % _shotNames.Count]);
        }
    }

    /// <summary>Location scouting: stand the player a few metres in front of every spawn point, facing back.</summary>
    private async System.Threading.Tasks.Task Scout()
    {
        BspData? bsp = _assets.ReadBsp($"maps/{_def.Map}.bsp");
        if (bsp is null || _map is null || _camera is null) return;
        _camera.Position = new Vector3(-1.2f, 1.5f, 4.4f);
        int n = 0;
        foreach (var ent in bsp.Entities)
        {
            if (!ent.TryGetValue("classname", out string? cls) || !cls.StartsWith("info_player", StringComparison.Ordinal)
                || !ent.TryGetValue("origin", out string? o)) continue;
            string[] p = o.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            float yaw = ent.TryGetValue("angle", out string? ang) && float.TryParse(ang, inv, out float v) ? v : 0f;
            var at = new System.Numerics.Vector3(float.Parse(p[0], inv), float.Parse(p[1], inv), float.Parse(p[2], inv));
            float rad = Mathf.DegToRad(yaw);
            at += new System.Numerics.Vector3(Mathf.Cos(rad), Mathf.Sin(rad), 0f) * 150f;
            PlaceMap(at, yaw + 180f);
            (_pos, _look, _toPos, _toLook, _fromPos, _fromLook, _toFov, _fromFov, _toFocus, _fromFocus)
                = (new(-1.2f, 1.5f, 4.4f), new(0.9f, 1.5f, 0f), new(-1.2f, 1.5f, 4.4f), new(0.9f, 1.5f, 0f),
                   new(-1.2f, 1.5f, 4.4f), new(0.9f, 1.5f, 0f), 55f, 55f, 40f, 40f);
            GD.Print($"[MenuStage] scout {n}: origin {at.X:F0} {at.Y:F0} {at.Z:F0} yaw {yaw + 180f:F0}");
            await Snap($"{_def.Map}-{n:00}", 12);
            if (++n >= 16) break;
        }
    }

    // ------------------------------------------------------------------------------------------------- set

    private static Shader? _skyShader;

    private void BuildEnvironment()
    {
        ShaderMaterial sky = Own(new ShaderMaterial { Shader = _skyShader ??= new Shader { Code = StageShaders.Sky } });
        _sky = sky;
        AddChild(new WorldEnvironment
        {
            Name = "StageEnvironment",
            Environment = _env = Own(new Godot.Environment
            {
                BackgroundMode = Godot.Environment.BGMode.Sky,
                Sky = Own(new Sky { SkyMaterial = sky, RadianceSize = Sky.RadianceSizeEnum.Size128 }),
                AmbientLightSource = Godot.Environment.AmbientSource.Sky,
                AmbientLightEnergy = 0.7f,
                ReflectedLightSource = Godot.Environment.ReflectionSource.Sky,
                TonemapMode = Godot.Environment.ToneMapper.Aces,
                TonemapExposure = _def.Exposure,
                TonemapWhite = 6f,
                GlowEnabled = true,
                GlowIntensity = 0.55f,
                GlowBloom = 0.02f,
                GlowHdrThreshold = 1.1f,
                GlowBlendMode = Godot.Environment.GlowBlendModeEnum.Screen,
                SsrEnabled = true,
                SsrMaxSteps = 96,
                SsrFadeIn = 0.1f,
                SsrFadeOut = 1.5f,
                SsaoEnabled = true,
                SsaoRadius = 0.7f,
                SsaoIntensity = 2.4f,
                SsilEnabled = true,
                SsilRadius = 3f,
                SsilIntensity = 0.8f,
                VolumetricFogEnabled = _def.Fog > 0f,
                VolumetricFogDensity = _def.Fog,
                VolumetricFogAlbedo = new Color(0.62f, 0.72f, 0.85f),
                VolumetricFogLength = 45f,
                VolumetricFogAnisotropy = 0.35f,
                VolumetricFogAmbientInject = 0.25f,
                FogMode = Godot.Environment.FogModeEnum.Exponential,
                FogDensity = _def.Fog * 0.8f,
                FogLightColor = new Color(0.10f, 0.15f, 0.26f),
                FogSkyAffect = 0f,
                AdjustmentEnabled = true,
                AdjustmentContrast = 1.06f,
                AdjustmentSaturation = 1.05f,
            }),
        });
    }

    private void BuildMap(Prepared set)
    {
        if (_def.Map.Length == 0)
            return;
        // For the case that the prepared geometry cannot be used and the loader starts over.
        string batch = MenuState.Cvars.GetString("r_world_megabatch");
        MenuState.Cvars.Set("r_world_megabatch", "0");
        try
        {
            if (set.Bsp is not null)
                _map = MapLoader.BuildMap(set.Bsp, _assets.Assets, $"maps/{_def.Map}.bsp", preloadedLightmaps: set.Light, preparedGeometry: set.World);
        }
        catch (Exception ex) { GD.PrintErr($"[MenuStage] map '{_def.Map}' build failed: {ex.Message}"); }
        MenuState.Cvars.Set("r_world_megabatch", batch);     // a match loaded later still wants its batches
        if (_map is null)
        {
            GD.PrintErr($"[MenuStage] map '{_def.Map}' is not installed.");
            return;
        }
        PlaceMap(StageDef_Origin(), _def.Yaw, set.Floor);
        // It looks the camera up in the map's own coordinates, and the map has just been moved and turned. Its first look
        // also costs most of a second.
        foreach (Node n in _map.GetChildren())
            if (n is WorldPvsCuller) n.Free();
        // Hold the meshes back until RelightMap: the renderer compiles for every surface that exists, in the scene or
        // not, and here that would be for the materials that are about to be replaced.
        foreach (MeshInstance3D mi in Meshes(_map))
        {
            _held.Add((mi, mi.Mesh!));
            mi.Mesh = null;
        }
        AddChild(_map);
    }

    private readonly List<(MeshInstance3D At, Mesh Mesh)> _held = new();

    /// <summary>Puts the map into the scene one mesh at a time, with materials that can be relit. One, because what
    /// it costs is the graphics driver's work for a new kind of surface, which comes after the step and is not seen in it.</summary>
    private IEnumerable<Action> RelightMap()
    {
        if (_map is null) yield break;
        var swapped = new Dictionary<ulong, Material?>();
        int kept = 0;
        foreach ((MeshInstance3D at, Mesh mesh) in _held)
            yield return () =>
            {
                at.Mesh = mesh;
                Swap(at);
            };
        _held.Clear();
        GD.Print($"[MenuStage] {_def.Map}: {swapped.Count} materials relit, {kept} surfaces left as they were");

        void Swap(MeshInstance3D mi)
        {
            mi.CastShadow = GeometryInstance3D.ShadowCastingSetting.On;
            for (int s = 0; s < (mi.Mesh?.GetSurfaceCount() ?? 0); s++)
            {
                Material? src = mi.GetActiveMaterial(s);
                if (src is null) continue;
                if (!swapped.TryGetValue(src.GetInstanceId(), out Material? dst))
                    swapped[src.GetInstanceId()] = dst = Relight(src, _def.Wetness, C3(_def.BakeTint));
                if (dst is not null) mi.SetSurfaceOverrideMaterial(s, dst);
                else kept++;
            }
        }
    }

    private System.Numerics.Vector3 StageDef_Origin() => new(_def.Origin[0], _def.Origin[1], _def.Origin[2]);

    /// <summary>Put the map around the stage so the player's spot is the origin and they face +Z.</summary>
    private void PlaceMap(System.Numerics.Vector3 origin, float yaw, float? known = null)
    {
        float r = Mathf.DegToRad(yaw);
        var turn = new Basis(Vector3.Up, Mathf.Atan2(-Mathf.Cos(r), -Mathf.Sin(r)));
        Vector3 at = Coords.ToGodot(origin);
        float floor = known ?? FindFloor(at);
        at.Y = floor;
        _map!.Transform = new Transform3D(turn.Scaled(Vector3.One * Metres), turn * (at * -Metres));
    }

    /// <summary><see cref="FindFloor(Vector3)"/> from the map file, for before there are any meshes. Null when there is
    /// only a curved surface below, which the meshes know about.</summary>
    private static float? FindFloor(BspData bsp, System.Numerics.Vector3 at)
    {
        float best = float.NegativeInfinity;
        foreach (BspFace f in bsp.Faces)
        {
            if (f.Type != BspFaceType.Flat && f.Type != BspFaceType.Mesh) continue;
            for (int i = 0; i + 2 < f.IndexCount; i += 3)
            {
                var a = Corner(f, i); var b = Corner(f, i + 1); var c = Corner(f, i + 2);
                // Where the point is in the triangle seen from above.
                float d = (b.Y - c.Y) * (a.X - c.X) + (c.X - b.X) * (a.Y - c.Y);
                if (Mathf.Abs(d) < 1e-4f) continue;
                float u = ((b.Y - c.Y) * (at.X - c.X) + (c.X - b.X) * (at.Y - c.Y)) / d, v = ((c.Y - a.Y) * (at.X - c.X) + (a.X - c.X) * (at.Y - c.Y)) / d;
                if (u < 0f || v < 0f || u + v > 1f) continue;
                float z = u * a.Z + v * b.Z + (1f - u - v) * c.Z;
                if (z <= at.Z + 8f) best = Mathf.Max(best, z);
            }
        }
        return float.IsFinite(best) ? best : null;

        System.Numerics.Vector3 Corner(in BspFace f, int i) => bsp.Vertices[f.FirstVertex + bsp.Triangles[f.FirstIndex + i]].Position;
    }

    /// <summary>Height of the floor under a point in map space (the map's own units).</summary>
    private float FindFloor(Vector3 at)
    {
        Vector3 from = at + Vector3.Up * 8f;
        float best = float.NegativeInfinity;
        foreach (MeshInstance3D mi in Meshes(_map!))
        {
            Aabb box = mi.Transform * mi.GetAabb();
            if (mi.Mesh is null || at.X < box.Position.X || at.X > box.End.X || at.Z < box.Position.Z || at.Z > box.End.Z)
                continue;
            using TriangleMesh? tm = mi.Mesh.GenerateTriangleMesh();
            Godot.Collections.Dictionary? hit = tm?.IntersectRay(mi.Transform.AffineInverse() * from, Vector3.Down);
            if (hit is { Count: > 0 })
                best = Mathf.Max(best, (mi.Transform * (Vector3)hit["position"]).Y);
        }
        return float.IsFinite(best) ? best : at.Y - 24f;
    }

    private Material? Relight(Material src, float wetness, Vector3 bake)
    {
        if (src is StandardMaterial3D std)
        {
            var m = NewSurface(wetness, bake);
            m.SetShaderParameter("albedo_tex", std.AlbedoTexture);
            return std.AlbedoTexture is null || std.Transparency != BaseMaterial3D.TransparencyEnum.Disabled ? null : m;
        }
        if (src is not ShaderMaterial sm || sm.Shader is null)
            return null;
        Texture2D? albedo = Tex(sm, "albedo_tex");
        if (albedo is null)
            return null;
        ShaderMaterial d = NewSurface(wetness, bake);
        d.SetShaderParameter("albedo_tex", albedo);
        if (Tex(sm, "normal_tex") is { } n)
        {
            d.SetShaderParameter("normal_tex", n);
            d.SetShaderParameter("has_normal", true);
            d.SetShaderParameter("norm_rg", sm.GetShaderParameter("norm_rg").AsBool());
        }
        if (Tex(sm, "gloss_tex") is { } g) d.SetShaderParameter("gloss_tex", g);
        if (Tex(sm, "glow_tex") is { } gl) d.SetShaderParameter("glow_tex", gl);
        if (Tex(sm, "lightmap_tex") is { } lm) d.SetShaderParameter("lightmap_tex", lm);
        if (Tex(sm, "shirt_mask") is { } sh) d.SetShaderParameter("shirt_tex", sh);
        if (Tex(sm, "pants_mask") is { } pa) d.SetShaderParameter("pants_tex", pa);
        Variant scale = sm.GetShaderParameter("albedo_uv_scale");
        if (scale.VariantType == Variant.Type.Vector2) d.SetShaderParameter("uv_scale", scale);
        return d;
    }

    private static Texture2D? Tex(ShaderMaterial m, string name) => m.GetShaderParameter(name).AsGodotObject() as Texture2D;
    private static Vector3 C3(float[] a) => new(a[0], a[1], a[2]);

    private static Shader? _surfaceShader;
    private ShaderMaterial NewSurface(float wetness, Vector3 bake)
    {
        ShaderMaterial m = Own(new ShaderMaterial { Shader = _surfaceShader ??= new Shader { Code = StageShaders.Surface } });
        m.SetShaderParameter("noise_tex", _noise);
        m.SetShaderParameter("wetness", wetness);
        m.SetShaderParameter("bake_tint", bake);
        m.SetShaderParameter("glow_tint", Vector3.One * _def.Glow);
        return m;
    }

    private static IEnumerable<MeshInstance3D> Meshes(Node root)
    {
        var stack = new Stack<Node>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            Node n = stack.Pop();
            if (n is MeshInstance3D mi) yield return mi;
            foreach (Node c in n.GetChildren()) stack.Push(c);
        }
    }

    // --------------------------------------------------------------------------------------------- figures

    private void AddFigure(StageDef.Figure f)
    {
        AssetLoader.SkeletalModelParts? parts = _assets.LoadSkeletalModel($"models/player/{f.Model}.iqm", f.Skin);
        if (parts is null) { GD.PrintErr($"[MenuStage] no player model '{f.Model}'"); return; }
        var pm = new PlayerModel { Name = f.Model };
        // Before Setup: a mesh that enters the tree afterwards drops the skeleton Setup attached to it.
        AddChild(pm);
        // Alternate skins ship without the bone table, which names the weapon hand: take the first skin's.
        pm.Setup(parts.Iqm, parts.Root, parts.Groups, parts.Info ?? _assets.LoadModelInfo($"models/player/{f.Model}.iqm"));
        // Player models face +X with their origin 24 units above the feet.
        Basis b = new Basis(Vector3.Up, Mathf.DegToRad(f.Yaw - 90f));
        if (f.Tilt != 0f) b = new Basis(Vector3.Right, Mathf.DegToRad(f.Tilt)) * b;
        pm.Transform = new Transform3D(b.Scaled(Vector3.One * Metres), StageDef.V(f.Pos) + Vector3.Up * 24f * Metres);

        var body = new Entity { Health = 100f, MaxHealth = 100f };
        body.Velocity = new System.Numerics.Vector3(f.Velocity[0], f.Velocity[1], f.Velocity[2]);
        body.ViewPitch = f.AimPitch;
        if (!f.Air) body.Flags |= EntFlags.OnGround;
        if (f.Action != 0) { body.UpperAction = (byte)f.Action; body.AnimActionTime = 0f; }
        PoseFigure(pm, body, f, f.Time);
        _figures.Add((pm, body, f));

        if (f.Weapon.Length > 0)
        {
            if (_assets.LoadModel($"models/weapons/{f.Weapon}.md3") is { } gun && pm.TagWeaponMarker is { } hand)
            {
                gun.Scale = Vector3.One * MenuState.Cvars.GetFloat("cl_player_weapon_scale");
                hand.AddChild(gun);
            }
        }

        foreach (MeshInstance3D mi in Meshes(pm))
        {
            mi.CastShadow = GeometryInstance3D.ShadowCastingSetting.On;
            for (int s = 0; s < (mi.Mesh?.GetSurfaceCount() ?? 0); s++)
                if (mi.GetActiveMaterial(s) is { } src && Relight(src, 0f, Vector3.Zero) is ShaderMaterial m)
                {
                    m.SetShaderParameter("shirt_color", new Color(f.Shirt[0], f.Shirt[1], f.Shirt[2]));
                    m.SetShaderParameter("pants_color", new Color(f.Pants[0], f.Pants[1], f.Pants[2]));
                    m.SetShaderParameter("glow_tint", new Vector3(f.GlowColor[0], f.GlowColor[1], f.GlowColor[2]) * f.Glow);
                    m.SetShaderParameter("metal", 0.65f);
                    m.SetShaderParameter("rough_dry", 0.72f);
                    m.SetShaderParameter("rough_gloss", 0.22f);
                    mi.SetSurfaceOverrideMaterial(s, m);
                }
        }
    }

    private void PoseFigure(PlayerModel pm, Entity body, StageDef.Figure f, float dt)
    {
        bool still = f.Air || f.Action != 0 || body.Velocity != default;
        // Anyone caught mid-move stays caught; only a standing player is allowed to breathe.
        // A step has to be walked into, so the frozen ones use the model's own clips.
        pm.Pose(body, still && _clock > 0f ? 0f : dt, isLocal: true, serverNow: f.Action != 0 ? f.Time : float.NaN, blendTime: 0f,
            proceduralLegs: !still);
    }

    // --------------------------------------------------------------------------------------------- effects

    private void AddLamp(StageDef.Lamp l)
    {
        Light3D light;
        Vector3 pos = StageDef.V(l.Pos);
        if (l.Target is not null)
            light = new SpotLight3D { SpotRange = l.Range, SpotAngle = l.Angle, SpotAttenuation = 1.1f, SpotAngleAttenuation = 0.8f };
        else
            light = new OmniLight3D { OmniRange = l.Range, OmniAttenuation = 1.3f };
        light.LightColor = StageDef.C(l.Color);
        light.LightEnergy = l.Energy;
        light.ShadowEnabled = l.Shadow;
        if (l.Shadow) _shadowLamps.Add(light);
        light.ShadowBlur = 1.6f;
        light.LightSize = l.Size;
        light.LightVolumetricFogEnergy = l.Haze;
        light.Position = pos;
        AddChild(light);
        if (l.Target is not null)
        {
            Vector3 to = StageDef.V(l.Target);
            light.LookAt(to, Mathf.Abs((to - pos).Normalized().Y) > 0.98f ? Vector3.Right : Vector3.Up);
        }
        if (l.Flicker > 0f)
            _flickers.Add((light, l.Energy, l.Flicker, _flickers.Count * 2.1f));
    }

    private static Shader? _blastShader, _sparkShader, _beamShader;

    private MeshInstance3D BlastBox(int mode, float seed, float heat, float thickness, float detail)
    {
        var m = new ShaderMaterial { Shader = _blastShader ??= new Shader { Code = StageShaders.Blast } };
        m.SetShaderParameter("noise_tex", _noise);
        m.SetShaderParameter("mode", mode);
        m.SetShaderParameter("seed", seed);
        m.SetShaderParameter("heat", heat);
        m.SetShaderParameter("thickness", thickness);
        m.SetShaderParameter("detail", detail);
        _blasts.Add(m);
        return new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = Vector3.One * 2f },
            MaterialOverride = m,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
    }

    private void AddBlast(StageDef.Blast b)
    {
        MeshInstance3D box = BlastBox(0, b.Seed, b.Heat, b.Thickness, b.Detail);
        box.Position = StageDef.V(b.Pos);
        box.Scale = Vector3.One * b.Size;
        AddChild(box);
    }

    private void AddRocket(StageDef.Rocket r)
    {
        Vector3 dir = StageDef.V(r.Dir).Normalized();
        Vector3 up = Mathf.Abs(dir.Y) > 0.95f ? Vector3.Right : Vector3.Up;
        Vector3 side = dir.Cross(up).Normalized();
        var frame = new Basis(dir, side.Cross(dir), side);   // +X along the flight path
        Vector3 pos = StageDef.V(r.Pos);
        if (_assets.LoadModel("models/rocket.md3") is { } model)
        {
            model.Transform = new Transform3D(frame.Scaled(Vector3.One * Metres * r.Scale), pos);
            AddChild(model);
            foreach (MeshInstance3D mi in Meshes(model))
                for (int s = 0; s < (mi.Mesh?.GetSurfaceCount() ?? 0); s++)
                    if (mi.GetActiveMaterial(s) is { } src && Relight(src, 0f, Vector3.Zero) is { } m)
                        mi.SetSurfaceOverrideMaterial(s, m);
        }
        MeshInstance3D trail = BlastBox(1, r.Seed, 1.2f, 6f, 1f);
        var scaled = new Basis(dir * (r.Trail * 0.5f), side.Cross(dir) * r.Width, side * r.Width);
        trail.Transform = new Transform3D(scaled, pos - dir * (r.Trail * 0.5f + 0.12f));
        AddChild(trail);
        AddChild(new OmniLight3D
        {
            Position = pos - dir * 0.45f, LightColor = new Color(1f, 0.55f, 0.22f), LightEnergy = 2.2f, OmniRange = 5f,
            LightVolumetricFogEnergy = 1.5f,
        });
    }

    private void AddBeam(StageDef.Beam b)
    {
        Vector3 from = StageDef.V(b.From), to = StageDef.V(b.To), d = to - from;
        float len = d.Length();
        Vector3 y = d / len, x = y.Cross(Mathf.Abs(y.Y) > 0.9f ? Vector3.Right : Vector3.Up).Normalized();
        var frame = new Transform3D(new Basis(x, y, x.Cross(y)), (from + to) * 0.5f);
        Color tint = StageDef.C(b.Color);
        Material Mat(float energy, Color c)
        {
            var m = new ShaderMaterial { Shader = _beamShader ??= new Shader { Code = StageShaders.Beam } };
            m.SetShaderParameter("tint", c);
            m.SetShaderParameter("energy", energy);
            return m;
        }
        AddChild(new MeshInstance3D
        {
            Mesh = new CylinderMesh { TopRadius = b.Radius * 0.6f, BottomRadius = b.Radius * 0.6f, Height = len, RadialSegments = 12 },
            MaterialOverride = Mat(14f, tint.Lerp(Colors.White, 0.55f)), Transform = frame,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        });
        // The coil: a thin tube wound around the core.
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        int turns = Mathf.Max(6, (int)(len * 1.5f)), rings = turns * 14;
        const int seg = 5;
        for (int i = 0; i <= rings; i++)
        {
            float u = i / (float)rings, ang = u * turns * Mathf.Tau;
            float rad = b.Radius * 6.5f * (0.8f + 0.45f * Mathf.Sin(u * 23f));
            var c = new Vector3(Mathf.Cos(ang) * rad, (u - 0.5f) * len, Mathf.Sin(ang) * rad);
            Vector3 outw = new(Mathf.Cos(ang), 0f, Mathf.Sin(ang));
            for (int s = 0; s <= seg; s++)
            {
                float a = s / (float)seg * Mathf.Tau;
                Vector3 n = outw * Mathf.Cos(a) + Vector3.Up * Mathf.Sin(a);
                st.SetNormal(n);
                st.SetUV(new Vector2(s / (float)seg, u));
                st.AddVertex(c + n * b.Radius * 0.38f);
            }
        }
        for (int i = 0; i < rings; i++)
            for (int s = 0; s < seg; s++)
            {
                int p = i * (seg + 1) + s, q = p + seg + 1;
                st.AddIndex(p); st.AddIndex(q); st.AddIndex(p + 1);
                st.AddIndex(p + 1); st.AddIndex(q); st.AddIndex(q + 1);
            }
        AddChild(new MeshInstance3D
        {
            Mesh = st.Commit(), MaterialOverride = Mat(9f, tint), Transform = frame,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        });
        int lights = Mathf.Clamp((int)(len / 3f), 1, 8);
        for (int i = 0; i < lights; i++)
            AddChild(new OmniLight3D
            {
                Position = from.Lerp(to, (i + 0.5f) / lights), LightColor = tint, LightEnergy = 1.1f, OmniRange = 4.5f,
            });
    }

    private void AddSparks(StageDef.Burst b)
    {
        ShaderMaterial m = Own(new ShaderMaterial { Shader = _sparkShader ??= new Shader { Code = StageShaders.Spark } });
        m.SetShaderParameter("rate", b.Rate);
        m.SetShaderParameter("stretch", b.Stretch);
        m.SetShaderParameter("gravity", b.Gravity);
        m.SetShaderParameter("energy", b.Energy);
        var rng = new Random(b.Seed);
        MultiMesh mm = Own(new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D, UseColors = true, UseCustomData = true,
            Mesh = Own(new QuadMesh { Size = Vector2.One }), InstanceCount = b.Count,
        });
        Color tint = StageDef.C(b.Color);
        for (int i = 0; i < b.Count; i++)
        {
            Vector3 dir = Ball(rng).Normalized();
            Vector3 v = dir * b.Speed * (0.25f + 0.75f * rng.NextSingle()) + Vector3.Up * b.Up;
            Vector3 at = StageDef.V(b.Pos) + new Vector3(S(rng) * b.Box[0], S(rng) * b.Box[1], S(rng) * b.Box[2]);
            mm.SetInstanceTransform(i, new Transform3D(Basis.Identity.Scaled(Vector3.One * b.Size * (0.4f + 1.2f * rng.NextSingle())), at));
            mm.SetInstanceColor(i, tint.Lerp(Colors.White, rng.NextSingle() * 0.35f) * (0.35f + rng.NextSingle()));
            mm.SetInstanceCustomData(i, new Color(v.X, v.Y, v.Z, rng.NextSingle()));
        }
        AddChild(new MultiMeshInstance3D
        {
            Multimesh = mm, MaterialOverride = m, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            CustomAabb = new Aabb(StageDef.V(b.Pos) - Vector3.One * 60f, Vector3.One * 120f),
        });
    }

    private void AddDebris(StageDef.Burst b)
    {
        var rng = new Random(b.Seed);
        ShaderMaterial mat = NewSurface(0f, Vector3.Zero);
        mat.SetShaderParameter("albedo_tint", new Vector3(0.10f, 0.10f, 0.11f));
        const int kinds = 4;
        for (int k = 0; k < kinds; k++)
        {
            int n = b.Count / kinds;
            MultiMesh mm = Own(new MultiMesh { TransformFormat = MultiMesh.TransformFormatEnum.Transform3D, Mesh = Own(Rock(rng)), InstanceCount = n });
            var rest = new Transform3D[n];
            var spin = new Vector3[n];
            var drift = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                Vector3 dir = Ball(rng).Normalized();
                if (dir.Y < -0.2f) dir.Y = -dir.Y;
                float reach = Mathf.Pow(rng.NextSingle(), 0.7f) * b.Speed;
                float size = b.Size * Mathf.Lerp(0.25f, 1.6f, Mathf.Pow(rng.NextSingle(), 2.2f));
                Vector3 at = StageDef.V(b.Pos) + dir * (0.6f + reach) * new Vector3(b.Box[0], b.Box[1], b.Box[2]);
                at.Y = Mathf.Max(at.Y, 0.05f);
                rest[i] = new Transform3D(new Basis(Ball(rng).Normalized(), rng.NextSingle() * Mathf.Tau).Scaled(Vector3.One * size), at);
                spin[i] = Ball(rng).Normalized() * (0.03f + rng.NextSingle() * 0.10f);
                drift[i] = dir * 0.05f;
                mm.SetInstanceTransform(i, rest[i]);
            }
            _debris.Add((mm, rest, spin, drift));
            AddChild(new MultiMeshInstance3D { Multimesh = mm, MaterialOverride = mat });
        }
    }

    /// <summary>A flat-shaded chunk of broken masonry: an icosahedron with its corners pushed about.</summary>
    private static ArrayMesh Rock(Random rng)
    {
        float t = 1.618f;
        Vector3[] p =
        {
            new(-1, t, 0), new(1, t, 0), new(-1, -t, 0), new(1, -t, 0), new(0, -1, t), new(0, 1, t),
            new(0, -1, -t), new(0, 1, -t), new(t, 0, -1), new(t, 0, 1), new(-t, 0, -1), new(-t, 0, 1),
        };
        var squash = new Vector3(0.6f + rng.NextSingle() * 0.7f, 0.35f + rng.NextSingle() * 0.5f, 0.6f + rng.NextSingle() * 0.7f);
        for (int i = 0; i < p.Length; i++)
            p[i] = p[i].Normalized() * (0.7f + rng.NextSingle() * 0.6f) * squash;
        int[] f = { 0,11,5, 0,5,1, 0,1,7, 0,7,10, 0,10,11, 1,5,9, 5,11,4, 11,10,2, 10,7,6, 7,1,8, 3,9,4, 3,4,2, 3,2,6, 3,6,8, 3,8,9, 4,9,5, 2,4,11, 6,2,10, 8,6,7, 9,8,1 };
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        for (int i = 0; i < f.Length; i += 3)
        {
            Vector3 a = p[f[i]], b = p[f[i + 2]], c = p[f[i + 1]];
            Vector3 n = (c - a).Cross(b - a).Normalized();
            foreach (Vector3 v in new[] { a, b, c })
            {
                st.SetNormal(n);
                st.SetUV(new Vector2(v.X + v.Y * 0.5f, v.Z + v.Y * 0.5f));
                st.AddVertex(v);
            }
        }
        return st.Commit();
    }

    private static float S(Random r) => r.NextSingle() * 2f - 1f;
    private static Vector3 Ball(Random r)
    {
        while (true)
        {
            var v = new Vector3(S(r), S(r), S(r));
            if (v.LengthSquared() is > 0.01f and <= 1f) return v;
        }
    }

    private const int NoiseSize = 64;

    private static Godot.Collections.Array<Image> NoiseSlices()
    {
        const int n = NoiseSize;
        // "using" is what keeps it alive: in an optimized build nothing else refers to it once the call below has
        // begun, and the collector freed it while the engine was still computing (a crash in release builds only).
        using var gen = new FastNoiseLite
        {
            NoiseType = FastNoiseLite.NoiseTypeEnum.SimplexSmooth, Seed = 7, Frequency = 0.045f,
            FractalType = FastNoiseLite.FractalTypeEnum.Fbm, FractalOctaves = 3,
        };
        return gen.GetSeamlessImage3D(n, n, n);
    }

    private static Texture3D BuildNoise(Godot.Collections.Array<Image> slices)
    {
        const int n = NoiseSize;
        var tex = new ImageTexture3D();
        tex.CreateKept(slices[0].GetFormat(), n, n, slices.Count, false, slices);
        return tex;
    }
}
