using System.Globalization;
using System.Text;

namespace VortexArena.Formats.Vmap;

/// <summary>Contextual interaction state driving which hints appear on <c>EditorHintStrip</c> (backlog H5).</summary>
public enum EditorHintState
{
    Idle,
    HoveringHandle,
    Dragging,
    CursorFree,
    ClipPlacing,
    PaintActive,
}

/// <summary>Display policy for the contextual hint strip, backed by <c>cl_editor_hints_mode</c>.</summary>
public enum EditorHintsDisplayMode
{
    Always = 0,
    UntilLearned = 1,
    Never = 2,
}

/// <summary>Static catalog entry for one contextual input hint.</summary>
public readonly record struct EditorHintDefinition(
    string Id,
    string InputSpec,
    string Label,
    string? BoundCommand = null,
    string? PrefixSpec = null,
    string? SuffixSpec = null);

/// <summary>Resolved hint chip ready for <c>EditorHintStrip</c> rendering, including computed fade alpha.</summary>
public readonly record struct EditorVisibleHint(
    string Id,
    string InputSpec,
    string Label,
    float Alpha,
    int UseCount,
    string? BoundCommand = null,
    string? PrefixSpec = null,
    string? SuffixSpec = null);

/// <summary>
/// Godot-free contextual hint catalog and per-action learning tracker (backlog H5, overhaul plan §4–§5).
///
/// Tracks how many times the mapper has performed each hinted input so <see cref="EditorHintsDisplayMode.UntilLearned"/>
/// can progressively fade chips (<c>1.0</c> → <c>0.55</c> → <c>0.0</c>) and drop them once learned.
/// Persists cleanly to a compact, Quake-console-safe string (<c>id:count,id:count</c>) in
/// <c>cl_editor_hints_learned</c>.
/// </summary>
public sealed class EditorHintTracker
{
    /// <summary>Default number of recorded uses before a hint is considered learned and hidden.</summary>
    public const int DefaultLearnedThreshold = 3;

    /// <summary>Alpha applied on the final step before a hint reaches <see cref="LearnedThreshold"/>.</summary>
    public const float NearLearnedAlpha = 0.55f;

    // ---- Contextual hint sets (4-7 items per EditorHintState) ----

    private static readonly EditorHintDefinition[] IdleHints =
    {
        new("select", "LMB", "Select"),
        new("multiselect", "Shift+LMB", "Add"),
        new("context_menu", "RMB", "Menu"),
        new("cycle_mode", "7", "Mode", BoundCommand: "editor_mode"),
        new("cursor_free", "Tab", "Cursor", BoundCommand: "editor_cursor"),
        new("fly_speed", "Wheel", "Fly speed"),
        new("grid_resize", "Hold G+Wheel", "Grid size", BoundCommand: "editor_grid", PrefixSpec: "Hold", SuffixSpec: "Wheel"),
    };

    private static readonly EditorHintDefinition[] HoveringHandleHints =
    {
        new("drag_handle", "LMB", "Drag handle"),
        new("snap_invert", "Ctrl", "Toggle snap"),
        new("cycle_mode", "7", "Mode", BoundCommand: "editor_mode"),
        new("context_menu", "RMB", "Menu"),
        new("cursor_free", "Tab", "Cursor", BoundCommand: "editor_cursor"),
    };

    private static readonly EditorHintDefinition[] DraggingHints =
    {
        new("drag_commit", "Release", "Commit"),
        new("drag_cancel_rmb", "RMB", "Cancel"),
        new("drag_cancel_esc", "Esc", "Cancel"),
        new("snap_invert", "Ctrl", "Toggle snap"),
    };

    private static readonly EditorHintDefinition[] CursorFreeHints =
    {
        new("cursor_look", "Tab", "Look mode", BoundCommand: "editor_cursor"),
        new("cursor_peek", "Hold RMB", "Peek view"),
        new("panel_click", "LMB", "Click panels"),
        new("fly_speed", "Wheel", "Fly speed"),
    };

    private static readonly EditorHintDefinition[] ClipPlacingHints =
    {
        new("clip_point", "LMB", "Cut point"),
        new("clip_commit", "Enter", "Cut"),
        new("clip_clear", "Esc", "Clear"),
        new("context_menu", "RMB", "Keep side / menu"),
        new("cursor_free", "Tab", "Cursor", BoundCommand: "editor_cursor"),
    };

    private static readonly EditorHintDefinition[] PaintActiveHints =
    {
        new("paint_stroke", "Hold LMB", "Paint"),
        new("cycle_mode", "7", "Paint / Erase / Smooth", BoundCommand: "editor_mode"),
        new("context_menu", "RMB", "Brush settings"),
        new("undo", "Ctrl+Z", "Undo"),
        new("cursor_free", "Tab", "Cursor", BoundCommand: "editor_cursor"),
    };

