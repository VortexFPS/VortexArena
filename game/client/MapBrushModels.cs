using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Gameplay;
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
        public bool FadedHidden;
        public float SnapshotAlpha = 1f;
        public float LastEffectiveAlpha = 1f;
        public WallDistanceFade? DistanceFade;
        public NVec3 Origin, Angles;
        public byte Scale;
        public MapBgmModels.ModelFade? Fade;
    }

    private readonly Dictionary<string, (ArrayMesh Mesh, Aabb LocalAabb)> _meshes = new();
    private readonly Dictionary<string, WallDistanceFade> _fades = new();
    private readonly Dictionary<int, Instance> _instances = new();
    private readonly Dictionary<Shader, Shader?> _fadeShaders = new();
    private readonly List<int> _removed = new();

    internal int Count => _meshes.Count;

    /// <summary>Render layers and shadow casting of every instance, so a door is lit like the wall around it.</summary>
    internal uint Layers { get; init; } = 1u;
    internal GeometryInstance3D.ShadowCastingSetting CastShadow { get; init; } = GeometryInstance3D.ShadowCastingSetting.Off;

    internal void Add(int index, ArrayMesh mesh) => _meshes.Add($"*{index}", (mesh, mesh.GetAabb()));

    /// <summary>Register authored <c>func_clientwall</c>/<c>func_clientillusionary</c> distance-fade settings
    /// for inline submodel <c>*index</c>.</summary>
    internal void AddFade(int index, WallDistanceFade fade)
    {
        if (fade.IsActive)
            _fades[$"*{index}"] = fade;
    }

    /// <summary>Append 1-triangle GPU warmup meshes for every unique surface material used by inline brush
    /// submodels (<c>*1..*N</c> doors, lifts, grates, glass) so their Vulkan pipelines compile during map load
    /// instead of causing mid-match <c>SYNC[surface]</c> hitches when a door/brush first enters view.</summary>
    internal void AppendWarmupNodes(List<Node3D> dst)
    {
        if (_meshes.Count == 0)
            return;
        var seenShaders = new HashSet<Shader>();
        var seenMats = new HashSet<ulong>();
        ArrayMesh? tri = null;
        int idx = 0;
        foreach ((ArrayMesh mesh, Aabb _) in _meshes.Values)
        {
            int sc = mesh.GetSurfaceCount();
            for (int s = 0; s < sc; s++)
            {
                Material? mat = mesh.SurfaceGetMaterial(s);
                if (mat is null) continue;
                if (mat is ShaderMaterial sm)
                {
                    if (sm.Shader is null || !seenShaders.Add(sm.Shader))
                        continue;
                }
                else if (!seenMats.Add(mat.GetInstanceId()))
                {
                    continue;
                }
                tri ??= GpuWarmPass.BuildWorldTriangleForWarmup();
                dst.Add(new MeshInstance3D
                {
                    Name = $"WarmBrushMat_{idx++}",
                    Mesh = tri,
                    MaterialOverride = mat,
                    Layers = Layers,
                    CastShadow = CastShadow,
                });
            }
        }
    }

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
            if (_fades.TryGetValue(state.Model, out WallDistanceFade fade))
                instance.DistanceFade = fade;
            _instances.Add(id, instance);
            AddChild(instance.Node);
            _transformGen++;
        }

        if (!instance.WorldAabbValid || instance.Origin != state.Origin || instance.Angles != state.Angles || instance.Scale != state.Scale)
        {
            ApplyTransform(instance, state.Origin, state.Angles, state.Scale, state.Model);
        }

        instance.SnapshotAlpha = state.Alpha == 0 ? 1f : state.Alpha / 255f;
        ApplyEffectiveAlpha(instance);
    }

    /// <summary>
    /// Advance moving inline brush visuals smoothly at display framerate (called once per render frame in
    /// <c>NetGame.PumpManagedChildren</c> before <see cref="CullFrame"/>). Static brushes are unchanged so
    /// their transform/AABB stay untouched and <c>_transformGen</c> does not bump.
    /// </summary>
    internal void UpdateAnimatedPoses(VortexArena.Game.Net.ClientNet? client, float subticLead)
    {
        if (client is null || _instances.Count == 0)
            return;
        using var scope = FrameProfiler.Scope("map.brush-sync");
        foreach (var (id, instance) in _instances)
        {
            if (!client.TrySampleBrushPose(id, subticLead, out NVec3 origin, out NVec3 angles))
                continue;
            if (!float.IsFinite(origin.LengthSquared()) || !float.IsFinite(angles.LengthSquared()))
                continue;
            if (!instance.WorldAabbValid || instance.Origin != origin || instance.Angles != angles)
                ApplyTransform(instance, origin, angles, instance.Scale, instance.Model);
        }
    }

    private void ApplyTransform(Instance instance, NVec3 origin, NVec3 angles, byte scale, string model)
    {
        instance.Origin = origin;
        instance.Angles = angles;
        instance.Scale = scale;
        Basis basis = Coords.EntityBasis(angles, model);
        if (scale != 0)
            basis = basis.Scaled(Vector3.One * NetEntityState.DecodeScale(scale));
        Transform3D xform = new(basis, Coords.ToGodot(origin));
        instance.Node.Transform = xform;
        instance.WorldAabb = TransformAabb(in xform, in instance.LocalAabb);
        instance.WorldAabbValid = true;
        _transformGen++;
    }

    private void ApplyEffectiveAlpha(Instance instance)
    {
        float alpha = instance.SnapshotAlpha;
        if (instance.DistanceFade is { } df && instance.WorldAabbValid && CameraFrustumCache.Valid)
        {
            NVec3 camQ = Coords.ToQuake(CameraFrustumCache.CameraTransform.Origin);
            NVec3 centerQ = Coords.ToQuake(instance.WorldAabb.GetCenter());
            alpha *= df.Evaluate(camQ, centerQ);
        }

        bool fadedHidden = alpha <= 0.003f;
        instance.FadedHidden = fadedHidden;
        instance.Node.Visible = !instance.CulledHidden && !fadedHidden;
        if (!fadedHidden && (alpha < 0.999f || instance.Fade is not null))
        {
            instance.Fade ??= new MapBgmModels.ModelFade(instance.Node, _fadeShaders);
            if (MathF.Abs(alpha - instance.LastEffectiveAlpha) > 0.002f
                || (instance.LastEffectiveAlpha >= 0.999f) != (alpha >= 0.999f))
            {
                instance.Fade.SetAlpha(alpha);
                instance.LastEffectiveAlpha = alpha;
            }
        }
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
                inst.Node.Visible = !hidden && !inst.FadedHidden;
            }
            if (inst.DistanceFade is not null)
                ApplyEffectiveAlpha(inst);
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
