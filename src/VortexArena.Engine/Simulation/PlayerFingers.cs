using System.Numerics;
using VortexArena.Common.Math;
using VortexArena.Formats.Iqm;

namespace VortexArena.Engine.Simulation;

/// <summary>Fits the resting glove to a pair of contacts on the carried weapon.
/// All calibration is in weapon space. The palm and digit lengths come from the
/// player model, so a short hand does not need the same wrist offset as a long one.
/// Hands with five fingers take their pose from the weapon's <see cref="WeaponGrasp"/>. The
/// three digits of Gak, and weapons without a grasp, are curled along fixed tangents.</summary>
internal sealed class PlayerFingers
{
    // Joints here are zero-based, like the IQM frame arrays.
    private readonly record struct Digit(int Base, int Middle, int Tip, bool Support, bool Thumb, bool Index);
    private readonly List<Digit> _digits = new(10);
    private readonly BoneMatrix[] _ready;
    private readonly Quaternion[] _hold, _press;
    private readonly bool[] _support;
    private Vector3 _leftKnuckles, _rightKnuckles;
    private WeaponGrip _last;
    private readonly int _left, _right;
    private Vector3 _socketTarget, _wristTarget;
    // The bound hands, for the grasps: their joints and how the palms lie in the hand bones.
    private readonly BoneMatrix[] _bind;
    private HandFrame _leftFrame, _rightFrame;
    private Quaternion _palmTarget, _triggerPalmTarget, _palm, _triggerPalm;
    public Vector3 Socket { get; private set; }
    public Vector3 Wrist { get; private set; }
    private BoneMatrix Palm => _ready[_left];
    public BoneMatrix TriggerPalm { get; private set; }

    // Ahead points from the wrist to the middle knuckles, Across from the little to the index finger, Back out
    // of the back of the hand. Own holds them in the hand bone's axes, Knuckles is their middle from the wrist.
    private readonly record struct HandFrame(Vector3 Ahead, Vector3 Across, Vector3 Back, BoneMatrix Own, Vector3 Knuckles, bool Known);

    public static PlayerFingers? Resolve(IqmSkeletalModel model, PlayerArmIk arms, int weapon, int idle)
    {
        for (int i = 0; i < model.BoneCount; i++)
            if (model.BoneParent(i) >= i) return null;
        var rig = new PlayerFingers(model, arms.Wrist - 1, arms.GunHand - 1, weapon - 1, idle);
        if (!rig.ReadHand(model, arms.Wrist - 1, true, out rig._leftKnuckles)
            || !rig.ReadHand(model, arms.GunHand - 1, false, out rig._rightKnuckles))
            return null;
        return rig;
    }

    private PlayerFingers(IqmSkeletalModel model, int left, int right, int weapon, int idle)
    {
        _left = left; _right = right;
        _ready = new BoneMatrix[model.BoneCount];
        _hold = new Quaternion[_ready.Length];
        _press = new Quaternion[_ready.Length];
        _support = new bool[_ready.Length];
        _bind = new BoneMatrix[_ready.Length];
        for (int i = 0; i < _ready.Length; i++)
        {
            int parent = model.BoneParent(i);
            var local = model.FrameRelative(idle, i);
            _ready[i] = parent < 0 ? local : BoneMatrix.Concat(_ready[parent], local);
            local = model.BindRelative(i);
            _bind[i] = parent < 0 ? local : BoneMatrix.Concat(_bind[parent], local);
        }
        var tag = _ready[weapon];
        var inverse = tag.ToRigid().InverseOrthonormal();
        float scale = tag.Up.Length();
        for (int i = 0; i < _ready.Length; i++)
        {
            var b = BoneMatrix.Concat(inverse, _ready[i]).ToRigid();
            _ready[i] = new(b.Fwd, b.Left, b.Up, b.Origin / scale);
            b = _bind[i].ToRigid();
            _bind[i] = new(b.Fwd, b.Left, b.Up, b.Origin / scale);
        }
        TriggerPalm = _ready[right];
        _palm = _palmTarget = Rotation(_ready[left]);
        _triggerPalm = _triggerPalmTarget = Rotation(_ready[right]);
    }

