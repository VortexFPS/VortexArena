using System.Globalization;
using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// The five map-editor workspaces sharing one shell and one underlying <see cref="VmapDocument"/>
/// (overhaul plan §5, backlog H2).
/// </summary>
public enum EditorWorkspace
{
    Blocks,
    Fly,
    Radiant,
    Decorate,
    Play,
}

/// <summary>Static metadata describing a single <see cref="EditorWorkspace"/>.</summary>
public readonly record struct EditorWorkspaceDescriptor(
    EditorWorkspace Workspace,
    string Token,
    string Label,
    string DefaultKey,
    EditorIconId Icon,
    string Description,
    bool ForcesFreeCursor,
    string Command);

/// <summary>
/// Godot-free semantic tone for formatted status chips, mapped 1:1 to <c>EditorTone</c> in the Godot HUD.
/// </summary>
public enum EditorStatusTone
{
    Neutral,
    Accent,
    Info,
    Good,
    Warn,
    Bad,
}

/// <summary>Formatted text + semantic tone produced by <see cref="EditorStatusFormatter"/>.</summary>
public readonly record struct EditorFormattedChip(string Text, EditorStatusTone Tone);

/// <summary>
/// Lookup table and command/parsing helpers for <see cref="EditorWorkspace"/> (backlog H2, decision O4-B).
/// Godot-free so workspace metadata, cursor rules, and command resolution stay unit-tested directly.
/// </summary>
public static class EditorWorkspaceInfo
{
    /// <summary>Cvar: workspace opened when entering the map editor.</summary>
    public const string CvarDefaultWorkspace = "cl_editor_workspace_default";

    // O4-B: editor opens in Blocks by default once Blocks is loaded (changeable via cl_editor_workspace_default)
    /// <summary>Shipped string value for <see cref="CvarDefaultWorkspace"/>.</summary>
    public const string DefaultWorkspaceValue = "blocks";

    /// <summary>Default workspace entered when no valid cvar preference is configured.</summary>
    public const EditorWorkspace DefaultWorkspace = EditorWorkspace.Blocks;

    private static readonly EditorWorkspaceDescriptor[] Table =
    {
        new(
            EditorWorkspace.Blocks,
            "blocks",
            "Blocks",
            "f5",
            EditorIconId.WorkspaceBlocks,
            "Build with 32u blocks, shapes, and gameplay pieces",
            ForcesFreeCursor: false,
            "editor_workspace blocks"),
        new(
            EditorWorkspace.Fly,
            "fly",
            "Fly",
            "f6",
            EditorIconId.WorkspaceFly,
            "First-person editing with live tools and gizmos",
            ForcesFreeCursor: false,
            "editor_workspace fly"),
        new(
            EditorWorkspace.Radiant,
            "radiant",
            "Radiant",
            "f7",
            EditorIconId.WorkspaceRadiant,
            "Four-view orthogonal + camera workspace with free cursor",
            ForcesFreeCursor: true,
            "editor_workspace radiant"),
        new(
            EditorWorkspace.Decorate,
            "decorate",
            "Decorate",
            "f8",
            EditorIconId.WorkspaceDecorate,
            "Apply and refine procedural architectural styles",
            ForcesFreeCursor: false,
            "editor_workspace decorate"),
        new(
            EditorWorkspace.Play,
            "play",
            "Play",
            "f9",
            EditorIconId.WorkspacePlay,
            "Drop into playtest and test the map as a player",
            ForcesFreeCursor: false,
            "editor_workspace play"),
    };

    /// <summary>All five workspaces in top-bar tab order.</summary>
    public static readonly IReadOnlyList<EditorWorkspace> All = new[]
    {
        EditorWorkspace.Blocks,
        EditorWorkspace.Fly,
        EditorWorkspace.Radiant,
        EditorWorkspace.Decorate,
        EditorWorkspace.Play,
    };

    /// <summary>Descriptors for every workspace in top-bar tab order.</summary>
    public static IReadOnlyList<EditorWorkspaceDescriptor> Descriptors => Table;

    /// <summary>Look up the full descriptor for <paramref name="workspace"/>.</summary>
    public static EditorWorkspaceDescriptor Get(EditorWorkspace workspace)
    {
        int idx = (int)workspace;
        return idx >= 0 && idx < Table.Length ? Table[idx] : Table[(int)DefaultWorkspace];
    }

