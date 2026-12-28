using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Godot;
using VortexArena.Common.MapCameras;
using VortexArena.Common.Menu;
using VortexArena.Engine.Collision;
using VortexArena.Engine.MapCameras;
using VortexArena.Formats.Bsp;
using VortexArena.Game.Client;
using VortexArena.Game.Loaders;
using VortexArena.Game.Menu;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game;

/// <summary>
/// Takes the pictures of a map and quits: <c>--capture-map-media &lt;map&gt; --capture-out &lt;dir&gt;
/// [--capture-preview] [--capture-minimap]</c> (neither flag means both). Writes <c>&lt;map&gt;_preview.jpg</c>, the
/// loading screen's 1920x1080 view from the map's preview camera, and <c>&lt;map&gt;_minimap.png</c> with
/// <c>&lt;map&gt;_minimap.json</c>, the radar's view from above. Only the world is built: no match, player, or HUD.
/// Everything is drawn into viewports of its own, so the size of the window does not matter.
/// <c>tools/capture-map-media.py</c> runs this for many maps; see docs/MAP-MEDIA-PIPELINE.md.
/// </summary>
public partial class MapMediaCapturer : Node
{
    public const int ExitFailed = 1, ExitNoMap = 3, ExitNoDisplay = 4;

    private const int PreviewWidth = 1920, PreviewHeight = 1080, MinimapSize = 1024;
    private const float JpegQuality = 0.90f;
    // Textures, pipelines and the sky's reflections arrive over several frames, and a frame's length says little.
    private const int SettleFrames = 60;
    private const ulong SettleMsec = 1500;

    public string Map { get; init; } = "";
    public string OutDir { get; init; } = "";
    public bool Preview { get; init; } = true;
    public bool Minimap { get; init; } = true;

    private sealed class CaptureException(string message, int code = ExitFailed) : Exception(message)
    {
        public int Code { get; } = code;
    }

    public override async void _Ready()
    {
        int code = 0;
        try
        {
            await Run();
            GD.Print($"[MapMedia] {Map}: done");
        }
        catch (CaptureException e)
        {
            GD.PrintErr($"[MapMedia] {Map}: {e.Message}");
            code = e.Code;
        }
        catch (Exception e)
        {
            GD.PrintErr($"[MapMedia] {Map}: {e}");
            code = ExitFailed;
        }
        VortexArena.Main.Quit(GetTree(), code);
    }

    private async Task Run()
    {
        if (!MapCameraCatalog.IsPlainName(Map)) throw new CaptureException("not a map name", ExitNoMap);
        if (OutDir.Length == 0) throw new CaptureException("--capture-out <dir> is missing");
        if (MenuState.SharedAssets is not { } assets || MenuState.Vfs is not { } vfs) throw new CaptureException("the game data did not load");
        BspData bsp = assets.ReadBsp($"maps/{Map}.bsp") ?? throw new CaptureException($"maps/{Map}.bsp is not installed", ExitNoMap);
        Directory.CreateDirectory(OutDir);

        MapCameraCatalog? catalog = Preview ? MapCameraCatalog.Load(Map, UserPaths.BaseDir,
            path => vfs.Exists(path) ? Encoding.UTF8.GetString(vfs.ReadBytes(path)) : null) : null;
        PlayableSpace? floor = null;
        if (Minimap || catalog?.Hero is null)
        {
            (floor, catalog) = await Task.Run(() =>
            {
                MapSpace space = MapSpace.FromBsp(Map, bsp);
                PlayableSpace? walked = PlayableSpace.Build(space);
                return (walked, Preview && catalog?.Hero is null ? MapCameraGenerator.Generate(space, walked) : catalog);
            });
        }

        // Last, so that a run without a display still tells whether the map itself can be done.
        if (DisplayServer.GetName() == "headless")
            throw new CaptureException("a picture needs a display: run without --headless, under Xvfb where there is no screen", ExitNoDisplay);

        WorldTint.EnsureRegistered();
        WorldTint.ApplyWorldspawn(bsp);
        // Walls that belong to other modes would stand in the picture.
        IReadOnlySet<int> dropped = MapEntityFilter.DroppedSubmodels(bsp, new MapEntityFilter.GametypeContext("dm", false, false));

        if (Preview) await TakePreview(bsp, assets, dropped, catalog?.Hero ?? throw new CaptureException("no camera to take the preview from"));
        if (Minimap) await TakeMinimap(bsp, assets, dropped, floor ?? throw new CaptureException("no floor to take a minimap of"));
    }

