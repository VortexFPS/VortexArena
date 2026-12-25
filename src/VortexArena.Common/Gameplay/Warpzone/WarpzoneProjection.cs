using System;
using System.Numerics;

namespace VortexArena.Common.Gameplay;

/// <summary>
/// Clip the entry window to the current view and choose between a screen-aligned
/// crossing and a plane-aligned render of the visible aperture.
/// </summary>
public static class WarpzoneProjection
{
    private const float MinTan = 0.009f;   // ~1.03 deg full FOV (inside Godot's [1, 179] deg clamp)
    private const float MaxTan = 32f;      // ~176.4 deg full FOV
    private const float WindowPad = 1.005f; // covers the shader's 1.002 rim overlap
    private const float FrustumPad = 1.02f; // prevents subpixel/MSAA clipping at screen edges
    private const float ConePad = 1.02f;    // keeps border texels inside the sampled UV subrect
    private const int MaxAspectRatio = 4;

    private static readonly int[] Buckets = { 128, 256, 384, 512, 768, 1024, 1536, 2048, 2560, 3072, 4096 };

    public readonly record struct Input(
        Vector3 CamPos,
        Vector3 CamRight,
        Vector3 CamUp,
        Vector3 CamForward,
        float MainFovDeg,
        bool KeepWidth,
        float MainNear,
        float ScreenWidth,
        float ScreenHeight,
        Vector3 EntryCenter,
        Vector3 InRight,
        Vector3 InUp,
        float HalfRight,
        float HalfUp,
        WarpzoneTransform Transform,
        Vector3 ExitCenter,
        float ResolutionScale,
        bool ForceVisible);

    public readonly record struct Result(
        bool Visible,
        Vector3 PortalCamPos,
        float PlaneDist,
        float OffsetX,
        float OffsetY,
        float ReqTanX,
        float ReqTanY,
        float WantWidth,
        float WantHeight,
        int TargetWidth,
        int TargetHeight,
        float ProjectedScreenPx,
        float MatchedNear,
        float FrustumCenterX = 0f,
        float FrustumCenterY = 0f);

    // A screen-aligned render uses the visible screen's pixel grid, with one
    // common scale to preserve the field of view even at the texture size cap.
    public static (int Width, int Height) ViewSize(float width, float height, float resolutionScale)
    {
        float scale = MathF.Min(System.Math.Clamp(resolutionScale, 0.25f, 2f),
            4096f / MathF.Max(1f, MathF.Max(width, height)));
        return (System.Math.Max(2, (int)MathF.Round(width * scale)),
                System.Math.Max(2, (int)MathF.Round(height * scale)));
    }

