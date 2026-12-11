using System;
using Godot;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Editor.Hud;

namespace VortexArena.Game.Editor.Blocks;

/// <summary>
/// Procedural crisp isometric / vector icon tile drawn via <see cref="_Draw"/> (backlog K4 &amp; K5,
/// overhaul plan §8 mockups 5–6). Zero <c>_Process</c> overhead; redraws only when configured properties change.
/// </summary>
public sealed partial class EditorBlockIconTile : Control
{
    private BlocksSlotKind _kind = BlocksSlotKind.Material;
    private string _itemId = BlockMaterialCatalog.DefaultMaterialId;
    private BlockShape _shape = BlockShape.Block;
    private byte _flags;
    private Color _tint = new(0.71f, 0.36f, 0.27f, 1f);
    private bool _isTranslucent;
    private bool _isEmissive;
    private float _tileSize = 34f;

    public EditorBlockIconTile()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        CustomMinimumSize = new Vector2(_tileSize, _tileSize);
    }

    public float TileSize
    {
        get => _tileSize;
        set
        {
            float clamped = Math.Clamp(value, 14f, 140f);
            if (MathF.Abs(_tileSize - clamped) < 0.25f)
                return;
            _tileSize = clamped;
            CustomMinimumSize = new Vector2(_tileSize, _tileSize);
            QueueRedraw();
        }
    }

    /// <summary>Configure this tile to paint a semantic block material in <paramref name="shape"/>.</summary>
    public void SetMaterial(BlockMaterialDef def, BlockShape shape = BlockShape.Block, byte flags = 0)
    {
        ArgumentNullException.ThrowIfNull(def);
        Color nextTint = FromRgba(def.PreviewRgba);
        if (_kind == BlocksSlotKind.Material
            && string.Equals(_itemId, def.Id, StringComparison.OrdinalIgnoreCase)
            && _shape == shape
            && _flags == flags
            && _isTranslucent == def.IsTranslucent
            && _isEmissive == def.IsEmissive
            && _tint == nextTint)
        {
            return;
        }

        _kind = BlocksSlotKind.Material;
        _itemId = def.Id;
        _shape = shape;
        _flags = flags;
        _tint = nextTint;
        _isTranslucent = def.IsTranslucent;
        _isEmissive = def.IsEmissive;
        QueueRedraw();
    }

    /// <summary>Configure this tile to paint a K6 gameplay piece icon.</summary>
    public void SetGameplayPiece(BlocksGameplayPiece piece)
    {
        ArgumentNullException.ThrowIfNull(piece);
        Color nextTint = FromRgba(piece.PreviewRgba);
        if (_kind == BlocksSlotKind.GameplayPiece
            && string.Equals(_itemId, piece.Id, StringComparison.OrdinalIgnoreCase)
            && _tint == nextTint)
        {
            return;
        }

        _kind = BlocksSlotKind.GameplayPiece;
        _itemId = piece.Id;
        _shape = BlockShape.Block;
        _flags = 0;
        _tint = nextTint;
        _isTranslucent = false;
        _isEmissive = piece.IsLight;
        QueueRedraw();
    }

    /// <summary>Configure this tile to paint a K5 saved build multi-block stamp icon.</summary>
    public void SetSavedBuild(VmapSavedBuild build)
    {
        ArgumentNullException.ThrowIfNull(build);
        Color nextTint = FromRgba(build.PreviewRgba);
        if (_kind == BlocksSlotKind.SavedBuild
            && string.Equals(_itemId, build.Id, StringComparison.OrdinalIgnoreCase)
            && _tint == nextTint)
        {
            return;
        }

        _kind = BlocksSlotKind.SavedBuild;
        _itemId = build.Id;
        _shape = BlockShape.Block;
        _flags = 0;
        _tint = nextTint;
        _isTranslucent = false;
        _isEmissive = false;
        QueueRedraw();
    }

    /// <summary>Configure directly from a <see cref="BlocksHotbarSlot"/> and current active shape/flags.</summary>
    public void SetSlot(BlocksHotbarSlot slot, BlockShape activeShape, byte activeFlags)
    {
        ArgumentNullException.ThrowIfNull(slot);
        switch (slot.Kind)
        {
            case BlocksSlotKind.Material:
                SetMaterial(BlockMaterialCatalog.Resolve(slot.ItemId), activeShape, activeFlags);
                break;

            case BlocksSlotKind.GameplayPiece:
                if (EditorBlocksGameplay.TryGet(slot.ItemId, out BlocksGameplayPiece? piece))
                    SetGameplayPiece(piece);
                else
                    SetRawTint(BlocksSlotKind.GameplayPiece, slot.ItemId, FromRgba(slot.PreviewRgba));
                break;

            case BlocksSlotKind.SavedBuild:
                SetRawTint(BlocksSlotKind.SavedBuild, slot.ItemId, FromRgba(slot.PreviewRgba));
                break;
        }
    }

    private void SetRawTint(BlocksSlotKind kind, string itemId, Color tint)
    {
        if (_kind == kind && string.Equals(_itemId, itemId, StringComparison.OrdinalIgnoreCase) && _tint == tint)
            return;
        _kind = kind;
        _itemId = itemId;
        _tint = tint;
        _isTranslucent = false;
        _isEmissive = false;
        QueueRedraw();
    }

    public static Color FromRgba(uint rgba)
    {
        float r = ((rgba >> 24) & 0xFF) / 255f;
        float g = ((rgba >> 16) & 0xFF) / 255f;
        float b = ((rgba >> 8) & 0xFF) / 255f;
        float a = (rgba & 0xFF) / 255f;
        return new Color(r, g, b, Math.Clamp(a, 0.35f, 1f));
    }

    public override void _Draw()
    {
        Vector2 size = Size;
        if (size.X < 4f || size.Y < 4f)
            return;

        Vector2 center = size * 0.5f;
        float radius = MathF.Min(size.X, size.Y) * 0.42f;

        switch (_kind)
        {
            case BlocksSlotKind.Material:
                DrawMaterialShape(center, radius);
                break;

            case BlocksSlotKind.GameplayPiece:
                DrawGameplayGlyph(center, radius);
                break;

            case BlocksSlotKind.SavedBuild:
                DrawSavedBuildGlyph(center, radius);
                break;
        }
    }

    private void DrawMaterialShape(Vector2 center, float r)
    {
        float alpha = _isTranslucent ? 0.78f : 1f;
        Color topColor = _tint.Lightened(0.24f);
        Color leftColor = _tint;
        Color rightColor = _tint.Darkened(0.26f);
        topColor.A = alpha;
        leftColor.A = alpha;
        rightColor.A = alpha;

        Color rim = _isEmissive
            ? new Color(1f, 0.96f, 0.72f, 0.95f)
            : new Color(0.06f, 0.09f, 0.14f, 0.78f);

        if (_isEmissive)
        {
            DrawCircle(center, r * 0.96f, new Color(1f, 0.88f, 0.42f, 0.22f));
        }

        switch (_shape)
        {
            case BlockShape.Block:
                DrawIsoBox(center, r * 0.88f, r * 0.50f, -r * 0.52f, r * 0.52f, topColor, leftColor, rightColor, rim);
                break;

            case BlockShape.Slab:
            {
                bool topHalf = (_flags & BlockCell.FlagTopHalf) != 0;
                float yTop = topHalf ? -r * 0.52f : 0f;
                float yBot = topHalf ? 0f : r * 0.52f;
                DrawIsoBox(center, r * 0.88f, r * 0.48f, yTop, yBot, topColor, leftColor, rightColor, rim);
                break;
            }

            case BlockShape.Ramp:
            {
                // Crisp isometric sloped wedge rising from bottom-left to top-right.
                Vector2 bL = center + new Vector2(-r * 0.84f, r * 0.26f);
                Vector2 bM = center + new Vector2(0f, r * 0.68f);
                Vector2 bR = center + new Vector2(r * 0.84f, r * 0.26f);
                Vector2 tR = center + new Vector2(r * 0.84f, -r * 0.52f);
                Vector2 tB = center + new Vector2(0f, -r * 0.88f);

                DrawColoredPolygon(new[] { bL, bM, tR, tB }, topColor);
                DrawColoredPolygon(new[] { bM, bR, tR }, rightColor);
                DrawPolyline(new[] { bL, bM, bR, tR, tB, bL }, rim, 1.3f, antialiased: true);
                DrawLine(bM, tR, rim, 1.1f, antialiased: true);
                break;
            }

            case BlockShape.Stairs:
            {
                // Three stepped risers built out of crisp isometric slices.
                float rx = r * 0.82f;
                float ry = r * 0.44f;
                DrawIsoBox(center + new Vector2(0f, r * 0.24f), rx, ry, 0f, r * 0.34f, topColor, leftColor, rightColor, rim);
                DrawIsoBox(center + new Vector2(r * 0.14f, -r * 0.04f), rx * 0.72f, ry * 0.74f, -r * 0.06f, r * 0.22f, topColor, leftColor, rightColor, rim);
                DrawIsoBox(center + new Vector2(r * 0.28f, -r * 0.30f), rx * 0.44f, ry * 0.48f, -r * 0.14f, r * 0.10f, topColor, leftColor, rightColor, rim);
                break;
            }

            case BlockShape.Pillar:
                DrawIsoBox(center, r * 0.42f, r * 0.24f, -r * 0.68f, r * 0.68f, topColor, leftColor, rightColor, rim);
                break;

            case BlockShape.Arch:
            {
                // Left jamb, right jamb, and arched lintel header.
                DrawIsoBox(center + new Vector2(-r * 0.42f, r * 0.14f), r * 0.32f, r * 0.24f, -r * 0.48f, r * 0.52f, topColor, leftColor, rightColor, rim);
                DrawIsoBox(center + new Vector2(r * 0.42f, r * 0.14f), r * 0.32f, r * 0.24f, -r * 0.48f, r * 0.52f, topColor, leftColor, rightColor, rim);
                DrawIsoBox(center + new Vector2(0f, -r * 0.36f), r * 0.84f, r * 0.34f, -r * 0.34f, r * 0.04f, topColor, leftColor, rightColor, rim);
                break;
            }
        }

        if (_isTranslucent)
        {
            // Subtle diagonal specular reflection line for glass/window/water tiles.
            Color sheen = new(1f, 1f, 1f, 0.52f);
            DrawLine(center + new Vector2(-r * 0.32f, -r * 0.18f), center + new Vector2(r * 0.18f, -r * 0.44f), sheen, 1.4f, antialiased: true);
        }
    }

    private void DrawIsoBox(
        Vector2 center,
        float halfW,
        float halfIsoY,
        float topOffsetY,
        float botOffsetY,
        Color topColor,
        Color leftColor,
        Color rightColor,
        Color rim)
    {
        Vector2 topN = center + new Vector2(0f, topOffsetY - halfIsoY);
        Vector2 topE = center + new Vector2(halfW, topOffsetY);
        Vector2 topS = center + new Vector2(0f, topOffsetY + halfIsoY);
        Vector2 topW = center + new Vector2(-halfW, topOffsetY);

        Vector2 botE = center + new Vector2(halfW, botOffsetY);
        Vector2 botS = center + new Vector2(0f, botOffsetY + halfIsoY);
        Vector2 botW = center + new Vector2(-halfW, botOffsetY);

        DrawColoredPolygon(new[] { topN, topE, topS, topW }, topColor);
        DrawColoredPolygon(new[] { topW, topS, botS, botW }, leftColor);
        DrawColoredPolygon(new[] { topS, topE, botE, botS }, rightColor);

        DrawPolyline(new[] { topN, topE, botE, botS, botW, topW, topN }, rim, 1.25f, antialiased: true);
        DrawLine(topW, topS, rim, 1.0f, antialiased: true);
        DrawLine(topE, topS, rim, 1.0f, antialiased: true);
        DrawLine(topS, botS, rim, 1.0f, antialiased: true);
    }

    private void DrawGameplayGlyph(Vector2 center, float r)
    {
        float stroke = Math.Clamp(r * 0.14f, 1.6f, 3.0f);
        Color c = _tint;
        Color soft = new(c.R, c.G, c.B, 0.22f);

        if (_itemId.StartsWith("spawn", StringComparison.OrdinalIgnoreCase))
        {
            // Minimalist player silhouette (matching Mockup 5 slot 8).
            DrawCircle(center + new Vector2(0f, -r * 0.36f), r * 0.26f, soft);
            DrawArc(center + new Vector2(0f, -r * 0.36f), r * 0.26f, 0f, Mathf.Tau, 20, c, stroke, true);
            DrawArc(center + new Vector2(0f, r * 0.56f), r * 0.54f, Mathf.Pi * 1.12f, Mathf.Pi * 1.88f, 18, c, stroke, true);
        }
        else if (_itemId.Equals("jump_pad", StringComparison.OrdinalIgnoreCase))
        {
            // Base pad + upward launch arrow (matching Mockup 5 slot 9).
            DrawLine(center + new Vector2(-r * 0.65f, r * 0.52f), center + new Vector2(r * 0.65f, r * 0.52f), c, stroke * 1.15f, true);
            DrawLine(center + new Vector2(0f, r * 0.45f), center + new Vector2(0f, -r * 0.58f), c, stroke, true);
            DrawPolyline(new[]
            {
                center + new Vector2(-r * 0.36f, -r * 0.22f),
                center + new Vector2(0f, -r * 0.60f),
                center + new Vector2(r * 0.36f, -r * 0.22f),
            }, c, stroke, true);
        }
        else if (_itemId.Equals("teleporter", StringComparison.OrdinalIgnoreCase))
        {
            // Concentric portal rings + crosshair ticks.
            DrawCircle(center, r * 0.58f, soft);
            DrawArc(center, r * 0.58f, 0f, Mathf.Tau, 24, c, stroke, true);
            DrawArc(center, r * 0.26f, 0f, Mathf.Tau, 18, c, stroke * 0.9f, true);
            DrawLine(center + new Vector2(-r * 0.80f, 0f), center + new Vector2(-r * 0.44f, 0f), c, stroke * 0.85f, true);
            DrawLine(center + new Vector2(r * 0.44f, 0f), center + new Vector2(r * 0.80f, 0f), c, stroke * 0.85f, true);
            DrawLine(center + new Vector2(0f, -r * 0.80f), center + new Vector2(0f, -r * 0.44f), c, stroke * 0.85f, true);
            DrawLine(center + new Vector2(0f, r * 0.44f), center + new Vector2(0f, r * 0.80f), c, stroke * 0.85f, true);
        }
        else if (_itemId.StartsWith("item_health", StringComparison.OrdinalIgnoreCase)
                 || _itemId.StartsWith("item_mega", StringComparison.OrdinalIgnoreCase))
        {
            // Crisp medical plus cross.
            float arm = r * 0.62f;
            float thick = Math.Max(stroke * 1.5f, r * 0.26f);
            DrawLine(center + new Vector2(-arm, 0f), center + new Vector2(arm, 0f), c, thick, true);
            DrawLine(center + new Vector2(0f, -arm), center + new Vector2(0f, arm), c, thick, true);
        }
        else if (_itemId.StartsWith("item_armor", StringComparison.OrdinalIgnoreCase))
        {
            // Heraldic shield outline.
            Vector2[] shield =
            {
                center + new Vector2(0f, -r * 0.68f),
                center + new Vector2(r * 0.58f, -r * 0.40f),
                center + new Vector2(r * 0.48f, r * 0.22f),
                center + new Vector2(0f, r * 0.72f),
                center + new Vector2(-r * 0.48f, r * 0.22f),
                center + new Vector2(-r * 0.58f, -r * 0.40f),
            };
            DrawColoredPolygon(shield, soft);
            DrawPolyline(new[] { shield[0], shield[1], shield[2], shield[3], shield[4], shield[5], shield[0] }, c, stroke, true);
        }
        else if (_itemId.StartsWith("flag_", StringComparison.OrdinalIgnoreCase))
        {
            // Flag pole + pennant.
            DrawLine(center + new Vector2(-r * 0.42f, r * 0.68f), center + new Vector2(-r * 0.42f, -r * 0.68f), EditorHudPalette.Bright, stroke, true);
            Vector2[] pennant =
            {
                center + new Vector2(-r * 0.38f, -r * 0.64f),
                center + new Vector2(r * 0.62f, -r * 0.32f),
                center + new Vector2(-r * 0.38f, 0.04f * r),
            };
            DrawColoredPolygon(pennant, c);
        }
        else if (_itemId.StartsWith("light_", StringComparison.OrdinalIgnoreCase))
        {
            // Radiant light orb with rays.
            DrawCircle(center, r * 0.58f, new Color(c.R, c.G, c.B, 0.25f));
            DrawCircle(center, r * 0.32f, c);
            for (int i = 0; i < 8; i++)
            {
                float a = i * Mathf.Tau / 8f;
                Vector2 d = new(MathF.Cos(a), MathF.Sin(a));
                DrawLine(center + d * (r * 0.46f), center + d * (r * 0.76f), c, stroke * 0.85f, true);
            }
        }
        else
        {
            // Weapon lightning bolt icon (matching Mockup 6 Weapon tile).
            Vector2[] bolt =
            {
                center + new Vector2(r * 0.14f, -r * 0.72f),
                center + new Vector2(-r * 0.42f, r * 0.06f),
                center + new Vector2(r * 0.04f, r * 0.06f),
                center + new Vector2(-r * 0.18f, r * 0.74f),
                center + new Vector2(r * 0.44f, -r * 0.08f),
                center + new Vector2(-r * 0.02f, -r * 0.08f),
            };
            DrawColoredPolygon(bolt, c);
        }
    }

    private void DrawSavedBuildGlyph(Vector2 center, float r)
    {
        Color top = _tint.Lightened(0.24f);
        Color left = _tint;
        Color right = _tint.Darkened(0.26f);
        Color rim = new(0.06f, 0.09f, 0.14f, 0.85f);

        // Two stacked mini isometric cubes representing a reusable multi-block build stamp.
        DrawIsoBox(center + new Vector2(-r * 0.24f, r * 0.18f), r * 0.46f, r * 0.26f, -r * 0.26f, r * 0.28f, top, left, right, rim);
        DrawIsoBox(center + new Vector2(r * 0.24f, r * 0.18f), r * 0.46f, r * 0.26f, -r * 0.26f, r * 0.28f, top, left, right, rim);
        DrawIsoBox(center + new Vector2(0f, -r * 0.28f), r * 0.48f, r * 0.27f, -r * 0.28f, r * 0.26f,
            EditorHudPalette.Accent.Lightened(0.18f), EditorHudPalette.Accent, EditorHudPalette.Accent.Darkened(0.25f), rim);
    }
}