    /// <summary>Lowercase console token (<c>blocks</c>, <c>fly</c>, <c>radiant</c>, <c>decorate</c>, <c>play</c>).</summary>
    public static string Token(EditorWorkspace workspace) => Get(workspace).Token;

    /// <summary>Human-readable tab label.</summary>
    public static string Label(EditorWorkspace workspace) => Get(workspace).Label;

    /// <summary>Default editor bind key (<c>f5</c>–<c>f9</c>).</summary>
    public static string DefaultKey(EditorWorkspace workspace) => Get(workspace).DefaultKey;

    /// <summary>Icon identifier for the workspace tab.</summary>
    public static EditorIconId Icon(EditorWorkspace workspace) => Get(workspace).Icon;

    /// <summary>Concise one-line tooltip/description for the workspace.</summary>
    public static string Description(EditorWorkspace workspace) => Get(workspace).Description;

    /// <summary>True when this workspace keeps the mouse pointer free by default (currently <see cref="EditorWorkspace.Radiant"/>).</summary>
    public static bool ForcesFreeCursor(EditorWorkspace workspace) => Get(workspace).ForcesFreeCursor;

    /// <summary>Console/bind command string (<c>editor_workspace blocks|fly|radiant|decorate|play</c>).</summary>
    public static string Command(EditorWorkspace workspace) => Get(workspace).Command;

    /// <summary>Parse a workspace token case-insensitively; returns false on unknown or empty input.</summary>
    public static bool TryParse(string? text, out EditorWorkspace workspace)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            workspace = DefaultWorkspace;
            return false;
        }

        switch (text.Trim().ToLowerInvariant())
        {
            case "blocks" or "block":
                workspace = EditorWorkspace.Blocks;
                return true;
            case "fly":
                workspace = EditorWorkspace.Fly;
                return true;
            case "radiant":
                workspace = EditorWorkspace.Radiant;
                return true;
            case "decorate" or "decor":
                workspace = EditorWorkspace.Decorate;
                return true;
            case "play" or "playtest":
                workspace = EditorWorkspace.Play;
                return true;
            default:
                workspace = DefaultWorkspace;
                return false;
        }
    }

    /// <summary>Parse a workspace token, returning null when unrecognized.</summary>
    public static EditorWorkspace? Parse(string? text)
        => TryParse(text, out EditorWorkspace ws) ? ws : null;

    /// <summary>Parse a workspace token, returning <paramref name="fallback"/> when unrecognized.</summary>
    public static EditorWorkspace ParseOrDefault(string? text, EditorWorkspace fallback = DefaultWorkspace)
        => TryParse(text, out EditorWorkspace ws) ? ws : fallback;

    /// <summary>
    /// Resolve the initial editing workspace from <see cref="CvarDefaultWorkspace"/>.
    /// Never opens directly in <see cref="EditorWorkspace.Play"/>; opens in <see cref="EditorWorkspace.Blocks"/>
    /// by default once Blocks is loaded (O4-B), falling back to <see cref="EditorWorkspace.Fly"/> only when
    /// <paramref name="blocksAvailable"/> is false.
    /// </summary>
    public static EditorWorkspace ResolveInitialWorkspace(string? rawCvar, bool blocksAvailable = true)
    {
        if (TryParse(rawCvar, out EditorWorkspace parsed) && parsed != EditorWorkspace.Play)
            return parsed;

        return blocksAvailable ? EditorWorkspace.Blocks : EditorWorkspace.Fly;
    }
}

