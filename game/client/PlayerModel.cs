using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Formats.Iqm;
using VortexArena.Formats.Sidecars;
using VortexArena.Common.Framework;
using VortexArena.Common.Math;
using VortexArena.Common.Gameplay;
using VortexArena.Engine.Simulation;
using VortexArena.Game.Loaders.Models;
using SN = System.Numerics;

namespace VortexArena.Game.Client;

/// <summary>
/// A networked player's rendered model: the IQM <see cref="Skeleton3D"/> scene (built by
/// <see cref="IqmBuilder"/>) driven each frame by the CPU skeletal poser <see cref="PlayerSkeleton"/> — the
/// upper/lower-body split (the torso plays an aim pose while the legs run/strafe) plus the view-pitch AIM
/// bones, exactly as <c>player_skeleton.qc</c> does. Replaces the morph/placeholder path for players.
///
/// Each frame we synthesize the four-pose <see cref="SkeletonAnim"/> from the entity's movement state
/// (<see cref="LocomotionBlend"/>), run <see cref="PlayerSkeleton.FromLayers"/>, then push every bone's posed
/// model-space transform onto the <see cref="Skeleton3D"/> — conjugated from Quake space into Godot space via
/// <see cref="IqmBuilder.ConjugateQuakeWorldToGodot"/> and localized against its parent, so the posed mesh
/// stays consistent with the world-conjugated rests + skin. The built-in <see cref="AnimationPlayer"/> is
/// stopped so it can't fight these per-frame writes.
/// </summary>
public partial class PlayerModel : Node3D
{
    private Skeleton3D _skeleton = null!;
    private SkeletonManager _mgr = null!;
    private PlayerSkeleton _player = null!;
    private int _skel;

    private PlayerAnimation _animation = null!;
    private PlayerCorpse _corpse = null!;

    // 3.3: off-screen / distant pose-cull state (gated by cl_pose_cull at the call site). The notifier tracks
    // whether this model is on-screen; when culling is enabled we skip the interop pose PUSH for an off-screen
    // remote player and refresh distant on-screen players at half rate. Animation clocks still advance
    // every frame so the next visible frame shows the current pose.
    private VisibleOnScreenNotifier3D? _visNotifier;
    private bool _onScreen = true;   // assume visible until the notifier says otherwise (no stale first frame)
    private bool _forcePush = true;  // push a fresh pose the next call (set on visibility regain + first frame)
    private bool _deadPoseFrozen;    // true once a settled corpse's final bone pose has been pushed to RS
    private int _farPhase;           // per-model parity bit for the distance half-rate stagger
    private int _frameTick;          // running Pose-call counter, parity-matched against _farPhase
    private static int _farPhaseSeq; // running counter to spread the phase across models

    // QW1: a child Node3D that tracks the resolved weapon bone ("tag_weapon"), so a remote skeletal player's
    // held weapon attaches to the HAND bone, not the body root. Parented under the Skeleton3D so its transform
    // is in the same space as the posed bones (worldGodot[]); PushBones sets its local transform from the
    // resolved BoneWeapon. Null when the weapon bone is unresolved (the caller falls back to old behavior).
    private Node3D? _tagWeapon;
    private bool _limp;
    private int _boneWeaponIndex; // 0-based index into the Skeleton3D bones (BoneWeapon - 1); -1 = unresolved

    /// <summary>The marker tracking the resolved weapon bone, or null when the bone is unresolved / not skeletal.
    /// Used by <c>ClientWorld.GetAttachmentMarker</c> to attach a remote player's weapon to the hand bone.</summary>
    public Node3D? TagWeaponMarker => _tagWeapon;
    internal bool DrivesWeaponSwitch => Active && _player.DrivesWeaponSwitch;

    /// <summary>True once the skeleton + poser are wired (a non-skeletal IQM stays a static prop).</summary>
    public bool Active { get; private set; }

    /// <summary>The networked entity this model renders (set when attached; <c>ClientWorld._Process</c> poses it).</summary>
    public Entity? Bound { get; set; }

    /// <summary>Normalized <c>(model, skin)</c> pool key assigned once skeletal setup succeeds, so
    /// <see cref="ClientWorld"/> can recycle built player nodes across deaths/respawns/corpses without
    /// rebuilding IQM scenes or reallocating Vulkan skinning descriptors mid-match.</summary>
    internal string? PoolKey { get; set; }

    /// <summary>Temporarily suppresses native resource teardown inside <see cref="_ExitTree"/> while
    /// reparenting this model into or out of <see cref="ClientWorld"/>'s live node pool.</summary>
    internal bool PreserveOnExitTree { get; set; }

    internal bool CanPool => Active && _placeholder is null && !string.IsNullOrEmpty(PoolKey)
        && GodotObject.IsInstanceValid(_bodyRoot) && !IsQueuedForDeletion();

