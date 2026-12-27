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
    private static ulong _mainFrustumSig;
    private static Vector3 _insideG;
    private static bool _hasViewProj;
    private static Projection _viewProj;

    // Secondary active camera frustums (up to 8: 6 portals + 2 water reflections) registered this frame so
    // player pose culling and static MultiMesh batching can cull against the UNION of all active viewports
    // instead of globally disabling frustum culling whenever a portal or water surface is on screen.
    private const int MaxExtraFrustums = 8;
    private static readonly Vector3[] _extraGodotN = new Vector3[MaxExtraFrustums * 6];
    private static readonly float[] _extraGodotD = new float[MaxExtraFrustums * 6];
    private static readonly NVec3[] _extraQuakeN = new NVec3[MaxExtraFrustums * 6];
    private static readonly float[] _extraQuakeD = new float[MaxExtraFrustums * 6];
    private static int _extraCount;
    private static bool _extraOverflow;
    private static ulong _extraFrameId = ulong.MaxValue;
    private static ulong _extraFrustumsSig = 14695981039346656037UL;

    private static ulong MixPlaneSig(ulong sig, in Vector3 n, float d)
    {
        sig = (sig ^ (uint)BitConverter.SingleToInt32Bits(n.X)) * 1099511628211UL;
        sig = (sig ^ (uint)BitConverter.SingleToInt32Bits(n.Y)) * 1099511628211UL;
        sig = (sig ^ (uint)BitConverter.SingleToInt32Bits(n.Z)) * 1099511628211UL;
        sig = (sig ^ (uint)BitConverter.SingleToInt32Bits(d)) * 1099511628211UL;
        return sig;
    }

    /// <summary>True when more than <see cref="MaxExtraFrustums"/> secondary viewports or an unvalidatable
    /// projection was registered this frame — callers must fall back to conservative visibility.</summary>
    public static bool SecondaryFrustumOverflow
        => _extraFrameId == _frameId && _extraOverflow;

    public static int ActiveSecondaryFrustumCount
        => _extraFrameId == _frameId ? _extraCount : 0;

    /// <summary>Clear secondary camera frustums at the start of a frame before PortalRenderer / WaterRenderer run.</summary>
    public static void ClearSecondaryFrustums()
    {
        ulong frame = _valid ? _frameId : Godot.Engine.GetProcessFrames();
        _extraFrameId = frame;
        _extraCount = 0;
        _extraOverflow = false;
        _extraFrustumsSig = 14695981039346656037UL;
    }

    /// <summary>Register a secondary viewport's frustum from its <see cref="Projection"/> and world transform
    /// (zero Godot Array allocation). Derives the interior reference point by unprojecting clip-space center
    /// (0, 0, 0, 1) so oblique projections and large near planes orient all six planes accurately.</summary>
    public static void AddSecondaryFrustumFromProjection(in Projection proj, in Transform3D camXform)
    {
        ulong frame = _valid ? _frameId : Godot.Engine.GetProcessFrames();
        if (_extraFrameId != frame)
        {
            _extraFrameId = frame;
            _extraCount = 0;
            _extraOverflow = false;
            _extraFrustumsSig = 14695981039346656037UL;
        }
        if (_extraOverflow || _extraCount >= MaxExtraFrustums)
        {
            _extraOverflow = true;
            return;
        }

        // Unproject clip-space center (0, 0, 0, 1) (OpenGL/Godot NDC z=0 is strictly between near and far
        // regardless of reversed-Z or oblique clipping) into view space and transform to world space.
        Projection invProj = proj.Inverse();
        Vector4 clipCenter = invProj * new Vector4(0f, 0f, 0f, 1f);
        if (!float.IsFinite(clipCenter.W) || MathF.Abs(clipCenter.W) < 1e-6f)
        {
            _extraOverflow = true;
            return;
        }
        Vector3 viewCenter = new Vector3(clipCenter.X, clipCenter.Y, clipCenter.Z) / clipCenter.W;
        if (!float.IsFinite(viewCenter.X) || !float.IsFinite(viewCenter.Y) || !float.IsFinite(viewCenter.Z))
        {
            _extraOverflow = true;
            return;
        }
        Vector3 inside = camXform * viewCenter;

        int baseIdx = _extraCount * 6;
        Span<Projection.Planes> sides = stackalloc Projection.Planes[6]
        {
            Projection.Planes.Near, Projection.Planes.Far,
            Projection.Planes.Left, Projection.Planes.Right,
            Projection.Planes.Top, Projection.Planes.Bottom,
        };
        for (int i = 0; i < 6; i++)
        {
            Plane raw = camXform * proj.GetProjectionPlane(sides[i]);
            float nLenSq = raw.Normal.LengthSquared();
            if (!float.IsFinite(nLenSq) || nLenSq < 1e-10f || !float.IsFinite(raw.D))
            {
                _extraOverflow = true;
                return;
            }
            Plane p = raw.Normalized();
            float dist = p.DistanceTo(inside);
            if (!float.IsFinite(dist) || MathF.Abs(dist) < 1e-5f)
            {
                _extraOverflow = true;
                return;
            }
            float sign = dist > 0f ? -1f : 1f;
            Vector3 n = p.Normal * sign;
            float d = p.D * sign;
            _extraGodotN[baseIdx + i] = n;
            _extraGodotD[baseIdx + i] = d;
            _extraQuakeN[baseIdx + i] = Coords.ToQuake(n);
            _extraQuakeD[baseIdx + i] = d;
            _extraFrustumsSig = MixPlaneSig(_extraFrustumsSig, in n, d);
        }
        _extraCount++;
    }

    /// <summary>Register a secondary perspective Camera3D frustum (zero allocation) for union culling.</summary>
    public static void AddSecondaryFrustum(Camera3D? cam, Vector2 viewportSize)
    {
        if (cam is null || !GodotObject.IsInstanceValid(cam))
            return;
        ulong frame = _valid ? _frameId : Godot.Engine.GetProcessFrames();
        if (_extraFrameId != frame)
        {
            _extraFrameId = frame;
            _extraCount = 0;
            _extraOverflow = false;
            _extraFrustumsSig = 14695981039346656037UL;
        }
        if (_extraOverflow || _extraCount >= MaxExtraFrustums)
        {
            _extraOverflow = true;
            return;
        }

        if (cam.Projection == Camera3D.ProjectionType.Perspective && cam.HOffset == 0f && cam.VOffset == 0f)
        {
            Transform3D xf = cam.GlobalTransform;
            Vector3 origin = xf.Origin;
            Vector3 right = xf.Basis.Column0;
            Vector3 up = xf.Basis.Column1;
            Vector3 fwd = -xf.Basis.Column2;
            float aspect = viewportSize.Y > 0.5f ? viewportSize.X / viewportSize.Y : 1f;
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
            int b = _extraCount * 6;
            SetExtraPlane(b + 0, -fwd.Normalized(), origin + fwd * cam.Near);
            SetExtraPlane(b + 1, fwd.Normalized(), origin + fwd * cam.Far);
            SetExtraPlane(b + 2, (-right - fwd * tanHalfX).Normalized(), origin);
            SetExtraPlane(b + 3, (right - fwd * tanHalfX).Normalized(), origin);
            SetExtraPlane(b + 4, (up - fwd * tanHalfY).Normalized(), origin);
            SetExtraPlane(b + 5, (-up - fwd * tanHalfY).Normalized(), origin);
            _extraCount++;
        }
        else
        {
            AddSecondaryFrustumFromProjection(cam.GetCameraProjection(), cam.GlobalTransform);
        }
    }

    private static void SetExtraPlane(int idx, Vector3 n, Vector3 ptOnPlane)
    {
        float d = n.Dot(ptOnPlane);
        _extraGodotN[idx] = n;
        _extraGodotD[idx] = d;
        _extraQuakeN[idx] = Coords.ToQuake(n);
        _extraQuakeD[idx] = d;
        _extraFrustumsSig = MixPlaneSig(_extraFrustumsSig, in n, d);
    }

    /// <summary>Copy all active secondary (portal / water reflection) Quake-space outward frustum planes
    /// (6 planes per frustum) into caller-owned scratch arrays (zero allocation). Returns frustum count.</summary>
    public static int CopySecondaryQuakeFrustums(NVec3[] dstNormals, float[] dstDists)
    {
        if (SecondaryFrustumOverflow)
            return -1;
        int count = Math.Min(ActiveSecondaryFrustumCount, Math.Min(dstNormals.Length, dstDists.Length) / 6);
        int planes = count * 6;
        for (int i = 0; i < planes; i++)
        {
            dstNormals[i] = _extraQuakeN[i];
            dstDists[i] = _extraQuakeD[i];
        }
        return count;
    }

    /// <summary>True when the Godot-space sphere is strictly outside the main camera frustum AND strictly
    /// outside every active secondary (portal / water reflection) frustum registered this frame.</summary>
    public static bool SphereOutsideAllActiveGodot(in Vector3 center, float radius)
    {
        if (SecondaryFrustumOverflow || !SphereOutsideGodot(in center, radius))
            return false;
        int extra = ActiveSecondaryFrustumCount;
        for (int f = 0; f < extra; f++)
        {
            int b = f * 6;
            bool outside = false;
            for (int i = 0; i < 6; i++)
            {
                Vector3 n = _extraGodotN[b + i];
                if (n.X * center.X + n.Y * center.Y + n.Z * center.Z - _extraGodotD[b + i] > radius)
                {
                    outside = true;
                    break;
                }
            }
            if (!outside)
                return false;
        }
        return true;
    }

    public static bool Valid => _valid;
    public static Transform3D CameraTransform => _camXform;
    public static ulong MainFrustumSignature => _mainFrustumSig;
    public static ulong ActiveFrustumsSignature
    {
        get
        {
            ulong h = _mainFrustumSig;
            if (_extraFrameId == _frameId)
            {
                h = (h ^ (ulong)(uint)_extraCount) * 1099511628211UL;
                h = (h ^ (_extraOverflow ? 1UL : 0UL)) * 1099511628211UL;
                h = (h ^ _extraFrustumsSig) * 1099511628211UL;
            }
            return h;
        }
    }
    public static Vector3 InsidePointGodot => _insideG;

    /// <summary>Cached per-frame <c>cam.GetCameraProjection() * camXform.AffineInverse()</c> (1 Godot interop
    /// call/frame shared across WaypointSpriteLayer, ShowNamesLayer, etc.).</summary>
    public static Projection GetViewProjection(Camera3D cam)
    {
        if (Ensure(cam))
        {
            if (!_hasViewProj)
            {
                _viewProj = cam.GetCameraProjection() * new Projection(_camXform.AffineInverse());
                _hasViewProj = true;
            }
            return _viewProj;
        }
        Transform3D xf = cam.GetCameraTransform();
        return cam.GetCameraProjection() * new Projection(xf.AffineInverse());
    }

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
        _hasViewProj = false;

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

        ulong sig = 14695981039346656037UL;
        for (int i = 0; i < 6; i++)
        {
            Vector3 n = _godotN[i];
            sig = (sig ^ (uint)BitConverter.SingleToInt32Bits(n.X)) * 1099511628211UL;
            sig = (sig ^ (uint)BitConverter.SingleToInt32Bits(n.Y)) * 1099511628211UL;
            sig = (sig ^ (uint)BitConverter.SingleToInt32Bits(n.Z)) * 1099511628211UL;
            sig = (sig ^ (uint)BitConverter.SingleToInt32Bits(_godotD[i])) * 1099511628211UL;
        }
        _mainFrustumSig = sig;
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

    /// <summary>True when the Godot-space AABB is strictly outside the main camera frustum AND strictly
    /// outside every active secondary (portal / water reflection) frustum registered this frame.</summary>
    public static bool BoxOutsideAllActiveGodot(in Aabb bounds, float pad = 0f)
    {
        if (SecondaryFrustumOverflow || !BoxOutsideGodot(in bounds, pad))
            return false;
        Vector3 min = bounds.Position;
        Vector3 max = bounds.End;
        int extra = ActiveSecondaryFrustumCount;
        for (int f = 0; f < extra; f++)
        {
            int b = f * 6;
            bool outside = false;
            for (int i = 0; i < 6; i++)
            {
                Vector3 n = _extraGodotN[b + i];
                float vx = n.X >= 0f ? min.X : max.X;
                float vy = n.Y >= 0f ? min.Y : max.Y;
                float vz = n.Z >= 0f ? min.Z : max.Z;
                if (n.X * vx + n.Y * vy + n.Z * vz - _extraGodotD[b + i] > pad)
                {
                    outside = true;
                    break;
                }
            }
            if (!outside)
                return false;
        }
        return true;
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
