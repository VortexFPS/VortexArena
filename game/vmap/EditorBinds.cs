using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using VortexArena.Common.Config;
using VortexArena.Common.Diagnostics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Game.Vmap;

/// <summary>
/// The editor's own per-workspace keybind table (design doc §11.9, overhaul plan §10, backlog S3) — a
/// bind layer that exists ONLY while free-flying/editing in an editor session, keeping the player's
/// gameplay <c>BindTable</c> completely untouched when dropping into PLAYTEST.
///
/// Maintains one bind layer per <see cref="EditorWorkspace"/> backed by <see cref="EditorKeyPresets"/>
/// (<see cref="EditorKeyPreset.Vortex"/>, <see cref="EditorKeyPreset.NetRadiantClassic"/>, and
/// <see cref="EditorKeyPreset.BlockBuilder"/>), while preserving full backward compatibility with the
/// existing static <see cref="Command"/>, <see cref="CommandForDigit"/>, <see cref="KeyLabel"/>,
/// <see cref="Set"/>, <see cref="Reset"/>, <see cref="All"/>, and <see cref="Changed"/> API.
/// </summary>
public static class EditorBinds
{
    private static EditorWorkspace _activeWorkspace = EditorWorkspaceInfo.DefaultWorkspace;
    private static EditorKeyPreset _activePreset = EditorKeyPreset.Vortex;
    private static Dictionary<EditorWorkspace, Dictionary<string, string>> _layers =
        EditorKeyPresets.BuildLayers(EditorKeyPreset.Vortex);
    private static readonly Dictionary<EditorWorkspace, Dictionary<string, string?>> _userOverrides = new();

    /// <summary>Raised whenever any editor binding, active workspace, or preset changes, so live HUD keycaps refresh immediately.</summary>
    public static event Action? Changed;

    static EditorBinds() => Reset();

    /// <summary>
    /// Workspace whose bind layer is consulted by <see cref="Command"/>, <see cref="KeyLabel"/>,
    /// <see cref="Set"/>, and <see cref="All"/>. Changing it fires <see cref="Changed"/> so live HUD
    /// keycaps immediately reflect the active workspace's shortcuts. Entering <see cref="EditorWorkspace.Radiant"/>
    /// activates <see cref="EditorKeyPreset.NetRadiantClassic"/> automatically while preserving user overrides (R7).
    /// </summary>
    public static EditorWorkspace ActiveWorkspace
    {
        get => _activeWorkspace;
        set
        {
            if (_activeWorkspace == value)
                return;
            _activeWorkspace = value;
            if (value == EditorWorkspace.Radiant)
            {
                _userOverrides.TryGetValue(EditorWorkspace.Radiant, out Dictionary<string, string?>? overrides);
                EditorKeyPresets.ActivateRadiantPresetPreservingOverrides(_layers, overrides);
            }
            Changed?.Invoke();
        }
    }

    /// <summary>Currently active global key layout preset.</summary>
    public static EditorKeyPreset ActivePreset => _activePreset;

    /// <summary>Effective key preset for <see cref="ActiveWorkspace"/> (NetRadiant classic inside Radiant).</summary>
    public static EditorKeyPreset EffectivePreset
        => EditorKeyPresets.EffectivePresetForWorkspace(_activeWorkspace, _activePreset);

    /// <summary>True when the user has customized at least one binding in <paramref name="workspace"/>.</summary>
    public static bool HasWorkspaceOverrides(EditorWorkspace workspace)
        => _userOverrides.TryGetValue(workspace, out Dictionary<string, string?>? ov) && ov.Count > 0;

    /// <summary>Restore the shipped <see cref="EditorKeyPreset.Vortex"/> layout across all workspaces.</summary>
    public static void Reset()
    {
        _activePreset = EditorKeyPreset.Vortex;
        _layers = EditorKeyPresets.BuildLayers(_activePreset);
        _userOverrides.Clear();
        Changed?.Invoke();
    }

    /// <summary>Apply <paramref name="preset"/> across all workspace bind layers and notify HUD listeners.</summary>
    public static void ApplyPreset(EditorKeyPreset preset)
    {
        _activePreset = preset;
        _layers = EditorKeyPresets.BuildLayers(preset);
        _userOverrides.Clear();
        Changed?.Invoke();
    }

    /// <summary>Restore only <paramref name="workspace"/> to the current preset's defaults.</summary>
    public static void ResetWorkspace(EditorWorkspace workspace)
    {
        _layers[workspace] = EditorKeyPresets.BuildWorkspaceLayer(_activePreset, workspace);
        _userOverrides.Remove(workspace);
        Changed?.Invoke();
    }

    /// <summary>The command bound to <paramref name="key"/> in <see cref="ActiveWorkspace"/>, or empty.</summary>
    public static string Command(string key) => CommandForWorkspace(_activeWorkspace, key);

