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
    private int _chest;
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
        FindHalves();
    }

    // Joints that turn half as far as the limb beside them, so that caps and cloth sit in the middle of a bend.
    // Player Forge outfits have them; clips hold their poses too, but aim, contacts and lag move the limbs since.
    private readonly record struct Half(int Bone, int Before, int After, Quaternion Straight, float Share);
    private Half[] _halves = Array.Empty<Half>();

    private void FindHalves()
    {
        var found = new List<Half>();
        for (int i = 0; i < _numBones; i++)
        {
            string name = _model.BoneName(i);
            // Plate hinges use the same rule as a knee cap. Follow the live
            // spine after aim and lean, even between two baked animation poses.
            var hinge = Formats.Forge.ForgeMesh.PlateHinge(name);
            string target = name switch
            {
                "mid_knee_L" or "mid_knee_R" => "lowerleg" + name[^2..],
                "mid_elbow_L" or "mid_elbow_R" => "forearm" + name[^2..],
                "mid_hip_L" or "mid_hip_R" => "upperleg" + name[^2..],
                "mid_arm_L" or "mid_arm_R" => "upperarm" + name[^2..],
                _ => hinge?.Next ?? ""
            };
            int parent = _model.BoneParent(i);
            if (target == "" || parent < 0) continue;
            int after = _mgr.FindBone(_skel, target) - 1;
            // The limb's place in the bind pose, seen from the joint before it.
            var straight = BoneMatrix.Identity;
            int b = after;
            for (; b >= 0 && b != parent; b = _model.BoneParent(b))
                straight = BoneMatrix.Concat(_model.BindRelative(b), straight);
            if (after >= 0 && b == parent)
                found.Add(new(i + 1, parent + 1, after + 1, Rotation(straight), hinge?.Share ?? .5f));
        }
        _halves = found.ToArray();
        if (found.Count == 0) return;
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

    private void FollowHalves()
    {
        foreach (var half in _halves)
        {
            var local = GetBoneRel(half.After);
            for (int b = _mgr.GetBoneParent(_skel, half.After); b != half.Before; b = _mgr.GetBoneParent(_skel, b))
                local = BoneMatrix.Concat(GetBoneRel(b), local);
            var turn = Quaternion.Slerp(half.Straight, Rotation(local), half.Share);
            _mgr.SetBone(_skel, half.Bone, BoneMatrix.FromTRS(local.Origin, turn, Vector3.One));
        }
        TurnForearms();
    }

    private static Quaternion Rotation(BoneMatrix m)
    {
        m = m.ToRigid();
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(new Matrix4x4(
            m.Fwd.X, m.Fwd.Y, m.Fwd.Z, 0, m.Left.X, m.Left.Y, m.Left.Z, 0, m.Up.X, m.Up.Y, m.Up.Z, 0, 0, 0, 0, 1)));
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
            if (_left.Thigh != 0 && _right.Thigh != 0)
            {
                // The root also owns the ankle controls. Lower only the pelvis on impact.
                if (compression > 0)
                    LowerJoint(_pelvis, compression);
                SolveLeg(_left, motion?.GroundStride ?? 0f);
                SolveLeg(_right, motion?.GroundStride ?? 0f);
            }

            // Lean about the waist in model space. Tilting the entity root would swing the
            // feet through the floor and apply the alias model's reversed pitch convention.
            if (_cfg.BoneUpperBody > 0 && lean != Vector3.Zero)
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
            if (motion != null && _arms.Upper != 0)
            {
                PlayerFingers? grip = motion.Grip != default ? _fingers : null;
                if (grip != null)
                {
                    if (motion.LowerWeapon > 0)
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
            }
        }
        FollowHalves();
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