    private async Task TakePreview(BspData bsp, AssetLoader assets, IReadOnlySet<int> dropped, MapCameraPoint from)
    {
        SubViewport view = NewView(PreviewWidth, PreviewHeight);
        var env = new Godot.Environment
        {
            // As NetGame.AddLight, so the picture looks like the match does.
            BackgroundMode = Godot.Environment.BGMode.Sky,
            Sky = SkyboxLoader.TryBuild(bsp, assets.Assets) ?? new Sky { SkyMaterial = new ProceduralSkyMaterial() },
            AmbientLightSource = Godot.Environment.AmbientSource.Sky,
            AmbientLightEnergy = 0.6f,
            TonemapMode = Godot.Environment.ToneMapper.Linear,
            GlowEnabled = true,
            GlowIntensity = 0.8f,
            GlowStrength = 1.0f,
            GlowBloom = 0.05f,
            GlowHdrThreshold = 1.0f,
            GlowBlendMode = Godot.Environment.GlowBlendModeEnum.Screen,
        };
        MapInfo info = new MapInfoBackend(MenuDataBridge.ReadText, MenuDataBridge.ImageExists).Get(Map);
        MapLoader.ApplyMountedMapFog(env, bsp, info.Fog);
        NativeColour.ApplyEnvironment(env);
        view.AddChild(new WorldEnvironment { Environment = env });
        if (!NativeColour.Enabled)
            view.AddChild(new DirectionalLight3D { RotationDegrees = new Vector3(-50f, -30f, 0f), ShadowEnabled = false });

        Common.Math.QMath.AngleVectors(from.Angles, out NVec3 forward, out _, out NVec3 up);
        NVec3? mins = bsp.Models.Length > 0 ? bsp.Models[0].Mins : null, maxs = bsp.Models.Length > 0 ? bsp.Models[0].Maxs : null;
        view.AddChild(new Camera3D
        {
            Transform = Look(from.Origin, forward, up),
            Fov = FirstPersonView.ComputeVerticalFov(from.EffectiveFov, 1f),
            Near = 1f,
            Far = Common.Math.RenderFarClip.Compute(Common.Math.RenderFarClip.DefaultBase, Common.Math.RenderFarClip.DefaultWorld, mins, maxs),
            Current = true,
        });
        view.AddChild(MapLoader.BuildMap(bsp, assets.Assets, Map, dropped));

        using Image picture = await Take(view);
        picture.Convert(Image.Format.Rgb8);
        if (Uniform(picture.GetData(), 3)) throw new CaptureException("the preview came out blank");
        Save($"{Map}_preview.jpg", path => picture.SaveJpg(path, JpegQuality));
        GD.Print($"[MapMedia] {Map}: preview from camera '{from.Id}'");
        view.QueueFree();
    }

