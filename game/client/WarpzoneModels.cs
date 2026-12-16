using System.Collections.Generic;
using Godot;
using VortexArena.Game.Loaders;
using VortexArena.Common.Gameplay;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Client;

/// <summary>Draw each crossing mesh twice, sharing its live skin, pose and material.
/// The two world-space clip planes keep complementary halves in their own rooms.</summary>
internal sealed class WarpzoneModels
{
    private static readonly StringName Plane = "warp_plane";
    private readonly List<MeshInstance3D> _halves = new();
    private readonly Dictionary<MeshInstance3D, MeshInstance3D> _copies = new();
    private readonly HashSet<MeshInstance3D> _used = new();
    private readonly List<MeshInstance3D> _expired = new();
    public bool Active => _copies.Count != 0;

    private static Vector4 Clip(NVec3 normal, NVec3 point)
    {
        Vector3 n = Coords.ToGodot(normal);
        return new(n.X, n.Y, n.Z, -NVec3.Dot(normal, point));
    }

    public List<MeshInstance3D> Draw(Node3D root, List<MeshInstance3D> meshes, WarpzoneTransform t)
    {
        _halves.Clear();
        Vector3 Rotate(Vector3 v) => Coords.ToGodot(t.Rotate(Coords.ToQuake(v)));
        var rotation = new Basis(Rotate(Vector3.Right), Rotate(Vector3.Up), Rotate(Vector3.Back));
        var warp = new Transform3D(rotation, Coords.ToGodot(t.TransformOrigin(default)));
        foreach (var source in meshes)
        {
            if (!GodotObject.IsInstanceValid(source) || !source.IsVisibleInTree() || source.Mesh is null)
                continue;
            if (!_copies.TryGetValue(source, out var copy))
            {
                copy = new MeshInstance3D { Name = "WarpHalf", Mesh = source.Mesh, Skin = source.Skin };
                root.AddChild(copy);
                if (source.Skin != null && source.GetNodeOrNull<Skeleton3D>(source.Skeleton) is { } skeleton)
                    copy.Skeleton = copy.GetPathTo(skeleton);
                copy.SetInstanceShaderParameter(PlayerSkinShader.GridLitUniform, 1f);
                _copies.Add(source, copy);
            }
            _used.Add(source);
            copy.GlobalTransform = warp * source.GlobalTransform;
            copy.Layers = source.Layers;
            copy.Transparency = source.Transparency;
            copy.CastShadow = source.CastShadow;
            copy.MaterialOverride = source.MaterialOverride;
            copy.MaterialOverlay = source.MaterialOverlay;
            copy.CustomAabb = source.CustomAabb;
            if (copy.Mesh != source.Mesh) copy.Mesh = source.Mesh;
            for (int i = 0; i < source.GetSurfaceOverrideMaterialCount(); i++)
                copy.SetSurfaceOverrideMaterial(i, source.GetSurfaceOverrideMaterial(i));
            _halves.Add(copy);
            source.SetInstanceShaderParameter(Plane, Clip(t.InForward, t.InOrigin));
            copy.SetInstanceShaderParameter(Plane, Clip(t.OutForward, t.OutOrigin));
        }
        return _halves;
    }

    public void EndFrame()
    {
        foreach (var (source, copy) in _copies)
        {
            if (_used.Contains(source)) continue;
            if (GodotObject.IsInstanceValid(source)) source.SetInstanceShaderParameter(Plane, Vector4.Zero);
            copy.Visible = false;
            copy.QueueFree();
            _expired.Add(source);
        }
        foreach (var key in _expired) _copies.Remove(key);
        _halves.Clear();
        _expired.Clear();
        _used.Clear();
    }
}
