using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using VortexArena.Engine.Simulation;

namespace VortexArena.Engine.Console;

/// <summary>A named command line that shows as a button on the console's strip.</summary>
public readonly record struct ConsoleMacro(string Name, string Body);

/// <summary>
/// The pinned watches and macros of the console's strip. Both live in saved cvars (<see cref="WatchesCvar"/> and
/// <see cref="MacrosCvar"/>), so they are kept with the rest of the configuration and need no file of their own.
/// </summary>
public sealed class ConsolePins
{
    public const string WatchesCvar = "con_watches", MacrosCvar = "con_macros";

    public const int MaxWatches = 12, MaxMacros = 16, MaxMacroName = 24, MaxMacroBody = 1024;

    /// <summary>The watches that are not cvars.</summary>
    public static readonly string[] BuiltinWatches = { "fps", "ping", "pos", "vel", "map" };

    private readonly CvarService _cvars;
    private string? _watchText, _macroText;
    private IReadOnlyList<string> _watches = Array.Empty<string>();
    private IReadOnlyList<ConsoleMacro> _macros = Array.Empty<ConsoleMacro>();

    public ConsolePins(CvarService cvars) => _cvars = cvars ?? throw new ArgumentNullException(nameof(cvars));

    public IReadOnlyList<string> Watches
    {
        get
        {
            string text = _cvars.GetString(WatchesCvar);
            if (text != _watchText)
                (_watchText, _watches) = (text, ParseWatches(text));
            return _watches;
        }
    }

    public IReadOnlyList<ConsoleMacro> Macros
    {
        get
        {
            string text = _cvars.GetString(MacrosCvar);
            if (text != _macroText)
                (_macroText, _macros) = (text, ParseMacros(text));
            return _macros;
        }
    }

    public bool IsEmpty => Watches.Count == 0 && Macros.Count == 0;

    // ---------------------------------------------------------------------------------------------
    //  changes; each returns what to tell the player
    // ---------------------------------------------------------------------------------------------

