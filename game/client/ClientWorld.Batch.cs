// Static opaque entity MultiMesh batcher for the native renderer: collapses repeated static single-frame
// entities (health packs, armor shards, ammo boxes, weapon pickups, static map props) into one
// MultiMeshInstance3D per (model, skin, part, material override, shadow mode, tint spec) instead of N
// individual MeshInstance3D draw calls. Entities keep full per-pixel lightgrid shading, duotone/colormod
// tinting, bob/spin animations, dynamic lights, and PVS culling, and drop cleanly back to their own
// MeshInstance3D whenever they fade/ghost/acquire special effects or drop below 2 visible instances.
using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Engine.Simulation;
using VortexArena.Game.Loaders;
using VortexArena.Game.Loaders.Models;

namespace VortexArena.Game.Client;

public partial class ClientWorld
{
    private readonly record struct StaticBatchKey(
        string Model,
        int Skin,
        int PartIndex,
        ulong OverrideId,
        GeometryInstance3D.ShadowCastingSetting CastShadow,
        ItemTintSpec TintSpec);

    private sealed class StaticBatchPartRef
    {
        public MeshInstance3D MeshNode = null!;
        public Mesh Mesh = null!;
        public Transform3D LocalTransform;
        public Material? InitialOverride;
        public GeometryInstance3D.ShadowCastingSetting CastShadow;
        public bool HiddenByBatch;
    }

    private sealed class NativeStaticBatch
    {
        public Mesh? Mesh;
        public Material? Override;
        public GeometryInstance3D.ShadowCastingSetting CastShadow;
        public ItemTintSpec TintSpec;
        public MultiMesh MultiMesh = null!;
        public MultiMeshInstance3D Node = null!;
        public Rid Rid;
        public int Capacity;
        public float[] Buffer = Array.Empty<float>();
        public ulong LastHash;
        public int LastCount = -1;
        public bool Visible;
        public float CullRadius = 64f;
        public readonly List<(StaticBatchPartRef Part, Transform3D WorldTransform)> Pending = new();
    }

    private readonly Dictionary<StaticBatchKey, NativeStaticBatch> _nativeStaticBatches = new();
    private readonly List<NativeStaticBatch> _activeNativeBatches = new();
    private readonly List<StaticBatchPartRef> _batchedPartsPrev = new();
    private readonly List<StaticBatchPartRef> _batchedPartsCurr = new();
    private readonly Vector3[] _nativeBatchFrustumN = new Vector3[6];
    private readonly float[] _nativeBatchFrustumD = new float[6];

    private static readonly bool s_noNativeBatch =
        System.Environment.GetEnvironmentVariable("VORTEX_NATIVE_NOBATCH") == "1";