    /// <summary>The command bound to <paramref name="key"/> in <paramref name="workspace"/>, or empty.</summary>
    public static string CommandForWorkspace(EditorWorkspace workspace, string key)
    {
        string norm = EditorKeyPresets.NormalizeKey(key);
        if (norm.Length == 0)
            return "";
        return _layers.TryGetValue(workspace, out Dictionary<string, string>? table)
            && table.TryGetValue(norm, out string? cmd)
            ? cmd
            : "";
    }

    /// <summary>The command bound to a digit in <see cref="ActiveWorkspace"/>, or empty.</summary>
    public static string CommandForDigit(int digit)
        => digit is >= 0 and <= 9 ? Command(digit.ToString(CultureInfo.InvariantCulture)) : "";

    /// <summary>
    /// The key bound to <paramref name="command"/> in <see cref="ActiveWorkspace"/> in brackets, or
    /// <c>[--]</c> when nothing is bound. Matching is exact and case-insensitive.
    /// </summary>
    public static string KeyLabel(string command) => KeyLabelForWorkspace(_activeWorkspace, command);

    /// <summary>
    /// The key bound to <paramref name="command"/> in <paramref name="workspace"/> in brackets, or
    /// <c>[--]</c> when unbound.
    /// </summary>
    public static string KeyLabelForWorkspace(EditorWorkspace workspace, string command)
    {
        string? key = RawKeyForWorkspace(workspace, command);
        return key is not null ? $"[{key}]" : "[--]";
    }

    /// <summary>Normalized raw key bound to <paramref name="command"/> in <paramref name="workspace"/>, or null when unbound.</summary>
    public static string? RawKeyForWorkspace(EditorWorkspace workspace, string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;
        if (!_layers.TryGetValue(workspace, out Dictionary<string, string>? table))
            return null;
        return EditorKeyPresets.FindKeyForCommand(table, command);
    }

    /// <summary>Check whether binding <paramref name="key"/> to <paramref name="command"/> conflicts in <paramref name="workspace"/>.</summary>
    public static EditorBindConflict? FindConflict(EditorWorkspace workspace, string key, string command)
        => EditorKeyPresets.FindConflict(_layers, workspace, key, command);

