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
using VortexArena.Formats.Materials;
using VortexArena.Game.Loaders;
using VortexArena.Game.Loaders.Models;

namespace VortexArena.Game.Client;

public partial class ClientWorld
{
    private readonly record struct StaticBatchKey(
        string Model,
        int Skin,
        int StaticFrame,
        int PartIndex,
        ulong OverrideId,
        GeometryInstance3D.ShadowCastingSetting CastShadow,
        ItemTintSpec TintSpec);

    private sealed class StaticBatchPartRef
    {
        public EntityNode OwnerNode = null!;
        public StaticBatchPartRef[] OwnerParts = null!;
        public MeshInstance3D MeshNode = null!;
        public Mesh Mesh = null!;
        public Transform3D LocalTransform;
        public bool IsIdentityLocal;
        public GeometryInstance3D.ShadowCastingSetting BaseCastShadow;
        public int SurfaceCount;
        public bool HasMultiSurfaceOverride;
        public Mesh? CachedEffectiveMesh;
        public Material? CachedOverride;
        public ulong CachedOverrideId;
        public bool CachedTransparent;
        public int CachedMatVersion = -1;
        public string? CachedBatchModel;
        public int CachedBatchSkin = int.MinValue;
        public int CachedBatchFrame = int.MinValue;
        public bool CachedBatchNoShadow;
        public ItemTintSpec CachedBatchTint;
        public NativeStaticBatch? CachedBatch;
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
        public Vector3 LastAabbMin = new(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        public Vector3 LastAabbMax = new(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
        public float LastAabbPad;
        public bool Visible;
        public float CullRadius = 64f;
        public readonly List<(StaticBatchPartRef Part, Transform3D WorldTransform, float ScaledRadius)> Pending = new();
    }

    private readonly Dictionary<StaticBatchKey, NativeStaticBatch> _nativeStaticBatches = new();
    private readonly Dictionary<(ulong BaseMeshId, ulong SurfaceHash), Mesh> _multiOvMeshCache = new();
    private readonly List<NativeStaticBatch> _activeNativeBatches = new();
    private readonly List<StaticBatchPartRef> _batchedPartsPrev = new();
    private readonly List<StaticBatchPartRef> _batchedPartsCurr = new();

    private static readonly bool s_noNativeBatch =
        System.Environment.GetEnvironmentVariable("VORTEX_NATIVE_NOBATCH") == "1";

    // EF_* bits that are either handled via the batch key (EF_NOSHADOW) or are render no-ops in
    // CsqcModelEffects (network bandwidth hints like EF_LOWPRECISION on all misc_gamemodel jump pads/props,
    // interp reset bits, ignored passthroughs). Entities carrying only these bits batch cleanly.
    private const int BatchBenignEffectBits =
        CsqcModelEffectFlags.EF_NOSHADOW
        | CsqcModelEffectFlags.EF_FULLBRIGHT
        | CsqcModelEffectFlags.EF_LOWPRECISION
        | CsqcModelEffectFlags.EF_MUZZLEFLASH
        | CsqcModelEffectFlags.EF_NOGUNBOB
        | CsqcModelEffectFlags.EF_DOUBLESIDED
        | CsqcModelEffectFlags.EF_NOSELFSHADOW
        | CsqcModelEffectFlags.EF_DYNAMICMODELLIGHT
        | CsqcModelEffectFlags.EF_RESTARTANIM_BIT
        | CsqcModelEffectFlags.EF_TELEPORT_BIT;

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

        // Pure-C# multi-frustum union (main camera + any active portal/water reflection cameras registered
        // this frame): keeps behind-camera entities culled even when portals or water reflections are visible.
        bool useFrustum = CameraFrustumCache.Ensure(FrameCamera());

        for (int idx = 0; idx < _liveEntityScratch.Count; idx++)
        {
            (EntityNode node, Entity e) = _liveEntityScratch[idx];
            if (!node.EffectiveVisible || node.HoldStill || _graceHidden.Contains(e.Index))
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
            // Only default opaque effects (plus EF_NOSHADOW and render-no-op hints like EF_LOWPRECISION)
            // batch; additive/fullbright/nodepthtest/light/particle effects stay per-node.
            int ef = e.Effects | st.Effects.LastEffects;
            if ((ef & ~BatchBenignEffectBits) != 0)
                continue;
            string model = e.Model;
            if (string.IsNullOrEmpty(model) || model[0] == '*')
                continue;
            ItemTintSpec tint = st.ItemTintSpecValid ? st.ItemTintSpecApplied : ItemTintSpec.None;
            if (tint.Kind == ItemTintKind.Colormod)
            {
                // Dark ghost silhouettes may use a per-entity MaterialOverride; skip those.
                if (ItemTintRules.IsSilhouette(new System.Numerics.Vector3(tint.Colormod.X, tint.Colormod.Y, tint.Colormod.Z)))
                    continue;
            }

            if (!EnsureNativeStaticParts(node, st))
                continue;

            StaticBatchPartRef[] parts = st.StaticBatchParts!;
            Transform3D nodeXform = node.CachedTransform;
            bool noShadow = (e.Effects & CsqcModelEffectFlags.EF_NOSHADOW) != 0;
            bool fullbright = (ef & CsqcModelEffectFlags.EF_FULLBRIGHT) != 0;
            int skin = (int)e.Skin;
            int staticFrame = st.DeferredMorphFrame;
            int matVer = st.StaticBatchMatVersion;

            for (int p = 0; p < parts.Length; p++)
            {
                StaticBatchPartRef part = parts[p];
                // Refresh Godot-side material override / transparency cache ONLY when this entity's tint or
                // effects actually changed (0 Godot interop calls per pickup on 99.9% of steady-state frames!).
                if (part.CachedMatVersion != matVer)
                {
                    MeshInstance3D mi = part.MeshNode;
                    if (!GodotObject.IsInstanceValid(mi) || mi.Mesh is null)
                    {
                        st.StaticBatchChecked = false;
                        break;
                    }
                    part.CachedTransparent = mi.Transparency > 0.001f;
                    Material? effOv = mi.MaterialOverride;
                    Mesh effMesh = part.Mesh;
                    ulong ovKey = effOv is not null ? effOv.GetInstanceId() : 0UL;
                    int sc = part.SurfaceCount;
                    bool hasMultiOv = false;
                    if (effOv is null && sc == 1)
                    {
                        effOv = mi.GetSurfaceOverrideMaterial(0);
                        ovKey = effOv is not null ? effOv.GetInstanceId() : 0UL;
                    }
                    else if (effOv is null && sc > 1)
                    {
                        ulong surfHash = 14695981039346656037UL;
                        bool anyOv = false;
                        for (int s = 0; s < sc; s++)
                        {
                            Material? sm = mi.GetSurfaceOverrideMaterial(s);
                            if (sm is not null) anyOv = true;
                            surfHash = (surfHash ^ (sm is not null ? sm.GetInstanceId() : 0UL)) * 1099511628211UL;
                        }
                        if (anyOv)
                        {
                            // Bake per-surface overrides into a shared cloned Mesh once per distinct
                            // (baseMesh, surfaceOverrideSet) so multi-surface props/lights/jumppads batch cleanly!
                            var mk = (part.Mesh.GetInstanceId(), surfHash);
                            if (!_multiOvMeshCache.TryGetValue(mk, out Mesh? bakedMesh) || !GodotObject.IsInstanceValid(bakedMesh))
                            {
                                if (part.Mesh.Duplicate(false) is Mesh dup)
                                {
                                    for (int s = 0; s < sc; s++)
                                        if (mi.GetSurfaceOverrideMaterial(s) is { } sm)
                                            dup.SurfaceSetMaterial(s, sm);
                                    _multiOvMeshCache[mk] = bakedMesh = dup;
                                }
                                else
                                {
                                    hasMultiOv = true;
                                }
                            }
                            if (bakedMesh is not null)
                            {
                                effMesh = bakedMesh;
                                ovKey = surfHash;
                            }
                        }
                    }
                    part.HasMultiSurfaceOverride = hasMultiOv;
                    part.CachedEffectiveMesh = effMesh;
                    part.CachedOverride = effOv;
                    part.CachedOverrideId = ovKey;
                    part.BaseCastShadow = mi.CastShadow;
                    part.CachedMatVersion = matVer;
                    part.CachedBatch = null;
                }

                if (part.CachedTransparent || part.HasMultiSurfaceOverride)
                    continue;
                // EF_FULLBRIGHT only changes rendering on per-instance BaseMaterial3D MaterialOverrides
                // (CsqcModelEffects.SetFullbright); skip batching only when that override actually exists.
                if (fullbright && part.CachedOverride is BaseMaterial3D)
                    continue;

                NativeStaticBatch? batch = part.CachedBatch;
                if (batch is null
                    || !string.Equals(part.CachedBatchModel, model, StringComparison.Ordinal)
                    || part.CachedBatchSkin != skin || part.CachedBatchFrame != staticFrame
                    || part.CachedBatchNoShadow != noShadow || part.CachedBatchTint != tint)
                {
                    var castShadow = noShadow ? GeometryInstance3D.ShadowCastingSetting.Off : part.BaseCastShadow;
                    var key = new StaticBatchKey(model, skin, staticFrame, p, part.CachedOverrideId, castShadow, tint);
                    Mesh batchMesh = part.CachedEffectiveMesh ?? part.Mesh;
                    if (!_nativeStaticBatches.TryGetValue(key, out batch))
                    {
                        if (_nativeStaticBatches.Count >= 512)
                            continue;
                        batch = CreateNativeStaticBatch(batchMesh, part.CachedOverride, castShadow, tint);
                        _nativeStaticBatches[key] = batch;
                    }
                    else if (batch.Mesh is null || !GodotObject.IsInstanceValid(batch.Mesh))
                    {
                        batch.Mesh = batchMesh;
                        batch.MultiMesh.Mesh = batchMesh;
                    }
                    part.CachedBatch = batch;
                    part.CachedBatchModel = model;
                    part.CachedBatchSkin = skin;
                    part.CachedBatchFrame = staticFrame;
                    part.CachedBatchNoShadow = noShadow;
                    part.CachedBatchTint = tint;
                }

                Transform3D worldXform = part.IsIdentityLocal
                    ? nodeXform
                    : nodeXform * part.LocalTransform;
                float sx2 = worldXform.Basis.Column0.LengthSquared();
                float sy2 = worldXform.Basis.Column1.LengthSquared();
                float sz2 = worldXform.Basis.Column2.LengthSquared();
                float maxS2 = MathF.Max(sx2, MathF.Max(sy2, sz2));
                float scaledRadius = maxS2 > 1.001f ? batch.CullRadius * MathF.Sqrt(maxS2) : batch.CullRadius;
                if (useFrustum)
                {
                    if (CameraFrustumCache.SphereOutsideAllActiveGodot(worldXform.Origin, scaledRadius + 4f))
                    {
                        // Keep off-screen non-shadow-casting static parts hidden from Godot's C++ BVH instead of
                        // restoring Visible=true every frame when they leave the frustum union (shadow casters
                        // stay visible when real-time shadows are enabled so off-screen shadows never pop).
                        if (!ShadowSettings.WorldCasts || batch.CastShadow == GeometryInstance3D.ShadowCastingSetting.Off)
                        {
                            if (!part.HiddenByBatch)
                            {
                                part.HiddenByBatch = true;
                                part.MeshNode.Visible = false;
                            }
                            _batchedPartsCurr.Add(part);
                        }
                        continue;
                    }
                }
                if (batch.Pending.Count == 0)
                    _activeNativeBatches.Add(batch);
                batch.Pending.Add((part, worldXform, scaledRadius));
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
                    if (batch.LastCount != 0)
                    {
                        RenderingServer.MultimeshSetVisibleInstances(batch.Rid, 0);
                        batch.LastCount = 0;
                    }
                    batch.Node.Visible = false;
                }
                continue;
            }

            ulong hash = (ulong)count * 1099511628211UL;
            Vector3 minP = batch.Pending[0].WorldTransform.Origin, maxP = minP;
            float maxPad = batch.CullRadius;
            for (int i = 0; i < count; i++)
            {
                (StaticBatchPartRef part, Transform3D t, float scaledR) = batch.Pending[i];
                if (!part.HiddenByBatch)
                {
                    part.HiddenByBatch = true;
                    part.MeshNode.Visible = false;
                }
                _batchedPartsCurr.Add(part);

                if (scaledR > maxPad) maxPad = scaledR;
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
                hash = MixNativeBatchFloat(hash, t.Basis.Column1.X);
                hash = MixNativeBatchFloat(hash, t.Basis.Column1.Y);
                hash = MixNativeBatchFloat(hash, t.Basis.Column1.Z);
                hash = MixNativeBatchFloat(hash, t.Basis.Column2.X);
                hash = MixNativeBatchFloat(hash, t.Basis.Column2.Y);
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
                if (batch.LastCount != count)
                    RenderingServer.MultimeshSetVisibleInstances(batch.Rid, count);
                if (minP.X < batch.LastAabbMin.X || minP.Y < batch.LastAabbMin.Y || minP.Z < batch.LastAabbMin.Z
                    || maxP.X > batch.LastAabbMax.X || maxP.Y > batch.LastAabbMax.Y || maxP.Z > batch.LastAabbMax.Z
                    || maxPad > batch.LastAabbPad)
                {
                    // Inflate slightly so bobbing pickups never trigger per-frame CustomAabb writes.
                    float extra = maxPad + 16f;
                    batch.LastAabbMin = minP - new Vector3(16f, 16f, 16f);
                    batch.LastAabbMax = maxP + new Vector3(16f, 16f, 16f);
                    batch.LastAabbPad = maxPad;
                    batch.Node.CustomAabb = new Aabb(
                        minP - new Vector3(extra, extra, extra),
                        (maxP - minP) + new Vector3(extra * 2f, extra * 2f, extra * 2f));
                }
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
                if (GodotObject.IsInstanceValid(prev.OwnerNode))
                    prev.OwnerNode.SetBatchedByMultiMesh(false);
                if (GodotObject.IsInstanceValid(prev.MeshNode))
                    prev.MeshNode.Visible = true;
            }
        }
        for (int i = 0; i < _batchedPartsCurr.Count; i++)
            _batchedPartsCurr[i].HiddenByBatch = true;
        // Only suppress EntityNode.Transform writes when EVERY mesh part of the entity is hidden by a batch;
        // otherwise an unbatched sibling part (e.g. transparent submesh or singleton part) would stop moving.
        for (int i = 0; i < _batchedPartsCurr.Count; i++)
        {
            StaticBatchPartRef curr = _batchedPartsCurr[i];
            if (GodotObject.IsInstanceValid(curr.OwnerNode))
                curr.OwnerNode.SetBatchedByMultiMesh(AllPartsBatched(curr.OwnerParts));
        }

