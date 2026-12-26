using System;
using Godot;
using VortexArena.Formats.Vmap;

namespace VortexArena.Game.Editor.Hud;

/// <summary>
/// Crisp procedural vector icon painter for every <see cref="EditorIconId"/> (backlog H1).
///
/// Drawing icons directly as normalized 0..1 geometry onto any <see cref="CanvasItem"/> keeps the
/// toolkit crisp at every <c>cl_editor_hud_scale</c> factor without adding bitmap texture assets or
/// VFS dependencies. Every method avoids string-keyed Godot calls so <see cref="EditorIconRect._Draw"/>
/// stays zero-allocation and warning-free under XG0001/XG0002.
/// </summary>
public static class EditorIconPainter
{
    /// <summary>Draw <paramref name="icon"/> inside <paramref name="rect"/> using <paramref name="color"/>.</summary>
    public static void Draw(CanvasItem canvas, EditorIconId icon, Rect2 rect, Color color, float strokeWidth = 1.5f)
    {
        if (rect.Size.X <= 1f || rect.Size.Y <= 1f)
            return;

        float w = MathF.Max(1f, strokeWidth);
        Color softFill = EditorHudPalette.WithAlpha(color, color.A * 0.24f);
        Color dimStroke = EditorHudPalette.WithAlpha(color, color.A * 0.55f);

        Vector2 P(float u, float v) => new(rect.Position.X + u * rect.Size.X, rect.Position.Y + v * rect.Size.Y);
        float S(float frac) => frac * MathF.Min(rect.Size.X, rect.Size.Y);

        switch (icon)
        {
            case EditorIconId.ToolNone:
                DrawEye(canvas, P, S, color, w, slashed: false);
                break;

            case EditorIconId.ToolSelect:
            {
                Vector2[] arrow = { P(0.20f, 0.12f), P(0.20f, 0.84f), P(0.41f, 0.64f), P(0.57f, 0.90f), P(0.68f, 0.84f), P(0.52f, 0.58f), P(0.79f, 0.56f), P(0.20f, 0.12f) };
                canvas.DrawColoredPolygon(arrow[..^1], softFill);
                canvas.DrawPolyline(arrow, color, w, antialiased: true);
                break;
            }

            case EditorIconId.ToolBrush:
                DrawIsoCube(canvas, P, color, dimStroke, w);
                break;

            case EditorIconId.ToolFace:
            {
                DrawIsoCube(canvas, P, dimStroke, dimStroke, w);
                Vector2[] topFace = { P(0.50f, 0.12f), P(0.84f, 0.30f), P(0.50f, 0.48f), P(0.16f, 0.30f) };
                canvas.DrawColoredPolygon(topFace, EditorHudPalette.WithAlpha(color, color.A * 0.42f));
                Vector2[] topLoop = { topFace[0], topFace[1], topFace[2], topFace[3], topFace[0] };
                canvas.DrawPolyline(topLoop, color, w * 1.15f, antialiased: true);
                break;
            }

            case EditorIconId.ToolEdge:
            {
                DrawIsoCube(canvas, P, dimStroke, dimStroke, w * 0.9f);
                canvas.DrawLine(P(0.50f, 0.48f), P(0.50f, 0.88f), color, w * 1.65f, antialiased: true);
                canvas.DrawCircle(P(0.50f, 0.48f), S(0.08f), color);
                canvas.DrawCircle(P(0.50f, 0.88f), S(0.08f), color);
                break;
            }

            case EditorIconId.ToolVertex:
            {
                canvas.DrawLine(P(0.18f, 0.78f), P(0.50f, 0.46f), dimStroke, w, antialiased: true);
                canvas.DrawLine(P(0.82f, 0.78f), P(0.50f, 0.46f), dimStroke, w, antialiased: true);
                canvas.DrawLine(P(0.50f, 0.14f), P(0.50f, 0.46f), dimStroke, w, antialiased: true);
                float hs = S(0.16f);
                var handle = new Rect2(P(0.50f, 0.46f) - new Vector2(hs, hs), new Vector2(hs * 2f, hs * 2f));
                canvas.DrawRect(handle, softFill, filled: true);
                canvas.DrawRect(handle, color, filled: false, width: w);
                canvas.DrawCircle(P(0.18f, 0.78f), S(0.06f), color);
                canvas.DrawCircle(P(0.82f, 0.78f), S(0.06f), color);
                canvas.DrawCircle(P(0.50f, 0.14f), S(0.06f), color);
                break;
            }

            case EditorIconId.ToolPatch:
            {
                Vector2 p0 = P(0.14f, 0.78f);
                Vector2 p1 = P(0.32f, 0.16f);
                Vector2 p2 = P(0.86f, 0.24f);
                canvas.DrawLine(p0, p1, dimStroke, w * 0.85f, antialiased: true);
                canvas.DrawLine(p1, p2, dimStroke, w * 0.85f, antialiased: true);
                var curve = new Vector2[11];
                for (int i = 0; i < curve.Length; i++)
                {
                    float t = i / (float)(curve.Length - 1);
                    float u = 1f - t;
                    curve[i] = u * u * p0 + 2f * u * t * p1 + t * t * p2;
                }
                canvas.DrawPolyline(curve, color, w * 1.2f, antialiased: true);
                canvas.DrawCircle(p0, S(0.075f), color);
                canvas.DrawCircle(p1, S(0.085f), color);
                canvas.DrawCircle(p2, S(0.075f), color);
                break;
            }

            case EditorIconId.ToolShader:
            {
                var frame = new Rect2(P(0.14f, 0.14f), new Vector2(rect.Size.X * 0.72f, rect.Size.Y * 0.72f));
                Vector2 half = frame.Size * 0.5f;
                canvas.DrawRect(new Rect2(frame.Position, half), color, filled: true);
                canvas.DrawRect(new Rect2(frame.Position + half, half), color, filled: true);
                canvas.DrawRect(new Rect2(frame.Position + new Vector2(half.X, 0f), half), softFill, filled: true);
                canvas.DrawRect(new Rect2(frame.Position + new Vector2(0f, half.Y), half), softFill, filled: true);
                canvas.DrawRect(frame, color, filled: false, width: w);
                break;
            }

            case EditorIconId.ToolEntity:
            {
                Vector2[] diamond = { P(0.50f, 0.10f), P(0.88f, 0.50f), P(0.50f, 0.90f), P(0.12f, 0.50f), P(0.50f, 0.10f) };
                canvas.DrawColoredPolygon(diamond[..^1], softFill);
                canvas.DrawPolyline(diamond, color, w, antialiased: true);
                canvas.DrawCircle(P(0.50f, 0.50f), S(0.10f), color);
                break;
            }

            case EditorIconId.ToolLight:
            {
                Vector2 c = P(0.50f, 0.50f);
                canvas.DrawCircle(c, S(0.18f), softFill);
                canvas.DrawArc(c, S(0.18f), 0f, MathF.Tau, 18, color, w, antialiased: true);
                for (int i = 0; i < 8; i++)
                {
                    float ang = i * (MathF.Tau / 8f);
                    Vector2 dir = new(MathF.Cos(ang), MathF.Sin(ang));
                    canvas.DrawLine(c + dir * S(0.28f), c + dir * S(0.42f), color, w, antialiased: true);
                }
                break;
            }

            case EditorIconId.ToolPaint:
            {
                canvas.DrawLine(P(0.78f, 0.16f), P(0.44f, 0.50f), color, w * 1.4f, antialiased: true);
                Vector2[] tip = { P(0.46f, 0.48f), P(0.54f, 0.56f), P(0.38f, 0.78f), P(0.16f, 0.84f), P(0.22f, 0.62f), P(0.46f, 0.48f) };
                canvas.DrawColoredPolygon(tip[..^1], softFill);
                canvas.DrawPolyline(tip, color, w, antialiased: true);
                break;
            }

            case EditorIconId.ToolWaypoint:
            {
                Vector2 a = P(0.24f, 0.74f);
                Vector2 b = P(0.76f, 0.26f);
                canvas.DrawLine(a, b, dimStroke, w, antialiased: true);
                DrawArrowHead(canvas, b - (b - a).Normalized() * S(0.14f), (b - a).Normalized(), S(0.14f), color, w);
                canvas.DrawCircle(a, S(0.11f), softFill);
                canvas.DrawArc(a, S(0.11f), 0f, MathF.Tau, 16, color, w, antialiased: true);
                canvas.DrawCircle(b, S(0.11f), color);
                break;
            }

            case EditorIconId.ToolClip:
            {
                var box = new Rect2(P(0.18f, 0.22f), new Vector2(rect.Size.X * 0.64f, rect.Size.Y * 0.56f));
                canvas.DrawRect(box, softFill, filled: true);
                canvas.DrawRect(box, dimStroke, filled: false, width: w);
                DrawDashedLine(canvas, P(0.12f, 0.86f), P(0.88f, 0.14f), 4, color, w * 1.3f);
                break;
            }

            case EditorIconId.ToolMeasure:
            {
                Vector2[] ruler = { P(0.14f, 0.68f), P(0.68f, 0.14f), P(0.86f, 0.32f), P(0.32f, 0.86f), P(0.14f, 0.68f) };
                canvas.DrawColoredPolygon(ruler[..^1], softFill);
                canvas.DrawPolyline(ruler, color, w, antialiased: true);
                canvas.DrawLine(P(0.34f, 0.48f), P(0.42f, 0.56f), color, w, antialiased: true);
                canvas.DrawLine(P(0.48f, 0.34f), P(0.56f, 0.42f), color, w, antialiased: true);
                canvas.DrawLine(P(0.60f, 0.22f), P(0.68f, 0.30f), color, w, antialiased: true);
                break;
            }

            case EditorIconId.ModeMove:
            {
                canvas.DrawLine(P(0.50f, 0.14f), P(0.50f, 0.86f), color, w, antialiased: true);
                canvas.DrawLine(P(0.14f, 0.50f), P(0.86f, 0.50f), color, w, antialiased: true);
                float ah = S(0.13f);
                DrawArrowHead(canvas, P(0.50f, 0.14f), Vector2.Up, ah, color, w);
                DrawArrowHead(canvas, P(0.50f, 0.86f), Vector2.Down, ah, color, w);
                DrawArrowHead(canvas, P(0.14f, 0.50f), Vector2.Left, ah, color, w);
                DrawArrowHead(canvas, P(0.86f, 0.50f), Vector2.Right, ah, color, w);
                break;
            }

            case EditorIconId.ModeRotate:
            {
                Vector2 c = P(0.50f, 0.52f);
                float r = S(0.32f);
                canvas.DrawArc(c, r, -MathF.PI * 0.72f, MathF.PI * 0.92f, 22, color, w, antialiased: true);
                float endAng = -MathF.PI * 0.72f;
                Vector2 tip = c + new Vector2(MathF.Cos(endAng), MathF.Sin(endAng)) * r;
                Vector2 tangent = new(MathF.Sin(endAng), -MathF.Cos(endAng));
                DrawArrowHead(canvas, tip, tangent, S(0.14f), color, w);
                break;
            }

            case EditorIconId.ModeScale:
            {
                var outer = new Rect2(P(0.14f, 0.14f), new Vector2(rect.Size.X * 0.72f, rect.Size.Y * 0.72f));
                canvas.DrawRect(outer, dimStroke, filled: false, width: w);
                var inner = new Rect2(P(0.14f, 0.54f), new Vector2(rect.Size.X * 0.32f, rect.Size.Y * 0.32f));
                canvas.DrawRect(inner, softFill, filled: true);
                canvas.DrawRect(inner, color, filled: false, width: w);
                canvas.DrawLine(P(0.46f, 0.54f), P(0.80f, 0.20f), color, w, antialiased: true);
                DrawArrowHead(canvas, P(0.80f, 0.20f), new Vector2(1f, -1f).Normalized(), S(0.14f), color, w);
                break;
            }

            case EditorIconId.ModeCreate:
            {
                canvas.DrawLine(P(0.50f, 0.16f), P(0.50f, 0.84f), color, w * 1.35f, antialiased: true);
                canvas.DrawLine(P(0.16f, 0.50f), P(0.84f, 0.50f), color, w * 1.35f, antialiased: true);
                break;
            }

            case EditorIconId.ModePaste:
            {
                var board = new Rect2(P(0.22f, 0.22f), new Vector2(rect.Size.X * 0.56f, rect.Size.Y * 0.66f));
                canvas.DrawRect(board, softFill, filled: true);
                canvas.DrawRect(board, color, filled: false, width: w);
                var clip = new Rect2(P(0.36f, 0.12f), new Vector2(rect.Size.X * 0.28f, rect.Size.Y * 0.14f));
                canvas.DrawRect(clip, color, filled: true);
                canvas.DrawLine(P(0.34f, 0.48f), P(0.66f, 0.48f), color, w, antialiased: true);
                canvas.DrawLine(P(0.34f, 0.66f), P(0.60f, 0.66f), color, w, antialiased: true);
                break;
            }

            case EditorIconId.ActionCopy:
            {
                var back = new Rect2(P(0.16f, 0.14f), new Vector2(rect.Size.X * 0.48f, rect.Size.Y * 0.56f));
                var front = new Rect2(P(0.36f, 0.30f), new Vector2(rect.Size.X * 0.48f, rect.Size.Y * 0.56f));
                canvas.DrawRect(back, dimStroke, filled: false, width: w);
                canvas.DrawRect(front, softFill, filled: true);
                canvas.DrawRect(front, color, filled: false, width: w);
                break;
            }

            case EditorIconId.ActionDelete:
            {
                canvas.DrawLine(P(0.18f, 0.26f), P(0.82f, 0.26f), color, w, antialiased: true);
                canvas.DrawLine(P(0.38f, 0.16f), P(0.62f, 0.16f), color, w, antialiased: true);
                Vector2[] bin = { P(0.26f, 0.28f), P(0.30f, 0.86f), P(0.70f, 0.86f), P(0.74f, 0.28f) };
                canvas.DrawColoredPolygon(bin, softFill);
                canvas.DrawPolyline(bin, color, w, antialiased: true);
                canvas.DrawLine(P(0.42f, 0.40f), P(0.44f, 0.74f), color, w, antialiased: true);
                canvas.DrawLine(P(0.58f, 0.40f), P(0.56f, 0.74f), color, w, antialiased: true);
                break;
            }

            case EditorIconId.ActionUndo:
            {
                canvas.DrawArc(P(0.54f, 0.58f), S(0.24f), -MathF.PI * 0.5f, MathF.PI * 0.5f, 14, color, w, antialiased: true);
                canvas.DrawLine(P(0.54f, 0.34f), P(0.22f, 0.34f), color, w, antialiased: true);
                canvas.DrawLine(P(0.54f, 0.82f), P(0.32f, 0.82f), color, w, antialiased: true);
                DrawArrowHead(canvas, P(0.22f, 0.34f), Vector2.Left, S(0.15f), color, w);
                break;
            }

            case EditorIconId.ActionRedo:
            {
                canvas.DrawArc(P(0.46f, 0.58f), S(0.24f), MathF.PI * 0.5f, MathF.PI * 1.5f, 14, color, w, antialiased: true);
                canvas.DrawLine(P(0.46f, 0.34f), P(0.78f, 0.34f), color, w, antialiased: true);
                canvas.DrawLine(P(0.46f, 0.82f), P(0.68f, 0.82f), color, w, antialiased: true);
                DrawArrowHead(canvas, P(0.78f, 0.34f), Vector2.Right, S(0.15f), color, w);
                break;
            }

            case EditorIconId.ActionSave:
            {
                Vector2[] disk = { P(0.16f, 0.14f), P(0.70f, 0.14f), P(0.86f, 0.30f), P(0.86f, 0.86f), P(0.16f, 0.86f), P(0.16f, 0.14f) };
                canvas.DrawColoredPolygon(disk[..^1], softFill);
                canvas.DrawPolyline(disk, color, w, antialiased: true);
                canvas.DrawRect(new Rect2(P(0.30f, 0.14f), new Vector2(rect.Size.X * 0.32f, rect.Size.Y * 0.24f)), color, filled: false, width: w);
                canvas.DrawRect(new Rect2(P(0.28f, 0.54f), new Vector2(rect.Size.X * 0.44f, rect.Size.Y * 0.32f)), color, filled: false, width: w);
                break;
            }

            case EditorIconId.ActionGrid:
            {
                var box = new Rect2(P(0.14f, 0.14f), new Vector2(rect.Size.X * 0.72f, rect.Size.Y * 0.72f));
                canvas.DrawRect(box, color, filled: false, width: w);
                canvas.DrawLine(P(0.38f, 0.14f), P(0.38f, 0.86f), dimStroke, w, antialiased: true);
                canvas.DrawLine(P(0.62f, 0.14f), P(0.62f, 0.86f), dimStroke, w, antialiased: true);
                canvas.DrawLine(P(0.14f, 0.38f), P(0.86f, 0.38f), dimStroke, w, antialiased: true);
                canvas.DrawLine(P(0.14f, 0.62f), P(0.86f, 0.62f), dimStroke, w, antialiased: true);
                break;
            }

            case EditorIconId.ActionSnap:
            {
                Vector2 c = P(0.50f, 0.54f);
                float r = S(0.28f);
                canvas.DrawArc(c, r, 0f, MathF.PI, 16, color, w * 1.4f, antialiased: true);
                canvas.DrawLine(P(0.22f, 0.54f), P(0.22f, 0.22f), color, w * 1.4f, antialiased: true);
                canvas.DrawLine(P(0.78f, 0.54f), P(0.78f, 0.22f), color, w * 1.4f, antialiased: true);
                canvas.DrawLine(P(0.16f, 0.32f), P(0.28f, 0.32f), color, w, antialiased: true);
                canvas.DrawLine(P(0.72f, 0.32f), P(0.84f, 0.32f), color, w, antialiased: true);
                break;
            }

            case EditorIconId.ActionHide:
                DrawEye(canvas, P, S, color, w, slashed: true);
                break;

            case EditorIconId.ActionShowAll:
            {
                DrawEye(canvas, P, S, color, w, slashed: false);
                canvas.DrawLine(P(0.50f, 0.12f), P(0.50f, 0.22f), color, w, antialiased: true);
                canvas.DrawLine(P(0.26f, 0.18f), P(0.32f, 0.26f), color, w, antialiased: true);
                canvas.DrawLine(P(0.74f, 0.18f), P(0.68f, 0.26f), color, w, antialiased: true);
                break;
            }

            case EditorIconId.ActionSettings:
            {
                Vector2 c = P(0.50f, 0.50f);
                canvas.DrawArc(c, S(0.22f), 0f, MathF.Tau, 18, color, w, antialiased: true);
                canvas.DrawCircle(c, S(0.08f), color);
                for (int i = 0; i < 8; i++)
                {
                    float ang = i * (MathF.Tau / 8f);
                    Vector2 dir = new(MathF.Cos(ang), MathF.Sin(ang));
                    canvas.DrawLine(c + dir * S(0.24f), c + dir * S(0.38f), color, w * 1.3f, antialiased: true);
                }
                break;
            }

            case EditorIconId.ActionSearch:
            {
                Vector2 c = P(0.42f, 0.42f);
                canvas.DrawCircle(c, S(0.24f), softFill);
                canvas.DrawArc(c, S(0.24f), 0f, MathF.Tau, 20, color, w, antialiased: true);
                canvas.DrawLine(P(0.60f, 0.60f), P(0.86f, 0.86f), color, w * 1.4f, antialiased: true);
                break;
            }

            case EditorIconId.StatusOk:
            {
                Vector2[] check = { P(0.18f, 0.54f), P(0.40f, 0.76f), P(0.82f, 0.26f) };
                canvas.DrawPolyline(check, color, w * 1.35f, antialiased: true);
                break;
            }

            case EditorIconId.StatusWarning:
            {
                Vector2[] tri = { P(0.50f, 0.14f), P(0.88f, 0.84f), P(0.12f, 0.84f), P(0.50f, 0.14f) };
                canvas.DrawColoredPolygon(tri[..^1], softFill);
                canvas.DrawPolyline(tri, color, w, antialiased: true);
                canvas.DrawLine(P(0.50f, 0.36f), P(0.50f, 0.60f), color, w * 1.2f, antialiased: true);
                canvas.DrawCircle(P(0.50f, 0.72f), S(0.06f), color);
                break;
            }

            case EditorIconId.StatusError:
            {
                Vector2 c = P(0.50f, 0.50f);
                canvas.DrawCircle(c, S(0.36f), softFill);
                canvas.DrawArc(c, S(0.36f), 0f, MathF.Tau, 20, color, w, antialiased: true);
                canvas.DrawLine(P(0.34f, 0.34f), P(0.66f, 0.66f), color, w * 1.2f, antialiased: true);
                canvas.DrawLine(P(0.66f, 0.34f), P(0.34f, 0.66f), color, w * 1.2f, antialiased: true);
                break;
            }

            // A sun behind a cloud, with rain under it.
            case EditorIconId.SkyWeather:
            {
                canvas.DrawArc(P(0.66f, 0.30f), S(0.17f), 0f, MathF.Tau, 18, color, w, antialiased: true);
                Vector2[] cloud = { P(0.22f, 0.66f), P(0.12f, 0.54f), P(0.22f, 0.42f), P(0.34f, 0.40f), P(0.44f, 0.30f), P(0.58f, 0.36f), P(0.64f, 0.48f), P(0.80f, 0.52f), P(0.80f, 0.64f), P(0.70f, 0.66f), P(0.22f, 0.66f) };
                canvas.DrawColoredPolygon(cloud, softFill);
                canvas.DrawPolyline(cloud, color, w, antialiased: true);
                for (int i = 0; i < 3; i++)
                    canvas.DrawLine(P(0.32f + i * 0.17f, 0.74f), P(0.26f + i * 0.17f, 0.90f), color, w, antialiased: true);
                break;
            }

            case EditorIconId.ChevronRight:
            {
                Vector2[] pts = { P(0.36f, 0.22f), P(0.66f, 0.50f), P(0.36f, 0.78f) };
                canvas.DrawPolyline(pts, color, w * 1.2f, antialiased: true);
                break;
            }

            case EditorIconId.ChevronDown:
            {
                Vector2[] pts = { P(0.22f, 0.36f), P(0.50f, 0.66f), P(0.78f, 0.36f) };
                canvas.DrawPolyline(pts, color, w * 1.2f, antialiased: true);
                break;
            }

            case EditorIconId.Collapse:
            {
                canvas.DrawLine(P(0.22f, 0.50f), P(0.78f, 0.50f), color, w * 1.35f, antialiased: true);
                break;
            }

            case EditorIconId.Expand:
            {
                canvas.DrawLine(P(0.56f, 0.44f), P(0.84f, 0.16f), color, w, antialiased: true);
                DrawArrowHead(canvas, P(0.84f, 0.16f), new Vector2(1f, -1f).Normalized(), S(0.14f), color, w);
                canvas.DrawLine(P(0.44f, 0.56f), P(0.16f, 0.84f), color, w, antialiased: true);
                DrawArrowHead(canvas, P(0.16f, 0.84f), new Vector2(-1f, 1f).Normalized(), S(0.14f), color, w);
                break;
            }

            case EditorIconId.Close:
            {
                canvas.DrawLine(P(0.24f, 0.24f), P(0.76f, 0.76f), color, w * 1.25f, antialiased: true);
                canvas.DrawLine(P(0.76f, 0.24f), P(0.24f, 0.76f), color, w * 1.25f, antialiased: true);
                break;
            }

            case EditorIconId.CursorFree:
            {
                Vector2[] ptr = { P(0.22f, 0.14f), P(0.22f, 0.82f), P(0.42f, 0.64f), P(0.58f, 0.88f), P(0.68f, 0.82f), P(0.52f, 0.58f), P(0.78f, 0.56f), P(0.22f, 0.14f) };
                canvas.DrawColoredPolygon(ptr[..^1], softFill);
                canvas.DrawPolyline(ptr, color, w, antialiased: true);
                canvas.DrawCircle(P(0.76f, 0.24f), S(0.08f), color);
                break;
            }

            case EditorIconId.CursorLook:
            {
                Vector2 c = P(0.50f, 0.50f);
                canvas.DrawArc(c, S(0.28f), 0f, MathF.Tau, 20, color, w, antialiased: true);
                canvas.DrawLine(P(0.50f, 0.10f), P(0.50f, 0.28f), color, w, antialiased: true);
                canvas.DrawLine(P(0.50f, 0.72f), P(0.50f, 0.90f), color, w, antialiased: true);
                canvas.DrawLine(P(0.10f, 0.50f), P(0.28f, 0.50f), color, w, antialiased: true);
                canvas.DrawLine(P(0.72f, 0.50f), P(0.90f, 0.50f), color, w, antialiased: true);
                canvas.DrawCircle(c, S(0.06f), color);
                break;
            }

            case EditorIconId.WorkspaceBlocks:
            {
                var b1 = new Rect2(P(0.14f, 0.48f), new Vector2(rect.Size.X * 0.34f, rect.Size.Y * 0.36f));
                var b2 = new Rect2(P(0.52f, 0.48f), new Vector2(rect.Size.X * 0.34f, rect.Size.Y * 0.36f));
                var b3 = new Rect2(P(0.32f, 0.14f), new Vector2(rect.Size.X * 0.36f, rect.Size.Y * 0.32f));
                canvas.DrawRect(b1, softFill, filled: true);
                canvas.DrawRect(b2, softFill, filled: true);
                canvas.DrawRect(b3, EditorHudPalette.WithAlpha(color, color.A * 0.38f), filled: true);
                canvas.DrawRect(b1, color, filled: false, width: w);
                canvas.DrawRect(b2, color, filled: false, width: w);
                canvas.DrawRect(b3, color, filled: false, width: w);
                break;
            }

            case EditorIconId.WorkspaceFly:
            {
                Vector2[] wing = { P(0.14f, 0.52f), P(0.86f, 0.18f), P(0.62f, 0.84f), P(0.46f, 0.58f), P(0.14f, 0.52f) };
                canvas.DrawColoredPolygon(wing[..^1], softFill);
                canvas.DrawPolyline(wing, color, w, antialiased: true);
                canvas.DrawLine(P(0.46f, 0.58f), P(0.86f, 0.18f), dimStroke, w, antialiased: true);
                break;
            }

            case EditorIconId.WorkspaceRadiant:
            {
                var frame = new Rect2(P(0.14f, 0.14f), new Vector2(rect.Size.X * 0.72f, rect.Size.Y * 0.72f));
                var mainPane = new Rect2(P(0.14f, 0.14f), new Vector2(rect.Size.X * 0.36f, rect.Size.Y * 0.36f));
                canvas.DrawRect(mainPane, softFill, filled: true);
                canvas.DrawRect(frame, color, filled: false, width: w);
                canvas.DrawLine(P(0.50f, 0.14f), P(0.50f, 0.86f), color, w, antialiased: true);
                canvas.DrawLine(P(0.14f, 0.50f), P(0.86f, 0.50f), color, w, antialiased: true);
                break;
            }

            case EditorIconId.WorkspaceDecorate:
            {
                Vector2[] star =
                {
                    P(0.46f, 0.12f), P(0.56f, 0.40f), P(0.84f, 0.50f), P(0.56f, 0.60f),
                    P(0.46f, 0.88f), P(0.36f, 0.60f), P(0.08f, 0.50f), P(0.36f, 0.40f),
                    P(0.46f, 0.12f),
                };
                canvas.DrawColoredPolygon(star[..^1], softFill);
                canvas.DrawPolyline(star, color, w, antialiased: true);
                canvas.DrawLine(P(0.80f, 0.16f), P(0.80f, 0.30f), color, w, antialiased: true);
                canvas.DrawLine(P(0.73f, 0.23f), P(0.87f, 0.23f), color, w, antialiased: true);
                break;
            }

            case EditorIconId.WorkspacePlay:
            {
                Vector2[] tri = { P(0.28f, 0.18f), P(0.82f, 0.50f), P(0.28f, 0.82f), P(0.28f, 0.18f) };
                canvas.DrawColoredPolygon(tri[..^1], softFill);
                canvas.DrawPolyline(tri, color, w, antialiased: true);
                break;
            }
        }
    }

