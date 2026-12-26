using System.Numerics;

namespace VortexArena.Decor;

/// <summary>The mounted line of one base or coping moulding, kept while a map is being solved.</summary>
internal sealed record DecorTrimSpan(Vector3 A, Vector3 B, Vector3 Normal, float Height, float Relief, string Profile,
    bool Head, string Material, DecorColorGrade Grade, float Scale, float Offset, Vector3? StartJoin, Vector3? EndJoin)
{
    public Vector3 Along => Vector3.Normalize(B - A);
    public float Length => Vector3.Distance(A, B);
    /// <summary>The end turns back into the wall.</summary>
    public bool ReturnStart { get; init; }
    public bool ReturnEnd { get; init; }
}

/// <summary>How one end of a moulding finishes.</summary>
public enum DecorTrimEnd
{
    /// <summary>Mitred into, or carried straight on by, the next length.</summary>
    Joined,
    /// <summary>Dies into a wall, a column or another solid.</summary>
    Butted,
    /// <summary>Meets another length of a different section, height or colour.</summary>
    Mismatched,
    /// <summary>The wall itself ends here and nothing carries the line round the corner.</summary>
    Corner,
    /// <summary>The wall carries on past the end with the same edge to follow.</summary>
    Dead,
    /// <summary>The wall carries on but its top or bottom edge changes level.</summary>
    Step,
    /// <summary>Covered by a frame, screen or other fitted piece.</summary>
    Framed,
    /// <summary>Turns back into the wall where the edge it follows stops, or where the wall beyond has no room for it.</summary>
    Returned,
    /// <summary>Turns back into the wall although the wall and its edge go on.</summary>
    Interrupted,
}

/// <summary>Classifies the free ends of all base and coping mouldings of a solved map.</summary>
public static class DecorTrimAudit
{
    public readonly record struct End(string PieceId, int RoomId, bool Head, Vector3 Position, Vector3 Outward, DecorTrimEnd Kind);

    public static List<End> Measure(DecorSolution solution, DecorFieldSampler fields) => Measure(solution.Pieces, fields);

    internal static List<End> Measure(IReadOnlyList<DecorSolvedPiece> pieces, DecorFieldSampler fields)
    {
        var ends = new List<End>();
        var bins = new Dictionary<(int, int, int), List<(DecorSolvedPiece Piece, bool Start)>>();
        static (int, int, int) Key(Vector3 p) =>
            ((int)MathF.Floor(p.X / 16), (int)MathF.Floor(p.Y / 16), (int)MathF.Floor(p.Z / 32));
        foreach (var piece in pieces)
        {
            if (piece.Trim is not { } s) continue;
            foreach (bool start in new[] { true, false })
            {
                var key = Key(start ? s.A : s.B);
                if (!bins.TryGetValue(key, out var list)) bins[key] = list = [];
                list.Add((piece, start));
            }
        }
        var blockers = pieces.Where(p => p.Trim == null && !p.IsSoft
            && (p.TargetClass is DecorTargetClass.Doorway or DecorTargetClass.Window or DecorTargetClass.Panel
                or DecorTargetClass.CornerEdge or DecorTargetClass.Pillar or DecorTargetClass.WallBay)).ToArray();
        foreach (var piece in pieces)
        {
            if (piece.Trim is not { } s) continue;
            foreach (bool start in new[] { true, false })
            {
                var p = start ? s.A : s.B;
                var d = start ? -s.Along : s.Along;
                ends.Add(new(piece.PieceId, piece.RoomId, s.Head, p, d, Classify(piece, s, start, p, d)));
            }
        }
        return ends;

        DecorTrimEnd Classify(DecorSolvedPiece piece, DecorTrimSpan s, bool start, Vector3 p, Vector3 d)
        {
            bool touching = false;
            var (x, y, z) = Key(p);
            for (int i = x - 1; i <= x + 1; i++)
                for (int j = y - 1; j <= y + 1; j++)
                    for (int k = z - 1; k <= z + 1; k++)
                    {
                        if (!bins.TryGetValue((i, j, k), out var list)) continue;
                        foreach (var (other, otherStart) in list)
                        {
                            if (other == piece || other.Trim is not { } o || o.Head != s.Head) continue;
                            var q = otherStart ? o.A : o.B;
                            if (Vector2.DistanceSquared(new(p.X, p.Y), new(q.X, q.Y)) > 4) continue;
                            float top = p.Z + s.Height, otherTop = q.Z + o.Height;
                            if (s.Head ? Math.Abs(top - otherTop) > 1 : Math.Abs(p.Z - q.Z) > 1) continue;
                            if (Math.Abs(s.Height - o.Height) < .1f && Math.Abs(s.Relief - o.Relief) < .1f && s.Profile == o.Profile
                                && s.Material == o.Material && s.Grade.Equals(o.Grade)) return DecorTrimEnd.Joined;
                            touching = true;
                        }
                    }
            var middle = p + Vector3.UnitZ * (s.Height * .5f);
            bool Buried(float reach, float depth) => fields.Occupied(middle + d * reach + s.Normal * depth);
            if (touching && !Buried(1.2f, s.Relief * .5f)) return DecorTrimEnd.Mismatched;
            foreach (var b in blockers)
            {
                var probe = middle + d * 1.5f + s.Normal * (s.Relief * .5f);
                if (probe.X > b.BoundsMin.X - 2 && probe.Y > b.BoundsMin.Y - 2 && probe.Z > b.BoundsMin.Z - 2 &&
                    probe.X < b.BoundsMax.X + 2 && probe.Y < b.BoundsMax.Y + 2 && probe.Z < b.BoundsMax.Z + 2) return DecorTrimEnd.Framed;
            }
            if (fields.BlocksLight(middle - d * 2 + s.Normal * Math.Max(1, s.Relief * .5f), d, 5.5f)
                || Buried(1.2f, s.Relief * .5f) || Buried(1.2f, s.Relief - .4f)) return DecorTrimEnd.Butted;
            bool turned = start ? s.ReturnStart : s.ReturnEnd;
            var next = middle + d * 5;
            if (!fields.HasBacking(next, s.Normal) || fields.Occupied(next + s.Normal * 2)) return turned ? DecorTrimEnd.Returned : DecorTrimEnd.Corner;
            bool edge = s.Head ? !fields.HasBacking(p + d * 5 + Vector3.UnitZ * (s.Height + 2), s.Normal)
                : fields.HasTread(p + d * 5 + s.Normal * (s.Relief + 3), 3) || !fields.HasBacking(p + d * 5 - Vector3.UnitZ * 3, s.Normal);
            return edge && Room() ? turned ? DecorTrimEnd.Interrupted : DecorTrimEnd.Dead : turned ? DecorTrimEnd.Returned : DecorTrimEnd.Step;

            // Whether the moulding could go on at all: where the wall beyond is lower than the moulding, or something stands
            // in front of it, this is where it has to end.
            bool Room()
            {
                foreach (float z in new[] { 2, s.Height * .5f, s.Height - 2 })
                {
                    var at = p + d * 5 + Vector3.UnitZ * z;
                    if (!fields.HasBacking(at, s.Normal) || fields.Occupied(at + s.Normal * Math.Max(1, s.Relief * .6f))) return false;
                }
                return true;
            }
        }
    }
}
