using System.Numerics;
using System.Runtime.CompilerServices;
using VortexArena.Common.Math;
using VortexArena.Formats.Iqm;
using VortexArena.Formats.Sidecars;

namespace VortexArena.Engine.Simulation;

/// <summary>
/// The measurements of one player model's legs, read once from its rest pose, its idle clips and its boots, and
/// shared by every player wearing it. <see cref="PlayerGait"/> plans steps with them and
/// <see cref="PlayerSkeleton"/> uses them to turn a planned footprint into joint rotations.
/// <para>Model space is X forward, Y left, Z up, with the floor <see cref="FeetBelowOrigin"/> under the origin.
/// The stock rest pose faces somewhere else, so everything here is turned to face forward. Bone numbers are
/// one-based, like PlayerSkeleton.</para>
/// </summary>
public sealed class PlayerLegRig
{
    /// <summary>How far below the entity origin a player's soles are.</summary>
    public const float FeetBelowOrigin = 24f;

    /// <summary>Where a boot stands in a still pose: ground position, and heading and pitch in radians.</summary>
    internal readonly record struct Stand(Vector2 At, float Yaw, float Pitch);

    /// <summary>
    /// One leg. Heel, Ball, Ankle and ToeJoint are points of the boot, measured from the spot on the sole right under the
    /// foot bone, X toward the toes. The <c>*Turn</c> matrices take a limb's direction frame to its bone's axes.
    /// </summary>
    internal readonly record struct Leg(int Thigh, int Shin, int Control, int Foot, int Toe, float Side,
        float ThighLength, float ShinLength, float Sole, Vector3 Heel, Vector3 Ball, Vector3 Ankle, Vector3 ToeJoint,
        BoneMatrix ThighTurn, BoneMatrix ShinTurn, BoneMatrix FootTurn, BoneMatrix ToeTurn, Stand Idle, Stand Duck)
    {
        public float Length => ThighLength + ShinLength;
    }

    internal int Pelvis { get; private init; }
    internal Leg Left { get; private init; }
    internal Leg Right { get; private init; }
    /// <summary>Pelvis axes of a body standing square, facing forward.</summary>
    internal BoneMatrix PelvisTurn { get; private init; }
    /// <summary>Sideways distance from the middle of the pelvis to a hip.</summary>
    internal float HipWidth { get; private init; }
    /// <summary>Height of the hips above the soles on straight legs.</summary>
    internal float HipHeight { get; private init; }
    /// <summary>How far to turn the standing clip's hips, left of where it has them, to half face forward.</summary>
    internal float IdleOpen { get; private init; }
    /// <summary>Turns the stock rest pose to face forward.</summary>
    internal BoneMatrix RestTurn { get; private init; }
    internal float DuckHipHeight { get; private init; }
    internal float DuckPelvisX { get; private init; }
    /// <summary>Leg size against the stock 35 unit leg. Speeds and step sizes scale with it.</summary>
    internal float Scale => HipHeight / 35f;

    private static readonly ConditionalWeakTable<IqmData, PlayerLegRig?> Cache = new();

    /// <summary>The rig of <paramref name="iqm"/>, or null when it is not built like the stock player models.</summary>
    internal static PlayerLegRig? For(IqmData iqm, FrameGroup idle, FrameGroup duckIdle, FrameGroup duckWalk)
    {
        lock (Cache)
        {
            if (!Cache.TryGetValue(iqm, out PlayerLegRig? rig))
                Cache.Add(iqm, rig = Measure(iqm, idle, duckIdle, duckWalk));
            return rig;
        }
    }

    /// <summary>
    /// The frame of a limb pointing along <paramref name="along"/> whose joint hinges about <paramref name="left"/>:
    /// forward is the side the knee bends toward, up runs back along the limb.
    /// </summary>
    internal static BoneMatrix Limb(Vector3 along, Vector3 left)
    {
        Vector3 up = -Vector3.Normalize(along);
        Vector3 fwd = Vector3.Cross(left, up);
        fwd = fwd.LengthSquared() > 1e-8f ? Vector3.Normalize(fwd) : Vector3.UnitX;
        return new(fwd, Vector3.Cross(up, fwd), up, Vector3.Zero);
    }