    private static void DrawIsoCube(
        CanvasItem canvas,
        Func<float, float, Vector2> p,
        Color outerColor,
        Color innerColor,
        float w)
    {
        Vector2 top = p(0.50f, 0.12f);
        Vector2 tr = p(0.84f, 0.30f);
        Vector2 br = p(0.84f, 0.70f);
        Vector2 bot = p(0.50f, 0.88f);
        Vector2 bl = p(0.16f, 0.70f);
        Vector2 tl = p(0.16f, 0.30f);
        Vector2 mid = p(0.50f, 0.48f);

        Vector2[] hex = { top, tr, br, bot, bl, tl, top };
        canvas.DrawPolyline(hex, outerColor, w, antialiased: true);
        canvas.DrawLine(tl, mid, innerColor, w, antialiased: true);
        canvas.DrawLine(tr, mid, innerColor, w, antialiased: true);
        canvas.DrawLine(mid, bot, innerColor, w, antialiased: true);
    }

    private static void DrawEye(
        CanvasItem canvas,
        Func<float, float, Vector2> p,
        Func<float, float> s,
        Color color,
        float w,
        bool slashed)
    {
        Vector2[] upper = { p(0.12f, 0.50f), p(0.32f, 0.28f), p(0.68f, 0.28f), p(0.88f, 0.50f) };
        Vector2[] lower = { p(0.12f, 0.50f), p(0.32f, 0.72f), p(0.68f, 0.72f), p(0.88f, 0.50f) };
        canvas.DrawPolyline(upper, color, w, antialiased: true);
        canvas.DrawPolyline(lower, color, w, antialiased: true);
        canvas.DrawCircle(p(0.50f, 0.50f), s(0.12f), color);
        if (slashed)
            canvas.DrawLine(p(0.18f, 0.82f), p(0.82f, 0.18f), color, w * 1.25f, antialiased: true);
    }

    private static void DrawArrowHead(CanvasItem canvas, Vector2 tip, Vector2 dir, float size, Color color, float w)
    {
        Vector2 n = dir.Normalized();
        Vector2 perp = new(-n.Y, n.X);
        Vector2 back = tip - n * size;
        Vector2[] head = { back + perp * (size * 0.7f), tip, back - perp * (size * 0.7f) };
        canvas.DrawPolyline(head, color, w, antialiased: true);
    }

    private static void DrawDashedLine(CanvasItem canvas, Vector2 a, Vector2 b, int dashes, Color color, float w)
    {
        for (int i = 0; i < dashes; i++)
        {
            float t0 = i / (float)dashes;
            float t1 = (i + 0.62f) / dashes;
            canvas.DrawLine(a.Lerp(b, t0), a.Lerp(b, MathF.Min(1f, t1)), color, w, antialiased: true);
        }
    }
}
