using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using VortexArena.Decor;
using VortexArena.Game.Loaders;
using VortexArena.Game.Vmap;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Decor;

// Redraws what an edit by hand touches, and draws what the mouse is doing: outlines, pieces on their way, brushes.
public sealed partial class DecorRenderer
{
    private static readonly Color SelectedColor = new(1, .72f, .16f), HoverColor = new(.72f, .9f, 1), BlockedColor = new(1, .2f, .14f);

    /// <summary>What was built for one room, so that it can be taken down again on its own.</summary>
    private sealed class RoomKit(Node3D node)
    {
        public Node3D Node { get; } = node;
        public List<ShaderMaterial> Materials { get; } = [];

        /// <summary>Where each piece is in the vertex buffers.</summary>
        public List<(string Id, ArrayMesh Mesh, int Start, int Count)> Drawn { get; } = [];

        /// <summary>Solid shadow-caster parts owned by this room, merged across rooms per coarse block.</summary>
        public List<(CasterBlock Block, KitArrays Owner, CasterPart Part)> CasterParts { get; } = [];
    }

    private readonly HashSet<string> _lifted = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<DecorMeshBatchKey, ShaderMaterial> _ghostMaterials = new();
    private int _editRevision = -1;
    private Node3D? _ghostRoot, _brushRoot;
    private DecorSolvedPiece[] _ghostsDrawn = [];
    private string _outlined = "";
    private ArrayMesh? _ring, _disc;

    // Pulled towards the viewer rather than along the normal: leaves are seen from both sides.
    private const string OutlineCode = """
        shader_type spatial;
        render_mode unshaded, blend_mix, cull_disabled, depth_draw_never, shadows_disabled, fog_disabled;
        uniform sampler2D albedo_tex : hint_default_white, repeat_enable, filter_linear_mipmap;
        uniform float alpha_cutoff;
        uniform vec2 uv_scale = vec2(1.0);
        uniform vec4 tint : source_color;
        void vertex() {
            vec4 view = MODELVIEW_MATRIX * vec4(VERTEX, 1.0);
            float away = max(length(view.xyz), 1.0);
            view.xyz *= 1.0 - min(1.2 + away * .0015, away * .5) / away;
            POSITION = PROJECTION_MATRIX * view;
            VERTEX = view.xyz;
        }
        void fragment() {
            if (texture(albedo_tex, UV * uv_scale).a < alpha_cutoff) discard;
            ALBEDO = tint.rgb;
            ALPHA = tint.a;
        }
        """;

    private void IndexPieces(DecorSolution solution)
    {
        _piecesById.Clear();
        foreach (var piece in solution.Pieces.Concat(_former))
            if (!string.IsNullOrEmpty(piece?.PieceId)) _piecesById[piece.PieceId] = piece;
    }

    private void ResetEditVisuals()
    {
        _lifted.Clear();
        _ghostMaterials.Clear();
        _ghostsDrawn = [];
        _outlined = "";
        _editRevision = -1;
        foreach (var root in new[] { _highlightRoot, _ghostRoot, _brushRoot })
            if (root != null && GodotObject.IsInstanceValid(root)) ClearChildren(root);
    }

    // =============================================================================================
    //  Edits by hand
    // =============================================================================================

    /// <summary>
    /// Shows a solution that differs from the one on screen by edits of single pieces, and the brushes that decorations were
    /// turned into. Only their rooms are built again.
    /// False when <paramref name="next"/> needs <see cref="ApplySolution"/>.
    /// </summary>
    public bool TryApplyEdit(DecorSolution? next)
    {
        if (next == null) return false;
        if (_waiting is { } waiting && DecorSolver.IsEditOf(waiting.Picture.Solution, next))
        {
            waiting.PendingEdit = next;
            return true;
        }
        if (_building is { } building && _waiting is null && DecorSolver.IsEditOf(building.Picture.Solution, next))
        {
            building.PendingEdit = next;
            return true;
        }
        if (_building != null || _waiting != null) return false;
        if (_solution is not { } shown || _lightingFor == null || !DecorSolver.IsEditOf(shown, next)) return false;
        var former = DecorFormerPieces.Build(_document, next);
        var rooms = DecorFormerPieces.ChangedRooms(_former, former);
        if (ReferenceEquals(shown, next) && rooms.Count == 0) return true;

        var before = shown.Pieces.ToHashSet<DecorSolvedPiece>(ReferenceEqualityComparer.Instance);
        var changed = next.Pieces.Where(p => !before.Remove(p)).ToList();
        changed.AddRange(before);
        _solution = next;
        _former = former;
        IndexPieces(next);
        rooms.UnionWith(changed.Select(p => p.RoomId));
        RebuildRooms(rooms);
        if (changed.Exists(p => DecorKitGeometry.IsScatterProp(p.ProfileOrModuleId))) RebuildScatter();

        if (!shown.Lights.SequenceEqual(next.Lights, ReferenceEqualityComparer.Instance) ||
            changed.Exists(p => p.LayerKind != DecorKitRuleKind.FoliageCluster))
        {
            _lightingConfig = _lightingFor(next);
            foreach (var light in _lightsRoot!.GetChildren())
                if (light != _contactShadows) { _lightsRoot.RemoveChild(light); light.QueueFree(); }
            BuildDynamicPreviewLights(_lightingConfig, _skins);
        }
        _solidDiagnosticBuilt = false;
        ClearChildren(_solidDiagnosticRoot!);
        ApplyCurrentCompareVisuals();
        // The same piece can have another shape now.
        _outlined = "";
        _editRevision = -1;
        return true;
    }