    internal static string MakePoolKey(string model, int skin)
        => string.Concat(model.ToLowerInvariant(), "#", skin.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private readonly List<(MeshInstance3D Mesh, GeometryInstance3D.ShadowCastingSetting BaseCastShadow)> _baseMeshShadows = new();

    private void RecordBaselineMeshShadows(Node root)
    {
        _baseMeshShadows.Clear();
        CollectBaselineShadows(root, _baseMeshShadows);
    }

    private static void CollectBaselineShadows(Node node, List<(MeshInstance3D, GeometryInstance3D.ShadowCastingSetting)> dst)
    {
        if (node is MeshInstance3D mi)
            dst.Add((mi, mi.CastShadow));
        int count = node.GetChildCount();
        for (int i = 0; i < count; i++)
            CollectBaselineShadows(node.GetChild(i), dst);
    }

    private void RestoreBaselineMeshShadows()
    {
        for (int i = 0; i < _baseMeshShadows.Count; i++)
        {
            (MeshInstance3D mi, GeometryInstance3D.ShadowCastingSetting baseShadow) = _baseMeshShadows[i];
            if (GodotObject.IsInstanceValid(mi))
                mi.CastShadow = baseShadow;
        }
    }

    // The meshes of the full model and its simpler versions, finest first; null when there is only the one.
    private Mesh[]? _details;
    private MeshInstance3D? _detailed;

    /// <summary>Which version is drawn: 0 is the full model.</summary>
    internal int Detail { get; private set; }

    internal bool HasDetails => _details is not null;

    /// <summary>
    /// Draw a simpler version of the model, or the full one again. Every visible player's vertices are moved with
    /// the skeleton each frame, so far away this saves most of a character's cost. The versions share materials,
    /// surfaces and bones: tints, light and pose carry on as they were.
    /// </summary>
    internal void SetDetail(int level)
    {
        if (_details is not { } all || !GodotObject.IsInstanceValid(_detailed))
            return;
        level = Math.Clamp(level, 0, all.Length - 1);
        if (level == Detail || !GodotObject.IsInstanceValid(all[level]))
            return;
        Detail = level;
        _detailed!.Mesh = all[level];
        if (_directSkinningActive && _rsSkelRid.IsValid)
            RenderingServer.InstanceAttachSkeleton(_detailed.GetInstance(), _rsSkelRid);
    }

    // What the player wears over the model. Made when they first wear something.
    private PlayerWear? _wear;
    private IqmData? _wearBody;

    /// <summary>There is a cape on this player that has to be moved each frame.</summary>
    internal bool HasCape => _wear is { Flows: true };

    /// <summary>What the hat and cape hang from, for whoever dresses or lights them.</summary>
    internal Node3D? WornRoot => _wear;

    /// <summary>A hat can go on this model. A character made with one keeps that one.</summary>
    internal bool TakesHat => _wearBody is null || WearCache.TakesHat(_wearBody);

    /// <summary>Wear this hat and this cape, by their numbers in the catalog; 0 is none. Cheap to repeat every frame, which
    /// is also how something still being cut gets put on. True when there are other meshes than before.</summary>
    internal bool Wear(int hat, int cape)
    {
        if (_wear is null)
        {
            if ((hat | cape) == 0 || !Active || _wearBody is null)
                return false;
            _wear = new PlayerWear(this, _wearBody);
            _skeleton.AddChild(_wear);
        }
        if (!_wear.Choose(hat, cape))
            return false;
        _alphaMeshesDirty = true;
        (GetParent() as EntityNode)?.BumpModelGeneration();
        return true;
    }

    internal bool PrepareCape(double now, bool coarse, System.Numerics.Vector3 run = default)
    {
        if (_wear is null)
            return false;
        if (KeepSkeleton) _wear.Follow(); // its owner posed it further
        return _wear.Prepare(now, coarse, run);
    }

    internal void MoveCape() => _wear!.Move();
    internal void ShowCape() => _wear!.Upload();

    /// <summary>The three steps of a cape at once, where there is only one to move.</summary>
    internal void DriveCape(double now, System.Numerics.Vector3 run = default)
    {
        if (!PrepareCape(now, false, run))
            return;
        MoveCape();
        ShowCape();
    }

    /// <summary>Take hat and cape off, for good or until the model is worn by somebody else.</summary>
    internal void TakeOffWear()
    {
        if (_wear is not { } wear)
            return;
        _wear = null;
        if (!IsInstanceValid(wear))
            return;
        wear.Strip();
        wear.Free();
        _alphaMeshesDirty = true;
        (GetParent() as EntityNode)?.BumpModelGeneration();
    }

    /// <summary>Where a joint is in the current pose, in the skeleton's space.</summary>
    internal bool TryGetJoint(int joint, out Transform3D pose)
    {
        if (!KeepSkeleton || (uint)joint >= (uint)_skeleton.GetBoneCount())
            return TryGetBoneGlobalPose(joint, out pose);
        pose = _skeleton.GetBoneGlobalPose(joint);
        return true;
    }

    private void FindDetails(Node3D body)
    {
        _details = null;
        _detailed = null;
        Detail = 0;
        if (IqmBuilder.FindSkeleton(body) is not { } skeleton)
            return;
        foreach (Node child in skeleton.GetChildren())
            if (child is MeshInstance3D { Mesh: { } full } mi && IqmBuilder.Coarser(full) is { } coarser)
            {
                _detailed = mi;
                _details = [full, .. coarser];
                return;
            }
    }

    internal void PrepareForPool(Node3D detachTarget)
    {
        TakeOffWear();
        // Detach any third-person held weapon still hanging off tag_weapon so it neither leaks into
        // the next borrower nor gets hidden/freed under the pool root.
        if (_tagWeapon is not null && GodotObject.IsInstanceValid(_tagWeapon) && _tagWeapon.GetChildCount() > 0)
        {
            foreach (Node child in _tagWeapon.GetChildren())
            {
                if (child is Node3D n3)
                {
                    _tagWeapon.RemoveChild(n3);
                    n3.Visible = false;
                    detachTarget.AddChild(n3);
                }
            }
        }
        RestoreBaselineMeshShadows();
        Bound = null;
        FrozenHold = false;
        Visible = false;
        _deadPoseFrozen = false;
        _forcePush = true;
        _onScreen = true;
        _frameTick = 0;
        _lastAlphaApplied = float.NaN;
        _alphaMeshesDirty = true;
        _skinPushed = null;
        _bonePushed = null;
        _animation?.Reset();
        if (_animation is not null) _corpse = new PlayerCorpse(_animation);
        _limp = false;
        _pendingEntity = null!;
    }

    internal void PrepareForReuse(string shellName)
    {
        RestoreBaselineMeshShadows();
        Name = shellName;
        Visible = true;
        FrozenHold = false;
        _deadPoseFrozen = false;
        _forcePush = true;
        _onScreen = true;
        _frameTick = 0;
        _lastAlphaApplied = float.NaN;
        _alphaMeshesDirty = true;
        _skinPushed = null;
        _bonePushed = null;
        _farPhase = (_farPhaseSeq++) & 1;
        _animation?.Reset();
        if (_animation is not null) _corpse = new PlayerCorpse(_animation);
        _limp = false;
        _pendingEntity = null!;
    }

    private bool _needsRebindAfterTreeEnter;

    public override void _EnterTree()
    {
        // Note: Godot delivers NOTIFICATION_ENTER_TREE top-down, so child Skeleton3D / MeshInstance3D nodes
        // enter the tree AFTER this callback (resetting Skeleton3D.process_internal and detaching the direct
        // RS skeleton RID in MeshInstance3D::_resolve_skeleton_path). Mark dirty so RebindDirectSkinning()
        // runs immediately after AddChild completes (and defensively on the first PushBones).
        if (_directSkinningActive && _rsSkelRid.IsValid)
            _needsRebindAfterTreeEnter = true;
    }

    /// <summary>Re-attach the direct RenderingServer skeleton RID to every skinned child mesh and re-silence
    /// <see cref="Skeleton3D"/> internal processing AFTER the full subtree has finished entering the SceneTree.</summary>
    internal void RebindDirectSkinning()
    {
        if (!_directSkinningActive || !_rsSkelRid.IsValid)
            return;
        _needsRebindAfterTreeEnter = false;
        if (GodotObject.IsInstanceValid(_skeleton))
        {
            _skeleton.SetProcessInternal(false);
            _skeleton.SetProcess(false);
        }
        for (int i = 0; i < _rsSkinnedMeshes.Count; i++)
        {
            MeshInstance3D mi = _rsSkinnedMeshes[i];
            if (GodotObject.IsInstanceValid(mi))
            {
                RenderingServer.InstanceAttachSkeleton(mi.GetInstance(), _rsSkelRid);
                s_meshDirectSkelRid[mi.GetInstanceId()] = _rsSkelRid;
            }
        }
    }

    /// <summary>
    /// [freezetag.presentation.frozen_anim] When set, hold the skeleton in the frozen standing/idle pose: the
    /// legs are pinned to the idle locomotion (the morph holds one frame) and the
    /// upper-body action overlay is skipped (a frozen player plays no shoot/pain torso). The body still aims with
    /// view pitch, matching Base, which sets the frozen frame and stops the animation.
    /// </summary>
    public bool FrozenHold { get; set; }

    /// <summary>Pose the visible Skeleton3D rather than the renderer's own copy, for an owner that edits the
    /// pose afterwards (the Forge studio). Set before <see cref="Setup"/>.</summary>
    public bool KeepSkeleton { get; init; }

    /// <summary>Go to a moment of the current movement clip; the next pose shows it.</summary>
    public void Seek(float time) => _animation.Seek(time);

    // --- streaming placeholder (perf §9.4 Wave 1) ---------------------------------------------------------
    // While the skeletal model parses on the thread pool, the player renders as this shared gray box (the
    // same one ClientWorld drops for an unresolvable model). Shared mesh+material: a per-shell
    // StandardMaterial3D would compile a fresh pipeline per player. The box also matters for correctness:
    // CsqcModelEffects caches the node's mesh list and re-collects when a cached mesh is FREED — clearing
    // the placeholder is what invalidates that cache once the real meshes arrive.
    private static readonly BoxMesh PlaceholderMesh = new() { Size = new Vector3(24f, 56f, 24f) };
    private static readonly StandardMaterial3D PlaceholderMaterial = new() { AlbedoColor = new Color(0.6f, 0.6f, 0.65f) };
    /// <summary>True for the box every player shares while its model loads: nobody may free it.</summary>
    internal static bool IsPlaceholder(Resource r) => ReferenceEquals(r, PlaceholderMesh) || ReferenceEquals(r, PlaceholderMaterial);
    private MeshInstance3D? _placeholder;
    private Node3D? _bodyRoot;

    /// <summary>Show the streaming placeholder box (no-op if already shown). Cleared by <see cref="Setup"/>.</summary>
    public void ShowPlaceholder()
    {
        if (_placeholder is not null)
            return;
        _placeholder = new MeshInstance3D
        {
            Name = "Placeholder",
            Mesh = PlaceholderMesh,
            Position = new Vector3(0f, 28f, 0f),
            MaterialOverride = PlaceholderMaterial,
        };
        _alphaMeshesDirty = true;
        AddChild(_placeholder);
        (GetParent() as EntityNode)?.BumpModelGeneration();
    }

    /// <summary>Drop the streaming placeholder (the freed mesh is what re-triggers the csqc mesh-list collect).</summary>
    public void ClearPlaceholder()
    {
        if (_placeholder is null)
            return;
        if (GodotObject.IsInstanceValid(_placeholder))
            _placeholder.QueueFree();
        _placeholder = null;
        _alphaMeshesDirty = true;
        (GetParent() as EntityNode)?.BumpModelGeneration();
    }

    /// <summary>
    /// Build the poser over an already-built IQM scene (<paramref name="iqmRoot"/>, the <see cref="IqmBuilder"/>
    /// output) parsed from <paramref name="iqm"/>, using its animation clips and skeletal parameters.
    /// </summary>
    public void Setup(IqmData iqm, Node3D iqmRoot, IReadOnlyList<FrameGroup>? groups, ModelInfo? info)
    {
        ClearPlaceholder(); // the real model replaces the streaming box (even the non-skeletal static prop)

        // The CPU poser owns the bones — silence the AnimationPlayer so it can't overwrite our per-frame
        // poses, and disable its Godot processing so it costs zero C++ SceneTree overhead. This must happen
        // BEFORE the scene enters the tree: autoplay fires on tree entry, and setting Autoplay afterwards is a
        // no-op (Godot warns). On the streamed path Setup runs on a shell that is ALREADY in the tree, so the
        // AddChild below is the tree entry.
        foreach (Node child in iqmRoot.GetChildren())
            if (child is AnimationPlayer ap)
            {
                ap.Stop();
                ap.Autoplay = "";
                ap.SetProcess(false);
                ap.SetPhysicsProcess(false);
                ap.SetProcessInternal(false);
            }

        _bodyRoot = iqmRoot;
        _alphaMeshesDirty = true;
        RecordBaselineMeshShadows(iqmRoot);
        FindDetails(iqmRoot);
        Skeleton3D? skel = IqmBuilder.FindSkeleton(iqmRoot);
        if (skel is null || iqm.Joints.Length == 0)
        {
            AddChild(iqmRoot);
            (GetParent() as EntityNode)?.BumpModelGeneration();
            return; // not skeletal — render it as the static prop it is
        }

        _skeleton = skel;
        _boneCount = -1;      // a different skeleton: nothing has been sent to it yet (see PushBones)
        _bonePushed = null;
        _boneParents = null;
        ReleaseDirectSkinning();
        // Detach Skeleton3D skin binding BEFORE AddChild(iqmRoot) enters the SceneTree so Godot's Skeleton3D
        // never allocates a throwaway Vulkan skeleton storage buffer during NOTIFICATION_ENTER_TREE. Then
        // re-disable Skeleton3D internal processing AFTER AddChild because Skeleton3D::NOTIFICATION_ENTER_TREE
        // unconditionally re-enables set_process_internal(true).
        SetupDirectSkinning(iqmRoot, skel);
        AddChild(iqmRoot);
        // A streamed model gets here while this node is already in the tree. Its meshes have just entered, which made
        // Godot drop their skeleton, and our own _EnterTree will not run again to notice: they would stay in the bind pose.
        RebindDirectSkinning();
        (GetParent() as EntityNode)?.BumpModelGeneration();
        var model = new IqmSkeletalModel(iqm);
        _mgr = new SkeletonManager();
        _skel = _mgr.Create(model);
        if (_skel == 0)
            return;

        PlayerSkeletonConfig cfg = info is not null
            ? PlayerSkeletonConfig.FromModelInfo(info, _mgr, _skel)
            : new PlayerSkeletonConfig();
        _player = new PlayerSkeleton(_mgr, model, cfg);
        _wearBody = iqm;

        _animation = new PlayerAnimation(iqm, groups, cfg.BoneUpperBody > 0) { Touchdown = step => SteppedDown?.Invoke(this, step) };
        _corpse = new PlayerCorpse(_animation);

        // QW1: wire the weapon-tag marker once the poser knows the resolved weapon bone. BoneWeapon is a 1-based
        // bonenum (0 = unresolved); the Skeleton3D bones are 0-based in the SAME order, so the index is
        // BoneWeapon - 1. Parent the marker under the Skeleton3D so PushBones can drive its LOCAL transform from
        // worldGodot[boneIdx] (already in the skeleton's pose space). Leave it null when the bone is unresolved so
        // GetAttachmentMarker falls back to the old entity-root behavior.
        _boneWeaponIndex = _player.BoneWeapon - 1;
        if (_boneWeaponIndex >= 0 && _boneWeaponIndex < _skeleton.GetBoneCount())
        {
            _tagWeapon = new Node3D { Name = "tag_weapon" };
            _skeleton.AddChild(_tagWeapon);
        }
        else
        {
            _boneWeaponIndex = -1;
        }

        Active = true;

        // Pure-C# multi-frustum union culling in ClientWorld (CameraFrustumCache.SphereOutsideAllActiveGodot)
        // handles off-screen pose culling without needing a Godot VisibleOnScreenNotifier3D BVH entry/signal
        // bridge per player model.
        _farPhase = (_farPhaseSeq++) & 1;
    }

    /// <summary>A ragdoll moves this player, who may lie some way from their origin.</summary>
    public bool Limp => _limp;

    /// <summary>
    /// Pose the skeleton for this frame from the entity's movement + view pitch. <paramref name="dt"/> advances
    /// the legs clip. Call once per rendered frame from <c>ClientWorld._Process</c>.
    /// <para>
    /// 3.3 pose-cull: when <paramref name="cullEnabled"/> is set (cl_pose_cull) the interop bone PUSH is skipped
    /// for an off-screen REMOTE player and halved for distant on-screen players (<paramref name="distSqToView"/>
    /// beyond <paramref name="cullDistSq"/>). The animation clocks advance every frame. Bone synthesis and
    /// upload run only when the model needs a visible pose.
    /// <paramref name="isLocal"/> forces a full push (the local player's own model is never culled). The hints
    /// default so existing callers (the <c>--skeleton-smoke</c> test) keep cull OFF and push every frame.
    /// </para>
    /// </summary>
    /// <param name="ground">Finds the floor for the boots of walking players; flat ground without it.</param>
    /// <param name="riding">The player stands on a moving lift or train (see <see cref="PlayerGait.Body"/>).</param>
    /// <param name="ragdolls">What dead players fall on; they play their death clip without it.</param>
    /// <param name="hidden">The model is not drawn at all this frame (the caller hid the node: a player
    /// outside the server's view set, or the one the camera sits inside). Its clocks still advance, but the
    /// pose is neither synthesised nor sent - see the note where the push is decided.</param>
    public void Pose(Entity e, float dt, bool cullEnabled = false, bool isLocal = false,
        float distSqToView = 0f, float cullDistSq = 0f, float serverNow = float.NaN,
        bool hidden = false, float blendTime = 0.05f, float moveBlend = 0.11f,
        bool proceduralLegs = true, GroundProbe? ground = null, bool riding = false, RagdollStage? ragdolls = null)
    {
        if (!PreparePose(e, dt, cullEnabled, isLocal, distSqToView, cullDistSq, serverNow, hidden, blendTime, moveBlend,
                proceduralLegs, ground, riding, ragdolls))
            return;
        using (FrameProfiler.Scope("cw.player.pose"))
            ComputePoseCpu();
        FlushBones();
    }

    private Entity _pendingEntity = null!;
    private SkeletonAnim _pendingLower;
    private SkeletonAnim _pendingUpper;
    private float _pendingAimPitch;
    private bool _pendingDead;

    /// <summary>Phase 1 (main thread): apply per-entity alpha, advance animation clocks, evaluate visibility/cull
    /// gating, and size CPU pose buffers. Returns true when <see cref="ComputePoseCpu"/> + <see cref="FlushBones"/>
    /// should run this frame.</summary>
    internal bool PreparePose(Entity e, float dt, bool cullEnabled = false, bool isLocal = false,
        float distSqToView = 0f, float cullDistSq = 0f, float serverNow = float.NaN,
        bool hidden = false, float blendTime = 0.05f, float moveBlend = 0.11f,
        bool proceduralLegs = true, GroundProbe? ground = null, bool riding = false, RagdollStage? ragdolls = null)
    {
        // Render the networked per-entity alpha (Cloaked / fades) when visible, before the skeletal early-out so
        // a non-skeletal static prop / streaming placeholder also fades. Skipped while hidden (PVS-culled or
        // first-person local body) to avoid 4-6 native interop checks per hidden player per frame.
        if (!hidden)
            ApplyAlpha(e.Alpha);

        if (!Active) return false;

        bool dead = e.DeadState is DeadFlag.Dying or DeadFlag.Dead || (e.Health <= 0f && e.MaxHealth > 0f);
        if (dead && _corpse.NotYet(e, ragdolls))
            dead = false;
        if (!dead)
            _deadPoseFrozen = false;
        bool limp;
        using (FrameProfiler.Scope("cw.player.ragdoll"))
            limp = _corpse.Advance(e, dead, dt, ragdolls);
        if (limp != _limp)
        {
            _limp = limp;
            _deadPoseFrozen = false;
            _forcePush = true;
        }
        bool last = _corpse.WantsLivePose; // the pose they died in, even if nobody is looking
        // Resolve the animation tracks even when culled so the next visible pose has current
        // clip times and transitions. Skip the skeleton build and upload when nothing is drawn.
        SkeletonAnim lower, upper;
        using (FrameProfiler.Scope("cw.player.gait"))
            (lower, upper) = _animation.Pose(e, dead && !last, FrozenHold, dt, serverNow, blendTime, moveBlend,
                proceduralLegs, hidden ? null : ground, riding); // nobody sees where a hidden player's boots land
        bool doPush;
        if (hidden) doPush = false;
        else if (dead && _deadPoseFrozen && _animation.DeadPoseSettled && !_forcePush) doPush = false;
        else if (!cullEnabled || isLocal) doPush = true;
        else if (_forcePush) doPush = true;
        else if (_visNotifier is not null && !_onScreen) doPush = false;
        else if (cullDistSq > 0f && distSqToView > cullDistSq && !(limp && !_corpse.Still(e))) doPush = ((_frameTick & 1) == _farPhase);
        else doPush = true;
        _frameTick++;
        if (!doPush && !last || limp && _corpse.Still(e) && !_forcePush)
            return false;

        int n = _boneCount >= 0 ? _boneCount : (_boneCount = _skeleton.GetBoneCount());
        if (_worldGodot is null || _worldGodot.Length != n)
            _worldGodot = new Transform3D[n];
        if (_directSkinningActive && _bindBones is { } bindBones)
        {
            int bindCount = bindBones.Length;
            if (_skinPending is null || _skinPending.Length != bindCount)
                _skinPending = new Transform3D[bindCount];
        }

        // Aim-bone pitch for the torso/arms. Remote players come through ClientEntityView, which renders the BODY
        // yaw-only (#50, e.Angles.X forced to 0) and parks the view pitch on the render-only ViewPitch field (#7)
        // — read that. The local player's own body (third-person crosshair-chase) is bound to a direct entity that
        // never passed through that choke point, so its pitch still rides Angles.X and ViewPitch is 0; fall back to
        // Angles.X there. The two are never both non-zero, so this can't double-count.
        _pendingEntity = e;
        _pendingLower = lower;
        _pendingUpper = upper;
        _pendingAimPitch = e.ViewPitch != 0f ? e.ViewPitch : e.Angles.X;
        _pendingDead = dead && !last;
        return true;
    }

    /// <summary>Phase 2 (pure C#, zero Godot calls, thread-safe per instance): run CPU skeletal animation, IK,
    /// forward kinematics, Quake->Godot conjugation, and skin-bind multiplies for active weighted slots.</summary>
    internal void ComputePoseCpu()
    {
        int n = _boneCount;
        Transform3D[] worldGodot = _worldGodot!;

        // Single O(N) topological forward pass for all bone model-space transforms (avoids O(N*depth)
        // repeated ancestor chain walks inside GetBoneAbs), then direct algebraic Quake->Godot similarity
        // transform M * W * M^-1 where M(x,y,z) = (x,z,-y) with 0 matrix multiplies!
        ReadOnlySpan<BoneMatrix> absBones;
        if (_limp) absBones = _corpse.Bones(_pendingEntity);
        else
        {
            // Kept for the moment the player dies.
            BoneMatrix[] pose = _corpse.Next(n);
            _player.FromAnimation(_pendingLower, _pendingUpper, _pendingAimPitch, _pendingDead, _animation);
            _player.ComputeAllBoneAbs(pose);
            absBones = pose;
        }
        for (int i = 0; i < n; i++)
        {
            ref readonly BoneMatrix abs = ref absBones[i];
            worldGodot[i] = new Transform3D(
                new Basis(
                    new Vector3(abs.Fwd.X, abs.Fwd.Z, -abs.Fwd.Y),
                    new Vector3(abs.Up.X, abs.Up.Z, -abs.Up.Y),
                    new Vector3(-abs.Left.X, -abs.Left.Z, abs.Left.Y)),
                new Vector3(abs.Origin.X, abs.Origin.Z, -abs.Origin.Y));
        }

        if (_directSkinningActive && _bindBones is { } bindBones && _bindPoses is { } bindPoses && _skinPending is { } skinPending)
        {
            if (_activeBindSlots is { } activeSlots)
            {
                for (int idx = 0; idx < activeSlots.Length; idx++)
                {
                    int k = activeSlots[idx];
                    int b = bindBones[k];
                    skinPending[k] = (uint)b < (uint)n ? worldGodot[b] * bindPoses[k] : Transform3D.Identity;
                }
            }
            else
            {
                for (int k = 0; k < bindBones.Length; k++)
                {
                    int b = bindBones[k];
                    skinPending[k] = (uint)b < (uint)n ? worldGodot[b] * bindPoses[k] : Transform3D.Identity;
                }
            }
        }
    }

    /// <summary>Phase 3 (main thread): upload changed weighted bone skin matrices to RenderingServer and update
    /// the weapon-tag marker.</summary>
    internal void FlushBones()
    {
        if (!_limp) _corpse.Keep(_pendingEntity);
        PushBones();
        _wear?.Follow();
        _forcePush = false;
        if (!_limp && _pendingDead && _animation.DeadPoseSettled)
            _deadPoseFrozen = true;
    }

    /// <summary>Release the CPU skeleton handle (QC <c>skel_delete</c>) and any direct RenderingServer
    /// skeleton resources. Idempotent — safe to call on aborted prewarm nodes that never entered the tree
    /// as well as during <see cref="_ExitTree"/>.</summary>
    public void ReleaseSkeleton()
    {
        if (Active) { _player.Free(); Active = false; }
        ReleaseDirectSkinning();
    }

    /// <summary>
    /// [crash fix 2026-07-26] Deterministic MAIN-THREAD release of this model's exclusively-owned
    /// native resources — the IqmBuilder-built body <see cref="ArrayMesh"/> and its <see cref="Skin"/>
    /// (one fresh pair per PlayerModel; the ownership audit verified there is NO pool and NO corpse
    /// handoff). Without this they ride GodotSharp finalizers on the .NET finalizer thread, whose
    /// RenderingServer::free races the render loop (the 0xC0000374 family). Everything SHARED is
    /// excluded: surface materials/textures (AssetSystem caches), the AnimationLibrary
    /// (AssetLoader parse cache), and the static placeholder mesh/material (by-reference check).
    /// </summary>
    public override void _ExitTree()
    {
        if (PreserveOnExitTree)
            return;
        TakeOffWear();     // its meshes belong to WearCache
        ReleaseSkeleton(); // idempotent (guarded by Active) — normal teardown already called it
        ReleaseDirectSkinning();
        DisposeOwnedVisuals(this);
        _alphaMeshes.Clear();
        _alphaMeshesChildGen = -1;
    }

    private static void DisposeOwnedVisuals(Node n)
    {
        if (n is MeshInstance3D mi)
        {
            // (2026-08-02) The skinned ArrayMesh + rest Skin are CACHE-owned and shared by every wearer of a
            // (model, skin) — IqmBuilder.SharedSkinnedGeometry. Disposing them here would free the geometry out
            // from under every other player still rendering it, so shared resources are excluded exactly like
            // the surface materials, the AnimationLibrary and the placeholder always were. Anything still
            // exclusively owned (a non-shared build) is released as before.
            if (mi.Skin is Skin skin && !IqmBuilder.IsShared(skin))
            {
                mi.Skin = null;
                skin.Dispose();
            }
            else if (mi.Skin is not null)
            {
                mi.Skin = null; // drop this instance's reference; the cache keeps the resource alive
            }

            if (mi.Mesh is Mesh m && !ReferenceEquals(m, PlaceholderMesh) && !IqmBuilder.IsShared(m))
            {
                mi.Mesh = null;
                m.Dispose();
            }
            else if (mi.Mesh is not null && !ReferenceEquals(mi.Mesh, PlaceholderMesh))
            {
                mi.Mesh = null;
            }
        }
        foreach (Node c in n.GetChildren())
            DisposeOwnedVisuals(c);
    }

    // --- per-entity alpha render (W1 alpha-net seam) -----------------------------------------------------
    // The networked Entity.Alpha (default 1 = opaque; the Cloaked mutator seeds default_player_alpha 0.25, fades
    // set < 1) is rendered as a per-instance transparency on every mesh under this model. We use
    // GeometryInstance3D.Transparency (a per-INSTANCE float, 0=opaque..1=fully transparent) — NOT a material edit
    // — because the resolved-model surface materials are CACHED + SHARED across entities by AssetSystem, so
    // mutating them would fade every player using that texture (the same RC3/RC4 lesson CsqcModelEffects documents).
    // Per-instance Transparency keeps each player independent and never touches shared materials.
    //
    // The mesh list is flattened once and cached, rebuilt when the model node tree changes (a swap / freed mesh /
    // the placeholder→real handoff) — detected by child count + validity, mirroring CsqcModelEffects.EnsureMeshCache.
    private readonly List<GeometryInstance3D> _alphaMeshes = new();
    private int _alphaMeshesChildGen = -1; // cheap staleness key: combined child-count fingerprint of the tree
    private bool _alphaMeshesDirty = true;
    private float _lastAlphaApplied = float.NaN;

    /// <summary>
    /// Render this entity's networked <see cref="Entity.Alpha"/> as a per-instance transparency on every mesh
    /// under the model (Cloaked / fades / invisibility). <paramref name="alpha"/> is the QC render alpha: 1 = fully
    /// opaque (the default), 0..1 = translucent; ≤0 (gib / hidden) clamps to fully transparent. Idempotent — only
    /// re-walks the tree / re-applies when the value or the mesh set actually changed, so it is cheap per frame.
    /// </summary>
    public void ApplyAlpha(float alpha)
    {
        // Godot Transparency is the inverse of QC alpha: 0 = opaque, 1 = invisible. Clamp QC alpha to [0,1]
        // (a negative gib alpha → fully transparent here; EF_NODRAW hiding is handled separately by the csqc pass).
        float clamped = alpha < 0f ? 0f : (alpha > 1f ? 1f : alpha);
        float transparency = 1f - clamped;

        // Zero-interop steady-state fast path: when neither the model subtree nor the alpha value changed,
        // skip ChildFingerprint() and the per-mesh IsInstanceValid loop completely.
        if (!_alphaMeshesDirty && transparency == _lastAlphaApplied)
            return;

        EnsureAlphaMeshCache();
        if (transparency == _lastAlphaApplied)
            return;
        _lastAlphaApplied = transparency;
        foreach (GeometryInstance3D mi in _alphaMeshes)
            if (GodotObject.IsInstanceValid(mi))
            {
                // Compatibility rendering ignores Transparency. Hide only body geometry.
                mi.Visible = clamped > 0f;
                mi.Transparency = transparency;
            }
    }

    /// <summary>Whether <see cref="ApplyAlpha"/> already sets this mesh's transparency.</summary>
    internal bool OwnsAlphaOf(GeometryInstance3D mesh) => _alphaMeshes.Contains(mesh);

    /// <summary>Rebuild the flattened mesh list when the model tree changed (swap / freed mesh / placeholder→real),
    /// keyed on a cheap child-fingerprint; otherwise reuse it. A rebuild also forces the next alpha re-apply (the
    /// new meshes start opaque and must pick up the current value).</summary>
    private void EnsureAlphaMeshCache()
    {
        int gen = ChildFingerprint();
        bool stale = _alphaMeshesDirty || gen != _alphaMeshesChildGen;
        if (!stale)
            for (int i = 0; i < _alphaMeshes.Count; i++)
                if (!GodotObject.IsInstanceValid(_alphaMeshes[i])) { stale = true; break; }
        if (!stale)
            return;
        _alphaMeshes.Clear();
        if (GodotObject.IsInstanceValid(_bodyRoot))
            CollectGeometry(_bodyRoot!, _alphaMeshes);
        else if (GodotObject.IsInstanceValid(_placeholder))
            _alphaMeshes.Add(_placeholder!);
        _alphaMeshesChildGen = gen;
        _alphaMeshesDirty = false;
        _lastAlphaApplied = float.NaN; // fresh meshes are opaque — force a re-apply of the current alpha
    }

    /// <summary>A cheap fingerprint of the model subtree shape (so a model swap / placeholder drop invalidates the
    /// cache without a full tree walk every frame). Counts immediate children plus the skeleton's mesh children —
    /// enough to notice the placeholder→IQM handoff and any node add/remove.</summary>
    private int ChildFingerprint()
    {
        int n = GetChildCount();
        if (GodotObject.IsInstanceValid(_skeleton))
            n = n * 31 + _skeleton.GetChildCount();
        return n;
    }

    private void CollectGeometry(Node node, List<GeometryInstance3D> into)
    {
        if (node == _tagWeapon)
            return;
        if (node is GeometryInstance3D gi)
            into.Add(gi);
        foreach (Node child in node.GetChildren())
            CollectGeometry(child, into);
    }

    // (perf 2026-12-19) Direct RenderingServer skinning bypass: instead of computing parent-local poses
    // (FastAffineInverse + matrix mul), handing them to Skeleton3D.SetBonePose (C++ matrix->quat/scale
    // decomposition + dirty mark), and letting Godot C++ Skeleton3D::NOTIFICATION_INTERNAL_PROCESS walk all
    // bones again to recompose global poses * bindPose, we push (worldGodot[b] * bindPose[k]) directly to a
    // RenderingServer skeleton RID attached to each skinned MeshInstance3D. Zero FastAffineInverse, zero
    // SetBonePose decomposition, zero Skeleton3D internal-process overhead in proc:other, and O(1) zero-interop
    // bone-global-pose lookup for AttachedDamageEffects.
    private Rid _rsSkelRid;
    private int _rsSkelBindCount;
    private int[]? _bindBones;
    private Transform3D[]? _bindPoses;
    private int[]? _activeBindSlots;
    private Transform3D[]? _skinPending;
    private Transform3D[]? _skinPushed;
    private float[]? _skinBuffer; // SkeletonBones.SetAll's
    private Transform3D[]? _worldGodot;
    private readonly List<MeshInstance3D> _rsSkinnedMeshes = new();
    private readonly List<Skin> _ownedDetachedSkins = new();
    private bool _directSkinningActive;

    // Main-thread pool of pre-allocated RenderingServer skeleton RIDs keyed by bindCount.
    // Creating a new RenderingServer skeleton + allocating its storage buffer mid-match stalls the
    // Vulkan render thread for 10-17 ms on player spawns across every map; pre-allocating at map load
    // and recycling on despawn turns every live spawn into a 0-alloc RID pop.
    private static readonly Dictionary<int, Stack<Rid>> s_rsSkelPool = new();
    private static readonly Dictionary<ulong, Rid> s_meshDirectSkelRid = new();
    private static int s_totalPooledSkels;
    private const int MaxPooledSkelsPerBindCount = 16;
    private const int MaxTotalPooledSkels = 64;

    /// <summary>Free all pooled RenderingServer skeleton RIDs cleanly on shutdown or world reset.</summary>
    public static void DrainSkeletonPool()
    {
        foreach (Stack<Rid> stack in s_rsSkelPool.Values)
        {
            while (stack.Count > 0)
            {
                Rid rid = stack.Pop();
                if (rid.IsValid)
                    RenderingServer.FreeRid(rid);
            }
        }
        s_rsSkelPool.Clear();
        s_meshDirectSkelRid.Clear();
        s_totalPooledSkels = 0;
    }

    /// <summary>Resolve the direct RenderingServer skeleton RID attached to <paramref name="mi"/> so
    /// <see cref="WarpzoneModels"/> can share the live posed skeleton across portal-straddling halves.</summary>
    internal static bool TryGetDirectSkeletonRid(MeshInstance3D mi, out Rid rid)
    {
        if (s_meshDirectSkelRid.TryGetValue(mi.GetInstanceId(), out rid) && rid.IsValid)
            return true;
        rid = default;
        return false;
    }

    /// <summary>A skeleton that only the renderer knows, for a mesh somebody poses by hand (see <see cref="PlayerWear"/>).
    /// Invalid without a renderer.</summary>
    internal static Rid RentSkeleton(int bones) => DisplayServer.GetName() == "headless" ? default : RentSkeletonRid(bones);

    internal static void ReturnSkeleton(int bones, Rid rid) => ReturnSkeletonRid(bones, rid);

    internal static void AttachSkeleton(MeshInstance3D mesh, Rid rid)
    {
        RenderingServer.InstanceAttachSkeleton(mesh.GetInstance(), rid);
        s_meshDirectSkelRid[mesh.GetInstanceId()] = rid;
    }

    internal static void DetachSkeleton(MeshInstance3D mesh)
    {
        s_meshDirectSkelRid.Remove(mesh.GetInstanceId());
        RenderingServer.InstanceAttachSkeleton(mesh.GetInstance(), default);
    }

    private static Rid RentSkeletonRid(int bindCount)
    {
        if (s_rsSkelPool.TryGetValue(bindCount, out Stack<Rid>? stack))
        {
            while (stack.Count > 0)
            {
                Rid pooled = stack.Pop();
                if (s_totalPooledSkels > 0) s_totalPooledSkels--;
                if (pooled.IsValid)
                    return pooled;
            }
        }
        Rid rid = RenderingServer.SkeletonCreate();
        if (rid.IsValid)
        {
            RenderingServer.SkeletonAllocateData(rid, bindCount, false);
            for (int k = 0; k < bindCount; k++)
                RenderingServer.SkeletonBoneSetTransform(rid, k, Transform3D.Identity);
        }
        return rid;
    }

    private static void ReturnSkeletonRid(int bindCount, Rid rid)
    {
        if (!rid.IsValid)
            return;
        if (s_totalPooledSkels >= MaxTotalPooledSkels)
        {
            RenderingServer.FreeRid(rid);
            return;
        }
        if (!s_rsSkelPool.TryGetValue(bindCount, out Stack<Rid>? stack))
        {
            stack = new Stack<Rid>(MaxPooledSkelsPerBindCount);
            s_rsSkelPool[bindCount] = stack;
        }
        if (stack.Count < MaxPooledSkelsPerBindCount)
        {
            stack.Push(rid);
            s_totalPooledSkels++;
        }
        else
        {
            RenderingServer.FreeRid(rid);
        }
    }

    /// <summary>Pre-allocate RenderingServer skeleton RIDs for <paramref name="bindCount"/> during map load
    /// so live player spawns never stall allocating Vulkan skeleton storage buffers.</summary>
    public static void PrewarmSkeletonPool(int bindCount, int targetCount = 12)
    {
        if (s_disableDirectSkinning || bindCount <= 0 || DisplayServer.GetName() == "headless")
            return;
        int want = Math.Min(targetCount, MaxPooledSkelsPerBindCount);
        if (!s_rsSkelPool.TryGetValue(bindCount, out Stack<Rid>? stack))
        {
            stack = new Stack<Rid>(want);
            s_rsSkelPool[bindCount] = stack;
        }
        while (stack.Count < want && s_totalPooledSkels < MaxTotalPooledSkels)
        {
            Rid rid = RenderingServer.SkeletonCreate();
            if (!rid.IsValid)
                break;
            RenderingServer.SkeletonAllocateData(rid, bindCount, false);
            for (int k = 0; k < bindCount; k++)
                RenderingServer.SkeletonBoneSetTransform(rid, k, Transform3D.Identity);
            stack.Push(rid);
            s_totalPooledSkels++;
        }
    }

    /// <summary>Inspect a skeletal IQM root and return its Skin bind count (0 if none), used during load to
    /// prewarm <see cref="PrewarmSkeletonPool"/> for each distinct player rig bone count.</summary>
    public static int InspectSkinBindCount(Node3D iqmRoot)
    {
        var tmp = new List<MeshInstance3D>(4);
        Skin? firstSkin = null;
        CollectSkinnedMeshes(iqmRoot, tmp, ref firstSkin);
        return firstSkin?.GetBindCount() ?? 0;
    }

    private static readonly bool s_disableDirectSkinning =
        System.Environment.GetEnvironmentVariable("VORTEX_NO_DIRECT_SKINNING") == "1";

    /// <summary>Called each time a boot of the procedural legs comes down.</summary>
    internal Action<PlayerModel, Footfall>? SteppedDown { get; set; }

    /// <summary>Whether the legs were placed by the procedural gait on the last pose, not by a clip.</summary>
    internal bool LegsAreProcedural => _animation?.Gait is not null;

    /// <summary>Zero-interop read of the latest posed bone global transform in Skeleton3D space (used by
    /// <see cref="AttachedDamageEffects"/> so it never queries <c>Skeleton3D.GetBoneGlobalPose</c>).</summary>
    public bool TryGetBoneGlobalPose(int boneIndex, out Transform3D pose)
    {
        if (_worldGodot is { } wg && (uint)boneIndex < (uint)wg.Length)
        {
            pose = wg[boneIndex];
            return true;
        }
        pose = Transform3D.Identity;
        return false;
    }

    /// <summary>The pieces this model comes apart into, or null for a model that is not cut up.</summary>
    internal SeveredBody[]? Severed()
    {
        // While a simpler version is shown, the pieces still belong to the full mesh.
        if (_details is { } all)
            return IqmBuilder.Severed(all[0]);
        if (!GodotObject.IsInstanceValid(_skeleton))
            return null;
        foreach (Node child in _skeleton.GetChildren())
            if (child is MeshInstance3D mi && IqmBuilder.Severed(mi.Mesh) is { } pieces)
                return pieces;
        return null;
    }

    /// <summary>Where a bone has carried the skin that hangs on it: from the bind pose to the world (Godot space).</summary>
    internal bool TryGetSkinPose(int bone, out Transform3D pose)
    {
        pose = Transform3D.Identity;
        if (!GodotObject.IsInstanceValid(_skeleton) || !_skeleton.IsInsideTree() || (uint)bone >= (uint)_skeleton.GetBoneCount())
            return false;
        if (!TryGetBoneGlobalPose(bone, out Transform3D posed))
            posed = _skeleton.GetBoneGlobalPose(bone);
        pose = _skeleton.GlobalTransform * posed * _skeleton.GetBoneGlobalRest(bone).AffineInverse();
        return pose.IsFinite() && MathF.Abs(pose.Basis.Determinant()) > 1e-6f;
    }

    /// <summary>When this player last burst, in engine milliseconds. One body bursts once.</summary>
    internal ulong BurstAt { get; set; }

    private void SetupDirectSkinning(Node3D iqmRoot, Skeleton3D skel)
    {
        if (KeepSkeleton || s_disableDirectSkinning || DisplayServer.GetName() == "headless")
            return;

        Skin? firstSkin = null;
        CollectSkinnedMeshes(iqmRoot, _rsSkinnedMeshes, ref firstSkin);
        if (firstSkin is null || _rsSkinnedMeshes.Count == 0)
        {
            _rsSkinnedMeshes.Clear();
            return;
        }

        int bindCount = firstSkin.GetBindCount();
        if (bindCount <= 0)
        {
            _rsSkinnedMeshes.Clear();
            return;
        }

        // Verify all skinned meshes share an identical Skin layout (IqmBuilder builds one Skin per model).
        for (int i = 0; i < _rsSkinnedMeshes.Count; i++)
        {
            Skin? s = _rsSkinnedMeshes[i].Skin;
            if (s is null || (!ReferenceEquals(s, firstSkin) && s.GetBindCount() != bindCount))
            {
                _rsSkinnedMeshes.Clear();
                return;
            }
        }

        int boneCount = skel.GetBoneCount();
        var bindBones = new int[bindCount];
        var bindPoses = new Transform3D[bindCount];
        for (int k = 0; k < bindCount; k++)
        {
            int b = firstSkin.GetBindBone(k);
            if (b < 0)
            {
                string bn = firstSkin.GetBindName(k);
                b = string.IsNullOrEmpty(bn) ? -1 : skel.FindBone(bn);
            }
            bindBones[k] = (uint)b < (uint)boneCount ? b : -1;
            bindPoses[k] = firstSkin.GetBindPose(k);
        }

        Rid rid = RentSkeletonRid(bindCount);
        if (!rid.IsValid)
        {
            _rsSkinnedMeshes.Clear();
            return;
        }

        for (int i = 0; i < _rsSkinnedMeshes.Count; i++)
        {
            MeshInstance3D mi = _rsSkinnedMeshes[i];
            if (mi.Skin is Skin s && !IqmBuilder.IsShared(s) && !_ownedDetachedSkins.Contains(s))
                _ownedDetachedSkins.Add(s);
            mi.Skin = null;
            mi.Skeleton = new NodePath();
            RenderingServer.InstanceAttachSkeleton(mi.GetInstance(), rid);
            s_meshDirectSkelRid[mi.GetInstanceId()] = rid;
        }

        skel.SetProcessInternal(false);
        skel.SetProcess(false);

        _rsSkelRid = rid;
        _rsSkelBindCount = bindCount;
        _bindBones = bindBones;
        _bindPoses = bindPoses;
        _activeBindSlots = BuildActiveBindSlots(_rsSkinnedMeshes, bindCount);
        _skinPending = new Transform3D[bindCount];
        _skinPushed = null;
        _boneCount = boneCount;
        _worldGodot = new Transform3D[boneCount];
        for (int i = 0; i < boneCount; i++)
            _worldGodot[i] = skel.GetBoneGlobalRest(i);
        _directSkinningActive = true;
    }

    /// <summary>Build the compact list of bind slots referenced by at least one non-zero vertex weight across
    /// all skinned meshes of this player model (from <see cref="IqmBuilder.GetUsedBindSlots"/>, zero GPU readback).
    /// Returns null when any skinned mesh has no recorded weight mask so the caller safely uploads all slots.</summary>
    private static int[]? BuildActiveBindSlots(List<MeshInstance3D> meshes, int bindCount)
    {
        bool[]? combined = null;
        var all = new List<Mesh>(3);
        foreach (MeshInstance3D mi in meshes)
        {
            all.Add(mi.Mesh);
            if (IqmBuilder.Coarser(mi.Mesh) is { } coarser)
                all.AddRange(coarser);
        }
        for (int i = 0; i < all.Count; i++)
        {
            bool[]? used = IqmBuilder.GetUsedBindSlots(all[i]);
            if (used is null || used.Length < bindCount)
                return null;
            if (combined is null)
            {
                combined = new bool[bindCount];
                Array.Copy(used, combined, bindCount);
            }
            else
            {
                for (int k = 0; k < bindCount; k++)
                    combined[k] |= used[k];
            }
        }
        if (combined is null)
            return null;
        int count = 0;
        for (int k = 0; k < bindCount; k++)
            if (combined[k]) count++;
        if (count == 0 || count >= bindCount)
            return null;
        var slots = new int[count];
        int dst = 0;
        for (int k = 0; k < bindCount; k++)
            if (combined[k]) slots[dst++] = k;
        return slots;
    }

    private static void CollectSkinnedMeshes(Node node, List<MeshInstance3D> into, ref Skin? firstSkin)
    {
        if (node is MeshInstance3D mi && mi.Skin is { } s && s.GetBindCount() > 0)
        {
            firstSkin ??= s;
            into.Add(mi);
        }
        foreach (Node child in node.GetChildren())
            CollectSkinnedMeshes(child, into, ref firstSkin);
    }

    private void ReleaseDirectSkinning()
    {
        if (_rsSkelRid.IsValid)
        {
            for (int i = 0; i < _rsSkinnedMeshes.Count; i++)
            {
                MeshInstance3D mi = _rsSkinnedMeshes[i];
                if (GodotObject.IsInstanceValid(mi))
                {
                    s_meshDirectSkelRid.Remove(mi.GetInstanceId());
                    RenderingServer.InstanceAttachSkeleton(mi.GetInstance(), default);
                }
            }
            ReturnSkeletonRid(_rsSkelBindCount, _rsSkelRid);
            _rsSkelRid = default;
            _rsSkelBindCount = 0;
        }
        _rsSkinnedMeshes.Clear();
        for (int i = 0; i < _ownedDetachedSkins.Count; i++)
            if (GodotObject.IsInstanceValid(_ownedDetachedSkins[i]))
                _ownedDetachedSkins[i].Dispose();
        _ownedDetachedSkins.Clear();
        _bindBones = null;
        _bindPoses = null;
        _activeBindSlots = null;
        _skinPending = null;
        _skinPushed = null;
        _directSkinningActive = false;
    }

    // (perf 2026-08-03) Fallback path fields (headless / VORTEX_NO_DIRECT_SKINNING=1).
    private int[]? _boneParents;
    private Transform3D[]? _bonePushed;

    /// <summary>Push each posed skin matrix directly to RenderingServer (or fallback Skeleton3D).</summary>
    private void PushBones()
    {
        if (_needsRebindAfterTreeEnter)
            RebindDirectSkinning();

        int n = _boneCount >= 0 ? _boneCount : (_boneCount = _skeleton.GetBoneCount());
        Transform3D[] worldGodot = _worldGodot!;

        bool first;
        if (_directSkinningActive && _rsSkelRid.IsValid && _bindBones is { } bindBones && _skinPending is { } skinPending)
        {
            int bindCount = bindBones.Length;
            first = _skinPushed is null || _skinPushed.Length != bindCount;
            bool bulk = SkeletonBones.Bulk, changed = false;
            if (first)
            {
                _skinPushed = new Transform3D[bindCount];
                // Sent whole, so the slots no mesh uses need a value too: the one they were created with.
                if (bulk) Array.Fill(_skinPushed, Transform3D.Identity);
            }
            Transform3D[] skinPushed = _skinPushed!;
            Rid rid = _rsSkelRid;
            if (_activeBindSlots is { } activeSlots)
            {
                for (int idx = 0; idx < activeSlots.Length; idx++)
                {
                    int k = activeSlots[idx];
                    ref readonly Transform3D skinPose = ref skinPending[k];
                    if (!first && TransformNearEqual(in skinPushed[k], in skinPose))
                        continue;
                    skinPushed[k] = skinPose;
                    changed = true;
                    if (!bulk) RenderingServer.SkeletonBoneSetTransform(rid, k, skinPose);
                }
            }
            else
            {
                for (int k = 0; k < bindCount; k++)
                {
                    ref readonly Transform3D skinPose = ref skinPending[k];
                    if (!first && TransformNearEqual(in skinPushed[k], in skinPose))
                        continue;
                    skinPushed[k] = skinPose;
                    changed = true;
                    if (!bulk) RenderingServer.SkeletonBoneSetTransform(rid, k, skinPose);
                }
            }
            if (bulk && changed) SkeletonBones.SetAll(rid, skinPushed, ref _skinBuffer);
        }
        else
        {
            if (_boneParents is null || _boneParents.Length != n)
            {
                _boneParents = new int[n];
                for (int i = 0; i < n; i++)
                    _boneParents[i] = _skeleton.GetBoneParent(i);
            }
            first = _bonePushed is null || _bonePushed.Length != n;
            if (first)
                _bonePushed = new Transform3D[n];
            // A kept skeleton belongs to an owner that may pose it further, so the last pushed pose proves nothing.
            first |= KeepSkeleton;
            Transform3D[] pushed = _bonePushed!;
            Span<Transform3D> worldInv = n <= 256 ? stackalloc Transform3D[n] : new Transform3D[n];
            Span<bool> hasInv = n <= 256 ? stackalloc bool[n] : new bool[n];
            hasInv.Clear(); // Stack storage can contain stale flags from a previous pose.
            for (int i = 0; i < n; i++)
            {
                Transform3D wg = worldGodot[i];
                int parent = _boneParents[i];
                Transform3D local;
                if (parent >= 0 && parent < i)
                {
                    if (!hasInv[parent])
                    {
                        worldInv[parent] = FastAffineInverse(in worldGodot[parent]);
                        hasInv[parent] = true;
                    }
                    local = worldInv[parent] * wg;
                }
                else
                {
                    local = wg;
                }

                if (!first && pushed[i] == local)
                    continue;
                pushed[i] = local;
                // Blended bone matrices can carry shear. Skeleton3D decomposes a pose
                // into rotation and scale, so give it perpendicular axes while retaining
                // the original axis lengths and handedness.
                Basis basis = local.Basis;
                Basis axes = basis.Orthonormalized();
                local.Basis = new Basis(axes.Column0 * basis.Column0.Length(),
                    axes.Column1 * basis.Column1.Length(), axes.Column2 * basis.Column2.Length());
                _skeleton.SetBonePose(i, local);
            }
        }

        // QW1: drive the weapon-tag marker from the resolved weapon bone.
        if (_tagWeapon is not null && (uint)_boneWeaponIndex < (uint)n)
        {
            Transform3D tag = worldGodot[_boneWeaponIndex];
            if (first || tag != _tagWeaponPushed)
            {
                _tagWeaponPushed = tag;
                _tagWeapon.Transform = tag;
            }
        }
    }

    private int _boneCount = -1;            // the skeleton's bone count: fixed once Setup built it
    private Transform3D _tagWeaponPushed;   // the weapon-tag marker's last local transform, as _bonePushed

    /// <summary>Sub-millimeter / sub-0.01-degree transform equality to skip redundant P/Invoke bone uploads
    /// for stationary or micro-jittering joints (fingers, idle/distant bones) with zero visible change.</summary>
    private static bool TransformNearEqual(in Transform3D a, in Transform3D b)
    {
        const float PosEps = 0.002f;
        const float RotEps = 0.0002f;
        if (MathF.Abs(a.Origin.X - b.Origin.X) > PosEps
            || MathF.Abs(a.Origin.Y - b.Origin.Y) > PosEps
            || MathF.Abs(a.Origin.Z - b.Origin.Z) > PosEps)
            return false;
        Basis ab = a.Basis, bb = b.Basis;
        return MathF.Abs(ab.Column0.X - bb.Column0.X) <= RotEps
            && MathF.Abs(ab.Column0.Y - bb.Column0.Y) <= RotEps
            && MathF.Abs(ab.Column0.Z - bb.Column0.Z) <= RotEps
            && MathF.Abs(ab.Column1.X - bb.Column1.X) <= RotEps
            && MathF.Abs(ab.Column1.Y - bb.Column1.Y) <= RotEps
            && MathF.Abs(ab.Column1.Z - bb.Column1.Z) <= RotEps
            && MathF.Abs(ab.Column2.X - bb.Column2.X) <= RotEps
            && MathF.Abs(ab.Column2.Y - bb.Column2.Y) <= RotEps
            && MathF.Abs(ab.Column2.Z - bb.Column2.Z) <= RotEps;
    }

    /// <summary>Fast affine inverse: rigid/orthonormal bone matrices (the 99% case) invert via transpose without
    /// cofactors or divisions; scaled/sheared bones fall back to exact <see cref="Transform3D.AffineInverse"/>.</summary>
    internal static Transform3D FastAffineInverse(in Transform3D t)
    {
        Basis b = t.Basis;
        Vector3 x = b.Column0, y = b.Column1, z = b.Column2;
        if (System.MathF.Abs(x.LengthSquared() - 1f) < 1e-4f
            && System.MathF.Abs(y.LengthSquared() - 1f) < 1e-4f
            && System.MathF.Abs(z.LengthSquared() - 1f) < 1e-4f
            && System.MathF.Abs(x.Dot(y)) < 1e-4f
            && System.MathF.Abs(x.Dot(z)) < 1e-4f
            && System.MathF.Abs(y.Dot(z)) < 1e-4f)
        {
            Basis bt = b.Transposed();
            return new Transform3D(bt, -(bt * t.Origin));
        }
        return t.AffineInverse();
    }

    // A Quake-space BoneMatrix (Fwd/Left/Up columns + Origin) as a Godot Transform3D, still in Quake coords
    // (the conjugation to Godot space happens afterward). Godot's Basis(x,y,z) takes the COLUMN vectors.
    private static Transform3D ToTransform(in BoneMatrix m)
        => new(new Basis(GV(m.Fwd), GV(m.Left), GV(m.Up)), GV(m.Origin));

    private static Vector3 GV(SN.Vector3 v) => new(v.X, v.Y, v.Z);
}
