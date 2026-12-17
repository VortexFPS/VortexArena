using System.Numerics;
using VortexArena.Common.Gameplay;

namespace VortexArena.Net;

public static class WarpFrameWire
{
    public static void Write(BitWriter writer, WarpFrame frame)
    {
        writer.WriteByte(frame.Serial);
        writer.WriteBool(frame.Rotation != default);
        if (frame.Rotation == default) return;
        Quaternion q = frame.Rotation;
        writer.WriteFloat(q.X);
        writer.WriteFloat(q.Y);
        writer.WriteFloat(q.Z);
        writer.WriteFloat(q.W);
    }

    public static WarpFrame Read(ref BitReader reader)
    {
        byte serial = (byte)reader.ReadByte();
        if (!reader.ReadBool()) return new(default, serial);
        var q = new Quaternion(reader.ReadFloat(), reader.ReadFloat(), reader.ReadFloat(), reader.ReadFloat());
        return q.LengthSquared() is > 0.999f and < 1.001f ? new(q, serial) : default;
    }
}
