using System;
using Godot;
using VortexArena.Common.Config;
using VortexArena.Engine.Simulation;
using Mode = Godot.Viewport.Scaling3DModeEnum;

namespace VortexArena.Game.Client;

/// <summary>Owns the root's 3D buffer settings (<c>r_viewscale</c>, <c>r_upscaler</c>, and live
/// <c>vid_samples</c> MSAA with FSR 2.2 override) for one playable match. Canvas layers and independent
/// portal, water, menu, and editor viewports keep their own output sizes.</summary>
internal sealed class GameRenderScale : IDisposable
{
    private static GameRenderScale? s_active;
    private static bool? s_supportsFsr;

    private readonly Viewport _view;
    private readonly CvarService _cvars;
    private volatile bool _disposed;

    /// <summary>True while a playable match owns the root viewport's 3D render scale and MSAA.</summary>
    public static bool IsActive => s_active is not null;

    // Use the active renderer after driver fallback, never the project preference or GPU vendor.
    // Cached because UI visibility predicates (SettingsData.cs) query this repeatedly.
    public static bool SupportsFsr => s_supportsFsr ??= DisplayServer.GetName() != "headless"
        && RenderingServer.GetCurrentRenderingMethod() == "forward_plus"
        && RenderingServer.GetRenderingDevice() is not null;

    public GameRenderScale(Viewport view, CvarService cvars)
    {
        _view = view;
        _cvars = cvars;
        s_active = this;
        _cvars.Changed += OnChanged;
        Apply();
    }

    private void OnChanged(string name)
    {
        if (!_disposed && name is "r_viewscale" or "r_upscaler" or "vid_samples")
            Callable.From(Apply).CallDeferred(); // shared cvars may be written by the sim thread
    }

    private void Apply()
    {
        if (_disposed || !GodotObject.IsInstanceValid(_view))
            return;

        RenderScaleSettings resolved = RenderScalePolicy.Resolve(
            _cvars.GetFloat("r_viewscale"),
            _cvars.GetFloat("r_upscaler"),
            SupportsFsr);

        Mode mode = resolved.Mode switch
        {
            RenderUpscalerMode.Fsr => Mode.Fsr,
            RenderUpscalerMode.Fsr2 => Mode.Fsr2,
            _ => Mode.Bilinear,
        };

        // FSR2 already anti-aliases; override live vid_samples to Disabled only while FSR2 is active.
        Viewport.Msaa liveMsaa = PictureSettings.CurrentMsaa(_cvars);
        Viewport.Msaa msaa = resolved.DisableMsaa ? Viewport.Msaa.Disabled : liveMsaa;
        if (_view.Scaling3DScale == resolved.Scale && _view.Scaling3DMode == mode && _view.Msaa3D == msaa)
            return;
        Set(resolved.Scale, mode, msaa);
        GD.Print($"[video] game 3D {resolved.Scale:P0} {(resolved.Scale == 1 ? "native" : mode.ToString())} ({RenderingServer.GetCurrentRenderingMethod()})");
    }

    private void Set(float scale, Mode mode, Viewport.Msaa msaa)
    {
        _view.Msaa3D = msaa;
        _view.Scaling3DMode = mode;
        _view.Scaling3DScale = scale;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _cvars.Changed -= OnChanged;
        if (ReferenceEquals(s_active, this))
            s_active = null;
        if (GodotObject.IsInstanceValid(_view))
            Set(1f, Mode.Bilinear, PictureSettings.CurrentMsaa(_cvars));
    }
}
