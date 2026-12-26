using Godot;

namespace VortexArena.Game.Client;

/// <summary>
/// Central visibility toggle for overlay <see cref="CanvasLayer"/>s (console, profiler, motion blur,
/// reticle, chat prompt, mod layer, join notices, etc.). Keeps <see cref="CanvasLayer"/> attached to
/// its <see cref="Viewport"/> so Godot's child-order stacking updates never emit missing-canvas errors,
/// while ensuring inactive overlays skip all 2D item culling and drawing.
/// </summary>
public static class CanvasLayerDetach
{
    public static void SetActive(CanvasLayer? layer, bool active)
    {
        if (layer is null || !GodotObject.IsInstanceValid(layer))
            return;

        if (layer.Visible != active)
            layer.Visible = active;
    }
}
