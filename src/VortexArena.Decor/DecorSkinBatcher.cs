using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>One material, one weather atlas and one mesh for a spatially coherent set of skins.</summary>
public sealed record DecorSkinBatch(DecorSolvedSurface[] Runs, DecorSurfaceSkinMesh Skin, byte[]? Atlas, byte[]? LightingRgba, int Size)
{
    public IReadOnlyList<DecorRampEnd> RampEnds { get; init; } = [];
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

    public static IEnumerable<DecorSkinBatch> Build(VmapDocument doc, IReadOnlyList<DecorSolvedSurface> surfaces)
    {
        var brushes = DecorSurfaceSkinBuilder.IndexBrushes(doc);
        var patches = doc.Patches.ToDictionary(p => p.Id);
        var fixtures = new Dictionary<int,int>();
        var groups = surfaces.Where(s => !s.PreservedCustomTexture).GroupBy(s =>
        {
            var m = s.ResolvedMaterial;
            int res = s.MaskRes is >= 2 and <= 256 && s.BlendMaskRgba?.Length == s.MaskRes * s.MaskRes * 4
                ? s.MaskRes : 0;
            return (s.RoomId, res, s.Finish with { PipeAxis=0 }, m.Role, m.BaseTexture, m.BaseGrade, m.TexScale, Key(m, 0), Key(m, 1), Key(m, 2));
        });
        foreach (var group in groups)
        {
            int res = group.Key.res;
            int limit = Math.Min(32, 1024 / (res + 2));
            foreach (var runs in group.Chunk(limit * limit))
            {
                var included = new List<DecorSolvedSurface>(runs.Length);
                var ends = new List<DecorRampEnd>();
                var mesh = new DecorSurfaceSkinMesh { RoomId = group.Key.RoomId, SurfaceRunId = runs[0].SurfaceRunId };
                int columns = (int)Math.Ceiling(Math.Sqrt(runs.Length));
                int size = res > 0 ? columns * (res + 2) : 0;
                byte[]? atlas = res > 0 ? new byte[size * size * 4] : null;
                byte[]? lighting = res > 0 ? new byte[size * size * 4] : null;
                for (int i = 0; i < runs.Length; i++)
                {
                    var source = DecorSurfaceSkinBuilder.Build(brushes, patches, runs[i], DecorSurfaceSkinBuilder.DefaultNormalOffset);
                    if (source.IsEmpty) continue;
                    included.Add(runs[i]);
                    int start = mesh.VerticesQuake.Count;
                    mesh.VerticesQuake.AddRange(source.VerticesQuake);
                    mesh.NormalsQuake.AddRange(source.NormalsQuake);
                    mesh.Uv1.AddRange(source.Uv1);
                    if (runs[i].Finish.Material != DecorMaterialSet.None)
                    {
                        var support = DecorElevation.Support(runs[i]);
                        Vector4[]? local = null;
                        if (runs[i].SourceFaces.Count == 1)
                        {
                            var (id, face) = runs[i].SourceFaces[0];
                            if (brushes.TryGetValue(id, out var brush))
                            {
                                if (!fixtures.TryGetValue(id, out int lens))
                                    fixtures[id] = lens = DecorElevation.GuideLens(brush);
                                if (lens >= 0) local = DecorElevation.GuideCoordinates(source, face == lens);
                            }
                        }
                        if (local == null && runs[i].SurfaceRole == SurfaceRole.Ramp && support == DecorSupport.Field)
                            local = DecorRamp.Coordinates(source, ends);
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
                    int left = i % columns * (res + 2) + 1, top = i / columns * (res + 2) + 1;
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
                if (!mesh.IsEmpty) yield return new(included.ToArray(), mesh, atlas, lighting, size) { RampEnds = ends };
            }
        }
    }
}