    /// <summary>
    /// Clip the entry portal quad against the main camera's 5 frustum planes (near + 4 sides),
    /// derive the tightest symmetric exit-plane half-tangents covering the visible polygon, and
    /// compute the exact viewport pixel dimensions required for 1:1 native screen sharpness.
    /// </summary>
    public static Result Compute(in Input input)
    {
        Vector3 pPos = input.Transform.TransformOrigin(input.CamPos);
        float planeDist = Vector3.Dot(input.ExitCenter - pPos, input.Transform.OutForward);
        if (!float.IsFinite(planeDist) || planeDist <= 1e-4f)
            return default;

        float screenW = MathF.Max(input.ScreenWidth, 1f);
        float screenH = MathF.Max(input.ScreenHeight, 1f);
        float aspectMain = screenW / screenH;
        float halfFovTan = MathF.Tan(System.Math.Clamp(input.MainFovDeg, 1f, 179f) * (MathF.PI / 360f));
        float mainTanX, mainTanY, focalPx;
        if (input.KeepWidth)
        {
            mainTanX = MathF.Max(halfFovTan, 1e-4f);
            mainTanY = mainTanX / MathF.Max(aspectMain, 1e-3f);
            focalPx = screenW / (2f * mainTanX);
        }
        else
        {
            mainTanY = MathF.Max(halfFovTan, 1e-4f);
            mainTanX = mainTanY * aspectMain;
            focalPx = screenH / (2f * mainTanY);
        }

        float offX = Vector3.Dot(input.ExitCenter - pPos, input.Transform.OutRight);
        float offY = Vector3.Dot(input.ExitCenter - pPos, input.Transform.OutUp);

        float rExt = MathF.Max(input.HalfRight, 1e-3f) * WindowPad;
        float uExt = MathF.Max(input.HalfUp, 1e-3f) * WindowPad;
        Vector3 rVec = input.InRight * rExt;
        Vector3 uVec = input.InUp * uExt;

        // Transform the 4 entry-window corners into main-camera view space (x=right, y=up, z=forward depth).
        Span<Vector3> bufA = stackalloc Vector3[10];
        Span<Vector3> bufB = stackalloc Vector3[10];
        bufA[0] = ToView(input.EntryCenter - rVec - uVec, input);
        bufA[1] = ToView(input.EntryCenter + rVec - uVec, input);
        bufA[2] = ToView(input.EntryCenter + rVec + uVec, input);
        bufA[3] = ToView(input.EntryCenter - rVec + uVec, input);
        int count = 4;

        // Clip against near and the 4 slightly padded side frustum planes.
        float nearClip = MathF.Max(input.MainNear, 0.05f);
        float padTanX = mainTanX * FrustumPad;
        float padTanY = mainTanY * FrustumPad;
        count = ClipNear(bufA, count, bufB, nearClip);
        count = ClipSide(bufB, count, bufA, +1f, 0f, padTanX);  // vx + padTanX * depth >= 0 (left)
        count = ClipSide(bufA, count, bufB, -1f, 0f, padTanX);  // -vx + padTanX * depth >= 0 (right)
        count = ClipSide(bufB, count, bufA, 0f, +1f, padTanY);  // vy + padTanY * depth >= 0 (bottom)
        count = ClipSide(bufA, count, bufB, 0f, -1f, padTanY);  // -vy + padTanY * depth >= 0 (top)

        bool usedFallback = false;
        Span<Vector3> poly = bufB;
        if (count < 3)
        {
            if (!input.ForceVisible && planeDist > nearClip * 2f)
                return default;
            usedFallback = true;
            bufB[0] = ToView(input.EntryCenter - rVec - uVec, input);
            bufB[1] = ToView(input.EntryCenter + rVec - uVec, input);
            bufB[2] = ToView(input.EntryCenter + rVec + uVec, input);
            bufB[3] = ToView(input.EntryCenter - rVec + uVec, input);
            count = 4;
        }

        float nearestZ = float.PositiveInfinity, farthestZ = 0f;
        float minRx = float.PositiveInfinity, maxRx = float.NegativeInfinity;
        float minRy = float.PositiveInfinity, maxRy = float.NegativeInfinity;
        float minDist = float.PositiveInfinity;
        float minNdcX = 1f, maxNdcX = -1f, minNdcY = 1f, maxNdcY = -1f;
        // The eye can get within 0.056 units of a window. A fixed 0.25 floor
        // reduced the last full-screen frame to a quarter of native resolution.
        float minValidDist = planeDist * 0.6f;

        for (int i = 0; i < count; i++)
        {
            Vector3 v = poly[i];
            nearestZ = MathF.Min(nearestZ, v.Z);
            farthestZ = MathF.Max(farthestZ, v.Z);
            // Keep sub-unit offsets camera-relative even on large maps.
            Vector3 rel = input.Transform.Rotate(input.CamRight * v.X
                + input.CamUp * v.Y + input.CamForward * v.Z);
            float rx = Vector3.Dot(rel, input.Transform.OutRight);
            float ry = Vector3.Dot(rel, input.Transform.OutUp);
            if (rx < minRx) minRx = rx;
            if (rx > maxRx) maxRx = rx;
            if (ry < minRy) minRy = ry;
            if (ry > maxRy) maxRy = ry;

            // Main-camera perspective divides by view-space depth v.Z, so using v.Z (clamped below at
            // 0.6 * planeDist to prevent near-plane blowup at extreme sideways angles) preserves 1:1
            // sharpness even when a wide-FOV camera stretches the portal near the screen edge.
            float viewZ = MathF.Max(v.Z, minValidDist);
            minDist = MathF.Min(minDist, viewZ);
            if (!usedFallback)
            {
                float depth = MathF.Max(v.Z, nearClip);
                float nx = System.Math.Clamp(v.X / (depth * mainTanX), -1f, 1f);
                float ny = System.Math.Clamp(v.Y / (depth * mainTanY), -1f, 1f);
                minNdcX = MathF.Min(minNdcX, nx);
                maxNdcX = MathF.Max(maxNdcX, nx);
                minNdcY = MathF.Min(minNdcY, ny);
                maxNdcY = MathF.Max(maxNdcY, ny);
            }
        }

        // Closest point on the portal window rectangle to the camera: if it lies inside the main frustum,
        // fold its view-space depth into minDist so interior points closer than the 4 corners stay sharp.
        Vector3 toCam = input.CamPos - input.EntryCenter;
        float clampR = System.Math.Clamp(Vector3.Dot(toCam, input.InRight), -input.HalfRight, input.HalfRight);
        float clampU = System.Math.Clamp(Vector3.Dot(toCam, input.InUp), -input.HalfUp, input.HalfUp);
        Vector3 closestView = ToView(input.EntryCenter + input.InRight * clampR + input.InUp * clampU, input);
        if (usedFallback || (closestView.Z >= nearClip
            && MathF.Abs(closestView.X) <= closestView.Z * padTanX
            && MathF.Abs(closestView.Y) <= closestView.Z * padTanY))
        {
            minDist = MathF.Min(minDist, MathF.Max(closestView.Z, minValidDist));
        }

        if (!float.IsFinite(minDist) || minDist <= 0f)
            minDist = MathF.Max(planeDist, 0.25f);

        // Tight off-axis frustum covering ONLY [minRx, maxRx] x [minRy, maxRy] instead of a symmetric
        // [-max(|rx|), +max(|rx|)] cone: preserves exact 1:1 native texel density while eliminating 4x-16x
        // wasted off-aperture geometry/fill-rate when viewing portals obliquely (space-elevator, solarium).
        // Fall back cleanly to symmetric (center = 0) at extreme grazing slopes (> 32) so Godot's
        // RenderingLightCuller::prepare_camera plane intersections never go degenerate.
        float frustumCenterX = 0.5f * (minRx + maxRx);
        float frustumCenterY = 0.5f * (minRy + maxRy);
        float halfRx = MathF.Max(0.5f * (maxRx - minRx), 1e-3f);
        float halfRy = MathF.Max(0.5f * (maxRy - minRy), 1e-3f);
        float reqTanX = System.Math.Clamp((halfRx / planeDist) * ConePad, MinTan, MaxTan);
        float reqTanY = System.Math.Clamp((halfRy / planeDist) * ConePad, MinTan, MaxTan);
        float maxSlopeX = (MathF.Abs(frustumCenterX) / planeDist) + reqTanX;
        float maxSlopeY = (MathF.Abs(frustumCenterY) / planeDist) + reqTanY;
        if (!float.IsFinite(maxSlopeX) || !float.IsFinite(maxSlopeY) || maxSlopeX > 28f || maxSlopeY > 28f)
        {
            frustumCenterX = 0f;
            frustumCenterY = 0f;
            float symRx = MathF.Max(MathF.Abs(minRx), MathF.Abs(maxRx));
            float symRy = MathF.Max(MathF.Abs(minRy), MathF.Abs(maxRy));
            reqTanX = System.Math.Clamp((symRx / planeDist) * ConePad, MinTan, MaxTan);
            reqTanY = System.Math.Clamp((symRy / planeDist) * ConePad, MinTan, MaxTan);
        }

        float projPx = usedFallback
            ? 2f * focalPx * MathF.Max(input.HalfRight, input.HalfUp) / MathF.Max(planeDist, 0.25f)
            : MathF.Max((maxNdcX - minNdcX) * 0.5f * screenW, (maxNdcY - minNdcY) * 0.5f * screenH);

        // Exact 1:1 native texel size for the off-axis portal frustum so that even the closest point on the
        // portal quad receives at least 1 portal texel per main-screen pixel (scaled by resScale):
        //   texels_per_unit = W / (2 * planeDist * reqTanX) >= focalPx / minDist * resScale
        //   => W = 2 * focalPx * reqTanX * (planeDist / minDist) * resScale
        float resScale = System.Math.Clamp(input.ResolutionScale, 0.25f, 2f);
        float densityScale = 2f * focalPx * (planeDist / minDist) * resScale;
        float wantW = reqTanX * densityScale;
        float wantH = reqTanY * densityScale;

        // Cap dimension relative to the main screen's long edge (no forced 1024px floor on low-res viewports).
        int maxDim = System.Math.Clamp(
            QuantizeBucket(MathF.Max(screenW, screenH) * 1.5f * MathF.Max(resScale, 1f), 4096),
            256, 4096);
        int targetW = QuantizeBucket(wantW, maxDim);
        int targetH = QuantizeBucket(wantH, maxDim);
        ClampAspect(ref targetW, ref targetH, maxDim);

        // A plane-normal camera approaches a 180 degree cone during a turn.
        // Its texture can be enormous and still have very few texels near the
        // crosshair. Instead rotate the actual view through the opening when
        // it fills much of the frame or the eye is about to cross.
        //
        // Use the nearest *visible* vertex for the clip distance. Along the
        // longest ray, the segment behind the exit has perpendicular depth
        // D * (1 - nearestZ/farthestZ). Keep that inside the 64-unit pocket
        // whose backdrop is excluded. Outside its lateral bounds a side wall
        // could intervene, so keep the plane clip there and for small windows.
        float matchedNear = 0f;
        if (MathF.Abs(offX) < input.HalfRight && MathF.Abs(offY) < input.HalfUp &&
            (planeDist <= 64f || projPx >= 0.6f * MathF.Min(screenW, screenH)))
        {
            float clip = usedFallback ? nearClip : MathF.Max(nearClip, nearestZ - 0.125f);
            if (planeDist <= 64f || (!usedFallback && planeDist * (1f - clip / farthestZ) <= 64f))
                matchedNear = clip;
        }

        return new Result(
            Visible: true,
            PortalCamPos: pPos,
            PlaneDist: planeDist,
            OffsetX: offX,
            OffsetY: offY,
            ReqTanX: reqTanX,
            ReqTanY: reqTanY,
            WantWidth: wantW,
            WantHeight: wantH,
            TargetWidth: targetW,
            TargetHeight: targetH,
            ProjectedScreenPx: projPx,
            MatchedNear: matchedNear,
            FrustumCenterX: frustumCenterX,
            FrustumCenterY: frustumCenterY);
    }