    private readonly Dictionary<string, int> _uses = new(StringComparer.Ordinal);
    private EditorHintsDisplayMode _displayMode = EditorHintsDisplayMode.UntilLearned;

    public EditorHintTracker(int learnedThreshold = DefaultLearnedThreshold)
    {
        LearnedThreshold = Math.Max(1, learnedThreshold);
    }

    /// <summary>Number of uses required before a hint is considered learned.</summary>
    public int LearnedThreshold { get; }

    /// <summary>Current display policy (<c>cl_editor_hints_mode</c>, default <see cref="EditorHintsDisplayMode.UntilLearned"/>).</summary>
    public EditorHintsDisplayMode DisplayMode
    {
        get => _displayMode;
        set
        {
            if (_displayMode == value)
                return;
            _displayMode = value;
            Revision++;
        }
    }

    /// <summary>Monotonically incremented whenever visible hint output may have changed.</summary>
    public int Revision { get; private set; }

    /// <summary>True when usage counts changed in a way worth persisting back to <c>cl_editor_hints_learned</c>.</summary>
    public bool PersistenceDirty { get; private set; }

    /// <summary>Return the static catalog of contextual hints defined for <paramref name="state"/>.</summary>
    public static IReadOnlyList<EditorHintDefinition> HintsFor(EditorHintState state) => state switch
    {
        EditorHintState.HoveringHandle => HoveringHandleHints,
        EditorHintState.Dragging => DraggingHints,
        EditorHintState.CursorFree => CursorFreeHints,
        EditorHintState.ClipPlacing => ClipPlacingHints,
        EditorHintState.PaintActive => PaintActiveHints,
        _ => IdleHints,
    };

    /// <summary>Derive the active <see cref="EditorHintState"/> from current editor flags.</summary>
    public static EditorHintState ResolveState(
        EditorTool tool,
        ToolMode mode,
        bool isDragging,
        bool cursorFree,
        bool hoveringHandle,
        bool isPainting,
        int selectionCount)
    {
        if (isDragging)
            return EditorHintState.Dragging;
        if (cursorFree)
            return EditorHintState.CursorFree;
        if (isPainting || (tool == EditorTool.Paint && mode != ToolMode.Browse))
            return EditorHintState.PaintActive;
        if (tool == EditorTool.Clip && selectionCount > 0)
            return EditorHintState.ClipPlacing;
        if (hoveringHandle)
            return EditorHintState.HoveringHandle;
        return EditorHintState.Idle;
    }

    /// <summary>Parse a raw <c>cl_editor_hints_mode</c> integer (or string) into a valid display mode.</summary>
    public static EditorHintsDisplayMode ParseDisplayMode(int raw) => raw switch
    {
        0 => EditorHintsDisplayMode.Always,
        2 => EditorHintsDisplayMode.Never,
        _ => EditorHintsDisplayMode.UntilLearned,
    };

    /// <summary>Parse a raw <c>cl_editor_hints_mode</c> cvar string (defaults to <see cref="EditorHintsDisplayMode.UntilLearned"/>).</summary>
    public static EditorHintsDisplayMode ParseDisplayMode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return EditorHintsDisplayMode.UntilLearned;

