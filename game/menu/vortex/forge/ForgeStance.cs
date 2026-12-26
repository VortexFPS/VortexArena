using Godot;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// How a character without a weapon stands on the Player Forge stage: a pose of its own, or else one after its way of
/// moving. The game's own idle clip holds a gun, which hides an outfit and looks wrong without one. Built from the
/// rest pose, joint by joint, in a frame where the character faces +X with its left towards -Z.
/// </summary>
internal sealed class ForgeStance
{
    private static readonly Basis Facing = new(Vector3.Up, Mathf.Pi / 2);

    // Joints that turn half as far as the limb beside them (see tools/playerforge/kit/rig.py).
    private static readonly (string Bone, string Before, string After)[] Halves =
    [
        ("mid_knee", "upperleg", "lowerleg"),
        ("mid_elbow", "upperarm", "forearm"),
        ("mid_hip", "spine1", "upperleg"),
        ("mid_arm", "shoulder", "upperarm"),
    ];

    /// <summary>
    /// One way to stand. Turns are yaw to the left, pitch forward and roll to the right, in degrees; steps and reaches
    /// are ahead, up and outwards of the side they belong to.
    /// </summary>
    private sealed record Attitude(
        Vector3 Shift, // of the hips from the rest pose; sideways is towards the right foot
        Vector3 Hips,
        Vector3 Waist,
        Vector3 Ribs,
        Vector3 Chest,
        Vector3 Neck,
        Vector3 Head,
        Vector2 LeftShoulder, // yaw, roll
        Vector2 RightShoulder,
        Vector3 LeftUpper, // where the upper arm and the forearm point
        Vector3 LeftFore,
        Vector3 RightUpper,
        Vector3 RightFore,
        Vector2 LeftStep, // ahead, outwards
        Vector2 LeftTurn, // knee, toes: outwards
        Vector2 RightStep,
        Vector2 RightTurn,
        Vector2 Grip // how far the fingers of either hand close, 1 for a hand at rest
    )
    {
        /// <summary>Degrees the left and the right heel are off the ground.</summary>
        public Vector2 Heels { get; init; }
    }

    // Weight on the rear leg, chest lifted.
    private static readonly Attitude Assured = new(
        new(-.6f, 2.2f, 2.3f),
        new(-13, 3, -6),
        new(-8, 0, -2.5f),
        new(-1, -4, 1.8f),
        new(6, -5, 4.5f),
        new(-1, 3, 2),
        new(-9, 1, -1.5f),
        new(5, 3),
        new(-9, 1),
        new(.02f, -1, .5f),
        new(.62f, -1, .12f),
        new(-.24f, -1, .38f),
        new(.4f, -1, .16f),
        new(5.2f, 5.6f),
        new(16, 24),
        new(-2.6f, 4.9f),
        new(10, 16),
        new(1, 1.5f)
    );

    // Feet wide and knees bent under the weight, arms carried clear of the armor, fists shut, brow lowered.
    private static readonly Attitude Planted = new(
        new(.4f, .5f, .4f),
        new(-9, 4, -1),
        new(-5, 2, -.5f),
        new(-2, 1, .5f),
        new(4, 2, 1.5f),
        new(4, 5, 0),
        new(8, 6, -1),
        new(10, -3),
        new(-12, 2),
        new(-.1f, -1, .82f),
        new(.72f, -1, -.12f),
        new(-.22f, -1, .8f),
        new(.62f, -1, -.1f),
        new(3.4f, 9),
        new(26, 30),
        new(-3, 8.6f),
        new(26, 34),
        new(1.9f, 1.9f)
    );

    // Low and coiled, about to run: weight on the bent front leg, the heel behind it off the ground.
    private static readonly Attitude Poised = new(
        new(2.4f, -2.8f, 0),
        new(-16, 13, 0),
        new(-9, 8, 0),
        new(-3, 6, 1),
        new(12, 4, 3),
        new(8, -10, 0),
        new(10, -12, 0),
        new(2, 1),
        new(-8, 0),
        new(-.5f, -.95f, .52f),
        new(.7f, -.92f, .06f),
        new(-.02f, -1, .62f),
        new(.92f, -.6f, .08f),
        new(10.5f, 5.2f),
        new(10, 10),
        new(-10.5f, 5.4f),
        new(14, 22),
        new(1.5f, 1.6f)
    )
    {
        Heels = new(0, 34),
    };

