namespace VortexArena.Formats.Vmap;

/// <summary>One concise card in the map editor's first-run guided tour (backlog H10).</summary>
public readonly record struct EditorTourStep(
    string Title,
    string Body,
    string KeyHint,
    EditorIconId Icon);

/// <summary>
/// Godot-free state machine and five-card catalog for the map editor's first-run tour (backlog H10).
///
/// Driven by <c>cl_editor_tour_done</c> (default <c>0</c>) and replayable anytime via <c>editor_tour</c>.
/// </summary>
public sealed class EditorTourModel
{
    /// <summary>The five concise first-run onboarding cards.</summary>
    public static readonly IReadOnlyList<EditorTourStep> Steps = new EditorTourStep[]
    {
        new(
            Title: "Workspaces (F5\u2013F9)",
            Body: "Switch freely between Blocks (F5), Fly (F6), Radiant (F7), Decorate (F8), and Play (F9). Your map, selection, camera, and undo history stay intact across every workspace.",
            KeyHint: "F5 \u2013 F9",
            Icon: EditorIconId.WorkspaceFly),
        new(
            Title: "Cursor Mode & Viewport Peek",
            Body: "Press Tab to free the mouse pointer so you can click tool bars and panels. While the cursor is free, hold RMB over the viewport to peek around, or press Tab again to return to mouse-look.",
            KeyHint: "Tab / Hold RMB",
            Icon: EditorIconId.CursorFree),
        new(
            Title: "Three Routes to Every Tool",
            Body: "Hold Q for the radial tool wheel, right-click anything for a contextual action menu, or press F1 to open the command finder and search any tool, command, or setting.",
            KeyHint: "Q / RMB / F1",
            Icon: EditorIconId.ActionSearch),
        new(
            Title: "Drag Read-outs & Typed Values",
            Body: "Selected geometry shows live size labels and drag deltas with snap guides. Type a number mid-drag (such as -64 or 45) and press Enter for exact placement; RMB or Esc cancels.",
            KeyHint: "0-9 + Enter",
            Icon: EditorIconId.ModeMove),
        new(
            Title: "Settings & Instant Playtest",
            Body: "Open Editor Settings (F10) anytime for units, overlays, and colour-blind axes. Press F9 whenever you want to jump straight into playtesting with zero compile wait.",
            KeyHint: "F10 / F9",
            Icon: EditorIconId.WorkspacePlay),
    };

    public EditorTourModel(bool active = true)
    {
        IsActive = active;
        IsDismissed = !active;
        CurrentStep = 0;
    }

    /// <summary>Zero-based index of the current tour card, clamped to <c>[0, TotalSteps - 1]</c>.</summary>
    public int CurrentStep { get; private set; }

    /// <summary>Total number of tour cards (5).</summary>
    public int TotalSteps => Steps.Count;

    /// <summary>True while the tour card should be shown.</summary>
    public bool IsActive { get; private set; }

    /// <summary>True after the user dismissed or finished the tour.</summary>
    public bool IsDismissed { get; private set; }

    /// <summary>True on the first card.</summary>
    public bool IsFirstStep => CurrentStep <= 0;

    /// <summary>True on the final card.</summary>
    public bool IsLastStep => CurrentStep >= Steps.Count - 1;

    /// <summary>The currently active <see cref="EditorTourStep"/>.</summary>
    public EditorTourStep Current => Steps[CurrentStep];

    /// <summary>Advance to the next card, clamping cleanly at the last card. Returns true if the step changed.</summary>
    public bool Next()
    {
        if (CurrentStep >= Steps.Count - 1)
        {
            CurrentStep = Steps.Count - 1;
            return false;
        }

        CurrentStep++;
        return true;
    }

    /// <summary>Step back to the previous card, clamping cleanly at step 0. Returns true if the step changed.</summary>
    public bool Prev()
    {
        if (CurrentStep <= 0)
        {
            CurrentStep = 0;
            return false;
        }

        CurrentStep--;
        return true;
    }

    /// <summary>Close and mark the tour dismissed.</summary>
    public void Dismiss()
    {
        IsActive = false;
        IsDismissed = true;
    }

    /// <summary>Rewind to step 0 and make the tour active again.</summary>
    public void Restart()
    {
        CurrentStep = 0;
        IsActive = true;
        IsDismissed = false;
    }
}

/// <summary>Result of computing Quick Tour card placement within the editor viewport.</summary>
public readonly record struct EditorTourPlacement(int WidthPx, int RightMarginPx, int BottomClearPx);

