using System;
using Godot;
using VortexArena.Formats.Vmap;

namespace VortexArena.Game.Editor.Hud;

/// <summary>
/// Compact Godot <see cref="Control"/> that renders a single <see cref="EditorIconId"/> via
/// <see cref="EditorIconPainter"/>. Redraws only when icon, colour, or size changes.
/// </summary>
public sealed partial class EditorIconRect : Control
{
    private EditorIconId _iconId = EditorIconId.ToolNone;
    private Color _iconColor = EditorHudPalette.Text;
    private float _iconSize = 16f;
    private float _strokeWidth = 1.5f;

    public EditorIconRect()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        SizeFlagsVertical = SizeFlags.ShrinkCenter;
        TextureFilter = TextureFilterEnum.Linear;
        CustomMinimumSize = new Vector2(_iconSize, _iconSize);
    }

    public EditorIconRect(EditorIconId iconId, float size = 16f, Color? color = null) : this()
    {
        _iconId = iconId;
        _iconSize = MathF.Max(8f, size);
        _iconColor = color ?? EditorHudPalette.Text;
        CustomMinimumSize = new Vector2(_iconSize, _iconSize);
    }

    public EditorIconId IconId
    {
        get => _iconId;
        set
        {
            if (_iconId == value) return;
            _iconId = value;
            QueueRedraw();
        }
    }

    public Color IconColor
    {
        get => _iconColor;
        set
        {
            if (_iconColor == value) return;
            _iconColor = value;
            QueueRedraw();
        }
    }

    public float IconSize
    {
        get => _iconSize;
        set
        {
            float clamped = MathF.Max(8f, value);
            if (MathF.Abs(_iconSize - clamped) < 0.01f) return;
            _iconSize = clamped;
            CustomMinimumSize = new Vector2(_iconSize, _iconSize);
            QueueRedraw();
        }
    }

    public float StrokeWidth
    {
        get => _strokeWidth;
        set
        {
            float clamped = MathF.Max(1f, value);
            if (MathF.Abs(_strokeWidth - clamped) < 0.01f) return;
            _strokeWidth = clamped;
            QueueRedraw();
        }
    }

    private bool _subscribedAtlas;

    public override void _EnterTree()
    {
        base._EnterTree();
        if (!EditorIconAtlas.IsBakedReady && !_subscribedAtlas)
        {
            _subscribedAtlas = true;
            EditorIconAtlas.AtlasReady += OnAtlasReady;
        }
    }

    public override void _ExitTree()
    {
        if (_subscribedAtlas)
        {
            _subscribedAtlas = false;
            EditorIconAtlas.AtlasReady -= OnAtlasReady;
        }
        base._ExitTree();
    }

    private void OnAtlasReady()
    {
        _subscribedAtlas = false;
        if (GodotObject.IsInstanceValid(this) && IsInsideTree())
            QueueRedraw();
    }

    public override void _Draw()
    {
        float side = MathF.Min(Size.X, Size.Y);
        if (side <= 1f)
            return;

        Vector2 origin = (Size - new Vector2(side, side)) * 0.5f;
        var dest = new Rect2(origin, new Vector2(side, side));
        if (_iconColor.A >= 0.999f
            && MathF.Abs(_strokeWidth - 1.5f) < 0.05f
            && EditorIconAtlas.TryGetGlyph(_iconId, side, out Texture2D atlas, out Rect2 src))
        {
            DrawTextureRectRegion(atlas, dest, src, _iconColor);
            return;
        }
        EditorIconPainter.Draw(this, _iconId, dest, _iconColor, _strokeWidth);
    }
}
