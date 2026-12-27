using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Godot;

namespace VortexArena.Game.Menu.Stage;

/// <summary>
/// How much work the menu scene is allowed to be. <c>cl_menu_stage_quality</c>: 0 still pictures, 1 low, 2 medium,
/// 3 high. Low to high draw the same live scene with fewer or more effects. Still loads no map at all: it shows a
/// saved picture of each camera shot (<c>menu/stage/&lt;shot&gt;.jpg</c>), fades between them and lets the mouse
/// move them a little. Still is also what a player sees when the scene's map is not installed.
/// </summary>
public sealed partial class MenuStage
{
    public const string QualityCvar = "cl_menu_stage_quality";
    public const int Still = 0, Low = 1, Medium = 2, High = 3;

    private readonly List<Light3D> _shadowLamps = new();
    private readonly List<ShaderMaterial> _blasts = new();
    private Godot.Environment? _env;
    private CanvasLayer? _stills;
    private TextureRect? _stillFrom, _stillTo;
    private string _shot = "";
    private int _quality = -1;
    private bool _built, _building, _released, _counted;
    private float _reveal;                          // what is left of the picture fading off the live scene
    // Shared by every stage: the menu can put up a new one in the frame the old one goes, and what is remembered
    // here has to be the game's own settings, never those of another stage.
    private static int s_alive;
    private static (Viewport.Msaa Msaa, bool Taa, Viewport.ScreenSpaceAAEnum Fxaa, int Atlas, float Scale,
        Viewport.Scaling3DModeEnum Mode, bool Disable3D)? s_before;

    private static int s_live;                      // the quality the live scene was last set to

    private static int WantedQuality => Mathf.Clamp((int)MenuState.Cvars.GetFloat(QualityCvar), Still, High);

    /// <summary>Switch the scene to a quality, building it first if this is the first time it is drawn live.</summary>
    private void SetQuality(int q)
    {
        if (q == _quality)
            return;
        Viewport vp = GetViewport();
        // The match draws into this same viewport, so what it was set to is put back when the scene goes away.
        s_before ??= (vp.Msaa3D, vp.UseTaa, vp.ScreenSpaceAA, vp.PositionalShadowAtlasSize, vp.Scaling3DScale, vp.Scaling3DMode, vp.Disable3D);
        if (q != Still && !_built)
        {
            BuildScene();
            if (_map is null && _def.Map.Length > 0)
                q = Still;
        }
        bool reveal = Background && _quality == Still && q != Still && _stills is not null;
        _quality = q;
        SetLive3D(q != Still);
        vp.Disable3D = q == Still;
        if (reveal) _reveal = 1f; else ShowStill(q == Still);
        if (q == Still || _env is null)
            return;
        SetEffects(vp, _env, q);
        for (int i = 0; i < _shadowLamps.Count; i++)
            _shadowLamps[i].ShadowEnabled = q >= Medium || i == 0;
        foreach (ShaderMaterial m in _blasts)
            m.SetShaderParameter("steps", q == High ? 56 : q == Medium ? 36 : 22);
        GD.Print($"[MenuStage] quality {q}");
    }

    private void SetEffects(Viewport vp, Godot.Environment env, int q)
    {
        vp.Msaa3D = SceneSamples(q, s_before?.Msaa ?? vp.Msaa3D);
        s_live = q;
        vp.UseTaa = q >= Medium;
        vp.ScreenSpaceAA = q == Low ? Viewport.ScreenSpaceAAEnum.Fxaa : Viewport.ScreenSpaceAAEnum.Disabled;
        vp.PositionalShadowAtlasSize = q == Low ? 2048 : 4096;
        vp.Scaling3DMode = q == Low ? Viewport.Scaling3DModeEnum.Fsr : Viewport.Scaling3DModeEnum.Bilinear;
        vp.Scaling3DScale = q == Low ? 0.77f : 1f;

        env.SsrEnabled = q >= Medium;
        env.SsrMaxSteps = q == High ? 96 : 40;
        env.SsaoEnabled = q >= Medium;
        env.SsilEnabled = q == High;
        env.VolumetricFogEnabled = q >= Medium && _def.Fog > 0f;
        // Low swaps the lit haze for plain distance fog, so the far wall still sits back.
        env.FogEnabled = q == Low && _def.Fog > 0f;
    }