    // Weight on the front leg, hip out, one shoulder dropped.
    private static readonly Attitude Easy = new(
        new(.5f, 2.3f, -2.4f),
        new(12, 2, 7),
        new(7, 0, 3),
        new(1, -3, -2.5f),
        new(-6, -4, -5),
        new(2, 3, -2.5f),
        new(8, 2, 3),
        new(7, 1),
        new(-6, 4),
        new(-.2f, -1, .42f),
        new(.46f, -1, .14f),
        new(.04f, -1, .5f),
        new(.74f, -1, .06f),
        new(-1.8f, 4.7f),
        new(8, 14),
        new(5.4f, 6),
        new(20, 30),
        new(.85f, .85f)
    );

    // One hip out with a fist on it, the free leg set in front, chin up.
    private static readonly Attitude Proud = new(
        new(-.4f, 2.4f, 2.5f),
        new(14, 0, -8),
        new(6, -2, -2),
        new(0, -4, 4),
        new(-10, -4, 6),
        new(-2, 0, 2),
        new(-14, -3, -3),
        new(6, -2),
        new(-6, 3),
        new(-.02f, -1, .34f),
        new(.3f, -1, .16f),
        new(-.5f, -.62f, .74f),
        new(.5f, -.52f, -.56f),
        new(6.4f, 2.2f),
        new(4, 14),
        new(-2, 5),
        new(22, 36),
        new(.7f, 1.8f)
    )
    {
        Heels = new(12, 0),
    };

    // Even, upright and still like a machine on standby; only the head is curious.
    private static readonly Attitude Exact = new(
        new(0, 2.7f, 0),
        new(0, 1, 0),
        new(0, -1, 0),
        new(0, -3, 0),
        new(0, -4, 0),
        new(-4, 2, 3),
        new(-10, 5, 7),
        new(0, 0),
        new(0, 0),
        new(-.06f, -1, .4f),
        new(.3f, -1, .26f),
        new(-.06f, -1, .4f),
        new(.3f, -1, .26f),
        new(.3f, 4.8f),
        new(8, 12),
        new(-.3f, 4.8f),
        new(8, 12),
        new(.55f, .55f)
    );

    private Attitude _how = Assured;

    private readonly Skeleton3D _skeleton;
    private readonly Transform3D[] _rest,
        _pose;
    private readonly Basis[] _turn;
    private readonly bool[] _set;
    private readonly int[] _parent;

    public ForgeStance(Skeleton3D skeleton)
    {
        _skeleton = skeleton;
        int n = skeleton.GetBoneCount();
        _rest = new Transform3D[n];
        _pose = new Transform3D[n];
        _turn = new Basis[n];
        _set = new bool[n];
        _parent = new int[n];
        for (int i = 0; i < n; i++)
        {
            var rest = skeleton.GetBoneGlobalRest(i);
            _rest[i] = new Transform3D(Facing * rest.Basis, Facing * rest.Origin);
            _parent[i] = skeleton.GetBoneParent(i);
        }
    }

    private int Find(string name) => _skeleton.FindBone(name);

    private static Basis Turned(Vector3 by) =>
        new Basis(Vector3.Up, Mathf.DegToRad(by.X))
        * new Basis(Vector3.Forward, Mathf.DegToRad(by.Y))
        * new Basis(Vector3.Right, Mathf.DegToRad(by.Z));

    // Rest origin of a joint carried along by the joint it hangs on.
    private Vector3 Carried(int bone)
    {
        int up = _parent[bone];
        return up < 0 ? _rest[bone].Origin : _pose[up].Origin + _turn[up] * (_rest[bone].Origin - _rest[up].Origin);
    }

    private void Set(int bone, Basis turn, Vector3? at = null)
    {
        _turn[bone] = turn;
        _pose[bone] = new Transform3D(turn * _rest[bone].Basis, at ?? Carried(bone));
        _set[bone] = true;
    }

    private void Follow(int bone) => Set(bone, _parent[bone] < 0 ? Basis.Identity : _turn[_parent[bone]]);

