using VortexArena.Common.Physics;

namespace VortexArena.Net;

/// <summary>Optional owner-only snapshot tail after the entity delta. Older snapshots and
/// idle players have no tail. Prediction must replay from the acknowledged grab, never
/// from whatever progress was left on the carrier by the last replay.</summary>
public static class LedgeMotionWire
{
    public static void Write(BitWriter writer, in LedgeMotion motion)
    {
        if (motion.Climbing)
        {
            writer.WriteByte(2);
            writer.WriteVector(motion.Start, NetPrecision.Float);
            writer.WriteVector(motion.Inward, NetPrecision.Float);
            writer.WriteFloat(motion.Rise);
            writer.WriteFloat(motion.Progress);
            writer.WriteFloat(motion.Idle);
        }
        else if (motion.JumpTime > 0f)
        {
            writer.WriteByte(1);
            writer.WriteFloat(motion.JumpTime);
        }
    }

    public static LedgeMotion Read(ref BitReader reader)
    {
        if (!reader.CanRead) return default;
        int kind = reader.ReadByte();
        if (kind == 1 && reader.Remaining >= 4)
        {
            float seconds = reader.ReadFloat();
            return seconds is > 0f and <= 0.65f ? new LedgeMotion { JumpTime = seconds } : default;
        }
        if (kind != 2 || reader.Remaining < 36) return default;
        var grip = new LedgeMotion
        {
            Start = reader.ReadVector(NetPrecision.Float),
            Inward = reader.ReadVector(NetPrecision.Float),
            Rise = reader.ReadFloat(),
            Progress = reader.ReadFloat(),
            Idle = reader.ReadFloat(),
        };
        return grip.Rise is > 0f and <= 72.04f && grip.Progress is >= 0f and < 1f
            && grip.Idle is >= 0f and < 0.1f && grip.Inward.Z == 0f
            && grip.Inward.LengthSquared() is > 0.999f and < 1.001f
            && float.IsFinite(grip.Start.LengthSquared()) ? grip : default;
    }
}
