using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Net;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Client;

/// <summary>Draw the inline meshes at the same accepted snapshot as the collision proxies.
/// Meshes belong to the map, instances to net IDs. Uses transformed mesh world AABBs for conservative
/// multi-frustum + PVS culling (never relying on the brush pivot, which is often zero).</summary>
internal sealed partial class MapBrushModels : Node3D
{
    private sealed class Instance(MeshInstance3D node, string model, Aabb localAabb)
    {
        public readonly MeshInstance3D Node = node;
        public readonly string Model = model;
        public readonly Aabb LocalAabb = localAabb;
        public Aabb WorldAabb = localAabb;
        public bool WorldAabbValid;
        public bool CulledHidden;
        public NVec3 Origin, Angles;
        public byte Scale;
        public MapBgmModels.ModelFade? Fade;
    }

    private readonly Dictionary<string, (ArrayMesh Mesh, Aabb LocalAabb)> _meshes = new();
    private readonly Dictionary<int, Instance> _instances = new();
    private readonly Dictionary<Shader, Shader?> _fadeShaders = new();
    private readonly List<int> _removed = new();

    internal int Count => _meshes.Count;

    /// <summary>Render layers and shadow casting of every instance, so a door is lit like the wall around it.</summary>
    internal uint Layers { get; init; } = 1u;
    internal GeometryInstance3D.ShadowCastingSetting CastShadow { get; init; } = GeometryInstance3D.ShadowCastingSetting.Off;

    internal void Add(int index, ArrayMesh mesh) => _meshes.Add($"*{index}", (mesh, mesh.GetAabb()));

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
        if (_removed.Count > 0)
        {
            foreach (int id in _removed) _instances.Remove(id);
            _transformGen++;
        }

        if (states is Dictionary<int, NetEntityState> concreteStates)
        {
            foreach (var (id, state) in concreteStates)
                SyncOneBrush(id, in state);
        }
        else
        {
            foreach (var (id, state) in states)
                SyncOneBrush(id, in state);
        }
    }

    private void SyncOneBrush(int id, in NetEntityState state)
    {
        if (!VisiblePose(state) || !_meshes.TryGetValue(state.Model, out var entry)) return;
        if (!_instances.TryGetValue(id, out var instance))
        {
            instance = new Instance(MapLoader.InlineInstance(entry.Mesh), state.Model, entry.LocalAabb);
            instance.Node.Name = $"Brush_{id}";
            instance.Node.Layers = Layers;
            instance.Node.CastShadow = CastShadow;
            _instances.Add(id, instance);
            AddChild(instance.Node);
            _transformGen++;
        }

        if (!instance.WorldAabbValid || instance.Origin != state.Origin || instance.Angles != state.Angles || instance.Scale != state.Scale)
        {
            instance.Origin = state.Origin;
            instance.Angles = state.Angles;
            instance.Scale = state.Scale;
            Basis basis = Coords.EntityBasis(state.Angles, state.Model);
            if (state.Scale != 0)
                basis = basis.Scaled(Vector3.One * NetEntityState.DecodeScale(state.Scale));
            Transform3D xform = new(basis, Coords.ToGodot(state.Origin));
            instance.Node.Transform = xform;
            instance.WorldAabb = TransformAabb(in xform, in instance.LocalAabb);
            instance.WorldAabbValid = true;
            _transformGen++;
        }

        if (state.Alpha != 0)
            instance.Fade ??= new MapBgmModels.ModelFade(instance.Node, _fadeShaders);
        instance.Fade?.SetAlpha(state.Alpha == 0 ? 1f : state.Alpha / 255f);
    }

    private ulong _transformGen = 1;
    private ulong _lastCullTransformGen;
    private ulong _lastCullFrustumSig;
    private int _lastCullCluster = int.MinValue;
    private int _lastCullExtraFrustums = -1;
    private bool _lastCullShadowCasts;

    /// <summary>Conservative per-frame multi-frustum + PVS culling over transformed inline brush AABBs.
    /// Driven centrally from <c>NetGame.PumpManagedChildren</c> after portal/water frustums register and
    /// <see cref="WorldPvsCuller"/> updates this frame's main-view cluster.</summary>
    internal void CullFrame()
    {
        if (_instances.Count == 0 || !CameraFrustumCache.Valid)
            return;

        int extraFrustums = CameraFrustumCache.SecondaryFrustumOverflow ? -1 : CameraFrustumCache.ActiveSecondaryFrustumCount;
        WorldPvsCuller? pvs = extraFrustums == 0 ? WorldPvsCuller.Instance : null;
        bool usePvs = pvs is not null && pvs.CullActive;
        int cluster = usePvs ? pvs!.LastMainCluster : -1;
        bool shadowCasts = ShadowSettings.WorldCasts;
        ulong frustumSig = CameraFrustumCache.MainFrustumSignature;

        // Only skip when no secondary portal/water frustums are active (those can move even if the main camera
        // stands still) and the full main frustum (transform + FOV/aspect/near/far) is unchanged.
        if (extraFrustums == 0
            && _lastCullTransformGen == _transformGen
            && _lastCullCluster == cluster
            && _lastCullExtraFrustums == 0
            && _lastCullShadowCasts == shadowCasts
            && _lastCullFrustumSig == frustumSig)
        {
            return;
        }
        _lastCullTransformGen = _transformGen;
        _lastCullCluster = cluster;
        _lastCullExtraFrustums = extraFrustums;
        _lastCullShadowCasts = shadowCasts;
        _lastCullFrustumSig = frustumSig;

        foreach (Instance inst in _instances.Values)
        {
            if (!inst.WorldAabbValid)
                continue;
            bool hidden = !shadowCasts && CameraFrustumCache.BoxOutsideAllActiveGodot(in inst.WorldAabb, pad: 16f);
            if (!hidden && usePvs)
            {
                Vector3 gMin = inst.WorldAabb.Position;
                Vector3 gMax = inst.WorldAabb.End;
                const float PvsPad = 32f;
                hidden = !pvs!.BoxVisibleFromMainView(
                    new NVec3(gMin.X - PvsPad, -gMax.Z - PvsPad, gMin.Y - PvsPad),
                    new NVec3(gMax.X + PvsPad, -gMin.Z + PvsPad, gMax.Y + PvsPad));
            }
            if (hidden != inst.CulledHidden)
            {
                inst.CulledHidden = hidden;
                inst.Node.Visible = !hidden;
            }
        }
    }

    private static Aabb TransformAabb(in Transform3D xf, in Aabb local)
    {
        Vector3 min = local.Position;
        Vector3 max = local.End;
        Vector3 c = (min + max) * 0.5f;
        Vector3 e = (max - min) * 0.5f;
        Vector3 wc = xf * c;
        Basis b = xf.Basis;
        Vector3 we = new(
            MathF.Abs(b.Row0.X) * e.X + MathF.Abs(b.Row0.Y) * e.Y + MathF.Abs(b.Row0.Z) * e.Z,
            MathF.Abs(b.Row1.X) * e.X + MathF.Abs(b.Row1.Y) * e.Y + MathF.Abs(b.Row1.Z) * e.Z,
            MathF.Abs(b.Row2.X) * e.X + MathF.Abs(b.Row2.Y) * e.Y + MathF.Abs(b.Row2.Z) * e.Z);
        return new Aabb(wc - we, we * 2f);
    }

    private static bool VisiblePose(in NetEntityState state) =>
        state.Alpha != 255 && !string.IsNullOrEmpty(state.Model)
        && float.IsFinite(state.Origin.LengthSquared()) && float.IsFinite(state.Angles.LengthSquared());
}