    // The turn that takes one direction and one sideways axis onto another pair.
    private static Basis Align(Vector3 from, Vector3 fromSide, Vector3 to, Vector3 toSide)
    {
        static Basis Frame(Vector3 a, Vector3 s)
        {
            a = a.Normalized();
            s = (s - a * s.Dot(a)).Normalized();
            return new Basis(a, s, a.Cross(s));
        }
        return Frame(to, toSide) * Frame(from, fromSide).Transposed();
    }

    /// <summary>
    /// Pose the whole skeleton. <paramref name="time"/> in seconds drives the breathing; <paramref name="how"/> is a
    /// pose of <see cref="ForgeCatalog.Stances"/>, or a way of moving for a character that has none.
    /// </summary>
    public void Apply(float time, string how = "")
    {
        _how = how switch
        {
            "Heavy" or "Planted" => Planted,
            "Quick" or "Coiled" => Poised,
            "Loose" or "Easy" => Easy,
            "Proud" => Proud,
            "Exact" => Exact,
            _ => Assured,
        };
        System.Array.Clear(_set);
        float breath = Mathf.Sin(time * Mathf.Tau / 4.2f),
            sway = Mathf.Sin(time * Mathf.Tau / 8.4f + 1);

        // Bones come parents first; those without a rule of their own follow what they hang on.
        for (int i = 0; i < _rest.Length; i++)
        {
            if (_set[i])
                continue;
            string name = _skeleton.GetBoneName(i);
            switch (name)
            {
                case var _ when name.Split('_')[0] is "leg" or "knee" or "foot" or "toe":
                    break; // on the ground, placed with the legs
                case "spine1":
                    Set(i, Turned(_how.Hips), _rest[i].Origin + _how.Shift + new Vector3(0, .05f * breath, .12f * sway));
                    break;
                case "spine2":
                    Set(i, Turned(_how.Waist));
                    break;
                case "spine3":
                    Set(i, Turned(_how.Ribs - new Vector3(0, .5f * breath, 0)));
                    break;
                case "spine4":
                    Set(i, Turned(_how.Chest - new Vector3(0, .8f * breath, 0)));
                    break;
                case var _ when Formats.Forge.ForgeMesh.PlateHinge(name) is { } hinge:
                    int next = Find(hinge.Next);
                    Set(i, _turn[_parent[i]].Slerp(_turn[next], hinge.Share), _pose[next].Origin);
                    break;
                case "neck":
                    Set(i, Turned(_how.Neck));
                    break;
                case "head":
                    Set(i, Turned(_how.Head + new Vector3(0, .3f * breath, 0)));
                    break;
                case "shoulder_L":
                    Set(i, Turned(new(_how.LeftShoulder.X, 0, _how.LeftShoulder.Y + .5f * breath)));
                    break;
                case "shoulder_R":
                    Set(i, Turned(new(_how.RightShoulder.X, 0, _how.RightShoulder.Y - .5f * breath)));
                    break;
                case "upperarm_L" or "upperarm_R":
                    Arm(name[^1..], breath);
                    break;
                case "upperleg_L":
                    Leg("_L", new(_how.LeftStep.X, 0, -_how.LeftStep.Y), _how.LeftTurn.X, _how.LeftTurn.Y, _how.Heels.X);
                    break;
                case "upperleg_R":
                    Leg("_R", new(_how.RightStep.X, 0, _how.RightStep.Y), -_how.RightTurn.X, -_how.RightTurn.Y, _how.Heels.Y);
                    break;
                default:
                    if (name.StartsWith("Bone", System.StringComparison.Ordinal))
                        Curl(i);
                    else
                        Follow(i);
                    break;
            }
        }
        for (int i = 0; i < _rest.Length; i++)
            if (!_set[i])
                Follow(i);
        foreach (var (bone, before, after) in Halves)
        foreach (string side in new[] { "_L", "_R" })
        {
            int m = Find(bone + side),
                a = Find(before + (before == "spine1" ? "" : side)),
                b = Find(after + side);
            if (m < 0 || a < 0 || b < 0)
                continue;
            var half = new Basis(Quaternion.Identity.Slerp((_turn[a].Transposed() * _turn[b]).GetRotationQuaternion(), .5f));
            Set(m, _turn[a] * half, _pose[b].Origin);
        }
        for (int i = 0; i < _rest.Length; i++)
        {
            if (Formats.Forge.ForgeMesh.Strut(_skeleton.GetBoneName(i)) is not { } strut)
                continue;
            int low = Find(strut.Low), high = Find(strut.High);
            if (low < 0 || high < 0)
                continue;
            Vector3 end = Facing * new Vector3(strut.End.X, strut.End.Z, -strut.End.Y), from = _rest[i].Origin;
            Vector3 at = _pose[low].Origin + _turn[low] * (from - _rest[low].Origin),
                to = _pose[high].Origin + _turn[high] * (end - _rest[high].Origin);
            var swing = new Basis(new Quaternion((_turn[low] * (end - from)).Normalized(), (to - at).Normalized()));
            Set(i, swing * _turn[low], at);
        }
        for (int i = 0; i < _pose.Length; i++)
        {
            int up = _parent[i];
            _skeleton.SetBonePose(i, up < 0 ? _pose[i] : _pose[up].AffineInverse() * _pose[i]);
        }
    }

