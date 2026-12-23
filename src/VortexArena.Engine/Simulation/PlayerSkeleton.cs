using System.Numerics;
using VortexArena.Common.Math;

namespace VortexArena.Engine.Simulation;

/// <summary>
/// The per-model skeletal split/aim parameters (Xonotic <c>get_model_parameters</c> / the model's
/// <c>.modelinfo</c>): which bone divides the upper and lower body, whether the upper body needs re-anchoring
/// (<see cref="FixBone"/>), and the spine/head aim bones bent by the view pitch with their per-bone weights.
/// Bone numbers are 1-based (0 = unused), as returned by <see cref="SkeletonManager.FindBone"/>.
/// </summary>
public sealed class PlayerSkeletonConfig
{
    public int BoneUpperBody;                 // the split bone (gettagindex), 0 = no split
    public int BoneWeapon;                    // the weapon attachment bone, 0 = none
    public bool FixBone;                      // re-anchor the upper body after the split
    public List<(int bone, float weight)> AimBones { get; } = new(); // spine/head bones bent by v_angle.x

    /// <summary>
    /// Resolve a parsed <see cref="VortexArena.Formats.Sidecars.ModelInfo"/> to a config for skeleton
    /// <paramref name="skel"/>, mapping bone NAMES → 1-based bone numbers via
    /// <see cref="SkeletonManager.FindBone"/> (against the model's raw joint names). Unresolvable bones drop
    /// out (0/skipped), matching the QC's <c>gettagindex</c>-returns-0 behaviour. The weapon bone falls back
    /// to the engine defaults <c>weapon</c>/<c>tag_weapon</c>/<c>bip01 r hand</c> like <c>skeleton_loadinfo</c>.
    /// </summary>
    public static PlayerSkeletonConfig FromModelInfo(VortexArena.Formats.Sidecars.ModelInfo info, SkeletonManager mgr, int skel)
    {
        var cfg = new PlayerSkeletonConfig
        {
            BoneUpperBody = mgr.FindBone(skel, info.BoneUpperBody),
            FixBone = info.FixBone,
        };
        // QC: fixbone only matters when the split bone exists.
        if (cfg.BoneUpperBody == 0) cfg.FixBone = false;

        cfg.BoneWeapon = mgr.FindBone(skel, info.BoneWeapon);
        if (cfg.BoneWeapon == 0) cfg.BoneWeapon = mgr.FindBone(skel, "weapon");
        if (cfg.BoneWeapon == 0) cfg.BoneWeapon = mgr.FindBone(skel, "tag_weapon");
        if (cfg.BoneWeapon == 0) cfg.BoneWeapon = mgr.FindBone(skel, "bip01 r hand");

        foreach ((float weight, string bone) in info.AimBones)
        {
            int b = mgr.FindBone(skel, bone);
            if (b != 0) cfg.AimBones.Add((b, weight));
        }
        return cfg;
    }
}

/// <summary>
/// The player-model skeletal animation port (<c>qcsrc/client/player_skeleton.qc</c>): the CPU upper/lower-body
/// split (the torso plays the aiming animation while the legs play the run/strafe cycle) plus the view-pitch
/// AIM bones (the spine/head bend so the avatar looks where the player looks). Built on the <c>skel_*</c>
/// primitives in <see cref="SkeletonManager"/>; Godot-free, so the renderer just reads the posed bone matrices
/// (<see cref="GetBoneAbs"/>) and pushes them onto its Skeleton3D.
///
/// Each layer can blend the two adjacent poses of both its current and outgoing clip.
/// </summary>
public sealed class PlayerSkeleton
{
    private const int BoneTypeLower = 0;
    private const int BoneTypeUpper = 1;

    private readonly SkeletonManager _mgr;
    private readonly ISkeletalModel _model;
    private readonly PlayerSkeletonConfig _cfg;

    private int _skel;
    private int _numBones;
    private int _pelvis;
    private PlayerLegIk _left, _right;
    private int[] _boneType = System.Array.Empty<int>();   // per bone (0-based)
    private int[] _fixBoneChain = System.Array.Empty<int>(); // root->BoneUpperBody 0-based ancestor chain

    public PlayerSkeleton(SkeletonManager mgr, ISkeletalModel model, PlayerSkeletonConfig cfg)
    {
        _mgr = mgr; _model = model; _cfg = cfg;
    }

    public int Handle => _skel;

