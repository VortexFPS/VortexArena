using System;
using Godot;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Client;

/// <summary>
/// Per-frame pure-C# 6-plane camera frustum cache (Godot space AND Quake space).
///
/// <para><b>Why:</b> <see cref="Camera3D.GetFrustum"/> allocates a new managed
/// <see cref="Godot.Collections.Array{T}"/> of <see cref="Plane"/>s on every call and was previously called
/// 3–4 times per frame across <c>ClientWorld.Batch</c>, <c>FaithfulParticleRenderer</c>, <c>WaterRenderer</c>,
/// and <c>BspPvsIndexWorld</c>. Extracting the 6 outward-pointing unit planes directly from
/// <see cref="Camera3D.GlobalTransform"/> + projection parameters once per frame costs zero allocations,
/// one transform read, and shares the exact planes across every subsystem (including player pose culling).</para>
/// </summary>
public static class CameraFrustumCache
{
    private static ulong _frameId = ulong.MaxValue;
    private static ulong _camInstanceId;
    private static bool _valid;

    // Outward-facing unit planes: dot(N, pt) - D > radius => outside frustum.
    private static readonly Vector3[] _godotN = new Vector3[6];
    private static readonly float[] _godotD = new float[6];
    private static readonly NVec3[] _quakeN = new NVec3[6];
    private static readonly float[] _quakeD = new float[6];
    private static Transform3D _camXform;
    private static Vector3 _insideG;

    public static bool Valid => _valid;
    public static Transform3D CameraTransform => _camXform;
    public static Vector3 InsidePointGodot => _insideG;

    /// <summary>Refresh the cached frustum planes once per rendered frame for <paramref name="cam"/>.</summary>
    public static bool Ensure(Camera3D? cam)
    {
        if (cam is null || !GodotObject.IsInstanceValid(cam) || !cam.IsInsideTree())
        {
            _valid = false;
            return false;
        }
        ulong frame = Godot.Engine.GetProcessFrames();
        ulong cid = cam.GetInstanceId();
        if (_valid && frame == _frameId && cid == _camInstanceId)
            return true;

        _frameId = frame;
        _camInstanceId = cid;

        Transform3D xf = cam.GlobalTransform;
        _camXform = xf;
        float near = cam.Near;
        float far = cam.Far;
        Vector3 origin = xf.Origin;
        Vector3 right = xf.Basis.Column0;
        Vector3 up = xf.Basis.Column1;
        Vector3 fwd = -xf.Basis.Column2; // Godot camera looks down -Z
        _insideG = origin + fwd * (near + 1f);

        // Compute perspective frustum planes directly from camera basis + FOV + viewport aspect (zero Godot
        // Array<Plane> allocation). Fall back to cam.GetFrustum() only for non-perspective projections.
        if (cam.Projection == Camera3D.ProjectionType.Perspective && cam.HOffset == 0f && cam.VOffset == 0f)
        {
            Viewport? vp = cam.GetViewport();
            Vector2 vpSize = vp is not null ? vp.GetVisibleRect().Size : new Vector2(1280f, 720f);
            float aspect = vpSize.Y > 0.5f ? vpSize.X / vpSize.Y : (16f / 9f);
            float fovRad = Mathf.DegToRad(cam.Fov);
            float tanHalfY, tanHalfX;
            if (cam.KeepAspect == Camera3D.KeepAspectEnum.Height)
            {
                tanHalfY = MathF.Tan(fovRad * 0.5f);
                tanHalfX = tanHalfY * aspect;
            }
            else
            {
                tanHalfX = MathF.Tan(fovRad * 0.5f);
                tanHalfY = tanHalfX / MathF.Max(aspect, 1e-4f);
            }

            // Outward normals (dot(N, pt - origin) > 0 => outside):
            // Near:  -fwd, point = origin + fwd * near
            // Far:   +fwd, point = origin + fwd * far
            // Left:  -(right + fwd * tanHalfX).Normalized()  -> outward is (-right - fwd * tanHalfX)
            // Right:  (right - fwd * tanHalfX).Normalized()
            // Top:    (up    - fwd * tanHalfY).Normalized()
            // Bottom: (-up   - fwd * tanHalfY).Normalized()
            SetPlane(0, -fwd.Normalized(), origin + fwd * near);
            SetPlane(1, fwd.Normalized(), origin + fwd * far);
            SetPlane(2, (-right - fwd * tanHalfX).Normalized(), origin);
            SetPlane(3, (right - fwd * tanHalfX).Normalized(), origin);
            SetPlane(4, (up - fwd * tanHalfY).Normalized(), origin);
            SetPlane(5, (-up - fwd * tanHalfY).Normalized(), origin);
        }
        else
        {
            Godot.Collections.Array<Plane> gPlanes = cam.GetFrustum();
            int pc = Math.Min(gPlanes.Count, 6);
            if (pc < 6) { _valid = false; return false; }
            for (int i = 0; i < 6; i++)
            {
                Plane p = gPlanes[i].Normalized();
                float sign = p.DistanceTo(_insideG) > 0f ? -1f : 1f;
                Vector3 n = p.Normal * sign;
                float d = p.D * sign;
                _godotN[i] = n;
                _godotD[i] = d;
                _quakeN[i] = Coords.ToQuake(n);
                _quakeD[i] = d;
            }
        }

        _valid = true;
        return true;
    }

