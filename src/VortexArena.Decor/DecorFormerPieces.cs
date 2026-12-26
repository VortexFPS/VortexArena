using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>
/// Brushes that were made from decorations. The generator leaves them out, so no wall skin covers them and they would show
/// their bare texture in the map's faint base light. They are drawn as a coat over the brush instead, lit like the
/// decorations around them.
/// </summary>
public static class DecorFormerPieces
{
    // The district of a coat that keeps the texture of its brush. No theme has it, so it has no wall finish either.
    private const int OwnTexture = -1;

    // Clears the brush by as much as a wall skin does.
    private const float Offset = DecorSurfaceSkinBuilder.DefaultNormalOffset;

    /// <summary>
    /// What <see cref="MapInterpreter"/> reads in <paramref name="doc"/>, as a number that lives as long as the process. It
    /// stays the same when only brushes and lights made from decorations come, go or change.
    /// </summary>
    public static int BuildingKey(VmapDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var key = new HashCode();
        var former = new HashSet<int>();
        foreach (var brush in doc.Brushes)
        {
            if (brush.IsFromDecoration)
            {
                former.Add(brush.Id);
                continue;
            }
            key.Add(brush.Id);
            key.Add(brush.IsDetail);
            key.Add(brush.IsToolBrush);
            key.Add(brush.ContentFlags);
            key.Add(brush.SubmodelIndex);
            key.Add(brush.Faces.Count);
            foreach (var face in brush.Faces)
            {
                key.Add(face.Plane);
                key.Add(face.SurfaceFlags);
                key.Add(face.ContentFlags);
                key.Add(face.BlendMapId);
                key.Add(face.Layers.Count);
                foreach (var layer in face.Layers)
                {
                    key.Add(layer.Material);
                    key.Add(layer.Blend);
                    key.Add(layer.WeightChannel);
                    key.Add(layer.Projection.AxisU);
                    key.Add(layer.Projection.AxisV);
                    key.Add(layer.Projection.OffsetU);
                    key.Add(layer.Projection.OffsetV);
                }
            }
        }
        key.Add(doc.Patches.Count);
        foreach (var patch in doc.Patches)
        {
            key.Add(patch.Id);
            key.Add(patch.Material);
            key.Add(patch.Width);
            key.Add(patch.SurfaceFlags);
            key.Add(patch.ContentFlags);
            foreach (var point in patch.Controls) key.Add(point);
            foreach (var uv in patch.ControlUvs) key.Add(uv);
        }
        foreach (var entity in doc.Entities)
        {
            if (entity.Fields.ContainsKey(FreezeDecorPieceOp.LightSourceField)) continue;
            key.Add(entity.Id);
            key.Add(entity.ClassName);
            foreach (var (name, value) in entity.Fields)
            {
                key.Add(name);
                key.Add(value);
            }
            foreach (int id in entity.BrushIds)
                if (!former.Contains(id)) key.Add(id);
            foreach (int id in entity.PatchIds) key.Add(id);
        }
        return key.ToHashCode();
    }