/// <summary>
/// Godot-free responsive sizing helpers for small editor viewports (for example 960×540), keeping the
/// 1280×720+ baseline untouched while preventing toolbar overflow and Quick Tour / Blocks dock collisions.
/// </summary>
public static class EditorHudResponsiveLayout
{
    public const float MinScale = 0.75f;
    public const float MaxScale = 1.75f;

    // Viewports at or above 1180×640 keep the player's requested cl_editor_hud_scale unchanged (1.0×).
    private const float ComfortWidthPx = 1180f;
    private const float ComfortHeightPx = 640f;

    private const float TourBaseWidthPx = 312f;
    private const float TourBaseRightMarginPx = 12f;
    private const float TourBaseBottomClearPx = 40f;       // EditorStatusBar.BaseHeight (26) + 14
    private const float TourBlocksBottomClearPx = 170f;    // clears StatusBar + hint bar + 9-slot hotbar + shape strip
    private const float BlocksDockClearWidthPx = 700f;     // centered Blocks shape strip width at scale 1.0
    private const float EstimatedTourHeightPx = 225f;
    private const float TopSafeMarginPx = 50f;             // EditorTopBar.BaseHeight (38) + 12

    /// <summary>Clamp a raw <c>cl_editor_hud_scale</c> value to the supported display range.</summary>
    public static float ClampScale(float scale)
        => float.IsFinite(scale) ? Math.Clamp(scale, MinScale, MaxScale) : 1f;

    /// <summary>
    /// Fit <paramref name="requestedScale"/> to small viewports below 1180×640 without altering 1280×720+
    /// layouts. Scales proportionally down to <see cref="MinScale"/> (0.75) so docked bars and hotbars fit.
    /// </summary>
    public static float FitScaleForViewport(float requestedScale, float viewportWidth, float viewportHeight)
    {
        float baseScale = ClampScale(requestedScale);
        if (!float.IsFinite(viewportWidth) || !float.IsFinite(viewportHeight) || viewportWidth <= 0f || viewportHeight <= 0f)
            return baseScale;

        float fit = MathF.Min(1f, MathF.Min(viewportWidth / ComfortWidthPx, viewportHeight / ComfortHeightPx));
        return ClampScale(baseScale * fit);
    }

    /// <summary>
    /// Compute the Quick Tour card's width and margins for the active viewport. In the Blocks workspace on
    /// narrow viewports where the bottom-center hotbar/shape strip would overlap a bottom-right card, the card
    /// lifts cleanly above the Blocks dock while staying below the top bar.
    /// </summary>
    public static EditorTourPlacement ComputeTourPlacement(
        float hudScale,
        float viewportWidth,
        float viewportHeight,
        bool avoidBlocksBottomDock)
    {
        float s = ClampScale(hudScale);
        int rightPx = Math.Max(1, (int)MathF.Round(TourBaseRightMarginPx * s));
        int desiredWidth = Math.Max(1, (int)MathF.Round(TourBaseWidthPx * s));
        int widthPx = desiredWidth;
        if (float.IsFinite(viewportWidth) && viewportWidth > 0f)
        {
            int maxWidth = Math.Max(180, (int)MathF.Floor(viewportWidth - rightPx * 2f));
            widthPx = Math.Min(desiredWidth, maxWidth);
        }

        float bottomBase = TourBaseBottomClearPx;
        if (avoidBlocksBottomDock)
        {
            // Raise above the centered Blocks bottom dock whenever the dock's right edge would reach the card.
            float dockHalf = BlocksDockClearWidthPx * 0.5f * s;
            float dockRight = (viewportWidth > 0f ? viewportWidth * 0.5f : 640f) + dockHalf;
            float cardLeft = (viewportWidth > 0f ? viewportWidth : 1280f) - rightPx - widthPx;
            if (cardLeft < dockRight + 16f * s)
                bottomBase = TourBlocksBottomClearPx;
        }

        int bottomPx = Math.Max(1, (int)MathF.Round(bottomBase * s));
        if (float.IsFinite(viewportHeight) && viewportHeight > 0f)
        {
            int minBottom = Math.Max(1, (int)MathF.Round(TourBaseBottomClearPx * s));
            int maxBottom = (int)MathF.Floor(viewportHeight - (TopSafeMarginPx + EstimatedTourHeightPx) * s);
            if (maxBottom < minBottom)
                maxBottom = minBottom;
            bottomPx = Math.Clamp(bottomPx, minBottom, maxBottom);
        }

        return new EditorTourPlacement(widthPx, rightPx, bottomPx);
    }
}
