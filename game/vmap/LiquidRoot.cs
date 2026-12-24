using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Game.Client;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Vmap;

/// <summary>
/// Shows the full-screen passes of the underwater view only while a camera is in or near a pool. One of them reads
/// the picture behind it, and Godot copies the whole picture for that even when the pass covers no pixel.
/// </summary>
public partial class LiquidRoot : Node3D
{
    // The eye may cross this much in a frame before the picture is a frame late.
    private const float Near = 64;
    private readonly List<(NVec3 Min, NVec3 Max)[]> _boxes = new();
    private readonly List<MeshInstance3D> _passes = new();
    private readonly List<ShaderMaterial> _ownedMaterials = new();

    internal void TrackMaterial(ShaderMaterial material) => _ownedMaterials.Add(material);

    public override void _Notification(int what)
    {
        if (what == NotificationPredelete && _ownedMaterials.Count > 0)
        {
            VmapLiquids.UntrackVolumeMaterials(this, _ownedMaterials);
            _ownedMaterials.Clear();
        }
    }

    internal void AddDive(IReadOnlyList<(NVec3 Min, NVec3 Max)> pools, MeshInstance3D pass)
    {
        var boxes = new (NVec3, NVec3)[pools.Count];
        for (int i = 0; i < boxes.Length; i++) boxes[i] = (NVec3.Min(pools[i].Min, pools[i].Max), NVec3.Max(pools[i].Min, pools[i].Max));
        _boxes.Add(boxes);
        _passes.Add(pass);
        AddChild(pass);
    }

    public override void _Ready()
    {
        // After everything that moves the camera.
        ProcessPriority = 1000;
        SetProcess(_passes.Count > 0);
    }

    public override void _Process(double delta)
    {
        using var _ = FrameProfiler.Scope("liquids");
        Camera3D? camera = GetViewport().GetCamera3D();
        for (int i = 0; i < _passes.Count; i++)
        {
            bool wet = camera is not null && Inside(_boxes[i], Coords.ToQuake(camera.GlobalPosition));
            var exits = PortalRenderer.ActiveExitViewsQuake;
            for (int k = 0; k < exits.Count && !wet; k++) wet = Inside(_boxes[i], exits[k]);
            if (_passes[i].Visible != wet) _passes[i].Visible = wet;
        }
    }

    private static bool Inside((NVec3 Min, NVec3 Max)[] boxes, NVec3 eye)
    {
        foreach (var (min, max) in boxes)
            if (eye.X > min.X - Near && eye.Y > min.Y - Near && eye.Z > min.Z - Near &&
                eye.X < max.X + Near && eye.Y < max.Y + Near && eye.Z < max.Z + Near) return true;
        return false;
    }
}
