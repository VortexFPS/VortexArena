using System.Numerics;

namespace VortexArena.Decor;

public sealed partial class DecorFieldSampler
{
    private readonly record struct FasciaEdge(Vector3 A, Vector3 B)
    {
        // Adjacent brush windings can differ by a few thousandths of a unit.
        public static FasciaEdge Key(Vector3 a, Vector3 b)
        {
            static Vector3 Snap(Vector3 p) =>
                new(MathF.Round(p.X * 16), MathF.Round(p.Y * 16), MathF.Round(p.Z * 16));
            a = Snap(a);
            b = Snap(b);
            return a.X < b.X || (a.X == b.X && a.Y < b.Y) ? new(a,b) : new(b,a);
        }
    }

    // The interpreter assigns faces by their centres. On a suspended deck this
    // can put the two ends of a bend in different rooms. A thin, single-course
    // fascia belongs to the deck for its coping and the soffit for its sill.
    // Match the entire mounting edge, never just the two bounding boxes.
    private readonly record struct Mount(InterpretedSurfaceRun Wall, InterpretedSurfaceRun Cap, Vector3 A, Vector3 B);
    private Dictionary<(bool Head, int Room), List<Mount>>? _fasciaMounts;

    private Dictionary<(bool Head, int Room), List<Mount>> IndexFascias()
    {
        var index = new Dictionary<(bool, int), List<Mount>>();
        foreach (bool head in new[] { false, true })
            foreach (var mount in MatchedEdges(head))
            {
                void Track(int room)
                {
                    if (!index.TryGetValue((head,room), out var list))
                        index[(head,room)] = list = [];
                    list.Add(mount);
                }
                Track(mount.Cap.RoomId);
                if (mount.Wall.RoomId != mount.Cap.RoomId) Track(mount.Wall.RoomId);
            }
        return index;
    }

    private IEnumerable<Mount> MatchedEdges(bool head)
    {
        var edges = new Dictionary<FasciaEdge, (InterpretedSurfaceRun Surface, Vector3 Back)>();
        var cap = head ? SurfaceClass.Floor : SurfaceClass.Ceiling;
        foreach (var surface in Map.Surfaces)
        {
            if (surface.Class != cap || surface.IsPatch || Math.Abs(surface.Normal.Z) < .7f) continue;
            foreach (var p in surface.Polygons)
            for (int i = 0; i < p.Length; i++)
            {
                var a = p[i];
                var b = p[(i + 1) % p.Length];
                if (Vector3.DistanceSquared(a, b) >= 24 * 24)
                    edges.TryAdd(FasciaEdge.Key(a,b), (surface, p[(i+2) % p.Length]));
            }
        }
        foreach (var wall in Map.Surfaces)
        {
            if (wall.Class != SurfaceClass.Wall || wall.IsPatch || wall.Height is < 28 or > 64.05f ||
                wall.Polygons.Count != 1 || wall.Polygons[0].Length != 4 ||
                Math.Abs(wall.Normal.Z) >= .001f || wall.SpanLength < 24) continue;
            var p = wall.Polygons[0];
            var along = Vector3.Normalize(wall.FootEnd - wall.FootStart);
            for (int i = 0; i < 4; i++)
            {
                var a = p[i];
                var b = p[(i+1) % 4];
                var c = p[(i+2) % 4];
                var d = p[(i+3) % 4];
                if (Math.Abs(Vector3.Dot(b - a, along)) < wall.SpanLength - .05f ||
                    (c.Z - b.Z) * (head ? -1 : 1) < 28 || (d.Z - a.Z) * (head ? -1 : 1) < 28 ||
                    !edges.TryGetValue(FasciaEdge.Key(a,b), out var face) ||
                    Vector3.Dot(face.Back - a, wall.Normal) >= -.01f) continue;
                if (Vector3.Dot(b-a, along) < 0) (a,b) = (b,a);
                yield return new(wall, face.Surface, a, b);
                break;
            }
        }
    }

    // Cache geometry on the map sampler once. Re-evaluate ignored faces and
    // rooms for every solve so editing visibility cannot leave a stale rim.
    internal Dictionary<int, (Vector3 A, Vector3 B)> FitFascias(int room, bool head,
        ref List<InterpretedSurfaceRun> walls)
    {
        var matches = LazyInitializer.EnsureInitialized(ref _fasciaMounts, IndexFascias);
        var mounts = new Dictionary<int, (Vector3 A, Vector3 B)>();
        if (!matches.TryGetValue((head,room), out var spans)) return mounts;
        var owned = new List<InterpretedSurfaceRun>(walls);
        foreach (var (wall, cap, a, b) in spans)
        {
            if (wall.Ignored || cap.Ignored) continue;
            if (cap.RoomId != room)
            {
                owned.Remove(wall);
                continue;
            }
            if (wall.RoomId != room)
            {
                if (Map.FindRoom(wall.RoomId)?.Ignored != false) continue;
                owned.Add(wall);
            }
            mounts[wall.Id] = (a,b);
        }
        if (head)
        {
            // An inclined top can end on the straight course below. Fit its
            // combined cross-section instead of rejecting both at the seam.
            foreach (var lower in owned.Where(w => mounts.ContainsKey(w.Id)).ToArray())
            {
                int upper = owned.FindIndex(u => u.Height > 32 && u.Polygons.Count >= 2 &&
                    Vector3.DistanceSquared(u.Normal, lower.Normal) < .000001f &&
                    (Vector3.DistanceSquared(u.FootStart,lower.HeadStart) < .0025f ||
                     Vector3.DistanceSquared(u.FootEnd,lower.HeadEnd) < .0025f) &&
                    u.SpanLength + 24 <= lower.SpanLength &&
                    u.Polygons.Any(p => p.Any(v => Math.Abs(v.Z-u.FootStart.Z) < .05f) &&
                        p.Any(v => v.Z > u.FootStart.Z + 4)));
                if (upper < 0) continue;
                var top = owned[upper];
                owned[upper] = new InterpretedSurfaceRun
                {
                    Class = top.Class, RoomId = room, Id = top.Id, Normal = top.Normal,
                    FootStart = lower.FootStart, FootEnd = lower.FootEnd,
                    HeadStart = lower.HeadStart with { Z = top.HeadStart.Z },
                    HeadEnd = lower.HeadEnd with { Z = top.HeadStart.Z },
                    Height = top.Height + lower.Height, SpanLength = lower.SpanLength,
                    Polygons = [.. top.Polygons, .. lower.Polygons],
                    BoundsMin = Vector3.Min(top.BoundsMin,lower.BoundsMin),
                    BoundsMax = Vector3.Max(top.BoundsMax,lower.BoundsMax)
                };
                owned.Remove(lower);
            }
        }
        walls = owned.OrderBy(w => w.Id).ToList();
        return mounts;
    }
}