    private void RebuildRooms(HashSet<int> rooms)
    {
        if (rooms.Count == 0 || _solution == null) return;
        var touchedBlocks = new HashSet<CasterBlock>();
        foreach (int id in rooms)
        {
            if (!_rooms.Remove(id, out var kit)) continue;
            foreach (var (block, _, _) in kit.CasterParts)
                touchedBlocks.Add(block);
            foreach (var (piece, mesh, _, _) in kit.Drawn)
            {
                _lifted.Remove(piece);
                _uploaded.Remove(mesh);
            }
            _picture.Sunlit.RemoveAll(s => s.Node.GetParent() == kit.Node);
            _piecesRoot!.RemoveChild(kit.Node);
            kit.Node.QueueFree();
        }
        if (touchedBlocks.Count > 0)
        {
            var replacedMeshes = new HashSet<Mesh>(ReferenceEqualityComparer.Instance);
            foreach (var block in touchedBlocks)
                if (_shadowBlocks.TryGetValue(block, out var oldShadow) && GodotObject.IsInstanceValid(oldShadow) && oldShadow.Mesh is not null)
                    replacedMeshes.Add(oldShadow.Mesh);
            if (replacedMeshes.Count > 0)
                foreach (var other in _rooms.Values)
                    other.Drawn.RemoveAll(d => replacedMeshes.Contains(d.Mesh));
        }
        var batches = DecorMeshBatcher.BatchPieces(_solution.Pieces.Concat(_former).Where(p => rooms.Contains(p.RoomId)));
        var kits = Kits.Build(batches, _finishes, _piecesById, _solution.Joinery, Enhanced);
        foreach (bool _ in BuildKitGeometryNodes(kits, _assets, ContentKeys.Later(kits.Meshes), touchedBlocks)) { }
        foreach (int id in rooms)
            if (_rooms.TryGetValue(id, out var kit))
                foreach (var mat in kit.Materials)
                    if (_surfaceMaterials.Contains(mat)) LightSurface(mat);
    }

    private void RebuildScatter()
    {
        if (_solution == null) return;
        if (_scatter != null)
        {
            _activeMaterials.RemoveAll(_scatter.Materials.Contains);
            _scatter.Materials.Clear();
            _scatter.Drawn.Clear();
            if (GodotObject.IsInstanceValid(_scatter.Node)) ClearChildren(_scatter.Node);
        }
        BuildScatterContacts(_solution, ScatterPage.Build(_solution));
    }

