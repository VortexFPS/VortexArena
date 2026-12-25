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
    private int _farPhase;           // per-model parity bit for the distance half-rate stagger
    private int _frameTick;          // running Pose-call counter, parity-matched against _farPhase
    private static int _farPhaseSeq; // running counter to spread the phase across models

    // QW1: a child Node3D that tracks the resolved weapon bone ("tag_weapon"), so a remote skeletal player's
    // held weapon attaches to the HAND bone, not the body root. Parented under the Skeleton3D so its transform
    // is in the same space as the posed bones (worldGodot[]); PushBones sets its local transform from the
    // resolved BoneWeapon. Null when the weapon bone is unresolved (the caller falls back to old behavior).
    private Node3D? _tagWeapon;
    private static readonly Aabb StandingBounds = new(new Vector3(-32f, -8f, -32f), new Vector3(64f, 88f, 64f));
    private static readonly Aabb LyingBounds = new(new Vector3(-110f, -90f, -110f), new Vector3(220f, 200f, 220f));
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

    /// <summary>
    /// [freezetag.presentation.frozen_anim] When set, hold the skeleton in the frozen standing/idle pose: the
    /// legs are pinned to the idle locomotion (the morph holds one frame) and the
    /// upper-body action overlay is skipped (a frozen player plays no shoot/pain torso). The body still aims with
    /// view pitch, matching Base, which sets the frozen frame and stops the animation.
    /// </summary>
    public bool FrozenHold { get; set; }

    // --- streaming placeholder (perf §9.4 Wave 1) ---------------------------------------------------------
    // While the skeletal model parses on the thread pool, the player renders as this shared gray box (the
    // same one ClientWorld drops for an unresolvable model). Shared mesh+material: a per-shell
    // StandardMaterial3D would compile a fresh pipeline per player. The box also matters for correctness:
    // CsqcModelEffects caches the node's mesh list and re-collects when a cached mesh is FREED — clearing
    // the placeholder is what invalidates that cache once the real meshes arrive.
    private static readonly BoxMesh PlaceholderMesh = new() { Size = new Vector3(24f, 56f, 24f) };
    private static readonly StandardMaterial3D PlaceholderMaterial = new() { AlbedoColor = new Color(0.6f, 0.6f, 0.65f) };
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
        AddChild(iqmRoot);
        (GetParent() as EntityNode)?.BumpModelGeneration();
        Skeleton3D? skel = IqmBuilder.FindSkeleton(iqmRoot);
        if (skel is null || iqm.Joints.Length == 0)
            return; // not skeletal — render it as the static prop it is

        _skeleton = skel;
        _boneCount = -1;      // a different skeleton: nothing has been sent to it yet (see PushBones)
        _bonePushed = null;
        _boneParents = null;
        ReleaseDirectSkinning();
        SetupDirectSkinning(iqmRoot, skel);
        var model = new IqmSkeletalModel(iqm);
        _mgr = new SkeletonManager();
        _skel = _mgr.Create(model);
        if (_skel == 0)
            return;

        PlayerSkeletonConfig cfg = info is not null
            ? PlayerSkeletonConfig.FromModelInfo(info, _mgr, _skel)
            : new PlayerSkeletonConfig();
        _player = new PlayerSkeleton(_mgr, model, cfg);

        _animation = new PlayerAnimation(iqm, groups, cfg.BoneUpperBody > 0);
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

        // 3.3: attach a visibility notifier so the off-screen pose-cull (cl_pose_cull) can skip the interop
        // push when this model isn't on-screen. Use a FIXED player-hull AABB in Godot space (do NOT use the
        // skinned mesh AABB — it's the rest-pose bind box and can be tiny/empty for a CPU-posed skeleton), sized
        // generously (ducked..standing with margin so a mid-air or limb-extended player isn't culled early).
        // In a headless/smoke context (no viewport) the notifier never fires ScreenExited, so _onScreen stays
        // true and nothing is skipped; combined with cl_pose_cull defaulting OFF this is doubly safe.
        _visNotifier = new VisibleOnScreenNotifier3D { Name = "PoseCull", Aabb = StandingBounds };
        _visNotifier.ScreenEntered += () => { _onScreen = true; _forcePush = true; };
        _visNotifier.ScreenExited += () => { _onScreen = false; };
        _farPhase = (_farPhaseSeq++) & 1;
        AddChild(_visNotifier);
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
        // Render the networked per-entity alpha (Cloaked / fades) when visible, before the skeletal early-out so
        // a non-skeletal static prop / streaming placeholder also fades. Skipped while hidden (PVS-culled or
        // first-person local body) to avoid 4-6 native interop checks per hidden player per frame.
        if (!hidden)
            ApplyAlpha(e.Alpha);

        if (!Active) return;

        bool dead = e.DeadState is DeadFlag.Dying or DeadFlag.Dead || (e.Health <= 0f && e.MaxHealth > 0f);
        bool limp;
        using (FrameProfiler.Scope("cw.player.ragdoll"))
            limp = _corpse.Advance(e, dead, dt, ragdolls);
        if (limp != _limp)
        {
            _limp = limp;
            // A body can slide or roll some way from where the player stood.
            _visNotifier!.Aabb = limp ? LyingBounds : StandingBounds;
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
        else if (!cullEnabled || isLocal) doPush = true;
        else if (_forcePush) doPush = true;
        else if (_visNotifier is not null && !_onScreen) doPush = false;
        else if (cullDistSq > 0f && distSqToView > cullDistSq) doPush = ((_frameTick & 1) == _farPhase);
        else doPush = true;
        _frameTick++;
        if (!doPush && !last)
            return;
        if (limp)
        {
            if (_corpse.Still(e) && !_forcePush) return;
            using (FrameProfiler.Scope("cw.player.ragdoll"))
                PushBones(_corpse.Bones(e));
            _forcePush = false;
            return;
        }

        // Aim-bone pitch for the torso/arms. Remote players come through ClientEntityView, which renders the BODY
        // yaw-only (#50, e.Angles.X forced to 0) and parks the view pitch on the render-only ViewPitch field (#7)
        // — read that. The local player's own body (third-person crosshair-chase) is bound to a direct entity that
        // never passed through that choke point, so its pitch still rides Angles.X and ViewPitch is 0; fall back to
        // Angles.X there. The two are never both non-zero, so this can't double-count.
        float aimPitch = e.ViewPitch != 0f ? e.ViewPitch : e.Angles.X;
        // One O(N) pass for the model-space transforms of all bones, kept for the moment the player dies.
        BoneMatrix[] pose = _corpse.Next(_boneCount >= 0 ? _boneCount : _boneCount = _skeleton.GetBoneCount());
        using (FrameProfiler.Scope("cw.player.pose"))
        {
            _player.FromAnimation(lower, upper, aimPitch, dead && !last, _animation);
            _player.ComputeAllBoneAbs(pose);
        }
        _corpse.Keep(e);

        // Clear _forcePush only after a successful push, so a regain that lands on an off-screen-again frame
        // still pushes once it's actually drawn.
        PushBones(pose);
        _forcePush = false;
    }

    /// <summary>Release the CPU skeleton handle (QC <c>skel_delete</c>). Call before freeing the node.</summary>
    public void ReleaseSkeleton()
    {
        if (Active) { _player.Free(); Active = false; }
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
    private int[]? _bindBones;
    private Transform3D[]? _bindPoses;
    private Transform3D[]? _skinPushed;
    private Transform3D[]? _worldGodot;
    private readonly List<MeshInstance3D> _rsSkinnedMeshes = new();
    private readonly List<Skin> _ownedDetachedSkins = new();
    private bool _directSkinningActive;

    private static readonly bool s_disableDirectSkinning =
        System.Environment.GetEnvironmentVariable("VORTEX_NO_DIRECT_SKINNING") == "1";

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

    private void SetupDirectSkinning(Node3D iqmRoot, Skeleton3D skel)
    {
        if (s_disableDirectSkinning || DisplayServer.GetName() == "headless")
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

        Rid rid = RenderingServer.SkeletonCreate();
        if (!rid.IsValid)
        {
            _rsSkinnedMeshes.Clear();
            return;
        }
        RenderingServer.SkeletonAllocateData(rid, bindCount, false);
        for (int k = 0; k < bindCount; k++)
            RenderingServer.SkeletonBoneSetTransform(rid, k, Transform3D.Identity);

        for (int i = 0; i < _rsSkinnedMeshes.Count; i++)
        {
            MeshInstance3D mi = _rsSkinnedMeshes[i];
            if (mi.Skin is Skin s && !IqmBuilder.IsShared(s) && !_ownedDetachedSkins.Contains(s))
                _ownedDetachedSkins.Add(s);
            mi.Skin = null;
            mi.Skeleton = new NodePath();
            RenderingServer.InstanceAttachSkeleton(mi.GetInstance(), rid);
        }

        skel.SetProcessInternal(false);
        skel.SetProcess(false);

        _rsSkelRid = rid;
        _bindBones = bindBones;
        _bindPoses = bindPoses;
        _skinPushed = null;
        _boneCount = boneCount;
        _worldGodot = new Transform3D[boneCount];
        for (int i = 0; i < boneCount; i++)
            _worldGodot[i] = skel.GetBoneGlobalRest(i);
        _directSkinningActive = true;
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
                    RenderingServer.InstanceAttachSkeleton(mi.GetInstance(), default);
            }
            RenderingServer.FreeRid(_rsSkelRid);
            _rsSkelRid = default;
        }
        _rsSkinnedMeshes.Clear();
        for (int i = 0; i < _ownedDetachedSkins.Count; i++)
            if (GodotObject.IsInstanceValid(_ownedDetachedSkins[i]))
                _ownedDetachedSkins[i].Dispose();
        _ownedDetachedSkins.Clear();
        _bindBones = null;
        _bindPoses = null;
        _skinPushed = null;
        _directSkinningActive = false;
    }

    // (perf 2026-08-03) Fallback path fields (headless / VORTEX_NO_DIRECT_SKINNING=1).
    private int[]? _boneParents;
    private Transform3D[]? _bonePushed;

    /// <summary>Push each CPU bone's posed model-space transform directly to RenderingServer (or fallback Skeleton3D).</summary>
    private void PushBones(ReadOnlySpan<BoneMatrix> absBones)
    {
        int n = _boneCount >= 0 ? _boneCount : (_boneCount = _skeleton.GetBoneCount());
        if (_worldGodot is null || _worldGodot.Length != n)
            _worldGodot = new Transform3D[n];
        Transform3D[] worldGodot = _worldGodot;

        // Direct algebraic Quake->Godot similarity transform M * W * M^-1 where M(x,y,z) = (x,z,-y), with no
        // matrix multiplies.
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

        bool first;
        if (_directSkinningActive && _rsSkelRid.IsValid && _bindBones is { } bindBones && _bindPoses is { } bindPoses)
        {
            int bindCount = bindBones.Length;
            first = _skinPushed is null || _skinPushed.Length != bindCount;
            if (first)
                _skinPushed = new Transform3D[bindCount];
            Transform3D[] skinPushed = _skinPushed!;
            Rid rid = _rsSkelRid;
            for (int k = 0; k < bindCount; k++)
            {
                int b = bindBones[k];
                Transform3D skinPose = (uint)b < (uint)n ? worldGodot[b] * bindPoses[k] : Transform3D.Identity;
                if (!first && skinPushed[k] == skinPose)
                    continue;
                skinPushed[k] = skinPose;
                RenderingServer.SkeletonBoneSetTransform(rid, k, skinPose);
            }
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