    private void Arm(string side, float breath)
    {
        int upper = Find("upperarm_" + side),
            fore = Find("forearm_" + side),
            hand = Find("hand_" + side);
        float s = side == "L" ? -1 : 1; // outwards
        Vector3 a = _rest[fore].Origin - _rest[upper].Origin,
            b = _rest[hand].Origin - _rest[fore].Origin;
        // Slightly away from the body so that plates never touch, elbows bent and turned back.
        var (down, reach) = side == "L" ? (_how.LeftUpper, _how.LeftFore) : (_how.RightUpper, _how.RightFore);
        down = new Vector3(down.X, down.Y, s * (down.Z + .012f * breath)).Normalized();
        reach = new Vector3(reach.X, reach.Y, s * reach.Z).Normalized();
        var hinge = new Vector3(0, 0, -s);
        var first = Align(a, new Vector3(1, 0, 0), down, new Vector3(1, 0, s * .15f));
        Set(upper, first);
        var second = Align(b, new Vector3(1, 0, 0), reach, new Vector3(1, .25f, -s * .32f));
        Set(fore, second);
        // In the rest pose the hand hangs 23 degrees inwards of the forearm. A relaxed one is nearly straight, and only
        // swings: a twist would wring the glove's cuff.
        var straight = new Basis(new Quaternion((second * Palm(hand).Ahead).Normalized(), (second * b).Normalized()));
        Set(hand, new Basis(Quaternion.Identity.Slerp(straight.GetRotationQuaternion(), .8f)) * second);
    }

    // knees and toes: where they point, in degrees to the left of straight ahead.
    private void Leg(string side, Vector3 step, float knees, float toes, float heel)
    {
        int thigh = Find("upperleg" + side),
            shin = Find("lowerleg" + side),
            foot = Find("foot" + side),
            toe = Find("toe" + side);
        // Soles rest a little higher in the animations than in the rest pose.
        Vector3 ankle = new(step.X, _rest[foot].Origin.Y + 2.9f, step.Z);
        // The rest pose has its feet turned out already.
        Vector3 rest = _rest[toe].Origin - _rest[foot].Origin;
        var flat = new Basis(Vector3.Up, Mathf.DegToRad(toes) + Mathf.Atan2(rest.Z, rest.X));
        if (heel > 0)
        {
            // The foot tips over its toes, which stay where they are.
            Vector3 ground = ankle + flat * rest;
            Set(toe, flat, ground);
            flat = new Basis((flat * rest with { Y = 0 }).Normalized().Cross(Vector3.Up), -Mathf.DegToRad(heel)) * flat;
            ankle = ground - flat * rest;
        }
        Vector3 hip = Carried(thigh),
            a = _rest[shin].Origin - _rest[thigh].Origin,
            b = _rest[foot].Origin - _rest[shin].Origin,
            span = ankle - hip;
        float la = a.Length(),
            lb = b.Length(),
            far = Mathf.Min(span.Length(), (la + lb) * .998f);
        Vector3 along = span.Normalized(),
            ahead = new Basis(Vector3.Up, Mathf.DegToRad(knees)) * Vector3.Right;
        ahead = (ahead - along * ahead.Dot(along)).Normalized();
        float x = (la * la - lb * lb + far * far) / (2 * far),
            y = Mathf.Sqrt(Mathf.Max(la * la - x * x, 0));
        Vector3 knee = hip + along * x + ahead * y,
            hinge = along.Cross(ahead),
            still = a.Normalized().Cross(Vector3.Right);
        Set(thigh, Align(a, still, knee - hip, hinge));
        Set(shin, Align(b, still, ankle - knee, hinge), knee);
        // The ankle and its toes hang on joints of their own, which the clips drive.
        int hold = _parent[foot];
        if (hold >= 0 && !_set[hold])
            Set(hold, flat, ankle + flat * (_rest[hold].Origin - _rest[foot].Origin));
        Set(foot, flat, ankle);
    }