        _batchedPartsPrev.Clear();
        _batchedPartsPrev.AddRange(_batchedPartsCurr);
    }

    private static bool EnsureNativeStaticParts(EntityNode node, CsqcState st)
    {
        if (st.StaticBatchChecked && st.StaticBatchModelGen == node.ModelGeneration)
            return st.StaticBatchEligible;

        List<MeshInstance3D> meshes = CsqcModelEffects.GetCachedMeshes(st.Effects, node);
        MeshInstance3D? first = meshes.Count > 0 ? meshes[0] : null;
        if (st.StaticBatchChecked && ReferenceEquals(st.StaticBatchFirstMesh, first)
            && st.StaticBatchMeshCount == meshes.Count)
        {
            st.StaticBatchModelGen = node.ModelGeneration;
            return st.StaticBatchEligible;
        }

        // Restore any previously hidden parts before re-evaluating (e.g. after model swap).
        if (st.StaticBatchParts is { } oldParts)
        {
            for (int i = 0; i < oldParts.Length; i++)
            {
                if (oldParts[i].HiddenByBatch)
                {
                    oldParts[i].HiddenByBatch = false;
                    if (GodotObject.IsInstanceValid(oldParts[i].OwnerNode))
                        oldParts[i].OwnerNode.SetBatchedByMultiMesh(false);
                    if (GodotObject.IsInstanceValid(oldParts[i].MeshNode))
                        oldParts[i].MeshNode.Visible = true;
                }
            }
        }

        st.StaticBatchChecked = true;
        st.StaticBatchFirstMesh = first;
        st.StaticBatchMeshCount = meshes.Count;
        st.StaticBatchModelGen = node.ModelGeneration;
        st.StaticBatchEligible = false;
        st.StaticBatchParts = null;

        if (meshes.Count == 0 || meshes.Count > 16)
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
                OwnerNode = node,
                OwnerParts = parts,
                MeshNode = mi,
                Mesh = mi.Mesh,
                LocalTransform = local,
                IsIdentityLocal = local == Transform3D.Identity,
                BaseCastShadow = mi.CastShadow,
                SurfaceCount = mi.Mesh.GetSurfaceCount(),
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
            if (child is Skeleton3D or AnimationPlayer or DpmFrameDriver or MdlModel or SpriteModel or ModelAnimator)
                return true;
            // Single-frame Md3Morph nodes are completely static (never morph, _Process disabled) and share
            // cached immutable frame-0 meshes — allow them to MultiMesh-batch cleanly.
            if (child is Md3Morph m && m.FrameCount > 1)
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
        const int InitialCap = 64;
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
        else if (tint.PaintsUniforms)
        {
            var (body, glow) = ItemTintRules.Uniforms(
                new System.Numerics.Vector3(tint.Colormod.X, tint.Colormod.Y, tint.Colormod.Z), tint.GlowOnly);
            node.SetInstanceShaderParameter(PlayerSkinShader.ColormodUniform, new Color(body.X, body.Y, body.Z));
            node.SetInstanceShaderParameter(PlayerSkinShader.GlowmodUniform, new Color(glow.X, glow.Y, glow.Z));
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
            if (GodotObject.IsInstanceValid(prev.OwnerNode))
                prev.OwnerNode.SetBatchedByMultiMesh(false);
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
                if (batch.LastCount != 0)
                {
                    RenderingServer.MultimeshSetVisibleInstances(batch.Rid, 0);
                    batch.LastCount = 0;
                }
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
        _multiOvMeshCache.Clear();
    }

    private static void ReleaseStaticBatchParts(CsqcState st)
    {
        if (st.StaticBatchParts is { } oldParts)
        {
            for (int i = 0; i < oldParts.Length; i++)
            {
                oldParts[i].CachedBatch = null;
                oldParts[i].CachedBatchModel = null;
                if (oldParts[i].HiddenByBatch)
                {
                    oldParts[i].HiddenByBatch = false;
                    if (GodotObject.IsInstanceValid(oldParts[i].OwnerNode))
                        oldParts[i].OwnerNode.SetBatchedByMultiMesh(false);
                    if (GodotObject.IsInstanceValid(oldParts[i].MeshNode))
                        oldParts[i].MeshNode.Visible = true;
                }
            }
        }
        st.StaticBatchChecked = false;
        st.StaticBatchEligible = false;
        st.StaticBatchParts = null;
    }

    private static bool AllPartsBatched(StaticBatchPartRef[] parts)
    {
        for (int i = 0; i < parts.Length; i++)
            if (!parts[i].HiddenByBatch)
                return false;
        return true;
    }

    private static ulong MixNativeBatchFloat(ulong h, float v)
        => (h ^ (uint)BitConverter.SingleToInt32Bits(v)) * 1099511628211UL;
}