    private void DriveStaticEntityBatches()
    {
        if (s_noNativeBatch || ModelLightProbe.Active)
        {
            if (_batchedPartsPrev.Count > 0 || _activeNativeBatches.Count > 0)
                RestoreAllNativeBatches();
            return;
        }

        for (int i = 0; i < _activeNativeBatches.Count; i++)
            _activeNativeBatches[i].Pending.Clear();
        _activeNativeBatches.Clear();
        _batchedPartsCurr.Clear();

        // Build 6 outward camera frustum planes when no portals are active so behind-camera entities stay on
        // their own MeshInstance3D (where Godot frustum-culls them to 0 draws/prims while still allowing
        // shadow casters) and MultiMesh batches stay tight around on-screen instances only.
        int planeCount = 0;
        if (PortalRenderer.ActiveExitViewsQuake.Count == 0 && FrameCamera() is { } cam && cam.IsInsideTree())
        {
            Godot.Collections.Array<Plane> gPlanes = cam.GetFrustum();
            int pc = Math.Min(gPlanes.Count, 6);
            if (pc > 0)
            {
                Transform3D camXform = cam.GlobalTransform;
                Vector3 insideG = camXform.Origin - camXform.Basis.Z * (cam.Near + 1f);
                for (int i = 0; i < pc; i++)
                {
                    Plane p = gPlanes[i].Normalized();
                    float sign = p.DistanceTo(insideG) > 0f ? -1f : 1f;
                    _nativeBatchFrustumN[i] = p.Normal * sign;
                    _nativeBatchFrustumD[i] = p.D * sign;
                }
                planeCount = pc;
            }
        }

        for (int idx = 0; idx < _liveEntityScratch.Count; idx++)
        {
            (EntityNode node, Entity e) = _liveEntityScratch[idx];
            if (!node.EffectiveVisible)
                continue;
            if (!_csqc.TryGetValue(e.Index, out CsqcState? st))
                continue;
            if (st.IsPlayerModel || st.KindCtfFlag)
                continue;
            if (_playerModels.ContainsKey(e.Index) || _animators.ContainsKey(e.Index))
                continue;
            if (st.ItemFaded || st.ItemFadeApplied > 0.001f)
                continue;
            if (e.UsingJetpack || (e.Alpha > 0f && e.Alpha < 0.996f))
                continue;
            // Only default opaque effects (or EF_NOSHADOW) batch; additive/fullbright/nodepthtest stay per-node.
            int ef = e.Effects | st.Effects.LastEffects;
            if ((ef & ~CsqcModelEffectFlags.EF_NOSHADOW) != 0)
                continue;
            string model = e.Model;
            if (string.IsNullOrEmpty(model) || model[0] == '*')
                continue;
            ItemTintSpec tint = st.ItemTintSpecValid ? st.ItemTintSpecApplied : ItemTintSpec.None;
            if (tint.Kind == ItemTintKind.Colormod)
            {
                // Dark flat ghost silhouettes use a per-entity MaterialOverride; skip those.
                float maxC = MathF.Max(tint.Colormod.X, MathF.Max(tint.Colormod.Y, tint.Colormod.Z));
                if (maxC <= GhostDarkMax)
                    continue;
            }

            if (!EnsureNativeStaticParts(node, st))
                continue;

            StaticBatchPartRef[] parts = st.StaticBatchParts!;
            Transform3D nodeXform = node.Transform;
            bool noShadow = (e.Effects & CsqcModelEffectFlags.EF_NOSHADOW) != 0;

            for (int p = 0; p < parts.Length; p++)
            {
                StaticBatchPartRef part = parts[p];
                MeshInstance3D mi = part.MeshNode;
                if (!GodotObject.IsInstanceValid(mi) || mi.Mesh is null)
                {
                    st.StaticBatchChecked = false;
                    break;
                }
                if (mi.Transparency > 0.001f)
                    continue;

                // Resolve effective override (MaterialOverride, or surface-0 override for 1-surface meshes).
                Material? effOv = mi.MaterialOverride;
                int sc = mi.Mesh.GetSurfaceCount();
                if (effOv is null && sc == 1)
                    effOv = mi.GetSurfaceOverrideMaterial(0);
                else if (sc > 1)
                {
                    bool hasSurfOv = false;
                    for (int s = 0; s < sc; s++)
                        if (mi.GetSurfaceOverrideMaterial(s) is not null) { hasSurfOv = true; break; }
                    if (hasSurfOv)
                        continue;
                }

                var castShadow = noShadow ? GeometryInstance3D.ShadowCastingSetting.Off : mi.CastShadow;
                ulong ovId = effOv is not null ? effOv.GetInstanceId() : 0UL;
                var key = new StaticBatchKey(model, (int)e.Skin, p, ovId, castShadow, tint);

                if (!_nativeStaticBatches.TryGetValue(key, out NativeStaticBatch? batch))
                {
                    if (_nativeStaticBatches.Count >= 512)
                        continue;
                    batch = CreateNativeStaticBatch(part.Mesh, effOv, castShadow, tint);
                    _nativeStaticBatches[key] = batch;
                }
                else if (batch.Mesh is null || !GodotObject.IsInstanceValid(batch.Mesh))
                {
                    batch.Mesh = part.Mesh;
                    batch.MultiMesh.Mesh = part.Mesh;
                }

                Transform3D worldXform = part.LocalTransform == Transform3D.Identity
                    ? nodeXform
                    : nodeXform * part.LocalTransform;
                if (planeCount > 0)
                {
                    Vector3 o = worldXform.Origin;
                    float sx2 = worldXform.Basis.Column0.LengthSquared();
                    float sy2 = worldXform.Basis.Column1.LengthSquared();
                    float sz2 = worldXform.Basis.Column2.LengthSquared();
                    float maxS2 = MathF.Max(sx2, MathF.Max(sy2, sz2));
                    float r = (maxS2 > 1.001f ? batch.CullRadius * MathF.Sqrt(maxS2) : batch.CullRadius) + 4f;
                    bool outside = false;
                    for (int pi = 0; pi < planeCount; pi++)
                    {
                        Vector3 n = _nativeBatchFrustumN[pi];
                        if (n.X * o.X + n.Y * o.Y + n.Z * o.Z - _nativeBatchFrustumD[pi] > r)
                        {
                            outside = true;
                            break;
                        }
                    }
                    if (outside)
                        continue;
                }
                if (batch.Pending.Count == 0)
                    _activeNativeBatches.Add(batch);
                batch.Pending.Add((part, worldXform));
            }
        }

        // Flush batches: only activate MultiMesh when >= 2 instances share a key; singletons stay on their MeshInstance3D.
        foreach (NativeStaticBatch batch in _nativeStaticBatches.Values)
        {
            int count = batch.Pending.Count;
            if (count < 2)
            {
                if (batch.Visible)
                {
                    batch.Visible = false;
                    batch.MultiMesh.VisibleInstanceCount = 0;
                    batch.Node.Visible = false;
                }
                continue;
            }

            ulong hash = (ulong)count * 1099511628211UL;
            Vector3 minP = batch.Pending[0].WorldTransform.Origin, maxP = minP;
            for (int i = 0; i < count; i++)
            {
                (StaticBatchPartRef part, Transform3D t) = batch.Pending[i];
                if (!part.HiddenByBatch)
                {
                    part.HiddenByBatch = true;
                    part.MeshNode.Visible = false;
                }
                _batchedPartsCurr.Add(part);

                Vector3 o = t.Origin;
                if (o.X < minP.X) minP.X = o.X; else if (o.X > maxP.X) maxP.X = o.X;
                if (o.Y < minP.Y) minP.Y = o.Y; else if (o.Y > maxP.Y) maxP.Y = o.Y;
                if (o.Z < minP.Z) minP.Z = o.Z; else if (o.Z > maxP.Z) maxP.Z = o.Z;
                hash = MixNativeBatchFloat(hash, o.X);
                hash = MixNativeBatchFloat(hash, o.Y);
                hash = MixNativeBatchFloat(hash, o.Z);
                hash = MixNativeBatchFloat(hash, t.Basis.Column0.X);
                hash = MixNativeBatchFloat(hash, t.Basis.Column0.Y);
                hash = MixNativeBatchFloat(hash, t.Basis.Column0.Z);
                hash = MixNativeBatchFloat(hash, t.Basis.Column1.Y);
                hash = MixNativeBatchFloat(hash, t.Basis.Column2.Z);
            }

            if (!batch.Visible)
            {
                batch.Visible = true;
                batch.Node.Visible = true;
            }
            if (count > batch.Capacity)
            {
                int newCap = batch.Capacity;
                while (newCap < count) newCap *= 2;
                batch.Capacity = newCap;
                batch.MultiMesh.InstanceCount = newCap;
                batch.Buffer = new float[newCap * 12];
                batch.LastCount = -1;
            }
            if (batch.LastCount != count || batch.LastHash != hash)
            {
                float[] buf = batch.Buffer;
                for (int i = 0; i < count; i++)
                {
                    Transform3D t = batch.Pending[i].WorldTransform;
                    Vector3 bx = t.Basis.Column0, by = t.Basis.Column1, bz = t.Basis.Column2, org = t.Origin;
                    int o = i * 12;
                    buf[o + 0] = bx.X; buf[o + 1] = by.X; buf[o + 2] = bz.X; buf[o + 3] = org.X;
                    buf[o + 4] = bx.Y; buf[o + 5] = by.Y; buf[o + 6] = bz.Y; buf[o + 7] = org.Y;
                    buf[o + 8] = bx.Z; buf[o + 9] = by.Z; buf[o + 10] = bz.Z; buf[o + 11] = org.Z;
                }
                RenderingServer.MultimeshSetBuffer(batch.Rid, buf);
                batch.MultiMesh.VisibleInstanceCount = count;
                float pad = batch.CullRadius;
                batch.Node.CustomAabb = new Aabb(
                    minP - new Vector3(pad, pad, pad),
                    (maxP - minP) + new Vector3(pad * 2f, pad * 2f, pad * 2f));
                batch.LastCount = count;
                batch.LastHash = hash;
            }
        }

        // Restore any MeshInstance3D that was hidden by a batch last frame but dropped out this frame
        // (e.g. picked up, ghosted, faded, or batch shrank to 1). Mark current-frame parts temporarily
        // via a generation check: unmark prev, mark curr, restore any prev still marked!
        for (int i = 0; i < _batchedPartsCurr.Count; i++)
            _batchedPartsCurr[i].HiddenByBatch = false; // temporary sentinel: "still batched this frame"
        for (int i = 0; i < _batchedPartsPrev.Count; i++)
        {
            StaticBatchPartRef prev = _batchedPartsPrev[i];
            if (prev.HiddenByBatch)
            {
                // Was NOT in _batchedPartsCurr -> dropped out of batching this frame; restore individual mesh.
                prev.HiddenByBatch = false;
                if (GodotObject.IsInstanceValid(prev.MeshNode))
                    prev.MeshNode.Visible = true;
            }
        }
        for (int i = 0; i < _batchedPartsCurr.Count; i++)
            _batchedPartsCurr[i].HiddenByBatch = true;

        _batchedPartsPrev.Clear();
        _batchedPartsPrev.AddRange(_batchedPartsCurr);
    }

