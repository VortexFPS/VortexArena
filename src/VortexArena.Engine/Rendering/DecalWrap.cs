using System;
using System.Collections.Generic;
using System.Numerics;

namespace VortexArena.Engine.Rendering;

/// <summary>
/// Cuts a mark (a bullet hole, a scorch, a blood stain) out of the surfaces around an impact and lays the
/// mark's picture over them, so it bends round corners like paint instead of being cast through them like a
/// slide projector. Quake space, no Godot: the client draws the result, the tests measure it.
///
/// <para><b>The picture.</b> A flat projection reads the picture at the point's place in the impact plane. On a
/// surface that stands at an angle to that plane every point up the surface has nearly the same place, so the
/// picture smears into streaks. Here each triangle is unrolled first. A surface at angle θ to the impact plane
/// that has climbed (or dropped) <c>a</c> from it has really travelled <c>a / sin θ</c>, and the unrolled place is
/// the flat place moved by <c>-t·a·tan(θ/2)</c>, where <c>t</c> is the surface normal's direction in the plane.
/// That is exact for a surface that meets the impact plane, is the same on both sides of the fold (no seam), is
/// linear over a triangle (so the GPU's own interpolation is right) and is no change at all for θ = 0.</para>
///
/// <para><b>What takes the mark.</b> Surfaces facing away from the impact do not: the far side of a grate or a
/// thin wall, the back of a post. Strength fades smoothly with the angle and with the distance from the plane.</para>
/// </summary>
public sealed class DecalWrap
{
    /// <summary>One corner of the output triangles.</summary>
    public readonly record struct Corner(Vector3 Position, Vector2 Uv, float Strength);

    /// <summary>The mark: where, facing which way, how big, how strong.</summary>
    /// <param name="Origin">The impact point.</param>
    /// <param name="Normal">Unit normal of the surface that was hit, out of the wall.</param>
    /// <param name="Right">Unit in-plane axis of the picture's u.</param>
    /// <param name="Up">Unit in-plane axis of the picture's v.</param>
    /// <param name="HalfU">Half the mark's length along <paramref name="Right"/>.</param>
    /// <param name="HalfV">Half the mark's length along <paramref name="Up"/>.</param>
    /// <param name="Depth">How far either side of the impact plane the mark reaches.</param>
    /// <param name="Intensity">Strength before the falloffs. Above 1 it widens the full-strength middle.</param>
    public readonly record struct Mark(Vector3 Origin, Vector3 Normal, Vector3 Right, Vector3 Up,
        float HalfU, float HalfV, float Depth, float Intensity);

    /// <summary>
    /// False gives DarkPlaces' own result (R_DecalSystem_SplatTriangle): a flat projection that marks every
    /// triangle in the box whichever way it faces. A session shown the way DarkPlaces draws asks for that.
    /// </summary>
    public bool Unroll { get; set; } = true;

    /// <summary>Also mark surfaces whose winding faces away (a grate or banner drawn from both sides).</summary>
    public bool BothSides { get; set; }

    private const float FadeFrom = 0.05f;   // cosine of the surface's angle to the mark: full strength above
    private const float FadeTo = -0.35f;    // nothing at or below

    private readonly List<Corner> _corners = new(96);
    private Vector3[] _a = new Vector3[32], _b = new Vector3[32];
    private Mark _mark;

    /// <summary>The triangles so far, three corners each. Wound so that the cross product of the edges faces out.</summary>
    public IReadOnlyList<Corner> Corners => _corners;

    public int TriangleCount => _corners.Count / 3;

    public Corner this[int i] => _corners[i];

    public void Begin(in Mark mark)
    {
        _mark = mark;
        _corners.Clear();
    }

    /// <summary>
    /// An in-plane frame for a mark. <paramref name="along"/> (any length, may be zero) is the direction the
    /// picture's u axis should follow, for a smear; without it the frame is turned by <paramref name="roll"/>.
    /// </summary>
    public static (Vector3 Right, Vector3 Up) Frame(Vector3 normal, Vector3 along, float roll)
    {
        Vector3 flat = along - normal * Vector3.Dot(along, normal);
        if (flat.LengthSquared() > 1e-6f)
        {
            Vector3 r = Vector3.Normalize(flat);
            return (r, Vector3.Cross(normal, r));
        }
        Vector3 seed = MathF.Abs(normal.Z) > 0.95f ? Vector3.UnitX : Vector3.UnitZ;
        Vector3 right = Vector3.Normalize(Vector3.Cross(seed, normal));
        Vector3 up = Vector3.Cross(normal, right);
        if (roll == 0f)
            return (right, up);
        (float s, float c) = MathF.SinCos(roll);
        return (right * c + up * s, up * c - right * s);
    }