/// <summary>
/// Pure snapshot of live map-editor HUD bar state (backlog H2), feeding <c>EditorTopBar</c> and
/// <c>EditorStatusBar</c> from <c>NetGame</c> without coupling formatting logic to Godot types.
/// </summary>
public readonly record struct EditorStatusSnapshot
{
    public EditorStatusSnapshot()
    {
    }

    // ---- Top bar ----
    public string MapName { get; init; } = string.Empty;
    public bool IsDirty { get; init; }
    public bool ShowWipBadge { get; init; } = true;
    public bool HasRegion { get; init; }
    public int HiddenBrushCount { get; init; }
    public int HiddenGroupCount { get; init; }
    public bool ShowingBsp { get; init; }
    public int ProblemCount { get; init; }
    public int ErrorCount { get; init; }
    public int CoEditorCount { get; init; } = 1;

    // ---- Status bar: grid / align / snap ----
    public bool GridEnabled { get; init; }
    public float GridSize { get; init; } = 64f;
    public bool AlignEnabled { get; init; } = true;
    public float AlignSize { get; init; } = 16f;
    public bool SnapEnabled { get; init; } = true;
    public float SnapRadius { get; init; } = 16f;

    // ---- Status bar: selection & hovered shader ----
    public int SelectionCount { get; init; }
    public VmapSelectionKind SelectionKind { get; init; } = VmapSelectionKind.None;
    public int SelectionBrushId { get; init; }
    public int SelectionFaceIndex { get; init; } = -1;
    public int SelectionPatchId { get; init; }
    public int SelectionEntityId { get; init; }
    public string? SelectionEntityLabel { get; init; }
    public bool SelectionMixed { get; init; }
    public string? HoveredMaterial { get; init; }

    // ---- Status bar: coordinates / live drag delta ----
    public bool IsDragging { get; init; }
    public ToolMode DragMode { get; init; } = ToolMode.None;
    public Vector3 DragDelta { get; init; }
    public float DragAngle { get; init; }
    public Vector3 DragScale { get; init; } = Vector3.One;
    public Vector3 DragAxis { get; init; }
    public bool DragSnapped { get; init; }
    public string? DragSnapTarget { get; init; }
    public bool HasPosition { get; init; }
    public Vector3 Position { get; init; }

    // ---- Status bar: fly speed ----
    public float FlySpeed { get; init; } = 1f;

    // ---- Status bar: lighting / bake ----
    public bool LightingEnabled { get; init; }
    public bool LightingBaked { get; init; }
    public int LightCount { get; init; } = -1;
    public bool BakeRunning { get; init; }
    public float BakeProgress { get; init; }
    public string? BakePhase { get; init; }
    public int ApplyRemaining { get; init; }
    public int ApplyTotal { get; init; }
    public bool ShadowsStale { get; init; }

    // ---- Status bar: undo ----
    public bool CanUndo { get; init; }
    public string? UndoLabel { get; init; }
}

/// <summary>
/// Pure, Godot-free formatting helpers for <see cref="EditorStatusSnapshot"/> (backlog H2).
/// Every output string uses <see cref="CultureInfo.InvariantCulture"/> so decimals and coordinates stay
/// locale-independent across machines.
/// </summary>
public static class EditorStatusFormatter
{
    private const int MaxUndoLabelChars = 32;

    /// <summary>Format the map title chip (e.g. <c>stormkeep.vmap</c> or <c>stormkeep.vmap *</c>).</summary>
    public static string FormatMapTitle(string? mapName, bool isDirty)
    {
        string name = string.IsNullOrWhiteSpace(mapName) ? "untitled" : mapName.Trim();
        if (!name.EndsWith(VmapPackage.Extension, StringComparison.OrdinalIgnoreCase))
            name += VmapPackage.Extension;
        return isDirty ? $"{name} *" : name;
    }

    /// <summary>Format the top-bar map-checker chip (<c>No problems</c> green, or warning/error count).</summary>
    public static EditorFormattedChip FormatProblems(int problemCount, int errorCount = 0)
    {
        if (problemCount <= 0)
            return new EditorFormattedChip("No problems", EditorStatusTone.Good);

        string text = problemCount == 1 ? "1 problem" : $"{problemCount.ToString(CultureInfo.InvariantCulture)} problems";
        EditorStatusTone tone = errorCount > 0 ? EditorStatusTone.Bad : EditorStatusTone.Warn;
        return new EditorFormattedChip(text, tone);
    }

    /// <summary>Format the co-editor presence chip, or empty when editing solo.</summary>
    public static string FormatCoEditors(int coEditorCount)
        => coEditorCount > 1 ? $"{coEditorCount.ToString(CultureInfo.InvariantCulture)} editors" : string.Empty;