    /// <summary>
    /// Compute the exact <c>Camera3D.SetPerspective</c> vertical half-tangent and matched horizontal
    /// half-tangent for the ACTUAL viewport dimensions <paramref name="viewportW"/> × <paramref name="viewportH"/>
    /// (with <c>KeepHeight</c>), guaranteeing square texels and zero stretching even during resize hysteresis.
    /// </summary>
    public static (float CamTanX, float CamTanY, float VerticalFovDeg) CameraTangents(
        float reqTanX, float reqTanY, int viewportW, int viewportH)
    {
        float aspect = MathF.Max(viewportW, 1) / (float)System.Math.Max(viewportH, 1);
        float camTanY = System.Math.Clamp(MathF.Max(reqTanY, reqTanX / aspect), MinTan, MaxTan);
        float camTanX = camTanY * aspect;
        float fovYDeg = MathF.Atan(camTanY) * (360f / MathF.PI);
        return (camTanX, camTanY, fovYDeg);
    }

    /// <summary>
    /// Decide whether to resize the portal <c>SubViewport</c> this frame and compute the resolved dimensions.
    /// Snaps immediately on the first visible frame, grows promptly when sharpness needs a larger bucket on
    /// either axis, and only shrinks an axis after cooldown + deadband hysteresis so oscillating between
    /// wide and tall buckets near a boundary never thrashes render-target reallocations.
    /// </summary>
    public static bool ShouldResize(
        int currentW, int currentH,
        int targetW, int targetH,
        float wantW, float wantH,
        float nowSec,
        ref float nextGrowOk,
        ref float nextShrinkOk,
        ref bool initialized,
        out int resolvedW,
        out int resolvedH)
    {
        resolvedW = currentW;
        resolvedH = currentH;

        if (!initialized)
        {
            initialized = true;
            if (targetW == currentW && targetH == currentH)
                return false;
            resolvedW = targetW;
            resolvedH = targetH;
            nextGrowOk = nowSec + 0.05f;
            nextShrinkOk = nowSec + 0.75f;
            return true;
        }

        if (targetW == currentW && targetH == currentH)
            return false;

        bool growW = targetW > currentW;
        bool growH = targetH > currentH;
        bool shrinkW = nowSec >= nextShrinkOk && targetW < currentW && wantW < currentW * 0.75f;
        bool shrinkH = nowSec >= nextShrinkOk && targetH < currentH && wantH < currentH * 0.75f;

        if (growW || growH)
        {
            if (nowSec < nextGrowOk)
                return false;
            resolvedW = growW ? targetW : (shrinkW ? targetW : currentW);
            resolvedH = growH ? targetH : (shrinkH ? targetH : currentH);
            nextGrowOk = nowSec + 0.05f;
            nextShrinkOk = nowSec + 0.75f;
            return resolvedW != currentW || resolvedH != currentH;
        }

        if (!shrinkW && !shrinkH)
            return false;

        resolvedW = shrinkW ? targetW : currentW;
        resolvedH = shrinkH ? targetH : currentH;
        nextGrowOk = nowSec + 0.05f;
        nextShrinkOk = nowSec + 0.75f;
        return resolvedW != currentW || resolvedH != currentH;
    }

