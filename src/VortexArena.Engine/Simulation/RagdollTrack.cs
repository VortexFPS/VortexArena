using System.Buffers.Binary;
using System.Numerics;
using R = VortexArena.Engine.Simulation.RagdollRig;

namespace VortexArena.Engine.Simulation;

/// <summary>
/// One moment of a ragdoll that the server simulates: where the pelvis is in the world and how each part is turned.
/// The parts' axes mean the same on every player model, so a client that draws another model can still use it.
/// </summary>
internal sealed class RagdollFrame
{
    /// <summary>What a frame takes on the wire.</summary>
    public const int Bytes = 4 + 12 + 1 + 4 * R.Count;

    public float Time;
    /// <summary>The body lies still; it does not go on moving after this.</summary>
    public bool Still;
    public Vector3 Pelvis;
    public readonly Quaternion[] Turns = new Quaternion[R.Count];

    /// <summary>A new array each time, since snapshots hold on to it.</summary>
    public byte[] Write()
    {
        var bytes = new byte[Bytes];
        Span<byte> to = bytes;
        BinaryPrimitives.WriteSingleLittleEndian(to, Time);
        BinaryPrimitives.WriteSingleLittleEndian(to[4..], Pelvis.X);
        BinaryPrimitives.WriteSingleLittleEndian(to[8..], Pelvis.Y);
        BinaryPrimitives.WriteSingleLittleEndian(to[12..], Pelvis.Z);
        to[16] = Still ? (byte)1 : (byte)0;
        for (int i = 0; i < R.Count; i++) BinaryPrimitives.WriteUInt32LittleEndian(to[(17 + 4 * i)..], Pack(Turns[i]));
        return bytes;
    }

    /// <summary>Null for anything that is not a frame.</summary>
    public static RagdollFrame? Read(ReadOnlySpan<byte> from)
    {
        if (from.Length != Bytes) return null;
        var f = new RagdollFrame
        {
            Time = BinaryPrimitives.ReadSingleLittleEndian(from),
            Pelvis = new(BinaryPrimitives.ReadSingleLittleEndian(from[4..]), BinaryPrimitives.ReadSingleLittleEndian(from[8..]),
                BinaryPrimitives.ReadSingleLittleEndian(from[12..])),
            Still = from[16] != 0,
        };
        if (!float.IsFinite(f.Time) || !float.IsFinite(f.Pelvis.X + f.Pelvis.Y + f.Pelvis.Z)) return null;
        for (int i = 0; i < R.Count; i++) f.Turns[i] = Unpack(BinaryPrimitives.ReadUInt32LittleEndian(from[(17 + 4 * i)..]));
        return f;
    }

    private const float Largest = 0.70710678f; // no other component than the biggest can exceed this

    // The three smaller components in ten bits each; the biggest follows from them.
    private static uint Pack(Quaternion q)
    {
        int big = 0;
        for (int i = 1; i < 4; i++)
            if (MathF.Abs(q[i]) > MathF.Abs(q[big])) big = i;
        if (q[big] < 0f) q = -q;
        uint packed = (uint)big;
        for (int i = 0; i < 4; i++)
            if (i != big) packed = packed << 10 | (uint)Math.Clamp((int)MathF.Round((q[i] / Largest * 0.5f + 0.5f) * 1023f), 0, 1023);
        return packed;
    }

    private static Quaternion Unpack(uint packed)
    {
        int big = (int)(packed >> 30);
        Quaternion q = default;
        float rest = 1f;
        for (int i = 3; i >= 0; i--)
        {
            if (i == big) continue;
            float v = ((packed & 1023) / 1023f * 2f - 1f) * Largest;
            packed >>= 10;
            q[i] = v;
            rest -= v * v;
        }
        q[big] = MathF.Sqrt(MathF.Max(0f, rest));
        return Quaternion.Normalize(q);
    }
}

/// <summary>The last few <see cref="RagdollFrame"/>s of one body, for drawing it at any moment in between.</summary>
internal sealed class RagdollTrack
{
    private const int Kept = 8;
    private const float Leap = 250f;
    private const float Ahead = 0.05f; // seconds that a body is let go on when the next frame is late

    private readonly List<RagdollFrame> _frames = new(Kept);
    private byte[]? _seen;

    public bool Empty => _frames.Count == 0;
    /// <summary>When the player died, in server time, unless that is long gone.</summary>
    public float Since => _frames.Count > 0 ? _frames[0].Time : float.PositiveInfinity;

    public void Clear()
    {
        _frames.Clear();
        _seen = null;
    }

    public void Add(byte[]? bytes)
    {
        if (bytes is null || ReferenceEquals(bytes, _seen)) return;
        _seen = bytes;
        if (RagdollFrame.Read(bytes) is not { } frame) return;
        if (_frames.Count > 0 && frame.Time <= _frames[^1].Time)
        {
            if (frame.Time == _frames[^1].Time) return;
            _frames.Clear(); // another match, or a demo that was wound back
        }
        if (_frames.Count == Kept) _frames.RemoveAt(0);
        _frames.Add(frame);
    }

    /// <summary>The body at <paramref name="time"/>. Returns false while nothing is known.</summary>
    public bool Sample(float time, Span<Quaternion> turns, out Vector3 pelvis, out bool still)
    {
        (pelvis, still) = (default, true);
        if (_frames.Count == 0) return false;
        if (float.IsNaN(time)) time = float.PositiveInfinity;
        int next = _frames.Count - 1;
        while (next > 0 && _frames[next - 1].Time >= time) next--;
        RagdollFrame b = _frames[next], a = next > 0 ? _frames[next - 1] : b;
        float span = b.Time - a.Time, t = 1f;
        if (span > 1e-4f)
        {
            float most = b.Still || span > 0.2f ? 1f : 1f + Ahead / span;
            // A body that had come to rest started moving again just before the new frame, not when it lay down.
            float from = a.Still && span > 0.05f ? b.Time - 0.05f : a.Time;
            t = Math.Clamp((time - from) / (b.Time - from), 0f, most);
        }
        if (Vector3.DistanceSquared(a.Pelvis, b.Pelvis) > Leap * Leap) t = t < 0.5f ? 0f : 1f; // through a teleporter
        pelvis = Vector3.Lerp(a.Pelvis, b.Pelvis, t);
        for (int i = 0; i < R.Count; i++) turns[i] = Quaternion.Slerp(a.Turns[i], b.Turns[i], t);
        still = b.Still && t >= 1f;
        return true;
    }
}