    private static bool EnsureNativeStaticParts(EntityNode node, CsqcState st)
    {
        List<MeshInstance3D> meshes = CsqcModelEffects.GetCachedMeshes(st.Effects, node);
        MeshInstance3D? first = meshes.Count > 0 ? meshes[0] : null;
        if (st.StaticBatchChecked && ReferenceEquals(st.StaticBatchFirstMesh, first)
            && st.StaticBatchMeshCount == meshes.Count)
            return st.StaticBatchEligible;

        // Restore any previously hidden parts before re-evaluating (e.g. after model swap).
        if (st.StaticBatchParts is { } oldParts)
        {
            for (int i = 0; i < oldParts.Length; i++)
            {
                if (oldParts[i].HiddenByBatch)
                {
                    oldParts[i].HiddenByBatch = false;
                    if (GodotObject.IsInstanceValid(oldParts[i].MeshNode))
                        oldParts[i].MeshNode.Visible = true;
                }
            }
        }

        st.StaticBatchChecked = true;
        st.StaticBatchFirstMesh = first;
        st.StaticBatchMeshCount = meshes.Count;
        st.StaticBatchEligible = false;
        st.StaticBatchParts = null;

        if (meshes.Count == 0 || meshes.Count > 4)
            return false;

        // Reject skeletal, vertex-morphed, MDL, sprite, or animated hierarchies.
        if (HasDynamicChild(node))
            return false;

        var parts = new StaticBatchPartRef[meshes.Count];
        for (int i = 0; i < meshes.Count; i++)
        {
            MeshInstance3D mi = meshes[i];
            if (!GodotObject.IsInstanceValid(mi) || mi.Mesh is null || mi.Name == "Placeholder")
                return false;
            if (mi.Mesh is BoxMesh)
                return false;
            Transform3D local = ComputeRelativeTransform(node, mi);
            parts[i] = new StaticBatchPartRef
            {
                MeshNode = mi,
                Mesh = mi.Mesh,
                LocalTransform = local,
                InitialOverride = mi.MaterialOverride,
                CastShadow = mi.CastShadow,
            };
        }

        st.StaticBatchParts = parts;
        st.StaticBatchEligible = true;
        return true;
    }

