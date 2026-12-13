// Static opaque model MultiMesh batcher for legacy compatibility mode: collapses repeated static single-frame
// models (health packs, armor shards, ammo boxes, weapon pickups, static map props) into one MultiMeshInstance3D
// per (model, skin, mesh-part) instead of N separate Node3D/MeshInstance3D proxies and N draw calls.
// Every instance keeps full per-pixel lightgrid shading, normal/gloss/glow maps, dynamic lights, and PVS culling.
using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Math;
using VortexArena.Formats.Md3;
using VortexArena.Game.Client;
using VortexArena.Game.Loaders;
using VortexArena.Game.Loaders.Models;
using VortexArena.Legacy.Csqc;
using VortexArena.Legacy.Presentation;
using VortexArena.Legacy.Protocol;
using VortexArena.QuakeC;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Legacy;

public sealed partial class GodotLegacyPresentation
{
    private sealed class BatchPart
    {
        public Mesh Mesh = null!;
        public Transform3D LocalTransform;
        public Material? Override;
        public MultiMesh MultiMesh = null!;
        public MultiMeshInstance3D Node = null!;
        public Rid Rid;
        public int Capacity;
        public float[] Buffer = Array.Empty<float>();
        public ulong LastHash;
        public int LastCount = -1;
        public bool Visible;
    }

    private sealed class StaticModelBatch
    {
        public bool Eligible;
        public float CullRadius;
        public readonly List<BatchPart> Parts = new();
        public readonly List<Transform3D> Transforms = new();
    }

    private struct BatchCullCache
    {
        public int Stamp;
        public NVec3 Origin;
        public bool Hidden;
    }

    private readonly Dictionary<(string Model, int Skin, bool CastShadow), StaticModelBatch> _staticBatches = new();
    private readonly List<StaticModelBatch> _activeStaticBatches = new();
    private readonly BatchCullCache[] _batchEdictCull = new BatchCullCache[DpProtocol.MaxEdicts];

    private static readonly bool s_noStaticBatch =
        System.Environment.GetEnvironmentVariable("VORTEX_LEGACY_NOBATCH") == "1";

    private void BeginStaticBatches()
    {
        for (int i = 0; i < _activeStaticBatches.Count; i++)
            _activeStaticBatches[i].Transforms.Clear();
        _activeStaticBatches.Clear();
    }

    private void ReleaseStaticBatches()
    {
        foreach (StaticModelBatch batch in _staticBatches.Values)
        {
            for (int i = 0; i < batch.Parts.Count; i++)
                if (GodotObject.IsInstanceValid(batch.Parts[i].Node))
                    batch.Parts[i].Node.QueueFree();
        }
        _staticBatches.Clear();
        _activeStaticBatches.Clear();
        Array.Clear(_batchEdictCull);
    }

    private static bool IsDefaultUnitVec(in QcVector v)
        => (v.X == 0f && v.Y == 0f && v.Z == 0f)
        || (MathF.Abs(v.X - 1f) < 1e-4f && MathF.Abs(v.Y - 1f) < 1e-4f && MathF.Abs(v.Z - 1f) < 1e-4f);

