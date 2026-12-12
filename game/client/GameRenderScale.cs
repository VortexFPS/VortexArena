using System;
using Godot;
using VortexArena.Engine.Simulation;
using Mode = Godot.Viewport.Scaling3DModeEnum;

namespace VortexArena.Game.Client;

/// <summary>Owns the root's 3D buffer settings for one playable match. Canvas layers and
/// independent portal, water and editor viewports keep their own output sizes.</summary>
internal sealed class GameRenderScale : IDisposable
{
    private readonly Viewport _view;
    private readonly CvarService _cvars;
    private readonly Viewport.Msaa _msaa;
    private readonly Mode _mode;
    private readonly float _scale;
    private bool _disposed;

    // Use the active renderer after driver fallback, never the project preference or GPU vendor.
    public static bool SupportsFsr => DisplayServer.GetName() != "headless"
        && RenderingServer.GetCurrentRenderingMethod() == "forward_plus"
        && RenderingServer.GetRenderingDevice() is not null;

    public GameRenderScale(Viewport view, CvarService cvars)
    {
        _view = view;
        _cvars = cvars;
        _msaa = view.Msaa3D;
        _mode = view.Scaling3DMode;
        _scale = view.Scaling3DScale;
        _cvars.Changed += OnChanged;
        Apply();
    }

    private void OnChanged(string name)
    {
        if (name is "r_viewscale" or "r_upscaler")
            Callable.From(Apply).CallDeferred(); // shared cvars may be written by the sim thread
    }

    private void Apply()
    {
        if (_disposed) return;
        float scale = _cvars.GetFloat("r_viewscale");
        if (!float.IsFinite(scale) || scale <= 0) scale = 1;
        scale = Math.Clamp(scale, 0.5f, 1f);
        // FSR2 at 100% still jitters and runs temporal AA. Native must bypass it entirely.
        Mode mode = scale < 1 && SupportsFsr ? _cvars.GetFloat("r_upscaler") switch
        {
            1 => Mode.Fsr,
            2 => Mode.Fsr2,
            _ => Mode.Bilinear
        } : Mode.Bilinear;

        // FSR2 already anti-aliases. Avoid paying for the project's 4x MSAA as well.
        var msaa = mode == Mode.Fsr2 ? Viewport.Msaa.Disabled : _msaa;
        if (_view.Scaling3DScale == scale && _view.Scaling3DMode == mode && _view.Msaa3D == msaa)
            return;
        Set(scale, mode, msaa);
        GD.Print($"[video] game 3D {scale:P0} {(scale == 1 ? "native" : mode.ToString())} ({RenderingServer.GetCurrentRenderingMethod()})");
    }

    private void Set(float scale, Mode mode, Viewport.Msaa msaa)
    {
        _view.Msaa3D = msaa;
        _view.Scaling3DMode = mode;
        _view.Scaling3DScale = scale;
    }

    public void Dispose()
    {
        _disposed = true;
        _cvars.Changed -= OnChanged;
        Set(_scale, _mode, _msaa);
    }
}
