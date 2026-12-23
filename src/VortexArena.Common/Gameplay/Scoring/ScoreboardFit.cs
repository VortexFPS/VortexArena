using System;

namespace VortexArena.Common.Gameplay.Scoring;

/// <summary>
/// The sums behind the Vortex scoreboard (game/hud/ScoreboardVortex.cs): how a list of players is made to fit
/// the part of the screen the board may take. Free of Godot so the tests can reach it.
/// </summary>
public static class ScoreboardFit
{
    /// <summary>
    /// Chooses the columns that fit in <paramref name="room"/>. Those with the lowest <paramref name="priority"/>
    /// are placed first; one that does not fit is left out and narrower ones after it may still be placed.
    /// Returns the width used.
    /// </summary>
    public static float KeepColumns(ReadOnlySpan<float> widths, ReadOnlySpan<int> priority, float room, Span<bool> keep)
    {
        keep.Clear();
        float used = 0f;
        for (int placed = 0; placed < widths.Length; placed++)
        {
            int best = -1;
            for (int i = 0; i < widths.Length; i++)
                if (!keep[i] && widths[i] >= 0f && used + widths[i] <= room && (best < 0 || priority[i] < priority[best]))
                    best = i;
            if (best < 0) break;
            keep[best] = true;
            used += widths[best];
        }
        return used;
    }

    /// <summary>How many tables stand side by side: two when there are at least two and each gets enough width.</summary>
    public static int Across(int tables, float width, float tableMin) => tables >= 2 && width >= tableMin * 2f ? 2 : 1;

    /// <summary>
    /// The height of a row, and how many rows a table may show, for tables standing <paramref name="across"/> beside
    /// each other in <paramref name="room"/> pixels of height. Rows shrink to <paramref name="min"/> before any are left out.
    /// </summary>
    public static (float RowHeight, int MaxRows) Rows(ReadOnlySpan<int> counts, int across, float room, float min, float max)
    {
        int total = Stacked(counts, across, int.MaxValue);
        if (total == 0) return (max, int.MaxValue);
        float h = MathF.Floor(room / total);
        if (h >= min) return (MathF.Min(h, max), int.MaxValue);
        int cap = 3;
        while (Stacked(counts, across, cap + 1) * min <= room) cap++;
        return (min, cap);
    }

    /// <summary>
    /// When a quick look would cover the crosshair, tighten the rows to leave a clearance above it.
    /// Keep the full list and the player's text size if the roster cannot fit in the upper half.
    /// </summary>
    public static float AboveAim(float row, float min, float space, int lines) =>
        lines > 0 && space >= lines * min ? MathF.Min(row, MathF.Floor(space / lines)) : row;

    /// <summary>Rows from top to bottom: each band of tables is as tall as its longest one.</summary>
    public static int Stacked(ReadOnlySpan<int> counts, int across, int cap)
    {
        int total = 0;
        for (int i = 0; i < counts.Length; i += across)
        {
            int longest = 0;
            for (int k = i; k < System.Math.Min(i + across, counts.Length); k++) longest = System.Math.Max(longest, System.Math.Min(counts[k], cap));
            total += longest;
        }
        return total;
    }

    /// <summary>
    /// The part of a list to show in <paramref name="slots"/> lines. When it does not fit, one line is spent on
    /// saying how many are missing, and the part moves just far enough to include <paramref name="focus"/> (-1: the top).
    /// </summary>
    public static (int First, int Shown) Window(int count, int slots, int focus)
    {
        if (count <= slots) return (0, count);
        int shown = System.Math.Max(1, slots - 1);
        return (System.Math.Clamp(focus - shown + 1, 0, count - shown), shown);
    }
}