        string trimmed = raw.Trim();
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int num))
            return ParseDisplayMode(num);

        if (trimmed.Equals("always", StringComparison.OrdinalIgnoreCase))
            return EditorHintsDisplayMode.Always;
        if (trimmed.Equals("never", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("off", StringComparison.OrdinalIgnoreCase))
            return EditorHintsDisplayMode.Never;

        return EditorHintsDisplayMode.UntilLearned;
    }

    /// <summary>Return recorded usage count for <paramref name="hintId"/> (0 if never used).</summary>
    public int GetUseCount(string hintId)
        => string.IsNullOrWhiteSpace(hintId) ? 0 : (_uses.TryGetValue(hintId, out int count) ? count : 0);

    /// <summary>True when <paramref name="hintId"/> has reached or exceeded <see cref="LearnedThreshold"/>.</summary>
    public bool IsLearned(string hintId) => GetUseCount(hintId) >= LearnedThreshold;

    /// <summary>
    /// Record one use of <paramref name="hintId"/> and return the new count.
    /// Marks <see cref="PersistenceDirty"/> and bumps <see cref="Revision"/> while the count affects
    /// fade/learned state (preventing unnecessary cvar churn once a hint is already learned).
    /// </summary>
    public int RecordUse(string hintId)
    {
        if (string.IsNullOrWhiteSpace(hintId))
            return 0;

        string key = hintId.Trim();
        int prev = _uses.TryGetValue(key, out int count) ? count : 0;
        int next = prev < 9999 ? prev + 1 : prev;
        _uses[key] = next;

        if (prev < LearnedThreshold)
        {
            Revision++;
            PersistenceDirty = true;
        }
        return next;
    }

    /// <summary>Clear all learned counts so every hint returns to full opacity.</summary>
    public void ResetLearned()
    {
        bool hadAny = _uses.Count > 0;
        _uses.Clear();
        if (hadAny)
            Revision++;
        PersistenceDirty = true;
    }

    /// <summary>Clear <see cref="PersistenceDirty"/> after the host writes <see cref="Serialize"/> to the cvar.</summary>
    public void ClearPersistenceDirty() => PersistenceDirty = false;

    /// <summary>
    /// Compute the display alpha for <paramref name="hintId"/> under the current <see cref="DisplayMode"/>:
    /// <list type="bullet">
    ///   <item><see cref="EditorHintsDisplayMode.Always"/>: always <c>1.0</c>.</item>
    ///   <item><see cref="EditorHintsDisplayMode.Never"/>: always <c>0.0</c>.</item>
    ///   <item><see cref="EditorHintsDisplayMode.UntilLearned"/>: <c>1.0</c> at 0 uses, fading smoothly to
    ///         <see cref="NearLearnedAlpha"/> (<c>0.55</c>) on the final step before <see cref="LearnedThreshold"/>,
    ///         then <c>0.0</c> once learned.</item>
    /// </list>
    /// </summary>
    public float GetAlpha(string hintId)
    {
        if (_displayMode == EditorHintsDisplayMode.Never)
            return 0f;
        if (_displayMode == EditorHintsDisplayMode.Always)
            return 1f;

        int uses = GetUseCount(hintId);
        if (uses <= 0)
            return 1f;
        if (uses >= LearnedThreshold)
            return 0f;

        if (LearnedThreshold <= 1)
            return 0f;

        float t = (float)uses / (LearnedThreshold - 1);
        return 1f + (NearLearnedAlpha - 1f) * t;
    }

    /// <summary>Return the visible hints for <paramref name="state"/> after applying <see cref="DisplayMode"/> and learned filtering.</summary>
    public IReadOnlyList<EditorVisibleHint> GetVisibleHints(EditorHintState state)
    {
        if (_displayMode == EditorHintsDisplayMode.Never)
            return Array.Empty<EditorVisibleHint>();

        IReadOnlyList<EditorHintDefinition> defs = HintsFor(state);
        var visible = new List<EditorVisibleHint>(defs.Count);
        FillVisibleHints(state, visible);
        return visible;
    }

    /// <summary>Populate <paramref name="target"/> with the visible hints for <paramref name="state"/> without allocating a new list.</summary>
    public void FillVisibleHints(EditorHintState state, List<EditorVisibleHint> target)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.Clear();

        if (_displayMode == EditorHintsDisplayMode.Never)
            return;

        IReadOnlyList<EditorHintDefinition> defs = HintsFor(state);
        for (int i = 0; i < defs.Count; i++)
        {
            EditorHintDefinition def = defs[i];
            float alpha = GetAlpha(def.Id);
            if (alpha <= 0f)
                continue;

            target.Add(new EditorVisibleHint(
                def.Id,
                def.InputSpec,
                def.Label,
                alpha,
                GetUseCount(def.Id),
                def.BoundCommand,
                def.PrefixSpec,
                def.SuffixSpec));
        }
    }

    /// <summary>
    /// Serialize all non-zero hint counts to a compact, deterministic, Quake-console-safe string
    /// (<c>id:count,id:count</c>, sorted by id) for <c>cl_editor_hints_learned</c>.
    /// </summary>
    public string Serialize()
    {
        if (_uses.Count == 0)
            return string.Empty;

        var keys = new List<string>(_uses.Count);
        foreach ((string id, int count) in _uses)
        {
            if (count > 0 && !string.IsNullOrWhiteSpace(id))
                keys.Add(id);
        }

        if (keys.Count == 0)
            return string.Empty;

        keys.Sort(StringComparer.Ordinal);
        var sb = new StringBuilder(keys.Count * 16);
        for (int i = 0; i < keys.Count; i++)
        {
            if (i > 0)
                sb.Append(',');
            string id = keys[i];
            sb.Append(id);
            sb.Append(':');
            sb.Append(_uses[id].ToString(CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    /// <summary>
    /// Replace tracked counts from a serialized <c>cl_editor_hints_learned</c> string.
    /// Malformed or non-positive entries are ignored cleanly.
    /// </summary>
    public void Deserialize(string? serialized)
    {
        _uses.Clear();

        if (!string.IsNullOrWhiteSpace(serialized))
        {
            string[] entries = serialized.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (int i = 0; i < entries.Length; i++)
            {
                string entry = entries[i];
                int sep = entry.IndexOf(':');
                if (sep < 0)
                    sep = entry.IndexOf('=');
                if (sep <= 0 || sep >= entry.Length - 1)
                    continue;

                string id = entry[..sep].Trim();
                if (id.Length == 0)
                    continue;

                if (int.TryParse(entry[(sep + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int count)
                    && count > 0)
                {
                    _uses[id] = Math.Min(count, 9999);
                }
            }
        }

        Revision++;
        PersistenceDirty = false;
    }
}