    /// <summary>The resolved weapon attachment bone (1-based bonenum; 0 = unresolved). The renderer hangs a
    /// remote player's held weapon off this bone (QC <c>tag_weapon</c>).</summary>
    public int BoneWeapon => _cfg.BoneWeapon;

    /// <summary>QC <c>skeleton_from_frames</c> skeleton creation + <c>skeleton_markbones</c>.</summary>
    private void EnsureCreated()
    {
        if (_skel != 0) return;
        _skel = _mgr.Create(_model);
        MarkBones();
        _pelvis = _mgr.FindBone(_skel, "spine1");
        if (_pelvis != 0)
        {
            _left = PlayerLegIk.Resolve(_mgr, _skel, _model, _pelvis, "_L");
            _right = PlayerLegIk.Resolve(_mgr, _skel, _model, _pelvis, "_R");
        }
    }

    /// <summary>QC <c>skeleton_markbones</c>: a bone is UPPER iff it is (a descendant of) the split bone.</summary>
    private void MarkBones()
    {
        _numBones = _mgr.GetNumBones(_skel);
        _boneType = new int[_numBones];
        for (int i = 1; i <= _numBones; i++) // 1-based bonenum
        {
            int t = BoneTypeLower;
            int p = _mgr.GetBoneParent(_skel, i); // 1-based parent, 0 if root
            if (p > 0) t = _boneType[p - 1];
            if (i == _cfg.BoneUpperBody) t = BoneTypeUpper;
            _boneType[i - 1] = t;
        }
        if (_cfg.FixBone && _cfg.BoneUpperBody > 0 && _cfg.BoneUpperBody <= _numBones)
        {
            var chain = new List<int>(8);
            int cur = _cfg.BoneUpperBody - 1;
            while (cur >= 0)
            {
                chain.Add(cur);
                cur = _model.BoneParent(cur);
            }
            chain.Reverse();
            _fixBoneChain = chain.ToArray();
        }
        else
        {
            _fixBoneChain = System.Array.Empty<int>();
        }
    }

    /// <summary>Free the skeleton (QC <c>free_skeleton_from_frames</c> / <c>skel_delete</c>).</summary>
    public void Free()
    {
        if (_skel != 0) { _mgr.Delete(_skel); _skel = 0; }
    }

    /// <summary>Decode the compact legs (1+2) and torso (3+4) blend used by LocomotionBlend.Split.</summary>
    public void FromFrames(SkeletonAnim anim, float viewPitch, bool isDead)
    {
        SkeletonAnim lower = anim, upper = anim;
        lower.Lerp *= 2f;
        lower.Lerp3 = lower.Lerp4 = 0f;
        upper.Lerp = 0f;
        upper.Lerp3 *= 2f;
        upper.Lerp4 *= 2f;
        FromLayers(lower, upper, viewPitch, isDead);
    }

    /// <summary>Build independently interpolated layers, then apply the live player's aim.</summary>
    public void FromLayers(SkeletonAnim lower, SkeletonAnim upper, float viewPitch, bool isDead,
        Vector3 lean = default, float compression = 0f)
    {
        EnsureCreated();
        if (_skel == 0) return;
        int n = _numBones;

        // Whole-body clips (especially deaths) need no split or spine re-anchoring.
        // Reconstructing a relative transform from interpolated axes can distort the original pose.
        if (lower.Frame == upper.Frame && lower.Frame2 == upper.Frame2 && lower.Frame3 == upper.Frame3
            && lower.Frame4 == upper.Frame4 && lower.Lerp == upper.Lerp && lower.Lerp3 == upper.Lerp3
            && lower.Lerp4 == upper.Lerp4)
            _mgr.Build(_skel, lower, _model, 0f, 1, n);
        else
            BuildSplit(lower, upper);

        if (!isDead)
        {
            if (_left.Thigh != 0 && _right.Thigh != 0)
            {
                if (compression > 0)
                {
                    // The root also owns the foot controls. Lower just the pelvis in
                    // model space so the targets stay on their original trajectories.
                    var root = GetBoneAbs(_mgr.GetBoneParent(_skel, _pelvis));
                    var pelvis = GetBoneRel(_pelvis);
                    float scale = root.Up.Length();
                    Vector3 down = scale > 1e-5f
                        ? root.ToRigid().InverseOrthonormal().Rotate(-Vector3.UnitZ * (compression / scale))
                        : Vector3.Zero;
                    _mgr.SetBone(_skel, _pelvis, new(pelvis.Fwd, pelvis.Left, pelvis.Up, pelvis.Origin + down));
                }
                SolveLeg(_left);
                SolveLeg(_right);
            }

            // Lean about the waist in model space. Tilting the entity root would swing the
            // feet through the floor and apply the alias model's reversed pitch convention.
            if (_cfg.BoneUpperBody > 0 && lean != Vector3.Zero)
                RotateAboutJoint(_cfg.BoneUpperBody, lean);

            float pitch = QMath.Bound(-90f, viewPitch, 90f);
            if (pitch == 0) return;
            foreach ((int aimBone, float weight) in _cfg.AimBones)
            {
                if (aimBone <= 0) continue;
                RotateAboutJoint(aimBone, new Vector3(pitch * weight, 0f, 0f));
            }
        }
    }

