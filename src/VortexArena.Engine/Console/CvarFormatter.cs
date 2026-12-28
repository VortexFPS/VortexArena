using System.Collections.Generic;
using VortexArena.Common.Services;
using VortexArena.Engine.Simulation;

namespace VortexArena.Engine.Console;

/// <summary>
/// The one place a cvar is turned into a console line, so <c>cvarlist</c>, <c>search</c>, <c>help</c>, Tab
/// completion and a bare cvar name all read the same. The shape is DarkPlaces' <c>Cvar_PrintHelp</c>
/// (<c>name is "value" ["default"] description</c>) with two additions: a value that differs from its default is
/// green, and the cvar's flags follow in grey.
/// </summary>
public static class CvarFormatter
{
    /// <summary>What is printed instead of a private cvar's value.</summary>
    public const string PrivateValue = "(private)";

    /// <summary><c>name is "value" ["default"] (flags) description</c>, with <c>^</c> colour codes.</summary>
    public static string Format(CvarService cvars, string name)
    {
        string line = $"^3{name}^7 is {Value(cvars, name)} [\"{Shown(cvars, name, cvars.GetDefault(name))}^7\"]";
        string flags = Flags(cvars, name);
        if (flags.Length > 0)
            line += $" ^8({flags})^7";
        string description = cvars.GetDescription(name);
        return description.Length > 0 ? line + " " + description : line;
    }

    /// <summary>The quoted current value, green when it is not the default.</summary>
    public static string Value(CvarService cvars, string name)
    {
        string value = Shown(cvars, name, cvars.GetString(name));
        return cvars.IsModified(name) ? $"^2\"{value}^2\"^7" : $"\"{value}^7\"";
    }

    /// <summary><paramref name="value"/>, or a placeholder when the cvar is private and has one.</summary>
    public static string Shown(CvarService cvars, string name, string value)
        => value.Length > 0 && cvars.IsPrivate(name) ? PrivateValue : value;

    /// <summary>The cvar's state in words: changed, saved, read-only, notify, private.</summary>
    public static string Flags(CvarService cvars, string name)
    {
        CvarFlags flags = cvars.GetFlags(name);
        var words = new List<string>();
        if (cvars.IsModified(name))
            words.Add("changed");
        if (cvars.IsArchived(name))
            words.Add("saved");
        if ((flags & CvarFlags.ReadOnly) != 0)
            words.Add("read-only");
        if ((flags & CvarFlags.Notify) != 0)
            words.Add("notify");
        if (cvars.IsPrivate(name))
            words.Add("private");
        return string.Join(", ", words);
    }
}