    private async Task TakeMinimap(BspData bsp, AssetLoader assets, IReadOnlySet<int> dropped, PlayableSpace floor)
    {
        MinimapProjection projection = floor.Minimap(Map, imageSize: MinimapSize);
        // Drawn at twice the size and shrunk, which keeps thin walkways whole.
        SubViewport view = NewView(MinimapSize * 2, MinimapSize * 2);
        view.TransparentBg = true;
        var env = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.ClearColor,
            AmbientLightSource = Godot.Environment.AmbientSource.Color,
            AmbientLightColor = Colors.White,
            AmbientLightEnergy = 0.6f,
            TonemapMode = Godot.Environment.ToneMapper.Linear,
        };
        NativeColour.ApplyEnvironment(env);
        view.AddChild(new WorldEnvironment { Environment = env });
        view.AddChild(new Camera3D
        {
            Projection = Camera3D.ProjectionType.Orthogonal,
            Size = projection.OrthoSize,
            Transform = Look(projection.Eye, projection.Forward, projection.Up),
            Near = 1f,
            Far = projection.EyeDistance * 2f,
            Current = true,
        });
        BspData open = await Task.Run(() => RoofSlicer.Slice(bsp, floor));
        view.AddChild(MapLoader.BuildMap(open, assets.Assets, Map, dropped));

        using Image picture = await Take(view);
        picture.Convert(Image.Format.Rgba8);
        picture.FixAlphaEdges();   // or the clear surround would darken the outline when shrinking
        picture.Resize(MinimapSize, MinimapSize, Image.Interpolation.Lanczos);
        byte[] pixels = picture.GetData();
        (int clear, int solid) = (0, 0);
        for (int i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] < 16) clear++;
            else if (pixels[i] > 240) solid++;
        }
        if (solid < 1000 || Uniform(pixels, 4)) throw new CaptureException("the minimap came out blank");
        if (clear == 0) throw new CaptureException("the minimap has no clear surround: this renderer did not keep the transparency");
        float gain = PictureLevels.Brighten(pixels);
        using Image done = Image.CreateFromData(MinimapSize, MinimapSize, false, Image.Format.Rgba8, pixels);
        Save($"{Map}_minimap.png", done.SavePng);
        projection.WriteTo(OutDir);
        GD.Print($"[MapMedia] {Map}: minimap {projection.OrthoSize:0} units wide, brightened x{gain:0.00}");
        view.QueueFree();
    }

    private SubViewport NewView(int width, int height)
    {
        var view = new SubViewport
        {
            Size = new Vector2I(width, height),
            OwnWorld3D = true,
            Msaa3D = Viewport.Msaa.Msaa4X,
            UseOcclusionCulling = false,
            HandleInputLocally = false,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Always,
        };
        AddChild(view);
        return view;
    }

    private static Transform3D Look(NVec3 eye, NVec3 forward, NVec3 up) =>
        new(Basis.LookingAt(Coords.ToGodot(forward), Coords.ToGodot(up)), Coords.ToGodot(eye));

    private async Task<Image> Take(SubViewport view)
    {
        ulong from = Time.GetTicksMsec(); // capture-audit: editor map-thumbnail settle timer; never runs during video capture
        for (int i = 0; i < SettleFrames || Time.GetTicksMsec() - from < SettleMsec; i++) // capture-audit: editor map-thumbnail settle timer; never runs during video capture
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        return view.GetTexture().GetImage() is { } image && !image.IsEmpty() ? image
            : throw new CaptureException("the renderer returned no picture");
    }

    /// <summary>Write beside the target first, so a run that is stopped leaves no half picture for the game to load.</summary>
    private void Save(string name, Func<string, Error> write)
    {
        string path = Path.Combine(OutDir, name), partial = Path.Combine(OutDir, "." + name);
        Error error = write(partial);
        if (error != Error.Ok) throw new CaptureException($"could not write {path}: {error}");
        File.Move(partial, path, overwrite: true);
        GD.Print($"[MapMedia] wrote {path}");
    }

    private static bool Uniform(byte[] pixels, int stride)
    {
        byte low = 255, high = 0;
        for (int i = 0; i + 2 < pixels.Length; i += stride)
        {
            low = Math.Min(low, pixels[i + 1]);
            high = Math.Max(high, pixels[i + 1]);
        }
        return high - low < 16;
    }
}
