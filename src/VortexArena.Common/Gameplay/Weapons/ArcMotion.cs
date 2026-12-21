using System.Numerics;

namespace VortexArena.Common.Gameplay;

/// <summary>History belongs to the firing slot, never to the shared weapon definition.</summary>
public sealed class ArcMotion
{
    public const int MaxSegments = 20;
    public const float Ripple = 1.8f;
    private readonly (float Time, Vector3 Aim)[] _history = new (float, Vector3)[40];
    private int _head, _count;

    public void Push(Vector3 aim, float time, bool reset)
    {
        if (reset || time < _history[_head].Time) _count = 0;
        _head = (_head + 1) % _history.Length;
        _history[_head] = (time, aim);
        _count = System.Math.Min(_count + 1, _history.Length);
    }

    private Vector3 Delayed(float delay)
    {
        var next = _history[_head];
        float when = next.Time - delay;
        for (int i = 1; i < _count; i++)
        {
            var prev = _history[(_head - i + _history.Length) % _history.Length];
            if (when >= prev.Time && next.Time > prev.Time)
                return Vector3.Lerp(prev.Aim, next.Aim, (when - prev.Time) / (next.Time - prev.Time));
            next = prev;
        }
        return next.Aim;
    }

    // Keep the old quadratic's final SAMPLE, including the original fractional segment divisor.
    // Adding more collision checks must never round a short sweep back up to full weapon range.
    public static float Reach(Vector3 aim, Vector3 lag, float range, float tightness, float segments)
    {
        float t = MathF.Floor(segments) / segments;
        float control = System.Math.Clamp(1f - tightness, .001f, 1f);
        return range * (lag * (t * t) + aim * (2f * control * t * (1f - t))).Length();
    }

    public Vector3 Offset(float distance, in Arc.BeamBalance beam)
    {
        var (time, aim) = _history[_head];
        float fraction = distance / MathF.Max(beam.Range, 1f);
        float delay = fraction * System.Math.Clamp(.174f * 8f / MathF.Max(beam.ReturnSpeed, .01f), 0f, .25f);
        Vector3 past = Delayed(delay);
        Vector3 delta = past + .13f * (past - Delayed(1.58f * delay)) - aim;
        float limit = System.Math.Clamp(beam.MaxAngle * MathF.PI / 180f, 0f, .99f);
        if (delta.LengthSquared() > limit * limit) delta = Vector3.Normalize(delta) * limit;
        Vector3 dir = Vector3.Normalize(aim + delta);

        // Two travelling waves, bounded even when they line up. Renormalizing keeps the
        // collision point on its original range sphere. Branches are entirely client-side.
        Vector3 side = Vector3.Normalize(Vector3.Cross(dir, MathF.Abs(dir.Z) < .95f ? Vector3.UnitZ : Vector3.UnitY));
        Vector3 up = Vector3.Cross(side, dir);
        float phase = distance * .024f - time * 24f;
        var (s, c) = MathF.SinCos(phase);
        var (s2, c2) = MathF.SinCos(phase * 1.59f);
        Vector3 drift = side * (.69f * s + .31f * c2) + up * (.69f * c + .31f * s2);
        return distance * Vector3.Normalize(dir + drift * (Ripple / MathF.Max(160f, distance)));
    }
}

/// <summary>One continuous portion of the actual hit trace. Portal crossings start new portions.</summary>
public sealed record ArcPath(int Shooter, int Slot, int Section, Vector3[] Points);
