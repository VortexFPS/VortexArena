using System;
using System.Numerics;

namespace VortexArena.Engine.Particles;

/// <summary>One camera viewpoint (Quake space, unit forward) used for particle visibility, near-fade, and spark orientation.</summary>
public readonly record struct ParticleView(Vector3 Origin, Vector3 Forward);

/// <summary>
/// The quad DarkPlaces draws for a velocity-stretched spark (<c>PARTICLE_SPARK</c>,
/// cl_particles.c:2817-2825 with R_CalcBeam_Vertex3f, gl_rmain.c:6253-6281), in Quake space and free of any
/// renderer type so the test project can hold it against a transcription of the C.
/// </summary>
public static class ParticleGeometry
{
    /// <summary>True when a particle at <paramref name="org"/> passes near-clip and size-scaled draw-distance
    /// culling for the main camera OR any active portal/monitor camera.</summary>
    public static bool IsVisible(Vector3 org, float scaledSize, Vector3 viewOrigin, Vector3 viewFwd,
        float planeStart, float drawDistSq, ReadOnlySpan<ParticleView> extraViews, float nearMin)
    {
        if (IsVisibleFrom(org, scaledSize, viewOrigin, viewFwd, planeStart, drawDistSq))
            return true;
        for (int i = 0; i < extraViews.Length; i++)
        {
            ParticleView ev = extraViews[i];
            float evStart = Vector3.Dot(ev.Origin, ev.Forward) + nearMin;
            if (IsVisibleFrom(org, scaledSize, ev.Origin, ev.Forward, evStart, drawDistSq))
                return true;
        }
        return false;
    }

    private static bool IsVisibleFrom(Vector3 org, float scaledSize, Vector3 viewOrigin, Vector3 viewFwd,
        float planeStart, float drawDistSq)
    {
        if (Vector3.Dot(org, viewFwd) < planeStart)
            return false;
        if (drawDistSq > 0f)
        {
            Vector3 d = org - viewOrigin;
            if (Vector3.Dot(d, d) >= drawDistSq * scaledSize * scaledSize)
                return false;
        }
        return true;
    }

    /// <summary>Near-clip fade multiplier in [0, 1] across the main camera and any active portal cameras.
    /// With no extra views this matches the single-camera DarkPlaces formula verbatim.</summary>
    public static float NearFade(Vector3 org, float scaledSize, Vector3 viewOrigin, Vector3 viewFwd,
        float planeStart, float planeEnd, float drawDistSq, ReadOnlySpan<ParticleView> extraViews,
        float nearMin, float nearMax)
    {
        float invSpan = 1f / (planeEnd - planeStart);
        if (extraViews.Length == 0)
            return MathF.Min(1f, (Vector3.Dot(org, viewFwd) - planeStart) * invSpan);

        float best = 0f;
        if (IsVisibleFrom(org, scaledSize, viewOrigin, viewFwd, planeStart, drawDistSq))
            best = MathF.Min(1f, MathF.Max(0f, (Vector3.Dot(org, viewFwd) - planeStart) * invSpan));

        for (int i = 0; i < extraViews.Length && best < 1f; i++)
        {
            ParticleView ev = extraViews[i];
            float evStart = Vector3.Dot(ev.Origin, ev.Forward) + nearMin;
            if (!IsVisibleFrom(org, scaledSize, ev.Origin, ev.Forward, evStart, drawDistSq))
                continue;
            float fade = MathF.Min(1f, MathF.Max(0f, (Vector3.Dot(org, ev.Forward) - evStart) / (nearMax - nearMin)));
            if (fade > best) best = fade;
        }
        return best;
    }

    /// <summary>Pick the active camera origin nearest to <paramref name="org"/> so velocity-stretched sparks
    /// seen through a warpzone orient cleanly toward the portal camera rather than a faraway main camera.</summary>
    public static Vector3 NearestViewOrigin(Vector3 org, Vector3 viewOrigin, ReadOnlySpan<ParticleView> extraViews)
    {
        if (extraViews.Length == 0)
            return viewOrigin;
        Vector3 best = viewOrigin;
        float bestDistSq = Vector3.DistanceSquared(org, viewOrigin);
        for (int i = 0; i < extraViews.Length; i++)
        {
            float d = Vector3.DistanceSquared(org, extraViews[i].Origin);
            if (d < bestDistSq)
            {
                bestDistSq = d;
                best = extraViews[i].Origin;
            }
        }
        return best;
    }

    /// <summary>
    /// The spark as a centred parallelogram: the quad's corners are <c>org ± along ± across</c>.
    /// <para><paramref name="along"/> is half the streak: <c>normalize(vel) · max(stretch · 0.04 · |vel|,
    /// size · 0.5)</c> — DarkPlaces uses the stretch factor as it is (zero or negative falls to the
    /// <c>size · 0.5</c> floor), and the length follows the CURRENT speed, so a spark shortens as air
    /// friction slows it.</para>
    /// <para><paramref name="across"/> is half the width: <c>size</c> along
    /// <c>normalize(along × (viewOrigin − org))</c> — perpendicular to the streak and to the line from the
    /// spark to the EYE, which is what keeps a spark at the edge of the screen as wide as one in the middle.
    /// (DarkPlaces takes that perpendicular at each END of the streak; one instanced quad can hold only one,
    /// taken here at the centre. The two differ by the angle the streak subtends at the eye.)</para>
    /// Returns false for a spark with no velocity or one aimed exactly at the eye (DarkPlaces draws a
    /// degenerate quad there too).
    /// </summary>
    public static bool SparkAxes(Vector3 org, Vector3 vel, float size, float stretch, Vector3 viewOrigin,
        out Vector3 along, out Vector3 across)
    {
        along = across = default;
        float len = vel.Length();
        if (!(len > 0f))
            return false;
        Vector3 up = vel / len;
        float lenfactor = stretch * 0.04f * len;
        if (lenfactor < size * 0.5f)
            lenfactor = size * 0.5f;
        Vector3 right = Vector3.Cross(up, viewOrigin - org);
        float rl = right.Length();
        if (!(rl > 1e-12f))
            return false;
        along = up * lenfactor;
        across = right * (size / rl);
        return true;
    }
}
