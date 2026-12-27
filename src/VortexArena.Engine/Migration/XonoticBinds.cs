using VortexArena.Common.Config;
using VortexArena.Common.Input;
using VortexArena.Engine.Console;

namespace VortexArena.Engine.Migration;

/// <summary>Which keys and commands of a Xonotic <c>bind</c> line mean something here.</summary>
public static class XonoticBinds
{
    // keys.c keynames
    private static readonly HashSet<string> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "TAB", "ENTER", "ESCAPE", "SPACE", "BACKSPACE", "UPARROW", "DOWNARROW", "LEFTARROW", "RIGHTARROW", "ALT", "CTRL", "SHIFT",
        "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10", "F11", "F12",
        "INS", "DEL", "PGDN", "PGUP", "HOME", "END", "PAUSE", "CAPSLOCK",
        "KP_INS", "KP_END", "KP_DOWNARROW", "KP_PGDN", "KP_LEFTARROW", "KP_5", "KP_RIGHTARROW", "KP_HOME", "KP_UPARROW", "KP_PGUP",
        "KP_DEL", "KP_SLASH", "KP_MULTIPLY", "KP_MINUS", "KP_PLUS", "KP_ENTER",
        "MOUSE1", "MOUSE2", "MOUSE3", "MOUSE4", "MOUSE5", "MWHEELUP", "MWHEELDOWN",
    };

    // Characters DarkPlaces writes out, because they mean something else in a config file.
    private static readonly Dictionary<string, string> WrittenOut = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SEMICOLON"] = ";", ["QUOTE"] = "\"", ["APOSTROPHE"] = "'", ["BACKSLASH"] = "\\", ["BACKQUOTE"] = "`", ["TILDE"] = "~",
    };

    private static readonly HashSet<string> KnownCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "+jetpack", "+weapon_wheel", "+weapon_last_or_hook", "+hud_panel_radar_maximized", "+con_chat_maximize", "+show_info", "+userbind",
        "+left", "+right", "+lookup", "+lookdown", "+speed", "+strafe", "+klook",
        "weapnext", "weapprev", "weaplast", "weapbest", "togglezoom", "reload", "dropweapon", "use",
        "spec", "ready", "join", "kill", "vyes", "vno", "vote", "vcall", "team_auto", "team_selection_show", "team_red", "team_blue", "team_yellow", "team_pink",
        "messagemode", "messagemode2", "say", "say_team", "tell", "commandmode", "toggleconsole", "togglemenu", "quickmenu", "screenshot", "pause",
        "impulse", "cmd", "cl_cmd", "menu_cmd", "rcon", "toggle", "cycle", "inc", "dec", "set", "seta", "exec", "echo", "wait", "defer",
        "play", "play2", "bf", "name", "color", "record", "stop", "disconnect", "reconnect", "connect", "quit", "chase_shoulder_swap",
        "radar", "maximize_radar", "hud", "wpeditor_menu", "lastweap", "cvar_reset", "+attack3", "sandbox", "minigame",
    };

    private static readonly string[] KnownPrefixes = { "weapon_", "weapon_group_", "waypoint_", "menu_show", "team_", "hud_", "g_waypointsprite" };

    /// <summary>The key's own name, with written-out characters back to what they stand for; null for one this game never sees.</summary>
    public static string? Canonical(string key)
    {
        string k = key.Trim();
        if (WrittenOut.TryGetValue(k, out string? character)) return character;
        if (k.Length == 1) return char.IsControl(k[0]) || k[0] == ' ' ? null : k.ToUpperInvariant();
        if (NamedKeys.Contains(k)) return k.ToUpperInvariant();
        return GamepadKeys.Canonical(k);
    }

    /// <summary>The first command of the line that nothing here answers to, or null when all of them are known.</summary>
    public static string? UnknownCommand(string line, Func<string, bool>? alsoKnown = null)
    {
        foreach (string command in ConfigInterpreter.SplitIntoCommands(line))
        {
            if (ConfigInterpreter.Tokenize(command) is not [{ Length: > 0 } verb, ..]) continue;
            // "-fire" lets go of what "+fire" holds.
            string held = verb[0] == '-' ? "+" + verb[1..] : verb;
            bool known = KnownCommands.Contains(held)
                || held[0] == '+' && BindTable.ButtonNames.Contains(held[1..], StringComparer.OrdinalIgnoreCase)
                || Array.Exists(KnownPrefixes, p => verb.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                || alsoKnown?.Invoke(verb) == true || alsoKnown?.Invoke(held) == true;
            if (!known) return verb;
        }
        return null;
    }

    /// <summary>A command with nothing in it, among them the comment Xonotic's menu leaves on a cleared key.</summary>
    public static bool IsEmpty(string command) => ConfigInterpreter.SplitIntoCommands(command).Count == 0;
}
