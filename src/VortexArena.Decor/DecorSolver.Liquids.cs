using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

public static partial class DecorSolver
{
    /// <summary>An upright sheet of still water: the mark of a teleporter in many maps. A pool has a depth, a sheet has a face.</summary>
    /// <param name="Out">The horizontal direction the sheet is drawn towards.</param>
    internal readonly record struct WaterSheet(Vector3 Min, Vector3 Max, Vector3 Out)
    {
        /// <summary>The space right in front of the sheet and behind it, where a piece of decoration would stand in the water.</summary>
        internal bool Holds(Vector3 min, Vector3 max)
        {
            Vector3 room = Vector3.Abs(Out) * 40 + new Vector3(Math.Abs(Out.Y), Math.Abs(Out.X), 1) * 6;
            Vector3 lo = Min - room, hi = Max + room;
            return min.X >= lo.X && min.Y >= lo.Y && min.Z >= lo.Z && max.X <= hi.X && max.Y <= hi.Y && max.Z <= hi.Z;
        }
    }

    internal static List<WaterSheet> FindSheets(VmapDocument doc)
    {
        var sheets = new List<WaterSheet>();
        foreach (var brush in doc.Brushes)
        {
            if (LiquidPool.KindOf(brush.ContentFlags) != LiquidKind.Water || !VmapWinding.TryGetBounds(brush, out var lo, out var hi)) continue;
            var size = hi - lo;
            bool acrossX = size.X < size.Y;
            if (Math.Min(size.X, size.Y) > 24 || Math.Max(size.X, size.Y) < 40 || size.Z < 40) continue;
            foreach (var face in brush.Faces)
                if ((face.SurfaceFlags & VmapGeometryBuilder.SurfaceNoDraw) == 0 && !VmapBrush.IsToolMaterial(face.Material)
                    && Math.Abs(acrossX ? face.Plane.Normal.X : face.Plane.Normal.Y) > .9f)
                    sheets.Add(new(lo, hi, acrossX ? new(Math.Sign(face.Plane.Normal.X), 0, 0) : new(0, Math.Sign(face.Plane.Normal.Y), 0)));
        }
        return sheets;
    }

    /// <summary>Takes down what the rules put up behind a sheet of water. A row of pilasters there hides that one can walk through it.</summary>
    private static void ClearSheets(List<WaterSheet> sheets, List<(Vector3 Min, Vector3 Max)> falls, List<DecorSolvedPiece> pieces, List<DecorSolvedLight> lights)
    {
        if (sheets.Count + falls.Count == 0) return;
        var gone = pieces.Where(p => !p.IsPinned && (sheets.Any(s => s.Holds(p.BoundsMin, p.BoundsMax)) || p.EmitsLight && Math.Abs(p.AnchorNormal.Z) < .1f && Drowned(p))).Select(p => p.PieceId).ToHashSet(StringComparer.Ordinal);
        if (gone.Count == 0) return;
        pieces.RemoveAll(p => gone.Contains(p.PieceId));
        lights.RemoveAll(l => gone.Contains(l.SourcePieceId));

        // A lamp below the surface, or one that looks straight into falling water, lights little but the back of the water.
        bool Drowned(DecorSolvedPiece p) => Enumerable.Range(0, 7).Select(i => p.AnchorPos + p.AnchorNormal * (2 + i * 15))
            .Any(at => falls.Any(f => Vector3.Clamp(at, f.Min, f.Max) == at));
    }