    private bool ReadHand(IqmSkeletalModel model, int hand, bool support, out Vector3 center)
    {
        // The stock rigs export the fingers in order from index to little
        // finger, then thumb. Gak has two long digits and a thumb. Names of
        // the intermediate joints differ between exports of the same skeleton.
        center = default;
        int first = _digits.Count;
        for (int i = hand + 1; i < model.BoneCount; i++)
        {
            if (model.BoneParent(i) != hand || model.BoneName(i) == "bip01 r hand") continue;
            if (!model.BoneName(i).StartsWith("Bone", StringComparison.Ordinal)) return false;
            int middle = Child(i), tip = Child(middle);
            if (middle < 0 || tip < 0 || Child(tip) != -1) return false;
            _support[i] = _support[middle] = _support[tip] = support;
            _digits.Add(new(i, middle, tip, support, false, first == _digits.Count));
        }
        int count = _digits.Count - first;
        if (count is not (3 or 5)) return false;
        _digits[^1] = _digits[^1] with { Thumb = true };
        int mid = first + (count == 5 ? 1 : 0);
        center = (_ready[_digits[mid].Base].Origin + _ready[_digits[mid + 1].Base].Origin) * 0.5f;
        if (count == 5)
        {
            var frame = Frame(hand, first, support);
            if (support) _leftFrame = frame; else _rightFrame = frame;
        }
        return true;

        int Child(int bone)
        {
            if (bone < 0) return -1;
            int found = -1;
            for (int i = bone + 1; i < model.BoneCount; i++)
                if (model.BoneParent(i) == bone)
                {
                    if (found != -1) return -2;
                    found = i;
                }
            return found;
        }
    }

    private HandFrame Frame(int hand, int first, bool left)
    {
        var wrist = _bind[hand];
        var knuckles = (_bind[_digits[first + 1].Base].Origin + _bind[_digits[first + 2].Base].Origin) * 0.5f - wrist.Origin;
        var ahead = Vector3.Normalize(knuckles);
        var across = _bind[_digits[first].Base].Origin - _bind[_digits[first + 3].Base].Origin;
        across = Vector3.Normalize(across - ahead * Vector3.Dot(across, ahead));
        var back = Vector3.Cross(ahead, across) * (left ? -1 : 1);
        var own = new BoneMatrix(wrist.Fwd, wrist.Left, wrist.Up, default).InverseOrthonormal();
        return new(ahead, across, back, new(own.Rotate(ahead), own.Rotate(across), own.Rotate(back), default), knuckles, true);
    }

    public void Prepare(WeaponGrip grip, float dt, bool reset)
    {
        if (_last != grip)
        {
            _last = grip;
            Fit(grip);
        }
        float follow = reset ? 1f : 1f - MathF.Exp(-32f * dt);
        Socket = Vector3.Lerp(Socket, _socketTarget, follow);
        Wrist = Vector3.Lerp(Wrist, _wristTarget, follow);
        _palm = Quaternion.Slerp(_palm, _palmTarget, follow);
        _triggerPalm = Quaternion.Slerp(_triggerPalm, _triggerPalmTarget, follow);
        TriggerPalm = BoneMatrix.FromTRS(_ready[_right].Origin, _triggerPalm, Vector3.One);
    }

    private void Fit(WeaponGrip grip)
    {
        if (grip.Grasp is { } grasp && _leftFrame.Known && _rightFrame.Known)
        {
            // The firing hand stays where the clip has it and the gun moves until its handle is in the fist.
            var wrist = Seat(grasp.Right, _rightFrame, grip.Scale, false, out _triggerPalmTarget);
            _socketTarget = _ready[_right].Origin - wrist;
            _wristTarget = Seat(grasp.Left, _leftFrame, grip.Scale, true, out _palmTarget);
            int left = 0, right = 0;
            foreach (var digit in _digits)
            {
                int hand = digit.Support ? _left : _right;
                ReadOnlySpan<float> angles = (digit.Support ? grasp.Left : grasp.Right).Angles;
                int at = 4 * (digit.Support ? left++ : right++);
                var frame = digit.Support ? _leftFrame : _rightFrame;
                if (digit.Thumb)
                    BendThumb(digit, _bind[hand], frame, angles[at..]);
                else
                    BendFinger(digit, _bind[hand], frame, angles[at..], _hold);
                if (!digit.Support && digit.Index)
                    BendFinger(digit, _bind[hand], frame, grasp.Press ?? angles, _press);
            }
        }
        else
        {
            _palmTarget = Rotation(Palm);
            _triggerPalmTarget = Rotation(_ready[_right]);
            // Move only the unweighted attachment marker inside the firing
            // hand. Seat the other knuckles just under the stock.
            _socketTarget = _rightKnuckles - (grip.Rear + new Vector3(0.75f, -0.4f, 0));
            _wristTarget = Palm.Origin + grip.Front + new Vector3(0, 0.75f, grip.Width <= 1.4f ? -0.4f : -0.6f) - _leftKnuckles;
            foreach (var digit in _digits)
            {
                Curl(digit, grip, false, _hold);
                if (!digit.Support && digit.Index && grip.Trigger)
                    Curl(digit, grip, true, _press);
            }
        }
    }