    /// <summary>
    /// Takes pieces out of the picture without building their room again: all their corners go to one point. Building a
    /// large room takes too long to do in every frame of an eraser stroke.
    /// </summary>
    private void Lift(IReadOnlyCollection<string> ids)
    {
        var fresh = ids.Where(id => _piecesById.ContainsKey(id) && _lifted.Add(id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (fresh.Count > 0)
        {
            var kits = fresh.Select(id => _piecesById[id].RoomId).Distinct().Select(r => _rooms.GetValueOrDefault(r)).Append(_scatter);
            foreach (var kit in kits)
                foreach (var (id, mesh, start, count) in kit?.Drawn ?? [])
                    if (fresh.Contains(id))
                    {
                        mesh.SurfaceUpdateVertexRegion(0, start * 12, new byte[count * 12]);
                        _uploaded.Remove(mesh);
                        if (_building is not null) _mutatedWhileBuilding.Add(mesh);
                    }
        }
        if (_lifted.Count == ids.Count) return;
        var back = _lifted.Where(id => !ids.Contains(id, StringComparer.OrdinalIgnoreCase)).ToArray();
        if (back.Length == 0) return;
        _lifted.ExceptWith(back);
        var pieces = back.Select(id => _piecesById.GetValueOrDefault(id)).OfType<DecorSolvedPiece>().ToArray();
        RebuildRooms(pieces.Select(p => p.RoomId).ToHashSet());
        if (Array.Exists(pieces, p => DecorKitGeometry.IsScatterProp(p.ProfileOrModuleId))) RebuildScatter();
        ApplyCurrentCompareVisuals();
        // The rooms came back whole.
        Lift(ids);
    }

    // =============================================================================================
    //  What the mouse is doing
    // =============================================================================================

    /// <summary>Draws the state of an edit. Called every frame, and does nothing until something changed.</summary>
    public void SyncEdit(DecorEditSession? edit)
    {
        int revision = edit?.Revision ?? 0;
        if (revision == _editRevision) return;
        _editRevision = revision;
        if (_solution == null || edit == null)
        {
            _outlined = "";
            foreach (var root in new[] { _highlightRoot, _ghostRoot, _brushRoot })
                if (root != null && GodotObject.IsInstanceValid(root)) ClearChildren(root);
            _ghostsDrawn = [];
            if (_solution != null) Lift([]);
            return;
        }
        Lift(edit.Lifted);
        DrawGhosts(edit.Ghosts);
        DrawOutlines(edit);
        DrawBrush(edit);
    }

    private void DrawGhosts(IReadOnlyList<DecorGhost> ghosts)
    {
        _ghostRoot = EnsureChildNode(_ghostRoot, "DecorEditGhosts");
        if (ghosts.Count == _ghostsDrawn.Length && !ghosts.Where((g, i) => g.Piece != _ghostsDrawn[i]).Any()) return;
        // A long stroke only grows, so what is drawn already can stay.
        int kept = _ghostsDrawn.Length;
        if (kept > ghosts.Count || _ghostsDrawn.Where((p, i) => p != ghosts[i].Piece).Any())
        {
            ClearChildren(_ghostRoot);
            kept = 0;
        }
        _ghostsDrawn = [.. ghosts.Select(g => g.Piece)];
        Draw(_ghostRoot, ghosts.Skip(kept).Where(g => !g.Blocked).Select(g => g.Piece), null);
        Draw(_ghostRoot, ghosts.Skip(kept).Where(g => g.Blocked).Select(g => g.Piece), BlockedColor with { A = .6f });
    }

    private void DrawOutlines(DecorEditSession edit)
    {
        string key = edit.Hover + "|" + string.Join(' ', edit.Selection) + "|" + string.Join(' ', edit.Marked) + "|" + edit.Lifted.Count + "|" + edit.Ghosts.Count;
        if (key == _outlined) return;
        _outlined = key;
        ClearChildren(_highlightRoot!);
        var chosen = edit.Selection.Where(id => !_lifted.Contains(id)).Select(id => _piecesById.GetValueOrDefault(id)).OfType<DecorSolvedPiece>().ToArray();
        Draw(_highlightRoot!, chosen, SelectedColor with { A = .34f });
        foreach (var piece in chosen.Take(64))
        {
            // Seen through walls, so that a selection is never lost.
            var pad = new NVec3(1.25f);
            _highlightRoot!.AddChild(Overlay(BuildWireBoxMesh(piece.BoundsMin - pad, piece.BoundsMax + pad, SelectedColor with { A = .8f }), Colors.White, true));
        }
        if (edit.Hover is { } over && !edit.Selection.Contains(over) && _piecesById.TryGetValue(over, out var hovered))
            Draw(_highlightRoot!, [hovered], HoverColor with { A = DecorHandEdits.IsMovable(hovered) ? .38f : .16f });
        if (edit.Marked.Count > 0)
            Draw(_highlightRoot!, edit.Marked.Select(id => _piecesById.GetValueOrDefault(id)).OfType<DecorSolvedPiece>(), BlockedColor with { A = .5f });
    }

    /// <summary>Draws pieces with their own materials, or flat in one colour.</summary>
    private void Draw(Node3D parent, IEnumerable<DecorSolvedPiece> source, Color? flat)
    {
        var pieces = new Dictionary<string, DecorSolvedPiece>(StringComparer.OrdinalIgnoreCase);
        foreach (var piece in source) pieces[piece.PieceId] = piece;
        if (pieces.Count == 0) return;
        foreach (var batch in DecorMeshBatcher.BatchPieces(pieces.Values).Batches)
        {
            if (batch.MergedMesh.IsEmpty) continue;
            var finish = _finishes.Of(batch);
            if (KitArrays.Build(batch, finish.Levels.X, pieces, _solution?.Joinery) is not { } kit) continue;
            var mesh = UploadKitMesh(kit);
            if (!_ghostMaterials.TryGetValue(batch.Key, out var own))
            {
                _ghostMaterials[batch.Key] = own = CreateBatchMaterial(batch, _assets, finish);
                if (!batch.IsGlass) LightSurface(own);
            }
            if (kit.Sways && own.Shader == EditorDecorShader.FixedLitInstance) own.Shader = EditorDecorShader.LitInstance;
            var material = own;
            if (flat is { } tint)
            {
                material = new ShaderMaterial { Shader = OwnShader(OutlineCode) };
                foreach (var name in (ReadOnlySpan<StringName>)[EditorDecorShader.AlbedoTexParam, EditorDecorShader.AlphaCutoffParam, EditorDecorShader.UvScaleParam])
                    material.SetShaderParameter(name, own.GetShaderParameter(name));
                material.SetShaderParameter("tint", tint);
            }
            parent.AddChild(new MeshInstance3D
            {
                Mesh = mesh,
                MaterialOverride = material,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                GIMode = GeometryInstance3D.GIModeEnum.Disabled,
                Layers = Enhanced ? EditorLighting.WorldLayerMask : 1,
            });
        }
    }

    private void DrawBrush(DecorEditSession edit)
    {
        _brushRoot = EnsureChildNode(_brushRoot, "DecorEditBrush");
        ClearChildren(_brushRoot);
        foreach (var spot in edit.Painted) Place(_disc ??= Circle(true), spot.At, spot.Radius, TintOf(spot.Mask) with { A = .2f }, false);
        if (edit.Brush is not { } brush) return;
        Color tint = edit.Tool switch { DecorEditTool.Erase => BlockedColor, DecorEditTool.Add => SelectedColor, _ => TintOf(edit.Mask) };
        Place(_ring ??= Circle(false), brush.At, brush.Radius, tint with { A = .95f }, true);
        Place(_disc ??= Circle(true), brush.At, brush.Radius, tint with { A = .13f }, false);

        static Color TintOf(DecorMaskBrushKind mask) => mask switch
        {
            DecorMaskBrushKind.Moss => new(.36f, .85f, .3f),
            DecorMaskBrushKind.Wear => new(1, .62f, .22f),
            DecorMaskBrushKind.Damage => new(.95f, .3f, .22f),
            DecorMaskBrushKind.NoDecoration => new(.4f, .7f, 1),
            _ => new(.95f, .95f, .95f),
        };
        void Place(ArrayMesh mesh, DecorSurfaceHit at, float radius, Color color, bool through)
        {
            var node = Overlay(mesh, color, through);
            var up = Coords.ToGodot(at.Normal).Normalized();
            var side = up.Cross(Mathf.Abs(up.Y) < .9f ? Vector3.Up : Vector3.Right).Normalized();
            node.Transform = new Transform3D(new Basis(side, up, side.Cross(up)).Scaled(Vector3.One * radius), Coords.ToGodot(at.Position + at.Normal * 1.5f));
            _brushRoot.AddChild(node);
        }
    }

    private static MeshInstance3D Overlay(ArrayMesh mesh, Color color, bool through) => new()
    {
        Mesh = mesh,
        MaterialOverride = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            AlbedoColor = color,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            NoDepthTest = through,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            DisableFog = true,
        },
        CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        GIMode = GeometryInstance3D.GIModeEnum.Disabled,
    };

    /// <summary>A circle of radius 1 across the Y axis: filled, or a thin band along its edge.</summary>
    private static ArrayMesh Circle(bool filled)
    {
        const int steps = 48;
        var points = new Vector3[steps * 2];
        var colors = new Color[steps * 2];
        var indices = new int[steps * 6];
        for (int i = 0; i < steps; i++)
        {
            var edge = new Vector3(Mathf.Cos(i * Mathf.Tau / steps), 0, Mathf.Sin(i * Mathf.Tau / steps));
            (points[2 * i], points[2 * i + 1]) = (edge, edge * (filled ? 0 : .955f));
            colors[2 * i] = colors[2 * i + 1] = Colors.White;
            int next = (i + 1) % steps;
            ReadOnlySpan<int> quad = [2 * i, 2 * next, 2 * i + 1, 2 * i + 1, 2 * next, 2 * next + 1];
            quad.CopyTo(indices.AsSpan(i * 6));
        }
        using var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = points;
        arrays[(int)Mesh.ArrayType.Color] = colors;
        arrays[(int)Mesh.ArrayType.Index] = indices;
        var mesh = new ArrayMesh();
        mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }
}
