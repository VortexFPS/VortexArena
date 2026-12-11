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
