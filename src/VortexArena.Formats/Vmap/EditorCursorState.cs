namespace VortexArena.Formats.Vmap;

/// <summary>
/// Pure state machine for map-editor Cursor Mode (backlog H1, overhaul plan §5).
///
/// While free-flying in the editor, the mouse is captured for crosshair aim and camera look.
/// Pressing <c>Tab</c> frees the pointer so Control-based HUD panels become clickable; pressing
/// <c>Tab</c> again returns to mouse-look (or releasing <c>Tab</c> when <see cref="HoldToFree"/>
/// is enabled via <c>cl_editor_cursor_hold</c>). While the cursor is free, holding RMB over empty
/// viewport space enters temporary mouse-look and releases cleanly back to the free cursor.
///
/// Godot-free so every transition and edge case is covered directly by unit tests.
/// </summary>
public sealed class EditorCursorState
{
    private bool _workspaceForcesFreeCursor;

    /// <summary>Raised whenever cursor visibility or temporary-look state changes.</summary>
    public event Action? StateChanged;

    /// <summary>True while the mapper has toggled (or is holding) cursor mode on.</summary>
    public bool CursorFree { get; private set; }

    /// <summary>
    /// Backed by <c>cl_editor_cursor_hold</c>. False (default) means <c>Tab</c> toggles cursor mode;
    /// true means cursor mode stays active only while <c>Tab</c> is held down.
    /// </summary>
    public bool HoldToFree { get; set; }

    /// <summary>True while holding RMB over empty viewport space to look around temporarily.</summary>
    public bool TemporaryLookHeld { get; private set; }

    /// <summary>
    /// True when the active workspace itself requires a visible pointer (e.g. Radiant multi-pane workspace
    /// in Phase 2). Temporary RMB look still works over empty viewport space while this is set.
    /// </summary>
    public bool WorkspaceForcesFreeCursor
    {
        get => _workspaceForcesFreeCursor;
        set
        {
            if (_workspaceForcesFreeCursor == value)
                return;

            _workspaceForcesFreeCursor = value;
            if (!_workspaceForcesFreeCursor && !CursorFree)
                TemporaryLookHeld = false;

            StateChanged?.Invoke();
        }
    }

    /// <summary>True when the pointer should be visible and uncaptured.</summary>
    public bool PointerVisible => (CursorFree || _workspaceForcesFreeCursor) && !TemporaryLookHeld;

    /// <summary>True when mouse movement drives camera look (cursor captured).</summary>
    public bool MouseLookActive => !PointerVisible;

    /// <summary>True when HUD panels accept pointer clicks, hover, and focus.</summary>
    public bool PanelsClickable => PointerVisible;

    /// <summary>
    /// True whenever cursor mode or a free-cursor workspace is active — including during a temporary
    /// RMB peek, so RMB release is still intercepted and never opens the crosshair context menu.
    /// </summary>
    public bool IsCursorSessionActive => CursorFree || _workspaceForcesFreeCursor || TemporaryLookHeld;

    /// <summary>
    /// Handle a cursor-mode key (<c>Tab</c>) press or release.
    /// Returns true when <see cref="PointerVisible"/> changed.
    /// </summary>
    public bool OnTabKey(bool pressed)
    {
        bool prevVisible = PointerVisible;
        bool prevFree = CursorFree;
        bool prevTemp = TemporaryLookHeld;

        if (HoldToFree)
        {
            CursorFree = pressed;
            if (!CursorFree && !_workspaceForcesFreeCursor)
                TemporaryLookHeld = false;
        }
        else if (pressed)
        {
            CursorFree = !CursorFree;
            TemporaryLookHeld = false;
        }

        bool changedVisible = PointerVisible != prevVisible;
        if (changedVisible || CursorFree != prevFree || TemporaryLookHeld != prevTemp)
            StateChanged?.Invoke();

        return changedVisible;
    }

    /// <summary>
    /// Handle RMB press/release while cursor mode is active.
    /// On press over empty viewport space (<paramref name="pointerOverUi"/> is false) while a free-cursor
    /// state is active, enters temporary mouse-look and returns true so the caller consumes RMB.
    /// On release while <see cref="TemporaryLookHeld"/> is true, restores the free cursor and returns true.
    /// Otherwise returns false so panels or normal editor right-click handling proceed untouched.
    /// </summary>
    public bool OnRightMouse(bool pressed, bool pointerOverUi)
    {
        if (pressed)
        {
            if ((CursorFree || _workspaceForcesFreeCursor) && !pointerOverUi && !TemporaryLookHeld)
            {
                TemporaryLookHeld = true;
                StateChanged?.Invoke();
                return true;
            }
            return false;
        }

        if (TemporaryLookHeld)
        {
            TemporaryLookHeld = false;
            StateChanged?.Invoke();
            return true;
        }

        return false;
    }

    /// <summary>
    /// Release temporary RMB look if currently active (e.g. if focus is lost or a modal/console opens
    /// while RMB is held). Returns true if temporary look was cleared.
    /// </summary>
    public bool EndTemporaryLook()
    {
        if (!TemporaryLookHeld)
            return false;

        TemporaryLookHeld = false;
        StateChanged?.Invoke();
        return true;
    }

    /// <summary>
    /// Explicitly enable or disable free cursor mode (used by the <c>editor_cursor</c> command).
    /// Clears any in-flight temporary look and returns true when <see cref="PointerVisible"/> changed.
    /// </summary>
    public bool SetCursorFree(bool free)
    {
        bool prevVisible = PointerVisible;
        bool prevFree = CursorFree;
        bool prevTemp = TemporaryLookHeld;

        CursorFree = free;
        TemporaryLookHeld = false;

        bool changedVisible = PointerVisible != prevVisible;
        if (changedVisible || CursorFree != prevFree || TemporaryLookHeld != prevTemp)
            StateChanged?.Invoke();

        return changedVisible;
    }

    /// <summary>
    /// Clear all cursor-mode state when leaving EDIT (entering PLAYTEST or exiting an editor session).
    /// </summary>
    public void Reset()
    {
        bool hadState = CursorFree || TemporaryLookHeld || _workspaceForcesFreeCursor;
        CursorFree = false;
        TemporaryLookHeld = false;
        _workspaceForcesFreeCursor = false;

        if (hadState)
            StateChanged?.Invoke();
    }
}