    private static bool HasDynamicChild(Node root)
    {
        int count = root.GetChildCount();
        for (int i = 0; i < count; i++)
        {
            Node child = root.GetChild(i);
            if (child is Skeleton3D or AnimationPlayer or Md3Morph or DpmFrameDriver or MdlModel or SpriteModel or ModelAnimator)
                return true;
            if (HasDynamicChild(child))
                return true;
        }
        return false;
    }

    private static Transform3D ComputeRelativeTransform(Node3D ancestor, Node3D descendant)
    {
        Transform3D xform = Transform3D.Identity;
        Node? cur = descendant;
        while (cur is not null && !ReferenceEquals(cur, ancestor))
        {
            if (cur is Node3D n3)
                xform = n3.Transform * xform;
            cur = cur.GetParent();
        }
        return xform;
    }

    private NativeStaticBatch CreateNativeStaticBatch(
        Mesh mesh, Material? ov, GeometryInstance3D.ShadowCastingSetting castShadow, in ItemTintSpec tint)
    {
        const int InitialCap = 8;
        Aabb box = mesh.GetAabb();
        Vector3 center = box.Position + box.Size * 0.5f;
        float reach = MathF.Max(8f, center.Length() + box.Size.Length() * 0.5f);

        var mm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            Mesh = mesh,
            InstanceCount = InitialCap,
            VisibleInstanceCount = 0,
        };
        var node = new MultiMeshInstance3D
        {
            Name = $"NativeStaticBatch_{_nativeStaticBatches.Count}",
            Multimesh = mm,
            MaterialOverride = ov,
            CastShadow = castShadow,
            Visible = false,
        };
        node.SetInstanceShaderParameter(PlayerSkinShader.GridLitUniform, 1.0f);
        if (tint.Kind == ItemTintKind.Duotone)
        {
            node.SetInstanceShaderParameter(PlayerSkinShader.ColormodUniform, tint.Paint.Colormod);
            node.SetInstanceShaderParameter(PlayerSkinShader.GlowmodUniform, tint.Paint.Glowmod);
            node.SetInstanceShaderParameter(PlayerSkinShader.ShirtColorUniform, tint.Paint.Shirt);
            node.SetInstanceShaderParameter(PlayerSkinShader.PantsColorUniform, tint.Paint.Pants);
        }
        AddChild(node);

