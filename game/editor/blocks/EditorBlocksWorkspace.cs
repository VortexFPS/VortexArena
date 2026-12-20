using System;
using Godot;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Editor.Hud;
using VortexArena.Game.Vmap;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Editor.Blocks;

/// <summary>
/// Top-level Blocks workspace Control container mounted in <see cref="EditorHudShell"/> when
/// <see cref="EditorHudShell.ActiveWorkspace"/> is <see cref="EditorWorkspace.Blocks"/> (backlog K4–K8).
///
/// Hosts <see cref="Hud"/> (hotbar, shape strip, crosshair label, status pills, key hint bar) and
/// <see cref="Palette"/> (<c>E</c> modal with materials, shapes, gameplay pieces, lights, and saved builds).
/// Zero <c>_Process</c> nodes: synchronized from <see cref="EditorHudShell.SyncBlocksWorkspace"/>.
/// </summary>
public sealed partial class EditorBlocksWorkspace : Control
{
    private float _hudScale = 1f;
    private Action<string>? _commandSink;

    public EditorBlocksWorkspace()
    {
        Name = "EditorBlocksWorkspace";
        Visible = false;
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        Hud = new EditorBlocksHud();
        AddChild(Hud);

        Palette = new EditorBlocksPalette();
        Palette.OpenChanged += open => PaletteOpenChanged?.Invoke(open);
        AddChild(Palette);
    }

    public EditorBlocksHud Hud { get; }
    public EditorBlocksPalette Palette { get; }

    public bool IsPaletteOpen => Palette.IsOpen;
    public bool HasTextInputFocus => Palette.HasTextInputFocus;

    public Action<string>? CommandSink
    {
        get => _commandSink;
        set
        {
            _commandSink = value;
            Hud.CommandSink = value;
            Palette.CommandSink = value;
        }
    }

    /// <summary>Raised whenever the K5 Block Palette opens or closes.</summary>
    public event Action<bool>? PaletteOpenChanged;

    public void ApplyHudScale(float scale)
    {
        float clamped = EditorHudStyle.ClampScale(scale);
        if (MathF.Abs(_hudScale - clamped) < 0.005f)
            return;
        _hudScale = clamped;
        Hud.ApplyHudScale(_hudScale);
        Palette.ApplyHudScale(_hudScale);
    }

    public void RefreshChrome()
    {
        Hud.RefreshChrome();
        Palette.RefreshChrome();
    }

    public void SetInteractive(bool interactive)
    {
        Hud.SetInteractive(interactive);
    }

    public bool IsPointOverInteractiveChrome(Vector2 screenPos)
    {
        if (!Visible)
            return false;
        if (Palette.IsOpen)
            return true;
        return Hud.IsPointOverInteractiveChrome(screenPos);
    }

    public void TogglePalette(EditorController? controller)
    {
        if (controller is null)
            return;
        Palette.Toggle(controller.Blocks);
    }

    public void SetPaletteOpen(EditorController? controller, bool open)
    {
        if (open)
        {
            if (controller is not null)
                Palette.Open(controller.Blocks);
        }
        else
        {
            Palette.Close();
        }
    }

    public void ClosePalette() => Palette.Close();

    public bool HandlePaletteKey(InputEventKey key)
        => Palette.IsOpen && Palette.HandleKey(key);

    /// <summary>Change-gated sync driven from <see cref="EditorHudShell.SyncBlocksWorkspace"/>.</summary>
    public void Sync(
        bool visible,
        EditorController? controller,
        CvarService? cvars,
        Camera3D? camera,
        bool overlaySuppressed)
    {
        if (!visible || controller is not { Document: { } doc })
        {
            if (Palette.IsOpen)
                Palette.Close();
            if (Visible)
                Visible = false;
            return;
        }

        if (!Visible)
            Visible = true;

        int reachBlocks = 16;
        if (cvars is not null && cvars.Has(EditorCvarRegistry.CvarBlockReach))
            reachBlocks = Math.Clamp((int)MathF.Round(cvars.GetFloat(EditorCvarRegistry.CvarBlockReach)), 2, 32);

        string facing = "N";
        if (camera is not null && GodotObject.IsInstanceValid(camera))
        {
            NVec3 fwd = Coords.ToQuake(-camera.GlobalTransform.Basis.Z);
            facing = FormatCardinal(fwd);
        }

        Hud.Sync(
            state: controller.Blocks,
            aim: controller.BlocksAim,
            blockSize: doc.Blocks.BlockSize,
            totalBlockCount: doc.Blocks.TotalBlockCount,
            reachBlocks: reachBlocks,
            facingCardinal: facing,
            hideCrosshair: overlaySuppressed || Palette.IsOpen);
    }

    private static string FormatCardinal(NVec3 fwd)
    {
        if (MathF.Abs(fwd.X) >= MathF.Abs(fwd.Y))
            return fwd.X >= 0f ? "East (+X)" : "West (-X)";
        return fwd.Y >= 0f ? "North (+Y)" : "South (-Y)";
    }
}