    /// <summary>How much of the mark a surface takes for its angle alone. <paramref name="cosine"/> is the dot
    /// product of the two normals: 1 parallel, 0 square to it, negative facing away.</summary>
    public static float AngleStrength(float cosine)
    {
        float t = Math.Clamp((cosine - FadeTo) / (FadeFrom - FadeTo), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    public void AddTriangle(Vector3 p0, Vector3 p1, Vector3 p2)
    {
        Vector3 n = Vector3.Cross(p1 - p0, p2 - p0);
        float len = n.Length();
        if (len < 1e-6f)
            return;
        _a[0] = p0;
        _a[1] = p1;
        _a[2] = p2;
        Add(3, n / len);
    }

    /// <summary>Add a flat convex polygon with its outward unit normal.</summary>
    public void AddPolygon(IReadOnlyList<Vector3> points, Vector3 normal)
    {
        if (points.Count < 3)
            return;
        Reserve(points.Count + 12);
        for (int i = 0; i < points.Count; i++)
            _a[i] = points[i];
        Add(points.Count, normal);
    }

    private void Reserve(int n)
    {
        if (_a.Length >= n)
            return;
        Array.Resize(ref _a, n);
        Array.Resize(ref _b, n);
    }

    private void Add(int count, Vector3 m)
    {
        ref readonly Mark k = ref _mark;
        float cosine = Vector3.Dot(m, k.Normal);
        if (Unroll && BothSides && cosine < 0f)
        {
            m = -m;
            cosine = -cosine;
        }

        float strength = 1f;
        Vector3 shift = default;    // unrolled place = flat place + shift * (distance from the plane)
        if (Unroll)
        {
            strength = AngleStrength(cosine);
            if (strength <= 0f)
                return;
            Vector3 t = m - k.Normal * cosine;
            float sine = t.Length();
            if (sine > 1e-4f)
                shift = t * (-1f / (1f + cosine));      // t/sin · tan(θ/2), and tan(θ/2) = sin/(1+cos)
        }

        count = Clip(count, k.Normal, k.Depth);
        count = Clip(count, -k.Normal, k.Depth);
        if (count < 3)
            return;

        // The back of a post standing on the marked floor faces away from the impact though it is square to it.
        if (Unroll && cosine < 0.7f)
        {
            Vector3 centre = default;
            for (int i = 0; i < count; i++)
                centre += _a[i];
            centre = centre / count - k.Origin;
            if (Vector3.Dot(centre, k.Normal) > 0.02f * k.Depth && Vector3.Dot(centre, m) > 0.5f)
                return;
        }

        // The unrolled place is linear in the point, so its four limits are planes too.
        Vector3 su = k.Right + k.Normal * Vector3.Dot(shift, k.Right);
        Vector3 sv = k.Up + k.Normal * Vector3.Dot(shift, k.Up);
        count = Clip(count, su, k.HalfU);
        count = Clip(count, -su, k.HalfU);
        count = Clip(count, sv, k.HalfV);
        count = Clip(count, -sv, k.HalfV);
        if (count < 3)
            return;

        bool flip = Vector3.Dot(Vector3.Cross(_a[1] - _a[0], _a[2] - _a[0]), m) < 0f;
        Corner c0 = Finish(_a[0], su, sv, strength);
        Corner last = Finish(_a[1], su, sv, strength);
        for (int i = 2; i < count; i++)
        {
            Corner next = Finish(_a[i], su, sv, strength);
            if (Vector3.Cross(last.Position - c0.Position, next.Position - c0.Position).LengthSquared() > 1e-8f)
            {
                _corners.Add(c0);
                _corners.Add(flip ? next : last);
                _corners.Add(flip ? last : next);
            }
            last = next;
        }
    }

    private Corner Finish(Vector3 p, Vector3 su, Vector3 sv, float strength)
    {
        ref readonly Mark k = ref _mark;
        Vector3 d = p - k.Origin;
        var uv = new Vector2(Vector3.Dot(d, su) / (2f * k.HalfU) + 0.5f, Vector3.Dot(d, sv) / (2f * k.HalfV) + 0.5f);
        // R_DecalSystem_SplatTriangle's falloff: the edge of the box never shows as a line.
        float away = MathF.Abs(Vector3.Dot(d, k.Normal)) / k.Depth;
        return new Corner(p, Vector2.Clamp(uv, Vector2.Zero, Vector2.One),
            Math.Clamp(k.Intensity * (1f - away), 0f, 1f) * strength);
    }

    // Keep the part of the polygon in _a with dot(p - origin, axis) <= limit.
    private int Clip(int count, Vector3 axis, float limit)
    {
        if (count < 3)
            return 0;
        Reserve(count + 2);
        Vector3 org = _mark.Origin;
        int kept = 0;
        Vector3 from = _a[count - 1];
        float df = Vector3.Dot(from - org, axis) - limit;
        for (int i = 0; i < count; i++)
        {
            Vector3 to = _a[i];
            float dt = Vector3.Dot(to - org, axis) - limit;
            if ((df <= 0f) != (dt <= 0f))
                _b[kept++] = from + (to - from) * (df / (df - dt));
            if (dt <= 0f)
                _b[kept++] = to;
            from = to;
            df = dt;
        }
        (_a, _b) = (_b, _a);
        return kept;
    }
}