    private static void SetPlane(int i, Vector3 n, Vector3 ptOnPlane)
    {
        float d = n.Dot(ptOnPlane);
        _godotN[i] = n;
        _godotD[i] = d;
        _quakeN[i] = Coords.ToQuake(n);
        _quakeD[i] = d;
    }

    /// <summary>True when the Godot-space sphere (center, radius) is strictly outside any of the 6 planes.</summary>
    public static bool SphereOutsideGodot(in Vector3 center, float radius)
    {
        for (int i = 0; i < 6; i++)
        {
            Vector3 n = _godotN[i];
            if (n.X * center.X + n.Y * center.Y + n.Z * center.Z - _godotD[i] > radius)
                return true;
        }
        return false;
    }

    /// <summary>True when the Quake-space sphere (center, radius) is strictly outside any of the 6 planes.</summary>
    public static bool SphereOutsideQuake(in NVec3 center, float radius)
    {
        for (int i = 0; i < 6; i++)
        {
            NVec3 n = _quakeN[i];
            if (n.X * center.X + n.Y * center.Y + n.Z * center.Z - _quakeD[i] > radius)
                return true;
        }
        return false;
    }

    /// <summary>True when the Godot-space AABB is strictly outside any of the 6 planes.</summary>
    public static bool BoxOutsideGodot(in Aabb bounds, float pad = 0f)
    {
        Vector3 min = bounds.Position;
        Vector3 max = bounds.End;
        for (int i = 0; i < 6; i++)
        {
            Vector3 n = _godotN[i];
            float vx = n.X >= 0f ? min.X : max.X;
            float vy = n.Y >= 0f ? min.Y : max.Y;
            float vz = n.Z >= 0f ? min.Z : max.Z;
            if (n.X * vx + n.Y * vy + n.Z * vz - _godotD[i] > pad)
                return true;
        }
        return false;
    }

    /// <summary>Copy the 6 Quake-space outward planes into caller arrays (zero alloc).</summary>
    public static void CopyQuakePlanes(NVec3[] normals, float[] dists)
    {
        for (int i = 0; i < 6; i++)
        {
            normals[i] = _quakeN[i];
            dists[i] = _quakeD[i];
        }
    }

    /// <summary>Read one Quake-space outward plane by index 0..5.</summary>
    public static void GetQuakePlane(int i, out NVec3 normal, out float dist)
    {
        normal = _quakeN[i];
        dist = _quakeD[i];
    }

    /// <summary>Read one Godot-space outward plane by index 0..5.</summary>
    public static void GetGodotPlane(int i, out Vector3 normal, out float dist)
    {
        normal = _godotN[i];
        dist = _godotD[i];
    }
}
