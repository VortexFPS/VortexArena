using System.Numerics;
using VortexArena.Common.Math;
using VortexArena.Formats.Iqm;

namespace VortexArena.Engine.Simulation;

/// <summary>Fits the resting glove to a pair of contacts on the carried weapon.
/// All calibration is in weapon space. The palm and digit lengths come from the
/// player model, so a short hand does not need the same wrist offset as a long one.</summary>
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
    public Vector3 Socket { get; private set; }
    public Vector3 Wrist { get; private set; }
    private BoneMatrix Palm => _ready[_left];
    public BoneMatrix TriggerPalm => _ready[_right];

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
        for (int i = 0; i < _ready.Length; i++)
        {
            int parent = model.BoneParent(i);
            var local = model.FrameRelative(idle, i);
            _ready[i] = parent < 0 ? local : BoneMatrix.Concat(_ready[parent], local);
        }
        var tag = _ready[weapon];
        var inverse = tag.ToRigid().InverseOrthonormal();
        float scale = tag.Up.Length();
        for (int i = 0; i < _ready.Length; i++)
        {
            var b = BoneMatrix.Concat(inverse, _ready[i]).ToRigid();
            _ready[i] = new(b.Fwd, b.Left, b.Up, b.Origin / scale);
        }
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

    public void Prepare(WeaponGrip grip, float dt, bool reset)
    {
        if (_last != grip)
        {
            _last = grip;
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
        float follow = reset ? 1f : 1f - MathF.Exp(-32f * dt);
        Socket = Vector3.Lerp(Socket, _socketTarget, follow);
        Wrist = Vector3.Lerp(Wrist, _wristTarget, follow);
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
            var dir = Vector3.Lerp(joint.Left, Vector3.Normalize(tangent), digit.Thumb ? 0.42f : 0.72f);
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
        var palm = BoneMatrix.Concat(tag.ToRigid(), Palm);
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
