using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    private readonly record struct SweepProfileLoop(Vector2[] Points, bool SmoothNormals);

    /// <summary>
    /// A section drawn for one wall, in place of a stock profile. Depth and height run from 0 to 1, counter-clockwise,
    /// and <paramref name="Paint"/> colours the strip between two neighbouring points.
    /// </summary>
    internal sealed record DecorSweepSection(Vector2[] Points, float Relief, Func<Vector2, Vector2, Vector4> Paint);

    /// <summary>
    /// Extrude a named 2D cross-section profile cleanly along a 3D polyline run with mitered corners,
    /// ear-clipped end caps, outward-wound triangles, and continuous world-unit UVs.
    /// </summary>
    /// <param name="profileId">One of <see cref="SweepProfileIds"/>.</param>
    /// <param name="polyline">Ordered 3D points along the host edge/wall run (at least 2 distinct points).</param>
    /// <param name="wallNormal">Outward normal of the host surface at the start of the polyline.</param>
    /// <param name="reliefDepth">Maximum outward extrusion depth along the surface normal (Quake units).</param>
    /// <param name="height">Profile cross-section height along the perpendicular up direction (Quake units).</param>
    /// <param name="materialName">Material assigned to the returned mesh.</param>
    /// <param name="colorGrade">Optional colour grade attached to the mesh.</param>
    /// <param name="uvScale">Texture repeats per world unit (default 1/64).</param>
    /// <param name="closedLoop">True to miter-join the last point back to the first point.</param>
    /// <param name="capEnds">True to emit start and end caps on open polylines.</param>
    /// <param name="profileUpHint">Optional reference up axis for orienting profile height (defaults to world +Z).</param>
    /// <param name="startJoin">Optional adjacent wall normal at a supported start joint.</param>
    /// <param name="endJoin">Optional adjacent wall normal at a supported end joint.</param>
    /// <param name="textureOffset">World distance already covered by adjoining trim.</param>
    /// <param name="verticalSection">On a ramp fascia, keep the cut plumb to meet level trim.</param>
    /// <param name="startOut">Exact mitre at the start, in place of <paramref name="startJoin"/>.</param>
    /// <param name="endOut">Exact mitre at the end, in place of <paramref name="endJoin"/>.</param>
    /// <param name="returnStart">Turn the section back into the wall at the start.</param>
    /// <param name="returnEnd">Turn the section back into the wall at the end.</param>
    /// <param name="skirt">How far the front face continues below the lower edge, to close over stair treads.</param>
    public static DecorMeshData GenerateSweep(
        string profileId,
        IReadOnlyList<Vector3> polyline,
        Vector3 wallNormal,
        float reliefDepth,
        float height,
        string materialName = "",
        DecorColorGrade? colorGrade = null,
        float uvScale = 1f / 64f,
        bool closedLoop = false,
        bool capEnds = true,
        Vector3? profileUpHint = null,
        Vector3? startJoin = null, Vector3? endJoin = null, float textureOffset = 0,
        bool verticalSection = false,
        Vector3? startOut = null, Vector3? endOut = null, bool returnStart = false, bool returnEnd = false,
        float skirt = 0) => Sweep(profileId, polyline, wallNormal, reliefDepth, height, materialName, colorGrade, uvScale, closedLoop,
            capEnds, profileUpHint, startJoin, endJoin, textureOffset, verticalSection, startOut, endOut, returnStart, returnEnd, skirt, null);

    /// <summary>The same sweep with a section of its own.</summary>
    internal static DecorMeshData GenerateSweep(DecorSweepSection section, Vector3 a, Vector3 b, Vector3 wallNormal, float height,
        string materialName, DecorColorGrade colorGrade, float uvScale, float textureOffset, bool verticalSection,
        Vector3? startOut, Vector3? endOut, bool returnStart, bool returnEnd) =>
        Sweep(WainscotProfile, [a, b], wallNormal, section.Relief, height, materialName, colorGrade, uvScale, false, true, Vector3.UnitZ,
            null, null, textureOffset, verticalSection, startOut, endOut, returnStart, returnEnd, 0, section);

    /// <summary>Stock name of the wainscot. Its real section depends on the wall order.</summary>
    internal const string WainscotProfile = "wainscot";

    private static DecorMeshData Sweep(
        string profileId, IReadOnlyList<Vector3> polyline, Vector3 wallNormal, float reliefDepth, float height,
        string materialName, DecorColorGrade? colorGrade, float uvScale, bool closedLoop, bool capEnds, Vector3? profileUpHint,
        Vector3? startJoin, Vector3? endJoin, float textureOffset, bool verticalSection, Vector3? startOut, Vector3? endOut,
        bool returnStart, bool returnEnd, float skirt, DecorSweepSection? section)
    {
        ArgumentNullException.ThrowIfNull(polyline);
        if (!IsKnownSweepProfile(profileId))
            throw new ArgumentException($"Unknown sweep profile '{profileId}'.", nameof(profileId));

        var mesh = new DecorMeshData
        {
            MaterialName = materialName ?? string.Empty,
            ColorGrade = colorGrade ?? DecorColorGrade.Identity,
            IsSoft = false,
            IsGlass = false,
        };

        if (!float.IsFinite(reliefDepth) || reliefDepth <= 1e-4f
            || !float.IsFinite(height) || height <= 1e-4f
            || !float.IsFinite(uvScale) || uvScale <= 0f)
        {
            return mesh;
        }

        // Deduplicate consecutive identical points
        var pts = new List<Vector3>(polyline.Count);
        for (int i = 0; i < polyline.Count; i++)
        {
            Vector3 p = polyline[i];
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z))
                return mesh;
            if (pts.Count == 0 || Vector3.DistanceSquared(pts[^1], p) > 1e-6f)
                pts.Add(p);
        }
        if (closedLoop && pts.Count >= 2 && Vector3.DistanceSquared(pts[0], pts[^1]) <= 1e-6f)
            pts.RemoveAt(pts.Count - 1);

        if (pts.Count < 2 || (closedLoop && pts.Count < 3))
            return mesh;

        // A return is one more outside corner, set back from the end by the depth of the section.
        Vector3 startTurn = Vector3.Zero, endTurn = Vector3.Zero;
        if (closedLoop) returnStart = returnEnd = false;
        if (returnStart && Turn(pts[0] - pts[1]) is { } st && Vector3.Distance(pts[0], pts[1]) > st.Length() * reliefDepth * 1.05f)
        {
            startTurn = st;
            pts[0] -= st * reliefDepth;
            textureOffset += st.Length() * reliefDepth;
        }
        if (returnEnd && Turn(pts[^1] - pts[^2]) is { } et && Vector3.Distance(pts[^1], pts[^2]) > et.Length() * reliefDepth * 1.05f)
        {
            endTurn = et;
            pts[^1] -= et * reliefDepth;
        }
        static Vector3? Turn(Vector3 d)
        {
            float flat = MathF.Sqrt(d.X * d.X + d.Y * d.Y);
            return flat < .01f ? null : d / flat;
        }

        int stationCount = pts.Count;
        int segCount = closedLoop ? stationCount : stationCount - 1;

        // Compute segment tangents and arc-length coordinates
        var segDirs = new Vector3[segCount];
        var arcLengths = new float[stationCount + (closedLoop ? 1 : 0)];
        for (int s = 0; s < segCount; s++)
        {
            Vector3 delta = pts[(s + 1) % stationCount] - pts[s];
            float len = delta.Length();
            segDirs[s] = len > 1e-6f ? delta / len : Vector3.UnitX;
            arcLengths[s + 1] = arcLengths[s] + len;
        }

        // Establish stable up axis and side handedness from the first segment and wallNormal
        Vector3 t0 = segDirs[0];
        Vector3 n0 = wallNormal - t0 * Vector3.Dot(wallNormal, t0);
        if (n0.LengthSquared() < 1e-8f)
        {
            Vector3 fallbackN = MathF.Abs(t0.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
            n0 = fallbackN - t0 * Vector3.Dot(fallbackN, t0);
        }
        n0 = Vector3.Normalize(n0);

        Vector3 upRef = profileUpHint ?? (MathF.Abs(t0.Z) < 0.9f ? Vector3.UnitZ : Vector3.UnitX);
        Vector3 upAxis = Vector3.Cross(t0, n0);
        if (upAxis.LengthSquared() < 1e-8f)
            upAxis = SafeNormalize(upRef, Vector3.UnitZ);
        else
            upAxis = Vector3.Normalize(upAxis);

        float sideSign = 1f;
        if (Vector3.Dot(upAxis, upRef) < 0f)
        {
            upAxis = -upAxis;
            sideSign = -1f;
        }

        // Per-segment outward normal orthogonal to segment tangent and upAxis
        var segNormals = new Vector3[segCount];
        for (int s = 0; s < segCount; s++)
        {
            Vector3 sn = Vector3.Cross(upAxis, segDirs[s]) * sideSign;
            segNormals[s] = sn.LengthSquared() > 1e-8f ? Vector3.Normalize(sn) : n0;
        }

        // Per-station miter vectors (clamped so acute corners never spike excessively)
        var stationOut = new Vector3[stationCount];
        var stationUp = new Vector3[stationCount];
        for (int i = 0; i < stationCount; i++)
        {
            stationUp[i] = verticalSection ? Vector3.UnitZ : upAxis;
            if (!closedLoop && i == 0)
            {
                stationOut[i] = startTurn != Vector3.Zero ? segNormals[0] + startTurn : startOut is { } cut ? cut : startJoin is { } first ? DecorWallLayout.Miter(wallNormal, first, reliefDepth, arcLengths[1]) : segNormals[0];
            }
            else if (!closedLoop && i == stationCount - 1)
            {
                stationOut[i] = endTurn != Vector3.Zero ? segNormals[^1] + endTurn : endOut is { } cut ? cut : endJoin is { } last ? DecorWallLayout.Miter(segCount == 1 ? wallNormal : segNormals[^1], last, reliefDepth, arcLengths[^1] - arcLengths[^2]) : segNormals[^1];
            }
            else
            {
                Vector3 prevN = segNormals[(i - 1 + segCount) % segCount];
                Vector3 nextN = segNormals[i % segCount];
                Vector3 bisector = prevN + nextN;
                if (bisector.LengthSquared() < 1e-6f)
                {
                    stationOut[i] = nextN;
                }
                else
                {
                    Vector3 miterDir = Vector3.Normalize(bisector);
                    float cosHalf = MathF.Max(0.4f, Vector3.Dot(miterDir, nextN));
                    float miterScale = MathF.Min(2.5f, 1f / cosHalf);
                    stationOut[i] = miterDir * miterScale;
                }
            }
        }

        bool isBio = string.Equals(profileId, "bio_tendril", StringComparison.OrdinalIgnoreCase);
        SweepProfileLoop[] loops = section is { } own ? [new(own.Points, false)] : BuildSweepProfile(profileId);

        for (int l = 0; l < loops.Length; l++)
        {
            SweepProfileLoop loop = loops[l];
            if (skirt > .01f && loop.Points.Count(p => p.Y < .001f) >= 2)
                loop = loop with { Points = Array.ConvertAll(loop.Points, p => p.Y < .001f ? p with { Y = -skirt / height } : p) };
            Vector2[] profile = loop.SmoothNormals || section != null ? loop.Points :
                RoundOutline(loop.Points, new(reliefDepth,height), .76f, molding: true);
            int pCount = profile.Length;

            // Precompute profile perimeter arc coordinates & 2D outward edge/vertex normals
            var profArc = new float[pCount + 1];
            var edgeNormals2D = new Vector2[pCount];
            for (int k = 0; k < pCount; k++)
            {
                Vector2 a = new(profile[k].X * reliefDepth, profile[k].Y * height);
                Vector2 b = new(profile[(k + 1) % pCount].X * reliefDepth, profile[(k + 1) % pCount].Y * height);
                Vector2 e = b - a;
                float eLen = e.Length();
                profArc[k + 1] = profArc[k] + eLen;
                // CCW profile loop -> outward 2D normal is (e.Y, -e.X)
                edgeNormals2D[k] = eLen > 1e-6f ? new Vector2(e.Y / eLen, -e.X / eLen) : Vector2.UnitX;
            }

            var vertNormals2D = new Vector2[pCount];
            for (int k = 0; k < pCount; k++)
            {
                Vector2 nPrev = edgeNormals2D[(k - 1 + pCount) % pCount];
                Vector2 nCurr = edgeNormals2D[k];
                Vector2 sum = nPrev + nCurr;
                vertNormals2D[k] = sum.LengthSquared() > 1e-6f ? Vector2.Normalize(sum) : nCurr;
            }

            Vector3 EvalPoint(int stIdx, float arcPos, Vector2 pNorm)
            {
                float depthMod = 1f;
                if (isBio && pNorm.X > 0.05f)
                {
                    // Gentle deterministic organic rib undulation strictly within [0.82, 1.0] * reliefDepth
                    depthMod = 0.91f + 0.09f * MathF.Sin(Vector3.Dot(pts[stIdx], new Vector3(.14f, .12f, .09f)));
                }
                float d = pNorm.X * reliefDepth * depthMod;
                float h = pNorm.Y * height;
                return pts[stIdx] + stationOut[stIdx] * d + stationUp[stIdx] * h;
            }

            // Extrude segments
            for (int s = 0; s < segCount; s++)
            {
                int i0 = s;
                int i1 = (s + 1) % stationCount;
                float u0 = (textureOffset + arcLengths[s]) * uvScale;
                float u1 = (textureOffset + arcLengths[s + 1]) * uvScale;
                Vector3 segN = segNormals[s];
                // Dual basis for the sheared cross section on a sloped wall.
                Vector3 segU = verticalSection ? upAxis / Math.Max(.01f, upAxis.Z) : upAxis;

                for (int k = 0; k < pCount; k++)
                {
                    int kNext = (k + 1) % pCount;
                    Vector3 a0 = EvalPoint(i0, arcLengths[s], profile[k]);
                    Vector3 a1 = EvalPoint(i1, arcLengths[s + 1], profile[k]);
                    Vector3 b1 = EvalPoint(i1, arcLengths[s + 1], profile[kNext]);
                    Vector3 b0 = EvalPoint(i0, arcLengths[s], profile[kNext]);

                    float v0 = profArc[k] * uvScale;
                    float v1 = profArc[k + 1] * uvScale;

                    if (loop.SmoothNormals)
                    {
                        Vector2 vn0 = vertNormals2D[k];
                        Vector2 vn1 = vertNormals2D[kNext];
                        Vector3 nA = SafeNormalize(segN * vn0.X + segU * vn0.Y, segN);
                        Vector3 nB = SafeNormalize(segN * vn1.X + segU * vn1.Y, segN);
                        AddTriangle(mesh, a0, a1, b1, nA, nA, nB, new(u0, v0), new(u1, v0), new(u1, v1), White, White, White);
                        AddTriangle(mesh, a0, b1, b0, nA, nB, nB, new(u0, v0), new(u1, v1), new(u0, v1), White, White, White);
                    }
                    else
                    {
                        Vector2 en = edgeNormals2D[k];
                        Vector3 faceHint = SafeNormalize(segN * en.X + segU * en.Y, segN);
                        // Dark coves under a projecting lip and bright upper arrises. Each
                        // edge follows the same endpoint miter as the main sweep.
                        float depth = (profile[k].X + profile[kNext].X) * .5f;
                        float tone = Math.Clamp(.25f + depth * .57f + en.Y * .32f, .14f, 1);
                        var tint = section?.Paint(profile[k], profile[kNext]) ?? new Vector4(tone, tone, tone, 1);
                        AddFlatQuad(mesh, a0, a1, b1, b0, faceHint,
                            new(u0, v0), new(u1, v0), new(u1, v1), new(u0, v1), tint);
                    }
                }
            }

            // The turned ends, each a short length of the same section at right angles.
            for (int end = 0; end < 2; end++)
            {
                var turn = end == 0 ? startTurn : endTurn;
                if (turn == Vector3.Zero) continue;
                int at = end == 0 ? 0 : stationCount - 1;
                float side = end == 0 ? -1 : 1, u = (textureOffset + arcLengths[at]) * uvScale;
                var outward = turn with { Z = 0 };
                Vector3 OnWall(Vector2 q) => pts[at] + turn * (q.X * reliefDepth) + stationUp[at] * (q.Y * height);
                for (int k = 0; k < pCount; k++)
                {
                    Vector2 a = profile[k], b = profile[(k + 1) % pCount];
                    if (a.X < .001f && b.X < .001f) continue;
                    Vector3 a0 = EvalPoint(at, 0, a), b0 = EvalPoint(at, 0, b), a1 = OnWall(a), b1 = OnWall(b);
                    float ua = u + side * a.X * reliefDepth * uvScale, ub = u + side * b.X * reliefDepth * uvScale;
                    float v0 = profArc[k] * uvScale, v1 = profArc[k + 1] * uvScale;
                    if (loop.SmoothNormals)
                    {
                        Vector2 va = vertNormals2D[k], vb = vertNormals2D[(k + 1) % pCount];
                        Vector3 nA = SafeNormalize(outward * va.X + stationUp[at] * va.Y, outward);
                        Vector3 nB = SafeNormalize(outward * vb.X + stationUp[at] * vb.Y, outward);
                        AddTriangle(mesh, a0, a1, b1, nA, nA, nB, new(u, v0), new(ua, v0), new(ub, v1), White, White, White);
                        AddTriangle(mesh, a0, b1, b0, nA, nB, nB, new(u, v0), new(ub, v1), new(u, v1), White, White, White);
                    }
                    else
                    {
                        Vector2 en = edgeNormals2D[k];
                        float tone = Math.Clamp(.25f + (a.X + b.X) * .285f + en.Y * .32f, .14f, 1);
                        AddFlatQuad(mesh, a0, a1, b1, b0, SafeNormalize(outward * en.X + stationUp[at] * en.Y, outward),
                            new(u, v0), new(ua, v0), new(ub, v1), new(u, v1), section?.Paint(a, b) ?? new(tone, tone, tone, 1));
                    }
                }
            }

            // Start & end caps for open sweeps
            if (!closedLoop && capEnds && (startTurn == Vector3.Zero || endTurn == Vector3.Zero))
            {
                var scaled2D = new Vector2[pCount];
                for (int k = 0; k < pCount; k++)
                    scaled2D[k] = new Vector2(profile[k].X * reliefDepth, profile[k].Y * height);

                List<(int A, int B, int C)> capTris = TriangulateSimplePolygon2D(scaled2D);
                var face = section?.Paint(profile[^2], profile[^1]) ?? White;

                Vector3 startNormal = SafeNormalize(Vector3.Cross(stationUp[0], stationOut[0]) * sideSign, -segDirs[0]);
                Vector3 endNormal = SafeNormalize(Vector3.Cross(stationOut[^1], stationUp[^1]) * sideSign, segDirs[^1]);
                int lastStation = stationCount - 1;

                for (int t = 0; t < capTris.Count; t++)
                {
                    (int ia, int ib, int ic) = capTris[t];
                    Vector2 uva = scaled2D[ia] * uvScale;
                    Vector2 uvb = scaled2D[ib] * uvScale;
                    Vector2 uvc = scaled2D[ic] * uvScale;

                    if (startTurn == Vector3.Zero) AddTriangle(mesh,
                        EvalPoint(0, arcLengths[0], profile[ia]),
                        EvalPoint(0, arcLengths[0], profile[ib]),
                        EvalPoint(0, arcLengths[0], profile[ic]),
                        startNormal, startNormal, startNormal,
                        uva, uvb, uvc, face, face, face);

                    if (endTurn == Vector3.Zero) AddTriangle(mesh,
                        EvalPoint(lastStation, arcLengths[lastStation], profile[ia]),
                        EvalPoint(lastStation, arcLengths[lastStation], profile[ic]),
                        EvalPoint(lastStation, arcLengths[lastStation], profile[ib]),
                        endNormal, endNormal, endNormal,
                        uva, uvc, uvb, face, face, face);
                }
            }
        }

        mesh.RecalculateBounds();
        return mesh;
    }

    /// <summary>
    /// Shades a chord of a bent moulding as part of the bend. Flat chords each catch the light at another angle, and one
    /// of them always glints like a mirror.
    /// </summary>
    internal static void RoundSweep(DecorMeshData mesh, Vector3 a, Vector3 b, Vector3 normal, Vector3 start, Vector3 end)
    {
        var along = b - a;
        float length = along.Length();
        if (length < .01f || start == normal && end == normal) return;
        along /= length;
        for (int i = 0; i < mesh.Normals.Count; i++)
        {
            var facing = Vector3.Normalize(Vector3.Lerp(start, end, Math.Clamp(Vector3.Dot(mesh.Vertices[i] - a, along) / length, 0, 1)));
            float cos = normal.X * facing.X + normal.Y * facing.Y, sin = normal.X * facing.Y - normal.Y * facing.X;
            var n = mesh.Normals[i];
            mesh.Normals[i] = Vector3.Normalize(new(n.X * cos - n.Y * sin, n.X * sin + n.Y * cos, n.Z));
        }
    }

    private static SweepProfileLoop[] BuildSweepProfile(string profileId) => profileId.ToLowerInvariant() switch
    {
        "skirting_bevel" => new[]
        {
            new SweepProfileLoop(new Vector2[]
            {
                new(0.00f, 0.00f),
                new(1.00f, 0.00f),
                new(1.00f, 0.13f), new(0.83f, 0.20f),
                new(0.83f, 0.25f), new(0.96f, 0.30f),
                new(0.96f, 0.64f), new(0.86f, 0.68f),
                new(0.75f, 0.68f), new(0.75f, 0.78f),
                new(0.89f, 0.82f), new(0.89f, 0.89f),
                new(0.55f, 1.00f),
                new(0.00f, 1.00f),
            }, SmoothNormals: false),
        },

        "skirting_heavy" => new[]
        {
            new SweepProfileLoop(new Vector2[]
            {
                new(0.00f, 0.00f),
                new(1.00f, 0.00f),
                new(1.00f, 0.10f), new(0.81f, 0.17f),
                new(0.81f, 0.23f), new(0.94f, 0.27f),
                new(1.00f, 0.32f), new(1.00f, 0.45f),
                new(0.72f, 0.54f), new(0.72f, 0.68f),
                new(0.58f, 0.70f), new(0.58f, 0.74f), new(0.72f, 0.77f),
                new(0.72f, 0.84f),
                new(0.36f, 1.00f),
                new(0.00f, 1.00f),
            }, SmoothNormals: false),
        },

        "cornice_stepped" => new[]
        {
            new SweepProfileLoop(new Vector2[]
            {
                new(0.00f, 0.00f),
                new(0.34f, 0.00f),
                new(0.34f, 0.28f),
                new(0.68f, 0.34f),
                new(0.68f, 0.41f), new(0.54f, 0.46f),
                new(0.54f, 0.55f), new(0.78f, 0.61f),
                new(0.78f, 0.66f), new(1.00f, 0.72f),
                new(1.00f, 0.79f), new(0.86f, 0.82f),
                new(0.86f, 0.88f), new(1.00f, 0.91f),
                new(1.00f, 1.00f),
                new(0.00f, 1.00f),
            }, SmoothNormals: false),
        },

        "cornice_cove" => new[]
        {
            new SweepProfileLoop(BuildCorniceCovePoints(), SmoothNormals: false),
        },

        "pipe_single" => new[]
        {
            new SweepProfileLoop(BuildCircleLoop(0.55f, 0.50f, 0.45f, 0.45f, 8), SmoothNormals: true),
        },

        "pipe_twin" => new[]
        {
            new SweepProfileLoop(BuildCircleLoop(0.58f, 0.25f, 0.42f, 0.22f, 8), SmoothNormals: true),
            new SweepProfileLoop(BuildCircleLoop(0.58f, 0.75f, 0.42f, 0.22f, 8), SmoothNormals: true),
        },

        "cable_bundle" => new[]
        {
            new SweepProfileLoop(BuildCircleLoop(0.36f, 0.26f, 0.25f, 0.22f, 6), SmoothNormals: true),
            new SweepProfileLoop(BuildCircleLoop(0.36f, 0.74f, 0.25f, 0.22f, 6), SmoothNormals: true),
            new SweepProfileLoop(BuildCircleLoop(0.74f, 0.50f, 0.25f, 0.22f, 6), SmoothNormals: true),
        },

        "rail_bar" => new[]
        {
            new SweepProfileLoop(new Vector2[]
            {
                new(0.42f, 0.20f),
                new(0.90f, 0.20f),
                new(1.00f, 0.34f),
                new(1.00f, 0.66f),
                new(0.90f, 0.80f),
                new(0.42f, 0.80f),
                new(0.32f, 0.66f),
                new(0.32f, 0.34f),
            }, SmoothNormals: false),
        },

        // The plain form, for the kit browser. A solved wall brings its own section.
        "wainscot" => new[]
        {
            new SweepProfileLoop([new(0, 0), new(.28f, 0), new(.28f, .8f), new(.85f, .84f), new(.85f, .95f), new(.3f, 1), new(0, 1)], SmoothNormals: false),
        },

        "trim_strip" => new[]
        {
            new SweepProfileLoop(new Vector2[]
            {
                new(0.00f, 0.00f),
                new(0.84f, 0.00f),
                new(1.00f, 0.18f), new(1.00f, 0.33f),
                new(0.77f, 0.41f), new(0.77f, 0.59f),
                new(1.00f, 0.67f), new(1.00f, 0.82f),
                new(0.84f, 1.00f),
                new(0.00f, 1.00f),
            }, SmoothNormals: false),
        },

        "bio_tendril" => new[]
        {
            new SweepProfileLoop(new Vector2[]
            {
                new(0.00f, 0.14f),
                new(0.62f, 0.06f),
                new(0.96f, 0.26f),
                new(0.76f, 0.50f),
                new(1.00f, 0.74f),
                new(0.66f, 0.94f),
                new(0.00f, 0.86f),
            }, SmoothNormals: true),
        },

        "trim_gothic" => new[]
        {
            new SweepProfileLoop(new Vector2[]
            {
                new(0.00f, 0.00f),
                new(0.85f, 0.00f),
                new(1.00f, 0.22f),
                new(0.56f, 0.44f),
                new(0.96f, 0.64f),
                new(0.66f, 0.86f),
                new(0.28f, 1.00f),
                new(0.00f, 1.00f),
            }, SmoothNormals: false),
        },

        "trim_deco" => new[]
        {
            new SweepProfileLoop(new Vector2[]
            {
                new(0.00f, 0.00f),
                new(0.54f, 0.00f),
                new(0.54f, 0.18f),
                new(0.82f, 0.18f),
                new(0.82f, 0.36f),
                new(1.00f, 0.36f),
                new(1.00f, 0.64f),
                new(0.82f, 0.64f),
                new(0.82f, 0.82f),
                new(0.54f, 0.82f),
                new(0.54f, 1.00f),
                new(0.00f, 1.00f),
            }, SmoothNormals: false),
        },

        _ => throw new ArgumentException($"Unknown sweep profile '{profileId}'.", nameof(profileId)),
    };

    private static Vector2[] BuildCorniceCovePoints()
    {
        // Concave cove curve rising from (0.22, 0.0) up to (1.0, 0.82) around exterior center (1.0, 0.0),
        // then crown lip (1.0, 1.0) -> (0.0, 1.0). Strictly simple CCW polygon inside [0, 1] x [0, 1].
        const int arcSteps = 5;
        var pts = new List<Vector2>(arcSteps + 4) { new(0.00f, 0.00f) };
        for (int i = 0; i <= arcSteps; i++)
        {
            float t = (float)i / arcSteps;
            float angle = MathF.PI - t * (MathF.PI * 0.5f); // PI -> PI/2
            float x = 1.00f + 0.78f * MathF.Cos(angle);
            float y = 0.00f + 0.82f * MathF.Sin(angle);
            pts.Add(new Vector2(Math.Clamp(x, 0f, 1f), Math.Clamp(y, 0f, 1f)));
        }
        pts.Add(new Vector2(1.00f, 1.00f));
        pts.Add(new Vector2(0.00f, 1.00f));
        return pts.ToArray();
    }

    private static Vector2[] BuildCircleLoop(float cx, float cy, float rx, float ry, int sides)
    {
        var pts = new Vector2[sides];
        for (int i = 0; i < sides; i++)
        {
            float a = (2f * MathF.PI * i) / sides;
            pts[i] = new Vector2(cx + rx * MathF.Cos(a), cy + ry * MathF.Sin(a));
        }
        return pts;
    }
}