    // Where the wrist is in weapon space, and the hand bone's rotation, when this hand holds it.
    private static Vector3 Seat(HandGrasp grasp, in HandFrame frame, float scale, bool left, out Quaternion palm)
    {
        var ahead = Vector3.Normalize(grasp.Ahead);
        var across = Vector3.Normalize(grasp.Across - ahead * Vector3.Dot(grasp.Across, ahead));
        var held = new BoneMatrix(ahead, across, Vector3.Cross(ahead, across) * (left ? -1 : 1), default);
        var own = frame.Own.InverseOrthonormal();
        var hand = new BoneMatrix(held.Rotate(own.Fwd), held.Rotate(own.Left), held.Rotate(own.Up), default);
        palm = Rotation(hand);
        return grasp.Knuckles * scale - ahead * frame.Knuckles.Length();
    }

    private void BendFinger(Digit digit, BoneMatrix hand, in HandFrame frame, ReadOnlySpan<float> angles, Quaternion[] rotations)
    {
        var (sin, cos) = MathF.SinCos(angles[0] * QMath.Deg2Rad);
        var straight = frame.Ahead * cos + frame.Across * sin;
        var joint = Aim(digit.Base, hand, hand, Bent(straight, frame.Back, angles[1]), rotations);
        joint = Aim(digit.Middle, joint, _bind[digit.Base], Bent(straight, frame.Back, angles[2]), rotations);
        Aim(digit.Tip, joint, _bind[digit.Middle], Bent(straight, frame.Back, angles[3]), rotations);
    }

    private void BendThumb(Digit digit, BoneMatrix hand, in HandFrame frame, ReadOnlySpan<float> angles)
    {
        // The nail of the straight thumb looks towards the index finger. The turn is a rotation vector on the
        // hand's own axes; on the left hand those are mirrored, and what it gives is the mirrored turn.
        var bound = _bind[digit.Base];
        var nail = Vector3.Normalize(frame.Across - bound.Left * Vector3.Dot(frame.Across, bound.Left));
        var vector = new Vector3(angles[0], angles[1], angles[2]) * QMath.Deg2Rad;
        var turn = vector == default ? Quaternion.Identity
            : Quaternion.CreateFromAxisAngle(Vector3.Normalize(vector), vector.Length());
        var axes = new BoneMatrix(frame.Ahead, frame.Across, frame.Back, default);
        var ahead = axes.Rotate(Vector3.Transform(Vector3.UnitX, turn));
        var top = axes.Rotate(Vector3.Transform(Vector3.UnitY, turn));

        // Other players' thumbs are shorter and start elsewhere in the hand. Swing the bent thumb so that its end
        // points at the place on the weapon where the thumb of the fitted hand has its own.
        Vector3 second = Bent(ahead, top, angles[3]), third = Bent(ahead, top, angles[4]);
        var root = hand.Origin + frame.Knuckles + axes.Rotate(WeaponGrasp.ThumbRoot) - bound.Origin;
        float near = Vector3.Distance(bound.Origin, _bind[digit.Middle].Origin);
        float far = Vector3.Distance(_bind[digit.Middle].Origin, _bind[digit.Tip].Origin);
        var swing = TwoBoneIk.Swing(BoneMatrix.Identity, ahead * near + (second + third) * far,
            root + ahead * WeaponGrasp.ThumbLengths.X + (second + third) * WeaponGrasp.ThumbLengths.Y, default);
        (ahead, top, second, third) = (swing.Rotate(ahead), swing.Rotate(top), swing.Rotate(second), swing.Rotate(third));

        var from = new BoneMatrix(bound.Left, nail, Vector3.Cross(bound.Left, nail), default).InverseOrthonormal();
        var to = new BoneMatrix(ahead, top, Vector3.Cross(ahead, top), default);
        var joint = new BoneMatrix(to.Rotate(from.Rotate(bound.Fwd)), ahead, to.Rotate(from.Rotate(bound.Up)), bound.Origin);
        _hold[digit.Base] = Rotation(BoneMatrix.Concat(hand.InverseOrthonormal(), joint));
        joint = Aim(digit.Middle, joint, bound, second, _hold);
        Aim(digit.Tip, joint, _bind[digit.Middle], third, _hold);
    }

