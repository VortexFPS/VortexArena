using System.Numerics;
using VortexArena.Common.Gameplay;

namespace VortexArena.Net;

/// <summary>Optional tail on the length-framed native Arc line. Old readers keep the endpoints.
/// Interior points are signed offsets from the chord with a shared power-of-two scale per section.</summary>
public static class ArcPathWire
{
    public const int Flag = 1 << 6;
    public static int Size(ArcPath path) => 6 + 3 * (path.Points.Length - 2);

    public static void Write(BitWriter writer, ArcPath path)
    {
        Vector3[] points = path.Points;
        int n = points.Length - 1;
        if (n is < 1 or > ArcMotion.MaxSegments)
            throw new ArgumentOutOfRangeException(nameof(path), "Invalid Arc segment count.");
        Span<Vector3> offsets = stackalloc Vector3[ArcMotion.MaxSegments];
        float max = 0;
        for (int i = 1; i < n; i++)
        {
            Vector3 delta = points[i] - Vector3.Lerp(points[0], points[n], (float)i / n);
            offsets[i] = delta;
            Vector3 d = Vector3.Abs(delta);
            max = MathF.Max(max, MathF.Max(d.X, MathF.Max(d.Y, d.Z)));
        }
        int exponent = 0;
        while (exponent < 15 && max > 127 * (1 << exponent) / 32f) exponent++;
        float scale = 32f / (1 << exponent);
        writer.WriteUShort(path.Shooter);
        writer.WriteByte(path.Slot);
        writer.WriteByte(path.Section);
        writer.WriteByte(n);
        writer.WriteByte(exponent);
        for (int i = 1; i < n; i++)
        {
            Vector3 d = offsets[i] * scale;
            writer.WriteSByte((int)MathF.Round(d.X));
            writer.WriteSByte((int)MathF.Round(d.Y));
            writer.WriteSByte((int)MathF.Round(d.Z));
        }
    }

    public static ArcPath? Read(ref BitReader reader, Vector3 from, Vector3 to)
    {
        int shooter = reader.ReadUShort(), slot = reader.ReadByte(), section = reader.ReadByte();
        int n = reader.ReadByte(), exponent = reader.ReadByte();
        if (reader.BadRead || n is < 1 or > ArcMotion.MaxSegments || exponent > 15 ||
            reader.Remaining != (n - 1) * 3 || !float.IsFinite(from.LengthSquared() + to.LengthSquared()))
            return null;
        float step = (1 << exponent) / 32f;
        var points = new Vector3[n + 1];
        points[0] = from;
        points[n] = to;
        for (int i = 1; i < n; i++)
        {
            Vector3 delta = new(reader.ReadSByte(), reader.ReadSByte(), reader.ReadSByte());
            points[i] = Vector3.Lerp(from, to, (float)i / n) + delta * step;
        }
        return new ArcPath(shooter, slot, section, points);
    }
}
