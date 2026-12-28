using System;
using System.Collections.Generic;
using System.Linq;
using VortexArena.Common.Services;
using VortexArena.Engine.Simulation;

namespace VortexArena.Engine.Console;

/// <summary>The cvars the inspector lists for quick editing.</summary>
public static class ConsoleQuickCvars
{
    /// <summary>Always listed first: the ones reached for while developing.</summary>
    public static readonly string[] Common =
    {
        "slowmo", "chase_active", "r_drawviewmodel", "cl_frameprofiler", "net_fakelag", "net_fakeloss",
        "developer", "showfps", "sv_cheats",
    };

    /// <summary>
    /// With no filter: the common ones, then every cvar changed from its default. With one: those of them whose
    /// name holds it, then every other cvar whose name does. Private cvars are never listed.
    /// <paramref name="total"/> is how many there would be without <paramref name="max"/>.
    /// </summary>
    public static List<string> Select(CvarService cvars, string filter, int max, out int total)
    {
        filter = (filter ?? "").Trim();
        List<string> names = cvars.Names.Where(n => !cvars.IsPrivate(n)
                && (filter.Length == 0 || n.Contains(filter, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        var known = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var picked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        void Take(IEnumerable<string> from)
        {
            foreach (string name in from)
                if (picked.Add(name))
                    result.Add(name);
        }
        Take(Common.Where(known.Contains));
        Take(names.Where(n => cvars.IsModified(n) && !IsBookkeeping(n)));
        if (filter.Length > 0)
            Take(names);
        total = result.Count;
        if (result.Count > max)
            result.RemoveRange(max, result.Count - max);
        return result;
    }

    /// <summary>A leading underscore marks the game's own notes to itself; so are this console's pins.</summary>
    private static bool IsBookkeeping(string name)
        => name.StartsWith('_') || name is ConsolePins.WatchesCvar or ConsolePins.MacrosCvar;

    public static bool IsReadOnly(CvarService cvars, string name) => (cvars.GetFlags(name) & CvarFlags.ReadOnly) != 0;

    /// <summary>Whether a click should flip it rather than edit it: value and default are both 0 or 1, and the
    /// help text lists no other values.</summary>
    public static bool IsSwitch(CvarService cvars, string name)
    {
        if (cvars.GetString(name) is not ("0" or "1") || cvars.GetDefault(name) is not ("0" or "1"))
            return false;
        IReadOnlyList<CvarValueHint> hints = CvarValueHints.For(cvars.GetString(name), cvars.GetDefault(name),
            cvars.GetDescription(name));
        return hints.All(h => h.Value is "0" or "1");
    }

    /// <summary>The console line that sets a cvar to exactly <paramref name="value"/>.</summary>
    public static string SetCommand(string name, string value)
        => $"set {name} \"{value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("$", "$$")}\"";
}