    /// <summary>Set the size the world is drawn at (r_viewscale). While the scene is up that is what the viewport
    /// goes back to afterwards: the scene has its own.</summary>
    public static void WorldScale(Viewport vp, float scale)
    {
        // FidelityFX Super Resolution keeps edges sharper than a plain enlargement, on the renderer that has it.
        var mode = scale < 1f && RenderingServer.GetCurrentRenderingMethod() == "forward_plus"
            ? Viewport.Scaling3DModeEnum.Fsr : Viewport.Scaling3DModeEnum.Bilinear;
        if (s_before is { } b) s_before = b with { Scale = scale, Mode = mode };
        else (vp.Scaling3DScale, vp.Scaling3DMode) = (scale, mode);
    }

    /// <summary>Set the anti-aliasing of the world (vid_samples). The scene never uses more than its quality is
    /// meant to cost, and none when the player turned it off.</summary>
    public static void WorldSamples(Viewport vp, Viewport.Msaa samples)
    {
        if (s_before is not { } b) { vp.Msaa3D = samples; return; }
        s_before = b with { Msaa = samples };
        vp.Msaa3D = SceneSamples(s_live, samples);
    }

    private static Viewport.Msaa SceneSamples(int quality, Viewport.Msaa chosen) =>
        quality == High || chosen < Viewport.Msaa.Msaa2X ? chosen : Viewport.Msaa.Msaa2X;

    public override void _ExitTree() => Release();

    /// <summary>Stop drawing and give the viewport its own settings back, now rather than when the node is freed: a
    /// match that starts loading this frame reads them.</summary>
    public void Release()
    {
        if (_released)
            return;
        _released = true;
        SetWarmPause(false);
        SetLive3D(false);
        Visible = false;
        DropStills();
        SetProcess(false);
        FreeResources();
        if (_counted) s_alive--;
        if (s_alive <= 0)
        {
            ClearCachedStageWorld();
            ClientSettings.SetMenuScene(MenuState.Cvars, false);
        }
        if (s_alive > 0 || s_before is not { } b)
            return;
        Viewport vp = GetViewport();
        (vp.Msaa3D, vp.UseTaa, vp.ScreenSpaceAA, vp.PositionalShadowAtlasSize, vp.Scaling3DScale, vp.Scaling3DMode, vp.Disable3D)
            = (b.Msaa, b.Taa, b.Fxaa, b.Atlas, b.Scale, b.Mode, b.Disable3D);
        s_before = null;
    }

    // --------------------------------------------------------------------------------------- still pictures

    private void DropStills()
    {
        _reveal = 0f;
        if (_stills is null) return;
        // Pictures of 8 MB each: let go of them now instead of when the collector gets there.
        foreach (TextureRect? r in new[] { _stillFrom, _stillTo })
            if (r?.Texture is { } t) { r.Texture = null; if (IsInstanceValid(t)) t.Dispose(); }
        _stills.QueueFree();
        (_stills, _stillFrom, _stillTo) = (null, null, null);
    }

    private void ShowStill(bool on)
    {
        if (!on) { DropStills(); return; }
        if (_stills is null)
        {
            AddChild(_stills = new CanvasLayer { Name = "Stills", Layer = -10 });
            _stills.AddChild(_stillFrom = Picture());
            _stills.AddChild(_stillTo = Picture());
        }
        if (_shot.Length > 0) StillShot(_shot, instant: true);
    }

    private static TextureRect Picture() => new()
    {
        ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
        StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered,
        MouseFilter = Control.MouseFilterEnum.Ignore,
    };

    private void StillShot(string name, bool instant)
    {
        if (_stillFrom is null || _stillTo is null)
            return;
        Texture2D? next = StillTexture(name);
        if (next is null)
            return;
        Texture2D? gone = _stillFrom.Texture, shown = _stillTo.Texture;
        _stillFrom.Texture = instant ? next : shown;
        _stillTo.Texture = next;
        // A 1080p picture is 8 MB of video memory, so let go of it now instead of when the collector gets there.
        if (gone != _stillFrom.Texture) gone?.Dispose();
        if (instant && shown != gone) shown?.Dispose();
    }

