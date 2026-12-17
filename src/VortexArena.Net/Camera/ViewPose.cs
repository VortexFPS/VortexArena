// Camera core (T77) — the pose type every camera director produces.
//
// Design note. A pose is QUAKE space: origin in map units (X forward, Y left, Z up) and VIEW angles
// (pitch, yaw, roll) in degrees with positive pitch looking DOWN — the same convention as
// FirstPersonView.ViewState.ViewAnglesQuake, `viewpos`, `--observe` and the cinematic spec's keyframes
// (planning/specs/cinematic-playback-scripts.md §3). Directors never see a Godot type: the axis swap to Godot
// happens exactly once, in the host (game/client/CameraDirectorHost.cs), through GetGodotBasis/FromGodot below.
// That keeps every director — the refactored spectator modes, camera paths (T75), the action camera (T79),
// the legacy .dem override (T81) and a future WASM mod camera — headless-testable and bit-deterministic.
//
// Orientation is blended as a quaternion (slerp), never as Euler angles: an Euler lerp from yaw 350 to yaw 10
// sweeps the long way round, and near ±90 pitch it wobbles (cinematic spec §4 "slerp, not Euler-lerp").
using System;
using System.Numerics;
using VortexArena.Common.Math;

namespace VortexArena.Net.Camera;