    /// <summary>Bind a key in <see cref="ActiveWorkspace"/>, or unbind it with an empty command.</summary>
    public static void Set(string key, string command)
    {
        string norm = EditorKeyPresets.NormalizeKey(key);
        if (norm.Length == 0)
            return;

        Dictionary<string, string> table = EnsureWorkspaceTable(_activeWorkspace);
        if (string.IsNullOrWhiteSpace(command))
        {
            table.Remove(norm);
            RecordUserOverride(_activeWorkspace, norm, null);
        }
        else
        {
            string trimmed = command.Trim();
            table[norm] = trimmed;
            RecordUserOverride(_activeWorkspace, norm, trimmed);
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// Bind <paramref name="key"/> to <paramref name="cmd"/> in <paramref name="workspace"/>, surfacing any
    /// <see cref="EditorBindConflict"/> instead of silently dropping a conflicting binding.
    /// </summary>
    public static EditorRebindResult SetForWorkspace(
        EditorWorkspace workspace,
        string key,
        string cmd,
        out EditorBindConflict? conflict)
    {
        conflict = EditorKeyPresets.FindConflict(_layers, workspace, key, cmd);
        EditorRebindResult result = EditorKeyPresets.RebindWithConflictResolution(
            _layers,
            workspace,
            key,
            cmd,
            EditorBindConflictResolution.Replace);
        if (result.Applied)
        {
            RecordRebindOverrides(result);
            Changed?.Invoke();
        }
        return result;
    }

    /// <summary>
    /// Rebind <paramref name="key"/> to <paramref name="cmd"/> in <paramref name="workspace"/> using an
    /// explicit <see cref="EditorBindConflictResolution"/> (<c>Swap</c>, <c>Replace</c>, or <c>Cancel</c>).
    /// </summary>
    public static EditorRebindResult RebindForWorkspace(
        EditorWorkspace workspace,
        string key,
        string cmd,
        EditorBindConflictResolution resolution)
    {
        EditorRebindResult result = EditorKeyPresets.RebindWithConflictResolution(
            _layers,
            workspace,
            key,
            cmd,
            resolution);
        if (result.Applied)
        {
            RecordRebindOverrides(result);
            Changed?.Invoke();
        }
        return result;
    }

    /// <summary>Unbind every key mapped to <paramref name="command"/> in <paramref name="workspace"/>.</summary>
    public static bool UnbindCommandForWorkspace(EditorWorkspace workspace, string command)
    {
        if (string.IsNullOrWhiteSpace(command) || !_layers.TryGetValue(workspace, out Dictionary<string, string>? table))
            return false;

        string target = command.Trim();
        List<string>? toRemove = null;
        foreach ((string k, string v) in table)
        {
            if (string.Equals(v.Trim(), target, StringComparison.OrdinalIgnoreCase))
            {
                toRemove ??= new List<string>(2);
                toRemove.Add(k);
            }
        }

        if (toRemove is null || toRemove.Count == 0)
            return false;

        for (int i = 0; i < toRemove.Count; i++)
        {
            table.Remove(toRemove[i]);
            RecordUserOverride(workspace, toRemove[i], null);
        }
        Changed?.Invoke();
        return true;
    }

    /// <summary>Every binding in <see cref="ActiveWorkspace"/>, for console listing.</summary>
    public static IEnumerable<KeyValuePair<string, string>> All => EnsureWorkspaceTable(_activeWorkspace);

    /// <summary>Read-only view of all bindings in <paramref name="workspace"/>.</summary>
    public static IReadOnlyDictionary<string, string> AllForWorkspace(EditorWorkspace workspace)
        => EnsureWorkspaceTable(workspace);

    /// <summary>Deep-copy snapshot of all per-workspace bind layers for <see cref="EditorSetupSerializer.Export"/>.</summary>
    public static Dictionary<EditorWorkspace, Dictionary<string, string>> ExportWorkspaceBinds()
    {
        var copy = new Dictionary<EditorWorkspace, Dictionary<string, string>>(EditorWorkspaceInfo.All.Count);
        for (int i = 0; i < EditorWorkspaceInfo.All.Count; i++)
        {
            EditorWorkspace ws = EditorWorkspaceInfo.All[i];
            Dictionary<string, string> src = EnsureWorkspaceTable(ws);
            copy[ws] = new Dictionary<string, string>(src, StringComparer.OrdinalIgnoreCase);
        }
        return copy;
    }

    /// <summary>Replace per-workspace bind layers from a validated imported snapshot.</summary>
    public static void ImportWorkspaceBinds(
        IReadOnlyDictionary<EditorWorkspace, Dictionary<string, string>> workspaceBinds,
        EditorKeyPreset? preset = null)
    {
        ArgumentNullException.ThrowIfNull(workspaceBinds);

        if (preset.HasValue)
            _activePreset = preset.Value;

        Dictionary<EditorWorkspace, Dictionary<string, string>> next = EditorKeyPresets.BuildLayers(_activePreset);
        foreach ((EditorWorkspace ws, Dictionary<string, string> layer) in workspaceBinds)
        {
            var normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach ((string rawKey, string rawCmd) in layer)
            {
                string nk = EditorKeyPresets.NormalizeKey(rawKey);
                string cmd = rawCmd?.Trim() ?? string.Empty;
                if (nk.Length > 0 && cmd.Length > 0)
                    normalized[nk] = cmd;
            }
            next[ws] = normalized;
        }

        _layers = next;
        _userOverrides.Clear();
        Dictionary<EditorWorkspace, Dictionary<string, string>> defaults = EditorKeyPresets.BuildLayers(_activePreset);
        foreach ((EditorWorkspace ws, Dictionary<string, string> layer) in next)
        {
            if (!defaults.TryGetValue(ws, out Dictionary<string, string>? defLayer))
                continue;
            foreach ((string k, string v) in layer)
            {
                if (!defLayer.TryGetValue(k, out string? defV)
                    || !string.Equals(defV, v, StringComparison.OrdinalIgnoreCase))
                {
                    RecordUserOverride(ws, k, v);
                }
            }
            foreach (string defK in defLayer.Keys)
            {
                if (!layer.ContainsKey(defK))
                    RecordUserOverride(ws, defK, null);
            }
        }
        Changed?.Invoke();
    }

    /// <summary>Audit all workspace bind layers for duplicate commands or key collisions.</summary>
    public static IReadOnlyList<string> AuditConflicts()
        => EditorKeyPresets.AuditConflicts(_layers, _activePreset);

    /// <summary>
    /// Register <c>editor_bind</c>. Supports bare listing, <c>preset &lt;vortex|radiant|blocks&gt;</c>,
    /// <c>conflicts</c>, <c>reset [workspace]</c>, inspecting a key, or rebinding with conflict notice.
    /// </summary>
    public static void RegisterCommands(ConfigInterpreter interp)
    {
        ArgumentNullException.ThrowIfNull(interp);

        interp.RegisterCommand("editor_bind", argv =>
        {
            if (argv.Count <= 1)
            {
                string wsLabel = EditorWorkspaceInfo.Label(_activeWorkspace);
                string presetLabel = EditorKeyPresets.Label(_activePreset);
                Log.Info($"editor binds ({wsLabel} workspace · preset: {presetLabel}):");
                foreach ((string key, string command) in EnsureWorkspaceTable(_activeWorkspace))
                    Log.Info($"  {key,-10} {command}");
                Log.Help("usage: editor_bind <key> [command]   ·   editor_bind preset <vortex|radiant|blocks>   ·   editor_bind conflicts   ·   editor_bind reset");
                return;
            }

            if (string.Equals(argv[1], "reset", StringComparison.OrdinalIgnoreCase))
            {
                if (argv.Count >= 3 && EditorWorkspaceInfo.TryParse(argv[2], out EditorWorkspace targetWs))
                {
                    ResetWorkspace(targetWs);
                    Log.Info($"editor binds reset to {EditorKeyPresets.Label(_activePreset)} defaults for {EditorWorkspaceInfo.Label(targetWs)}");
                    return;
                }

                Reset();
                Menu.MenuState.Cvars?.Set(EditorCvarRegistry.CvarKeyPreset, EditorKeyPresets.Token(_activePreset));
                Log.Info("editor binds reset to defaults (Vortex)");
                return;
            }

            if (string.Equals(argv[1], "preset", StringComparison.OrdinalIgnoreCase))
            {
                if (argv.Count < 3)
                {
                    Log.Info($"active editor key preset: {EditorKeyPresets.Label(_activePreset)} ({EditorKeyPresets.Token(_activePreset)})");
                    Log.Help("usage: editor_bind preset <vortex|radiant|blocks>");
                    return;
                }

                if (!EditorKeyPresets.TryParse(argv[2], out EditorKeyPreset parsed))
                {
                    Log.Help($"editor_bind preset: unknown preset '{argv[2]}' (use: vortex, radiant, blocks)");
                    return;
                }

                ApplyPreset(parsed);
                if (Menu.MenuState.Cvars is { } cv)
                {
                    cv.Set(EditorCvarRegistry.CvarKeyPreset, EditorKeyPresets.Token(parsed));
                    cv.MarkArchived(EditorCvarRegistry.CvarKeyPreset);
                }
                Log.Info($"editor key preset applied: {EditorKeyPresets.Label(parsed)}");
                return;
            }

            if (string.Equals(argv[1], "conflicts", StringComparison.OrdinalIgnoreCase))
            {
                IReadOnlyList<string> issues = AuditConflicts();
                if (issues.Count == 0)
                {
                    Log.Info("editor_bind: no bind conflicts detected across workspaces");
                }
                else
                {
                    Log.Warn($"editor_bind: {issues.Count} conflict(s) detected:");
                    for (int i = 0; i < issues.Count; i++)
                        Log.Warn($"  - {issues[i]}");
                }
                return;
            }

            if (argv.Count == 2)
            {
                string bound = Command(argv[1]);
                string wsLabel = EditorWorkspaceInfo.Label(_activeWorkspace);
                Log.Info(bound.Length > 0
                    ? $"{argv[1]} = {bound} ({wsLabel})"
                    : $"{argv[1]} is not bound in the {wsLabel} editor layer");
                return;
            }

            // Join the tail so `editor_bind 3 editor_tool Face` works without quoting.
            string cmd = string.Join(' ', argv.Skip(2));
            EditorRebindResult outcome = SetForWorkspace(_activeWorkspace, argv[1], cmd, out EditorBindConflict? conflict);
            if (conflict.HasValue)
                Log.Warn($"editor_bind conflict resolved: {outcome.Summary}");
            else
                Log.Info($"editor_bind: {outcome.Summary}");
        });
    }

    private static Dictionary<string, string> EnsureWorkspaceTable(EditorWorkspace workspace)
    {
        if (!_layers.TryGetValue(workspace, out Dictionary<string, string>? table))
        {
            table = EditorKeyPresets.BuildWorkspaceLayer(_activePreset, workspace);
            _layers[workspace] = table;
        }
        return table;
    }

    private static void RecordUserOverride(EditorWorkspace workspace, string normalizedKey, string? command)
    {
        if (string.IsNullOrWhiteSpace(normalizedKey))
            return;
        if (!_userOverrides.TryGetValue(workspace, out Dictionary<string, string?>? map))
        {
            map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            _userOverrides[workspace] = map;
        }
        map[normalizedKey] = string.IsNullOrWhiteSpace(command) ? null : command.Trim();
    }

    private static void RecordRebindOverrides(EditorRebindResult result)
    {
        if (result.Key.Length > 0)
            RecordUserOverride(result.Workspace, result.Key, string.IsNullOrWhiteSpace(result.Command) ? null : result.Command);

        if (!string.IsNullOrEmpty(result.DisplacedMovedToKey) && !string.IsNullOrEmpty(result.DisplacedCommand))
            RecordUserOverride(result.Workspace, result.DisplacedMovedToKey, result.DisplacedCommand);
    }
}