    /// <summary>
    /// Try to route a static opaque entity with default render state into its <see cref="MultiMeshInstance3D"/>
    /// batch. Returns true if the entity was handled (either appended or PVS-culled); returns false so the
    /// caller uses the normal per-entity <see cref="Proxy"/> path for animated/tinted/translucent/special models.
    /// </summary>
    private bool TrySubmitStaticBatch(int key, string model, int skin, in BoneMatrix placement,
        float scale, float alpha, int effects, int renderFlags, int colormap, in QcVector colorMod, in QcVector glowMod)
    {
        if (s_noStaticBatch || s_debugEntities || !View.DrawWorld || _levelQ1 is not null || model.Length == 0 || model[0] == '*')
            return false;
        // Only opaque, default-shaded, non-viewmodel, untinted models batch cleanly; EF_NOSHADOW / RF_NOSHADOW
        // are keyed into their own shadow-off MultiMesh batch so Xonotic pickups/casings/props batch too.
        if ((renderFlags & (RfExternalModel | RfViewModel | RfDepthHack | RfAdditive | RfFullBright)) != 0)
            return false;
        if ((effects & (EfNoDraw | EfAdditive | EfFullBright | EfDoubleSided | EfNoDepthTest)) != 0)
            return false;
        if (alpha < 0.996f)
            return false;
        if (colormap > 0 || !IsDefaultUnitVec(colorMod) || !IsDefaultUnitVec(glowMod))
            return false;
        if (IsDeferredModel(model) || IsQ1ModelName(model))
            return false;

        bool castShadow = (effects & EfNoShadow) == 0 && (renderFlags & RfNoShadow) == 0;
        (string, int, bool) batchKey = (model, skin, castShadow);
        if (!_staticBatches.TryGetValue(batchKey, out StaticModelBatch? batch))
        {
            if (!ModelAvailable(model) || _staticBatches.Count >= 512)
                return false;
            batch = CreateStaticBatch(model, skin, castShadow);
            _staticBatches[batchKey] = batch;
        }
        if (!batch.Eligible)
            return false;

        // If this key previously owned an individual Proxy node, hide it so it never double-draws.
        if (TryGetProxy(key, out Proxy? existing) && existing!.Shown && existing.Node is { } oldNode && GodotObject.IsInstanceValid(oldNode))
        {
            existing.Shown = false;
            oldNode.Visible = false;
        }

        if (!Finite(placement.Fwd) || !Finite(placement.Left) || !Finite(placement.Up) || !Finite(placement.Origin))
            return true;

        // Conservative PVS cull matching PvsCulled() so behind-wall pickups aren't uploaded or drawn.
        if (_cullOn && batch.CullRadius > 0f && _cullPvs is { } pvs)
        {
            if (!_cullNowKnown)
            {
                _cullNowKnown = true;
                _cullNowCluster = Finite(View.Origin) ? pvs.LeafCluster(pvs.FindLeaf(N(View.Origin))) : -1;
                if (_cullNowCluster != _cullStampNow || _cullPrevCluster != _cullStampPrev)
                {
                    _cullStampNow = _cullNowCluster;
                    _cullStampPrev = _cullPrevCluster;
                    _cullStamp++;
                }
            }
            if (_cullNowCluster >= 0 && _cullPrevCluster >= 0)
            {
                bool hidden;
                if ((uint)key < (uint)_batchEdictCull.Length
                    && _batchEdictCull[key].Stamp == _cullStamp
                    && NVec3.DistanceSquared(_batchEdictCull[key].Origin, placement.Origin) < CullPadding * CullPadding)
                {
                    hidden = _batchEdictCull[key].Hidden;
                }
                else
                {
                    float reach = batch.CullRadius * MathF.Max(1f, scale) + CullPadding * 2f;
                    NVec3 box = new(reach, reach, reach);
                    hidden = !pvs.BoxAnyClusterVisibleFrom(_cullNowCluster, placement.Origin - box, placement.Origin + box)
                        && (_cullPrevCluster == _cullNowCluster || !pvs.BoxAnyClusterVisibleFrom(_cullPrevCluster, placement.Origin - box, placement.Origin + box));
                    if ((uint)key < (uint)_batchEdictCull.Length)
                    {
                        _batchEdictCull[key] = new BatchCullCache { Stamp = _cullStamp, Origin = placement.Origin, Hidden = hidden };
                    }
                }
                if (hidden)
                {
                    CulledThisFrame++;
                    return true;
                }
            }
        }

        if (batch.Transforms.Count == 0)
            _activeStaticBatches.Add(batch);
        batch.Transforms.Add(IqmBuilder.ConjugateQuakeWorldToGodot(ToTransform(placement)));
        return true;
    }

    private StaticModelBatch CreateStaticBatch(string model, int skin, bool castShadow)
    {
        var batch = new StaticModelBatch();
        Node3D? proto = TakePrebuilt(model, skin, out ModelAnimator? anim);
        if (proto is null)
            proto = CreateModelNode(model, skin, out anim);
        if (proto is null)
            return batch;

        try
        {
            // Exclude vertex-animated, skeletal, MDL, and sprite models.
            if (anim is not null
                || proto is VortexArena.Game.Loaders.Models.MdlModel
                || proto is VortexArena.Game.Loaders.SpriteModel
                || IqmBuilder.FindSkeleton(proto) is not null
                || FindMorph(proto) is not null)
            {
                return batch;
            }

            var parts = new List<(Mesh Mesh, Transform3D Local, Material? Override)>();
            if (!CollectBatchParts(proto, Transform3D.Identity, parts) || parts.Count == 0 || parts.Count > 4)
                return batch;

            float reach = 0f;
            foreach (var (mesh, local, _) in parts)
            {
                Aabb box = mesh.GetAabb();
                reach = MathF.Max(reach, local.Origin.Length() + box.Position.Length() + box.Size.Length());
            }
            batch.CullRadius = reach > MaxCullRadius ? -1f : MathF.Max(64f, reach * 1.5f);

            const int InitialCap = 8;
            for (int p = 0; p < parts.Count; p++)
            {
                var (mesh, local, ov) = parts[p];
                var mm = new MultiMesh
                {
                    TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                    Mesh = mesh,
                    InstanceCount = InitialCap,
                    VisibleInstanceCount = 0,
                };
                var node = new MultiMeshInstance3D
                {
                    Name = $"StaticBatch_{p}",
                    Multimesh = mm,
                    MaterialOverride = ov,
                    CastShadow = castShadow
                        ? GeometryInstance3D.ShadowCastingSetting.On
                        : GeometryInstance3D.ShadowCastingSetting.Off,
                    Visible = false,
                };
                node.SetInstanceShaderParameter(PlayerSkinShader.GridLitUniform, 1.0f);
                _sceneRoot.AddChild(node);
                batch.Parts.Add(new BatchPart
                {
                    Mesh = mesh,
                    LocalTransform = local,
                    Override = ov,
                    MultiMesh = mm,
                    Node = node,
                    Rid = mm.GetRid(),
                    Capacity = InitialCap,
                    Buffer = new float[InitialCap * 12],
                });
            }
            batch.Eligible = true;
            return batch;
        }
        finally
        {
            if (GodotObject.IsInstanceValid(proto))
                proto.QueueFree();
        }
    }

