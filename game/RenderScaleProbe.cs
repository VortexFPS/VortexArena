#if DEBUG
using System;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using VortexArena.Game.Menu;
using Mode = Godot.Viewport.Scaling3DModeEnum;

namespace VortexArena.Game;

// Debug scene only. Exercise the actual match, config store and renderer, using an isolated profile.
public partial class RenderScaleProbe : Node
{
    private partial class BufferProbe : CompositorEffect
    {
        public volatile string Last = "";
        public override void _RenderCallback(int type, RenderData data)
        {
            // Release our RefCounted wrapper here. A later GC would drop the last device
            // resource reference on the wrong thread after the viewport has been freed.
            using var buffers = (RenderSceneBuffersRD)data.GetRenderSceneBuffers();
            Last = $"{buffers.GetInternalSize()} -> {buffers.GetTargetSize()} {buffers.GetScaling3DMode()}";
        }
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    public override async void _Ready()
    {
        try
        {
            Require(OS.GetEnvironment(UserPaths.OverrideEnvVar).EndsWith("/scale-probe", StringComparison.Ordinal),
                "Use a disposable VORTEX_USERDIR ending in /scale-probe");
            if (OS.GetCmdlineArgs().Contains("--scale-static"))
            {
                BuildFixture();
                using (new Client.GameRenderScale(GetWindow(), MenuState.Cvars))
                    await Run();
                Require(GetWindow().Scaling3DScale == 1 && GetWindow().Msaa3D == Viewport.Msaa.Msaa4X, "restore");
            }
            else
            {
                AddChild(new Main());
                for (int i = 0; i < 600 && !CaptureGate.Ready; i++)
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                Require(CaptureGate.Ready, "No spawned camera");
                await Run();
            }
            if (GetWindow().GetCamera3D() is { } camera)
                camera.Compositor = null;
            await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
            GD.Print("[scale-probe] PASS");
            GetTree().Quit();
        }
        catch (Exception ex)
        {
            GD.PushError(ex.ToString());
            GetTree().Quit(1);
        }
    }

    // Fixed camera and pixel grid for apples-to-apples stills without waiting on a server or model warmup.
    private void BuildFixture()
    {
        Common.Gameplay.GameRegistries.Bootstrap();
        WorldTint.EnsureRegistered();
        MenuState.Boot("res://data");
        var c = MenuState.Cvars;
        c.Set("vid_fullscreen", "0");
        c.Set("vid_width", "960");
        c.Set("vid_height", "540");
        c.Set("gl_texturecompression", "0");
        ClientSettings.ApplyVideo();
        var bsp = Formats.Bsp.BspReader.Read(MenuState.Vfs!.ReadBytes("maps/fuse.bsp"));
        AddChild(MapLoader.BuildMap(bsp, MenuState.SharedAssets!.Assets, "fuse"));
        var spawn = MapLoader.SpawnPoints(bsp).First();
        AddChild(new Camera3D
        {
            Position = Coords.ToGodot(spawn.origin) + Vector3.Up * 24,
            RotationDegrees = new Vector3(0, spawn.angle - 90, 0),
            Near = 1, Far = 10000, Current = true
        });
        AddChild(new Label { Text = "FUSE   /   Canvas 1 px", Position = new Vector2(16, 10) });
        for (int x = 16; x < 144; x++)
            AddChild(new ColorRect { Position = new Vector2(x, 40), Size = new Vector2(1, 8),
                Color = x % 2 == 0 ? Colors.Black : Colors.White });
    }

    private async Task Run()
    {
        Window view = GetWindow();
        var c = MenuState.Cvars;
        bool editor = Array.IndexOf(OS.GetCmdlineArgs(), "editor") >= 0;
        bool forward = RenderingServer.GetCurrentRenderingMethod() == "forward_plus";
        BufferProbe? probe = null;
        if (forward)
        {
            probe = new BufferProbe { EffectCallbackType = CompositorEffect.EffectCallbackTypeEnum.PostTransparent };
            view.GetCamera3D().Compositor = new Compositor { CompositorEffects = new() { probe } };
        }

        async Task Check(string label, float scale, Mode mode)
        {
            for (int i = 0; i < 12; i++)
                await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
            using var image = view.GetTexture().GetImage();
            GD.Print($"[scale-probe] {label} {image.GetSize()} {view.Scaling3DScale} {view.Scaling3DMode} buffers {probe?.Last}");
            if (OS.GetCmdlineArgs().Contains("--scale-static"))
                for (int x = 16; x < 144; x++)
                    Require(image.GetPixel(x, 44).R == x % 2, "canvas 1 px stripes");
            Require(image.GetSize() == view.Size && view.Scaling3DScale == scale && view.Scaling3DMode == mode, label);
            Require(view.Msaa3D == (mode == Mode.Fsr2 ? Viewport.Msaa.Disabled : Viewport.Msaa.Msaa4X), "MSAA");
            if (probe != null)
            {
                var size = new Vector2I((int)(view.Size.X * scale), (int)(view.Size.Y * scale));
                Require(probe.Last.StartsWith($"{size} -> {view.Size} ", StringComparison.Ordinal), probe.Last);
                if (scale < 1) Require(probe.Last.EndsWith($" {mode}", StringComparison.Ordinal), probe.Last);
            }
            Require(image.SavePng(UserPaths.Resolve(label + ".png")) == Error.Ok, "capture failed");
        }

        if (editor)
        {
            Require(c.GetFloat("r_viewscale") == 0.67f && c.GetFloat("r_upscaler") == 2, "saved boot preferences");
            await Check("editor", 1, Mode.Bilinear);
            return;
        }

        Require(c.GetFloat("r_upscaler") == 1, "default upscaler is FSR 1");
        c.Set("r_viewscale", "1");
        await Check("native", 1, Mode.Bilinear);
        c.Set("r_viewscale", "0.67");
        await Check("spatial", 0.67f, forward ? Mode.Fsr : Mode.Bilinear);
        c.Set("r_upscaler", "0");
        await Check("bilinear", 0.67f, Mode.Bilinear);
        c.Set("r_upscaler", "2");
        await Check("temporal", 0.67f, forward ? Mode.Fsr2 : Mode.Bilinear);
        bool match = !OS.GetCmdlineArgs().Contains("--scale-static");
        if (match)
        {
            MenuCommand.Run("directmenu videosettings");
            await Check("video", 0.67f, forward ? Mode.Fsr2 : Mode.Bilinear);
        }
        view.Size = new Vector2I(800, 500);
        await Check("resize", 0.67f, forward ? Mode.Fsr2 : Mode.Bilinear);
        Require(view.Size == new Vector2I(800, 500), "window resize");
        if (match) MenuCommand.Run("closemenu videosettings");
        // Save a non-default upscaler ("2") because SaveUserConfig omits cvars equal to their default ("1").
        MenuState.SaveUserConfig();
        c.Set("r_viewscale", "invalid");
        c.Set("r_upscaler", "0");
        await Check("reset", 1, Mode.Bilinear);
        MenuState.LoadUserConfig();
        Require(c.GetFloat("r_upscaler") == 2, "saved upscaler");
        await Check("saved", 0.67f, forward ? Mode.Fsr2 : Mode.Bilinear);
    }
}
#endif
