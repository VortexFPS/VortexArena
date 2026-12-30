using Godot;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;

namespace VortexArena.Game;

/// <summary>
/// The presentation-side binding between a simulation <see cref="Entity"/> (Quake coords, Godot-free)
/// and a Godot <see cref="Node3D"/>. Implements <see cref="IEntityPresence"/> so it can be hung off
/// <see cref="Entity.Presence"/> (the client-only link declared in Framework/Entity.cs, kept as an
/// interface so the sim stays Godot-free per ADR-0008).
///
/// Each frame it pulls the entity's authoritative origin/yaw and writes them to the node's transform,
/// converting Quake (Z-up) -> Godot (Y-up) at the boundary. The sim owns the state; this node only
/// reflects it.
/// </summary>
public partial class EntityNode : Node3D, IEntityPresence
{
    /// <summary>The bound simulation entity. Set this (and optionally <see cref="Entity.Presence"/>) after construction.</summary>
    public Entity? Entity { get; set; }

    /// <summary>The model path and skin index currently built as children under this node, so
    /// <c>ClientWorld.OnEntityUpdate</c> can detect in-place model/skin swaps on reused slots and rebuild cleanly.</summary>
    public string BuiltModel { get; set; } = "";
    public int BuiltSkin { get; set; }

    // Visibility has two independent owners that must AND together: gameplay (item respawn-ghost / death fade)
    // and the §12.8 entity PVS cull. Routing both through these setters keeps them from clobbering each other
    // (a faded-out item behind a wall stays hidden; an in-PVS ghosting item still shows its ghost).
    private bool _gameplayVisible = true;
    private bool _pvsVisible = true;
    private bool _effectiveVisible = true;
    private bool _batchedByMultiMesh;
    private Transform3D _cachedTransform = Transform3D.Identity;
    private bool _hasCachedTransform;
    // The transform this node last wrote to Godot; void after ForceSync, a visibility regain or batching.
    private Transform3D _sentTransform;
    private bool _transformSent;
    private int _modelGeneration = 1;

    /// <summary>Monotonic counter bumped whenever child model nodes are attached, swapped, or removed under
    /// this EntityNode, letting CsqcModelEffects / ClientWorld.Batch validate mesh caches in pure C# with 0
    /// Godot interop calls.</summary>
    public int ModelGeneration => _modelGeneration;

    public void BumpModelGeneration() => _modelGeneration++;

    public override void _Notification(int what)
    {
        if (what == (int)NotificationChildOrderChanged)
            _modelGeneration++;
    }

    /// <summary>Last computed Godot-space transform (pure C# mirror so ClientWorld.Batch and frustum checks
    /// never pay a Godot <c>Node3D.Transform</c> interop read).</summary>
    public Transform3D CachedTransform => _hasCachedTransform ? _cachedTransform : Transform;

    /// <summary>When true, every child mesh of this node is hidden and rendered via ClientWorld's MultiMesh
    /// static batcher, so <see cref="SyncFromEntity"/> updates <see cref="CachedTransform"/> in pure C# and
    /// skips writing <c>Node3D.Transform</c> across Godot interop. Flipping back to false flushes immediately.</summary>
    public void SetBatchedByMultiMesh(bool batched)
    {
        if (_batchedByMultiMesh == batched) return;
        _batchedByMultiMesh = batched;
        _transformSent = false;
        if (!batched && _hasCachedTransform)
            Transform = _cachedTransform;
    }

    /// <summary>Effective render visibility (gameplay AND pvs), mirrored in managed state so the central
    /// drive loop (<see cref="DriveSync"/>) can gate the transform sync without an interop <c>Visible</c> read.</summary>
    public bool EffectiveVisible => _effectiveVisible;

    /// <summary>Recompute the ANDed Godot visibility from the two owners; on a hidden→visible regain, force a
    /// fresh sync next drive (the entity's origin may have changed while we were skipping its sync).</summary>
    private void ApplyVisible()
    {
        bool eff = _gameplayVisible && _pvsVisible;
        bool regained = eff && !_effectiveVisible;
        _effectiveVisible = eff;
        Visible = eff;
        if (regained) ForceSync();
    }

    /// <summary>Gameplay-side visibility (item ghost / death-fade). ANDs with the PVS cull for the final flag.</summary>
    public void SetGameplayVisible(bool v)
    {
        if (_gameplayVisible == v) return;
        _gameplayVisible = v;
        ApplyVisible();
    }

    /// <summary>(§12.8) PVS-cull visibility — true unless the entity's bounds are outside the camera's PVS.
    /// ANDs with the gameplay flag so neither owner overrides the other.</summary>
    public void SetPvsVisible(bool v)
    {
        if (_pvsVisible == v) return;
        _pvsVisible = v;
        ApplyVisible();
    }