    private void SolveLeg(in PlayerLegIk leg)
    {
        var thigh = GetBoneAbs(leg.Thigh);
        var shin = GetBoneAbs(leg.Shin);
        if (!leg.Solve(ref thigh, ref shin, GetBoneAbs(leg.Foot).Origin)) return;
        SetJointOrientation(leg.Thigh, thigh);
        SetJointOrientation(leg.Shin, shin);
    }

    private void RotateAboutJoint(int bone, Vector3 angles)
    {
        BoneMatrix current = _mgr.GetBoneAbs(_skel, bone);
        QMath.AngleVectors(angles, out Vector3 f, out Vector3 r, out Vector3 u);
        BoneMatrix rotation = new(f, -r, u, Vector3.Zero);
        SetJointOrientation(bone, new BoneMatrix(rotation.Rotate(current.Fwd), rotation.Rotate(current.Left),
            rotation.Rotate(current.Up), current.Origin));
    }

    private void BuildSplit(SkeletonAnim lower, SkeletonAnim upper)
    {
        bool fix = _fixBoneChain.Length > 0;
        BoneMatrix orientation = default;
        if (fix)
        {
            // Only the ancestor chain is needed for the upper clip's split-bone orientation.
            orientation = _mgr.BlendSingleBone(upper, _model, _fixBoneChain[0]);
            for (int i = 1; i < _fixBoneChain.Length; i++)
                orientation = BoneMatrix.Concat(orientation, _mgr.BlendSingleBone(upper, _model, _fixBoneChain[i]));
        }

        int bone = 0;
        while (bone < _numBones)
        {
            int firstBone = bone;
            int type = _boneType[bone];
            for (bone++; bone < _numBones && _boneType[bone] == type; bone++) { }
            _mgr.Build(_skel, type == BoneTypeUpper ? upper : lower, _model, 0f, firstBone + 1, bone);
        }

        if (fix)
        {
            SetJointOrientation(_cfg.BoneUpperBody, orientation);
        }
    }

    /// <summary>The bone's model-space transform after posing (the renderer reads this). 1-based bonenum.</summary>
    public BoneMatrix GetBoneAbs(int bonenum) => _mgr.GetBoneAbs(_skel, bonenum);

    /// <summary>Compute every bone's model-space transform in one O(N) forward pass (6x fewer matrix concats).</summary>
    public void ComputeAllBoneAbs(System.Span<BoneMatrix> dst) => _mgr.ComputeAllBoneAbs(_skel, dst);

    /// <summary>The bone's local (relative-to-parent) transform after posing. 1-based bonenum.</summary>
    public BoneMatrix GetBoneRel(int bonenum) => _mgr.GetBoneRel(_skel, bonenum);

    // Aim, lean and the split adjust orientation only. Preserve the authored local
    // offset and scale, even under a scaled root (e.g. Gak). Inverting a normalised
    // parent to recover the offset would compound the scale down the arm chain.
    private void SetJointOrientation(int bonenum, in BoneMatrix abs)
    {
        int parent = _mgr.GetBoneParent(_skel, bonenum);
        BoneMatrix local = _mgr.GetBoneRel(_skel, bonenum);
        BoneMatrix rotation = abs.ToRigid();
        if (parent > 0)
            rotation = BoneMatrix.Concat(_mgr.GetBoneAbs(_skel, parent).ToRigid().InverseOrthonormal(), rotation);
        _mgr.SetBone(_skel, bonenum, new BoneMatrix(rotation.Fwd * local.Fwd.Length(),
            rotation.Left * local.Left.Length(), rotation.Up * local.Up.Length(), local.Origin));
    }
}
