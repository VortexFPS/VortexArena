using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace VortexArena.Engine.Console;

/// <summary>One value a cvar can be completed to, and what it means ("" when unknown).</summary>
public readonly record struct CvarValueHint(string Value, string Meaning);

/// <summary>
/// Which values to offer for a cvar. Neither DarkPlaces nor this port declares a cvar's allowed values, but many
/// help strings spell them out (<c>0 = off, 1 = on, 2 = team only</c>), so they are read from there. Without
/// such a list, a cvar whose value and default are both 0 or 1 is taken for a switch; anything else offers its
/// current and default value.
/// </summary>
public static partial class CvarValueHints
{
    [GeneratedRegex(@"(?<![\w.\-+*/^])""?(?<value>-?\d+(?:\.\d+)?)""?\s*(?:=|:)\s*(?<meaning>[^\s,;=:][^,;=:\n]*)")]
    private static partial Regex ValueList();

    public static IReadOnlyList<CvarValueHint> For(string value, string defaultValue, string description)
    {
        var hints = new List<CvarValueHint>();
        foreach (Match match in ValueList().Matches(description ?? ""))
        {
            string candidate = match.Groups["value"].Value;
            if (!hints.Exists(h => h.Value == candidate))
                hints.Add(new CvarValueHint(candidate, match.Groups["meaning"].Value.Trim()));
        }
        if (hints.Count >= 2)
            return hints;

        hints.Clear();
        if (IsSwitch(value) && IsSwitch(defaultValue))
        {
            hints.Add(new CvarValueHint("0", "off"));
            hints.Add(new CvarValueHint("1", "on"));
            return hints;
        }
        foreach (string candidate in new[] { value, defaultValue })
            if (!string.IsNullOrEmpty(candidate) && !candidate.Contains('"') && !hints.Exists(h => h.Value == candidate))
                hints.Add(new CvarValueHint(candidate, ""));
        return hints;
    }

    private static bool IsSwitch(string value) => value is "0" or "1";
}