    public string Pin(string name)
    {
        string? builtin = BuiltinWatches.FirstOrDefault(b => b.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (builtin is null && !_cvars.Has(name))
            return $"pin: \"{name}\" is not a cvar. Besides cvars you can pin {string.Join(", ", BuiltinWatches)}.";
        if (builtin is null && _cvars.IsPrivate(name))
            return $"pin: {name} is private, so its value is not shown.";
        name = builtin ?? name;
        if (Watches.Contains(name, StringComparer.OrdinalIgnoreCase))
            return $"{name} is already pinned.";
        if (Watches.Count >= MaxWatches)
            return $"pin: {MaxWatches} watches is the most that fit; unpin one first.";
        Save(WatchesCvar, string.Join(' ', Watches.Append(name)));
        return $"Pinned ^3{name}^7.";
    }

    public string Unpin(string name)
    {
        // "all" is the command's word for everything; no cvar is called that.
        if (name.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            int count = Watches.Count;
            Save(WatchesCvar, "");
            return $"Unpinned {count} watch{(count == 1 ? "" : "es")}.";
        }
        List<string> left = Watches.Where(w => !w.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (left.Count == Watches.Count)
            return $"unpin: \"{name}\" is not pinned.";
        Save(WatchesCvar, string.Join(' ', left));
        return $"Unpinned {name}.";
    }

    public string SetMacro(string name, string body)
    {
        body = body.Trim();
        if (!IsMacroName(name))
            return $"macro: a name is 1 to {MaxMacroName} letters, digits, - or _.";
        if (body.Length == 0)
            return "macro: no command given.";
        if (body.Length > MaxMacroBody)
            return $"macro: at most {MaxMacroBody} characters.";
        // Macros are saved, in plain text, where a password never is.
        if (ConsoleRedaction.Redact(body, _cvars.IsPrivate) != body)
            return "macro: not saved, because it contains a private value such as a password.";
        List<ConsoleMacro> macros = Macros.ToList();
        int at = macros.FindIndex(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (at < 0 && macros.Count >= MaxMacros)
            return $"macro: {MaxMacros} is the most; remove one with unmacro first.";
        if (at < 0)
            macros.Add(new ConsoleMacro(name, body));
        else
            macros[at] = new ConsoleMacro(name, body);
        Save(MacrosCvar, FormatMacros(macros));
        return $"Macro ^3{name}^7 {(at < 0 ? "added" : "changed")}: {body}";
    }

    public string RemoveMacro(string name)
    {
        List<ConsoleMacro> left = Macros.Where(m => !m.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (left.Count == Macros.Count)
            return $"unmacro: there is no macro \"{name}\".";
        Save(MacrosCvar, FormatMacros(left));
        return $"Removed macro {name}.";
    }

    public ConsoleMacro? FindMacro(string name)
    {
        foreach (ConsoleMacro macro in Macros)
            if (macro.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                return macro;
        return null;
    }

    private void Save(string cvar, string value)
    {
        _cvars.Set(cvar, value);
        _cvars.MarkArchived(cvar);
    }

    // ---------------------------------------------------------------------------------------------
    //  the text in the cvars
    // ---------------------------------------------------------------------------------------------

    public static IReadOnlyList<string> ParseWatches(string text)
        => (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxWatches).ToList();

    /// <summary><c>name=body|name=body</c>. Characters that mean something to a config file or to this format are
    /// written as <c>%XX</c>, so a macro with quotes and several commands comes back exactly as it was.</summary>
    public static string FormatMacros(IEnumerable<ConsoleMacro> macros)
        => string.Join('|', macros.Select(m => m.Name + "=" + Encode(m.Body)));

    /// <summary>Reads <see cref="FormatMacros"/>. Entries that make no sense are left out: the cvar can be edited by hand.</summary>
    public static IReadOnlyList<ConsoleMacro> ParseMacros(string text)
    {
        var macros = new List<ConsoleMacro>();
        foreach (string entry in (text ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = entry.IndexOf('=');
            if (equals <= 0 || macros.Count >= MaxMacros)
                continue;
            string name = entry[..equals].Trim(), body = Decode(entry[(equals + 1)..]).Trim();
            if (IsMacroName(name) && body.Length > 0
                && !macros.Exists(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                macros.Add(new ConsoleMacro(name, body));
        }
        return macros;
    }

    private static bool IsMacroName(string name)
        => name.Length is > 0 and <= MaxMacroName && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static string Encode(string body)
    {
        var sb = new StringBuilder(body.Length + 8);
        foreach (char c in body)
            if (c is '%' or '"' or '\\' or '|' or '$' || c < ' ')
                sb.Append('%').Append(((int)c).ToString("X2", CultureInfo.InvariantCulture));
            else
                sb.Append(c);
        return sb.ToString();
    }

    private static string Decode(string text)
    {
        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '%' && i + 2 < text.Length
                && byte.TryParse(text.AsSpan(i + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte code))
            {
                sb.Append((char)code);
                i += 2;
            }
            else
            {
                sb.Append(text[i]);
            }
        }
        return sb.ToString();
    }

    // ---------------------------------------------------------------------------------------------
    //  what a watch shows
    // ---------------------------------------------------------------------------------------------

    /// <summary>A watch's current value, and whether to draw attention to it (a cvar away from its default).</summary>
    public (string Value, bool Notable) Read(string watch, in ConsoleLiveStats stats, float fps)
    {
        switch (watch)
        {
            case "fps":
                return (fps > 0 ? fps.ToString("0", CultureInfo.InvariantCulture) : "-", false);
            case "ping":
                return (stats.PingMs >= 0 ? stats.PingMs.ToString(CultureInfo.InvariantCulture) + " ms" : "-", false);
            case "pos":
                return (stats.Position is { } p
                    ? string.Create(CultureInfo.InvariantCulture, $"{p.X:0} {p.Y:0} {p.Z:0}") : "-", false);
            case "vel":                 // speed over the ground, as Xonotic's own speedometer reads
                return (stats.Velocity is { } v
                    ? MathF.Sqrt(v.X * v.X + v.Y * v.Y).ToString("0", CultureInfo.InvariantCulture) + " qu/s" : "-", false);
            case "map":
                return (stats.Map.Length > 0 ? stats.Map : "-", false);
        }
        if (!_cvars.Has(watch))
            return ("?", false);
        string value = CvarFormatter.Shown(_cvars, watch, _cvars.GetString(watch));
        if (value.Length > 24)
            value = value[..23] + "…";
        return (value.Length == 0 ? "\"\"" : value, _cvars.IsModified(watch));
    }
}