    /// <summary>Format the hidden brushes/groups warning chip, or empty when nothing is hidden.</summary>
    public static string FormatHiddenAlert(int hiddenBrushCount, int hiddenGroupCount)
    {
        if (hiddenBrushCount <= 0 && hiddenGroupCount <= 0)
            return string.Empty;
        if (hiddenBrushCount > 0 && hiddenGroupCount > 0)
            return $"{hiddenBrushCount.ToString(CultureInfo.InvariantCulture)} hidden · {hiddenGroupCount.ToString(CultureInfo.InvariantCulture)} grp";
        if (hiddenBrushCount > 0)
            return $"{hiddenBrushCount.ToString(CultureInfo.InvariantCulture)} hidden";
        return hiddenGroupCount == 1
            ? "1 group hidden"
            : $"{hiddenGroupCount.ToString(CultureInfo.InvariantCulture)} groups hidden";
    }

    /// <summary>Format the drawn world-grid chip (e.g. <c>Grid 64u</c> or <c>Grid 64u off</c>).</summary>
    public static string FormatGridStatus(bool enabled, float size)
        => enabled ? $"Grid {FmtNum(size)}u" : $"Grid {FmtNum(size)}u off";

    /// <summary>Format the alignment-grid chip (e.g. <c>Align 16u</c> or <c>Align 16u off</c>).</summary>
    public static string FormatAlignStatus(bool enabled, float size)
        => enabled ? $"Align {FmtNum(size)}u" : $"Align {FmtNum(size)}u off";

    /// <summary>Format the geometry-snap chip (e.g. <c>Snap 16u</c> or <c>Snap 16u off</c>).</summary>
    public static string FormatSnapStatus(bool enabled, float radius)
        => enabled ? $"Snap {FmtNum(radius)}u" : $"Snap {FmtNum(radius)}u off";

    /// <summary>Format the selection summary from <paramref name="snapshot"/>.</summary>
    public static string FormatSelectionSummary(in EditorStatusSnapshot snapshot)
        => FormatSelectionSummary(
            snapshot.SelectionCount,
            snapshot.SelectionKind,
            snapshot.SelectionBrushId,
            snapshot.SelectionFaceIndex,
            snapshot.SelectionPatchId,
            snapshot.SelectionEntityId,
            snapshot.SelectionEntityLabel,
            snapshot.SelectionMixed);

    /// <summary>
    /// Format a selection summary (e.g. <c>Brush #412</c>, <c>3 brushes</c>, <c>No selection</c>).
    /// </summary>
    public static string FormatSelectionSummary(
        int count,
        VmapSelectionKind kind,
        int brushId = 0,
        int faceIndex = -1,
        int patchId = 0,
        int entityId = 0,
        string? entityLabel = null,
        bool mixed = false)
    {
        if (count <= 0)
            return "No selection";

        if (count == 1)
        {
            return kind switch
            {
                VmapSelectionKind.Brush => $"Brush #{brushId.ToString(CultureInfo.InvariantCulture)}",
                VmapSelectionKind.Face => faceIndex >= 0
                    ? $"Face {faceIndex.ToString(CultureInfo.InvariantCulture)} · Brush #{brushId.ToString(CultureInfo.InvariantCulture)}"
                    : $"Face · Brush #{brushId.ToString(CultureInfo.InvariantCulture)}",
                VmapSelectionKind.Edge => $"Edge · Brush #{brushId.ToString(CultureInfo.InvariantCulture)}",
                VmapSelectionKind.Vertex => $"Vertex · Brush #{brushId.ToString(CultureInfo.InvariantCulture)}",
                VmapSelectionKind.Patch => $"Patch #{patchId.ToString(CultureInfo.InvariantCulture)}",
                VmapSelectionKind.Entity => !string.IsNullOrWhiteSpace(entityLabel)
                    ? entityLabel.Trim()
                    : $"Entity #{entityId.ToString(CultureInfo.InvariantCulture)}",
                _ => "1 item",
            };
        }

        string countText = count.ToString(CultureInfo.InvariantCulture);
        if (mixed)
            return $"{countText} items";

        string plural = kind switch
        {
            VmapSelectionKind.Brush => "brushes",
            VmapSelectionKind.Face => "faces",
            VmapSelectionKind.Edge => "edges",
            VmapSelectionKind.Vertex => "vertices",
            VmapSelectionKind.Patch => "patches",
            VmapSelectionKind.Entity => "entities",
            _ => "items",
        };
        return $"{countText} {plural}";
    }