    /// <summary>
    /// The coats to draw along with <paramref name="solution"/>. They are not part of it: nobody can select them, and the
    /// recipe knows nothing about them. A face with a texture of the style gets its finish, and any other keeps its own.
    /// </summary>
    public static IReadOnlyList<DecorSolvedPiece> Build(VmapDocument? doc, DecorSolution? solution)
    {
        var result = new List<DecorSolvedPiece>();
        if (doc == null || solution == null) return result;
        // Before the edits by hand: the last piece of its kind may be the very one that became a brush.
        IReadOnlyList<DecorSolvedPiece> pieces = solution.HandBase?.Pieces ?? solution.Pieces;
        foreach (var brush in doc.Brushes)
        {
            if (!brush.IsFromDecoration || brush.IsToolBrush) continue;
            var grown = brush.Clone();
            foreach (var face in grown.Faces) face.Plane = face.Plane with { Dist = face.Plane.Dist + Offset };
            VmapWinding.TryGetBounds(brush, out var low, out var high);
            var middle = (low + high) / 2;
            var faces = Enumerable.Range(0, grown.Faces.Count).Where(i => !VmapBrush.IsToolMaterial(grown.Faces[i].Material));
            foreach (var group in faces.GroupBy(i => grown.Faces[i].Material, StringComparer.OrdinalIgnoreCase))
            {
                var model = Closest(p => !p.IsSoft && !p.IsGlass && !p.Mesh.IsSoft && !p.Mesh.IsGlass &&
                    string.Equals(p.Mesh.MaterialName, group.Key, StringComparison.OrdinalIgnoreCase));
                var mesh = new DecorMeshData { MaterialName = model?.Mesh.MaterialName ?? group.Key };
                if (model != null) mesh.ColorGrade = model.Mesh.ColorGrade;
                var paint = model == null ? Vector4.One : PaintOf(model.Mesh);
                foreach (int i in group) AddFace(mesh, grown, i, paint);
                if (mesh.IsEmpty) continue;
                mesh.RecalculateBounds();
                result.Add(new DecorSolvedPiece
                {
                    PieceId = $"brush:{brush.Id}:{group.Key}",
                    RoomId = (model ?? Closest(static _ => true))?.RoomId ?? 0,
                    District = model?.District ?? OwnTexture,
                    // A free-standing thing, without the grime of a moulding along its wall.
                    LayerKind = DecorKitRuleKind.Prop,
                    TargetClass = DecorTargetClass.FloorMargin,
                    MaterialRole = model?.MaterialRole ?? SurfaceRole.Detail,
                    Mesh = mesh,
                    AnchorPos = middle,
                    BoundsMin = mesh.BoundsMin,
                    BoundsMax = mesh.BoundsMax,
                });
            }

            // Both the place and the size count, so that a post finds itself, or another post, rather than the wall behind it.
            DecorSolvedPiece? Closest(Func<DecorSolvedPiece, bool> which)
                => pieces.Where(which).MinBy(p => Vector3.DistanceSquared(low, p.BoundsMin) + Vector3.DistanceSquared(high, p.BoundsMax));
        }
        return result;
    }

    // What most of a piece is painted with. The alpha tells the shader what the paint is on: under .375 metal and over .68
    // stone or wood. Glass, flames and lamps in between and below do not cover a brush.
    private static Vector4 PaintOf(DecorMeshData mesh)
    {
        if (mesh.Colors.Count != mesh.Vertices.Count) return Vector4.One;
        var stone = (Area: 0f, Paint: Vector4.Zero);
        var metal = stone;
        for (int i = 0; i + 2 < mesh.Indices.Count; i += 3)
        {
            var corner = mesh.Vertices[mesh.Indices[i]];
            float area = Vector3.Cross(mesh.Vertices[mesh.Indices[i + 1]] - corner, mesh.Vertices[mesh.Indices[i + 2]] - corner).Length();
            var paint = mesh.Colors[mesh.Indices[i]];
            if (paint.W > .68f) stone = (stone.Area + area, stone.Paint + paint * area);
            else if (paint.W is > .1f and < .375f) metal = (metal.Area + area, metal.Paint + paint * area);
        }
        var most = stone.Area >= metal.Area ? stone : metal;
        return most.Area > 0 ? most.Paint / most.Area : Vector4.One;
    }

    private static void AddFace(DecorMeshData mesh, VmapBrush brush, int index, Vector4 paint)
    {
        var face = brush.Faces[index];
        var winding = VmapWinding.BuildFaceWinding(brush, index);
        if (winding.Length < 3) return;
        var normal = Vector3.Normalize(face.Plane.Normal);
        var projection = face.Projection.IsValid ? face.Projection : VmapTexProjection.AxialFor(normal);
        int first = mesh.Vertices.Count;
        foreach (var point in winding)
        {
            mesh.Vertices.Add(point);
            mesh.Normals.Add(normal);
            mesh.Uvs.Add(projection.Evaluate(point));
            mesh.Colors.Add(paint);
        }
        // Clockwise from outside.
        for (int i = 1; i + 1 < winding.Length; i++)
        {
            bool turned = Vector3.Dot(Vector3.Cross(winding[i] - winding[0], winding[i + 1] - winding[0]), normal) > 0;
            mesh.Indices.AddRange([first, first + (turned ? i + 1 : i), first + (turned ? i : i + 1)]);
        }
    }

    /// <summary>The rooms to draw again when <paramref name="now"/> takes the place of <paramref name="before"/>.</summary>
    public static HashSet<int> ChangedRooms(IReadOnlyList<DecorSolvedPiece> before, IReadOnlyList<DecorSolvedPiece> now)
    {
        static HashSet<(int Room, string, int, string)> Read(IReadOnlyList<DecorSolvedPiece> pieces)
            => [.. pieces.Select(p => (p.RoomId, p.PieceId, p.District, p.Mesh.ComputeGeometryHash()))];
        var changed = Read(before);
        changed.SymmetricExceptWith(Read(now));
        return [.. changed.Select(c => c.Room)];
    }
}
