using System;
using System.Collections.Generic;

namespace VortexArena.Net.Replay;

/// <summary>
/// [T76] The replay-only key layer: key name → console command, consulted before the normal bind table while a
/// replay is playing. The control bar used to hardcode its keys (P, arrows, [ ], comma/period, R) and call the
/// playhead directly, so nothing was rebindable or scriptable, and its arrows shadowed the user's
/// <c>+moveleft/+moveright</c>. Now every key runs a console command (<c>demo_pause</c>, <c>demo_seek -5</c>, …),
/// and the layer itself is edited from cfg with <c>demo_bind &lt;key&gt; &lt;command&gt;</c> /
/// <c>demo_unbind &lt;key&gt;</c>.
///
/// Why a separate layer rather than ordinary <c>bind</c>s: the defaults (P, R, comma, period) are gameplay keys in
/// stock Xonotic (<c>waypoint_here_crosshair</c>, <c>weapon_reload</c>…). A replay-only layer gives them replay
/// meanings without a cfg that has to rebind and restore keys around every <c>playdemo</c>.
///
/// Key names are the bind table's (DarkPlaces) spellings, case-insensitive: <c>p</c>, <c>LEFTARROW</c>, <c>[</c>…
/// Arrows are deliberately NOT in the defaults any more: they belong to free-fly movement.
/// </summary>
public sealed class ReplayKeyLayer
{
    private readonly Dictionary<string, string> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, string?>? _normalize;
    private readonly IReadOnlyList<(string Key, string Command)> _defaults;

    /// <param name="normalizeKey">Maps a typed key name to the spelling a live key press encodes to (the host passes
    /// the bind table's engine-name translation, so <c>PGUP</c> matches the Page Up key). Null result or no
    /// normalizer = use the name as typed.</param>
    /// <param name="defaults">[T75] The shipped keys of this layer (null = the replay layer's
    /// <see cref="Defaults"/>). The camera-path editor keeps its own layer, active only while it is open
    /// (<see cref="EditorDefaults"/>).</param>
    public ReplayKeyLayer(Func<string, string?>? normalizeKey = null, IReadOnlyList<(string Key, string Command)>? defaults = null)
    {
        _normalize = normalizeKey;
        _defaults = defaults ?? Defaults;
        ResetToDefaults();
    }

    /// <summary>
    /// [T75] The camera-path editor's layer (<c>campath_bind</c>), consulted before the replay layer while the editor is
    /// open and never otherwise, so its letters keep their normal meaning in every other moment of a replay.
    /// Movement (WASD, E/Q, the arrows) is left alone: flying the camera is how keys are set.
    /// </summary>
    public static IReadOnlyList<(string Key, string Command)> EditorDefaults { get; } = new[]
    {
        ("k", "campath_key add"),
        ("h", "campath_key set sel here"),
        ("DEL", "campath_key delete sel"),
        ("g", "campath_goto sel"),
        ("n", "campath_select next"),
        ("b", "campath_select prev"),
        ("z", "campath_undo"),
        ("x", "campath_redo"),
        ("o", "campath_play toggle"),
        ("v", "campath_shot toggle"),
        ("F5", "campath_save"),
        ("c", "campath_edit cursor"),
    };

    private string Key(string name)
    {
        string trimmed = name.Trim();
        return _normalize?.Invoke(trimmed) ?? trimmed;
    }

    /// <summary>The shipped layer (mirrors the old hardcoded bar keys, minus the arrows).</summary>
    public static IReadOnlyList<(string Key, string Command)> Defaults { get; } = new[]
    {
        ("SPACE", "demo_pause"),
        ("p", "demo_pause"),
        ("+", "demo_faster"),
        ("=", "demo_faster"), // the + key without shift
        ("KP_PLUS", "demo_faster"),
        ("-", "demo_slower"),
        ("KP_MINUS", "demo_slower"),
        ("[", "demo_slower"),
        ("]", "demo_faster"),
        ("f", "camera_follow free"),
        ("1", "camera_follow view"),
        (",", "demo_step -1"),
        (".", "demo_step 1"),
        ("r", "demo_speed -1"),
        ("PGUP", "demo_seek +5"),
        ("PGDN", "demo_seek -5"),
        ("HOME", "demo_seek 0"),
    };

    public void ResetToDefaults()
    {
        _map.Clear();
        foreach ((string key, string command) in _defaults)
            _map[Key(key)] = command;
    }

    /// <summary>Bind <paramref name="key"/> to <paramref name="command"/>; an empty command unbinds.</summary>
    public void Bind(string key, string command)
    {
        if (string.IsNullOrWhiteSpace(key))
            return;
        if (string.IsNullOrWhiteSpace(command))
            _map.Remove(Key(key));
        else
            _map[Key(key)] = command.Trim();
    }

    public bool Unbind(string key) => !string.IsNullOrWhiteSpace(key) && _map.Remove(Key(key));

    public void UnbindAll() => _map.Clear();

    /// <summary>The command for a key press, or null when the layer leaves the key to the normal binds. The host
    /// passes the press's encoded name and, for symbol keys whose encoded name is a word ("BracketLeft"), the typed
    /// character as <paramref name="alternate"/>, so <c>demo_bind [ …</c> matches either way.</summary>
    public string? Lookup(string? key, string? alternate = null)
    {
        if (key is not null && _map.TryGetValue(key, out string? command))
            return command;
        if (alternate is not null && _map.TryGetValue(alternate, out command))
            return command;
        return null;
    }

    public IEnumerable<KeyValuePair<string, string>> List() => _map;
}