    /// <summary>Shorten a shader/material path to its last two segments for compact HUD display.</summary>
    public static string FormatShortMaterial(string? material)
    {
        if (string.IsNullOrWhiteSpace(material))
            return string.Empty;

        string trimmed = material.Trim().Trim('/');
        if (trimmed.Length == 0)
            return string.Empty;

        int lastSlash = trimmed.LastIndexOf('/');
        if (lastSlash < 0)
            return trimmed;

        int prevSlash = trimmed.LastIndexOf('/', lastSlash - 1);
        return prevSlash < 0 ? trimmed : trimmed[(prevSlash + 1)..];
    }

    /// <summary>Format Quake-space coordinates (e.g. <c>X 128 Y -64 Z 96</c>).</summary>
    public static string FormatCoords(Vector3 pos)
        => $"X {FmtCoord(pos.X)} Y {FmtCoord(pos.Y)} Z {FmtCoord(pos.Z)}";

    /// <summary>
    /// Format either the live drag readout (in green <see cref="EditorStatusTone.Good"/>) or the resting
    /// world coordinate readout from <paramref name="snapshot"/>.
    /// </summary>
    public static EditorFormattedChip FormatCoords(in EditorStatusSnapshot snapshot)
    {
        if (snapshot.IsDragging)
        {
            if (snapshot.DragMode == ToolMode.Rotate)
            {
                string axis = snapshot.DragAxis != Vector3.Zero ? $" {AxisName(snapshot.DragAxis)}" : string.Empty;
                return new EditorFormattedChip($"Rot {FmtSigned(snapshot.DragAngle)}°{axis}", EditorStatusTone.Good);
            }

            if (snapshot.DragMode == ToolMode.Scale)
            {
                return new EditorFormattedChip($"Scale {FormatScale(snapshot.DragScale)}", EditorStatusTone.Good);
            }

            string dragAxis = snapshot.DragAxis != Vector3.Zero ? $" {AxisName(snapshot.DragAxis)}" : string.Empty;
            string snapNote = snapshot.DragSnapped && !string.IsNullOrWhiteSpace(snapshot.DragSnapTarget)
                ? $" → {snapshot.DragSnapTarget.Trim()}"
                : string.Empty;
            string delta = $"Δ X {FmtSigned(snapshot.DragDelta.X)} Y {FmtSigned(snapshot.DragDelta.Y)} Z {FmtSigned(snapshot.DragDelta.Z)}{dragAxis}{snapNote}";
            return new EditorFormattedChip(delta, EditorStatusTone.Good);
        }

        if (!snapshot.HasPosition)
            return new EditorFormattedChip(string.Empty, EditorStatusTone.Neutral);

        return new EditorFormattedChip(FormatCoords(snapshot.Position), EditorStatusTone.Neutral);
    }

    /// <summary>Format the editor fly-speed multiplier (e.g. <c>Fly 1.5x</c>).</summary>
    public static string FormatFlySpeed(float flySpeed)
    {
        if (!float.IsFinite(flySpeed) || flySpeed <= 0f)
            return string.Empty;
        return $"Fly {flySpeed.ToString("0.##", CultureInfo.InvariantCulture)}x";
    }

    /// <summary>Format the lighting/bake status chip from <paramref name="snapshot"/>.</summary>
    public static EditorFormattedChip FormatLightingStatus(in EditorStatusSnapshot snapshot)
        => FormatLightingStatus(
            snapshot.LightingEnabled,
            snapshot.LightingBaked,
            snapshot.LightCount,
            snapshot.BakeRunning,
            snapshot.BakeProgress,
            snapshot.BakePhase,
            snapshot.ApplyRemaining,
            snapshot.ApplyTotal,
            snapshot.ShadowsStale);

