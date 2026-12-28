using System;
using System.Globalization;
using Godot;

namespace VortexArena.Game.Hud;

/// <summary>
/// The time of day and the date in the lower right corner (DarkPlaces <c>cl_showtime</c> / <c>cl_showdate</c>,
/// sbar.c), above the rows <see cref="FpsPanel"/>, <see cref="PingPanel"/> and <see cref="PositionPanel"/> use.
/// The menus set the short names <c>showtime</c> and <c>showdate</c>.
/// </summary>
public partial class ClockPanel : HudPanel
{
    public override bool IsDynamic => true;

    private static bool TimeOn => ShowToggleMode("showtime", "cl_showtime") != 0;
    private static bool DateOn => ShowToggleMode("showdate", "cl_showdate") != 0;

    private (long Second, bool Time, bool Date, int Rows, Vector2 Size) _last;

    public override void DriveFrame(double delta)
    {
        bool show = !VortexArena.Common.Presentation.PresentationDeterminism.Active && (TimeOn || DateOn);
        if (show != Visible)
            Visible = show;
        if (show && NeedsRedraw())
            QueueRedraw();
    }

    /// <summary>True once a second, and when a setting or the window changed.</summary>
    public override bool NeedsRedraw()
    {
        var now = (DateTime.Now.Ticks / TimeSpan.TicksPerSecond, TimeOn, DateOn, RowsBelow(), Size2); // capture-audit: wall-clock HUD readout; hidden when PresentationDeterminism.Active
        if (now == _last)
            return false;
        _last = now;
        return true;
    }

    // Frames per second always keeps its row; ping and position take one only when shown.
    private static int RowsBelow()
        => 1 + (ShowToggleMode("showping", "cl_showping") != 0 ? 1 : 0) + (PositionPanel.ShowMode() != 0 ? 1 : 0);

    protected override void DrawPanel()
    {
        DateTime now = DateTime.Now; // capture-audit: wall-clock HUD readout; hidden when PresentationDeterminism.Active
        int row = RowsBelow();
        if (TimeOn)
            DrawRow(++row, now.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
        if (DateOn)
            DrawRow(++row, now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    private void DrawRow(int row, string text)
    {
        int size = (int)Mathf.Clamp(Size2.Y * 0.018f, 12f, 28f); // as FpsPanel, so the rows line up
        float lineH = size + 4f, x = Size2.X - MeasureText(text, size) - 4f, y = Size2.Y - row * lineH;
        DrawRect(new Rect2(x - 2f, y, Size2.X - (x - 2f), lineH), new Color(0f, 0f, 0f, 0.5f));
        DrawText(new Vector2(x, y), text, new Color(1f, 1f, 1f, 1f), size);
    }
}
