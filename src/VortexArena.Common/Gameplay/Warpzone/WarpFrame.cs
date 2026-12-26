using System.Numerics;
using VortexArena.Common.Math;

namespace VortexArena.Common.Gameplay;

/// <summary>Rotation from the original input coordinate system into the current room.
/// Commands stay in the original frame forever. Replaying from either side of an
/// acknowledgement derives the same aim without modifying the retransmission ring.</summary>
/// <remarks>The serial changes even for a straight-through portal. This lets the
/// camera reset stair smoothing when only the elevation changes.</remarks>
public readonly record struct WarpFrame(Quaternion Rotation, byte Serial = 0)
{
    private Quaternion Basis => Rotation == default ? Quaternion.Identity : Rotation;

    public WarpFrame Cross(in WarpzoneTransform t)
    {
        Vector3 x = t.Rotate(Vector3.UnitX), y = t.Rotate(Vector3.UnitY), z = t.Rotate(Vector3.UnitZ);
        var matrix = new Matrix4x4(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, 0, 0, 0, 1);
        var q = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(matrix) * Basis);
        if (q.X * q.X + q.Y * q.Y + q.Z * q.Z < 1e-12f) q = default;
        return new(q, unchecked((byte)(Serial + 1)));
    }

    public Vector3 ToRoom(Vector3 command) => ConvertFrom(default, command);
    public Vector3 ToCommand(Vector3 view) => default(WarpFrame).ConvertFrom(this, view);

    public Vector3 ConvertFrom(WarpFrame previous, Vector3 view)
    {
        if (Rotation == previous.Rotation) return view;
        var change = Basis * Quaternion.Conjugate(previous.Basis);
        QMath.AngleVectors(view, out var fwd, out _, out var up);
        return QMath.AnglesTransformNormalize(QMath.FixedVecToAngles2(
            Vector3.Transform(fwd, change), Vector3.Transform(up, change)));
    }
}
