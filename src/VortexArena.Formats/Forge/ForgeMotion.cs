using System.Buffers.Binary;
using System.Numerics;
using VortexArena.Formats.Iqm;
using VortexArena.Formats.Sidecars;

namespace VortexArena.Formats.Forge;

/// <summary>Secondary motion on the upper body only. Feet, controls and weapon hierarchy stay on
/// their authored tracks, so procedural foot placement still sees the original contact intervals.</summary>
internal static class ForgeMotion
{
    public static IqmFrame[] Style(IqmData rig, List<FrameGroup> groups, string moves)
    {
        if (moves is not ("Quick" or "Heavy" or "Loose"))
            return rig.Frames;
        var frames = (IqmFrame[])rig.Frames.Clone();
        int torso = Array.FindIndex(rig.Joints, j => j.Name == "spine4");
        int head = Array.FindIndex(rig.Joints, j => j.Name == "head");
        foreach (int index in new[] { 6, 7, 12 })
        {
            var g = groups[index];
            for (int i = 0; i < g.FrameCount; i++)
            {
                int frame = g.FirstFrame + i;
                var bones = (IqmBonePose[])rig.Frames[frame].Bones.Clone();
                float phase = MathF.Tau * i / (g.FrameCount - 1);
                float breath = MathF.Sin(phase);
                float beat = MathF.Sin(phase * 2);
                float envelope = .5f - .5f * MathF.Cos(phase);
                bool taunt = index == 12;
                (float nod, float turn, float lean) = moves switch
                {
                    "Quick" => (
                        beat * .024f,
                        breath * (taunt ? .31f : .082f),
                        taunt ? beat * .116f : beat * .015f
                    ),
                    "Heavy" => (
                        envelope * (taunt ? .21f : .075f),
                        breath * .026f,
                        breath * (taunt ? .12f : .026f)
                    ),
                    _ => (
                        breath * .044f,
                        beat * (taunt ? .24f : .068f),
                        breath * (taunt ? .17f : .038f)
                    ),
                };
                void Rotate(int joint, Quaternion delta)
                {
                    var b = bones[joint];
                    bones[joint] = b with { Rotate = Quaternion.Normalize(b.Rotate * delta) };
                }
                Rotate(torso, Quaternion.CreateFromYawPitchRoll(turn * .35f, nod * .65f, lean));
                Rotate(head, Quaternion.CreateFromYawPitchRoll(turn, nod, -lean * .5f));
                frames[frame] = new IqmFrame { Bones = bones };
            }
        }
        return frames;
    }

    // Patch only the modified quaternions, inside their existing IQM channel ranges.
    // Preserve every byte in all other clips, including the measured gait and grips.
    public static byte[] Encode(
        ReadOnlySpan<byte> original,
        int stride,
        IqmData mesh,
        IqmData donor
    )
    {
        byte[] result = original.ToArray();
        if (ReferenceEquals(mesh.Frames, donor.Frames))
            return result;
        int start = 0;
        for (int j = 0; j < mesh.Poses.Length; j++)
        {
            var pose = mesh.Poses[j];
            if (mesh.Joints[j].Name is "spine4" or "head")
            {
                for (int f = 0; f < mesh.Frames.Length; f++)
                {
                    if (ReferenceEquals(mesh.Frames[f], donor.Frames[f]))
                        continue;
                    var q = mesh.Frames[f].Bones[j].Rotate;
                    int offset = stride * f + start + BitOperations.PopCount(pose.ChannelMask & 7);
                    for (int i = 3; i <= 6; i++)
                    {
                        if ((pose.ChannelMask & (1u << i)) == 0)
                            continue;
                        float value = i switch
                        {
                            3 => q.X,
                            4 => q.Y,
                            5 => q.Z,
                            _ => q.W,
                        };
                        float encoded = (value - pose.ChannelOffset[i]) / pose.ChannelScale[i];
                        BinaryPrimitives.WriteUInt16LittleEndian(
                            result.AsSpan(2 * offset++),
                            (ushort)Math.Clamp(MathF.Round(encoded), 0, 65535)
                        );
                    }
                }
            }
            start += BitOperations.PopCount(pose.ChannelMask);
        }
        return result;
    }
}