    private static bool CollectBatchParts(Node node, Transform3D parentTransform, List<(Mesh Mesh, Transform3D Local, Material? Override)> into)
    {
        Transform3D local = node is Node3D n3 ? parentTransform * n3.Transform : parentTransform;
        if (node is MeshInstance3D mi)
        {
            if (mi.Mesh is null) return false;
            // MultiMeshInstance3D supports MaterialOverride but not per-surface override materials; bail out if any exist.
            int sc = mi.Mesh.GetSurfaceCount();
            for (int s = 0; s < sc; s++)
                if (mi.GetSurfaceOverrideMaterial(s) is not null)
                    return false;
            into.Add((mi.Mesh, local, mi.MaterialOverride));
        }
        foreach (Node child in node.GetChildren())
            if (!CollectBatchParts(child, local, into))
                return false;
        return true;
    }

    private void FlushStaticBatches()
    {
        foreach (StaticModelBatch batch in _staticBatches.Values)
        {
            if (!batch.Eligible) continue;
            int count = batch.Transforms.Count;
            if (count == 0)
            {
                for (int p = 0; p < batch.Parts.Count; p++)
                {
                    BatchPart part = batch.Parts[p];
                    if (part.Visible)
                    {
                        part.Visible = false;
                        part.MultiMesh.VisibleInstanceCount = 0;
                        part.Node.Visible = false;
                    }
                }
                continue;
            }

            // Compute fast hash and tight bounding box over transforms so stationary batches skip
            // MultimeshSetBuffer uploads and Godot frustum-culls off-screen batches.
            ulong hash = (ulong)count * 1099511628211UL;
            Vector3 minP = batch.Transforms[0].Origin, maxP = minP;
            for (int i = 0; i < count; i++)
            {
                Transform3D t = batch.Transforms[i];
                Vector3 o = t.Origin;
                if (o.X < minP.X) minP.X = o.X; else if (o.X > maxP.X) maxP.X = o.X;
                if (o.Y < minP.Y) minP.Y = o.Y; else if (o.Y > maxP.Y) maxP.Y = o.Y;
                if (o.Z < minP.Z) minP.Z = o.Z; else if (o.Z > maxP.Z) maxP.Z = o.Z;
                hash = MixF(hash, o.X); hash = MixF(hash, o.Y); hash = MixF(hash, o.Z);
                hash = MixF(hash, t.Basis.Column0.X); hash = MixF(hash, t.Basis.Column0.Y); hash = MixF(hash, t.Basis.Column0.Z);
                hash = MixF(hash, t.Basis.Column1.Y); hash = MixF(hash, t.Basis.Column2.Z);
            }
            float pad = batch.CullRadius > 0f ? batch.CullRadius : 512f;
            Aabb tightAabb = new(minP - new Vector3(pad, pad, pad), (maxP - minP) + new Vector3(pad * 2f, pad * 2f, pad * 2f));

            for (int p = 0; p < batch.Parts.Count; p++)
            {
                BatchPart part = batch.Parts[p];
                if (!part.Visible)
                {
                    part.Visible = true;
                    part.Node.Visible = true;
                }
                if (count > part.Capacity)
                {
                    int newCap = part.Capacity;
                    while (newCap < count) newCap *= 2;
                    part.Capacity = newCap;
                    part.MultiMesh.InstanceCount = newCap;
                    part.Buffer = new float[newCap * 12];
                    part.LastCount = -1;
                }
                if (part.LastCount != count || part.LastHash != hash)
                {
                    float[] buf = part.Buffer;
                    bool hasLocal = part.LocalTransform != Transform3D.Identity;
                    for (int i = 0; i < count; i++)
                    {
                        Transform3D t = hasLocal ? batch.Transforms[i] * part.LocalTransform : batch.Transforms[i];
                        Vector3 bx = t.Basis.Column0, by = t.Basis.Column1, bz = t.Basis.Column2, org = t.Origin;
                        int o = i * 12;
                        buf[o + 0] = bx.X; buf[o + 1] = by.X; buf[o + 2] = bz.X; buf[o + 3] = org.X;
                        buf[o + 4] = bx.Y; buf[o + 5] = by.Y; buf[o + 6] = bz.Y; buf[o + 7] = org.Y;
                        buf[o + 8] = bx.Z; buf[o + 9] = by.Z; buf[o + 10] = bz.Z; buf[o + 11] = org.Z;
                    }
                    RenderingServer.MultimeshSetBuffer(part.Rid, buf);
                    part.MultiMesh.VisibleInstanceCount = count;
                    part.Node.CustomAabb = tightAabb;
                    part.LastCount = count;
                    part.LastHash = hash;
                }
            }
        }
    }

    private static ulong MixF(ulong h, float v)
        => (h ^ (uint)BitConverter.SingleToInt32Bits(v)) * 1099511628211UL;
}