    /// <summary>Attach to an entity and register this node as its presence link.</summary>
    public void Bind(Entity entity)
    {
        Entity = entity;
        entity.Presence = this;
        SyncFromEntity();
    }

    // R1 dirty-gate: SyncFromEntity is a pure function of (Origin, Angles, ScaleFactor, ItemAnimate) — plus the
    // render clock, but ONLY while ItemAnimate != 0 (bob/spin pickups) or ModelSpinRotate (MF_ROTATE key spin). So
    // the marshalled Position/Basis/Scale writes can be skipped whenever none of those inputs changed. The node's own _Process is disabled
    // (ClientWorld drives DriveSync from its central _entityNodes loop) to remove the per-node native->managed
    // callback — the dominant render-submission (rcpu) tax at ~150 entities × high fps.
    private System.Numerics.Vector3 _lastOrigin, _lastAngles;
    private float _lastScale;
    private byte _lastItemAnimate;
    private bool _syncValid;
    /// <summary>A flat icon stands still instead of floating and turning (QC ItemDraw: <c>item_simple &lt;= 0</c>).</summary>
    public bool HoldStill { get; set; }

    /// <summary>Drive one frame of transform sync (called from <c>ClientWorld._Process</c>'s central loop),
    /// skipping the interop writes when nothing the sync reads has changed. An animating pickup
    /// (<c>ItemAnimate != 0</c>) is time-driven, so it always re-syncs.</summary>
    public void DriveSync()
    {
        Entity? e = Entity;
        if (e is null) return;
        // Time-driven anims must re-sync every frame regardless of the dirty-gate: ItemAnimate (bob/spin pickups)
        // and ModelSpinRotate (MF_ROTATE — the pickup-key 100°/s spin main adds in SyncFromEntity, which reads the
        // render clock but is NOT coupled to ItemAnimate). Otherwise skip when nothing the sync reads changed.
        if ((e.ItemAnimate == 0 || HoldStill) && !e.ModelSpinRotate && _syncValid
            && e.Origin == _lastOrigin && e.Angles == _lastAngles
            && e.ScaleFactor == _lastScale && e.ItemAnimate == _lastItemAnimate)
            return; // unchanged → skip the marshalled Position/Basis/Scale writes
        SyncFromEntity();
        _lastOrigin = e.Origin;
        _lastAngles = e.Angles;
        _lastScale = e.ScaleFactor;
        _lastItemAnimate = e.ItemAnimate;
        _syncValid = true;
    }

    /// <summary>Force the next <see cref="DriveSync"/> to re-sync regardless of the dirty-gate (model swap /
    /// visibility regain — see <see cref="ApplyVisible"/>).</summary>
    public void ForceSync()
    {
        _syncValid = false;
        _transformSent = false;
    }

    // (perf 2026-08-03) PVS-test memo. BoxAnyClusterVisibleFrom is a recursive BSP descent per entity per
    // frame — the dominant cost of the entity drive at ~165 entities. Its result is a pure function of
    // (viewpoint cluster set, entity bounds), so it only has to be recomputed when one of those actually
    // changes: the caller stamps the viewpoint set (bumped when the camera crosses a cluster or the active
    // portal-exit set changes), and we re-test on our side only when the entity has moved far enough that a
    // margin-sized box around it could span a different leaf. Items and idle players are static, so the steady
    // state is a couple of tests a frame instead of one per entity.
    private int _pvsStamp = int.MinValue;
    private System.Numerics.Vector3 _pvsTestedAt;
    private float _pvsTestedHalf;
    private bool _pvsTestedResult;
    private int _pvsMeshRadiusGen = -1;
    private float _pvsMeshRadius;

    /// <summary>Cached bounding radius (from this node's origin to the farthest corner of any descendant
    /// <see cref="MeshInstance3D"/> in local space), recomputed only when <see cref="ModelGeneration"/> changes
    /// (zero Godot interop on steady-state frames).</summary>
    public float GetPvsMeshRadius()
    {
        if (_pvsMeshRadiusGen == _modelGeneration)
            return _pvsMeshRadius;
        _pvsMeshRadiusGen = _modelGeneration;
        _pvsMeshRadius = MeasureDescendantMeshRadius(this, Transform3D.Identity);
        return _pvsMeshRadius;
    }

