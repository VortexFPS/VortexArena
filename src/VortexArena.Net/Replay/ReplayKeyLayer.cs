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

    /// <param name="normalizeKey">Maps a typed key name to the spelling a live key press encodes to (the host passes
    /// the bind table's engine-name translation, so <c>PGUP</c> matches the Page Up key). Null result or no
    /// normalizer = use the name as typed.</param>
    public ReplayKeyLayer(Func<string, string?>? normalizeKey = null)
    {
        _normalize = normalizeKey;
        ResetToDefaults();
    }

    private string Key(string name)
    {
        string trimmed = name.Trim();
        return _normalize?.Invoke(trimmed) ?? trimmed;
    }

    /// <summary>The shipped layer (mirrors the old hardcoded bar keys, minus the arrows).</summary>
    public static IReadOnlyList<(string Key, string Command)> Defaults { get; } = new[]
    {
        ("p", "demo_pause"),
        ("[", "demo_slower"),
        ("]", "demo_faster"),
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
        foreach ((string key, string command) in Defaults)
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