    private static PlayerLegRig? Measure(IqmData iqm, FrameGroup idle, FrameGroup duckIdle, FrameGroup duckWalk)
    {
        IqmJoint[] joints = iqm.Joints;
        int Find(string name) => Array.FindIndex(joints, j => j.Name == name);
        int Parent(int bone) => bone >= 0 ? joints[bone].Parent : -1;
        int pelvis = Find("spine1");
        if (pelvis < 0) return null;
        foreach (string side in new[] { "_L", "_R" })
        {
            int thigh = Find("upperleg" + side), shin = Find("lowerleg" + side), foot = Find("foot" + side);
            int hip = Find("hip" + side), control = Find("leg" + side), toe = Find("toe" + side);
            if (thigh < 0 || shin < 0 || foot < 0 || hip < 0 || control < 0 || toe < 0
                || Parent(shin) != thigh || Parent(thigh) != hip || Parent(hip) != pelvis
                || Parent(toe) != control || Parent(foot) != control || Parent(control) != Parent(pelvis))
                return null;
        }

        var model = new IqmSkeletalModel(iqm);
        BoneMatrix Rest(int bone)
        {
            BoneMatrix m = model.BindRelative(bone);
            for (int p = Parent(bone); p >= 0; p = Parent(p)) m = BoneMatrix.Concat(model.BindRelative(p), m);
            return m;
        }
        BoneMatrix Posed(int frame, int bone)
        {
            BoneMatrix m = model.FrameRelative(frame, bone);
            for (int p = Parent(bone); p >= 0; p = Parent(p)) m = BoneMatrix.Concat(model.FrameRelative(frame, p), m);
            return m;
        }

        // Face the rest pose forward. One boot may be splayed, but the pair points the way the body does.
        Vector3 facing = Rest(Find("toe_L")).Origin - Rest(Find("foot_L")).Origin
            + Rest(Find("toe_R")).Origin - Rest(Find("foot_R")).Origin;
        if (new Vector2(facing.X, facing.Y).Length() < 1f) return null;
        BoneMatrix turn = Yaw(-MathF.Atan2(facing.Y, facing.X));
        BoneMatrix Facing(int bone) => BoneMatrix.Concat(turn, Rest(bone));

        Vector3 leftHip = Facing(Find("upperleg_L")).Origin, rightHip = Facing(Find("upperleg_R")).Origin;
        float width = 0.5f * (leftHip.Y - rightHip.Y);
        if (width <= 0.1f) return null;

        Leg? Side(string name, float side)
        {
            int thigh = Find("upperleg" + name), shin = Find("lowerleg" + name), foot = Find("foot" + name);
            int toe = Find("toe" + name);
            BoneMatrix thighAt = Facing(thigh), shinAt = Facing(shin), footAt = Facing(foot), toeAt = Facing(toe);
            Vector3 point = toeAt.Origin - footAt.Origin;
            float splay = MathF.Atan2(point.Y, point.X);
            BoneMatrix toBoot = Yaw(-splay);

            // The boot from its own vertices: sole height, heel, and the crease where the shin's skin takes over.
            float sole = float.PositiveInfinity, top = float.NegativeInfinity, cuff = float.PositiveInfinity;
            float heel = 0f, tip = 0f;
            for (int v = 0; v < iqm.Positions.Length; v++)
            {
                int bone = Heaviest(iqm, v);
                if (bone != foot && bone != toe && bone != shin) continue;
                Vector3 p = turn.Transform(iqm.Positions[v]);
                if (bone == shin) { cuff = MathF.Min(cuff, p.Z); continue; }
                sole = MathF.Min(sole, p.Z);
                if (bone == foot) top = MathF.Max(top, p.Z);
                float along = toBoot.Rotate(p - footAt.Origin).X;
                heel = MathF.Min(heel, along);
                tip = MathF.Max(tip, along);
            }
            float height = Vector3.Distance(thighAt.Origin, footAt.Origin);
            if (!float.IsFinite(sole) || footAt.Origin.Z - sole > 0.2f * height) sole = footAt.Origin.Z - 0.03f * height;
            float crease = float.IsFinite(top) && float.IsFinite(cuff) ? 0.5f * (top + cuff) - sole : 0.14f * height;
            crease = Math.Clamp(crease, 0.09f * height, 0.17f * height);

            // The shin bone runs to the sole, not to the ankle. Stop it at the crease.
            Vector3 down = footAt.Origin - shinAt.Origin;
            if (down.Z > -1f) return null;
            float t = Math.Clamp((sole + crease - shinAt.Origin.Z) / down.Z, 0.4f, 1f);
            Vector3 ankle = shinAt.Origin + down * t;
            Vector3 under = footAt.Origin with { Z = sole };
            float ball = Math.Clamp(toBoot.Rotate(point).X, 0.3f * MathF.Max(tip, 1f), MathF.Max(tip, 1f));

            Vector3 thighDown = shinAt.Origin - thighAt.Origin, shinDown = ankle - shinAt.Origin;
            static BoneMatrix From(in BoneMatrix frame, in BoneMatrix bone)
            {
                BoneMatrix m = BoneMatrix.Concat(frame.InverseOrthonormal(), bone.ToRigid());
                return new(m.Fwd, m.Left, m.Up, Vector3.Zero);
            }
            BoneMatrix footTurn = From(Yaw(splay), footAt);
            Stand StandAt(FrameGroup clip)
            {
                int frame = Math.Clamp(clip.FirstFrame, 0, Math.Max(0, iqm.Frames.Length - 1));
                if (iqm.Frames.Length == 0) return new(new(0, side * width * 1.3f), 0, 0);
                BoneMatrix at = Posed(frame, foot);
                BoneMatrix aim = BoneMatrix.Concat(at.ToRigid(), footTurn.InverseOrthonormal());
                float pitch = MathF.Asin(Math.Clamp(aim.Fwd.Z, -1f, 1f));
                return new(new(at.Origin.X, at.Origin.Y), MathF.Atan2(aim.Fwd.Y, aim.Fwd.X), pitch < -0.12f ? pitch : 0f);
            }
            return new Leg(thigh + 1, shin + 1, Find("leg" + name) + 1, foot + 1, toe + 1, side,
                thighDown.Length(), shinDown.Length(), footAt.Origin.Z - sole,
                new(heel, 0, 0), new(ball, 0, 0), toBoot.Rotate(ankle - under), toBoot.Rotate(toeAt.Origin - under),
                From(Limb(thighDown, Vector3.UnitY), thighAt), From(Limb(shinDown, Vector3.UnitY), shinAt),
                footTurn, From(Yaw(splay), toeAt), StandAt(idle), StandAt(duckIdle));
        }
        if (Side("_L", 1f) is not { } left || Side("_R", -1f) is not { } right) return null;

        float hipHeight = 0.5f * (leftHip.Z + rightHip.Z)
            - 0.5f * (Facing(left.Foot - 1).Origin.Z - left.Sole + Facing(right.Foot - 1).Origin.Z - right.Sole);
        if (hipHeight < 8f) return null;
        Vector3 duck = default;
        int frames = 0;
        for (int i = 0; i < duckWalk.FrameCount && duckWalk.FirstFrame + i < iqm.Frames.Length; i++, frames++)
            duck += Posed(duckWalk.FirstFrame + i, pelvis).Origin;
        duck = frames > 0 ? duck / frames : new(0, 0, 0.6f * hipHeight - FeetBelowOrigin);
        BoneMatrix square = Facing(pelvis).ToRigid();
        // Stand the way a shooter does: one boot ahead, the other back and turned out, the hips half open.
        float open = 0f;
        if (iqm.Frames.Length > 0)
        {
            BoneMatrix stand = Posed(Math.Clamp(idle.FirstFrame, 0, iqm.Frames.Length - 1), pelvis);
            Vector3 ahead = BoneMatrix.Concat(stand.ToRigid(), square.InverseOrthonormal()).Fwd;
            open = Math.Clamp(-0.40f - MathF.Atan2(ahead.Y, ahead.X), -1.2f, 1.2f);
            Vector2 middle = new(stand.Origin.X, stand.Origin.Y);
            float spread = 0.17f * hipHeight;
            left = left with { Idle = new(middle + new Vector2(spread, width * 1.15f), -0.08f, 0f) };
            right = right with { Idle = new(middle + new Vector2(-spread, -width * 1.35f), -0.70f, 0f) };
        }
        return new PlayerLegRig
        {
            Pelvis = pelvis + 1, Left = left, Right = right, HipWidth = width, HipHeight = hipHeight,
            PelvisTurn = new(square.Fwd, square.Left, square.Up, Vector3.Zero),
            IdleOpen = open, RestTurn = turn,
            DuckHipHeight = Math.Clamp(duck.Z + FeetBelowOrigin, 0.45f * hipHeight, 0.8f * hipHeight),
            DuckPelvisX = Math.Clamp(duck.X, -0.25f * hipHeight, 0f),
        };
    }

    internal static int Heaviest(IqmData iqm, int vertex)
    {
        if (iqm.BlendIndexes is not { } bones || iqm.BlendWeights is not { } weights) return -1;
        int at = vertex * 4, best = 0;
        if (at + 4 > bones.Length || at + 4 > weights.Length) return -1;
        for (int k = 1; k < 4; k++)
            if (weights[at + k] > weights[at + best]) best = k;
        return bones[at + best];
    }

    internal static BoneMatrix Yaw(float radians)
    {
        var (s, c) = MathF.SinCos(radians);
        return new(new(c, s, 0), new(-s, c, 0), Vector3.UnitZ, Vector3.Zero);
    }

    /// <summary>Turn about the left axis; positive lifts the front.</summary>
    internal static BoneMatrix Pitch(float radians)
    {
        var (s, c) = MathF.SinCos(radians);
        return new(new(c, 0, s), Vector3.UnitY, new(-s, 0, c), Vector3.Zero);
    }

    /// <summary>Turn about the forward axis; positive lifts the left side.</summary>
    internal static BoneMatrix Roll(float radians)
    {
        var (s, c) = MathF.SinCos(radians);
        return new(Vector3.UnitX, new(0, c, s), new(0, -s, c), Vector3.Zero);
    }
}
