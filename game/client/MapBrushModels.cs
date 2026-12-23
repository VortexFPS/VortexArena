using System.Collections.Generic;
using Godot;
using VortexArena.Net;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Client;

/// <summary>Draw the inline meshes at the same accepted snapshot as the collision proxies.
/// Meshes belong to the map, instances to net IDs. A pivot (often zero) is not a visibility
/// sample, so leave culling to the transformed mesh bounds, outside the static cell culler.</summary>
internal sealed partial class MapBrushModels : Node3D
{
    private sealed class Instance(MeshInstance3D node, string model)
    {
        public readonly MeshInstance3D Node = node;
        public readonly string Model = model;
        public NVec3 Origin, Angles;
        public byte Scale;
        public MapBgmModels.ModelFade? Fade;
    }

    private readonly Dictionary<string, ArrayMesh> _meshes = new();
    private readonly Dictionary<int, Instance> _instances = new();
    private readonly Dictionary<Shader, Shader?> _fadeShaders = new();
    private readonly List<int> _removed = new();

    internal int Count => _meshes.Count;

    /// <summary>Render layers and shadow casting of every instance, so a door is lit like the wall around it.</summary>
    internal uint Layers { get; init; } = 1u;
    internal GeometryInstance3D.ShadowCastingSetting CastShadow { get; init; } = GeometryInstance3D.ShadowCastingSetting.Off;

    internal void Add(int index, ArrayMesh mesh) => _meshes.Add($"*{index}", mesh);

    internal void Sync(IReadOnlyDictionary<int, NetEntityState> states)
    {
        using var scope = FrameProfiler.Scope("map.brush-sync");
        _removed.Clear();
        foreach (var (id, instance) in _instances)
        {
            if (states.TryGetValue(id, out var state) && instance.Model == state.Model && VisiblePose(state))
                continue;
            instance.Node.Visible = false;
            instance.Node.QueueFree();
            _removed.Add(id);
        }
        foreach (int id in _removed) _instances.Remove(id);

        foreach (var (id, state) in states)
        {
            if (!VisiblePose(state) || !_meshes.TryGetValue(state.Model, out var mesh)) continue;
            if (!_instances.TryGetValue(id, out var instance))
            {
                instance = new Instance(MapLoader.InlineInstance(mesh), state.Model);
                instance.Node.Name = $"Brush_{id}";
                instance.Node.Layers = Layers;
                instance.Node.CastShadow = CastShadow;
                _instances.Add(id, instance);
                AddChild(instance.Node);
            }

            if (instance.Origin != state.Origin || instance.Angles != state.Angles || instance.Scale != state.Scale)
            {
                instance.Origin = state.Origin;
                instance.Angles = state.Angles;
                instance.Scale = state.Scale;
                Basis basis = Coords.EntityBasis(state.Angles, state.Model);
                if (state.Scale != 0)
                    basis = basis.Scaled(Vector3.One * NetEntityState.DecodeScale(state.Scale));
                instance.Node.Transform = new Transform3D(basis, Coords.ToGodot(state.Origin));
            }

            if (state.Alpha != 0)
                instance.Fade ??= new MapBgmModels.ModelFade(instance.Node, _fadeShaders);
            instance.Fade?.SetAlpha(state.Alpha == 0 ? 1f : state.Alpha / 255f);
        }
    }

    private static bool VisiblePose(in NetEntityState state) =>
        state.Alpha != 255 && !string.IsNullOrEmpty(state.Model)
        && float.IsFinite(state.Origin.LengthSquared()) && float.IsFinite(state.Angles.LengthSquared());
}