/// <summary>
/// [T77] One camera pose in Quake space: where the eye is, where it looks, and (optionally) its field of view.
/// Immutable so a director can hand the same value to the host, a blend and a test without aliasing surprises.
/// </summary>
public readonly struct ViewPose : IEquatable<ViewPose>
{
    /// <summary>Eye position, Quake map units.</summary>
    public readonly Vector3 Origin;

    /// <summary>View angles (pitch, yaw, roll) in degrees; positive pitch looks DOWN (makevectors convention).</summary>
    public readonly Vector3 Angles;

    /// <summary>
    /// Horizontal field of view at the 4:3 reference, in degrees — the unit of the <c>fov</c> cvar, so a script
    /// keyframe and the player's setting mean the same thing. <c>0</c> (or less) means "no opinion: use the
    /// viewer's own fov", which is what the interactive spectator modes want; the host resolves it.
    /// </summary>
    public readonly float Fov;

    public ViewPose(Vector3 origin, Vector3 angles, float fov = 0f)
    {
        Origin = origin;
        Angles = angles;
        Fov = fov;
    }

    /// <summary>True when this pose carries its own fov (see <see cref="Fov"/>).</summary>
    public bool HasFov => Fov > 0f;

    public ViewPose WithOrigin(Vector3 origin) => new(origin, Angles, Fov);
    public ViewPose WithAngles(Vector3 angles) => new(Origin, angles, Fov);
    public ViewPose WithFov(float fov) => new(Origin, Angles, fov);

    /// <summary>The view's forward unit vector (QC <c>v_forward</c> after <c>makevectors(angles)</c>).</summary>
    public Vector3 Forward => QMath.Forward(Angles);

    /// <summary>QC <c>makevectors</c> on this pose's angles.</summary>
    public void GetAxes(out Vector3 forward, out Vector3 right, out Vector3 up)
        => QMath.AngleVectors(Angles, out forward, out right, out up);

    // ---------------------------------------------------------------------------------------------------
    //  Rotation as a quaternion (Quake space): local +X forward, +Y left, +Z up → world.
    // ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// The pose's orientation as a Quake-space rotation: it maps the local axes (+X forward, +Y left, +Z up) to
    /// the world view vectors. Built from <see cref="QMath.AngleVectors"/>, so it agrees with aiming and with
    /// FirstPersonView's camera basis by construction.
    /// </summary>
    public Quaternion ToRotation()
    {
        QMath.AngleVectors(Angles, out Vector3 f, out Vector3 r, out Vector3 u);
        // System.Numerics uses row vectors (v * M): row i is the image of local axis i.
        var m = new Matrix4x4(
            f.X, f.Y, f.Z, 0f,
            -r.X, -r.Y, -r.Z, 0f,
            u.X, u.Y, u.Z, 0f,
            0f, 0f, 0f, 1f);
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(m));
    }

    /// <summary>The inverse of <see cref="ToRotation"/>: view angles (each folded into (-180, 180]).</summary>
    public static Vector3 AnglesFromRotation(Quaternion q)
    {
        Vector3 f = Vector3.Transform(Vector3.UnitX, q);
        Vector3 u = Vector3.Transform(Vector3.UnitZ, q);
        return AnglesFromForwardUp(f, u);
    }

    /// <summary>
    /// View angles for a forward + up pair (makevectors-consistent, i.e. <see cref="QMath.FixedVecToAngles2"/>),
    /// each folded into (-180, 180] so a pose 5° below level reads pitch 5, not 365 or -355.
    /// </summary>
    public static Vector3 AnglesFromForwardUp(Vector3 forward, Vector3 up)
    {
        Vector3 a = QMath.FixedVecToAngles2(forward, up);
        return new Vector3(Wrap180(a.X), Wrap180(a.Y), Wrap180(a.Z));
    }

    /// <summary>A pose at <paramref name="from"/> aimed at <paramref name="target"/> (roll 0).</summary>
    public static ViewPose LookAt(Vector3 from, Vector3 target, float fov = 0f)
    {
        Vector3 d = target - from;
        if (d.LengthSquared() < 1e-12f)
            return new ViewPose(from, Vector3.Zero, fov);
        Vector3 a = QMath.FixedVecToAngles(d);
        return new ViewPose(from, new Vector3(Wrap180(a.X), Wrap180(a.Y), 0f), fov);
    }

    // ---------------------------------------------------------------------------------------------------
    //  Blending
    // ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// Cross-fade two poses: lerp the origin, slerp the orientation (shortest arc), lerp the fov. A side with no
    /// fov borrows the other's so a blend from a default-fov mode into a scripted fov eases instead of popping;
    /// when neither has one the result has none. <paramref name="t"/> is clamped to [0, 1].
    /// </summary>
    public static ViewPose Blend(in ViewPose a, in ViewPose b, float t)
    {
        if (!(t > 0f)) return a;   // also catches NaN
        if (t >= 1f) return b;
        Vector3 origin = Vector3.Lerp(a.Origin, b.Origin, t);
        Quaternion q = Quaternion.Slerp(a.ToRotation(), b.ToRotation(), t);
        float fov = 0f;
        if (a.HasFov || b.HasFov)
        {
            float fa = a.HasFov ? a.Fov : b.Fov;
            float fb = b.HasFov ? b.Fov : a.Fov;
            fov = fa + (fb - fa) * t;
        }
        return new ViewPose(origin, AnglesFromRotation(q), fov);
    }

    /// <summary>Hermite smoothstep (3t² − 2t³) on a clamped t — the default ease of a host Blend transition.</summary>
    public static float SmoothStep(float t)
    {
        if (!(t > 0f)) return 0f;
        if (t >= 1f) return 1f;
        return t * t * (3f - 2f * t);
    }

    // ---------------------------------------------------------------------------------------------------
    //  The Godot boundary (numerics only — the host wraps these in Godot.Vector3/Basis)
    // ---------------------------------------------------------------------------------------------------

    /// <summary>Quake (X fwd, Y left, Z up) → Godot (X right, Y up, Z back): <c>(q.X, q.Z, -q.Y)</c>.
    /// The same map as game/Coords.cs, restated here so the camera core stays Godot-free.</summary>
    public static Vector3 QuakeToGodot(Vector3 q) => new(q.X, q.Z, -q.Y);

    /// <summary>Godot → Quake: <c>(g.X, -g.Z, g.Y)</c>, the exact inverse of <see cref="QuakeToGodot"/>.</summary>
    public static Vector3 GodotToQuake(Vector3 g) => new(g.X, -g.Z, g.Y);

    /// <summary>The origin in Godot axes.</summary>
    public Vector3 GodotOrigin => QuakeToGodot(Origin);

    /// <summary>
    /// The Godot camera basis COLUMNS for this pose: <c>(right, up, -forward)</c> converted axis by axis — the
    /// same construction FirstPersonView uses (a Godot camera looks down its local −Z). Never build a camera
    /// from Quake angles through a Godot Euler: the pitch sign and the Euler order both differ.
    /// </summary>
    public void GetGodotBasis(out Vector3 x, out Vector3 y, out Vector3 z)
    {
        QMath.AngleVectors(Angles, out Vector3 f, out Vector3 r, out Vector3 u);
        x = QuakeToGodot(r);
        y = QuakeToGodot(u);
        z = -QuakeToGodot(f);
    }

    /// <summary>
    /// Read a pose back from a Godot camera transform (origin + basis columns). Derived from the basis, not from
    /// stored angles, so it reports what was actually drawn (the same rule as NetGame.CameraQuakeAngles).
    /// </summary>
    public static ViewPose FromGodot(Vector3 godotOrigin, Vector3 basisX, Vector3 basisY, Vector3 basisZ,
        float fov = 0f)
    {
        _ = basisX; // right is implied by forward × up; accepted so callers can pass a whole basis unchanged
        Vector3 forward = GodotToQuake(-basisZ);
        Vector3 up = GodotToQuake(basisY);
        return new ViewPose(GodotToQuake(godotOrigin), AnglesFromForwardUp(forward, up), fov);
    }

    /// <summary>
    /// Godot's vertical <c>Camera3D.Fov</c> for a horizontal 4:3 Quake fov — QC <c>frustumy = tan(fov/2) * 0.75 *
    /// zoom</c>, the same formula as FirstPersonView.ComputeVerticalFov (kept in step; a test pins them).
    /// </summary>
    public static float VerticalFov(float horizontalFov43, float zoom = 1f)
    {
        float frustumY = MathF.Tan(horizontalFov43 * (MathF.PI / 180f) * 0.5f) * 0.75f * zoom;
        return MathF.Atan(frustumY) * 2f * (180f / MathF.PI);
    }

    /// <summary>The inverse of <see cref="VerticalFov"/> (zoom 1): a Godot vertical fov back to the 4:3 cvar unit.</summary>
    public static float HorizontalFov43(float verticalFov)
    {
        float frustumY = MathF.Tan(verticalFov * (MathF.PI / 180f) * 0.5f) / 0.75f;
        return MathF.Atan(frustumY) * 2f * (180f / MathF.PI);
    }

    /// <summary>Fold an angle in degrees into (-180, 180].</summary>
    public static float Wrap180(float deg)
    {
        deg %= 360f;
        if (deg > 180f) deg -= 360f;
        else if (deg <= -180f) deg += 360f;
        return deg;
    }

    public bool Equals(ViewPose other) => Origin == other.Origin && Angles == other.Angles && Fov == other.Fov;
    public override bool Equals(object? obj) => obj is ViewPose p && Equals(p);
    public override int GetHashCode() => HashCode.Combine(Origin, Angles, Fov);
    public static bool operator ==(ViewPose a, ViewPose b) => a.Equals(b);
    public static bool operator !=(ViewPose a, ViewPose b) => !a.Equals(b);
    public override string ToString()
        => $"({Origin.X:0.#} {Origin.Y:0.#} {Origin.Z:0.#}) pitch {Angles.X:0.#} yaw {Angles.Y:0.#} roll {Angles.Z:0.#}"
           + (HasFov ? $" fov {Fov:0.#}" : "");
}