        return new NativeStaticBatch
        {
            Mesh = mesh,
            Override = ov,
            CastShadow = castShadow,
            TintSpec = tint,
            MultiMesh = mm,
            Node = node,
            Rid = mm.GetRid(),
            Capacity = InitialCap,
            Buffer = new float[InitialCap * 12],
            CullRadius = reach,
        };
    }

    private void RestoreAllNativeBatches()
    {
        for (int i = 0; i < _batchedPartsPrev.Count; i++)
        {
            StaticBatchPartRef prev = _batchedPartsPrev[i];
            prev.HiddenByBatch = false;
            if (GodotObject.IsInstanceValid(prev.MeshNode))
                prev.MeshNode.Visible = true;
        }
        _batchedPartsPrev.Clear();
        _batchedPartsCurr.Clear();
        foreach (NativeStaticBatch batch in _nativeStaticBatches.Values)
        {
            batch.Pending.Clear();
            if (batch.Visible && GodotObject.IsInstanceValid(batch.Node))
            {
                batch.Visible = false;
                batch.MultiMesh.VisibleInstanceCount = 0;
                batch.Node.Visible = false;
            }
        }
        _activeNativeBatches.Clear();
    }

    private void ReleaseNativeStaticBatches()
    {
        _batchedPartsPrev.Clear();
        _batchedPartsCurr.Clear();
        _activeNativeBatches.Clear();
        foreach (NativeStaticBatch batch in _nativeStaticBatches.Values)
        {
            if (GodotObject.IsInstanceValid(batch.Node))
                batch.Node.QueueFree();
        }
        _nativeStaticBatches.Clear();
    }

    private static ulong MixNativeBatchFloat(ulong h, float v)
        => (h ^ (uint)BitConverter.SingleToInt32Bits(v)) * 1099511628211UL;
}