    // A relaxed hand closes more from the index to the little finger, and its fingers lie side by side. For each: how
    // far it points towards the index finger's side, and the bends of its joints added up from the knuckle, in degrees.
    private static readonly float[,] Relaxed =
    {
        { 1, 16, 44, 58 },
        { 0, 23, 56, 74 },
        { 1, 30, 65, 84 },
        { 1, 36, 74, 95 },
    };

    // The thumb hangs beside the index finger: its bones along the hand, towards the index finger and out of its back.
    private static readonly Vector3[] Thumb = [new(.93f, .14f, -.34f), new(.96f, .02f, -.28f), new(.96f, -.1f, -.26f)];

    private void Curl(int bone)
    {
        int hand = _parent[bone],
            depth = 0;
        while (_skeleton.GetBoneName(hand).StartsWith("Bone", System.StringComparison.Ordinal))
            (hand, depth) = (_parent[hand], depth + 1);
        int digit = Digit(hand, bone, depth);
        if (depth > 2 || digit > 4)
        {
            Follow(bone);
            return;
        }
        var (ahead, across, back) = Palm(hand);
        float grip = _skeleton.GetBoneName(hand).EndsWith("_L", System.StringComparison.Ordinal) ? _how.Grip.X : _how.Grip.Y;
        Vector3 to;
        if (digit == 4)
            to = ahead * Thumb[depth].X + across * Thumb[depth].Y + back * Thumb[depth].Z;
        else
        {
            float side = Mathf.DegToRad(Relaxed[digit, 0]),
                bend = Mathf.DegToRad(Mathf.Min(Relaxed[digit, depth + 1] * grip, 62 + 58 * depth));
            to = (ahead * Mathf.Cos(side) + across * Mathf.Sin(side)) * Mathf.Cos(bend) - back * Mathf.Sin(bend);
        }
        // Phalanges run along their own Y, which is -Z in Godot's axes. They only swing: a twist would show at the knuckles.
        var before = _turn[_parent[bone]];
        var now = (before * -_rest[bone].Basis.Z).Normalized();
        Set(bone, new Basis(new Quaternion(now, (_turn[hand] * to).Normalized())) * before);
    }

    // The resting hand's own axes: from the wrist to the middle knuckles, towards the index finger, and out of its back.
    private (Vector3 Ahead, Vector3 Across, Vector3 Back) Palm(int hand)
    {
        System.Span<Vector3> knuckles = stackalloc Vector3[4];
        int n = 0;
        for (int i = hand + 1; i < _parent.Length && n < 4; i++)
            if (_parent[i] == hand && _skeleton.GetBoneName(i).StartsWith("Bone", System.StringComparison.Ordinal))
                knuckles[n++] = _rest[i].Origin;
        Vector3 ahead = ((knuckles[1] + knuckles[2]) / 2 - _rest[hand].Origin).Normalized(),
            back = ahead.Cross(knuckles[0] - knuckles[3]).Normalized();
        if (_skeleton.GetBoneName(hand).EndsWith("_L", System.StringComparison.Ordinal))
            back = -back;
        var across = knuckles[0] - knuckles[3];
        return (ahead, (across - ahead * across.Dot(ahead)).Normalized(), back);
    }

    // 0 to 3 from the index to the little finger, 4 for the thumb: the order they hang on the hand.
    private int Digit(int hand, int bone, int depth)
    {
        while (depth-- > 0)
            bone = _parent[bone];
        int digit = 0;
        for (int i = hand + 1; i < bone; i++)
            if (_parent[i] == hand && _skeleton.GetBoneName(i).StartsWith("Bone", System.StringComparison.Ordinal))
                digit++;
        return digit;
    }
}