    private static float MeasureDescendantMeshRadius(Node root, in Transform3D parentTransform)
    {
        float reach = 0f;
        int count = root.GetChildCount();
        for (int i = 0; i < count; i++)
        {
            Node child = root.GetChild(i);
            Transform3D local = child is Node3D n3 ? parentTransform * n3.Transform : parentTransform;
            if (child is MeshInstance3D mi && mi.Mesh is { } mesh)
            {
                Aabb box = local * mesh.GetAabb();
                Vector3 center = box.Position + box.Size * 0.5f;
                float r = center.Length() + box.Size.Length() * 0.5f;
                if (r > reach) reach = r;
            }
            if (child.GetChildCount() > 0)
            {
                float sub = MeasureDescendantMeshRadius(child, local);
                if (sub > reach) reach = sub;
            }
        }
        return reach;
    }

    /// <summary>True when the cached PVS verdict is still valid for this viewpoint stamp, origin, and half-extent.
    /// <paramref name="moveTolerance"/> is how far the entity may drift before a re-test is required.</summary>
    public bool TryGetCachedPvs(int stamp, in System.Numerics.Vector3 origin, float halfExtent, float moveTolerance, out bool visible)
    {
        visible = _pvsTestedResult;
        return _pvsStamp == stamp
            && halfExtent <= _pvsTestedHalf + 0.01f
            && System.Numerics.Vector3.DistanceSquared(origin, _pvsTestedAt) <= moveTolerance * moveTolerance;
    }

    /// <summary>Record a fresh PVS verdict for this viewpoint stamp, origin, and half-extent.</summary>
    public void CachePvs(int stamp, in System.Numerics.Vector3 origin, float halfExtent, bool visible)
    {
        _pvsStamp = stamp;
        _pvsTestedAt = origin;
        _pvsTestedHalf = halfExtent;
        _pvsTestedResult = visible;
    }

    /// <summary>Copy the bound entity's origin, angles and scale onto this node's transform (Quake -> Godot).</summary>
    public void SyncFromEntity()
    {
        if (Entity is null)
            return;

        Vector3 position = Coords.ToGodot(Entity.Origin);
        float yawDeg = Entity.Angles.Y;

        // QC ItemDraw bob+spin (client/items/items.qc): a world pickup with an animation class floats on a sine
        // wave and spins about yaw, all client-side. The bob's base offset also lifts the model clear of the
        // floor it rests on (otherwise a tall item like megahealth renders half-sunk). Resting items use absolute
        // client time so a class bobs in phase, matching QC's anim_start_time == 0 path.
        if (Entity.ItemAnimate != 0 && !HoldStill)
        {
            float time = VortexArena.Game.Client.ClientRenderTime.Clock > 0f
                ? VortexArena.Game.Client.ClientRenderTime.Clock
                : (Api.Services is not null ? Api.Clock.Time : 0f);
            (float bobHeight, float yawSpinDeg) = ItemBobAnim.Sample(Entity.ItemAnimate, time);
            position.Y += bobHeight; // Quake +Z (up) maps to Godot +Y under ToGodot=(x,z,-y)
            yawDeg += yawSpinDeg;
        }

        // QC MF_ROTATE (csqcmodel_hooks.qc:617-623, the pickup-key model flag): a steady yaw spin of
        // '0 100 0' * fmod(time, 3.6) added on top of the entity's base angles (100°/s, wrapping every 3.6 s =
        // a full 360°). Keys-only in all of Base; carried as a render-only bool on the shared edict.
        if (Entity.ModelSpinRotate)
        {
            float time = VortexArena.Game.Client.ClientRenderTime.Clock > 0f
                ? VortexArena.Game.Client.ClientRenderTime.Clock
                : (Api.Services is not null ? Api.Clock.Time : 0f);
            yawDeg += 100f * (time % 3.6f);
        }

        // Combine Position + Basis + Scale into ONE Transform write (1 Godot interop call instead of 2-3).
        Basis basis = Coords.EntityBasis(new System.Numerics.Vector3(Entity.Angles.X, yawDeg, Entity.Angles.Z), Entity.Model);

        // [T48] Prop scale (QC .scale → Entity.ScaleFactor, models.qc g_model_init). 0 = unset (= 1).
        float s = Entity.ScaleFactor;
        if (s > 0f && System.MathF.Abs(s - 1f) > 0.001f)
            basis = basis.Scaled(new Vector3(s, s, s));

        var xform = new Transform3D(basis, position);
        _cachedTransform = xform;
        _hasCachedTransform = true;
        // Transform3D's == is exact, so a node is only left alone when Godot already holds these very numbers.
        if (!_batchedByMultiMesh && !(_transformSent && xform == _sentTransform))
        {
            Transform = xform;
            _sentTransform = xform;
            _transformSent = true;
        }
    }
}