    /// <summary>
    /// Format the lighting/bake readout: <c>Light: Baked 24</c>, <c>Baking 42%</c>, <c>Applying 80%</c>,
    /// <c>Light: Stale</c>, <c>Light: Live 12</c>, or <c>Light: Fullbright</c>.
    /// </summary>
    public static EditorFormattedChip FormatLightingStatus(
        bool lightingEnabled,
        bool baked,
        int lightCount = -1,
        bool bakeRunning = false,
        float bakeProgress = 0f,
        string? bakePhase = null,
        int applyRemaining = 0,
        int applyTotal = 0,
        bool shadowsStale = false)
    {
        if (!lightingEnabled)
            return new EditorFormattedChip("Light: Fullbright", EditorStatusTone.Neutral);

        if (baked && bakeRunning)
        {
            int pct = Math.Clamp((int)MathF.Round(bakeProgress * 100f), 0, 100);
            string phase = string.IsNullOrWhiteSpace(bakePhase) ? string.Empty : $" {bakePhase.Trim()}";
            return new EditorFormattedChip($"Baking {pct.ToString(CultureInfo.InvariantCulture)}%{phase}", EditorStatusTone.Info);
        }

        if (baked && applyRemaining > 0 && applyTotal > 0)
        {
            float frac = Math.Clamp(1f - (float)applyRemaining / applyTotal, 0f, 1f);
            int pct = (int)MathF.Round(frac * 100f);
            return new EditorFormattedChip($"Applying {pct.ToString(CultureInfo.InvariantCulture)}%", EditorStatusTone.Info);
        }

        if (baked && shadowsStale)
            return new EditorFormattedChip("Light: Stale", EditorStatusTone.Warn);

        if (baked)
        {
            string label = lightCount >= 0
                ? $"Light: Baked {lightCount.ToString(CultureInfo.InvariantCulture)}"
                : "Light: Baked";
            return new EditorFormattedChip(label, EditorStatusTone.Good);
        }

        string liveLabel = lightCount >= 0
            ? $"Light: Live {lightCount.ToString(CultureInfo.InvariantCulture)}"
            : "Light: Live";
        return new EditorFormattedChip(liveLabel, EditorStatusTone.Info);
    }

    /// <summary>Format the next-undo chip (e.g. <c>Undo: Move Brush #4</c>), or empty when nothing to undo.</summary>
    public static string FormatUndoLabel(bool canUndo, string? undoLabel)
    {
        if (!canUndo)
            return string.Empty;

        if (string.IsNullOrWhiteSpace(undoLabel))
            return "Undo";

        string clean = undoLabel.Trim();
        if (clean.Length > MaxUndoLabelChars)
            clean = clean[..(MaxUndoLabelChars - 1)].TrimEnd() + "…";
        return $"Undo: {clean}";
    }

    /// <summary>Format the save-state chip (<c>Saved</c> green or <c>Unsaved</c> amber).</summary>
    public static EditorFormattedChip FormatSaveState(bool isDirty)
        => isDirty
            ? new EditorFormattedChip("Unsaved", EditorStatusTone.Warn)
            : new EditorFormattedChip("Saved", EditorStatusTone.Good);

    private static string FmtNum(float value)
    {
        if (!float.IsFinite(value))
            return "0";
        float clean = MathF.Abs(value) < 1e-4f ? 0f : value;
        return clean.ToString("0.###", CultureInfo.InvariantCulture);
    }

    private static string FmtCoord(float value)
    {
        if (!float.IsFinite(value))
            return "0";
        float rounded = MathF.Round(value, 1);
        if (MathF.Abs(rounded) < 0.05f)
            rounded = 0f;
        return rounded.ToString("0.#", CultureInfo.InvariantCulture);
    }

    private static string FmtSigned(float value)
    {
        if (!float.IsFinite(value))
            return "0";
        float rounded = MathF.Round(value, 1);
        if (MathF.Abs(rounded) < 0.05f)
            return "0";
        string text = rounded.ToString("0.#", CultureInfo.InvariantCulture);
        return rounded > 0f ? $"+{text}" : text;
    }

    private static string FormatScale(Vector3 s)
    {
        if (MathF.Abs(s.X - s.Y) < 1e-3f && MathF.Abs(s.Y - s.Z) < 1e-3f)
            return $"{FmtNum(s.X)}x";
        return $"({FmtNum(s.X)}, {FmtNum(s.Y)}, {FmtNum(s.Z)})";
    }

    private static string AxisName(Vector3 a)
    {
        float ax = MathF.Abs(a.X);
        float ay = MathF.Abs(a.Y);
        float az = MathF.Abs(a.Z);
        if (ax >= ay && ax >= az) return a.X >= 0f ? "+X" : "-X";
        if (ay >= az) return a.Y >= 0f ? "+Y" : "-Y";
        return a.Z >= 0f ? "+Z" : "-Z";
    }
}
