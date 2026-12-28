using System.Numerics;
using VortexArena.Formats.Lighting;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>One material, one weather atlas and one mesh for a spatially coherent set of skins.</summary>
public sealed record DecorSkinBatch(DecorSolvedSurface[] Runs, DecorSurfaceSkinMesh Skin, byte[]? Atlas, byte[]? LightingRgba, int Size, bool Sunlit = true)
{
}

public static class DecorSkinBatcher
{
    // Group by value even after reading a baked cache (material objects are then distinct).
    private readonly record struct Layer(string Texture, WeatheringChannel Channel, VmapBlend Mode,
        float Strength, float Contrast, float Scale, DecorColorGrade Grade);

    private static Layer? Key(DecorRoleMaterialSpec m, int index)
    {
        if (index >= m.OverlayLayers.Count) return null;
        var l = m.OverlayLayers[index];
        return new(l.Texture, l.Channel, l.BlendMode, l.Strength, l.Contrast, l.Scale, l.Grade);
    }

    /// <summary>Room one face takes on a page: its samples and a border of one. Zero without a field.</summary>
    private static int Side(DecorSolvedSurface s) => s.MaskRes is >= 2 and <= 256 && s.BlendMaskRgba?.Length == s.MaskRes * s.MaskRes * 4
        ? s.MaskRes + 2 : 0;

    /// <summary>Faces of one material share a draw whatever their resolution. The largest come first, as <see cref="Shelve"/> needs them.</summary>
    private static IEnumerable<DecorSolvedSurface[]> Pages(IEnumerable<DecorSolvedSurface> group)
    {
        const int MostFaces = 2048, MostTexels = 1024 * 1024;
        var page = new List<DecorSolvedSurface>();
        int texels = 0;
        foreach (var s in group.OrderByDescending(Side))
        {
            int area = Side(s) * Side(s);
            if (page.Count > 0 && (page.Count == MostFaces || texels + area > MostTexels))
            {
                yield return page.ToArray();
                page.Clear();
                texels = 0;
            }
            page.Add(s);
            texels += area;
        }
        if (page.Count > 0) yield return page.ToArray();
    }

    /// <summary>Lay tiles of falling size out in rows on the smallest square page that takes them.</summary>
    private static (int Size, (int X, int Y)[] Tiles) Shelve(DecorSolvedSurface[] runs)
    {
        var sides = runs.Select(Side).ToArray();
        var tiles = new (int X, int Y)[sides.Length];
        for (int size = Math.Max(sides[0], (int)Math.Ceiling(Math.Sqrt(sides.Sum(s => s * s)))); ; size++)
        {
            int x = 0, y = 0, row = sides[0];
            for (int i = 0; i < sides.Length; i++)
            {
                if (x + sides[i] > size)
                {
                    x = 0;
                    y += row;
                    row = sides[i];
                }
                tiles[i] = (x, y);
                x += sides[i];
            }
            if (y + row <= size) return (size, tiles);
        }
    }

    private static int RoleGroup(SurfaceRole role) => role switch
    {
        SurfaceRole.Floor => 0,
        SurfaceRole.Ramp => 1,
        SurfaceRole.Ceiling => 2,
        SurfaceRole.StairTread => 3,
        _ => 4,
    };

