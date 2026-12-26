using System.Numerics;
using VortexArena.Common.Math;
using VortexArena.Formats.Iqm;
using A = VortexArena.Common.Gameplay.AnimDecide.AnimUpperAction;
using L = VortexArena.Engine.Simulation.LocomotionBlend.DirLocomotion;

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
    private Skeleton? _skelObj;
    private int _numBones;
    private int _pelvis;
    private int _chest, _neck, _head;
    private PlayerLegIk _left, _right;
    private PlayerArmIk _arms;
    private PlayerFingers? _fingers;
    private Spring[] _history = Array.Empty<Spring>();
    private Part[] _part = Array.Empty<Part>();
    private readonly float[] _halfMs = new float[(int)Part.Count];
    private double _lastPose = double.NegativeInfinity;
    private int[] _boneType = System.Array.Empty<int>();   // per bone (0-based)
    private int[] _fixBoneChain = System.Array.Empty<int>(); // root->BoneUpperBody 0-based ancestor chain

    public PlayerSkeleton(SkeletonManager mgr, ISkeletalModel model, PlayerSkeletonConfig cfg)
    {
        _mgr = mgr; _model = model; _cfg = cfg;
    }

    public bool DrivesWeaponSwitch { get; private set; }
    public int Handle => _skel;

    /// <summary>The resolved weapon attachment bone (1-based bonenum; 0 = unresolved). The renderer hangs a
    /// remote player's held weapon off this bone (QC <c>tag_weapon</c>).</summary>
    public int BoneWeapon => _cfg.BoneWeapon;

    /// <summary>QC <c>skeleton_from_frames</c> skeleton creation + <c>skeleton_markbones</c>.</summary>
    private void EnsureCreated()
    {
        if (_skel != 0) return;
        _skel = _mgr.Create(_model);
        _skelObj = _mgr.GetDirect(_skel);
        MarkBones();
        _pelvis = _mgr.FindBone(_skel, "spine1");
        if (_pelvis != 0)
        {
            _left = PlayerLegIk.Resolve(_mgr, _skel, _model, _pelvis, "_L");
            _right = PlayerLegIk.Resolve(_mgr, _skel, _model, _pelvis, "_R");
        }
        FindMounts();
    }

    private PlayerMounts _mounts = PlayerMounts.None;

    private void FindMounts()
    {
        _mounts = PlayerMounts.Of(_model);
        if (_mounts == PlayerMounts.None) return;
        var wrists = new List<Wrist>();
        foreach (string side in new[] { "_L", "_R" })
        {
            int fore = _mgr.FindBone(_skel, "forearm" + side), hand = _mgr.FindBone(_skel, "hand" + side);
            if (fore == 0 || hand == 0 || _model.BoneParent(hand - 1) != fore - 1) continue;
            var others = new List<int>();
            for (int i = 0; i < _numBones; i++)
                if (_model.BoneParent(i) == fore - 1 && i != hand - 1)
                    others.Add(i + 1);
            wrists.Add(new(fore, hand, Rotation(_model.BindRelative(hand - 1)), side == "_L" ? -1 : 1, others.ToArray()));
        }
        _wrists = wrists.ToArray();
    }

    // The clips turn the hands about the forearm by up to 155 degrees and leave the forearm where it was, which
    // wrings the cuff like a cloth. A real forearm takes part in that turn.
    private readonly record struct Wrist(int Forearm, int Hand, Quaternion Straight, float Side, int[] Others);
    private Wrist[] _wrists = Array.Empty<Wrist>();
    private const float ForearmShare = 0.3f;

    private void TurnForearms()
    {
        foreach (var wrist in _wrists)
        {
            var hand = GetBoneRel(wrist.Hand);
            var axis = Vector3.Normalize(hand.Origin);
            var turn = Rotation(hand) * Quaternion.Inverse(wrist.Straight);
            float twist = 2f * MathF.Atan2(turn.X * axis.X + turn.Y * axis.Y + turn.Z * axis.Z, turn.W);
            // Inward the hands reach 155 degrees and outward hardly any, so a full turn is cut at 100 outward.
            float inward = wrist.Side * 80f * MathF.PI / 180f;
            twist = inward + MathF.IEEERemainder(twist - inward, MathF.Tau);
            var roll = Quaternion.CreateFromAxisAngle(axis, twist * ForearmShare);
            var back = BoneMatrix.FromTRS(Vector3.Zero, Quaternion.Inverse(roll), Vector3.One);
            _mgr.SetBone(_skel, wrist.Forearm, BoneMatrix.Concat(GetBoneRel(wrist.Forearm),
                BoneMatrix.FromTRS(Vector3.Zero, roll, Vector3.One)));
            _mgr.SetBone(_skel, wrist.Hand, BoneMatrix.Concat(back, hand));
            foreach (int bone in wrist.Others)
                _mgr.SetBone(_skel, bone, BoneMatrix.Concat(back, GetBoneRel(bone)));
        }
    }

    private void FollowMounts()
    {
        foreach (var mount in _mounts.Hinges)
        {
            var local = GetBoneRel(mount.After + 1);
            for (int b = _model.BoneParent(mount.After); b != mount.Before; b = _model.BoneParent(b))
                local = BoneMatrix.Concat(GetBoneRel(b + 1), local);
            _mgr.SetBone(_skel, mount.Bone + 1,
                BoneMatrix.FromTRS(local.Origin, mount.Turn(Rotation(local)), Vector3.One));
        }
        foreach (var strut in _mounts.Struts)
        {
            var up = GetBoneAbs(_model.BoneParent(strut.Bone) + 1).ToRigid();
            var at = strut.Between(GetBoneAbs(strut.Low + 1), GetBoneAbs(strut.High + 1));
            _mgr.SetBone(_skel, strut.Bone + 1, BoneMatrix.Concat(up.InverseOrthonormal(), at));
        }
        TurnForearms();
    }

    private static Quaternion Rotation(BoneMatrix m) => PlayerMounts.Rotation(m);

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
        if (_skel != 0) { _mgr.Delete(_skel); _skel = 0; _skelObj = null; }
        _lastPose = double.NegativeInfinity;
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

    /// <summary>Build a live pose with the same track history, lean and landing as the clip samples.</summary>
    public void FromAnimation(SkeletonAnim lower, SkeletonAnim upper, float viewPitch, bool isDead, PlayerAnimation motion)
        => BuildPose(lower, upper, viewPitch, isDead, motion.Lean, motion.Compression, motion);

    /// <summary>Pose a single sample without a playback clock or motion history.</summary>
    public void FromLayers(SkeletonAnim lower, SkeletonAnim upper, float viewPitch, bool isDead,
        Vector3 lean = default, float compression = 0f)
        => BuildPose(lower, upper, viewPitch, isDead, lean, compression, null);

    private void BuildPose(SkeletonAnim lower, SkeletonAnim upper, float viewPitch, bool isDead,
        Vector3 lean, float compression, PlayerAnimation? motion)
    {
        EnsureCreated();
        if (_skel == 0) return;
        int n = _numBones;

        // Keep deaths and single sample queries independent of any previous live motion.
        if (!isDead && motion != null && _model is IqmSkeletalModel iqm)
            BuildSmoothed(iqm, lower, upper, motion);
        else if (lower.Frame == upper.Frame && lower.Frame2 == upper.Frame2 && lower.Frame3 == upper.Frame3
            && lower.Frame4 == upper.Frame4 && lower.Lerp == upper.Lerp && lower.Lerp3 == upper.Lerp3
            && lower.Lerp4 == upper.Lerp4 && lower.Outgoing == upper.Outgoing && lower.Stance == upper.Stance)
            _mgr.Build(_skel, lower, _model, 0f, 1, n);
        else
            BuildSplit(lower, upper);
        DrivesWeaponSwitch = !isDead && motion != null && motion.Grip != default && _fingers != null;
        _lastPose = !isDead && motion != null ? motion.Clock : double.NegativeInfinity;

        if (!isDead)
        {
            if (motion?.Gait is { } gait)
                PlaceLegs(gait);
            else if (_left.Thigh != 0 && _right.Thigh != 0)
            {
                // The root also owns the ankle controls. Lower only the pelvis on impact.
                if (compression > 0)
                    LowerJoint(_pelvis, compression);
                SolveLeg(_left, motion?.GroundStride ?? 0f);
                SolveLeg(_right, motion?.GroundStride ?? 0f);
            }

            // Lean about the waist in model space. Tilting the entity root would swing the
            // feet through the floor and apply the alias model's reversed pitch convention.
            // The procedural trunk leans by itself.
            if (_cfg.BoneUpperBody > 0 && lean != Vector3.Zero && motion?.Gait == null)
            {
                RotateAboutJoint(_cfg.BoneUpperBody, lean);
                // Keep the lean at the waist. A smaller opposing turn at the
                // rib cage lets the gaze and weapon stay closer to the target.
                if (motion != null && _chest != 0)
                    RotateAboutJoint(_chest, -0.5f * lean);
            }

            float pitch = QMath.Bound(-90f, viewPitch, 90f);
            bool carryWeapon = motion != null && _arms.Upper != 0;
            if (pitch != 0)
            {
                foreach ((int aimBone, float weight) in _cfg.AimBones)
                {
                    if (aimBone <= 0 || (carryWeapon && aimBone == _arms.Upper)) continue;
                    var angle = new Vector3(pitch * weight, 0f, 0f);
                    if (carryWeapon && aimBone == BoneWeapon)
                    {
                        // The last pitch contribution used to rotate the gun
                        // inside the fist. Carry both arms with it instead.
                        RotateAboutJoint(_arms.RightShoulder, angle);
                        RotateAboutJoint(_arms.LeftShoulder, angle);
                    }
                    else
                        RotateAboutJoint(aimBone, angle);
                }
            }
            if (motion?.Gait is { } legs && _chest != 0)
                Carry(legs.Rig, motion, pitch * (MathF.PI / 180f));
            if (motion != null && _arms.Upper != 0)
            {
                PlayerFingers? grip = motion.Grip != default ? _fingers : null;
                if (grip != null)
                {
                    if (motion.LowerWeapon > 0 && motion.Gait == null)
                    {
                        float t = motion.LowerWeapon;
                        var dip = new Vector3(28f * t * t * (3f - 2f * t), 0, 0);
                        RotateAboutJoint(_arms.RightShoulder, dip);
                        RotateAboutJoint(_arms.LeftShoulder, dip);
                    }
                    SeatWeapon(grip);
                }
                if (motion.Support > 0.001f)
                    _arms.Apply(this, motion.Support, grip);
                if (motion.Gait != null)
                    Swivel(_arms.Upper, _arms.Wrist, motion.Carriage.SupportElbow);
            }
        }
        FollowMounts();
    }

    private void SeatWeapon(PlayerFingers grip)
    {
        // Clips animate the socket independently of the hand (particularly
        // during recoil). Preserve its aim but rotate the wrist with it.
        var tag = GetBoneAbs(BoneWeapon);
        var palm = BoneMatrix.Concat(tag.ToRigid(), grip.TriggerPalm);
        SetJointOrientation(_arms.GunHand, palm);
        SetJointOrientation(BoneWeapon, tag);
        var socket = GetBoneRel(BoneWeapon);
        var origin = socket.Rotate(grip.Socket - grip.TriggerPalm.Origin);
        _mgr.SetBone(_skel, BoneWeapon, new BoneMatrix(socket.Fwd, socket.Left, socket.Up, origin));
    }

    private enum Part { Hips, Leg, Foot, Chest, Head, Shoulder, Arm, Hand, Count }

    private void ClassifyBones()
    {
        _part = new Part[_numBones];
        for (int i = 0; i < _numBones; i++)
        {
            // Descendants inherit the timing of their chain, including fingers,
            // weapon markers and the independently animated ankle controls.
            int parent = _model.BoneParent(i);
            _part[i] = _model.BoneName(i) switch
            {
                "hip_L" or "hip_R" or "upperleg_L" or "upperleg_R" => Part.Leg,
                "leg_L" or "leg_R" or "foot_L" or "foot_R" => Part.Foot,
                "neck" or "head" => Part.Head,
                "shoulder_L" or "shoulder_R" => Part.Shoulder,
                "upperarm_L" or "upperarm_R" => Part.Arm,
                "forearm_L" or "forearm_R" or "hand_L" or "hand_R" => Part.Hand,
                _ when i + 1 == _cfg.BoneUpperBody => Part.Chest,
                _ when parent >= 0 => _part[parent],
                _ => Part.Hips,
            };
        }
    }

    private void PrepareResponses(PlayerAnimation motion, Span<Response> responses, float dt, bool reset)
    {
        // Milliseconds to cover half a step. The hips settle into a turn while
        // the feet finish their step. On a jump the feet can tuck more quickly.
        var (hips, legs, feet) = motion.Locomotion switch
        {
            L.Jump or L.DuckJump => (53f, 49f, 47f),
            >= L.DuckIdle => (53f, 46f, 40f),
            L.Idle => (50f, 46f, 43f),
            _ when motion.Compression > 0.1f => (39f, 34f, 30f),
            _ when motion.ChangingStride => (60f, 55f, 52f),
            _ => (39f, 36f, 34f)
        };
        // The hands lead a shot. The collarbones and chest follow without
        // speeding up the whole body whenever the fire button is pressed.
        var (chest, head, shoulders, arms, hands) = motion.Action switch
        {
            A.Shoot or A.Melee => (38f, 42f, 33f, 27f, 22f),
            A.Draw => (46f, 43f, 38f, 32f, 28f),
            A.Pain1 or A.Pain2 => (32f, 37f, 36f, 42f, 45f),
            _ when motion.ChangingStride => (60f, 44f, 56f, 49f, 43f),
            _ => (49f, 40f, 46f, 41f, 37f)
        };
        ReadOnlySpan<float> target = stackalloc float[] { hips, legs, feet, chest, head, shoulders, arms, hands };
        float change = reset ? 1f : 1f - MathF.Exp(-32f * dt);
        float recover = reset ? 1f : 1f - MathF.Exp(-14f * dt);
        for (int i = 0; i < target.Length; i++)
        {
            // Ease back to the full stride rate after a cut. A sudden speed-up
            // would kick the knee forward on the first frame past the blend.
            bool speedingUp = i <= (int)Part.Foot && target[i] < _halfMs[i];
            _halfMs[i] = float.Lerp(_halfMs[i], target[i], speedingUp ? recover : change);
            // (1+x) exp(-x) reaches 0.5 at x ≈ 1.67835.
            responses[i] = Response.For(reset ? 0 : 1678.35f * dt / _halfMs[i]);
        }
    }

    // Analytic step of two cascaded exponential filters (critical damping).
    // Interpolate rotations on the short arc, never average matrix columns.
    private readonly record struct Response(float Lag, float Follow, float Drive)
    {
        public static Response For(float x)
        {
            float decay = MathF.Exp(-x);
            return new(x / (1 + x), 1 - (1 + x) * decay, 1 - decay);
        }
    }

    private struct Spring
    {
        private IqmBonePose _driver, _output;
        private BoneMatrix _cached;
        private bool _hasCache;
        private bool _settled;

        private static bool PoseEqual(in IqmBonePose a, in IqmBonePose b)
            => a.Translate == b.Translate && a.Rotate == b.Rotate && a.Scale == b.Scale;

        private static bool PoseNear(in IqmBonePose a, in IqmBonePose b)
        {
            Vector3 dt = a.Translate - b.Translate;
            if (dt.LengthSquared() > 1e-8f) return false;
            Vector3 ds = a.Scale - b.Scale;
            if (ds.LengthSquared() > 1e-8f) return false;
            float dot = MathF.Abs(Quaternion.Dot(a.Rotate, b.Rotate));
            return dot >= 0.9999995f;
        }

        public BoneMatrix Step(in IqmBonePose input, in Response r, bool reset)
        {
            if (reset)
            {
                if (_hasCache && _settled && PoseEqual(in _output, in input))
                    return _cached;
                _output = _driver = input;
                _settled = true;
                _hasCache = true;
                return _cached = BoneMatrix.FromTRS(_output.Translate, _output.Rotate, _output.Scale);
            }
            if (_hasCache && (_settled && PoseEqual(in _output, in input) || r.Drive <= 0f))
                return _cached;

            if (r.Drive > 0f)
            {
                var next = IqmSkeletalModel.Blend.Mix(_output, _driver, r.Lag);
                _output = IqmSkeletalModel.Blend.Mix(next, input, r.Follow);
                _driver = IqmSkeletalModel.Blend.Mix(_driver, input, r.Drive);
                if (PoseNear(in _output, in input) && PoseNear(in _driver, in input))
                {
                    _output = _driver = input;
                    _settled = true;
                }
                else
                {
                    _settled = false;
                }
            }
            _hasCache = true;
            return _cached = BoneMatrix.FromTRS(_output.Translate, _output.Rotate, _output.Scale);
        }
    }

    // Filter local transforms before contact constraints, aim and lean. The clock
    // includes skipped distant poses. Reseed on long absences and hard cuts.
    private void BuildSmoothed(IqmSkeletalModel model, SkeletonAnim lower, SkeletonAnim upper, PlayerAnimation motion)
    {
        if (_history.Length == 0)
        {
            _history = new Spring[_numBones + _fixBoneChain.Length];
            ClassifyBones();
            _arms = PlayerArmIk.Resolve(_mgr, _skel, model, BoneWeapon, motion.IdleFrame);
            if (_arms.Upper != 0)
            {
                _chest = _mgr.GetBoneParent(_skel, _arms.LeftShoulder);
                _neck = _mgr.FindBone(_skel, "neck");
                _head = _mgr.FindBone(_skel, "head");
                _fingers = PlayerFingers.Resolve(model, _arms, BoneWeapon, motion.IdleFrame);
            }
        }
        float dt = (float)(motion.Clock - _lastPose);
        bool reset = motion.Clock == motion.LastReset || _lastPose < motion.LastReset || dt is < 0 or > 0.12f;
        PlayerFingers? grip = motion.Grip != default ? _fingers : null;
        grip?.Prepare(motion.Grip, dt, reset || !DrivesWeaponSwitch);
        Span<Response> responses = stackalloc Response[(int)Part.Count];
        PrepareResponses(motion, responses, dt, reset);
        var lo = new IqmSkeletalModel.Blend(model, lower);
        var hi = new IqmSkeletalModel.Blend(model, upper);
        BoneMatrix[]? rel = _skelObj?.Relative;
        for (int i = 0; i < _numBones; i++)
        {
            bool top = _boneType[i] == BoneTypeUpper;
            var input = top ? hi.PoseAt(i) : lo.PoseAt(i);
            if (grip != null && _part[i] == Part.Hand)
                input = grip.Pose(i, input, motion.Action == A.Shoot, motion.Support);
            BoneMatrix posed = _history[i].Step(in input, in responses[(int)_part[i]], reset);
            if (rel is not null)
                rel[i] = posed;
            else
                _mgr.SetBone(_skel, i + 1, in posed);
        }

        // Keep the virtual upper ancestry warm through whole-body frames too.
        // Otherwise starting a shot would reuse the root of the previous shot.
        if (_fixBoneChain.Length == 0) return;
        BoneMatrix orientation = BoneMatrix.Identity;
        for (int i = 0; i < _fixBoneChain.Length; i++)
        {
            int bone = _fixBoneChain[i];
            var input = hi.PoseAt(bone);
            var local = _history[_numBones + i].Step(in input, in responses[(int)Part.Chest], reset);
            orientation = BoneMatrix.Concat(orientation, local);
        }
        SetJointOrientation(_cfg.BoneUpperBody, orientation);
    }

    // ------------------------------------------------------------------------------------------------
    //  Procedural legs
    // ------------------------------------------------------------------------------------------------

    // Put the pelvis where the gait wants it, then fit each leg between its hip and its boot. The chest keeps the
    // direction the clips and the aim gave it, so hips that turn or roll under it never move the gun off target.
    private void PlaceLegs(PlayerGait gait)
    {
        PlayerLegRig rig = gait.Rig;
        var clip = GetBoneAbs(rig.Pelvis);
        bool split = _cfg.BoneUpperBody > 0;
        BoneMatrix waist = split ? GetBoneAbs(_cfg.BoneUpperBody) : default;
        bool trunk = split && _chest != 0;
        if (trunk) SaveTrunk();

        float move = Math.Clamp(gait.Move, 0f, 1f);
        BoneMatrix hips = PlayerLegRig.Yaw(gait.HipYaw);
        var square = BoneMatrix.Concat(BoneMatrix.Concat(PlayerLegRig.Yaw(gait.HipYaw + gait.Twist),
            BoneMatrix.Concat(PlayerLegRig.Pitch(-gait.Tilt), PlayerLegRig.Roll(gait.Roll))), rig.PelvisTurn);
        // The clips stand side-on, hips turned right away from the target. Nobody can run from there.
        float open = rig.IdleOpen * (1f - gait.Crouch);
        var standing = BoneMatrix.Concat(hips, BoneMatrix.Concat(PlayerLegRig.Yaw(open), clip.ToRigid()));
        Vector3 at = Vector3.Lerp(hips.Transform(clip.Origin),
            hips.Rotate(new(gait.PelvisX, gait.Sway, gait.HipHeight - PlayerLegRig.FeetBelowOrigin)), move) + gait.PelvisShift;
        // Leaning over, the hips go back to stay above the boots.
        PlayerPosture posture = gait.Posture;
        at += new Vector3(-posture.Lean.Y, posture.Lean.X, 0f) * (9f * rig.Scale);
        SetJointOrientation(rig.Pelvis, BoneMatrix.Concat(Rotation(posture.Lean with { Z = 0f } * 0.5f),
            Turn(Quaternion.Slerp(Turn(standing), Turn(square), move))));
        MoveJoint(rig.Pelvis, at);

        PlayerGait.Body body = gait.Current;
        var left = new BootPose(rig.Left, gait.LeftBoot, body);
        var right = new BootPose(rig.Right, gait.RightBoot, body);
        float drop = gait.Drop(MathF.Max(left.Drop(GetBoneAbs(rig.Left.Thigh).Origin), right.Drop(GetBoneAbs(rig.Right.Thigh).Origin)));
        if (drop > 0.01f)
            MoveJoint(rig.Pelvis, at - new Vector3(0, 0, drop));
        if (trunk)
            CarryTrunk(gait, waist);
        else if (split)
            SetJointOrientation(_cfg.BoneUpperBody, waist);
        PlaceLeg(rig.Left, left, gait);
        PlaceLeg(rig.Right, right, gait);
    }

    private readonly BoneMatrix[] _trunk = new BoneMatrix[7];
    // The joints between pelvis and chest, and how the bind pose turns them, seen from these two.
    private (int Bone, Quaternion Below, Quaternion Above)[]? _spine;
    private float _clearance; // how far the head stands above the elbow of the gun arm in the clip

    private void SaveTrunk()
    {
        _trunk[0] = GetBoneAbs(_chest);
        _trunk[1] = GetBoneAbs(_arms.LeftShoulder);
        _trunk[2] = GetBoneAbs(_arms.RightShoulder);
        _trunk[3] = GetBoneAbs(_arms.Upper);
        _trunk[4] = GetBoneAbs(_arms.GunArm);
        if (_neck != 0) _trunk[5] = GetBoneAbs(_neck);
        if (_head != 0) _trunk[6] = GetBoneAbs(_head);
        _clearance = _head != 0 ? _trunk[6].Origin.Z - GetBoneAbs(_arms.GunElbow).Origin.Z : 0f;
    }

    private (int, Quaternion, Quaternion)[] FindSpine(int pelvis)
    {
        var spine = new List<(int, Quaternion, Quaternion)>();
        for (int bone = _mgr.GetBoneParent(_skel, _chest); bone > 0 && bone != pelvis; bone = _mgr.GetBoneParent(_skel, bone))
            if (PlayerMounts.Straight(_model, pelvis - 1, bone - 1) is { } below && PlayerMounts.Straight(_model, bone - 1, _chest - 1) is { } above)
                spine.Insert(0, (bone, below, Quaternion.Inverse(above)));
        return spine.ToArray();
    }

    // Bend the spine more with every joint on the way up, then give most of it back at the neck and the arms:
    // eyes and gun stay on the target while the body works under them.
    private void CarryTrunk(PlayerGait gait, in BoneMatrix waist)
    {
        PlayerPosture posture = gait.Posture;
        Vector3 lean = posture.Lean, whole = lean + posture.Stride;
        void Set(int bone, in BoneMatrix from, Vector3 by) =>
            SetJointOrientation(bone, BoneMatrix.Concat(Rotation(by), from.ToRigid()));
        // The waist goes halfway with the hips, so that they swing the belly and not just the belt.
        Vector3 swing = PlayerLegRig.Yaw(gait.HipYaw).Rotate(new(gait.Roll, gait.Tilt, gait.Twist));
        Set(_cfg.BoneUpperBody, waist, 0.65f * lean + 0.2f * posture.Stride + 0.45f * swing);
        Set(_chest, _trunk[0], whole);
        // The clips turn the waist with their own hips. Under hips that run another way it would wring one joint by up
        // to 120 degrees, so every joint of the spine takes the same part of the turn.
        _spine ??= FindSpine(gait.Rig.Pelvis);
        var chest = GetBoneAbs(_chest);
        Quaternion low = Turn(GetBoneAbs(gait.Rig.Pelvis)), high = Turn(chest);
        for (int i = 0; i < _spine.Length; i++)
        {
            var (bone, below, above) = _spine[i];
            Quaternion now = Turn(GetBoneAbs(bone));
            var off = Quaternion.Slerp(low * below, high * above, (i + 1f) / (_spine.Length + 1)) * Quaternion.Inverse(now);
            float yaw = PlayerGait.Wrap(2f * MathF.Atan2(off.Z, off.W)); // only this; how far they bend is up to the clip
            SetJointOrientation(bone, Turn(Quaternion.CreateFromAxisAngle(Vector3.UnitZ, yaw) * now));
        }
        SetJointOrientation(_chest, chest);
        Set(_arms.LeftShoulder, _trunk[1], 0.55f * whole);
        Set(_arms.RightShoulder, _trunk[2], 0.55f * whole);
        if (_neck != 0) Set(_neck, _trunk[5], 0.45f * whole);
        if (_head != 0) Set(_head, _trunk[6], 0.14f * whole);

        // The gun hand moves up and down with the lag of the arm, by the shoulder, and the elbow gives back the turn.
        Vector3 hold = 0.16f * whole;
        Set(_arms.Upper, _trunk[3], hold);
        Set(_arms.GunArm, _trunk[4], hold);
        var elbow = GetBoneAbs(_arms.GunElbow);
        Vector3 along = elbow.Origin - GetBoneAbs(_arms.GunArm).Origin;
        float level = MathF.Sqrt(along.X * along.X + along.Y * along.Y);
        if (level < 0.05f * along.Length()) return;
        Vector3 axis = Vector3.Normalize(Vector3.Cross(along, Vector3.UnitZ));
        // Bending over brings the head down to the gun; the arm goes down with it, or the player would hide behind it.
        float lost = _head != 0 ? _clearance - (GetBoneAbs(_head).Origin.Z - elbow.Origin.Z) : 0f;
        lost = 0.5f * (lost + MathF.Sqrt(lost * lost + 9f)); // never raises the arm, and starts gently
        // An arm that hangs straight down has no height to give; fade out towards that.
        float grip = level / along.LengthSquared();
        float raise = 0.6f * MathF.Tanh((posture.ArmLag * gait.Rig.Scale - lost) * grip / 0.6f);
        SetJointOrientation(_arms.GunArm, BoneMatrix.Concat(Rotation(axis * raise), GetBoneAbs(_arms.GunArm).ToRigid()));
        SetJointOrientation(_arms.GunElbow, elbow);
    }

    // Head and arms move by themselves on top of the trunk and the aim.
    private void Carry(PlayerLegRig rig, PlayerAnimation motion, float aim)
    {
        PlayerCarriage carriage = motion.Carriage;
        if (_head != 0)
        {
            var head = GetBoneAbs(_head).ToRigid();
            if (_neck != 0) SetJointOrientation(_neck, BoneMatrix.Concat(Rotation(0.45f * carriage.Head), GetBoneAbs(_neck).ToRigid()));
            SetJointOrientation(_head, BoneMatrix.Concat(Rotation(carriage.Head), head));
        }
        if (_arms.Upper == 0) return;

        float down = carriage.Holster, size = rig.Scale;
        var hand = GetBoneAbs(_arms.GunHand);
        // About the gun's own axes, so that looking up or down changes nothing about it.
        var turn = Rotation(Vector3.Transform(carriage.GunTurn, Quaternion.CreateFromAxisAngle(Vector3.UnitY, aim)));
        Vector3 goal = hand.Origin + carriage.GunShift * size;
        Vector3 hips = GetBoneAbs(rig.Pelvis).Origin;
        if (motion.Support > 0f)
        {
            // Not out of reach of the other hand, which some models have only just enough arm for.
            Vector3 shoulder = GetBoneAbs(_arms.Upper).Origin, hold = GetBoneAbs(BoneWeapon).Transform(_arms.Grip);
            Vector3 there = goal + turn.Rotate(hold - hand.Origin) - shoulder;
            float farther = there.Length() - (hold - shoulder).Length();
            if (farther > 0f) goal -= Vector3.Normalize(there) * (farther * motion.Support);
        }
        if (down > 0f)
        {
            // Around the body to the right hip, the muzzle to the ground.
            goal = Vector3.Lerp(goal, hips + new Vector3(-3f, -9f, 3f) * size, down) + new Vector3(0f, -3f * size * MathF.Sin(MathF.PI * down), 0f);
            var gun = BoneMatrix.Concat(turn, GetBoneAbs(BoneWeapon).ToRigid());
            var low = BoneMatrix.Concat(PlayerLegRig.Yaw(-0.2f), PlayerLegRig.Pitch(-0.9f));
            turn = BoneMatrix.Concat(BoneMatrix.Concat(Turn(Quaternion.Slerp(Turn(gun), Turn(low), down)), gun.InverseOrthonormal()), turn);
        }
        var held = BoneMatrix.Concat(new BoneMatrix(turn.Fwd, turn.Left, turn.Up, Vector3.Zero), hand.ToRigid());
        PlayerArmIk.Bend(this, _arms.GunArm, _arms.GunElbow, _arms.GunHand, GetBoneAbs(_arms.GunArm), GetBoneAbs(_arms.GunElbow), hand, goal, 1f);
        SetJointOrientation(_arms.GunHand, held);
        Swivel(_arms.GunArm, _arms.GunHand, carriage.GunElbow - 0.25f * down);

        // A hand that has let go hangs beside the body and swings along.
        float free = motion.FreeHand;
        if (free <= 0.001f) return;
        var wrist = GetBoneAbs(_arms.Wrist);
        Vector3 socket = GetBoneAbs(_arms.Upper).Origin, elbow = GetBoneAbs(_arms.Elbow).Origin;
        float length = (elbow - socket).Length() + (wrist.Origin - elbow).Length();
        Vector3 rest = socket + Vector3.Normalize(new Vector3(0.28f + 0.3f * carriage.FreeSwing, 0.2f, -1f)) * (0.95f * length);
        PlayerArmIk.Bend(this, _arms.Upper, _arms.Elbow, _arms.Wrist, GetBoneAbs(_arms.Upper), GetBoneAbs(_arms.Elbow),
            BoneMatrix.Concat(Rotation(new Vector3(0f, 0.5f * free, 0f)), wrist.ToRigid()), Vector3.Lerp(wrist.Origin, rest, free), 1f);
        // Its elbow points back, not out.
        var end = GetBoneAbs(_arms.Wrist).Origin;
        Vector3 line = Vector3.Normalize(end - socket), bent = GetBoneAbs(_arms.Elbow).Origin - socket, back = new(-1f, 0.35f, 0f);
        bent -= line * Vector3.Dot(bent, line);
        back -= line * Vector3.Dot(back, line);
        Swivel(_arms.Upper, _arms.Wrist, free * MathF.Atan2(Vector3.Dot(Vector3.Cross(bent, back), line), Vector3.Dot(bent, back)));
    }

    // Turn an arm about the line from shoulder to hand, which moves only the elbow.
    private void Swivel(int arm, int wrist, float angle)
    {
        var hand = GetBoneAbs(wrist);
        var upper = GetBoneAbs(arm);
        Vector3 line = hand.Origin - upper.Origin;
        if (MathF.Abs(angle) < 1e-4f || line.LengthSquared() < 1e-3f) return;
        SetJointOrientation(arm, BoneMatrix.Concat(Rotation(Vector3.Normalize(line) * angle), upper.ToRigid()));
        SetJointOrientation(wrist, hand);
    }

    private static BoneMatrix Rotation(Vector3 by)
    {
        float angle = by.Length();
        return angle < 1e-6f ? BoneMatrix.Identity : Turn(Quaternion.CreateFromAxisAngle(by / angle, angle));
    }

    // A planned boot in model space.
    private readonly struct BootPose
    {
        public readonly Vector3 Ankle, Bone;
        public readonly float Yaw, Pitch, Toe;
        public readonly float Free;
        private readonly float _load;
        public readonly BoneMatrix Ground;          // heading and slope of the contact
        private readonly float _reach;

        public BootPose(in PlayerLegRig.Leg leg, in PlayerGait.Boot boot, in PlayerGait.Body body)
        {
            BoneMatrix toModel = PlayerLegRig.Yaw(-body.Yaw);
            Yaw = boot.Yaw - body.Yaw;
            Pitch = boot.Pitch;
            Toe = boot.Toe;
            Free = boot.Free;
            _load = boot.Load;
            Vector3 up = toModel.Rotate(boot.Normal), fwd = PlayerLegRig.Yaw(Yaw).Fwd;
            fwd = Vector3.Normalize(fwd - up * Vector3.Dot(fwd, up));
            Ground = new(fwd, Vector3.Cross(up, fwd), up, toModel.Rotate(boot.Position - body.Origin));
            Vector3 pivot = Pitch > 0 ? leg.Heel : leg.Ball;
            BoneMatrix roll = PlayerLegRig.Pitch(Pitch);
            Ankle = Ground.Transform(pivot + roll.Rotate(leg.Ankle - pivot));
            Bone = Ground.Transform(pivot + roll.Rotate(new Vector3(0, 0, leg.Sole) - pivot));
            _reach = leg.Length * 0.985f;
        }

        /// <summary>How far the hip has to come down for the leg to reach a boot that is, or is about to be, on the ground.</summary>
        public float Drop(Vector3 hip)
        {
            if (_load <= 0f) return 0f;
            Vector3 d = Ankle - hip;
            float flat = d.X * d.X + d.Y * d.Y;
            // A boot too far out to be reached by a sane squat is about to be lifted anyway.
            float most = 0.2f * _reach + MathF.Max(0f, -PlayerLegRig.FeetBelowOrigin - Ground.Origin.Z);
            return _load * MathF.Min(most, -d.Z - MathF.Sqrt(MathF.Max(0f, _reach * _reach - flat)));
        }
    }

    private void PlaceLeg(in PlayerLegRig.Leg leg, in BootPose boot, PlayerGait gait)
    {
        Vector3 hip = GetBoneAbs(leg.Thigh).Origin, reach = boot.Ankle - hip;
        float distance = reach.Length(), full = leg.Length;
        Vector3 axis = distance > 0.01f ? reach / distance : -Vector3.UnitZ;
        // A leg that locks straight or folds right up snaps. Ease into both ends, except under a planted boot,
        // which has to stay where it is.
        float length = MathF.Min(distance, 0.998f * full);
        if (distance > 0.95f * full)
            length = float.Lerp(length, full * (0.95f + 0.045f * (1f - MathF.Exp((0.95f - distance / full) / 0.045f))), boot.Free);
        if (length < 0.70f * full)
        {
            // Too close to the hip: pass below it, instead of being pushed whichever way it happens to be off.
            length = full * (0.70f - 0.26f * (1f - MathF.Exp((length / full - 0.70f) / 0.26f)));
            float aside = reach.X * reach.X + reach.Y * reach.Y;
            axis = Vector3.Normalize(new(reach.X, reach.Y, -MathF.Sqrt(MathF.Max(0.01f, length * length - aside))));
        }
        Vector3 ankle = hip + axis * length;

        // The knee points between the hips and the toes, a little outward in a crouch.
        float hips = gait.HipYaw + gait.Twist * gait.Move;
        float knee = hips + 0.65f * PlayerGait.Wrap(boot.Yaw - hips);
        var limb = PlayerLegRig.Limb(axis, PlayerLegRig.Yaw(knee).Left);
        float a = leg.ThighLength, b = leg.ShinLength;
        float along = Math.Clamp((length * length + a * a - b * b) / (2f * length), -a, a);
        Vector3 bend = axis * along + limb.Fwd * MathF.Sqrt(MathF.Max(0f, a * a - along * along));
        var shin = PlayerLegRig.Limb(axis * length - bend, limb.Left);
        SetJointOrientation(leg.Thigh, BoneMatrix.Concat(PlayerLegRig.Limb(bend, limb.Left), leg.ThighTurn));
        SetJointOrientation(leg.Shin, BoneMatrix.Concat(shin, leg.ShinTurn));

        var foot = BoneMatrix.Concat(boot.Ground, PlayerLegRig.Pitch(boot.Pitch));
        Vector3 bone = boot.Bone + (ankle - boot.Ankle);
        if (boot.Free > 0.001f)
        {
            // In the air an ankle only bends as far as an ankle does.
            float flex = MathF.Asin(Math.Clamp(Vector3.Dot(foot.Fwd, shin.Up), -1f, 1f));
            float fix = boot.Free * (Math.Clamp(flex, -0.95f, 0.42f) - flex);
            if (fix != 0f)
            {
                foot = BoneMatrix.Concat(foot, PlayerLegRig.Pitch(fix));
                bone = ankle + foot.Rotate(new Vector3(0, 0, leg.Sole) - leg.Ankle);
            }
        }
        SetJointOrientation(leg.Foot, BoneMatrix.Concat(foot, leg.FootTurn));
        MoveJoint(leg.Control, GetBoneAbs(leg.Control).Origin + bone - GetBoneAbs(leg.Foot).Origin);
        MoveJoint(leg.Toe, bone + foot.Rotate(leg.ToeJoint - new Vector3(0, 0, leg.Sole)));
        SetJointOrientation(leg.Toe, BoneMatrix.Concat(BoneMatrix.Concat(foot, PlayerLegRig.Pitch(boot.Toe)), leg.ToeTurn));
    }

    private static Quaternion Turn(in BoneMatrix m) => Quaternion.CreateFromRotationMatrix(new Matrix4x4(
        m.Fwd.X, m.Fwd.Y, m.Fwd.Z, 0, m.Left.X, m.Left.Y, m.Left.Z, 0, m.Up.X, m.Up.Y, m.Up.Z, 0, 0, 0, 0, 1));

    private static BoneMatrix Turn(Quaternion q) => BoneMatrix.FromTRS(Vector3.Zero, q, Vector3.One);

    // Move a joint to a point of model space, leaving its axes alone.
    private void MoveJoint(int bone, Vector3 to)
    {
        int parent = _mgr.GetBoneParent(_skel, bone);
        var local = GetBoneRel(bone);
        if (parent > 0)
        {
            var from = GetBoneAbs(parent);
            float scale = from.Up.Length();
            if (scale < 1e-5f) return;
            to = from.ToRigid().InverseOrthonormal().Transform(to) / scale;
        }
        _mgr.SetBone(_skel, bone, new(local.Fwd, local.Left, local.Up, to));
    }

    private void LowerJoint(int bone, float distance)
    {
        var parent = GetBoneAbs(_mgr.GetBoneParent(_skel, bone));
        var local = GetBoneRel(bone);
        float scale = parent.Up.Length();
        if (scale < 1e-5f) return;
        var offset = parent.ToRigid().InverseOrthonormal().Rotate(-Vector3.UnitZ * (distance / scale));
        _mgr.SetBone(_skel, bone, new(local.Fwd, local.Left, local.Up, local.Origin + offset));
    }

    private void SolveLeg(in PlayerLegIk leg, float stride)
    {
        var thigh = GetBoneAbs(leg.Thigh);
        var shin = GetBoneAbs(leg.Shin);
        var ankle = GetBoneAbs(leg.Foot).Origin;
        if (stride > 0.001f)
        {
            float down = leg.SwingCorrection(thigh, shin, ankle) * stride;
            if (down > 0)
            {
                LowerJoint(_mgr.GetBoneParent(_skel, leg.Foot), down);
                ankle = GetBoneAbs(leg.Foot).Origin;
            }
        }
        if (!leg.Solve(ref thigh, ref shin, ankle)) return;
        SetJointOrientation(leg.Thigh, thigh);
        SetJointOrientation(leg.Shin, shin);
    }

    private void RotateAboutJoint(int bone, Vector3 angles)
    {
        int parent = _mgr.GetBoneParent(_skel, bone);
        BoneMatrix local = _mgr.GetBoneRel(_skel, bone);
        BoneMatrix parentAbs = parent > 0 ? _mgr.GetBoneAbs(_skel, parent) : BoneMatrix.Identity;
        BoneMatrix current = parent > 0 ? BoneMatrix.Concat(parentAbs, local) : local;
        QMath.AngleVectors(angles, out Vector3 f, out Vector3 r, out Vector3 u);
        BoneMatrix rotation = new(f, -r, u, Vector3.Zero);
        BoneMatrix rotated = new(rotation.Rotate(current.Fwd), rotation.Rotate(current.Left),
            rotation.Rotate(current.Up), current.Origin);
        BoneMatrix relRot = rotated.ToRigid();
        if (parent > 0)
            relRot = BoneMatrix.Concat(parentAbs.ToRigid().InverseOrthonormal(), relRot);
        _mgr.SetBone(_skel, bone, new BoneMatrix(relRot.Fwd * local.Fwd.Length(),
            relRot.Left * local.Left.Length(), relRot.Up * local.Up.Length(), local.Origin));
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
    internal void SetJointOrientation(int bonenum, in BoneMatrix abs)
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