    private Texture2D? StillTexture(string name)
    {
        byte[]? bytes = null;
        if (DefFile is not null)
        {
            string near = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(DefFile) ?? "", "stage", name + ".jpg");
            if (System.IO.File.Exists(near)) bytes = System.IO.File.ReadAllBytes(near);
        }
        string path = $"menu/stage/{name}.jpg";
        if (bytes is null && SharedVfs!.Exists(path)) bytes = SharedVfs.ReadBytes(path);
        var img = new Image();
        if (bytes is null || img.LoadJpgFromBuffer(bytes) != Error.Ok)
        {
            GD.PrintErr($"[MenuStage] no still picture for '{name}'");
            return null;
        }
        return ImageTexture.CreateFromImage(img);
    }

    private void MoveStills(float fade)
    {
        if (_stillFrom is null || _stillTo is null)
            return;
        // Drawn 3% too large, so the mouse and the breathing have somewhere to go.
        Vector2 size = GetViewport().GetVisibleRect().Size, extra = size * 0.03f;
        Vector2 off = (_mouse * _sway).Clamp(-Vector2.One, Vector2.One) * 0.8f
                    + new Vector2(Mathf.Sin(_clock * 0.23f), Mathf.Sin(_clock * 0.31f)) * 0.12f;
        foreach (TextureRect r in new[] { _stillFrom, _stillTo })
        {
            r.Size = size + extra;
            r.Position = extra * -0.5f - off * extra * 0.5f;
        }
        _stillFrom.Visible = _reveal <= 0f;
        _stillTo.Modulate = new Color(1f, 1f, 1f, _reveal > 0f ? _reveal : fade);
    }

    // ------------------------------------------------------------------------------------------ measurement

    /// <summary><c>--menu-stage measure</c>: draw every shot at every quality with no frame limit, print the
    /// median graphics-card and processor time of each and quit. Compare release builds only.</summary>
    private async System.Threading.Tasks.Task Measure()
    {
        const int settle = 40, samples = 60;
        Rid vp = GetViewport().GetViewportRid();
        RenderingServer.ViewportSetMeasureRenderTime(vp, true);
        DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled);
        MenuState.Cvars.Set("vid_vsync", "0");
        Vector2I px = DisplayServer.WindowGetSize();
        GD.Print($"[MenuStage] measure {px.X}x{px.Y} {RenderingServer.GetVideoAdapterName()} debug={OS.IsDebugBuild()}");
        GD.Print("[MenuStage] measure quality shot gpu_ms render_cpu_ms frame_ms frame_p99_ms video_mb");
        // Still first: its memory is only its own until the live scene has been built.
        for (int q = Still; q <= High; q++)
        {
            SetQuality(q);
            foreach (string name in _shotNames)
            {
                ShowShot(name, instant: true);
                for (int i = 0; i < settle; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                var gpu = new List<double>();
                var cpu = new List<double>();
                var frame = new List<double>();
                ulong last = Time.GetTicksUsec();
                for (int i = 0; i < samples; i++)
                {
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                    ulong now = Time.GetTicksUsec();
                    frame.Add((now - last) / 1000.0);
                    last = now;
                    gpu.Add(RenderingServer.ViewportGetMeasuredRenderTimeGpu(vp));
                    cpu.Add(RenderingServer.ViewportGetMeasuredRenderTimeCpu(vp));
                }
                double At(List<double> l, double p) => l.OrderBy(v => v).ElementAt((int)((l.Count - 1) * p));
                ulong mem = RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.VideoMemUsed) / 1048576;
                GD.Print(string.Create(CultureInfo.InvariantCulture,
                    $"[MenuStage] measure {q} {name} {At(gpu, 0.5):F2} {At(cpu, 0.5):F2} {At(frame, 0.5):F2} {At(frame, 0.99):F2} {mem}"));
            }
        }
        RenderingServer.ViewportSetMeasureRenderTime(vp, false);
    }
}