    /// <summary>
    /// Where liquid stands or falls. A pool is a brush. A waterfall is mostly a bare sheet without contents, and only its material
    /// tells what it is.
    /// </summary>
    internal static List<(Vector3 Min, Vector3 Max)> FindFalls(VmapDocument doc)
    {
        var falls = new List<(Vector3, Vector3)>();
        foreach (var brush in doc.Brushes)
            if ((LiquidPool.KindOf(brush.ContentFlags) != LiquidKind.None || brush.Faces.Any(f => Falls(f.Material))) && VmapWinding.TryGetBounds(brush, out var lo, out var hi))
                falls.Add((lo, hi));
        foreach (var patch in doc.Patches)
            if (Falls(patch.Material) && patch.Controls.Count > 0)
                falls.Add((patch.Controls.Aggregate(Vector3.Min) - new Vector3(8), patch.Controls.Aggregate(Vector3.Max) + new Vector3(8)));
        return falls;

        static bool Falls(string material) => material.Contains("waterfall", StringComparison.OrdinalIgnoreCase) || material.Contains("lavafall", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Water glows a little in its own colour, so that a pool in a cave is not a black hole and a sheet of water shows where it stands.
    /// Daylight outshines it: a pool under the open sky gets nothing. All of this is baked, and none of it costs a frame anything.
    /// </summary>
    private static void LightWater(VmapDocument doc, InterpretedMap map, DecorFieldSampler sampler, IReadOnlyList<RoomSolveContext> contexts,
        List<WaterSheet> sheets, List<DecorSolvedLight> lights, int? onlyRoom = null)
    {
        const float Apart = 240, Grid = 64, Above = 24;
        var rooms = contexts.ToDictionary(c => c.Room.Id);
        var pools = LiquidPool.Find(doc).Where(p => p.Kind == LiquidKind.Water && p.Area >= 96 * 96)
            .OrderBy(p => p.Min.X).ThenBy(p => p.Min.Y).ThenBy(p => p.Top).ToArray();
        for (int i = 0; i < pools.Length; i++)
        {
            var spots = new List<(Vector3 At, float Dark, int Room)>();
            foreach (var (min, max) in pools[i].Rects)
            {
                int across = Math.Max(1, (int)((max.X - min.X) / Grid)), deep = Math.Max(1, (int)((max.Y - min.Y) / Grid));
                for (int y = 0; y < deep; y++)
                for (int x = 0; x < across; x++)
                {
                    var at = new Vector3(min.X + (max.X - min.X) * (x + .5f) / across, min.Y + (max.Y - min.Y) * (y + .5f) / deep, pools[i].Top + Above);
                    // The brush of a pool reaches into the rock around it.
                    if (!map.Voxels.TryGetCell(at, out var air) || air.InLiquid || air.SkyVisible || air.WallDistance < 20
                        || sampler.Occupied(at) || sampler.Occupied(at - Vector3.UnitZ * (Above + 6))) continue;
                    float dark = 1 - sampler.Sample(at, Vector3.UnitZ).SkyExposure;
                    if (dark > .3f) spots.Add((at, dark, air.RoomId));
                }
            }
            if (spots.Count == 0) continue;

            // Every light goes where the others are furthest away, from the middle of the pool outwards.
            var centre = spots.Aggregate(Vector3.Zero, (sum, s) => sum + s.At) / spots.Count;
            var far = new float[spots.Count];
            Array.Fill(far, float.MaxValue);
            int next = Enumerable.Range(0, spots.Count).MinBy(k => Vector3.DistanceSquared(spots[k].At, centre));
            for (int n = 0; n < 64 && far[next] > Apart * Apart; n++)
            {
                var spot = spots[next];
                Add($"light:water:{i}:{n}", spot.Room, spot.At, 1.2f * spot.Dark, 360, "Water lights the rock and the walls around it.");
                for (int k = 0; k < far.Length; k++) far[k] = Math.Min(far[k], Vector3.DistanceSquared(spots[k].At, spot.At));
                next = Enumerable.Range(0, far.Length).MaxBy(k => far[k]);
            }
        }

        for (int i = 0; i < sheets.Count; i++)
        {
            var (min, max, way) = sheets[i];
            var at = (min + max) * .5f + way * (Math.Abs(Vector3.Dot(max - min, way)) * .5f + 28);
            if (map.Voxels.FindRoomIdNear(at) is > 0 and var room && !sampler.Occupied(at))
                Add($"light:sheet:{i}", room, at, .5f, Math.Clamp((max - min).Length() * 1.3f, 160, 320), "The sheet of water at a teleporter shines.");
        }

        void Add(string id, int room, Vector3 at, float strength, float radius, string reason)
        {
            if (onlyRoom is { } only && only != room || !rooms.TryGetValue(room, out var ctx) || ShouldSuppressThemeLights(ctx)) return;
            lights.Add(new DecorSolvedLight
            {
                LightId = id, RoomId = room, SourceKind = DecorLightSourceKind.Liquid, Position = at,
                Color = WaterLight(ctx.Theme.Water.Body), Intensity = strength * ctx.EffectiveVariant.Brightness, Radius = radius, PlainReason = reason,
            });
        }
    }

    /// <summary>The colour of deep water as a light: its hue at full strength, and pale enough to leave rock its own colour.</summary>
    internal static Vector3 WaterLight(Vector3 body)
    {
        if (body.LengthSquared() < 1e-6f) body = new(.018f, .115f, .135f);
        body = Vector3.Lerp(body / Math.Max(body.X, Math.Max(body.Y, body.Z)), Vector3.One, .22f);
        return new(MathF.Pow(body.X, 1 / 2.2f), MathF.Pow(body.Y, 1 / 2.2f), MathF.Pow(body.Z, 1 / 2.2f));
    }
}