    public static int QuantizeBucket(float pixels, int maxDim)
    {
        if (!float.IsFinite(pixels) || pixels <= Buckets[0])
            return Buckets[0];
        foreach (int b in Buckets)
        {
            if (b >= maxDim)
                return maxDim;
            if (pixels <= b)
                return b;
        }
        return maxDim;
    }

    private static void ClampAspect(ref int w, ref int h, int maxDim)
    {
        if (w > h * MaxAspectRatio)
            h = QuantizeBucket(w / (float)MaxAspectRatio, maxDim);
        else if (h > w * MaxAspectRatio)
            w = QuantizeBucket(h / (float)MaxAspectRatio, maxDim);
    }

    private static Vector3 ToView(Vector3 worldQ, in Input input)
    {
        Vector3 d = worldQ - input.CamPos;
        return new Vector3(
            Vector3.Dot(d, input.CamRight),
            Vector3.Dot(d, input.CamUp),
            Vector3.Dot(d, input.CamForward));
    }

    private static int ClipNear(ReadOnlySpan<Vector3> src, int count, Span<Vector3> dst, float nearClip)
    {
        if (count == 0) return 0;
        int outCount = 0;
        Vector3 prev = src[count - 1];
        float prevD = prev.Z - nearClip;
        for (int i = 0; i < count; i++)
        {
            Vector3 cur = src[i];
            float curD = cur.Z - nearClip;
            if ((prevD < 0f) != (curD < 0f) && outCount < dst.Length)
            {
                float t = prevD / (prevD - curD);
                dst[outCount++] = Vector3.Lerp(prev, cur, t);
            }
            if (curD >= 0f && outCount < dst.Length)
                dst[outCount++] = cur;
            prev = cur;
            prevD = curD;
        }
        return outCount;
    }

    private static int ClipSide(ReadOnlySpan<Vector3> src, int count, Span<Vector3> dst, float nx, float ny, float nz)
    {
        if (count == 0) return 0;
        int outCount = 0;
        Vector3 prev = src[count - 1];
        float prevD = nx * prev.X + ny * prev.Y + nz * prev.Z;
        for (int i = 0; i < count; i++)
        {
            Vector3 cur = src[i];
            float curD = nx * cur.X + ny * cur.Y + nz * cur.Z;
            if ((prevD < 0f) != (curD < 0f) && outCount < dst.Length)
            {
                float t = prevD / (prevD - curD);
                dst[outCount++] = Vector3.Lerp(prev, cur, t);
            }
            if (curD >= 0f && outCount < dst.Length)
                dst[outCount++] = cur;
            prev = cur;
            prevD = curD;
        }
        return outCount;
    }
}