    private static Vector3 Bent(Vector3 straight, Vector3 back, float angle)
    {
        var (sin, cos) = MathF.SinCos(angle * QMath.Deg2Rad);
        return straight * cos - back * sin;
    }

    // Carry the bound joint along with its parent, then swing its phalanx (the local +Y axis) into the direction.
    private BoneMatrix Aim(int bone, BoneMatrix parent, BoneMatrix boundParent, Vector3 direction, Quaternion[] rotations)
    {
        var joint = BoneMatrix.Concat(parent, BoneMatrix.Concat(boundParent.InverseOrthonormal(), _bind[bone]));
        joint = TwoBoneIk.Swing(joint, joint.Left, direction, joint.Origin);
        rotations[bone] = Rotation(BoneMatrix.Concat(parent.InverseOrthonormal(), joint));
        return joint;
    }

    private void Curl(Digit digit, WeaponGrip grip, bool press, Quaternion[] rotations)
    {
        // The local +Y axis runs down each phalanx. Swing the ready pose
        // toward tangents around the handle, keeping each joint's own twist.
        float curve = Math.Clamp((4f - grip.Width) / 3f, 0f, 1f);
        Vector3 a, b, c;
        if (digit.Thumb)
        {
            a = digit.Support ? new(0.3f, -0.6f, 0.8f) : new(0.7f, 0.7f, 0.15f);
            b = digit.Support ? new(0, -0.4f, 1) : new(0.85f, 0.45f, -0.1f);
            c = digit.Support ? new(-0.15f, -0.6f, 1) : new(1, 0, -0.3f);
        }
        else if (digit.Support)
        {
            a = new(0, -1, -0.05f);
            b = new(0, -1, 0.15f + 0.48f * curve);
            c = new(0, -1f + 0.92f * curve, 0.34f + curve);
        }
        else if (digit.Index && grip.Trigger)
        {
            a = new(1, press ? 0.42f : 0.06f, 0.08f);
            b = new(press ? -0.3f : 0.45f, 1, 0);
            c = new(-1, press ? 0.1f : 0.9f, 0);
        }
        else
        {
            a = new(0.8f, 0.6f, -0.04f);
            b = new(-0.18f, 1, 0);
            c = new(-1, 0.35f, 0.05f);
        }

        var parent = _ready[digit.Support ? _left : _right];
        parent = Aim(digit.Base, parent, a);
        parent = Aim(digit.Middle, parent, b);
        Aim(digit.Tip, parent, c);

        BoneMatrix Aim(int bone, BoneMatrix prev, Vector3 tangent)
        {
            var joint = _ready[bone];
            var dir = Vector3.Lerp(joint.Left, Vector3.Normalize(tangent), digit.Thumb ? 0.7f : 0.92f);
            var turn = TwoBoneIk.Swing(joint, joint.Left, Vector3.Normalize(dir), joint.Origin);
            var m = BoneMatrix.Concat(prev.InverseOrthonormal(), turn);
            rotations[bone] = Rotation(m);
            return turn;
        }
    }

    private static Quaternion Rotation(BoneMatrix m) => Quaternion.Normalize(
        Quaternion.CreateFromRotationMatrix(new Matrix4x4(
            m.Fwd.X, m.Fwd.Y, m.Fwd.Z, 0, m.Left.X, m.Left.Y, m.Left.Z, 0,
            m.Up.X, m.Up.Y, m.Up.Z, 0, 0, 0, 0, 1)));

    public BoneMatrix SupportPalm(BoneMatrix tag, BoneMatrix hand, float weight)
    {
        var palm = BoneMatrix.Concat(tag.ToRigid(), BoneMatrix.FromTRS(default, _palm, Vector3.One));
        if (weight >= 1f) return palm;
        var rotation = Quaternion.Slerp(Rotation(hand.ToRigid()), Rotation(palm), weight);
        return BoneMatrix.FromTRS(hand.Origin, rotation, Vector3.One);
    }

    public IqmBonePose Pose(int bone, IqmBonePose clip, bool shooting, float weight)
    {
        Quaternion goal = shooting && _last.Trigger && _press[bone] != default ? _press[bone] : _hold[bone];
        if (goal == default) return clip;
        // Only the support hand lets go for melee and gestures.
        if (!_support[bone]) weight = 1;
        if (weight <= 0) return clip;
        return clip with { Rotate = weight >= 1 ? goal : Quaternion.Slerp(clip.Rotate, goal, weight) };
    }
}