    public static IEnumerable<DecorSkinBatch> Build(
        VmapDocument doc,
        IReadOnlyList<DecorSolvedSurface> surfaces,
        Vector3? towardSun = null,
        ISet<int>? sunlitRooms = null)
    {
        const float CellXY = 2560f, CellZ = 2048f;
        var brushes = DecorSurfaceSkinBuilder.IndexBrushes(doc);
        var patches = doc.Patches.ToDictionary(p => p.Id);
        var fixtures = new Dictionary<int,int>();
        // Build every non-preserved surface skin once so rock rounding and room-centroid spatial bucketing share the exact meshes.
        var built = new Dictionary<DecorSolvedSurface, DecorSurfaceSkinMesh>(ReferenceEqualityComparer.Instance);
        var groundList = new List<(DecorSolvedSurface Surface, DecorSurfaceSkinMesh Mesh)>();
        var active = new List<DecorSolvedSurface>();
        var roomMin = new Dictionary<int, Vector3>();
        var roomMax = new Dictionary<int, Vector3>();
        Vector3 worldMin = new(float.PositiveInfinity);
        foreach (var s in surfaces)
        {
            if (s.PreservedCustomTexture || built.ContainsKey(s)) continue;
            var source = DecorSurfaceSkinBuilder.Build(brushes, patches, s, DecorSurfaceSkinBuilder.DefaultNormalOffset);
            built[s] = source;
            if (DecorGround.Is(s.Finish.Material)) groundList.Add((s, source));
            if (source.IsEmpty) continue;
            active.Add(s);
            Vector3 lo = source.VerticesQuake[0], hi = lo;
            for (int v = 1; v < source.VerticesQuake.Count; v++)
            {
                lo = Vector3.Min(lo, source.VerticesQuake[v]);
                hi = Vector3.Max(hi, source.VerticesQuake[v]);
            }
            worldMin = Vector3.Min(worldMin, lo);
            if (roomMin.TryGetValue(s.RoomId, out var rLo))
            {
                roomMin[s.RoomId] = Vector3.Min(rLo, lo);
                roomMax[s.RoomId] = Vector3.Max(roomMax[s.RoomId], hi);
            }
            else
            {
                roomMin[s.RoomId] = lo;
                roomMax[s.RoomId] = hi;
            }
        }
        // Rock is rounded across runs, rooms and batches.
        if (groundList.Count > 0)
            DecorGround.Round(groundList, DecorSurfaceSkinBuilder.DefaultNormalOffset);
        if (active.Count == 0) yield break;

        // Keep sunlit surfaces separate from shaded indoor surfaces when merging across rooms so
        // ShadeFromSun can move every shaded batch onto ShadedLayerMask and skip sun-cascade sampling.
        Dictionary<DecorSolvedSurface, bool>? sunlitSurface = null;
        if (towardSun is { } sunDir && sunDir.LengthSquared() > 0.01f)
        {
            var walls = LightReach.Walls(doc).ToArray();
            if (walls.Length > 0)
            {
                var reach = new LightReach(walls, Vector3.Normalize(sunDir));
                var flags = new bool[active.Count];
                Parallel.For(0, active.Count, new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2),
                }, i =>
                {
                    var mesh = built[active[i]];
                    flags[i] = reach.Any(mesh.VerticesQuake,
                        mesh.NormalsQuake.Count == mesh.VerticesQuake.Count ? mesh.NormalsQuake : null,
                        mesh.Indices);
                });
                sunlitSurface = new Dictionary<DecorSolvedSurface, bool>(active.Count, ReferenceEqualityComparer.Instance);
                for (int i = 0; i < active.Count; i++)
                {
                    sunlitSurface[active[i]] = flags[i];
                    if (flags[i]) sunlitRooms?.Add(active[i].RoomId);
                }
            }
        }

        var roomCell = new Dictionary<int, (int X, int Y, int Z)>(roomMin.Count);
        foreach (var (roomId, lo) in roomMin)
        {
            Vector3 c = (lo + roomMax[roomId]) * 0.5f - worldMin;
            roomCell[roomId] = ((int)MathF.Floor(c.X / CellXY), (int)MathF.Floor(c.Y / CellXY), (int)MathF.Floor(c.Z / CellZ));
        }

        // Merge across rooms within coarse map-anchored spatial cells while keeping district finishes,
        // sunlit/shaded partitioning, floor/ramp/ceiling role groups, and resolved textures exact.
        var groups = active.GroupBy(s =>
        {
            var m = s.ResolvedMaterial;
            var finishKey = s.Finish with
            {
                PipeAxis = 0,
                Broad = false,
                Levels = default,
                District = 0,
                Rail = MathF.Sign(s.Finish.Rail),
            };
            return (
                Cell: roomCell[s.RoomId],
                Sunlit: sunlitSurface is not null && sunlitSurface.GetValueOrDefault(s),
                Field: Side(s) > 0,
                s.Plan.Valid,
                Role: RoleGroup(s.SurfaceRole),
                Finish: finishKey,
                m.Role,
                m.BaseTexture,
                m.BaseGrade,
                m.TexScale,
                Key(m, 0),
                Key(m, 1),
                Key(m, 2));
        });
        foreach (var group in groups)
        {
            foreach (var runs in Pages(group))
            {
                var included = new List<DecorSolvedSurface>(runs.Length);
                var mesh = new DecorSurfaceSkinMesh { RoomId = runs[0].RoomId, SurfaceRunId = runs[0].SurfaceRunId };
                var (size, tiles) = group.Key.Field ? Shelve(runs) : (0, []);
                byte[]? atlas = size > 0 ? new byte[size * size * 4] : null;
                byte[]? lighting = size > 0 ? new byte[size * size * 4] : null;
                for (int i = 0; i < runs.Length; i++)
                {
                    var source = built[runs[i]];
                    if (source.IsEmpty) continue;
                    included.Add(runs[i]);
                    int start = mesh.VerticesQuake.Count;
                    mesh.VerticesQuake.AddRange(source.VerticesQuake);
                    mesh.NormalsQuake.AddRange(source.NormalsQuake);
                    mesh.Uv1.AddRange(source.Uv1);
                    if (runs[i].Plan is { Valid: true } plan)
                    {
                        foreach (var v in source.VerticesQuake) mesh.Plan.Add(plan.At(v));
                    }
                    else if (runs[i].Finish.Detail > 0 && runs[i].Finish.Material != DecorMaterialSet.None &&
                        !DecorGround.Is(runs[i].Finish.Material))
                    {
                        // Carry each run's floor-landing levels in CUSTOM0 (unused when floor_plan is false)
                        // so walls from different rooms merge into one draw with bit-exact lower-wall transitions.
                        var levels = new Vector4(runs[i].Finish.Levels, 0f);
                        for (int k = 0; k < source.VerticesQuake.Count; k++) mesh.Plan.Add(levels);
                    }
                    if (runs[i].Finish.Material != DecorMaterialSet.None)
                    {
                        var support = DecorElevation.Support(runs[i]);
                        Vector4[]? local = null;
                        if (runs[i].SourceFaces.Count == 1 && !DecorGround.Is(runs[i].Finish.Material))
                        {
                            var (id, face) = runs[i].SourceFaces[0];
                            if (brushes.TryGetValue(id, out var brush))
                            {
                                if (!fixtures.TryGetValue(id, out int lens))
                                    fixtures[id] = lens = DecorElevation.GuideLens(brush);
                                if (lens >= 0) local = DecorElevation.GuideCoordinates(source, face == lens);
                            }
                        }
                        if (local == null && runs[i].SurfaceRole == SurfaceRole.Ramp && !DecorGround.Is(runs[i].Finish.Material) && support == DecorSupport.Field)
                            local = DecorRamp.Coordinates(source);
                        if (local is null)
                        {
                            // A complete vessel returns to its first control
                            // point and spans two radii. Separate quarter
                            // patches span one radius. Keep both in one draw.
                            float radius = 0;
                            if (runs[i].Finish.PipeAxis == 3 && runs[i].SourceFaces.Count == 1 &&
                                runs[i].SourceFaces[0].BrushId == 0 && source.VerticesQuake.Count > 0)
                            {
                                var low = source.VerticesQuake[0];
                                var high = low;
                                foreach (var v in source.VerticesQuake)
                                {
                                    low = Vector3.Min(low,v);
                                    high = Vector3.Max(high,v);
                                }
                                radius = Math.Clamp(Math.Min(high.X-low.X, high.Y-low.Y),0,96);
                                if (patches.TryGetValue(runs[i].SourceFaces[0].FaceIndex,out var patch) &&
                                    ((patch.Width>=5 && Vector3.DistanceSquared(patch.Controls[0],patch.Controls[patch.Width-1])<.0001f) ||
                                     (patch.Height>=5 && Vector3.DistanceSquared(patch.Controls[0],patch.Controls[^patch.Width])<.0001f)))
                                    radius *= .5f;
                            }
                            var tag = new Vector4((int)support/8f,runs[i].Finish.PipeAxis/4f,radius/128f,0);
                            for (int k=0; k<source.VerticesQuake.Count; k++) mesh.SurfaceAttributes.Add(tag);
                        }
                        else mesh.SurfaceAttributes.AddRange(local);
                    }
                    foreach (int j in source.Indices) mesh.Indices.Add(start + j);
                    if (atlas is null)
                    {
                        mesh.Uv2.AddRange(source.Uv2);
                        continue;
                    }

                    // A duplicated one-pixel border reproduces clamp-to-edge at the full UV range.
                    int res = runs[i].MaskRes, left = tiles[i].X + 1, top = tiles[i].Y + 1;
                    for (int y = -1; y <= res; y++)
                    for (int x = -1; x <= res; x++)
                    {
                        int src = Math.Clamp(y, 0, res - 1) * res + Math.Clamp(x, 0, res - 1);
                        int dest = (top + y) * size + left + x;
                        if (runs[i].LightingRgba is { } rgba)
                            Buffer.BlockCopy(rgba, src * 4, lighting!, dest * 4, 4);
                        else lighting![dest * 4 + 3] = 255;
                        Buffer.BlockCopy(runs[i].BlendMaskRgba!, src * 4, atlas, dest * 4, 4);
                    }
                    foreach (var uv in source.Uv2)
                        mesh.Uv2.Add((new Vector2(left, top) + uv * res) / size);
                }
                if (!mesh.IsEmpty) yield return new(included.ToArray(), mesh, atlas, lighting, size, sunlitSurface is null || group.Key.Sunlit);
            }
        }
    }
}
